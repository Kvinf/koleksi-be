using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Koleksi.Infrastructure.Payments;

/// <summary>
/// DOKU's request and notification signature (the "non-SNAP" scheme used by DOKU Checkout).
/// </summary>
/// <remarks>
/// <para>
/// The signed text is lines joined by a single <c>\n</c>, with no trailing newline:
/// <c>Client-Id</c>, <c>Request-Id</c>, <c>Request-Timestamp</c>, <c>Request-Target</c> (the path only) and
/// <c>Digest</c> (base64 of the SHA-256 of the exact body bytes). The signature is
/// <c>HMACSHA256=</c> followed by base64 of the HMAC-SHA256 of that text under the secret key. A GET has no body,
/// so its text has no <c>Digest</c> line.
/// </para>
/// <para>
/// Like <see cref="PaymentWebhookVerifier"/> this type has no network access, no configuration and no logging.
/// </para>
/// </remarks>
internal static class DokuSignature
{
    public const string Prefix = "HMACSHA256=";

    /// <summary>
    /// How far a notification's timestamp may sit from now before it is refused as a replay. DOKU retries a
    /// notification it got no 2xx for after 30 minutes, 6 hours and 12 hours, and a retry may carry the original
    /// timestamp, so anything tighter than about 12.5 hours would refuse the retry that is meant to rescue a missed
    /// payment. A replay inside this window is harmless: the signature still has to match, and processing is
    /// idempotent (the event id is derived from the invoice and status, and a second settlement is a no-op).
    /// </summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromHours(13);

    /// <summary><c>yyyy-MM-ddTHH:mm:ssZ</c>, UTC, no fractional seconds, as DOKU's examples show.</summary>
    public static string Timestamp(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string Digest(ReadOnlySpan<byte> body) => Convert.ToBase64String(SHA256.HashData(body));

    /// <summary>Builds the text that is signed. Pass <c>null</c> for <paramref name="digest"/> on a GET.</summary>
    public static string Component(
        string clientId, string requestId, string timestamp, string requestTarget, string? digest)
    {
        var text = $"Client-Id:{clientId}\nRequest-Id:{requestId}\nRequest-Timestamp:{timestamp}\nRequest-Target:{requestTarget}";
        return digest is null ? text : text + "\nDigest:" + digest;
    }

    public static string Sign(byte[] secret, string component) =>
        Prefix + Convert.ToBase64String(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(component)));

    /// <summary>Checks a notification's <c>Signature</c> header against the raw body, in constant time.</summary>
    public static bool IsAuthentic(
        byte[] secret,
        string clientId,
        string? requestId,
        string? timestamp,
        string requestTarget,
        string rawBody,
        string? signatureHeader,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(rawBody);

        if (string.IsNullOrWhiteSpace(requestId)
            || string.IsNullOrWhiteSpace(timestamp)
            || string.IsNullOrWhiteSpace(signatureHeader)
            || !signatureHeader.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        // A signed notification is replayable by anyone who ever saw one, so a stale timestamp is refused.
        if (!DateTimeOffset.TryParse(
                timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var sent)
            || (now - sent).Duration() > MaxClockSkew)
        {
            return false;
        }

        byte[] received;
        try
        {
            received = Convert.FromBase64String(signatureHeader[Prefix.Length..]);
        }
        catch (FormatException)
        {
            return false;
        }

        var digest = Digest(Encoding.UTF8.GetBytes(rawBody));
        var expected = HMACSHA256.HashData(
            secret,
            Encoding.UTF8.GetBytes(Component(clientId, requestId, timestamp, requestTarget, digest)));

        return CryptographicOperations.FixedTimeEquals(received, expected);
    }
}
