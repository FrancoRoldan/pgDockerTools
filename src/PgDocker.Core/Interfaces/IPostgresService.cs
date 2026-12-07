namespace PgDocker.Core.Interfaces;

public interface IPostgresService
{
    /// <summary>Same queries through another Docker engine (see IDockerService.ForHost).</summary>
    IPostgresService For(IDockerService docker);
    Task<string> GetPostgresVersionAsync(string containerName, string username);
    Task<List<string>> GetDatabaseListAsync(string containerName, string username, List<string> excludeDatabases);
}
