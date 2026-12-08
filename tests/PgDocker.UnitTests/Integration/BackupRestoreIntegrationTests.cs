using Microsoft.Extensions.DependencyInjection;
using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using PgDocker.Services;
using Serilog;

namespace PgDocker.UnitTests.Integration;

[Trait("Category", "Integration")]
public class BackupRestoreIntegrationTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture = new();
    private string _tempBackupPath = null!;
    private string _configPath = null!;
    private IServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();

        _tempBackupPath = Path.Combine(Path.GetTempPath(), $"pgdocker-test-{Guid.NewGuid().ToString()[..8]}");
        Directory.CreateDirectory(_tempBackupPath);

        _configPath = Path.Combine(_tempBackupPath, "pgdocker.yml");
        var yaml = $@"postgres:
  container: {_fixture.ContainerName}
  username: postgres
backup:
  path: {_tempBackupPath}
  compression: true
  verify: true
  excludeDatabases:
    - template0
    - template1
retention:
  localDays: 30
  remoteDays: 90
";
        File.WriteAllText(_configPath, yaml);

        var services = new ServiceCollection();
        Log.Logger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console()
            .CreateLogger();

        services.AddSingleton(Log.Logger);
        services.AddScoped<IDockerService, DockerService>();
        services.AddScoped<IPostgresService, PostgresService>();
        services.AddSingleton<IConfigurationService, ConfigurationService>();
        services.AddScoped<IHashService, HashService>();
        services.AddScoped<IManifestService, ManifestService>();
        services.AddScoped<ICompressionService, CompressionService>();
        services.AddScoped<IBackupLocatorService, BackupLocatorService>();
        services.AddScoped<IBackupService, BackupService>();
        services.AddScoped<IVerifyService, VerifyService>();
        services.AddScoped<IRestoreService, RestoreService>();
        services.AddScoped<IRemoteStore, SftpStore>();
        services.AddScoped<IRemoteStorageService, RemoteStorageService>();
        services.AddScoped<IVolumeService, VolumeService>();
        services.AddScoped<IRetentionService, RetentionService>();
        services.AddScoped<DrillService>();

        _serviceProvider = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();

        if (Directory.Exists(_tempBackupPath))
            Directory.Delete(_tempBackupPath, recursive: true);
    }

    [Fact]
    public async Task Backup_CreatesManifestAndChecksums()
    {
        var backupService = _serviceProvider.GetRequiredService<IBackupService>();

        var backupPath = await backupService.ExecuteBackupAsync(_configPath, upload: false, prune: false);

        Assert.NotNull(backupPath);
        Assert.True(Directory.Exists(backupPath));
        Assert.True(File.Exists(Path.Combine(backupPath, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(backupPath, "sha256.txt")));
    }

    [Fact]
    public async Task Verify_ValidBackup_ReturnsTrue()
    {
        var backupService = _serviceProvider.GetRequiredService<IBackupService>();
        var verifyService = _serviceProvider.GetRequiredService<IVerifyService>();
        var locatorService = _serviceProvider.GetRequiredService<IBackupLocatorService>();

        var backupPath = await backupService.ExecuteBackupAsync(_configPath, upload: false, prune: false);

        // Backups live under <backup.path>/<container>/
        var containerDir = Path.GetDirectoryName(backupPath)!;
        var backups = await locatorService.ListBackupsAsync(containerDir);
        Assert.NotEmpty(backups);

        var backupName = backups[0].Name;
        var isValid = await verifyService.VerifyBackupAsync(_configPath, backupName);

        Assert.True(isValid);
    }

    [Fact]
    public async Task Verify_TamperedBackup_ReturnsFalse()
    {
        var backupService = _serviceProvider.GetRequiredService<IBackupService>();
        var verifyService = _serviceProvider.GetRequiredService<IVerifyService>();
        var locatorService = _serviceProvider.GetRequiredService<IBackupLocatorService>();

        var backupPath = await backupService.ExecuteBackupAsync(_configPath, upload: false, prune: false);

        var containerDir = Path.GetDirectoryName(backupPath)!;
        var backups = await locatorService.ListBackupsAsync(containerDir);
        var backupName = backups[0].Name;
        var backupDir = await locatorService.ResolveBackupDirectoryAsync(containerDir, backupName);

        var dumpFiles = Directory.GetFiles(backupDir, "*.dump");
        if (dumpFiles.Length > 0)
        {
            var dumpFile = dumpFiles[0];
            var content = await File.ReadAllBytesAsync(dumpFile);
            if (content.Length > 0)
            {
                content[0] ^= 0xFF;
                await File.WriteAllBytesAsync(dumpFile, content);
            }
        }

        var isValid = await verifyService.VerifyBackupAsync(_configPath, backupName);

        Assert.False(isValid);
    }

    [Fact]
    public async Task Restore_AsNewName_IntoSeveralDestinations_KeepsGoingWhenOneFails()
    {
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        var container = _fixture.ContainerName!;
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[] { "-U", "postgres", "-c", "CREATE DATABASE app" });
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "app", "-c", "CREATE TABLE t (v int); INSERT INTO t VALUES (42);" });

        var backupPath = await _serviceProvider.GetRequiredService<IBackupService>()
            .ExecuteBackupAsync(_configPath, upload: false, prune: false);
        var backupName = Path.GetFileName(backupPath);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _serviceProvider.GetRequiredService<IRestoreService>().ExecuteRestoreAsync(
                _configPath, backupName, databaseName: "app",
                destinations: new[] { "pgdocker-missing-container", container }, restoreAs: "app_copy"));

        // The missing destination is reported, and the healthy one after it was still restored.
        Assert.Contains("pgdocker-missing-container", ex.Message);
        var value = await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "app_copy", "-tAc", "SELECT v FROM t" });
        Assert.Equal("42", value);
    }

    [Fact]
    public async Task Restore_ToNamedHost_GoesThroughThatDockerEngine()
    {
        // The local engine registered under a name exercises the same DOCKER_HOST path as ssh://user@host.
        var endpoint = (await RunAsync("docker", "context inspect --format {{.Endpoints.docker.Host}}")).Trim();
        await File.AppendAllTextAsync(_configPath, $"hosts:\n  same-pc: \"{endpoint}\"\n");

        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        var container = _fixture.ContainerName!;
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[] { "-U", "postgres", "-c", "CREATE DATABASE hostapp" });
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "hostapp", "-c", "CREATE TABLE t (v int); INSERT INTO t VALUES (7);" });

        var backupName = Path.GetFileName(await _serviceProvider.GetRequiredService<IBackupService>()
            .ExecuteBackupAsync(_configPath, upload: false, prune: false));
        var restore = _serviceProvider.GetRequiredService<IRestoreService>();

        await restore.ExecuteRestoreAsync(_configPath, backupName, databaseName: "hostapp",
            destinations: new[] { $"same-pc:{container}" }, restoreAs: "hostapp_copy");

        var value = await docker.ForHost(endpoint).ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "hostapp_copy", "-tAc", "SELECT v FROM t" });
        Assert.Equal("7", value);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => restore.ExecuteRestoreAsync(
            _configPath, backupName, databaseName: "hostapp", destinations: new[] { $"nowhere:{container}" }, restoreAs: "x"));
        Assert.Contains("nowhere", ex.Message);
    }

    [Fact(Timeout = 120000)]
    public async Task Docker_LargeInputWhileChildFloodsStderr_DoesNotDeadlock()
    {
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        using var input = new MemoryStream(new byte[5_000_000]);

        // The child writes 2 MB to stderr while we still feed it 5 MB: both pipes must drain at once.
        await docker.ExecuteCommandWithInputAsync(_fixture.ContainerName!, "sh",
            new[] { "-c", "head -c 2000000 /dev/zero >&2; cat > /dev/null" }, input);
    }

    [Fact]
    public async Task Docker_LargeOutput_IsStreamedToFile()
    {
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        var path = Path.Combine(_tempBackupPath, "big.bin");

        await docker.ExecuteCommandToFileAsync(_fixture.ContainerName!, "head", new[] { "-c", "50000000", "/dev/zero" }, path);

        Assert.Equal(50_000_000, new FileInfo(path).Length);
    }

    [Fact]
    public async Task Restore_WithClean_TakesASafetyBackupBeforeDropping()
    {
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        var container = _fixture.ContainerName!;
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[] { "-U", "postgres", "-c", "CREATE DATABASE safe" });
        var backupName = Path.GetFileName(await _serviceProvider.GetRequiredService<IBackupService>()
            .ExecuteBackupAsync(_configPath, upload: false, prune: false));

        // Data written after the backup would be lost by the restore; the safety dump keeps it.
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "safe", "-c", "CREATE TABLE late (v int); INSERT INTO late VALUES (1);" });

        await _serviceProvider.GetRequiredService<IRestoreService>().ExecuteRestoreAsync(
            _configPath, backupName, databaseName: "safe", clean: true, yes: true);

        var safety = Directory.GetFiles(Path.Combine(_tempBackupPath, "_safety", container), "safe_*.dump");
        var dump = Assert.Single(safety);
        Assert.True(new FileInfo(dump).Length > 0);
        var tables = await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "safe", "-tAc", "SELECT count(*) FROM pg_tables WHERE tablename = 'late'" });
        Assert.Equal("0", tables); // the restore really replaced the database
    }

    [Fact]
    public async Task Drill_RestoresIntoATemporaryContainer_AndRemovesIt()
    {
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        var container = _fixture.ContainerName!;
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[] { "-U", "postgres", "-c", "CREATE DATABASE drilled" });
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "drilled", "-c", "CREATE TABLE a (v int); CREATE TABLE b (v int);" });
        await _serviceProvider.GetRequiredService<IBackupService>().ExecuteBackupAsync(_configPath, upload: false, prune: false);

        var tables = await _serviceProvider.GetRequiredService<DrillService>().RunAsync(_configPath, "latest");

        Assert.Equal(2, tables["drilled"]);
        var leftovers = await docker.RunDockerAsync("ps", "-a", "--filter", "name=pgdocker-drill-", "--format", "{{.Names}}");
        Assert.Equal("", leftovers);
    }

    [Fact]
    public async Task Backup_OfAContainerOnANamedHost_GoesThroughThatEngine_AndRestoresBackIntoIt()
    {
        var endpoint = (await RunAsync("docker", "context inspect --format {{.Endpoints.docker.Host}}")).Trim();
        var container = _fixture.ContainerName!;
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[] { "-U", "postgres", "-c", "CREATE DATABASE far" });
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "far", "-c", "CREATE TABLE t (v int); INSERT INTO t VALUES (9);" });

        // Same container, but declared as living on host "same-pc": every command goes through DOCKER_HOST.
        var config = Path.Combine(_tempBackupPath, "remote.yml");
        await File.WriteAllTextAsync(config,
            $"postgres:\n  - container: {container}\n    host: same-pc\n" +
            $"backup:\n  path: {_tempBackupPath}\n  compression: true\n" +
            $"hosts:\n  same-pc: \"{endpoint}\"\n");

        var backupPath = await _serviceProvider.GetRequiredService<IBackupService>()
            .ExecuteBackupAsync(config, upload: false, prune: false, databaseName: "far");
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempBackupPath, "same-pc", container)),
            Path.GetFullPath(Path.GetDirectoryName(backupPath)!));
        var manifest = await _serviceProvider.GetRequiredService<IManifestService>().ReadManifestAsync(backupPath);
        Assert.Equal($"same-pc:{container}", manifest.Container);

        // No --to: back into the container it came from, on its host; the safety dump lands in <root>/_safety.
        await docker.ExecuteCommandAndGetOutputAsync(container, "psql", new[] { "-U", "postgres", "-d", "far", "-c", "DELETE FROM t" });
        await _serviceProvider.GetRequiredService<IRestoreService>().ExecuteRestoreAsync(
            config, Path.GetFileName(backupPath), databaseName: "far", clean: true, yes: true);

        Assert.Equal("9", await docker.ExecuteCommandAndGetOutputAsync(container, "psql",
            new[] { "-U", "postgres", "-d", "far", "-tAc", "SELECT v FROM t" }));
        Assert.Single(Directory.GetFiles(Path.Combine(_tempBackupPath, "_safety", $"same-pc_{container}"), "far_*.dump"));
    }

    [Fact]
    public async Task Volume_IsBackedUp_AndRestoredWithItsFiles_OnlyWithClean()
    {
        var docker = _serviceProvider.GetRequiredService<IDockerService>();
        var volume = $"pgdocker-test-vol-{Guid.NewGuid().ToString()[..8]}";
        await docker.RunDockerAsync("volume", "create", volume);
        try
        {
            // Files as an app leaves them: a nested folder, and an owner other than root.
            await docker.RunDockerAsync("run", "--rm", "-v", $"{volume}:/v", "alpine:3", "sh", "-c",
                "mkdir -p /v/user1 && echo original > /v/user1/a.txt && chown -R 1000:1000 /v/user1");

            var config = Path.Combine(_tempBackupPath, "volumes.yml");
            await File.WriteAllTextAsync(config, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(_configPath),
                @"  username: postgres\r?\n", $"  username: postgres\n  volumes:\n    - {volume}\n"));

            var backupPath = await _serviceProvider.GetRequiredService<IBackupService>()
                .ExecuteBackupAsync(config, upload: false, prune: false);
            var manifest = await _serviceProvider.GetRequiredService<IManifestService>().ReadManifestAsync(backupPath);
            var entry = Assert.Single(manifest.Volumes);
            Assert.Equal(volume, entry.Name);
            Assert.True(await _serviceProvider.GetRequiredService<IVerifyService>().VerifyBackupAsync(config, Path.GetFileName(backupPath)));

            // The volume changes after the backup.
            await docker.RunDockerAsync("run", "--rm", "-v", $"{volume}:/v", "alpine:3", "sh", "-c",
                "rm -rf /v/user1 && echo later > /v/new.txt");
            var restore = _serviceProvider.GetRequiredService<IRestoreService>();

            // Without --clean a volume with files is left alone, and nothing else is touched either.
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                restore.ExecuteRestoreAsync(config, Path.GetFileName(backupPath)));
            Assert.Contains(_fixture.ContainerName!, ex.Message);

            await restore.ExecuteRestoreAsync(config, Path.GetFileName(backupPath), clean: true, yes: true);

            var after = await docker.RunDockerAsync("run", "--rm", "-v", $"{volume}:/v", "alpine:3", "sh", "-c",
                "cat /v/user1/a.txt; stat -c %u /v/user1/a.txt; ls /v");
            Assert.Equal(new[] { "original", "1000", "user1" }, after.Split('\n', StringSplitOptions.TrimEntries));
            // What --clean replaced was saved first.
            Assert.Single(Directory.GetFiles(Path.Combine(_tempBackupPath, "_safety", _fixture.ContainerName!), $"{volume}_*.volume.tar.gz"));

            // A fresh, missing volume is created and filled; --no-volumes leaves volumes out.
            await docker.RunDockerAsync("volume", "rm", volume);
            await restore.ExecuteRestoreAsync(config, Path.GetFileName(backupPath), clean: true, yes: true, restoreVolumes: false);
            Assert.False(await _serviceProvider.GetRequiredService<IVolumeService>().ExistsAsync(docker, volume));
            await restore.ExecuteRestoreAsync(config, Path.GetFileName(backupPath), clean: true, yes: true);
            Assert.Equal("original", await docker.RunDockerAsync("run", "--rm", "-v", $"{volume}:/v", "alpine:3", "cat", "/v/user1/a.txt"));
        }
        finally
        {
            try { await docker.RunDockerAsync("volume", "rm", "-f", volume); } catch { /* already gone */ }
        }
    }

    private static async Task<string> RunAsync(string file, string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, UseShellExecute = false };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var output = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return output;
    }
}
