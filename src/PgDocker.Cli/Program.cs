using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using PgDocker.Core;
using PgDocker.Core.Interfaces;
using PgDocker.Services;
using Serilog;
using Serilog.Events;

// Log levels are needed before parsing, so -v / -q are read straight from args (they are also declared below for help).
var minLevel = args.Contains("-v") || args.Contains("--verbose") ? LogEventLevel.Debug
    : args.Contains("-q") || args.Contains("--quiet") ? LogEventLevel.Warning
    : LogEventLevel.Information;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Is(minLevel < LogEventLevel.Information ? minLevel : LogEventLevel.Information)
    .WriteTo.Console(
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
        restrictedToMinimumLevel: minLevel)
    // -q only quiets the console: unattended runs still need the full log. One file per day, last 30 kept.
    .WriteTo.File(
        Path.Combine(AppContext.BaseDirectory, "logs", "pgdocker-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

var services = new ServiceCollection();
services.AddSingleton(Log.Logger);
services.AddSingleton<IConfigurationService, ConfigurationService>();
services.AddScoped<IDockerService, DockerService>();
services.AddScoped<IPostgresService, PostgresService>();
services.AddScoped<IHashService, HashService>();
services.AddScoped<IManifestService, ManifestService>();
services.AddScoped<ICompressionService, CompressionService>();
services.AddScoped<IBackupLocatorService, BackupLocatorService>();
services.AddScoped<IBackupService, BackupService>();
services.AddScoped<IVerifyService, VerifyService>();
services.AddScoped<IRestoreService, RestoreService>();
services.AddScoped<IRemoteStore, SftpStore>();
services.AddScoped<IRemoteStore, S3Store>();
services.AddScoped<IRemoteStorageService, RemoteStorageService>();
services.AddScoped<IVolumeService, VolumeService>();
services.AddScoped<IRetentionService, RetentionService>();
services.AddScoped<IAlertService>(sp => new AlertService(sp.GetRequiredService<IConfigurationService>(), Log.Logger));
services.AddScoped<DrillService>();
services.AddScoped<ScheduleService>();
var sp = services.BuildServiceProvider();
var configService = sp.GetRequiredService<IConfigurationService>();

// ---- Options shared by every command ----
var configOption = new Option<string>("--config", "-c")
{
    Description = "Configuration file",
    DefaultValueFactory = _ => "pgdocker.yml",
    Recursive = true
};
var targetOption = new Option<string?>("--target", "-t")
{
    Description = "Container to work on, or <host>:<container> (backup, prune, list and drill run on all when omitted)",
    Recursive = true
};
var verboseOption = new Option<bool>("--verbose", "-v") { Description = "Debug logs on the console", Recursive = true };
var quietOption = new Option<bool>("--quiet", "-q") { Description = "Only warnings and errors on the console", Recursive = true };

Argument<string> BackupNameArgument(string defaultValue = "latest") => new("backup-name")
{
    Description = "Backup name, e.g. 20261205_213947",
    DefaultValueFactory = _ => defaultValue
};

var databaseOption = new Option<string?>("--database", "-d") { Description = "Only this database" };

var root = new RootCommand("pgdocker - backups of PostgreSQL in Docker: backup, restore, remote copies (SFTP, S3) and retention");
root.Options.Add(configOption);
root.Options.Add(targetOption);
root.Options.Add(verboseOption);
root.Options.Add(quietOption);

// ---- backup ----
var uploadOption = new Option<bool>("--upload", "-u") { Description = "Upload to the remote destinations (SFTP, S3) afterwards" };
var pruneAfterOption = new Option<bool>("--prune", "-p") { Description = "Apply the retention policy afterwards" };
var backup = new Command("backup", "Create a backup of PostgreSQL databases") { databaseOption, uploadOption, pruneAfterOption };
backup.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    var databaseName = pr.GetValue(databaseOption);
    using var runLock = AcquireLock();
    if (runLock == null) return (int)ExitCode.GeneralError;

    var targets = await ResolveTargetsOrReport(configPath);
    if (targets == null) return (int)ExitCode.ConfigurationError;
    if (!string.IsNullOrEmpty(databaseName) && targets.Count > 1)
    {
        Console.Error.WriteLine("✗ -d needs -t when several containers are configured, e.g. -t moneyflow-db -d moneyflow");
        return (int)ExitCode.GeneralError;
    }

    // One failing container must not stop the others; the exit code reports the first failure.
    var backupService = sp.GetRequiredService<IBackupService>();
    ExitCode? failure = null;
    var problems = new List<string>();
    foreach (var target in targets)
    {
        configService.Target = target;
        try
        {
            var path = await backupService.ExecuteBackupAsync(configPath, pr.GetValue(uploadOption), pr.GetValue(pruneAfterOption),
                string.IsNullOrEmpty(databaseName) ? null : databaseName);
            Console.WriteLine($"✓ {target}: backup created at {path}");
        }
        catch (PostBackupStepException ex)
        {
            Console.WriteLine($"✓ {target}: backup created at {ex.BackupPath}");
            Console.Error.WriteLine($"✗ {target}: {ex.Message}");
            problems.Add($"{target}: {ex.Message}");
            failure ??= ex.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Backup failed for {Container}", target);
            Console.Error.WriteLine($"✗ {target}: backup failed: {ex.Message}");
            problems.Add($"{target}: backup failed: {ex.Message}");
            failure ??= ExitCode.BackupFailed;
        }
    }

    if (failure == null) return 0;
    await Alert(configPath, "backup failed", problems);
    return (int)failure;
});
root.Subcommands.Add(backup);

// ---- restore ----
var restoreName = BackupNameArgument();
var toOption = new Option<string[]>("--to") { Description = "Where to restore: <container> or <host>:<container>; repeat for several" };
var asOption = new Option<string?>("--as") { Description = "Database name in the destination (one database)" };
var cleanOption = new Option<bool>("--clean") { Description = "Drop and recreate the database if it already exists" };
var yesOption = new Option<bool>("--yes", "-y") { Description = "Skip the confirmation" };
var noSafetyOption = new Option<bool>("--no-safety-backup") { Description = "Don't dump a database before --clean drops it" };
var remoteRestoreOption = new Option<bool>("--remote") { Description = "Download the backup from the remote destination first" };
var storeOption = new Option<string?>("--store") { Description = "Remote destination to read from: sftp or s3 (default: the only one enabled, or s3)" };
var noVolumesOption = new Option<bool>("--no-volumes") { Description = "Don't restore the Docker volumes of the backup" };
var restore = new Command("restore", "Restore databases from a backup")
{
    restoreName, databaseOption, toOption, asOption, cleanOption, yesOption, noSafetyOption, remoteRestoreOption, storeOption, noVolumesOption
};
restore.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    var backupName = pr.GetValue(restoreName)!;
    var databaseName = pr.GetValue(databaseOption);
    var destinations = pr.GetValue(toOption) ?? Array.Empty<string>();
    var restoreAs = pr.GetValue(asOption);
    var clean = pr.GetValue(cleanOption);
    var yes = pr.GetValue(yesOption);
    using var runLock = AcquireLock();
    if (runLock == null) return (int)ExitCode.GeneralError;

    try
    {
        if (pr.GetValue(remoteRestoreOption))
            backupName = await DownloadFromRemote(configPath, backupName, pr.GetValue(storeOption));

        if (clean && !yes)
        {
            var what = restoreAs != null ? $"Database '{restoreAs}'"
                : string.IsNullOrEmpty(databaseName) ? "All databases in the backup" : $"Database '{databaseName}'";
            var where = destinations.Length > 0 ? $"in {string.Join(", ", destinations)}" : "in the backup's own container";
            var safety = pr.GetValue(noSafetyOption) ? "No safety backup will be taken." : "A safety backup is taken first.";
            Console.WriteLine($"WARNING: {what} will be dropped and recreated {where} if it exists. {safety}");
            Console.Write("Continue? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLower() is not ("y" or "yes"))
            {
                Console.WriteLine("Restore cancelled");
                return 0;
            }
        }

        await sp.GetRequiredService<IRestoreService>().ExecuteRestoreAsync(configPath, backupName,
            string.IsNullOrEmpty(databaseName) ? null : databaseName, clean, yes, destinations, restoreAs,
            safetyBackup: !pr.GetValue(noSafetyOption), restoreVolumes: !pr.GetValue(noVolumesOption));
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Restore failed");
        Console.Error.WriteLine($"✗ Restore failed: {ex.Message}");
        return (int)ExitCode.RestoreFailed;
    }
});
root.Subcommands.Add(restore);

// ---- verify ----
var verifyName = BackupNameArgument();
var verify = new Command("verify", "Verify the integrity of a backup") { verifyName };
verify.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    try
    {
        var ok = await sp.GetRequiredService<IVerifyService>().VerifyBackupAsync(configPath, pr.GetValue(verifyName)!);
        return ok ? 0 : (int)ExitCode.IntegrityVerificationFailed;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Verification failed");
        Console.Error.WriteLine($"✗ Verification failed: {ex.Message}");
        return (int)ExitCode.IntegrityVerificationFailed;
    }
});
root.Subcommands.Add(verify);

// ---- list ----
var remoteListOption = new Option<bool>("--remote") { Description = "List the backups on the remote destination" };
var list = new Command("list", "List available backups") { remoteListOption, storeOption };
list.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    var targets = await ResolveTargetsOrReport(configPath);
    if (targets == null) return (int)ExitCode.ConfigurationError;
    var remote = pr.GetValue(remoteListOption);
    try
    {
        foreach (var target in targets)
        {
            configService.Target = target;
            var remoteStorage = sp.GetRequiredService<IRemoteStorageService>();
            var storeName = remote ? remoteStorage.ResolveStore(await configService.LoadConfigurationAsync(configPath), pr.GetValue(storeOption)) : null;
            Console.WriteLine($"\n{target}{(remote ? $" ({storeName})" : "")}");
            var rows = remote
                ? (await remoteStorage.ListRemoteBackupsAsync(configPath, storeName))
                    .Select(b => (b.Name, b.CreatedAt, b.SizeBytes, Flag: b.Encrypted ? "Encrypted" : "")).ToList()
                : (await sp.GetRequiredService<IBackupLocatorService>().ListBackupsAsync(
                        (await configService.LoadConfigurationAsync(configPath)).Backup.Path))
                    .Select(b => (b.Name, b.CreatedAt, b.SizeBytes, Flag: b.IsCompressed ? "Compressed" : "")).ToList();

            if (rows.Count == 0)
            {
                Console.WriteLine("  No backups found");
                continue;
            }
            Console.WriteLine($"  {"Name",-20} {"CreatedAt",-20} {"Size",-10}");
            Console.WriteLine("  " + new string('-', 62));
            foreach (var r in rows)
                Console.WriteLine($"  {r.Name,-20} {r.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),-20} {FormatBytes(r.SizeBytes),-10} {r.Flag}");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "List failed");
        Console.Error.WriteLine($"✗ List failed: {ex.Message}");
        return remote ? (int)ExitCode.SftpFailed : (int)ExitCode.GeneralError;
    }
});
root.Subcommands.Add(list);

// ---- info ----
var infoName = BackupNameArgument();
var info = new Command("info", "Show information about a backup") { infoName };
info.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    try
    {
        var config = await configService.LoadConfigurationAsync(configPath);
        var backupDir = await sp.GetRequiredService<IBackupLocatorService>().ResolveBackupDirectoryAsync(config.Backup.Path, pr.GetValue(infoName)!);
        var manifest = await sp.GetRequiredService<IManifestService>().ReadManifestAsync(backupDir);
        var size = new DirectoryInfo(backupDir).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

        Console.WriteLine($"\nBackup: {Path.GetFileName(backupDir)}");
        Console.WriteLine($"Created: {manifest.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"Tool Version: {manifest.ToolVersion}");
        Console.WriteLine($"Container: {manifest.Container}");
        Console.WriteLine($"PostgreSQL Version: {manifest.PostgresVersion}");
        Console.WriteLine($"Size: {FormatBytes(size)}");
        Console.WriteLine($"Databases: {manifest.Databases.Count}");
        foreach (var db in manifest.Databases)
            Console.WriteLine($"  - {db.Name} ({db.File})");
        if (manifest.Volumes.Count > 0)
        {
            Console.WriteLine($"Volumes: {manifest.Volumes.Count}");
            foreach (var volume in manifest.Volumes)
                Console.WriteLine($"  - {volume.Name} ({volume.File})");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Info failed");
        Console.Error.WriteLine($"✗ Info failed: {ex.Message}");
        return (int)ExitCode.GeneralError;
    }
});
root.Subcommands.Add(info);

// ---- upload / download ----
var uploadName = BackupNameArgument();
var upload = new Command("upload", "Upload a backup to every enabled remote destination (SFTP, S3)") { uploadName };
upload.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    try
    {
        var config = await configService.LoadConfigurationAsync(configPath);
        var backupPath = await sp.GetRequiredService<IBackupLocatorService>().ResolveBackupDirectoryAsync(config.Backup.Path, pr.GetValue(uploadName)!);
        await sp.GetRequiredService<IRemoteStorageService>().UploadBackupAsync(backupPath, configPath);
        Console.WriteLine($"✓ {Path.GetFileName(backupPath)} uploaded to {string.Join(" and ", sp.GetRequiredService<IRemoteStorageService>().EnabledStores(config))}");
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Upload failed");
        Console.Error.WriteLine($"✗ Upload failed: {ex.Message}");
        return (int)ExitCode.SftpFailed;
    }
});
root.Subcommands.Add(upload);

var downloadName = BackupNameArgument();
var download = new Command("download", "Download a backup from the remote destination, extract it and verify it") { downloadName, storeOption };
download.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    try
    {
        var name = await DownloadFromRemote(configPath, pr.GetValue(downloadName)!, pr.GetValue(storeOption));
        Console.WriteLine($"✓ {name} downloaded and verified");
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Download failed");
        Console.Error.WriteLine($"✗ Download failed: {ex.Message}");
        return (int)ExitCode.SftpFailed;
    }
});
root.Subcommands.Add(download);

// ---- prune ----
var dryRunOption = new Option<bool>("--dry-run") { Description = "Show what would be deleted without deleting" };
var prune = new Command("prune", "Remove old backups according to the retention policy (local, SFTP and S3)") { dryRunOption };
prune.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    using var runLock = AcquireLock();
    if (runLock == null) return (int)ExitCode.GeneralError;
    var targets = await ResolveTargetsOrReport(configPath);
    if (targets == null) return (int)ExitCode.ConfigurationError;

    var problems = new List<string>();
    foreach (var target in targets)
    {
        configService.Target = target;
        Console.WriteLine($"\n{target}");
        try
        {
            await sp.GetRequiredService<IRetentionService>().PruneBackupsAsync(configPath, pr.GetValue(dryRunOption));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Prune failed for {Container}", target);
            Console.Error.WriteLine($"✗ {target}: prune failed: {ex.Message}");
            problems.Add($"{target}: prune failed: {ex.Message}");
        }
    }

    if (problems.Count == 0) return 0;
    await Alert(configPath, "prune failed", problems);
    return (int)ExitCode.RetentionFailed;
});
root.Subcommands.Add(prune);

// ---- drill ----
var drillName = BackupNameArgument();
var drill = new Command("drill", "Restore a backup into a temporary PostgreSQL container to prove it works, then remove it") { drillName };
drill.SetAction(async (pr, _) =>
{
    var configPath = Init(pr);
    using var runLock = AcquireLock();
    if (runLock == null) return (int)ExitCode.GeneralError;
    var targets = await ResolveTargetsOrReport(configPath);
    if (targets == null) return (int)ExitCode.ConfigurationError;

    var problems = new List<string>();
    foreach (var target in targets)
    {
        configService.Target = target;
        try
        {
            var tables = await sp.GetRequiredService<DrillService>().RunAsync(configPath, pr.GetValue(drillName)!);
            Console.WriteLine($"✓ {target}: backup restores; tables per database: " +
                string.Join(", ", tables.Select(t => $"{t.Key} {t.Value}")));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Drill failed for {Container}", target);
            Console.Error.WriteLine($"✗ {target}: drill failed: {ex.Message}");
            problems.Add($"{target}: drill failed: {ex.Message}");
        }
    }

    if (problems.Count == 0) return 0;
    await Alert(configPath, "restore drill failed", problems);
    return (int)ExitCode.RestoreFailed;
});
root.Subcommands.Add(drill);

// ---- schedule ----
var atOption = new Option<string>("--at") { Description = "Daily time, HH:mm (24 h)", Required = true };
var runOption = new Option<string>("--run")
{
    Description = "pgdocker arguments to run (default: \"backup -u -p\")",
    DefaultValueFactory = _ => "backup -u -p"
};
var scheduleSet = new Command("set", "Run pgdocker every day at a given time (replaces the current schedule)") { atOption, runOption };
scheduleSet.SetAction(async (pr, _) =>
{
    var configPath = pr.GetValue(configOption)!;
    try
    {
        var at = ScheduleService.ParseTime(pr.GetValue(atOption)!);
        var arguments = pr.GetValue(runOption)!;
        // The task runs from another folder, so an explicit config is passed with its full path.
        if (pr.GetResult(configOption) is { Implicit: false })
            arguments += $" -c \"{Path.GetFullPath(configPath)}\"";
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the pgdocker executable");

        await sp.GetRequiredService<ScheduleService>().SetAsync(at, exe, arguments);
        Console.WriteLine($"✓ Every day at {at:HH:mm}: pgdocker {arguments}");
        Console.WriteLine($"  Logs: {Path.Combine(AppContext.BaseDirectory, "logs")}");
        return 0;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Schedule failed");
        Console.Error.WriteLine($"✗ Schedule failed: {ex.Message}");
        return (int)ExitCode.GeneralError;
    }
});
var scheduleShow = new Command("show", "Show the current schedule, its next and last run");
scheduleShow.SetAction(async (_, _) =>
{
    Console.WriteLine(await sp.GetRequiredService<ScheduleService>().ShowAsync());
    return 0;
});
var scheduleRemove = new Command("remove", "Remove the schedule");
scheduleRemove.SetAction(async (_, _) =>
{
    await sp.GetRequiredService<ScheduleService>().RemoveAsync();
    Console.WriteLine("✓ Schedule removed");
    return 0;
});
root.Subcommands.Add(new Command("schedule", "Run pgdocker automatically every day") { scheduleSet, scheduleShow, scheduleRemove });

try
{
    return await root.Parse(args).InvokeAsync();
}
finally
{
    await Log.CloseAndFlushAsync();
}

// ---- helpers ----

string Init(ParseResult pr)
{
    configService.Target = pr.GetValue(targetOption);
    return pr.GetValue(configOption)!;
}

RunLock? AcquireLock()
{
    var runLock = RunLock.TryAcquire();
    if (runLock == null)
        Console.Error.WriteLine($"✗ Another pgdocker run is in progress (lock: {RunLock.DefaultPath}). Try again when it finishes.");
    return runLock;
}

// The containers a command runs on: the one given with -t, else every configured one.
async Task<List<string>?> ResolveTargetsOrReport(string configPath)
{
    try
    {
        return configService.Target != null
            ? new List<string> { configService.Target }
            : (await configService.LoadTargetsAsync(configPath)).Select(t => t.Key).ToList();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"✗ {ex.Message}");
        return null;
    }
}

async Task<string> DownloadFromRemote(string configPath, string backupName, string? store)
{
    var remote = sp.GetRequiredService<IRemoteStorageService>();
    if (backupName.Equals("latest", StringComparison.OrdinalIgnoreCase))
        backupName = (await remote.ListRemoteBackupsAsync(configPath, store)).FirstOrDefault()?.Name
            ?? throw new InvalidOperationException("No remote backups for this container");
    await remote.DownloadBackupAsync(backupName, configPath, store);
    return backupName;
}

Task Alert(string configPath, string subject, List<string> problems) =>
    sp.GetRequiredService<IAlertService>().SendFailureAsync(configPath, subject, string.Join("\n", problems));

string FormatBytes(long bytes)
{
    string[] sizes = { "B", "KB", "MB", "GB" };
    double len = bytes;
    int order = 0;
    while (len >= 1024 && order < sizes.Length - 1)
    {
        order++;
        len /= 1024;
    }
    return $"{len:0.##}{sizes[order]}";
}
