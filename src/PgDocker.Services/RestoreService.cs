namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Serilog;

public class RestoreService : IRestoreService
{
    private readonly IBackupLocatorService _backupLocator;
    private readonly IVerifyService _verifyService;
    private readonly IManifestService _manifestService;
    private readonly IDockerService _dockerService;
    private readonly IConfigurationService _configService;
    private readonly IVolumeService _volumeService;
    private readonly ILogger _logger;

    public RestoreService(
        IBackupLocatorService backupLocator,
        IVerifyService verifyService,
        IManifestService manifestService,
        IDockerService dockerService,
        IConfigurationService configService,
        IVolumeService volumeService,
        ILogger logger)
    {
        _backupLocator = backupLocator;
        _verifyService = verifyService;
        _manifestService = manifestService;
        _dockerService = dockerService;
        _configService = configService;
        _volumeService = volumeService;
        _logger = logger;
    }

    public async Task ExecuteRestoreAsync(string configPath, string backupName, string? databaseName = null, bool clean = false, bool yes = false,
        IReadOnlyList<string>? destinations = null, string? restoreAs = null, bool safetyBackup = true, bool restoreVolumes = true)
    {
        var startTime = DateTime.UtcNow;

        _logger.Information("Starting restore for backup: {BackupName}", backupName);

        var config = await _configService.LoadConfigurationAsync(configPath);
        var sourceKey = config.Postgres.Key;

        if (restoreAs != null && !SafeName.IsMatch(restoreAs))
            throw new InvalidOperationException($"Invalid database name '{restoreAs}': use letters, digits, '_' or '-'");

        // Verify once, restore many times.
        _logger.Information("Verifying backup integrity");
        if (!await _verifyService.VerifyBackupAsync(configPath, backupName))
            throw new InvalidOperationException("Backup verification failed");

        var backupDir = await _backupLocator.ResolveBackupDirectoryAsync(config.Backup.Path, backupName);
        var manifest = await _manifestService.ReadManifestAsync(backupDir);

        if (!string.IsNullOrEmpty(databaseName) && manifest.Databases.All(d => d.Name != databaseName))
            throw new InvalidOperationException(
                $"Database '{databaseName}' is not in backup {backupName}. It has: {string.Join(", ", manifest.Databases.Select(d => d.Name))}");

        var databasesToRestore = string.IsNullOrEmpty(databaseName)
            ? manifest.Databases.Select(d => d.Name).ToList()
            : new List<string> { databaseName };

        if (restoreAs != null && databasesToRestore.Count != 1)
            throw new InvalidOperationException(
                $"--as needs a single database, but the backup has {databasesToRestore.Count}; choose one with -d");

        // Volumes go with a full restore only: -d and --as pick one database.
        var volumes = restoreVolumes && string.IsNullOrEmpty(databaseName) && restoreAs == null
            ? manifest.Volumes
            : new List<VolumeEntry>();

        // No --to: back into the container the backup came from, local or on its host.
        var targets = destinations is { Count: > 0 } ? destinations.Distinct().ToList() : new List<string> { sourceKey };

        // One failing destination must not stop the others.
        var failures = new List<string>();
        foreach (var destination in targets)
        {
            try
            {
                var (docker, containerName) = ResolveDestination(destination, config.Hosts);
                var sameContainer = destination == sourceKey;
                var configuredUser = sameContainer ? config.Postgres.Username : "";
                // Safety dumps sit beside the container folders: <backup root>/_safety/<destination>/
                var safetyDir = safetyBackup
                    ? Path.Combine(BackupRoot(config), "_safety", destination.Replace(':', '_'))
                    : null;
                // Checked before any database is touched: a volume with data is only replaced with --clean.
                await CheckVolumesAsync(docker, volumes, config.Backup.VolumeImage, clean, destination);
                await RestoreIntoAsync(docker, containerName, configuredUser, sameContainer, backupDir, manifest,
                    databasesToRestore, restoreAs, restoreGlobals: sameContainer && string.IsNullOrEmpty(databaseName), clean, safetyDir);
                await RestoreVolumesAsync(docker, volumes, config.Backup.VolumeImage, backupDir, safetyDir);
                var restored = databasesToRestore.Select(db => restoreAs ?? db).Concat(volumes.Select(v => $"volume {v.Name}"));
                Console.WriteLine($"✓ {destination}: restored {string.Join(", ", restored)}");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Restore into {Container} failed", destination);
                Console.Error.WriteLine($"✗ {destination}: {ex.Message}");
                failures.Add(destination);
            }
        }

        var duration = DateTime.UtcNow - startTime;
        if (failures.Count > 0)
            throw new InvalidOperationException(
                $"Restore failed in {failures.Count} of {targets.Count} destination(s): {string.Join(", ", failures)}");

        _logger.Information("Restore completed successfully in {Duration}ms", duration.TotalMilliseconds);
    }

    private static readonly System.Text.RegularExpressions.Regex SafeName = new("^[A-Za-z0-9_-]+$");

    private async Task CheckVolumesAsync(IDockerService docker, List<VolumeEntry> volumes, string image, bool clean, string destination)
    {
        if (clean)
            return;
        foreach (var volume in volumes)
            if (await _volumeService.ExistsAsync(docker, volume.Name) && !await _volumeService.IsEmptyAsync(docker, volume.Name, image))
                throw new InvalidOperationException(
                    $"Volume {volume.Name} on {destination} already has files. Use --clean to replace them, or --no-volumes to leave it");
    }

    private async Task RestoreVolumesAsync(IDockerService docker, List<VolumeEntry> volumes, string image, string backupDir, string? safetyDir)
    {
        foreach (var volume in volumes)
        {
            var file = Path.Combine(backupDir, volume.File);
            if (!File.Exists(file))
                throw new FileNotFoundException($"{volume.File} not found in backup");

            var hasFiles = await _volumeService.ExistsAsync(docker, volume.Name) && !await _volumeService.IsEmptyAsync(docker, volume.Name, image);
            // As with databases: what --clean replaces is saved first, and nothing is wiped if that fails.
            if (hasFiles && safetyDir != null)
            {
                Directory.CreateDirectory(safetyDir);
                var safetyPath = Path.Combine(safetyDir, $"{volume.Name}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{VolumeEntry.Extension}");
                await _volumeService.BackupAsync(docker, volume.Name, image, safetyPath);
                Console.WriteLine($"  safety backup of volume {volume.Name} before replacing it: {safetyPath}");
            }

            _logger.Information("Restoring volume {Volume}", volume.Name);
            await _volumeService.RestoreAsync(docker, volume.Name, image, file, wipe: hasFiles);
        }
    }

    // backup.path before it was scoped to "<container>" or "<host>/<container>".
    private static string BackupRoot(PgDockerConfig config)
    {
        var root = Path.GetFullPath(config.Backup.Path);
        foreach (var _ in config.Postgres.Folder.Split('/'))
            root = Path.GetDirectoryName(root)!;
        return root;
    }

    // "container" = local Docker; "host:container" = the Docker engine named "host" under hosts: in the config.
    private (IDockerService Docker, string Container) ResolveDestination(string destination, Dictionary<string, string> hosts)
    {
        var colon = destination.IndexOf(':');
        if (colon < 0)
            return (_dockerService, destination);

        var hostName = destination[..colon];
        var container = destination[(colon + 1)..];
        if (container.Length == 0)
            throw new InvalidOperationException($"Destination '{destination}' has no container after ':'");
        if (!hosts.TryGetValue(hostName, out var dockerHost))
            throw new InvalidOperationException(hosts.Count == 0
                ? $"Host '{hostName}' is not configured: add it under 'hosts:' in the config"
                : $"Host '{hostName}' is not configured. Configured: {string.Join(", ", hosts.Keys)}");

        return (_dockerService.ForHost(dockerHost), container);
    }

    private async Task RestoreIntoAsync(IDockerService docker, string containerName, string configuredUser, bool sameContainer, string backupDir,
        BackupManifest manifest, List<string> databases, string? restoreAs, bool restoreGlobals, bool clean, string? safetyDir)
    {
        if (!await docker.ContainerIsRunningAsync(containerName))
            throw new InvalidOperationException($"Container {containerName} is not running");

        var username = string.IsNullOrWhiteSpace(configuredUser)
            ? await docker.GetPostgresUserAsync(containerName)
            : configuredUser;

        // Roles (globals.sql) only go back to the container they came from: copying them elsewhere
        // would leak the source's users and passwords into other environments.
        if (restoreGlobals)
        {
            var globalsPath = Path.Combine(backupDir, "globals.sql");
            if (File.Exists(globalsPath))
            {
                _logger.Information("Restoring global objects into {Container}", containerName);
                using var fileStream = File.OpenRead(globalsPath);
                await docker.ExecuteCommandWithInputAsync(containerName, "psql", new[] { "-U", username, "-d", "postgres" }, fileStream);
            }
        }

        foreach (var sourceDb in databases)
        {
            var db = restoreAs ?? sourceDb;
            _logger.Information("Restoring database {Source} into {Container} as {Database}", sourceDb, containerName, db);

            var dbExists = await DatabaseExistsAsync(docker, containerName, username, db);
            if (dbExists && !clean)
                throw new InvalidOperationException($"Database '{db}' already exists. Use --clean to drop and recreate it.");

            // For dropping, use template1 if dropping postgres, otherwise postgres
            var adminDb = db.Equals("postgres", StringComparison.OrdinalIgnoreCase) ? "template1" : "postgres";

            if (dbExists)
            {
                // A typo in --to must not cost data: dump what is about to be dropped. If this fails, nothing is dropped.
                if (safetyDir != null)
                {
                    Directory.CreateDirectory(safetyDir);
                    var safetyPath = Path.Combine(safetyDir, $"{db}_{DateTime.UtcNow:yyyyMMdd_HHmmss}.dump");
                    await docker.ExecuteCommandToFileAsync(containerName, "pg_dump", new[] { "-U", username, "-Fc", db }, safetyPath);
                    _logger.Information("Safety backup of {Database} in {Container}: {Path}", db, containerName, safetyPath);
                    Console.WriteLine($"  safety backup of {db} before dropping it: {safetyPath}");
                }

                _logger.Information("Terminating all connections to database {Database}", db);
                await TerminateAllConnectionsAsync(docker, containerName, username, adminDb, db);

                _logger.Information("Dropping existing database {Database}", db);
                await docker.ExecuteCommandAndGetOutputAsync(containerName, "psql",
                    new[] { "-U", username, "-d", adminDb, "-c", $"DROP DATABASE IF EXISTS \"{db}\"" });
            }

            _logger.Information("Creating database {Database}", db);
            await docker.ExecuteCommandAndGetOutputAsync(containerName, "psql",
                new[] { "-U", username, "-d", adminDb, "-c", $"CREATE DATABASE \"{db}\"" });

            var dumpFile = manifest.Databases.FirstOrDefault(d => d.Name == sourceDb)?.File;
            var dumpPath = dumpFile == null ? null : Path.Combine(backupDir, dumpFile);
            if (dumpPath == null || !File.Exists(dumpPath))
                throw new FileNotFoundException($"Dump for database '{sourceDb}' not found in backup");

            // In another container the source's roles don't exist: objects are owned by the destination's user.
            var restoreArgs = sameContainer
                ? new[] { "-U", username, "-d", db, "-Fc" }
                : new[] { "-U", username, "-d", db, "-Fc", "--no-owner", "--no-acl" };

            using var dumpStream = File.OpenRead(dumpPath);
            await docker.ExecuteCommandWithInputAsync(containerName, "pg_restore", restoreArgs, dumpStream);
        }
    }

    private async Task<bool> DatabaseExistsAsync(IDockerService docker, string containerName, string username, string databaseName)
    {
        try
        {
            var output = await docker.ExecuteCommandAndGetOutputAsync(
                containerName,
                "psql",
                new[] { "-U", username, "-d", "postgres", "-tAc", $"SELECT 1 FROM pg_database WHERE datname='{databaseName}'" }
            );
            return !string.IsNullOrWhiteSpace(output);
        }
        catch
        {
            return false;
        }
    }

    private async Task TerminateAllConnectionsAsync(IDockerService docker, string containerName, string username, string adminDb, string targetDatabase)
    {
        try
        {
            var sql = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{targetDatabase}' AND pid <> pg_backend_pid()";
            await docker.ExecuteCommandAndGetOutputAsync(
                containerName,
                "psql",
                new[] { "-U", username, "-d", adminDb, "-c", sql }
            );
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to terminate connections to database {Database}, will attempt drop anyway", targetDatabase);
        }
    }
}
