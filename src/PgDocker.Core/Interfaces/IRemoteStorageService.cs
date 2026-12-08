namespace PgDocker.Core.Interfaces;

using Models;

/// <summary>
/// The remote copies of backups, on every destination that is enabled (SFTP, S3). Uploads and
/// retention go to all of them; list and download read from one (see <paramref name="store"/>).
/// </summary>
public interface IRemoteStorageService
{
    /// <summary>Names of the enabled destinations ("sftp", "s3"), in the order they are used.</summary>
    IReadOnlyList<string> EnabledStores(PgDockerConfig config);

    Task UploadBackupAsync(string backupPath, string? configPath = null);

    /// <param name="store">"sftp" or "s3"; null = the only one enabled, or s3 when both are.</param>
    Task DownloadBackupAsync(string backupName, string? configPath = null, string? store = null);

    /// <summary>Applies retention.remoteDays on every enabled destination; returns how many were (or would be) deleted.</summary>
    Task<int> PruneRemoteBackupsAsync(string configPath, bool dryRun = false);

    /// <summary>Backups of the current container on one destination, newest first.</summary>
    Task<List<RemoteBackup>> ListRemoteBackupsAsync(string configPath, string? store = null);

    /// <summary>The destination list and download use for <paramref name="store"/>.</summary>
    string ResolveStore(PgDockerConfig config, string? store);
}

public record RemoteBackup(string Name, DateTime CreatedAt, long SizeBytes, bool Encrypted);

public record RemoteFile(string Name, long Size);

/// <summary>One remote destination. Paths are already scoped to the current container by the configuration.</summary>
public interface IRemoteStore
{
    /// <summary>"sftp" or "s3".</summary>
    string Name { get; }
    bool IsEnabled(PgDockerConfig config);
    bool Encrypts(PgDockerConfig config);
    /// <summary>Validates the settings and fails with a message that says what to fix.</summary>
    void Validate(PgDockerConfig config);
    /// <summary>Where the backups go, for messages: "sftp backup@host:/path", "s3://bucket/prefix".</summary>
    string Describe(PgDockerConfig config);

    /// <summary>Uploads to &lt;root&gt;/&lt;backupName&gt;/ and checks each remote size.</summary>
    Task UploadAsync(PgDockerConfig config, string backupName, IReadOnlyList<string> files);
    /// <summary>Files of a backup; throws when the backup is not there.</summary>
    Task<IReadOnlyList<RemoteFile>> ListFilesAsync(PgDockerConfig config, string backupName);
    Task DownloadAsync(PgDockerConfig config, string backupName, string fileName, string localPath);
    Task<List<RemoteBackup>> ListBackupsAsync(PgDockerConfig config);
    /// <summary>Deletes backups created before <paramref name="cutoff"/>; returns how many.</summary>
    Task<int> PruneAsync(PgDockerConfig config, DateTime cutoff, bool dryRun);
}
