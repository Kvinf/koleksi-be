using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace Koleksi.Application.Features.Orders;

/// <summary>Attaches tracking and marks an order shipped, on behalf of the seller.</summary>
/// <remarks>The call site <c>ship.tsx</c>'s own <c>TODO(api)</c> comment already names.</remarks>
public sealed partial class MarkOrderShippedHandler(
    IOrderRepository orders,
    IMediaStorage media,
    IShippingClaimStore claims,
    IDeliveryTracker tracker,
    IShipmentBooker booker,
    IProfileRepository profiles,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<MarkOrderShippedHandler> logger)
{
    /// <summary>Heaviest parcel a seller may declare when the courier is booked for them. Bounds what a booking can cost.</summary>
    public const int MaxWeightGrams = 50_000;

    /// <summary>
    /// How far ahead of UTC's today a ship date may be. A seller in Jakarta is already on
    /// tomorrow's date for the first seven hours of UTC's day, and that is not a future date to them.
    /// </summary>
    private const int ShipDateToleranceDays = 1;

    public async Task<FulfillOrderOutcome> HandleAsync(MarkOrderShippedCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var sellerId = currentUser.RequireUserId();
        var order = await orders.FindAsync(command.OrderId, ct).ConfigureAwait(false);

        // A stranger gets the answer a missing order gets, so the route cannot be used to probe
        // which order ids exist. A party in the wrong role (the buyer) keeps the coded refusal.
        if (order is null || !IsParty(order, sellerId))
        {
            return FulfillOrderOutcome.NotFound;
        }

        if (!string.Equals(order.SellerId, sellerId, StringComparison.Ordinal))
        {
            throw DomainException.For("order.forbidden", "Only the seller can perform this action.");
        }

        if (command.ShippedOn > DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(ShipDateToleranceDays))
        {
            throw DomainException.For("shipment.shipped_on_future", "The shipping date cannot be in the future.");
        }

        // No waybill typed and a booking service connected: we make the shipment and take the waybill from it.
        // A typed waybill always wins, so a seller can still ship by hand (an instant courier, or a booking that failed).
        var booking = string.IsNullOrWhiteSpace(command.TrackingNumber) && booker.IsConfigured;
        var proofsChecked = false;
        var trackingNumber = command.TrackingNumber;
        string? providerOrderId = null;

        if (booking)
        {
            // Everything that can refuse runs before the courier is booked: a booking can cost money and a refusal after
            // it would leave a courier on the way to a parcel the order does not know about.
            order.EnsureShippable(sellerId);

            if (!booker.Supports(order.Courier.CourierCode))
            {
                throw DomainException.For(
                    "shipment.courier_unsupported",
                    "This courier cannot be booked from here. Book it with the courier and enter the waybill.");
            }

            if (command.WeightGrams is not { } weight || weight < 1 || weight > MaxWeightGrams)
            {
                throw DomainException.For(
                    "shipment.weight_invalid", $"Enter the parcel weight in grams, between 1 and {MaxWeightGrams}.");
            }

            // The packed-parcel photo is the only proof up front: the label does not exist until the booking is made.
            await EnsureProofsUploadedAsync(sellerId, command with { TrackingLabelPhotoKey = null }, ct).ConfigureAwait(false);
            proofsChecked = true;

            var origin = await PickupAsync(sellerId, command, ct).ConfigureAwait(false);
            var request = new ShipmentBookingRequest(
                order.OrderNumber,
                order.Courier.CourierCode,
                origin,
                new ShipmentParty(
                    order.ShipTo.RecipientName,
                    order.ShipTo.Phone,
                    $"{order.ShipTo.Street}, {order.ShipTo.City}, {order.ShipTo.Province}",
                    order.ShipTo.PostalCode),
                ParcelDescription(order),
                order.ItemsTotal.Rupiah,
                weight);

            try
            {
                var booked = await booker.BookAsync(request, ct).ConfigureAwait(false);
                trackingNumber = booked.Waybill;
                providerOrderId = booked.ProviderOrderId;
            }
            catch (ShipmentBookingException refused)
            {
                LogBookingFailed(logger, order.OrderNumber, refused.Code, refused);
                throw DomainException.For(refused.Code, refused.Message);
            }
        }

        // A waybill the seller typed keeps both proofs (the label photo is dispute evidence); a booked one has only the parcel photo.
        if (!booking && string.IsNullOrWhiteSpace(command.TrackingLabelPhotoKey))
        {
            throw DomainException.For("shipment.proof_required", "Upload both proof photos for this shipment.");
        }

        var shipment = booking
            ? Shipment.CreateBooked(order.Courier.CourierCode, trackingNumber ?? string.Empty, command.PackedParcelPhotoKey, command.ShippedOn, providerOrderId)
            : Shipment.Create(
                order.Courier.CourierCode, trackingNumber ?? string.Empty,
                command.PackedParcelPhotoKey, command.TrackingLabelPhotoKey!, command.ShippedOn);

        // The domain's own state and courier rules run first, in memory, so a refusal for those
        // reasons costs no storage requests; nothing is saved until the proofs below check out.
        var expectedVersion = order.Version;
        order.MarkShipped(shipment, sellerId, clock);

        // Both proofs must be the seller's own shipping uploads that really exist: the proof is the
        // evidence in a dispute, so it cannot point at someone else's photo or at an avatar.
        if (!proofsChecked)
        {
            await EnsureProofsUploadedAsync(sellerId, command, ct).ConfigureAwait(false);
        }

        // The same photos or waybill cannot back a second order: the proof is the evidence in a dispute, and a seller who
        // uploads one set once could otherwise "ship" every order with it. Claimed after the uploads are known to be
        // real (so a refused request claims nothing) and before the save; a retry for this same order passes.
        var clash = await claims.TryClaimAsync(
            order.Id, shipment.CourierCode, shipment.TrackingNumber,
            shipment.TrackingLabelPhotoKey is { } label ? [shipment.PackedParcelPhotoKey, label] : [shipment.PackedParcelPhotoKey],
            ct).ConfigureAwait(false);
        if (clash is { } reused)
        {
            throw reused == ShippingClaimConflict.TrackingReused
                ? DomainException.For(
                    "shipment.tracking_reused", "This tracking number is already used on another order.")
                : DomainException.For(
                    "shipment.proof_reused", "These photos were already used as proof for another order. Take new photos of this parcel.");
        }

        await orders.UpdateAsync(order, expectedVersion, ct).ConfigureAwait(false);

        // Best effort and after the save: the provider being slow or down must never undo or delay a shipment.
        // A provider that is polled (not pushed to) finds the parcel by waybill on its own at the next sweep.
        if (tracker.IsConfigured)
        {
            try
            {
                await tracker.RegisterShipmentAsync(order, ct).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                LogRegisterFailed(logger, order.OrderNumber, failure);
            }
        }

        return FulfillOrderOutcome.Success(order);
    }

    private async Task EnsureProofsUploadedAsync(string sellerId, MarkOrderShippedCommand command, CancellationToken ct)
    {
        if (!await media.VerifyOwnedUploadAsync(MediaPurpose.ShippingProof, sellerId, command.PackedParcelPhotoKey, ct).ConfigureAwait(false)
            || (!string.IsNullOrWhiteSpace(command.TrackingLabelPhotoKey)
                && !await media.VerifyOwnedUploadAsync(MediaPurpose.ShippingProof, sellerId, command.TrackingLabelPhotoKey, ct).ConfigureAwait(false)))
        {
            throw DomainException.For(
                "shipment.proof_not_uploaded", "Upload both proof photos for this shipment before marking it shipped.");
        }
    }

    /// <summary>
    /// Where the courier collects the parcel, in the order the seller's choice wins: an address typed for this shipment, then one
    /// of their saved addresses by id, then (when they chose nothing) their default, else the first saved.
    /// </summary>
    private async Task<ShipmentParty> PickupAsync(string sellerId, MarkOrderShippedCommand command, CancellationToken ct)
    {
        if (command.Pickup is { } typed)
        {
            // The same field rules as a saved address, so a one-off pickup cannot carry what a profile address could not.
            var checkedAddress = Koleksi.Domain.Users.Address.Create(
                null, "pickup", typed.ContactName, typed.Phone, typed.Line, typed.City, typed.Province, typed.PostalCode, false);
            return ToParty(checkedAddress);
        }

        var profile = await profiles.FindAsync(sellerId, ct).ConfigureAwait(false);
        var addresses = profile?.Addresses ?? [];
        if (addresses.Count == 0)
        {
            throw DomainException.For(
                "shipment.origin_address_missing", "Enter a pickup address before booking a courier.");
        }

        Koleksi.Domain.Users.Address address;
        if (!string.IsNullOrWhiteSpace(command.PickupAddressId))
        {
            address = addresses.FirstOrDefault(candidate => string.Equals(candidate.Id, command.PickupAddressId, StringComparison.Ordinal));
            if (string.IsNullOrEmpty(address.Id))
            {
                throw DomainException.For("shipment.pickup_address_unknown", "That pickup address is not one of your saved addresses.");
            }
        }
        else
        {
            address = addresses.FirstOrDefault(candidate => candidate.IsDefault);
            if (string.IsNullOrEmpty(address.Id))
            {
                address = addresses[0];
            }
        }

        return ToParty(address);
    }

    private static ShipmentParty ToParty(Koleksi.Domain.Users.Address address)
    {
        return new ShipmentParty(
            address.RecipientName,
            address.Phone,
            string.IsNullOrWhiteSpace(address.Province)
                ? $"{address.Line}, {address.City}"
                : $"{address.Line}, {address.City}, {address.Province}",
            address.PostalCode);
    }

    private const int MaxParcelDescriptionLength = 100;

    private static string ParcelDescription(Order order)
    {
        var titles = string.Join(", ", order.Lines.Select(line => line.Title));
        return titles.Length <= MaxParcelDescriptionLength ? titles : titles[..MaxParcelDescriptionLength];
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Booking the courier for order {OrderNumber} failed with {Code}.")]
    private static partial void LogBookingFailed(ILogger logger, string orderNumber, string code, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Order {OrderNumber} is shipped, but the courier-tracking provider could not be told about it. Delivery will not be pushed for this parcel.")]
    private static partial void LogRegisterFailed(ILogger logger, string orderNumber, Exception exception);

    private static bool IsParty(Order order, string userId) =>
        string.Equals(order.BuyerId, userId, StringComparison.Ordinal)
        || string.Equals(order.SellerId, userId, StringComparison.Ordinal);
}

/// <summary>
/// Releases escrow by explicit buyer confirmation — "I received this, everything's fine".
/// </summary>
public sealed class ConfirmDeliveryHandler(IOrderRepository orders, EscrowReleaseService release, ICurrentUser currentUser)
{
    public async Task<FulfillOrderOutcome> HandleAsync(string orderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        var buyerId = currentUser.RequireUserId();
        var order = await orders.FindAsync(orderId, ct).ConfigureAwait(false);

        // Same coarse answer for "no such order" and "not yours" — see MarkOrderShippedHandler.
        if (order is null
            || (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)
                && !string.Equals(order.SellerId, buyerId, StringComparison.Ordinal)))
        {
            return FulfillOrderOutcome.NotFound;
        }

        if (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            throw DomainException.For("order.forbidden", "Only the buyer can confirm receipt.");
        }

        // Releases the escrow and records the payout the seller is owed, in one write.
        await release.ReleaseAsync(order, confirmedByBuyer: true, ct).ConfigureAwait(false);

        return FulfillOrderOutcome.Success(order);
    }
}

/// <summary>Opens a dispute on behalf of the buyer, freezing release while support reviews it.</summary>
public sealed class OpenOrderDisputeHandler(IOrderRepository orders, ICurrentUser currentUser, IClock clock)
{
    public async Task<FulfillOrderOutcome> HandleAsync(string orderId, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var buyerId = currentUser.RequireUserId();
        var order = await orders.FindAsync(orderId, ct).ConfigureAwait(false);

        // Same coarse answer for "no such order" and "not yours" — see MarkOrderShippedHandler.
        // The seller is a party, so they fall through to the domain's own order.forbidden.
        if (order is null
            || (!string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal)
                && !string.Equals(order.SellerId, buyerId, StringComparison.Ordinal)))
        {
            return FulfillOrderOutcome.NotFound;
        }

        // Only the buyer may open one; the party check inside OpenDispute gives the seller their own refusal first.
        if (string.Equals(order.BuyerId, buyerId, StringComparison.Ordinal))
        {
            order.EnsureDisputeWindowOpen(clock);
        }

        var expectedVersion = order.Version;
        order.OpenDispute(reason, buyerId, clock);
        await orders.UpdateAsync(order, expectedVersion, ct).ConfigureAwait(false);

        return FulfillOrderOutcome.Success(order);
    }
}

/// <param name="TrackingNumber">The waybill the seller typed; blank to have the courier booked for them (needs <paramref name="WeightGrams"/>).</param>
/// <param name="WeightGrams">The parcel's weight, used only when the courier is booked for the seller.</param>
/// <param name="TrackingLabelPhotoKey">Required with a typed waybill; not used when the courier is booked (no label exists yet).</param>
/// <param name="PickupAddressId">One of the seller's saved addresses, used only when booking. Ignored when <paramref name="Pickup"/> is given.</param>
public sealed record MarkOrderShippedCommand(
    string OrderId,
    string? TrackingNumber,
    string PackedParcelPhotoKey,
    string? TrackingLabelPhotoKey,
    DateOnly ShippedOn,
    int? WeightGrams = null,
    string? PickupAddressId = null,
    PickupAddressInput? Pickup = null);

/// <summary>A pickup address typed for one shipment (not saved to the profile). Validated like a saved address.</summary>
public sealed record PickupAddressInput(string ContactName, string Phone, string Line, string City, string? Province, string PostalCode);

/// <param name="Found"><c>false</c> when the order does not exist, or the caller is not a party to it.</param>
/// <param name="EscrowState">The order's state after the action.</param>
public sealed record FulfillOrderOutcome(bool Found, EscrowState? EscrowState)
{
    public static FulfillOrderOutcome NotFound { get; } = new(false, null);

    public static FulfillOrderOutcome Success(Order order) => new(true, order.EscrowState);
}
