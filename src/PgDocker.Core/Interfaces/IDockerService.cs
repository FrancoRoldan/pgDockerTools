namespace PgDocker.Core.Interfaces;

public interface IDockerService
{
    /// <summary>Same operations against another Docker engine (a DOCKER_HOST value, e.g. ssh://user@host).</summary>
    IDockerService ForHost(string dockerHost);
    Task<bool> IsDockerAvailableAsync();
    Task<bool> ContainerExistsAsync(string containerName);
    Task<bool> ContainerIsRunningAsync(string containerName);
    /// <summary>POSTGRES_USER of the container, or "postgres" when it is not set.</summary>
    Task<string> GetPostgresUserAsync(string containerName);
    /// <summary>Runs a command in the container and streams its stdout into a file (no buffering in memory).</summary>
    Task ExecuteCommandToFileAsync(string containerName, string command, string[] args, string outputPath);
    /// <summary>Runs a docker CLI command (e.g. run, rm) and returns its stdout.</summary>
    Task<string> RunDockerAsync(params string[] args);
    Task<string> ExecuteCommandAndGetOutputAsync(string containerName, string command, string[] args);
    Task<string> ExecuteCommandWithInputAsync(string containerName, string command, string[] args, Stream inputStream);
}
