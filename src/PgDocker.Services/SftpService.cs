namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Renci.SshNet;
using Serilog;
using System.Globalization;

public class SftpService : ISftpService
{
    private readonly IConfigurationService _configService;
    private readonly ICompressionService _compressionService;
    private readonly IVerifyService _verifyService;
    private readonly ILogger _logger;

    public SftpService(
        IConfigurationService configService,
        ICompressionService compressionService,
        IVerifyService verifyService,
        ILogger logger)
    {
        _configService = configService;
        _compressionService = compressionService;
        _verifyService = verifyService;
        _logger = logger;
    }

    // Remote layout: <remotePath>/<backupName>/ holds manifest.json, sha256.txt and either the
    // archive (<backupName>.zip|.tar.gz) when compressed, or the loose .dump/.sql files otherwise.
    public async Task UploadBackupAsync(string backupPath, string? configPath = null)
    {
        configPath ??= "pgdocker.yml";
        var config = await _configService.LoadConfigurationAsync(configPath);

        if (!config.Sftp.Enabled)
            throw new InvalidOperationException("SFTP is not enabled in configuration");

        ValidateSftpConfig(config.Sftp);

        _logger.Information("Starting SFTP upload for {BackupPath}", backupPath);

        var backupName = new DirectoryInfo(backupPath).Name;
        var archive = FindLocalArchive(Path.GetDirectoryName(Path.GetFullPath(backupPath))!, backupName);

        var filesToUpload = new List<string>();
        if (archive != null)
            filesToUpload.Add(archive);
        else
            filesToUpload.AddRange(Directory.GetFiles(backupPath).Where(f =>
                f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".dump", StringComparison.OrdinalIgnoreCase)));

        foreach (var metaFile in new[] { "manifest.json", "sha256.txt" })
        {
            var path = Path.Combine(backupPath, metaFile);
            if (File.Exists(path))
                filesToUpload.Add(path);
        }

        using var client = CreateSftpClient(config.Sftp);
        client.Connect();
        _logger.Information("Connected to SFTP server {Host}:{Port}", config.Sftp.Host, config.Sftp.Port);

        var remoteBackupDir = RemoteCombine(config.Sftp.RemotePath, backupName);
        EnsureRemoteDirectory(client, remoteBackupDir);

        foreach (var file in filesToUpload)
        {
            var fileName = Path.GetFileName(file);
            var fileSize = new FileInfo(file).Length;
            var remotePath = RemoteCombine(remoteBackupDir, fileName);

            using (var fileStream = File.OpenRead(file))
            {
                try
                {
                    client.UploadFile(fileStream, remotePath);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to upload {FileName} to {RemotePath}", fileName, remotePath);
                    throw;
                }
            }

            var remoteSize = client.GetAttributes(remotePath).Size;
            if (remoteSize != fileSize)
                throw new InvalidOperationException(
                    $"Remote size mismatch for {remotePath}: local {fileSize} bytes, remote {remoteSize} bytes");

            _logger.Information("Uploaded {FileName} ({SizeKB}KB) to {RemotePath}", fileName, fileSize / 1024, remotePath);
        }

        client.Disconnect();
        _logger.Information("SFTP upload completed successfully");
    }

    public async Task DownloadBackupAsync(string backupName, string? configPath = null)
    {
        configPath ??= "pgdocker.yml";
        var config = await _configService.LoadConfigurationAsync(configPath);

        if (!config.Sftp.Enabled)
            throw new InvalidOperationException("SFTP is not enabled in configuration");

        ValidateSftpConfig(config.Sftp);

        _logger.Information("Starting SFTP download for {BackupName}", backupName);

        var localRoot = config.Backup.Path;
        var localBackupPath = Path.Combine(localRoot, backupName);
        Directory.CreateDirectory(localBackupPath);
        string? archive = null;

        using (var client = CreateSftpClient(config.Sftp))
        {
            client.Connect();
            _logger.Information("Connected to SFTP server {Host}:{Port}", config.Sftp.Host, config.Sftp.Port);

            var remoteBackupPath = RemoteCombine(config.Sftp.RemotePath, backupName);
            if (!client.Exists(remoteBackupPath))
                throw new InvalidOperationException($"Backup not found on SFTP server: {remoteBackupPath}");

            var remoteFiles = client.ListDirectory(remoteBackupPath).Where(f => f.IsRegularFile).ToList();
            if (remoteFiles.Count == 0)
                throw new InvalidOperationException($"No backup files found in remote path {remoteBackupPath}");

            foreach (var file in remoteFiles)
            {
                var isArchive = IsArchive(file.Name);
                // Archives live next to the backup directory locally, as the backup command leaves them.
                var localPath = Path.Combine(isArchive ? localRoot : localBackupPath, file.Name);
                if (isArchive)
                    archive = localPath;

                using (var fileStream = new FileStream(localPath, FileMode.Create, FileAccess.Write))
                {
                    client.DownloadFile(file.FullName, fileStream);
                }
                _logger.Information("Downloaded {FileName} from {RemotePath}", file.Name, file.FullName);
            }

            client.Disconnect();
        }

        if (archive != null)
        {
            // .zip entries are flat; .tar.gz entries are prefixed with the backup directory name.
            var target = archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? localBackupPath : localRoot;
            await _compressionService.ExtractArchiveAsync(archive, target);
            _logger.Information("Extracted {Archive}", archive);
        }

        if (!await _verifyService.VerifyBackupAsync(configPath, backupName))
            throw new InvalidOperationException($"Downloaded backup {backupName} failed integrity verification");

        _logger.Information("SFTP download completed successfully to {LocalPath}", localBackupPath);
    }

    public async Task<int> PruneRemoteBackupsAsync(string configPath, bool dryRun = false)
    {
        var config = await _configService.LoadConfigurationAsync(configPath);
        ValidateSftpConfig(config.Sftp);

        var cutoff = DateTime.UtcNow.AddDays(-config.Retention.RemoteDays);
        _logger.Information("Remote retention: keep backups from last {Days} days (cutoff: {CutoffDate})",
            config.Retention.RemoteDays, cutoff);

        using var client = CreateSftpClient(config.Sftp);
        client.Connect();

        if (!client.Exists(config.Sftp.RemotePath))
            return 0;

        var deleted = 0;
        foreach (var entry in client.ListDirectory(config.Sftp.RemotePath))
        {
            // Directories are the current layout; loose archives in the root are the old layout.
            var name = entry.IsDirectory ? entry.Name : StripArchiveExtension(entry.Name);
            if (name == null || !DateTime.TryParseExact(name, "yyyyMMdd_HHmmss", null,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var createdAt))
                continue;
            if (createdAt >= cutoff)
                continue;

            Console.WriteLine($"  [remote] {entry.Name} ({createdAt:yyyy-MM-dd HH:mm:ss})");
            if (!dryRun)
            {
                if (entry.IsDirectory)
                    DeleteRemoteDirectory(client, entry.FullName);
                else
                    client.DeleteFile(entry.FullName);
                _logger.Information("Deleted remote backup {RemotePath}", entry.FullName);
            }
            deleted++;
        }

        client.Disconnect();
        return deleted;
    }

    private static string? FindLocalArchive(string parentDir, string backupName) =>
        new[] { ".zip", ".tar.gz" }
            .Select(ext => Path.Combine(parentDir, backupName + ext))
            .FirstOrDefault(File.Exists);

    private static bool IsArchive(string fileName) => StripArchiveExtension(fileName) != null;

    private static string? StripArchiveExtension(string fileName)
    {
        if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return fileName[..^4];
        if (fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return fileName[..^7];
        return null;
    }

    private static string RemoteCombine(string a, string b) => a.TrimEnd('/') + "/" + b;

    private void DeleteRemoteDirectory(SftpClient client, string path)
    {
        foreach (var entry in client.ListDirectory(path))
        {
            if (entry.Name is "." or "..")
                continue;
            if (entry.IsDirectory)
                DeleteRemoteDirectory(client, entry.FullName);
            else
                client.DeleteFile(entry.FullName);
        }
        client.DeleteDirectory(path);
    }

    private SftpClient CreateSftpClient(SftpConfig config)
    {
        var connectionInfo = config.Authentication?.ToLower() switch
        {
            "key" => CreateKeyAuthenticationInfo(config),
            "password" => CreatePasswordAuthenticationInfo(config),
            _ => throw new InvalidOperationException($"Unknown authentication method: {config.Authentication}. Supported: 'key', 'password'")
        };

        return new SftpClient(connectionInfo);
    }

    private ConnectionInfo CreateKeyAuthenticationInfo(SftpConfig config)
    {
        var privateKeyFile = new PrivateKeyFile(
            ExpandPath(config.PrivateKey),
            config.Username);

        var methods = new List<AuthenticationMethod>
        {
            new PrivateKeyAuthenticationMethod(config.Username, privateKeyFile)
        };

        return new ConnectionInfo(
            config.Host,
            config.Port,
            config.Username,
            methods.ToArray());
    }

    private ConnectionInfo CreatePasswordAuthenticationInfo(SftpConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Password))
            throw new InvalidOperationException("Password is required when using password authentication");

        var methods = new List<AuthenticationMethod>
        {
            new PasswordAuthenticationMethod(config.Username, config.Password)
        };

        return new ConnectionInfo(
            config.Host,
            config.Port,
            config.Username,
            methods.ToArray());
    }

    private void ValidateSftpConfig(SftpConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Host))
            throw new InvalidOperationException("SFTP host is not configured");

        if (string.IsNullOrWhiteSpace(config.Username))
            throw new InvalidOperationException("SFTP username is not configured");

        if (string.IsNullOrWhiteSpace(config.RemotePath))
            throw new InvalidOperationException("SFTP remote path is not configured");

        var authMethod = config.Authentication?.ToLower() ?? "key";

        if (authMethod == "key")
        {
            if (string.IsNullOrWhiteSpace(config.PrivateKey))
                throw new InvalidOperationException("SFTP private key path is not configured");

            var expandedKeyPath = ExpandPath(config.PrivateKey);
            if (!File.Exists(expandedKeyPath))
                throw new InvalidOperationException($"Private key file not found: {expandedKeyPath}");
        }
        else if (authMethod == "password")
        {
            if (string.IsNullOrWhiteSpace(config.Password))
                throw new InvalidOperationException("SFTP password is not configured");
        }
        else
        {
            throw new InvalidOperationException($"Unknown authentication method: {config.Authentication}. Supported: 'key', 'password'");
        }
    }

    private void EnsureRemoteDirectory(SftpClient client, string remotePath)
    {
        // Exists() returns false only for "not found"; permission and connection errors propagate.
        var current = remotePath.StartsWith('/') ? "" : ".";
        foreach (var part in remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            if (!client.Exists(current))
            {
                client.CreateDirectory(current);
                _logger.Debug("Created remote directory {Path}", current);
            }
        }
    }

    private string ExpandPath(string path)
    {
        if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        return Path.GetFullPath(path);
    }
}
