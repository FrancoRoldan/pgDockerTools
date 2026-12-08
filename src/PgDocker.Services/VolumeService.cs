namespace PgDocker.Services;

using PgDocker.Core.Interfaces;

/// <summary>
/// Docker volumes as .tar.gz through a throwaway container: tar runs inside Docker, so nothing has to be
/// installed on the host and volumes on other hosts (Docker over SSH) work the same. tar runs as root,
/// so file owners and permissions come back as they were.
/// </summary>
public class VolumeService : IVolumeService
{
    private const string Mount = "/volume";

    public async Task<bool> ExistsAsync(IDockerService docker, string volume)
    {
        try
        {
            await docker.RunDockerAsync("volume", "inspect", "--format", "{{.Name}}", volume);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public async Task<bool> IsEmptyAsync(IDockerService docker, string volume, string image)
    {
        var first = await docker.RunDockerAsync("run", "--rm", "-v", $"{volume}:{Mount}:ro", image,
            "sh", "-c", $"ls -A {Mount} | head -n 1");
        return string.IsNullOrWhiteSpace(first);
    }

    public Task BackupAsync(IDockerService docker, string volume, string image, string outputPath) =>
        docker.RunDockerToFileAsync(outputPath, "run", "--rm", "-v", $"{volume}:{Mount}:ro", image,
            "tar", "-C", Mount, "-czf", "-", ".");

    public async Task RestoreAsync(IDockerService docker, string volume, string image, string inputPath, bool wipe)
    {
        if (!await ExistsAsync(docker, volume))
            await docker.RunDockerAsync("volume", "create", volume);

        if (wipe)
            await docker.RunDockerAsync("run", "--rm", "-v", $"{volume}:{Mount}", image,
                "find", Mount, "-mindepth", "1", "-delete");

        await using var input = File.OpenRead(inputPath);
        await docker.RunDockerWithInputAsync(input, "run", "--rm", "-i", "-v", $"{volume}:{Mount}", image,
            "tar", "-C", Mount, "-xzf", "-");
    }
}
