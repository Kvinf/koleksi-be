namespace Koleksi.Application.Abstractions;

/// <summary>
/// Asks a courier-aggregator to create the shipment (and its waybill) for an order, so the seller does not
/// book the courier by hand.
/// </summary>
/// <remarks>
/// The push side of delivery tracking is <see cref="IDeliveryWebhookProvider"/>; this is the "make the request" side.
/// A stage with no aggregator uses the not-configured stand-in and the seller types a waybill as before.
/// </remarks>
public interface IShipmentBooker
{
    /// <summary>Whether a booking can be made at all in this stage.</summary>
    bool IsConfigured { get; }

    /// <summary>Whether this booker can ship with the courier the buyer paid for (an instant courier, for one, needs map coordinates we do not hold).</summary>
    bool Supports(string courierCode);

    /// <summary>
    /// Creates the shipment. Repeating a call with the same <see cref="ShipmentBookingRequest.Reference"/> must return
    /// the shipment already made, not a second one: the caller retries after a failure that came after the booking.
    /// </summary>
    /// <exception cref="ShipmentBookingException">The aggregator refused, was unreachable, or answered without a waybill.</exception>
    Task<BookedShipment> BookAsync(ShipmentBookingRequest request, CancellationToken ct);

    /// <summary>The parcel's journey so far, read from the aggregator. <c>null</c> when it does not know the booking.</summary>
    /// <exception cref="ShipmentBookingException">The aggregator was unreachable or refused.</exception>
    Task<ShipmentTracking?> GetTrackingAsync(string providerOrderId, CancellationToken ct);

    /// <summary>
    /// A link to the printable shipping label (PDF) for the booking. <c>null</c> when the aggregator has none to give
    /// (its plan may not include labels); the caller then prints its own.
    /// </summary>
    /// <exception cref="ShipmentBookingException">The aggregator was unreachable.</exception>
    Task<string?> GetLabelUrlAsync(string providerOrderId, CancellationToken ct);
}

/// <param name="Status">The aggregator's current status word for the parcel (for example <c>in_transit</c>).</param>
/// <param name="TrackingLink">The courier's own page for the parcel, when it gives one.</param>
/// <param name="History">Oldest first.</param>
public sealed record ShipmentTracking(string? Status, string? TrackingLink, IReadOnlyList<ShipmentTrackingEvent> History);

/// <param name="Note">What the courier wrote for this step; free text from a third party, to be shown as text only.</param>
public sealed record ShipmentTrackingEvent(string? Status, string? Note, DateTimeOffset? At);

/// <param name="Reference">Our order number. The aggregator keeps it, which is how a pushed delivery notice finds the order again.</param>
/// <param name="CourierCode">Our courier code (<c>jne</c>, <c>sicepat</c>, ...); the booker maps it to the provider's own.</param>
/// <param name="ItemName">One line describing the parcel's contents.</param>
/// <param name="ItemValueRupiah">Declared value of the goods, whole rupiah.</param>
/// <param name="WeightGrams">Weight of the whole parcel.</param>
public sealed record ShipmentBookingRequest(
    string Reference,
    string CourierCode,
    ShipmentParty Origin,
    ShipmentParty Destination,
    string ItemName,
    long ItemValueRupiah,
    int WeightGrams);

/// <summary>One end of a shipment: who, where, and how to reach them.</summary>
public sealed record ShipmentParty(string ContactName, string Phone, string Address, string PostalCode);

/// <param name="ProviderOrderId">The aggregator's id for the booking.</param>
/// <param name="Waybill">The courier's tracking number for the parcel.</param>
public sealed record BookedShipment(string ProviderOrderId, string Waybill);

/// <summary>A booking that did not happen. <see cref="Code"/> is a stable <c>shipment.*</c> code the frontend can switch on.</summary>
public sealed class ShipmentBookingException : Exception
{
    public ShipmentBookingException(string code, string message) : base(message) => Code = code;

    public ShipmentBookingException(string code, string message, Exception innerException)
        : base(message, innerException) => Code = code;

    public string Code { get; }
}
