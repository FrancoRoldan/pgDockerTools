namespace PgDocker.Core;

/// <summary>The local backup was created, but a later step (SFTP upload or retention) failed.</summary>
public class PostBackupStepException : Exception
{
    public string BackupPath { get; }
    public ExitCode ExitCode { get; }

    public PostBackupStepException(string backupPath, ExitCode exitCode, string message, Exception inner)
        : base(message, inner)
    {
        BackupPath = backupPath;
        ExitCode = exitCode;
    }
}
