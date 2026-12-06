using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kinetic3D.Infrastructure.Services;

/// <summary>
/// Kalo Pay webhook signature: X-KaloPay-Signature = "sha256=" + hex(HMAC-SHA256(webhook_secret, "{timestamp}.{raw body}")),
/// X-KaloPay-Timestamp = Unix seconds, rejected when more than 300 s away from now.
/// </summary>
public static class KaloPaySignature
{
    public const string Prefix = "sha256=";
    public const long ToleranceSeconds = 300;

    public static string Compute(string secret, string timestamp, byte[] rawBody)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var signed = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, signed, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, signed, prefix.Length, rawBody.Length);

        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);
        return Prefix + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool Verify(string secret, string? timestamp, string? signature, byte[] rawBody, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(signature)) return false;
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - seconds) > ToleranceSeconds) return false;

        var expected = Encoding.UTF8.GetBytes(Compute(secret, timestamp, rawBody));
        var provided = Encoding.UTF8.GetBytes(signature);
        return expected.Length == provided.Length && CryptographicOperations.FixedTimeEquals(expected, provided);
    }
}
