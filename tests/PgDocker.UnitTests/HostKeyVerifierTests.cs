using System.Security.Cryptography;
using System.Text;
using PgDocker.Services;

namespace PgDocker.UnitTests;

public class HostKeyVerifierTests : IDisposable
{
    private static readonly byte[] Key = Enumerable.Range(1, 51).Select(i => (byte)i).ToArray();
    private static readonly byte[] OtherKey = Enumerable.Range(2, 51).Select(i => (byte)i).ToArray();
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"known_hosts-{Guid.NewGuid():N}");

    public void Dispose() => File.Delete(_file);

    private bool Trusted(string knownHosts, string host = "franco-pc", int port = 22, byte[]? key = null)
    {
        File.WriteAllText(_file, knownHosts);
        return HostKeyVerifier.IsTrusted(host, port, "ssh-ed25519", key ?? Key, null, _file);
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b);

    [Fact]
    public void PlainEntry_WithSameKey_IsTrusted() =>
        Assert.True(Trusted($"other,franco-pc ssh-ed25519 {B64(Key)}\n"));

    [Fact]
    public void PlainEntry_WithDifferentKey_IsRejected() =>
        Assert.False(Trusted($"franco-pc ssh-ed25519 {B64(OtherKey)}\n"));

    [Fact]
    public void UnknownHost_IsRejected() =>
        Assert.False(Trusted($"another-pc ssh-ed25519 {B64(Key)}\n"));

    [Fact]
    public void NonStandardPort_UsesBracketForm()
    {
        Assert.True(Trusted($"[franco-pc]:2222 ssh-ed25519 {B64(Key)}\n", port: 2222));
        Assert.False(Trusted($"franco-pc ssh-ed25519 {B64(Key)}\n", port: 2222));
    }

    [Fact]
    public void HashedEntry_IsTrusted()
    {
        var salt = RandomNumberGenerator.GetBytes(20);
        var hash = new HMACSHA1(salt).ComputeHash(Encoding.ASCII.GetBytes("franco-pc"));
        Assert.True(Trusted($"|1|{B64(salt)}|{B64(hash)} ssh-ed25519 {B64(Key)}\n"));
    }

    [Fact]
    public void RevokedKey_IsRejectedEvenIfListed() =>
        Assert.False(Trusted($"franco-pc ssh-ed25519 {B64(Key)}\n@revoked * ssh-ed25519 {B64(Key)}\n"));

    [Fact]
    public void PinnedFingerprint_MustMatch()
    {
        var fingerprint = HostKeyVerifier.Fingerprint(Key);
        Assert.True(HostKeyVerifier.IsTrusted("x", 22, "ssh-ed25519", Key, fingerprint, null));
        Assert.False(HostKeyVerifier.IsTrusted("x", 22, "ssh-ed25519", OtherKey, fingerprint, null));
    }
}
