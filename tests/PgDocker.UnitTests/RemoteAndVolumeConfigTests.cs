using PgDocker.Services;

namespace PgDocker.UnitTests;

public class RemoteAndVolumeConfigTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pgdocker-remote-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, "pgdocker.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public async Task S3Prefix_IsScopedToTheContainer_LikeSftp()
    {
        var path = Write("postgres:\n  - container: notesflow-db\n    volumes: [notesflow_files_data]\n  - container: stock-db\n    host: aws\n" +
                         "hosts:\n  aws: ssh://ec2-user@test\ns3:\n  enabled: true\n  bucket: b\n  prefix: /pgdocker/\n");

        var notes = await new ConfigurationService { Target = "notesflow-db" }.LoadConfigurationAsync(path);
        Assert.Equal("pgdocker/notesflow-db", notes.S3.Prefix);
        Assert.Equal(new[] { "notesflow_files_data" }, notes.Postgres.Volumes);
        Assert.Equal("pgdocker/notesflow-db/20260101_000000/app.dump", S3Store.Key(notes.S3, "20260101_000000", "app.dump"));

        var stock = await new ConfigurationService { Target = "aws:stock-db" }.LoadConfigurationAsync(path);
        Assert.Equal("pgdocker/aws/stock-db", stock.S3.Prefix);
        Assert.Empty(stock.Postgres.Volumes);
    }

    [Fact]
    public async Task EmptyPrefix_PutsBackupsAtTheContainerFolder()
    {
        var config = await new ConfigurationService().LoadConfigurationAsync(
            Write("postgres:\n  container: db\ns3:\n  enabled: true\n  bucket: b\n  prefix: \"\"\n"));
        Assert.Equal("db", config.S3.Prefix);
        Assert.Equal("db/x/f", S3Store.Key(config.S3, "x", "f"));
    }

    [Theory]
    [InlineData("postgres:\n  container: db\ns3:\n  enabled: true\n", "s3.bucket")]
    [InlineData("postgres:\n  container: db\n  volumes: [\"bad name\"]\n", "volume name")]
    [InlineData("postgres:\n  container: db\n  volumes: [\"-x\"]\n", "volume name")]
    public async Task InvalidSettings_AreRejected(string yaml, string expected)
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ConfigurationService().LoadConfigurationAsync(Write(yaml)));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task Template_IsAValidConfiguration_WithS3Off()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "pgdocker.template.yml")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var config = await new ConfigurationService { Target = "moneyflow-db" }
            .LoadConfigurationAsync(Path.Combine(dir!.FullName, "pgdocker.template.yml"));
        Assert.False(config.S3.Enabled);
        Assert.Equal("alpine:3", config.Backup.VolumeImage);
    }

    [Theory]
    [InlineData("20260101_000000.zip", true)]
    [InlineData("20260101_000000.tar.gz", true)]
    [InlineData("notesflow_files_data.volume.tar.gz", false)] // a volume, not the backup's archive
    [InlineData("app.dump", false)]
    public void OnlyTheBackupsOwnArchive_IsExtracted(string file, bool isArchive) =>
        Assert.Equal(isArchive, RemoteStorageService.IsBackupArchive(file, "20260101_000000"));
}
