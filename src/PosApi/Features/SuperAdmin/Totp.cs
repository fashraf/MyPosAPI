using System.Security.Cryptography;
using System.Text;

namespace PosApi.Features.SuperAdmin;

/// <summary>
/// Authenticator-app codes (RFC 6238: HMAC-SHA1, 30-second steps, 6 digits), as Google Authenticator, Microsoft
/// Authenticator, 1Password and others produce them. One step either side is accepted for clock drift.
/// </summary>
public static class Totp
{
    private const string B32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => Base32(RandomNumberGenerator.GetBytes(20));

    public static string Uri(string secret, string account, string issuer) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}?secret={secret}&issuer={System.Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits=6&period=30";

    public static long StepNow(DateTime? utc = null) => new DateTimeOffset(utc ?? DateTime.UtcNow).ToUnixTimeSeconds() / 30;

    public static string Code(string secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        for (var i = 7; i >= 0; i--) { counter[i] = (byte)(step & 0xff); step >>= 8; }
        using var h = new HMACSHA1(FromBase32(secret));
        var hash = h.ComputeHash(counter.ToArray());
        var o = hash[^1] & 0x0f;
        var bin = ((hash[o] & 0x7f) << 24) | (hash[o + 1] << 16) | (hash[o + 2] << 8) | hash[o + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    /// <summary>The matching step (to refuse the same code twice), or null. Codes at or before <paramref name="lastUsed"/> are refused.</summary>
    public static long? Verify(string secret, string? code, long? lastUsed, DateTime? utc = null)
    {
        var c = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (c.Length != 6) return null;
        var now = StepNow(utc);
        for (var s = now - 1; s <= now + 1; s++)
        {
            if (lastUsed is not null && s <= lastUsed) continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, s)), Encoding.ASCII.GetBytes(c))) return s;
        }
        return null;
    }

    public static string Base32(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(B32[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(B32[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] FromBase32(string s)
    {
        var clean = s.Trim().TrimEnd('=').Replace(" ", "").ToUpperInvariant();
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var ch in clean)
        {
            var v = B32.IndexOf(ch);
            if (v < 0) throw new FormatException("Not base32.");
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { output.Add((byte)((buffer >> (bits - 8)) & 0xff)); bits -= 8; }
        }
        return output.ToArray();
    }
}
