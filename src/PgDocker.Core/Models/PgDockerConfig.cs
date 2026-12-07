namespace PgDocker.Core.Models;

using YamlDotNet.Serialization;

public class PgDockerConfig
{
    /// <summary>Every container in the file. YAML key "postgres": one mapping or a list.</summary>
    [YamlMember(Alias = "postgres")]
    public List<PostgresConfig> Targets { get; set; } = new();

    /// <summary>The container this run works on; set by ConfigurationService, not read from YAML.</summary>
    [YamlIgnore]
    public PostgresConfig Postgres { get; set; } = new();

    public BackupConfig Backup { get; set; } = new();
    public RetentionConfig Retention { get; set; } = new();
    public SftpConfig Sftp { get; set; } = new();

    /// <summary>Named remote Docker engines for restore --to name:container, e.g. franco-pc: ssh://franco@franco-pc</summary>
    public Dictionary<string, string> Hosts { get; set; } = new();

    public AlertsConfig Alerts { get; set; } = new();

    /// <summary>The DOCKER_HOST for a container: null = the local Docker.</summary>
    public string? DockerHostOf(PostgresConfig target) =>
        string.IsNullOrEmpty(target.Host) ? null : Hosts[target.Host];
}

/// <summary>Where failures of backup, prune and drill are reported. Both are optional.</summary>
public class AlertsConfig
{
    /// <summary>POSTed as JSON {"text": ..., "content": ...} (Slack, Discord, Teams workflows, ntfy...). Env: PGDOCKER_ALERT_WEBHOOK.</summary>
    public string Webhook { get; set; } = string.Empty;
    public TelegramConfig Telegram { get; set; } = new();
}

public class TelegramConfig
{
    /// <summary>Env: PGDOCKER_TELEGRAM_TOKEN.</summary>
    public string BotToken { get; set; } = string.Empty;
    public string ChatId { get; set; } = string.Empty;
}

public class PostgresConfig
{
    public string Container { get; set; } = "postgres";
    /// <summary>Empty = read POSTGRES_USER from the container (fallback "postgres").</summary>
    public string Username { get; set; } = string.Empty;
    /// <summary>A name under hosts: when the container runs on another machine; empty = local Docker.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>How commands name it (-t, messages): "container", or "host:container" like restore --to.</summary>
    [YamlIgnore]
    public string Key => string.IsNullOrEmpty(Host) ? Container : $"{Host}:{Container}";

    /// <summary>Its folder under backup.path and sftp.remotePath: "container" or "host/container".</summary>
    [YamlIgnore]
    public string Folder => string.IsNullOrEmpty(Host) ? Container : $"{Host}/{Container}";
}

public class BackupConfig
{
    public string Path { get; set; } = "./backups";
    public bool Compression { get; set; } = true;
    public bool Verify { get; set; } = true;
    public List<string> ExcludeDatabases { get; set; } = new() { "template0", "template1" };
}

public class RetentionConfig
{
    public int LocalDays { get; set; } = 30;
    public int RemoteDays { get; set; } = 90;
}

public class SftpConfig
{
    public bool Enabled { get; set; } = false;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 22;
    public string Username { get; set; } = string.Empty;
    public string RemotePath { get; set; } = string.Empty;
    public string Authentication { get; set; } = "key";
    public string PrivateKey { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    /// <summary>Optional "SHA256:..." of the server's host key; when set, known_hosts is not used.</summary>
    public string HostKeyFingerprint { get; set; } = string.Empty;
    /// <summary>Defaults to ~/.ssh/known_hosts.</summary>
    public string KnownHostsFile { get; set; } = string.Empty;
    /// <summary>Encrypt the archive before upload with the passphrase in PGDOCKER_ENCRYPTION_KEY.</summary>
    public bool Encrypt { get; set; } = false;
}
