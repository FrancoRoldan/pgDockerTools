namespace PgDocker.Services;

using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public class ConfigurationService : IConfigurationService
{
    /// <summary>Container the next loads are scoped to; null = the only one configured.</summary>
    public string? Target { get; set; }

    public async Task<PgDockerConfig> LoadConfigurationAsync(string configPath)
    {
        var config = await LoadRawAsync(configPath);
        var target = SelectTarget(config.Targets, Target);

        // Each container gets its own folder, locally and on the SFTP server, so backups never mix.
        config.Postgres = target;
        config.Backup.Path = Path.Combine(config.Backup.Path, target.Folder);
        if (!string.IsNullOrWhiteSpace(config.Sftp.RemotePath))
            config.Sftp.RemotePath = config.Sftp.RemotePath.TrimEnd('/') + "/" + target.Folder;
        config.S3.Prefix = config.S3.Prefix.Trim('/').Length == 0 ? target.Folder : config.S3.Prefix.Trim('/') + "/" + target.Folder;

        return config;
    }

    public async Task<IReadOnlyList<PostgresConfig>> LoadTargetsAsync(string configPath) =>
        (await LoadRawAsync(configPath)).Targets;

    public Task<PgDockerConfig> LoadSharedConfigurationAsync(string configPath) => LoadRawAsync(configPath);

    private async Task<PgDockerConfig> LoadRawAsync(string configPath)
    {
        try
        {
            var resolvedPath = ResolveConfigurationPath(configPath);
            if (!File.Exists(resolvedPath))
                throw new FileNotFoundException($"Configuration file not found: {resolvedPath}");

            var config = Parse(await File.ReadAllTextAsync(resolvedPath));
            ApplyEnvironmentOverrides(config);
            ValidateConfiguration(config);
            return config;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to load configuration: {ex.Message}", ex);
        }
    }

    public static PgDockerConfig Parse(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithTypeConverter(new SingleOrListConverter())
            .Build();

        return deserializer.Deserialize<PgDockerConfig>(yaml) ?? new PgDockerConfig();
    }

    private static PostgresConfig SelectTarget(List<PostgresConfig> targets, string? name)
    {
        var configured = string.Join(", ", targets.Select(t => t.Key));
        if (name == null)
        {
            if (targets.Count == 1)
                return targets[0];
            throw new InvalidOperationException(
                $"Several containers configured ({configured}); choose one with -t <container> or -t <host>:<container>");
        }

        var exact = targets.FirstOrDefault(t => t.Key == name);
        if (exact != null)
            return exact;

        // A bare container name is enough when only one host has it.
        var byName = targets.Where(t => t.Container == name).ToList();
        return byName.Count switch
        {
            1 => byName[0],
            0 => throw new InvalidOperationException($"Container '{name}' is not in the configuration. Configured: {configured}"),
            _ => throw new InvalidOperationException(
                $"'{name}' exists on several hosts ({string.Join(", ", byName.Select(t => t.Key))}); use -t <host>:<container>")
        };
    }

    private string ResolveConfigurationPath(string configPath)
    {
        // If explicit path provided (absolute or contains separators), use as-is
        if (Path.IsPathRooted(configPath))
            return configPath;

        // If default name and current directory version doesn't exist, try executable directory
        if (configPath == "pgdocker.yml" && !File.Exists(configPath))
        {
            var executableDir = AppContext.BaseDirectory;
            var executablePath = Path.Combine(executableDir, configPath);
            if (File.Exists(executablePath))
                return executablePath;
        }

        return configPath;
    }

    public void ValidateConfiguration(PgDockerConfig config)
    {
        if (config.Targets.Count == 0)
            throw new InvalidOperationException("At least one Postgres container is required under 'postgres'");

        if (config.Targets.Any(t => string.IsNullOrWhiteSpace(t.Container)))
            throw new InvalidOperationException("Postgres container name is required");

        var duplicate = config.Targets.GroupBy(t => t.Key).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new InvalidOperationException($"Container '{duplicate.Key}' is listed more than once");

        var unknownHost = config.Targets.FirstOrDefault(t => !string.IsNullOrEmpty(t.Host) && !config.Hosts.ContainsKey(t.Host));
        if (unknownHost != null)
            throw new InvalidOperationException(config.Hosts.Count == 0
                ? $"Container '{unknownHost.Key}' uses host '{unknownHost.Host}', but there is no 'hosts:' section"
                : $"Container '{unknownHost.Key}' uses host '{unknownHost.Host}', which is not under 'hosts:' ({string.Join(", ", config.Hosts.Keys)})");

        if (string.IsNullOrWhiteSpace(config.Backup.Path))
            throw new InvalidOperationException("Backup path is required");

        var badVolume = config.Targets.SelectMany(t => t.Volumes.Select(v => (t, v))).FirstOrDefault(x => !VolumeName.IsMatch(x.v));
        if (badVolume.v != null)
            throw new InvalidOperationException($"Container '{badVolume.t.Key}': '{badVolume.v}' is not a valid Docker volume name (see docker volume ls)");

        if (config.S3.Enabled && string.IsNullOrWhiteSpace(config.S3.Bucket))
            throw new InvalidOperationException("s3.enabled is true but s3.bucket is empty");
    }

    // Docker's rule for volume names.
    private static readonly System.Text.RegularExpressions.Regex VolumeName = new("^[A-Za-z0-9][A-Za-z0-9_.-]*$");

    private void ApplyEnvironmentOverrides(PgDockerConfig config)
    {
        var sftp_host = Environment.GetEnvironmentVariable("PGDOCKER_SFTP_HOST");
        var sftp_user = Environment.GetEnvironmentVariable("PGDOCKER_SFTP_USER");
        var sftp_key = Environment.GetEnvironmentVariable("PGDOCKER_SFTP_PRIVATE_KEY");

        if (!string.IsNullOrEmpty(sftp_host)) config.Sftp.Host = sftp_host;
        if (!string.IsNullOrEmpty(sftp_user)) config.Sftp.Username = sftp_user;
        if (!string.IsNullOrEmpty(sftp_key)) config.Sftp.PrivateKey = sftp_key;

        var sftp_password = Environment.GetEnvironmentVariable("PGDOCKER_SFTP_PASSWORD");
        if (!string.IsNullOrEmpty(sftp_password)) config.Sftp.Password = sftp_password;

        var webhook = Environment.GetEnvironmentVariable("PGDOCKER_ALERT_WEBHOOK");
        if (!string.IsNullOrEmpty(webhook)) config.Alerts.Webhook = webhook;

        var s3Bucket = Environment.GetEnvironmentVariable("PGDOCKER_S3_BUCKET");
        if (!string.IsNullOrEmpty(s3Bucket)) config.S3.Bucket = s3Bucket;

        var telegramToken = Environment.GetEnvironmentVariable("PGDOCKER_TELEGRAM_TOKEN");
        if (!string.IsNullOrEmpty(telegramToken)) config.Alerts.Telegram.BotToken = telegramToken;
    }

    /// <summary>Lets "postgres:" be a single mapping (old format) or a list of them.</summary>
    private sealed class SingleOrListConverter : IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(List<PostgresConfig>);

        public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            var list = new List<PostgresConfig>();
            if (parser.Current is MappingStart)
            {
                list.Add((PostgresConfig)rootDeserializer(typeof(PostgresConfig))!);
                return list;
            }

            parser.Consume<SequenceStart>();
            while (!parser.TryConsume<SequenceEnd>(out _))
                list.Add((PostgresConfig)rootDeserializer(typeof(PostgresConfig))!);
            return list;
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
            serializer(value, type);
    }
}
