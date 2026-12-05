using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using PgDocker.Core.Interfaces;
using PgDocker.Services;
using Serilog;

namespace PgDocker.UnitTests.Integration;

[Trait("Category", "Integration")]
public class SftpRoundTripIntegrationTests : IAsyncLifetime
{
    private const string BackupName = "20260101_000000"; // older than remoteDays, so prune must delete it
    private IContainer _sftp = null!;
    private string _root = null!;
    private string _configPath = null!;
    private IServiceProvider _sp = null!;

    public async Task InitializeAsync()
    {
        _sftp = new ContainerBuilder()
            .WithImage("atmoz/sftp:alpine")
            .WithPortBinding(22, true)
            .WithCommand("test:pass:::upload")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening on"))
            .Build();
        await _sftp.StartAsync();

        _root = Path.Combine(Path.GetTempPath(), $"pgdocker-sftp-{Guid.NewGuid().ToString()[..8]}");
        Directory.CreateDirectory(_root);
        _configPath = Path.Combine(_root, "pgdocker.yml");
        File.WriteAllText(_configPath, $@"postgres:
  container: unused
  username: postgres
backup:
  path: {_root}
  compression: true
retention:
  localDays: 30
  remoteDays: 90
sftp:
  enabled: true
  host: {_sftp.Hostname}
  port: {_sftp.GetMappedPublicPort(22)}
  username: test
  authentication: password
  password: pass
  remotePath: /upload/backups
");

        var services = new ServiceCollection();
        services.AddSingleton<ILogger>(new LoggerConfiguration().WriteTo.Console().CreateLogger());
        services.AddSingleton<IConfigurationService, ConfigurationService>();
        services.AddScoped<IHashService, HashService>();
        services.AddScoped<ICompressionService, CompressionService>();
        services.AddScoped<IBackupLocatorService, BackupLocatorService>();
        services.AddScoped<IVerifyService, VerifyService>();
        services.AddScoped<ISftpService, SftpService>();
        _sp = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _sftp.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task UploadThenDownload_RestoresVerifiedFiles_AndPruneDeletesOldRemote()
    {
        var hashService = _sp.GetRequiredService<IHashService>();
        var sftp = _sp.GetRequiredService<ISftpService>();

        // Backups live under <backup.path>/<container>/; the container here is "unused".
        var containerDir = Path.Combine(_root, "unused");
        var backupDir = Path.Combine(containerDir, BackupName);
        Directory.CreateDirectory(backupDir);
        var dump = Path.Combine(backupDir, "app.dump");
        await File.WriteAllTextAsync(dump, "fake dump content");
        await File.WriteAllTextAsync(Path.Combine(backupDir, "manifest.json"), "{}");
        await hashService.WriteSha256FileAsync(backupDir,
            new Dictionary<string, string> { [dump] = await hashService.CalculateFileHashAsync(dump) });
        await _sp.GetRequiredService<ICompressionService>().CompressDirectoryAsync(backupDir);

        await sftp.UploadBackupAsync(backupDir, _configPath);

        // Wipe local copy so the download has to bring everything back.
        Directory.Delete(backupDir, recursive: true);
        foreach (var archive in Directory.GetFiles(containerDir, BackupName + ".*"))
            File.Delete(archive);

        await sftp.DownloadBackupAsync(BackupName, _configPath);

        Assert.Equal("fake dump content", await File.ReadAllTextAsync(dump));

        Assert.Equal(1, await sftp.PruneRemoteBackupsAsync(_configPath, dryRun: true));
        Assert.Equal(1, await sftp.PruneRemoteBackupsAsync(_configPath));
        Assert.Equal(0, await sftp.PruneRemoteBackupsAsync(_configPath));
    }
}
