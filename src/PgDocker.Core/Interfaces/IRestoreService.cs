namespace PgDocker.Core.Interfaces;

public interface IRestoreService
{
    /// <param name="destinations">Containers to restore into; null or empty = the backup's own container.</param>
    /// <param name="restoreAs">Restore the database under this name instead (needs a single database).</param>
    /// <param name="restoreVolumes">Also restore the Docker volumes of the backup (full restores only).</param>
    /// <param name="safetyBackup">Dump a database before --clean drops it, to &lt;backup root&gt;/_safety/.</param>
    Task ExecuteRestoreAsync(string configPath, string backupName, string? databaseName = null, bool clean = false, bool yes = false,
        IReadOnlyList<string>? destinations = null, string? restoreAs = null, bool safetyBackup = true, bool restoreVolumes = true);
}
