namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Serilog;

/// <summary>
/// Remote copies on every enabled destination. Decides which files go up (the archive, or the loose
/// files, or only the encrypted archive) and, on download, where each one goes and how to open it.
/// The destinations (SFTP, S3) only move files.
/// </summary>
public class RemoteStorageService : IRemoteStorageService
{
    private readonly IConfigurationService _configService;
    private readonly ICompressionService _compressionService;
    private readonly IVerifyService _verifyService;
    private readonly IReadOnlyList<IRemoteStore> _stores;
    private readonly ILogger _logger;

    public RemoteStorageService(
        IConfigurationService configService,
        ICompressionService compressionService,
        IVerifyService verifyService,
        IEnumerable<IRemoteStore> stores,
        ILogger logger)
    {
        _configService = configService;
        _compressionService = compressionService;
        _verifyService = verifyService;
        _stores = stores.ToList();
        _logger = logger;
    }

    public IReadOnlyList<string> EnabledStores(PgDockerConfig config) =>
        _stores.Where(s => s.IsEnabled(config)).Select(s => s.Name).ToList();

    public string ResolveStore(PgDockerConfig config, string? store)
    {
        var enabled = EnabledStores(config);
        if (enabled.Count == 0)
            throw new InvalidOperationException("No remote destination is enabled: set sftp.enabled or s3.enabled to true");
        if (store != null)
        {
            if (_stores.All(s => s.Name != store))
                throw new InvalidOperationException($"Unknown remote destination '{store}'. Use: {string.Join(", ", _stores.Select(s => s.Name))}");
            if (!enabled.Contains(store))
                throw new InvalidOperationException($"Remote destination '{store}' is not enabled in the configuration");
            return store;
        }
        // S3 first: when both are on, it is usually the one next to the servers.
        return enabled.Contains("s3") ? "s3" : enabled[0];
    }

    private IRemoteStore Store(string name) => _stores.First(s => s.Name == name);

    public async Task UploadBackupAsync(string backupPath, string? configPath = null)
    {
        configPath ??= "pgdocker.yml";
        var config = await _configService.LoadConfigurationAsync(configPath);
        var stores = _stores.Where(s => s.IsEnabled(config)).ToList();
        if (stores.Count == 0)
            throw new InvalidOperationException("No remote destination is enabled: set sftp.enabled or s3.enabled to true");
        foreach (var store in stores)
            store.Validate(config);

        var backupName = new DirectoryInfo(backupPath).Name;
        var archive = FindLocalArchive(Path.GetDirectoryName(Path.GetFullPath(backupPath))!, backupName);

        var plainFiles = new List<string>();
        if (archive != null)
            plainFiles.Add(archive);
        else
            plainFiles.AddRange(Directory.GetFiles(backupPath).Where(f =>
                f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".dump", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(VolumeEntry.Extension, StringComparison.OrdinalIgnoreCase)));
        foreach (var metaFile in new[] { "manifest.json", "sha256.txt" })
        {
            var path = Path.Combine(backupPath, metaFile);
            if (File.Exists(path))
                plainFiles.Add(path);
        }

        // Encrypted: only the .enc goes up. manifest.json and sha256.txt travel inside the archive,
        // so nothing readable (database names included) is left remotely. Encrypted once for all destinations.
        string? encrypted = null;
        if (stores.Any(s => s.Encrypts(config)))
        {
            if (archive == null)
                throw new InvalidOperationException("Encryption needs backup.compression: true (the archive is what gets encrypted)");
            encrypted = archive + BackupCrypto.Extension;
            BackupCrypto.EncryptFile(archive, encrypted, BackupCrypto.PassphraseFromEnvironment());
        }

        // One failing destination must not stop the others.
        var failures = new List<string>();
        try
        {
            foreach (var store in stores)
            {
                _logger.Information("Uploading {Backup} to {Destination}", backupName, store.Describe(config));
                try
                {
                    await store.UploadAsync(config, backupName, store.Encrypts(config) ? new[] { encrypted! } : plainFiles);
                    _logger.Information("Upload to {Store} completed", store.Name);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Upload to {Store} failed", store.Name);
                    failures.Add($"{store.Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            if (encrypted != null)
                File.Delete(encrypted);
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join("; ", failures));
    }

    public async Task DownloadBackupAsync(string backupName, string? configPath = null, string? store = null)
    {
        configPath ??= "pgdocker.yml";
        var config = await _configService.LoadConfigurationAsync(configPath);
        var remote = Store(ResolveStore(config, store));
        remote.Validate(config);

        _logger.Information("Downloading {Backup} from {Destination}", backupName, remote.Describe(config));

        var localRoot = config.Backup.Path;
        var localBackupPath = Path.Combine(localRoot, backupName);
        Directory.CreateDirectory(localBackupPath);
        string? archive = null;

        var files = await remote.ListFilesAsync(config, backupName);
        if (files.Count == 0)
            throw new InvalidOperationException($"No backup files found for {backupName} in {remote.Describe(config)}");

        foreach (var file in files)
        {
            var isEncrypted = file.Name.EndsWith(BackupCrypto.Extension, StringComparison.OrdinalIgnoreCase);
            var plainName = isEncrypted ? file.Name[..^BackupCrypto.Extension.Length] : file.Name;
            var isArchive = IsBackupArchive(plainName, backupName);
            // Archives live next to the backup directory locally, as the backup command leaves them.
            var localDir = isArchive ? localRoot : localBackupPath;
            var localPath = Path.Combine(localDir, file.Name);

            await remote.DownloadAsync(config, backupName, file.Name, localPath);

            if (isEncrypted)
            {
                var plainPath = Path.Combine(localDir, plainName);
                try
                {
                    BackupCrypto.DecryptFile(localPath, plainPath, BackupCrypto.PassphraseFromEnvironment());
                }
                finally
                {
                    File.Delete(localPath);
                }
                localPath = plainPath;
            }

            if (isArchive)
                archive = localPath;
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

        _logger.Information("Download completed successfully to {LocalPath}", localBackupPath);
    }

    public async Task<int> PruneRemoteBackupsAsync(string configPath, bool dryRun = false)
    {
        var config = await _configService.LoadConfigurationAsync(configPath);
        var cutoff = DateTime.UtcNow.AddDays(-config.Retention.RemoteDays);
        _logger.Information("Remote retention: keep backups from last {Days} days (cutoff: {CutoffDate})",
            config.Retention.RemoteDays, cutoff);

        var deleted = 0;
        var failures = new List<string>();
        foreach (var store in _stores.Where(s => s.IsEnabled(config)))
        {
            try
            {
                store.Validate(config);
                deleted += await store.PruneAsync(config, cutoff, dryRun);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Remote retention on {Store} failed", store.Name);
                failures.Add($"{store.Name}: {ex.Message}");
            }
        }
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join("; ", failures));
        return deleted;
    }

    public async Task<List<RemoteBackup>> ListRemoteBackupsAsync(string configPath, string? store = null)
    {
        var config = await _configService.LoadConfigurationAsync(configPath);
        var remote = Store(ResolveStore(config, store));
        remote.Validate(config);
        return await remote.ListBackupsAsync(config);
    }

    private static string? FindLocalArchive(string parentDir, string backupName) =>
        new[] { ".zip", ".tar.gz" }
            .Select(ext => Path.Combine(parentDir, backupName + ext))
            .FirstOrDefault(File.Exists);

    // Only <backupName>.zip|.tar.gz is the backup's archive: volume files are .tar.gz too.
    public static bool IsBackupArchive(string fileName, string backupName) =>
        fileName.Equals(backupName + ".zip", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals(backupName + ".tar.gz", StringComparison.OrdinalIgnoreCase);

    public static string? StripArchiveExtension(string fileName)
    {
        if (fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return fileName[..^4];
        if (fileName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return fileName[..^7];
        return null;
    }
}
