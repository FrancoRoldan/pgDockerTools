namespace PgDocker.Core.Interfaces;

public interface ISftpService
{
    Task UploadBackupAsync(string backupPath, string? configPath = null);
    Task DownloadBackupAsync(string backupName, string? configPath = null);
    Task<int> PruneRemoteBackupsAsync(string configPath, bool dryRun = false);
    /// <summary>Backups on the server for the current container, newest first.</summary>
    Task<List<RemoteBackup>> ListRemoteBackupsAsync(string configPath);
}

public record RemoteBackup(string Name, DateTime CreatedAt, long SizeBytes, bool Encrypted);
