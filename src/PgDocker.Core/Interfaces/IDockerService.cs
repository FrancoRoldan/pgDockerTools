namespace PgDocker.Core.Interfaces;

public interface IDockerService
{
    Task<bool> IsDockerAvailableAsync();
    Task<bool> ContainerExistsAsync(string containerName);
    Task<bool> ContainerIsRunningAsync(string containerName);
    /// <summary>POSTGRES_USER of the container, or "postgres" when it is not set.</summary>
    Task<string> GetPostgresUserAsync(string containerName);
    Task<Stream> ExecuteCommandAsync(string containerName, string command, string[] args);
    Task<string> ExecuteCommandAndGetOutputAsync(string containerName, string command, string[] args);
    Task<string> ExecuteCommandWithInputAsync(string containerName, string command, string[] args, Stream inputStream);
}
