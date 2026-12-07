using System.Net;
using System.Security.Cryptography;
using PgDocker.Services;
using Serilog;

namespace PgDocker.UnitTests;

public class BackupCryptoTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pgdocker-crypto-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Plain(int size)
    {
        var path = Path.Combine(_dir, "plain.zip");
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(size));
        return path;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(3_000_001)] // spans many copy buffers and a partial AES block
    public void EncryptThenDecrypt_GivesBackTheSameBytes(int size)
    {
        var plain = Plain(size);
        var enc = Path.Combine(_dir, "x.enc");
        var back = Path.Combine(_dir, "back.zip");

        BackupCrypto.EncryptFile(plain, enc, "correct horse");
        BackupCrypto.DecryptFile(enc, back, "correct horse");

        Assert.Equal(File.ReadAllBytes(plain), File.ReadAllBytes(back));
    }

    [Fact]
    public void WrongPassphrase_IsRejected_AndWritesNothing()
    {
        var enc = Path.Combine(_dir, "x.enc");
        var back = Path.Combine(_dir, "back.zip");
        BackupCrypto.EncryptFile(Plain(1000), enc, "right");

        Assert.Throws<CryptographicException>(() => BackupCrypto.DecryptFile(enc, back, "wrong"));
        Assert.False(File.Exists(back));
    }

    [Fact]
    public void ModifiedFile_IsRejected()
    {
        var enc = Path.Combine(_dir, "x.enc");
        BackupCrypto.EncryptFile(Plain(1000), enc, "key");
        var bytes = File.ReadAllBytes(enc);
        bytes[100] ^= 1;
        File.WriteAllBytes(enc, bytes);

        Assert.Throws<CryptographicException>(() => BackupCrypto.DecryptFile(enc, Path.Combine(_dir, "b"), "key"));
    }
}

public class ScheduleServiceTests
{
    [Theory]
    [InlineData("03:00", 3, 0)]
    [InlineData("3:05", 3, 5)]
    [InlineData("23:59", 23, 59)]
    public void ParseTime_AcceptsHoursAndMinutes(string at, int hour, int minute) =>
        Assert.Equal(new TimeOnly(hour, minute), ScheduleService.ParseTime(at));

    [Theory]
    [InlineData("25:00")]
    [InlineData("3am")]
    [InlineData("")]
    public void ParseTime_RejectsOtherFormats(string at) =>
        Assert.Throws<ArgumentException>(() => ScheduleService.ParseTime(at));

    [Fact]
    public void CronLine_QuotesTheExecutable_AndIsMarked() =>
        Assert.Equal("30 2 * * * '/home/me/my apps/pgdocker' backup -u -p # pgdocker",
            ScheduleService.CronLine(new TimeOnly(2, 30), "/home/me/my apps/pgdocker", "backup -u -p"));

    [Fact]
    public void ReplaceCronLine_KeepsOtherJobs_AndReplacesOnlyOurs()
    {
        var crontab = "0 1 * * * other-job\n0 3 * * * /old/pgdocker backup # pgdocker\n";

        Assert.Equal("0 1 * * * other-job\nNEW # pgdocker\n", ScheduleService.ReplaceCronLine(crontab, "NEW # pgdocker"));
        Assert.Equal("0 1 * * * other-job\n", ScheduleService.ReplaceCronLine(crontab, null));
        Assert.Equal("", ScheduleService.ReplaceCronLine("", null));
    }
}

public class RunLockTests
{
    [Fact]
    public void SecondRun_IsBlocked_UntilTheFirstEnds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pgdocker-test-{Guid.NewGuid():N}.lock");
        using (var first = RunLock.TryAcquire(path))
        {
            Assert.NotNull(first);
            Assert.Null(RunLock.TryAcquire(path));
        }

        using var again = RunLock.TryAcquire(path);
        Assert.NotNull(again);
    }
}

public class AlertServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pgdocker-alert-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Webhook_ReceivesTheFailure()
    {
        var port = Random.Shared.Next(20000, 60000);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();

        var config = Path.Combine(_dir, "pgdocker.yml");
        await File.WriteAllTextAsync(config,
            $"postgres:\n  container: pg\nalerts:\n  webhook: http://localhost:{port}/hook\n");

        var received = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
            ctx.Response.StatusCode = 200;
            ctx.Response.Close();
            return body;
        });

        var alerts = new AlertService(new ConfigurationService(), new LoggerConfiguration().CreateLogger());
        await alerts.SendFailureAsync(config, "backup failed", "moneyflow-db: disk full");

        var json = await received.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("backup failed", json);
        Assert.Contains("moneyflow-db: disk full", json);
    }

    [Fact]
    public async Task UnreachableWebhook_DoesNotThrow()
    {
        var config = Path.Combine(_dir, "pgdocker.yml");
        await File.WriteAllTextAsync(config, "postgres:\n  container: pg\nalerts:\n  webhook: http://localhost:1/nothing\n");

        var alerts = new AlertService(new ConfigurationService(), new LoggerConfiguration().CreateLogger());
        await alerts.SendFailureAsync(config, "x", "y");
    }
}
