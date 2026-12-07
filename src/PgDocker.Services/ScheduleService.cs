namespace PgDocker.Services;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

/// <summary>One daily pgdocker run, registered in the OS scheduler (Task Scheduler or crontab).</summary>
public class ScheduleService
{
    public const string TaskName = "pgdocker";
    private const string CronMarker = "# pgdocker";

    public static TimeOnly ParseTime(string at) =>
        TimeOnly.TryParseExact(at, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time
            : throw new ArgumentException($"Invalid time '{at}': use HH:mm, e.g. 03:00");

    public static string CronLine(TimeOnly at, string executable, string arguments) =>
        $"{at.Minute} {at.Hour} * * * '{executable.Replace("'", "'\\''")}' {arguments} {CronMarker}";

    /// <summary>The crontab with any previous pgdocker line replaced (or removed when newLine is null).</summary>
    public static string ReplaceCronLine(string crontab, string? newLine)
    {
        var lines = crontab.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 0 && !l.EndsWith(CronMarker)).ToList();
        if (newLine != null)
            lines.Add(newLine);
        return lines.Count == 0 ? "" : string.Join("\n", lines) + "\n";
    }

    public async Task SetAsync(TimeOnly at, string executable, string arguments)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // StartWhenAvailable: a run missed while the PC was off or asleep starts as soon as it can.
            await PowerShellAsync(
                $"$a = New-ScheduledTaskAction -Execute {Ps(executable)} -Argument {Ps(arguments)}; " +
                $"$t = New-ScheduledTaskTrigger -Daily -At {Ps(at.ToString("HH:mm"))}; " +
                "$s = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries " +
                "-ExecutionTimeLimit (New-TimeSpan -Hours 6); " +
                $"Register-ScheduledTask -TaskName {Ps(TaskName)} -Action $a -Trigger $t -Settings $s " +
                "-Description 'pgdocker scheduled run' -Force | Out-Null");
        }
        else
        {
            var current = await CrontabAsync("-l", null, allowFailure: true);
            await CrontabAsync("-", ReplaceCronLine(current, CronLine(at, executable, arguments)), allowFailure: false);
        }
    }

    public async Task<string> ShowAsync()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return await PowerShellAsync(
                $"$task = Get-ScheduledTask -TaskName {Ps(TaskName)} -ErrorAction SilentlyContinue; " +
                "if (-not $task) { 'No schedule' } else { " +
                "$i = $task | Get-ScheduledTaskInfo; $a = $task.Actions[0]; " +
                "\"Command:     $($a.Execute) $($a.Arguments)\"; " +
                "\"Daily at:    $(([datetime]$task.Triggers[0].StartBoundary).ToString('HH:mm'))\"; " +
                "\"Next run:    $($i.NextRunTime)\"; " +
                // 267011 = SCHED_S_TASK_HAS_NOT_RUN
                "if ($i.LastTaskResult -eq 267011) { 'Last run:    never' } " +
                "else { \"Last run:    $($i.LastRunTime) (result $($i.LastTaskResult), 0 = OK)\" } }");
        }

        var line = (await CrontabAsync("-l", null, allowFailure: true))
            .Split('\n').FirstOrDefault(l => l.TrimEnd('\r').EndsWith(CronMarker));
        return line == null ? "No schedule" : $"crontab: {line.Trim()}";
    }

    public async Task RemoveAsync()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            await PowerShellAsync(
                $"Unregister-ScheduledTask -TaskName {Ps(TaskName)} -Confirm:$false -ErrorAction SilentlyContinue");
            return;
        }

        var current = await CrontabAsync("-l", null, allowFailure: true);
        await CrontabAsync("-", ReplaceCronLine(current, null), allowFailure: false);
    }

    private static string Ps(string value) => "'" + value.Replace("'", "''") + "'";

    private static Task<string> PowerShellAsync(string script) =>
        RunAsync("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command", script }, null, allowFailure: false);

    private static Task<string> CrontabAsync(string arg, string? input, bool allowFailure) =>
        RunAsync("crontab", new[] { arg }, input, allowFailure);

    private static async Task<string> RunAsync(string file, string[] args, string? input, bool allowFailure)
    {
        var startInfo = new ProcessStartInfo(file)
        {
            RedirectStandardInput = input != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var proc = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {file}");
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (input != null)
        {
            await proc.StandardInput.WriteAsync(input);
            proc.StandardInput.Close();
        }
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0 && !allowFailure)
            throw new InvalidOperationException($"{file} failed: {(await stderr).Trim()}");
        return proc.ExitCode == 0 ? (await stdout).Trim() : "";
    }
}
