namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using System.Diagnostics;

public class DockerService : IDockerService
{
    // null = the local Docker; otherwise a DOCKER_HOST value such as ssh://user@host.
    private readonly string? _dockerHost;

    public DockerService() { }

    private DockerService(string dockerHost) => _dockerHost = dockerHost;

    public IDockerService ForHost(string dockerHost) => new DockerService(dockerHost);

    public async Task<bool> IsDockerAvailableAsync()
    {
        try
        {
            await RunAsync(new[] { "ps" });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ContainerExistsAsync(string containerName)
    {
        var output = await RunAsync(new[] { "ps", "-a", "--filter", $"name={containerName}", "--format", "{{.Names}}" });
        // docker's name filter matches substrings (e.g. "stockflow" matches "stockflow-app"), so compare exact names.
        return output.Split('\n', StringSplitOptions.TrimEntries).Contains(containerName);
    }

    public async Task<bool> ContainerIsRunningAsync(string containerName)
    {
        var output = await RunAsync(new[] { "ps", "--filter", $"name={containerName}", "--format", "{{.Names}}" });
        return output.Split('\n', StringSplitOptions.TrimEntries).Contains(containerName);
    }

    public async Task<string> GetPostgresUserAsync(string containerName)
    {
        try
        {
            var user = await ExecuteCommandAndGetOutputAsync(containerName, "printenv", new[] { "POSTGRES_USER" });
            return string.IsNullOrWhiteSpace(user) ? "postgres" : user;
        }
        catch (InvalidOperationException)
        {
            // printenv exits non-zero when the variable is unset: the image default applies.
            return "postgres";
        }
    }

    public async Task ExecuteCommandToFileAsync(string containerName, string command, string[] args, string outputPath)
    {
        // Streamed straight to disk: a multi-GB dump never sits in memory.
        await using var file = File.Create(outputPath);
        await RunAsync(Exec(containerName, command, args), stdout: file);
    }

    public Task<string> ExecuteCommandAndGetOutputAsync(string containerName, string command, string[] args) =>
        RunAsync(Exec(containerName, command, args));

    public Task<string> ExecuteCommandWithInputAsync(string containerName, string command, string[] args, Stream inputStream) =>
        RunAsync(Exec(containerName, command, args, interactive: true), stdin: inputStream);

    public Task<string> RunDockerAsync(params string[] args) => RunAsync(args);

    public async Task RunDockerToFileAsync(string outputPath, params string[] args)
    {
        await using var file = File.Create(outputPath);
        await RunAsync(args, stdout: file);
    }

    public Task<string> RunDockerWithInputAsync(Stream input, params string[] args) => RunAsync(args, stdin: input);

    private static string[] Exec(string containerName, string command, string[] args, bool interactive = false) =>
        (interactive ? new[] { "exec", "-i", containerName, command } : new[] { "exec", containerName, command })
            .Concat(args).ToArray();

    /// <summary>
    /// Runs docker with stdin, stdout and stderr all moving at once: writing all input before reading
    /// output deadlocks as soon as the child fills its output pipe (e.g. pg_restore warnings).
    /// </summary>
    private async Task<string> RunAsync(string[] args, Stream? stdin = null, Stream? stdout = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardInput = stdin != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // ArgumentList quotes each argument correctly on every OS (spaces, quotes, SQL).
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        if (_dockerHost != null)
            startInfo.Environment["DOCKER_HOST"] = _dockerHost;

        var pgpassword = Environment.GetEnvironmentVariable("PGPASSWORD");
        if (!string.IsNullOrEmpty(pgpassword))
            startInfo.Environment["PGPASSWORD"] = pgpassword;

        using var proc = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start docker process");

        var stderrTask = proc.StandardError.ReadToEndAsync();
        var stdoutTask = stdout != null
            ? CopyAsync(proc.StandardOutput.BaseStream, stdout)
            : proc.StandardOutput.ReadToEndAsync();
        var stdinTask = stdin != null ? FeedAsync(proc, stdin) : Task.CompletedTask;

        await Task.WhenAll(stdinTask, stdoutTask, stderrTask);
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Docker command failed: {(await stderrTask).Trim()}");

        return (await stdoutTask).Trim();
    }

    private static async Task<string> CopyAsync(Stream from, Stream to)
    {
        await from.CopyToAsync(to);
        return "";
    }

    private static async Task FeedAsync(Process proc, Stream input)
    {
        try
        {
            await input.CopyToAsync(proc.StandardInput.BaseStream);
        }
        catch (IOException)
        {
            // The child exited early (e.g. a bad argument); its exit code and stderr explain why.
        }
        finally
        {
            proc.StandardInput.Close();
        }
    }
}
