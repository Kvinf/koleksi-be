using Amazon.S3;
using Amazon.S3.Model;
using Koleksi.Application.Abstractions;

namespace Koleksi.Infrastructure.Media;

/// <summary>
/// Signs short-lived read links to the private bucket, for staff reviewing a store's documents.
/// </summary>
/// <remarks>
/// <para>
/// Only a key with a private-document prefix is ever signed. A key of any other kind (a public listing photo, or text that
/// merely looks like a path) answers <c>null</c>, so naming a key here cannot turn the admin Lambda's read permission into a
/// general-purpose reader of the bucket.
/// </para>
/// <para>
/// With no private bucket configured the answer is <c>null</c> as well: the review screen then says the document is
/// unavailable rather than failing to start.
/// </para>
/// </remarks>
internal sealed class S3PrivateDocumentLinks(IAmazonS3 s3, string privateBucket) : IPrivateDocumentLinks
{
    private static readonly string[] PrivatePrefixes =
    [
        MediaKeys.PrefixFor(MediaPurpose.IdentityDocument) + "/",
        MediaKeys.PrefixFor(MediaPurpose.StoreDocument) + "/",
    ];

    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);

    public Task<Uri?> CreateReadUrlAsync(string storageKey, TimeSpan lifetime, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);

        if (string.IsNullOrWhiteSpace(privateBucket)
            || storageKey.Contains("..", StringComparison.Ordinal)
            || !PrivatePrefixes.Any(prefix => storageKey.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return Task.FromResult<Uri?>(null);
        }

        var request = new GetPreSignedUrlRequest
        {
            BucketName = privateBucket,
            Key = storageKey,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.Add(lifetime > MaxLifetime ? MaxLifetime : lifetime),
        };

        return Task.FromResult<Uri?>(new Uri(s3.GetPreSignedURL(request)));
    }
}
