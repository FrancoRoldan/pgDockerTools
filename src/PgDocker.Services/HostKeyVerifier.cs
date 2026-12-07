namespace PgDocker.Services;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>Decides whether an SSH server's host key is trusted, the way OpenSSH does.</summary>
public static class HostKeyVerifier
{
    /// <summary>"SHA256:..." as printed by ssh and ssh-keygen -lf.</summary>
    public static string Fingerprint(byte[] hostKey) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(hostKey)).TrimEnd('=');

    /// <param name="pinnedFingerprint">When set, the key must match it and known_hosts is not read.</param>
    public static bool IsTrusted(string host, int port, string keyType, byte[] hostKey,
        string? pinnedFingerprint, string? knownHostsPath)
    {
        if (!string.IsNullOrWhiteSpace(pinnedFingerprint))
            return Normalize(pinnedFingerprint) == Normalize(Fingerprint(hostKey));

        if (knownHostsPath == null || !File.Exists(knownHostsPath))
            return false;

        var name = port == 22 ? host : $"[{host}]:{port}";
        var trusted = false;
        foreach (var raw in File.ReadLines(knownHostsPath))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var marker = fields[0].StartsWith('@') ? fields[0] : null;
            if (marker != null)
                fields = fields[1..];
            if (fields.Length < 3 || !HostMatches(fields[0], name) || fields[1] != keyType)
                continue;

            byte[] key;
            try { key = Convert.FromBase64String(fields[2]); }
            catch (FormatException) { continue; }

            if (!key.AsSpan().SequenceEqual(hostKey))
                continue;
            if (marker == "@revoked")
                return false; // a revoked key is never trusted, even if listed again
            if (marker == null)
                trusted = true;
        }
        return trusted;
    }

    private static string Normalize(string fingerprint) =>
        fingerprint.Trim().Replace("SHA256:", "", StringComparison.OrdinalIgnoreCase).TrimEnd('=');

    private static bool HostMatches(string patterns, string name)
    {
        // Hashed entry: |1|base64(salt)|base64(HMAC-SHA1(salt, name))
        if (patterns.StartsWith("|1|"))
        {
            var parts = patterns.Split('|');
            if (parts.Length != 4)
                return false;
            try
            {
                using var hmac = new HMACSHA1(Convert.FromBase64String(parts[2]));
                return hmac.ComputeHash(Encoding.ASCII.GetBytes(name)).AsSpan()
                    .SequenceEqual(Convert.FromBase64String(parts[3]));
            }
            catch (FormatException) { return false; }
        }

        var matched = false;
        foreach (var pattern in patterns.Split(','))
        {
            var negated = pattern.StartsWith('!');
            var glob = "^" + Regex.Escape(negated ? pattern[1..] : pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            if (Regex.IsMatch(name, glob, RegexOptions.IgnoreCase))
            {
                if (negated)
                    return false;
                matched = true;
            }
        }
        return matched;
    }
}
