namespace PgDocker.Core.Interfaces;

using Models;

public interface IConfigurationService
{
    /// <summary>Container that LoadConfigurationAsync is scoped to; null = the only one configured.</summary>
    string? Target { get; set; }

    /// <summary>Loads the config scoped to <see cref="Target"/>: its Postgres, backup folder and remote folder.</summary>
    Task<PgDockerConfig> LoadConfigurationAsync(string configPath);

    Task<IReadOnlyList<PostgresConfig>> LoadTargetsAsync(string configPath);
    void ValidateConfiguration(PgDockerConfig config);
}
