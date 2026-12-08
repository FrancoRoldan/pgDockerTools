using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using PgDocker.Core.Interfaces;
using PgDocker.Services;
using Serilog;

namespace PgDocker.UnitTests.Integration;

/// <summary>Upload, list, download, encryption and retention against an S3 API (Adobe S3Mock: accepts any credentials).</summary>
[Trait("Category", "Integration")]
[Collection("Environment")] // sets AWS_* and PGDOCKER_ENCRYPTION_KEY for the process
public class S3RoundTripIntegrationTests : IAsyncLifetime
{
    private const string BackupName = "20260101_000000"; // older than remoteDays, so prune must delete it
    private const string Bucket = "pgdocker-test";
    private IContainer _s3 = null!;
    private string _root = null!;
    private string _configPath = null!;
    private string _endpoint = null!;
    private IServiceProvider _sp = null!;

    public async Task InitializeAsync()
    {
        _s3 = new ContainerBuilder()
            .WithImage("adobe/s3mock:latest")
            .WithPortBinding(9090, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPath("/").ForPort(9090)))
            .Build();
        await _s3.StartAsync();
        _endpoint = $"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(9090)}";

        // The default credential chain reads these, as it would on a machine or an EC2 role.
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "test-access");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "test-secret-key");

        using (var admin = new AmazonS3Client(new AmazonS3Config { ServiceURL = _endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" }))
            await admin.PutBucketAsync(Bucket);

        _root = Path.Combine(Path.GetTempPath(), $"pgdocker-s3-{Guid.NewGuid().ToString()[..8]}");
        Directory.CreateDirectory(_root);
        _configPath = Path.Combine(_root, "pgdocker.yml");
        File.WriteAllText(_configPath, $@"postgres:
  container: app-db
backup:
  path: {_root}
  compression: true
retention:
  localDays: 30
  remoteDays: 90
s3:
  enabled: true
  bucket: {Bucket}
  prefix: backups
  region: us-east-1
  endpoint: {_endpoint}
  forcePathStyle: true
");

        var services = new ServiceCollection();
        services.AddSingleton<ILogger>(new LoggerConfiguration().WriteTo.Console().CreateLogger());
        services.AddSingleton<IConfigurationService, ConfigurationService>();
        services.AddScoped<IHashService, HashService>();
        services.AddScoped<ICompressionService, CompressionService>();
        services.AddScoped<IBackupLocatorService, BackupLocatorService>();
        services.AddScoped<IVerifyService, VerifyService>();
        services.AddScoped<IRemoteStore, SftpStore>();
        services.AddScoped<IRemoteStore, S3Store>();
        services.AddScoped<IRemoteStorageService, RemoteStorageService>();
        _sp = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
        Environment.SetEnvironmentVariable("PGDOCKER_ENCRYPTION_KEY", null);
        await _s3.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task<(string ContainerDir, string BackupDir, string Dump, string Volume)> MakeBackupAsync(string dumpContent)
    {
        var hash = _sp.GetRequiredService<IHashService>();
        var containerDir = Path.Combine(_root, "app-db");
        var backupDir = Path.Combine(containerDir, BackupName);
        Directory.CreateDirectory(backupDir);
        var dump = Path.Combine(backupDir, "app.dump");
        var volume = Path.Combine(backupDir, "app_files.volume.tar.gz");
        await File.WriteAllTextAsync(dump, dumpContent);
        await File.WriteAllBytesAsync(volume, new byte[3_000_000]); // larger than one buffer
        await File.WriteAllTextAsync(Path.Combine(backupDir, "manifest.json"), "{}");
        await hash.WriteSha256FileAsync(backupDir, new Dictionary<string, string>
        {
            [dump] = await hash.CalculateFileHashAsync(dump),
            [volume] = await hash.CalculateFileHashAsync(volume)
        });
        await _sp.GetRequiredService<ICompressionService>().CompressDirectoryAsync(backupDir);
        return (containerDir, backupDir, dump, volume);
    }

    private static void WipeLocal(string containerDir, string backupDir)
    {
        Directory.Delete(backupDir, recursive: true);
        foreach (var archive in Directory.GetFiles(containerDir, BackupName + ".*"))
            File.Delete(archive);
    }

    [Fact]
    public async Task UploadListDownloadPrune_RoundTrip()
    {
        var remote = _sp.GetRequiredService<IRemoteStorageService>();
        var (containerDir, backupDir, dump, volume) = await MakeBackupAsync("s3 dump content");

        await remote.UploadBackupAsync(backupDir, _configPath);

        // Scoped to the container: s3://bucket/backups/app-db/<backup>/
        var listed = Assert.Single(await remote.ListRemoteBackupsAsync(_configPath));
        Assert.Equal(BackupName, listed.Name);
        Assert.False(listed.Encrypted);
        Assert.True(listed.SizeBytes > 0);

        WipeLocal(containerDir, backupDir);
        await remote.DownloadBackupAsync(BackupName, _configPath);
        Assert.Equal("s3 dump content", await File.ReadAllTextAsync(dump));
        Assert.Equal(3_000_000, new FileInfo(volume).Length);

        Assert.Equal(1, await remote.PruneRemoteBackupsAsync(_configPath, dryRun: true));
        Assert.Equal(1, await remote.PruneRemoteBackupsAsync(_configPath));
        Assert.Empty(await remote.ListRemoteBackupsAsync(_configPath));
    }

    [Fact]
    public async Task EncryptedUpload_LeavesOnlyCiphertext_AndDownloadDecrypts()
    {
        var remote = _sp.GetRequiredService<IRemoteStorageService>();
        var (containerDir, backupDir, dump, _) = await MakeBackupAsync("card numbers");
        await File.AppendAllTextAsync(_configPath, "  encrypt: true\n");
        Environment.SetEnvironmentVariable("PGDOCKER_ENCRYPTION_KEY", "test passphrase");

        await remote.UploadBackupAsync(backupDir, _configPath);
        Assert.True(Assert.Single(await remote.ListRemoteBackupsAsync(_configPath)).Encrypted);

        WipeLocal(containerDir, backupDir);
        await remote.DownloadBackupAsync(BackupName, _configPath, store: "s3");
        Assert.Equal("card numbers", await File.ReadAllTextAsync(dump));
        Assert.Empty(Directory.GetFiles(containerDir, "*.enc"));
    }

    [Fact]
    public async Task StoreThatIsNotEnabled_IsRejected()
    {
        var remote = _sp.GetRequiredService<IRemoteStorageService>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => remote.ListRemoteBackupsAsync(_configPath, "sftp"));
        Assert.Contains("not enabled", ex.Message);
    }
}

[CollectionDefinition("Environment", DisableParallelization = true)]
public class EnvironmentCollection { }
