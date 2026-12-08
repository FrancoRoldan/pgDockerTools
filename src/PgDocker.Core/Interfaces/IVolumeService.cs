namespace PgDocker.Core.Interfaces;

/// <summary>
/// Docker volumes as tar.gz, read and written by a throwaway container (backup.volumeImage) through
/// the given Docker engine, so volumes on other hosts work the same as local ones.
/// </summary>
public interface IVolumeService
{
    Task<bool> ExistsAsync(IDockerService docker, string volume);
    /// <summary>True when the volume has no files (a fresh one, as compose creates it).</summary>
    Task<bool> IsEmptyAsync(IDockerService docker, string volume, string image);
    /// <summary>Streams the volume's contents into a .tar.gz file.</summary>
    Task BackupAsync(IDockerService docker, string volume, string image, string outputPath);
    /// <summary>Creates the volume if missing, optionally empties it, and extracts the .tar.gz into it.</summary>
    Task RestoreAsync(IDockerService docker, string volume, string image, string inputPath, bool wipe);
}
