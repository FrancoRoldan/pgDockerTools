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
    public S3Config S3 { get; set; } = new();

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

    /// <summary>
    /// Docker volumes backed up with this container's databases, e.g. the app's uploaded files
    /// (notesflow_files_data). Each one becomes &lt;volume&gt;.volume.tar.gz in the backup.
    /// </summary>
    public List<string> Volumes { get; set; } = new();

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
    /// <summary>Image that reads and writes volumes (tar inside a throwaway container).</summary>
    public string VolumeImage { get; set; } = "alpine:3";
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

/// <summary>
/// An S3 bucket (or S3-compatible storage) for the remote copies. Credentials come from the AWS
/// default chain: environment variables, ~/.aws (profile), or the role of the EC2 instance.
/// </summary>
public class S3Config
{
    public bool Enabled { get; set; } = false;
    public string Bucket { get; set; } = string.Empty;
    /// <summary>Key prefix; backups go to &lt;prefix&gt;/&lt;container&gt;/&lt;backup-name&gt;/.</summary>
    public string Prefix { get; set; } = "pgdocker";
    /// <summary>Empty = AWS_REGION / AWS_DEFAULT_REGION or the profile's region.</summary>
    public string Region { get; set; } = string.Empty;
    /// <summary>Named profile from ~/.aws; empty = default chain.</summary>
    public string Profile { get; set; } = string.Empty;
    /// <summary>S3-compatible endpoint (MinIO, R2, an emulator); empty = AWS.</summary>
    public string Endpoint { get; set; } = string.Empty;
    /// <summary>Path-style URLs (bucket in the path); most S3-compatible servers need it.</summary>
    public bool ForcePathStyle { get; set; } = false;
    /// <summary>e.g. STANDARD_IA for backups rarely read; empty = STANDARD.</summary>
    public string StorageClass { get; set; } = string.Empty;
    /// <summary>Upload only an encrypted archive (passphrase in PGDOCKER_ENCRYPTION_KEY), like sftp.encrypt.</summary>
    public bool Encrypt { get; set; } = false;
}
