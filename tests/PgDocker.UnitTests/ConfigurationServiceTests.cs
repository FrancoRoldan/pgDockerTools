using PgDocker.Services;

namespace PgDocker.UnitTests;

public class ConfigurationServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pgdocker-cfg-{Guid.NewGuid().ToString()[..8]}");

    public ConfigurationServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string yaml)
    {
        var path = Path.Combine(_dir, "pgdocker.yml");
        File.WriteAllText(path, yaml);
        return path;
    }

    private const string ListYaml = @"postgres:
  - container: moneyflow-db
  - container: stockflow-db
    username: stock
backup:
  path: /backups
sftp:
  remotePath: /remote/
";

    [Fact]
    public void Parse_AcceptsSingleMapping_OldFormat()
    {
        var config = ConfigurationService.Parse("postgres:\n  container: pg\n  username: admin\n");

        var target = Assert.Single(config.Targets);
        Assert.Equal("pg", target.Container);
        Assert.Equal("admin", target.Username);
    }

    [Fact]
    public void Parse_AcceptsList_WithOptionalUsername()
    {
        var config = ConfigurationService.Parse(ListYaml);

        Assert.Equal(new[] { "moneyflow-db", "stockflow-db" }, config.Targets.Select(t => t.Container));
        Assert.Equal("", config.Targets[0].Username);
        Assert.Equal("stock", config.Targets[1].Username);
    }

    [Fact]
    public async Task Load_ScopesPathsToTheChosenContainer()
    {
        var service = new ConfigurationService { Target = "stockflow-db" };

        var config = await service.LoadConfigurationAsync(Write(ListYaml));

        Assert.Equal("stockflow-db", config.Postgres.Container);
        Assert.Equal(Path.Combine("/backups", "stockflow-db"), config.Backup.Path);
        Assert.Equal("/remote/stockflow-db", config.Sftp.RemotePath);
    }

    [Fact]
    public async Task Load_WithSeveralContainersAndNoTarget_AsksForOne()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ConfigurationService().LoadConfigurationAsync(Write(ListYaml)));

        Assert.Contains("-t", ex.Message);
    }

    [Fact]
    public async Task Load_UnknownTarget_ListsTheConfiguredOnes()
    {
        var service = new ConfigurationService { Target = "nope" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.LoadConfigurationAsync(Write(ListYaml)));

        Assert.Contains("moneyflow-db, stockflow-db", ex.Message);
    }

    private const string HostsYaml = @"postgres:
  - container: moneyflow-db
  - container: moneyflow-db
    host: prod
  - container: stockflow-db
    host: prod
backup:
  path: /backups
sftp:
  remotePath: /remote
hosts:
  prod: ssh://deploy@prod
";

    [Fact]
    public async Task RemoteContainer_IsNamedHostColonContainer_AndGetsANestedFolder()
    {
        var service = new ConfigurationService { Target = "prod:moneyflow-db" };

        var config = await service.LoadConfigurationAsync(Write(HostsYaml));

        Assert.Equal("prod", config.Postgres.Host);
        Assert.Equal("ssh://deploy@prod", config.DockerHostOf(config.Postgres));
        Assert.Equal(Path.Combine("/backups", "prod/moneyflow-db"), config.Backup.Path);
        Assert.Equal("/remote/prod/moneyflow-db", config.Sftp.RemotePath);
    }

    [Fact]
    public async Task BareName_SelectsTheOnlyContainerWithIt_AndAnExactNameWins()
    {
        var path = Write(HostsYaml);

        var stock = await new ConfigurationService { Target = "stockflow-db" }.LoadConfigurationAsync(path);
        Assert.Equal("prod:stockflow-db", stock.Postgres.Key);

        // Exact key wins: the local one.
        var local = await new ConfigurationService { Target = "moneyflow-db" }.LoadConfigurationAsync(path);
        Assert.Equal("", local.Postgres.Host);
        Assert.Null(local.DockerHostOf(local.Postgres));
    }

    [Fact]
    public async Task BareName_OnSeveralHosts_AsksForTheHost()
    {
        var path = Write("postgres:\n  - container: db\n    host: a\n  - container: db\n    host: b\nbackup:\n  path: /b\nhosts:\n  a: ssh://x@a\n  b: ssh://x@b\n");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new ConfigurationService { Target = "db" }.LoadConfigurationAsync(path));
        Assert.Contains("a:db, b:db", ex.Message);
    }

    [Fact]
    public async Task UnknownHost_IsRejected()
    {
        var path = Write("postgres:\n  - container: a\n    host: nowhere\nbackup:\n  path: /b\nhosts:\n  prod: ssh://x@prod\n");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new ConfigurationService().LoadTargetsAsync(path));
        Assert.Contains("nowhere", ex.Message);
    }

    [Fact]
    public async Task Load_RejectsDuplicateContainers()
    {
        var path = Write("postgres:\n  - container: a\n  - container: a\nbackup:\n  path: /b\n");

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ConfigurationService().LoadTargetsAsync(path));
    }
}
