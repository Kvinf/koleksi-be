using System.Globalization;
using Koleksi.Application.Abstractions;

namespace Koleksi.Infrastructure.Delivery;

/// <summary>Books a parcel with Biteship and returns the courier's waybill.</summary>
/// <remarks>
/// <para>
/// Our order number goes in as Biteship's <c>reference_id</c>, which does two jobs: Biteship refuses a second booking with
/// the same reference (the client then returns the first one, so a retry after a failed save books nothing twice), and
/// the webhook reads it back to find our order.
/// </para>
/// <para>
/// Courier codes are mapped here and nowhere else. An instant courier (GoSend) needs map coordinates, which an address
/// here does not carry, so it is left out: the seller books it with the courier and types the waybill.
/// </para>
/// </remarks>
internal sealed class BiteshipShipmentBooker(BiteshipClient client) : IShipmentBooker
{
    internal static readonly Dictionary<string, (string Company, string Type)> Couriers =
        new(StringComparer.Ordinal)
        {
            ["jne"] = ("jne", "reg"),
            ["jnt"] = ("jnt", "ez"),
            ["sicepat"] = ("sicepat", "reg"),
            ["anteraja"] = ("anteraja", "reg"),
        };

    public bool IsConfigured => true;

    public bool Supports(string courierCode) => Couriers.ContainsKey(courierCode);

    public async Task<BookedShipment> BookAsync(ShipmentBookingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Couriers.TryGetValue(request.CourierCode, out var courier))
        {
            throw new ShipmentBookingException(
                "shipment.courier_unsupported", $"Courier '{request.CourierCode}' cannot be booked through Biteship.");
        }

        var body = new Dictionary<string, object?>
        {
            ["origin_contact_name"] = request.Origin.ContactName,
            ["origin_contact_phone"] = request.Origin.Phone,
            ["origin_address"] = request.Origin.Address,
            ["origin_postal_code"] = PostalCode(request.Origin.PostalCode),
            ["destination_contact_name"] = request.Destination.ContactName,
            ["destination_contact_phone"] = request.Destination.Phone,
            ["destination_address"] = request.Destination.Address,
            ["destination_postal_code"] = PostalCode(request.Destination.PostalCode),
            ["courier_company"] = courier.Company,
            ["courier_type"] = courier.Type,
            ["delivery_type"] = "now",
            ["reference_id"] = request.Reference,
            ["items"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = request.ItemName,
                    ["category"] = "collection",
                    ["value"] = request.ItemValueRupiah,
                    ["quantity"] = 1,
                    ["weight"] = request.WeightGrams,
                },
            },
        };

        var order = await client.CreateOrderAsync(body, ct).ConfigureAwait(false);

        // Some couriers hand the waybill over only once a driver is allocated. Without it there is nothing for the seller
        // or buyer to track yet; the booking exists and a retry returns it, so say "try again shortly" rather than fail it.
        if (string.IsNullOrWhiteSpace(order.Waybill))
        {
            throw new ShipmentBookingException(
                "shipment.waybill_pending", "The courier has not issued a waybill yet. Try again in a moment.");
        }

        return new BookedShipment(order.Id, order.Waybill);
    }

    public async Task<ShipmentTracking?> GetTrackingAsync(string providerOrderId, CancellationToken ct)
    {
        var order = await client.GetOrderAsync(providerOrderId, ct).ConfigureAwait(false);
        return order is null
            ? null
            : new ShipmentTracking(
                order.Status,
                order.Link,
                (order.History ?? [])
                    .OrderBy(item => item.UpdatedAt ?? DateTimeOffset.MinValue)
                    .Select(item => new ShipmentTrackingEvent(item.Status, item.Note, item.UpdatedAt))
                    .ToList());
    }

    public Task<string?> GetLabelUrlAsync(string providerOrderId, CancellationToken ct) =>
        client.GetLabelUrlAsync(providerOrderId, ct);

    /// <summary>Biteship takes the postal code as a number. Ours is already five checked digits; anything else is sent as zero and refused there.</summary>
    private static int PostalCode(string postalCode) =>
        int.TryParse(postalCode, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
}
