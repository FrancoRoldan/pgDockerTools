namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using Serilog;

/// <summary>
/// Proves a backup restores: starts a throwaway PostgreSQL of the same major version, restores the
/// backup into it, checks every database has its tables, and removes the container whatever happens.
/// </summary>
public class DrillService
{
    private readonly IConfigurationService _configService;
    private readonly IBackupLocatorService _backupLocator;
    private readonly IManifestService _manifestService;
    private readonly IRestoreService _restoreService;
    private readonly IDockerService _docker;
    private readonly ILogger _logger;

    public DrillService(IConfigurationService configService, IBackupLocatorService backupLocator, IManifestService manifestService,
        IRestoreService restoreService, IDockerService docker, ILogger logger)
    {
        _configService = configService;
        _backupLocator = backupLocator;
        _manifestService = manifestService;
        _restoreService = restoreService;
        _docker = docker;
        _logger = logger;
    }

    /// <returns>Tables found per restored database.</returns>
    public async Task<Dictionary<string, int>> RunAsync(string configPath, string backupName)
    {
        var config = await _configService.LoadConfigurationAsync(configPath);
        var backupDir = await _backupLocator.ResolveBackupDirectoryAsync(config.Backup.Path, backupName);
        var manifest = await _manifestService.ReadManifestAsync(backupDir);

        var major = manifest.PostgresVersion.Split('.')[0];
        if (!int.TryParse(major, out _))
            throw new InvalidOperationException($"Unknown PostgreSQL version in manifest: '{manifest.PostgresVersion}'");

        var image = $"postgres:{major}-alpine";
        var container = $"pgdocker-drill-{Guid.NewGuid().ToString()[..8]}";
        _logger.Information("Drill: starting {Image} as {Container}", image, container);

        await _docker.RunDockerAsync("run", "-d", "--name", container,
            "-e", "POSTGRES_PASSWORD=drill", "-e", "POSTGRES_HOST_AUTH_METHOD=trust", image);
        try
        {
            await WaitUntilReadyAsync(container);

            // A fresh container already has a "postgres" database, so --clean; nothing there is worth a safety copy.
            await _restoreService.ExecuteRestoreAsync(configPath, Path.GetFileName(backupDir), clean: true, yes: true,
                destinations: new[] { container }, safetyBackup: false, restoreVolumes: false);

            var tables = new Dictionary<string, int>();
            foreach (var db in manifest.Databases)
            {
                var count = await _docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[]
                {
                    "-U", "postgres", "-d", db.Name, "-tAc",
                    "SELECT count(*) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema')"
                });
                tables[db.Name] = int.Parse(count);
            }
            return tables;
        }
        finally
        {
            try
            {
                await _docker.RunDockerAsync("rm", "-f", "-v", container);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Drill: could not remove {Container}; remove it with 'docker rm -f {Container}'", container, container);
            }
        }
    }

    private async Task WaitUntilReadyAsync(string container)
    {
        // TCP on 127.0.0.1 only answers once the image's init scripts are done and the real server is up;
        // the unix socket already answers during initialization.
        for (var attempt = 0; attempt < 90; attempt++)
        {
            try
            {
                await _docker.ExecuteCommandAndGetOutputAsync(container, "pg_isready", new[] { "-h", "127.0.0.1", "-U", "postgres" });
                return;
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(1000);
            }
        }
        throw new TimeoutException($"Drill container {container} did not become ready in 90 seconds");
    }
}
