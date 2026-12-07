namespace PgDocker.Services;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Passphrase encryption for backup archives, streamed so multi-GB files never sit in memory.
/// Format: "PGDENC1\0" | salt(16) | iv(16) | AES-256-CBC ciphertext | HMAC-SHA256(32) over everything before it.
/// Encrypt-then-MAC: a wrong passphrase or a modified file is rejected before anything is decrypted.
/// </summary>
public static class BackupCrypto
{
    public const string Extension = ".enc";
    public const string KeyVariable = "PGDOCKER_ENCRYPTION_KEY";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("PGDENC1\0");
    private const int Iterations = 600_000;
    private const int TagSize = 32;

    public static string PassphraseFromEnvironment() =>
        Environment.GetEnvironmentVariable(KeyVariable) is { Length: > 0 } key
            ? key
            : throw new InvalidOperationException($"Encryption is on but {KeyVariable} is not set");

    public static void EncryptFile(string inputPath, string outputPath, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(16);
        var (encKey, macKey) = DeriveKeys(passphrase, salt);

        using var output = File.Create(outputPath);
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        var header = Magic.Concat(salt).Concat(iv).ToArray();
        output.Write(header);
        hmac.AppendData(header);

        using (var aes = Aes.Create())
        using (var encryptor = aes.CreateEncryptor(encKey, iv))
        using (var macStream = new MacStream(output, hmac))
        using (var crypto = new CryptoStream(macStream, encryptor, CryptoStreamMode.Write, leaveOpen: true))
        using (var input = File.OpenRead(inputPath))
        {
            input.CopyTo(crypto);
        }

        output.Write(hmac.GetHashAndReset());
    }

    public static void DecryptFile(string inputPath, string outputPath, string passphrase)
    {
        using var input = File.OpenRead(inputPath);
        var headerSize = Magic.Length + 32;
        if (input.Length < headerSize + TagSize)
            throw new InvalidDataException($"{Path.GetFileName(inputPath)} is not a pgdocker encrypted file");

        var header = new byte[headerSize];
        input.ReadExactly(header);
        if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException($"{Path.GetFileName(inputPath)} is not a pgdocker encrypted file");

        var salt = header[Magic.Length..(Magic.Length + 16)];
        var iv = header[(Magic.Length + 16)..];
        var (encKey, macKey) = DeriveKeys(passphrase, salt);
        var cipherLength = input.Length - headerSize - TagSize;

        // Pass 1: authenticate. Nothing is decrypted from a file that fails here.
        using (var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey))
        {
            hmac.AppendData(header);
            CopyRange(input, cipherLength, chunk => hmac.AppendData(chunk));
            var tag = new byte[TagSize];
            input.ReadExactly(tag);
            if (!CryptographicOperations.FixedTimeEquals(tag, hmac.GetHashAndReset()))
                throw new CryptographicException($"Cannot decrypt {Path.GetFileName(inputPath)}: wrong {KeyVariable} or the file was modified");
        }

        // Pass 2: decrypt.
        input.Position = headerSize;
        using var aes = Aes.Create();
        using var output = File.Create(outputPath);
        using var crypto = new CryptoStream(output, aes.CreateDecryptor(encKey, iv), CryptoStreamMode.Write);
        CopyRange(input, cipherLength, chunk => crypto.Write(chunk));
    }

    private static (byte[] Enc, byte[] Mac) DeriveKeys(string passphrase, byte[] salt)
    {
        var keys = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, 64);
        return (keys[..32], keys[32..]);
    }

    private static void CopyRange(Stream input, long length, Action<ReadOnlySpan<byte>> sink)
    {
        var buffer = new byte[81920];
        while (length > 0)
        {
            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read == 0)
                throw new EndOfStreamException();
            sink(buffer.AsSpan(0, read));
            length -= read;
        }
    }

    /// <summary>Feeds every ciphertext byte written to the file into the HMAC as well.</summary>
    private sealed class MacStream(Stream inner, IncrementalHash hmac) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            hmac.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
        }

        public override void Flush() => inner.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
