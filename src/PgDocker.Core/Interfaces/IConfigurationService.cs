namespace PgDocker.Core.Interfaces;

using Models;

public interface IConfigurationService
{
    /// <summary>Container that LoadConfigurationAsync is scoped to; null = the only one configured.</summary>
    string? Target { get; set; }

    /// <summary>Loads the config scoped to <see cref="Target"/>: its Postgres, backup folder and remote folder.</summary>
    Task<PgDockerConfig> LoadConfigurationAsync(string configPath);

    Task<IReadOnlyList<PostgresConfig>> LoadTargetsAsync(string configPath);

    /// <summary>The whole file, not scoped to any container (for alerts, hosts, the target list).</summary>
    Task<PgDockerConfig> LoadSharedConfigurationAsync(string configPath);
    void ValidateConfiguration(PgDockerConfig config);
}
