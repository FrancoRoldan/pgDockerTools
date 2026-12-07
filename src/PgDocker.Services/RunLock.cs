namespace PgDocker.Services;

/// <summary>
/// Keeps two pgdocker runs that change data (backup, prune, restore, drill) from overlapping,
/// e.g. a scheduled backup and a manual one. The OS releases the lock if the process dies.
/// </summary>
public sealed class RunLock : IDisposable
{
    private readonly FileStream _file;

    private RunLock(FileStream file) => _file = file;

    public static string DefaultPath => Path.Combine(Path.GetTempPath(), "pgdocker.lock");

    /// <returns>null when another run holds the lock.</returns>
    public static RunLock? TryAcquire(string? path = null)
    {
        try
        {
            var file = new FileStream(path ?? DefaultPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            file.SetLength(0);
            using (var writer = new StreamWriter(file, leaveOpen: true))
                writer.Write($"{Environment.ProcessId} {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            file.Flush();
            return new RunLock(file);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}
