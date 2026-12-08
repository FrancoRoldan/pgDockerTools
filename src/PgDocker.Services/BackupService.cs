namespace PgDocker.Services;

using PgDocker.Core;
using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Serilog;

public class BackupService : IBackupService
{
    private readonly IDockerService _dockerService;
    private readonly IPostgresService _postgresService;
    private readonly IConfigurationService _configService;
    private readonly IHashService _hashService;
    private readonly IManifestService _manifestService;
    private readonly ICompressionService _compressionService;
    private readonly IRemoteStorageService _remoteStorage;
    private readonly IVolumeService _volumeService;
    private readonly IRetentionService _retentionService;
    private readonly ILogger _logger;

    public BackupService(
        IDockerService dockerService,
        IPostgresService postgresService,
        IConfigurationService configService,
        IHashService hashService,
        IManifestService manifestService,
        ICompressionService compressionService,
        IRemoteStorageService remoteStorage,
        IRetentionService retentionService,
        IVolumeService volumeService,
        ILogger logger)
    {
        _dockerService = dockerService;
        _postgresService = postgresService;
        _configService = configService;
        _hashService = hashService;
        _manifestService = manifestService;
        _compressionService = compressionService;
        _remoteStorage = remoteStorage;
        _volumeService = volumeService;
        _retentionService = retentionService;
        _logger = logger;
    }

    public async Task<string> ExecuteBackupAsync(string configPath, bool upload = false, bool prune = false, string? databaseName = null)
    {
        var startTime = DateTime.UtcNow;

        _logger.Information("Starting backup");

        var config = await _configService.LoadConfigurationAsync(configPath);
        var containerName = config.Postgres.Container;
        // A container with host: is reached through that machine's Docker (e.g. ssh://user@server).
        var docker = config.DockerHostOf(config.Postgres) is { } dockerHost ? _dockerService.ForHost(dockerHost) : _dockerService;
        var postgres = _postgresService.For(docker);
        var backupPath = config.Backup.Path;

        // Ensure backup directory exists
        Directory.CreateDirectory(backupPath);

        // Check Docker availability
        if (!await docker.IsDockerAvailableAsync())
        {
            _logger.Error("Docker is not available");
            throw new InvalidOperationException("Docker is not available");
        }

        _logger.Information("Docker is available");

        // Check container exists and is running
        if (!await docker.ContainerExistsAsync(containerName))
        {
            _logger.Error("Container {Container} does not exist", containerName);
            throw new InvalidOperationException($"Container {containerName} does not exist");
        }

        if (!await docker.ContainerIsRunningAsync(containerName))
        {
            _logger.Error("Container {Container} is not running", containerName);
            throw new InvalidOperationException($"Container {containerName} is not running");
        }

        _logger.Information("Container {Container} is running", containerName);

        var username = string.IsNullOrWhiteSpace(config.Postgres.Username)
            ? await docker.GetPostgresUserAsync(containerName)
            : config.Postgres.Username;

        // Get PostgreSQL version
        var pgVersion = await postgres.GetPostgresVersionAsync(containerName, username);
        _logger.Information("PostgreSQL {Version} detected", pgVersion);

        // Get database list
        var databases = await postgres.GetDatabaseListAsync(
            containerName,
            username,
            config.Backup.ExcludeDatabases
        );

        // Filter to specific database if provided
        if (!string.IsNullOrEmpty(databaseName))
        {
            if (!databases.Contains(databaseName))
                throw new InvalidOperationException($"Database '{databaseName}' not found");
            databases = new List<string> { databaseName };
        }

        _logger.Information("Found {Count} databases", databases.Count);

        // Create backup directory
        var backupDir = Path.Combine(
            backupPath,
            DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")
        );
        Directory.CreateDirectory(backupDir);

        // Backup globals
        _logger.Information("Backing up global objects");
        var globalsPath = Path.Combine(backupDir, "globals.sql");
        await docker.ExecuteCommandToFileAsync(
            containerName, "pg_dumpall", new[] { "-U", username, "--globals-only" }, globalsPath);

        // Backup each database
        var fileHashes = new Dictionary<string, string>();
        foreach (var database in databases)
        {
            _logger.Information("Backing up database {Database}", database);
            var dumpPath = Path.Combine(backupDir, $"{database}.dump");

            await docker.ExecuteCommandToFileAsync(
                containerName, "pg_dump", new[] { "-U", username, "-Fc", database }, dumpPath);
        }

        // Docker volumes (e.g. the app's uploaded files), through the same Docker engine as the container.
        // With -d only that database is backed up.
        var volumeEntries = new List<VolumeEntry>();
        foreach (var volume in string.IsNullOrEmpty(databaseName) ? config.Postgres.Volumes : new List<string>())
        {
            if (!await _volumeService.ExistsAsync(docker, volume))
                throw new InvalidOperationException($"Volume {volume} does not exist (docker volume ls)");
            _logger.Information("Backing up volume {Volume}", volume);
            var entry = new VolumeEntry { Name = volume, File = volume + VolumeEntry.Extension };
            await _volumeService.BackupAsync(docker, volume, config.Backup.VolumeImage, Path.Combine(backupDir, entry.File));
            volumeEntries.Add(entry);
        }

        // Calculate hashes
        _logger.Information("Calculating hashes");
        foreach (var entry in volumeEntries)
        {
            var path = Path.Combine(backupDir, entry.File);
            fileHashes[path] = await _hashService.CalculateFileHashAsync(path);
        }
        var globalsHash = await _hashService.CalculateFileHashAsync(globalsPath);
        fileHashes[globalsPath] = globalsHash;

        foreach (var database in databases)
        {
            var dumpPath = Path.Combine(backupDir, $"{database}.dump");
            var hash = await _hashService.CalculateFileHashAsync(dumpPath);
            fileHashes[dumpPath] = hash;
        }

        // Write manifest
        _logger.Information("Creating manifest");
        var manifest = new BackupManifest
        {
            ToolVersion = ToolVersion,
            CreatedAt = DateTime.UtcNow,
            Container = config.Postgres.Key,
            PostgresVersion = pgVersion,
            Databases = databases.Select(db => new DatabaseEntry
            {
                Name = db,
                File = $"{db}.dump"
            }).ToList(),
            Volumes = volumeEntries
        };

        await _manifestService.WriteManifestAsync(backupDir, manifest);

        // Write SHA256 file
        _logger.Information("Writing SHA256 checksums");
        await _hashService.WriteSha256FileAsync(backupDir, fileHashes);

        // Compress
        if (config.Backup.Compression)
        {
            _logger.Information("Compressing backup");
            await _compressionService.CompressDirectoryAsync(backupDir);
            _logger.Information("Compression completed");
        }

        var duration = DateTime.UtcNow - startTime;
        _logger.Information("Backup completed successfully in {Duration}ms", duration.TotalMilliseconds);

        await RunPostBackupStepsAsync(backupDir, configPath, upload, prune);

        return backupDir;
    }

    // From <Version> in Directory.Build.props; the "+commit" suffix the SDK appends is dropped.
    private static readonly string ToolVersion =
        (typeof(BackupService).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion.Split('+')[0]
        ?? "unknown";

    // Upload/prune failures must not mark the (already saved) local backup as failed, and an upload failure must not skip prune.
    private async Task RunPostBackupStepsAsync(string backupDir, string configPath, bool upload, bool prune)
    {
        PostBackupStepException? failure = null;

        if (upload)
        {
            try
            {
                _logger.Information("Uploading backup to the remote destinations");
                await _remoteStorage.UploadBackupAsync(backupDir, configPath);
                _logger.Information("Backup uploaded successfully");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Remote upload failed; local backup kept at {BackupDir}", backupDir);
                failure = new PostBackupStepException(backupDir, ExitCode.SftpFailed, $"Remote upload failed: {ex.Message}", ex);
            }
        }

        if (prune)
        {
            try
            {
                _logger.Information("Applying retention policy");
                await _retentionService.PruneBackupsAsync(configPath, false);
                _logger.Information("Retention policy applied");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Retention policy failed");
                failure ??= new PostBackupStepException(backupDir, ExitCode.RetentionFailed, $"Retention policy failed: {ex.Message}", ex);
            }
        }

        if (failure != null)
            throw failure;
    }
}
