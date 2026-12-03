using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Koleksi.Application.Abstractions;

namespace Koleksi.Infrastructure.Delivery;

/// <summary>
/// Biteship's order webhook, turned into "this parcel moved" / "this parcel was delivered".
/// </summary>
/// <remarks>
/// <para>
/// Biteship does not sign its webhooks. The most it offers is one extra header whose name and value we choose when the
/// webhook is added in its dashboard, so that header proves only that the caller knows our secret. The body is therefore
/// treated as a doorbell, not as evidence: the status is read back from Biteship's own API with our key, and that answer
/// is what moves the order. Someone who learns the header secret can make us ask Biteship a question, never make an order delivered.
/// </para>
/// <para>
/// The payload carries Biteship's order id but not our reference, so the same read-back is how the order number
/// (<c>reference_id</c>, the number we gave when booking) is found. Nothing is stored for the lookup.
/// </para>
/// <para>
/// Biteship checks a new webhook with a POST that has an empty body and wants a 2xx. With the right header that is
/// answered with a notification nobody acts on (<see cref="DeliveryState.Unknown"/>); without it, it is refused like any other.
/// </para>
/// </remarks>
internal sealed class BiteshipDeliveryWebhookProvider(IDeliveryWebhookSecret secret, BiteshipClient client) : IDeliveryWebhookProvider
{
    public const string ProviderName = "biteship";

    /// <summary>The header to enter as the webhook's "signature key" in the Biteship dashboard; the secret is its value.</summary>
    public const string AuthHeader = "X-Koleksi-Webhook-Key";

    private const string DeliveryIdHeader = "X-Biteship-Delivery-Id";
    private const int MaxFieldLength = 128;

    public string Name => ProviderName;

    public async Task<DeliveryNotification?> VerifyAndParseAsync(
        string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rawBody);
        ArgumentNullException.ThrowIfNull(headers);

        headers.TryGetValue(AuthHeader, out var presented);

        // No header, nothing to compare, and the key is not fetched for it.
        if (string.IsNullOrEmpty(presented))
        {
            return null;
        }

        var key = await secret.GetAsync(ct).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), key))
        {
            return null;
        }

        // Retries of one delivery share this id, so it is what makes the same event apply once.
        headers.TryGetValue(DeliveryIdHeader, out var deliveryId);
        var eventId = string.IsNullOrWhiteSpace(deliveryId) || deliveryId.Length > MaxFieldLength
            ? $"biteship-{Guid.NewGuid():N}"
            : deliveryId.Trim();

        var biteshipOrderId = ReadOrderId(rawBody);
        if (biteshipOrderId is null)
        {
            // The saving check, or an event type we do not act on (price, waybill): genuine, nothing to apply.
            return Nothing(eventId);
        }

        BiteshipOrder? order;
        try
        {
            order = await client.GetOrderAsync(biteshipOrderId, ct).ConfigureAwait(false);
        }
        catch (ShipmentBookingException failure)
        {
            // Our own call to Biteship failed (down, bad key). The notice may be genuine: 503, so Biteship sends it again.
            throw new DeliveryVerificationUnavailableException("Biteship could not be asked about the order.", failure);
        }

        if (order?.ReferenceId is not { } orderNumber || orderNumber.Length > MaxFieldLength)
        {
            return Nothing(eventId);
        }

        return new DeliveryNotification(eventId, orderNumber, Map(order.Status));
    }

    /// <summary>Biteship's order status in our terms. Pickup scheduling and failures are not movement.</summary>
    internal static DeliveryState Map(string? status) =>
        (status ?? string.Empty).Trim().ToLower(CultureInfo.InvariantCulture) switch
        {
            "delivered" => DeliveryState.Delivered,
            "picked" or "in_transit" or "dropping_off" => DeliveryState.InTransit,
            _ => DeliveryState.Unknown,
        };

    /// <summary>The order id of an <c>order.status</c> event; <c>null</c> for an empty body, another event, or anything unreadable.</summary>
    internal static string? ReadOrderId(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(rawBody);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("event", out var kind)
                || kind.ValueKind != JsonValueKind.String
                || !string.Equals(kind.GetString(), "order.status", StringComparison.Ordinal)
                || !root.TryGetProperty("order_id", out var id)
                || id.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var text = id.GetString()?.Trim();
            return string.IsNullOrEmpty(text) || text.Length > MaxFieldLength ? null : text;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DeliveryNotification Nothing(string eventId) => new(eventId, "-", DeliveryState.Unknown);
}
