using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Koleksi.Infrastructure.Payments;

/// <summary>
/// DOKU's SNAP (Bank Indonesia standard) request signatures, used by Kirim DOKU disbursement. Separate from
/// <see cref="DokuSignature"/>, which is the older non-SNAP scheme DOKU Checkout uses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Access token</b> (<c>POST /authorization/v1/access-token/b2b</c>): <c>X-SIGNATURE</c> is base64 of
/// SHA256withRSA (PKCS#1 v1.5) under the merchant's private key, over <c>clientId + "|" + X-TIMESTAMP</c>.
/// </para>
/// <para>
/// <b>Transaction</b> (every other call): <c>X-SIGNATURE</c> is base64 of HMAC-SHA512 under the client secret, over
/// <c>METHOD:path:accessToken:lowerhex(SHA-256(minified body)):X-TIMESTAMP</c>. The body hashed is the exact bytes sent,
/// which this code writes compact, so it is already minified.
/// </para>
/// <para>No network, no configuration, no logging.</para>
/// </remarks>
internal static class DokuSnapSignature
{
    private static readonly TimeSpan Jakarta = TimeSpan.FromHours(7);

    /// <summary><c>yyyy-MM-ddTHH:mm:ss+07:00</c>, Jakarta time, as SNAP's examples show.</summary>
    public static string Timestamp(DateTimeOffset now) =>
        now.ToOffset(Jakarta).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public static string TokenStringToSign(string clientId, string timestamp) => clientId + "|" + timestamp;

    public static string SignToken(RSA privateKey, string clientId, string timestamp)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        var signature = privateKey.SignData(
            Encoding.UTF8.GetBytes(TokenStringToSign(clientId, timestamp)), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Convert.ToBase64String(signature);
    }

    public static string TransactionStringToSign(string method, string path, string accessToken, ReadOnlySpan<byte> body, string timestamp) =>
        string.Join(
            ':',
            method.ToUpperInvariant(),
            path,
            accessToken,
            Convert.ToHexStringLower(SHA256.HashData(body)),
            timestamp);

    public static string SignTransaction(
        byte[] clientSecret, string method, string path, string accessToken, ReadOnlySpan<byte> body, string timestamp)
    {
        ArgumentNullException.ThrowIfNull(clientSecret);
        var text = TransactionStringToSign(method, path, accessToken, body, timestamp);
        return Convert.ToBase64String(HMACSHA512.HashData(clientSecret, Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>SNAP's <c>X-EXTERNAL-ID</c>: numeric, unique per day. 18 random digits.</summary>
    public static string ExternalId()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        var value = BitConverter.ToUInt64(bytes) % 1_000_000_000_000_000_000UL;
        return value.ToString("D18", CultureInfo.InvariantCulture);
    }
}
