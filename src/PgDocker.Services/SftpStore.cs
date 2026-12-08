namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Renci.SshNet;
using Serilog;
using System.Globalization;

/// <summary>
/// Remote copies on an SFTP server. Layout: &lt;remotePath&gt;/&lt;backupName&gt;/ holds manifest.json,
/// sha256.txt and either the archive or the loose files (or only the .enc when encrypted).
/// </summary>
public class SftpStore : IRemoteStore
{
    private readonly ILogger _logger;

    public SftpStore(ILogger logger) => _logger = logger;

    public string Name => "sftp";
    public bool IsEnabled(PgDockerConfig config) => config.Sftp.Enabled;
    public bool Encrypts(PgDockerConfig config) => config.Sftp.Encrypt;
    public string Describe(PgDockerConfig config) => $"sftp {config.Sftp.Username}@{config.Sftp.Host}:{config.Sftp.RemotePath}";

    public Task UploadAsync(PgDockerConfig config, string backupName, IReadOnlyList<string> files)
    {
        var remoteBackupDir = RemoteCombine(config.Sftp.RemotePath, backupName);
        using var client = ConnectSftp(config.Sftp);
        EnsureRemoteDirectory(client, remoteBackupDir);

        foreach (var file in files)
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
                    // SSH.NET's message doesn't name the file; the CLI logs this once.
                    throw new InvalidOperationException($"Failed to upload {fileName} to {remotePath}: {ex.Message}", ex);
                }
            }

            var remoteSize = client.GetAttributes(remotePath).Size;
            if (remoteSize != fileSize)
                throw new InvalidOperationException(
                    $"Remote size mismatch for {remotePath}: local {fileSize} bytes, remote {remoteSize} bytes");

            _logger.Information("Uploaded {FileName} ({SizeKB}KB) to {RemotePath}", fileName, fileSize / 1024, remotePath);
        }

        client.Disconnect();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteFile>> ListFilesAsync(PgDockerConfig config, string backupName)
    {
        using var client = ConnectSftp(config.Sftp);
        var remoteBackupPath = RemoteCombine(config.Sftp.RemotePath, backupName);
        if (!client.Exists(remoteBackupPath))
            throw new InvalidOperationException($"Backup not found on SFTP server: {remoteBackupPath}");

        IReadOnlyList<RemoteFile> files = client.ListDirectory(remoteBackupPath)
            .Where(f => f.IsRegularFile)
            .Select(f => new RemoteFile(f.Name, f.Length))
            .ToList();
        client.Disconnect();
        return Task.FromResult(files);
    }

    public Task DownloadAsync(PgDockerConfig config, string backupName, string fileName, string localPath)
    {
        using var client = ConnectSftp(config.Sftp);
        var remotePath = RemoteCombine(RemoteCombine(config.Sftp.RemotePath, backupName), fileName);
        using (var fileStream = new FileStream(localPath, FileMode.Create, FileAccess.Write))
            client.DownloadFile(remotePath, fileStream);
        _logger.Information("Downloaded {FileName} from {RemotePath}", fileName, remotePath);
        client.Disconnect();
        return Task.CompletedTask;
    }

    public Task<List<RemoteBackup>> ListBackupsAsync(PgDockerConfig config)
    {
        using var client = ConnectSftp(config.Sftp);
        var backups = new List<RemoteBackup>();
        if (client.Exists(config.Sftp.RemotePath))
        {
            foreach (var dir in client.ListDirectory(config.Sftp.RemotePath))
            {
                if (!dir.IsDirectory || !TryParseBackupName(dir.Name, out var createdAt))
                    continue;
                var files = client.ListDirectory(dir.FullName).Where(f => f.IsRegularFile).ToList();
                backups.Add(new RemoteBackup(dir.Name, createdAt, files.Sum(f => f.Length),
                    files.Any(f => f.Name.EndsWith(BackupCrypto.Extension, StringComparison.OrdinalIgnoreCase))));
            }
        }
        client.Disconnect();
        return Task.FromResult(backups.OrderByDescending(b => b.CreatedAt).ToList());
    }

    public Task<int> PruneAsync(PgDockerConfig config, DateTime cutoff, bool dryRun)
    {
        using var client = ConnectSftp(config.Sftp);
        if (!client.Exists(config.Sftp.RemotePath))
            return Task.FromResult(0);

        var deleted = 0;
        foreach (var entry in client.ListDirectory(config.Sftp.RemotePath))
        {
            // Directories are the current layout; loose archives in the root are the old layout.
            var name = entry.IsDirectory ? entry.Name : RemoteStorageService.StripArchiveExtension(entry.Name);
            if (name == null || !TryParseBackupName(name, out var createdAt) || createdAt >= cutoff)
                continue;

            Console.WriteLine($"  [sftp] {entry.Name} ({createdAt:yyyy-MM-dd HH:mm:ss})");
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
        return Task.FromResult(deleted);
    }

    public static bool TryParseBackupName(string name, out DateTime createdAt) =>
        DateTime.TryParseExact(name, "yyyyMMdd_HHmmss", null,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out createdAt);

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

    /// <summary>Connects only if the server's host key is trusted (pinned fingerprint or known_hosts).</summary>
    private SftpClient ConnectSftp(SftpConfig config)
    {
        var connectionInfo = config.Authentication?.ToLower() switch
        {
            "key" => CreateKeyAuthenticationInfo(config),
            "password" => CreatePasswordAuthenticationInfo(config),
            _ => throw new InvalidOperationException($"Unknown authentication method: {config.Authentication}. Supported: 'key', 'password'")
        };

        var client = new SftpClient(connectionInfo);
        var knownHosts = string.IsNullOrWhiteSpace(config.KnownHostsFile)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts")
            : ExpandPath(config.KnownHostsFile);
        string? rejected = null;

        client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = HostKeyVerifier.IsTrusted(config.Host, config.Port, e.HostKeyName, e.HostKey,
                config.HostKeyFingerprint, knownHosts);
            if (!e.CanTrust)
                rejected = $"{e.HostKeyName} {HostKeyVerifier.Fingerprint(e.HostKey)}";
        };

        try
        {
            client.Connect();
        }
        catch (Exception ex) when (rejected != null)
        {
            client.Dispose();
            throw new InvalidOperationException(
                $"Host key of {config.Host}:{config.Port} is not trusted ({rejected}). " +
                (string.IsNullOrWhiteSpace(config.HostKeyFingerprint)
                    ? $"Connect once with 'ssh -p {config.Port} {config.Username}@{config.Host}' to add it to {knownHosts}, " +
                      "or set sftp.hostKeyFingerprint after checking it on the server (ssh-keygen -lf /etc/ssh/ssh_host_*_key.pub)."
                    : "It does not match sftp.hostKeyFingerprint: the server key changed or this is not the expected server."), ex);
        }

        _logger.Information("Connected to SFTP server {Host}:{Port}", config.Host, config.Port);
        return client;
    }

    private ConnectionInfo CreateKeyAuthenticationInfo(SftpConfig config)
    {
        var privateKeyFile = new PrivateKeyFile(ExpandPath(config.PrivateKey), config.Username);
        return new ConnectionInfo(config.Host, config.Port, config.Username,
            new PrivateKeyAuthenticationMethod(config.Username, privateKeyFile));
    }

    private ConnectionInfo CreatePasswordAuthenticationInfo(SftpConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.Password))
            throw new InvalidOperationException("Password is required when using password authentication");
        return new ConnectionInfo(config.Host, config.Port, config.Username,
            new PasswordAuthenticationMethod(config.Username, config.Password));
    }

    public void Validate(PgDockerConfig pgConfig)
    {
        var config = pgConfig.Sftp;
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

    private static string ExpandPath(string path)
    {
        if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
            path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
        return Path.GetFullPath(path);
    }
}
