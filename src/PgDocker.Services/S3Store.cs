namespace PgDocker.Services;

using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using PgDocker.Core.Interfaces;
using PgDocker.Core.Models;
using Serilog;

/// <summary>
/// Remote copies in an S3 bucket, with the same layout as SFTP: &lt;prefix&gt;/&lt;backupName&gt;/&lt;file&gt;.
/// Large files go up in parts and are streamed from and to disk, never held in memory.
/// </summary>
public class S3Store : IRemoteStore
{
    private readonly ILogger _logger;

    public S3Store(ILogger logger) => _logger = logger;

    public string Name => "s3";
    public bool IsEnabled(PgDockerConfig config) => config.S3.Enabled;
    public bool Encrypts(PgDockerConfig config) => config.S3.Encrypt;
    public string Describe(PgDockerConfig config) => $"s3://{config.S3.Bucket}/{config.S3.Prefix}";

    public void Validate(PgDockerConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.S3.Bucket))
            throw new InvalidOperationException("s3.bucket is not configured");
        if (!string.IsNullOrWhiteSpace(config.S3.StorageClass) && S3StorageClass.FindValue(config.S3.StorageClass) == null)
            throw new InvalidOperationException($"Unknown s3.storageClass '{config.S3.StorageClass}'");
    }

    public async Task UploadAsync(PgDockerConfig config, string backupName, IReadOnlyList<string> files)
    {
        using var client = CreateClient(config.S3);
        using var transfer = new TransferUtility(client);
        foreach (var file in files)
        {
            var key = Key(config.S3, backupName, Path.GetFileName(file));
            var size = new FileInfo(file).Length;
            var request = new TransferUtilityUploadRequest
            {
                BucketName = config.S3.Bucket,
                Key = key,
                FilePath = file
            };
            if (!string.IsNullOrWhiteSpace(config.S3.StorageClass))
                request.StorageClass = S3StorageClass.FindValue(config.S3.StorageClass);

            try
            {
                await transfer.UploadAsync(request);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to upload {Path.GetFileName(file)} to s3://{config.S3.Bucket}/{key}: {ex.Message}", ex);
            }

            var head = await client.GetObjectMetadataAsync(config.S3.Bucket, key);
            if (head.ContentLength != size)
                throw new InvalidOperationException(
                    $"Remote size mismatch for s3://{config.S3.Bucket}/{key}: local {size} bytes, remote {head.ContentLength} bytes");

            _logger.Information("Uploaded {FileName} ({SizeKB}KB) to s3://{Bucket}/{Key}", Path.GetFileName(file), size / 1024, config.S3.Bucket, key);
        }
    }

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(PgDockerConfig config, string backupName)
    {
        using var client = CreateClient(config.S3);
        var prefix = Key(config.S3, backupName, "");
        var files = (await ListObjectsAsync(client, config.S3.Bucket, prefix))
            .Where(o => !o.Key.EndsWith('/'))
            .Select(o => new RemoteFile(o.Key[prefix.Length..], o.Size ?? 0))
            .Where(f => !f.Name.Contains('/'))
            .ToList();
        if (files.Count == 0)
            throw new InvalidOperationException($"Backup not found in s3://{config.S3.Bucket}/{prefix}");
        return files;
    }

    public async Task DownloadAsync(PgDockerConfig config, string backupName, string fileName, string localPath)
    {
        using var client = CreateClient(config.S3);
        var key = Key(config.S3, backupName, fileName);
        using var response = await client.GetObjectAsync(config.S3.Bucket, key);
        await using (var file = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            await response.ResponseStream.CopyToAsync(file);
        _logger.Information("Downloaded {FileName} from s3://{Bucket}/{Key}", fileName, config.S3.Bucket, key);
    }

    public async Task<List<RemoteBackup>> ListBackupsAsync(PgDockerConfig config)
    {
        using var client = CreateClient(config.S3);
        return Group(await ListObjectsAsync(client, config.S3.Bucket, Root(config.S3)), Root(config.S3))
            .Select(g => new RemoteBackup(g.Name, g.CreatedAt, g.Objects.Sum(o => o.Size ?? 0),
                g.Objects.Any(o => o.Key.EndsWith(BackupCrypto.Extension, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(b => b.CreatedAt)
            .ToList();
    }

    public async Task<int> PruneAsync(PgDockerConfig config, DateTime cutoff, bool dryRun)
    {
        using var client = CreateClient(config.S3);
        var old = Group(await ListObjectsAsync(client, config.S3.Bucket, Root(config.S3)), Root(config.S3))
            .Where(g => g.CreatedAt < cutoff)
            .ToList();

        foreach (var backup in old)
        {
            Console.WriteLine($"  [s3] {backup.Name} ({backup.CreatedAt:yyyy-MM-dd HH:mm:ss})");
            if (dryRun)
                continue;
            // DeleteObjects takes up to 1000 keys per call.
            foreach (var chunk in backup.Objects.Chunk(1000))
            {
                var response = await client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = config.S3.Bucket,
                    Objects = chunk.Select(o => new KeyVersion { Key = o.Key }).ToList()
                });
                if (response.DeleteErrors is { Count: > 0 } errors)
                    throw new InvalidOperationException(
                        $"Could not delete {errors[0].Key} from s3://{config.S3.Bucket}: {errors[0].Code} {errors[0].Message}");
            }
            _logger.Information("Deleted remote backup s3://{Bucket}/{Prefix}{Name}/", config.S3.Bucket, Root(config.S3), backup.Name);
        }
        return old.Count;
    }

    private record BackupObjects(string Name, DateTime CreatedAt, List<S3Object> Objects);

    // Objects <root><backupName>/<file>, grouped by backup; anything else under the prefix is ignored.
    private static IEnumerable<BackupObjects> Group(List<S3Object> objects, string root) =>
        objects
            .Select(o => (Object: o, Path: o.Key[root.Length..]))
            .Where(x => x.Path.Contains('/'))
            .GroupBy(x => x.Path[..x.Path.IndexOf('/')])
            .Select(g => SftpStore.TryParseBackupName(g.Key, out var createdAt)
                ? new BackupObjects(g.Key, createdAt, g.Select(x => x.Object).ToList())
                : null)
            .OfType<BackupObjects>();

    private static async Task<List<S3Object>> ListObjectsAsync(IAmazonS3 client, string bucket, string prefix)
    {
        var all = new List<S3Object>();
        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = prefix };
        while (true)
        {
            var response = await client.ListObjectsV2Async(request);
            // In SDK v4 empty collections come back as null.
            all.AddRange(response.S3Objects ?? new List<S3Object>());
            if (response.IsTruncated != true)
                return all;
            request.ContinuationToken = response.NextContinuationToken;
        }
    }

    /// <summary>"&lt;prefix&gt;/" (already scoped to the container), or "" with no prefix.</summary>
    public static string Root(S3Config s3)
    {
        var prefix = s3.Prefix.Trim('/');
        return prefix.Length == 0 ? "" : prefix + "/";
    }

    public static string Key(S3Config s3, string backupName, string fileName) => $"{Root(s3)}{backupName}/{fileName}";

    private static IAmazonS3 CreateClient(S3Config s3)
    {
        var config = new AmazonS3Config();
        if (!string.IsNullOrWhiteSpace(s3.Region))
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(s3.Region);
        if (!string.IsNullOrWhiteSpace(s3.Endpoint))
        {
            config.ServiceURL = s3.Endpoint;
            if (!string.IsNullOrWhiteSpace(s3.Region))
                config.AuthenticationRegion = s3.Region;
        }
        config.ForcePathStyle = s3.ForcePathStyle;

        if (string.IsNullOrWhiteSpace(s3.Profile))
            return new AmazonS3Client(config);

        if (!new CredentialProfileStoreChain().TryGetAWSCredentials(s3.Profile, out AWSCredentials credentials))
            throw new InvalidOperationException($"AWS profile '{s3.Profile}' not found in ~/.aws/credentials or ~/.aws/config");
        return new AmazonS3Client(credentials, config);
    }
}
