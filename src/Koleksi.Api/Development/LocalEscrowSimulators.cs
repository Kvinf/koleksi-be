using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;

namespace Koleksi.Api.Development;

/// <summary>
/// Stands in for the courier-tracking provider so the whole escrow flow (shipped, delivered, two days, released,
/// paid out) can be run by hand. Registered only when `Koleksi:Simulators:Enabled` is on, which the host refuses
/// anywhere but a developer's machine or the dev stage.
/// </summary>
/// <remarks>
/// By default it reports nothing: the courier is moved by hand from the simulator page
/// (<c>SimulatorEndpoints</c>), so a parcel arrives when the tester says. Set
/// <c>Koleksi:Development:SimulatedDeliveryMinutes</c> to a number of minutes (0 or more) to have the sweep report
/// a parcel delivered that long after it shipped instead. It does not call anyone.
/// </remarks>
internal sealed class LocalDeliveryTracker(IClock clock, IConfiguration configuration) : IDeliveryTracker
{
    public bool IsConfigured => true;

    /// <summary>Only asked about parcels when a delivery delay is configured; otherwise the courier is moved by hand.</summary>
    public bool CanPoll => configuration.GetValue("Koleksi:Development:SimulatedDeliveryMinutes", -1) >= 0;

    public Task<DeliveryReport> CheckAsync(Order order, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);

        var minutes = configuration.GetValue("Koleksi:Development:SimulatedDeliveryMinutes", -1);
        if (minutes < 0)
        {
            return Task.FromResult(DeliveryReport.Unknown);
        }

        var shippedAt = order.ShippedAt ?? clock.UtcNow;

        return Task.FromResult(
            clock.UtcNow >= shippedAt + TimeSpan.FromMinutes(Math.Max(0, minutes))
                ? new DeliveryReport(DeliveryState.Delivered, clock.UtcNow)
                : new DeliveryReport(DeliveryState.InTransit));
    }
}

/// <summary>
/// Stands in for a courier booking service so the seller's "book the courier" form can be used on a machine with no
/// Biteship key. Invents a waybill from the order number; books nothing and calls no one. Registered only with the
/// simulators and only where Biteship is not configured (see above).
/// </summary>
internal sealed class LocalShipmentBooker : IShipmentBooker
{
    public bool IsConfigured => true;

    public bool Supports(string courierCode) => true;

    public Task<BookedShipment> BookAsync(ShipmentBookingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var waybill = $"SIM{request.Reference.Replace("-", string.Empty, StringComparison.Ordinal)}";
        return Task.FromResult(new BookedShipment($"local-{request.Reference}", waybill));
    }

    /// <summary>A believable two-step history, so the order page's timeline can be seen without a real courier.</summary>
    public Task<ShipmentTracking?> GetTrackingAsync(string providerOrderId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult<ShipmentTracking?>(new ShipmentTracking(
            "allocated",
            null,
            [
                new ShipmentTrackingEvent("confirmed", "Pesanan pengiriman dibuat (simulator lokal)", now.AddMinutes(-5)),
                new ShipmentTrackingEvent("allocated", "Kurir ditugaskan menjemput paket (simulator lokal)", now),
            ]));
    }

    /// <summary>No PDF: the order page prints its own label.</summary>
    public Task<string?> GetLabelUrlAsync(string providerOrderId, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>
/// Stands in for the bank's name lookup: answers with the holder name the seller typed, so the happy path can be walked
/// through. An account number ending <c>0000</c> is "no such account" and one ending <c>1111</c> is held by someone else,
/// so the two refusals can be seen too. Registered only with the simulators and never where DOKU is configured.
/// </summary>
internal sealed class LocalBankNameLookup : Koleksi.Application.Features.Sellers.IBankNameLookup
{
    public Task<Koleksi.Application.Features.Sellers.BankNameLookup> LookupAsync(
        string bankCode, string accountNumber, string accountHolderName, CancellationToken ct) =>
        Task.FromResult(
            accountNumber.EndsWith("0000", StringComparison.Ordinal) ? Koleksi.Application.Features.Sellers.BankNameLookup.NotFound
            : accountNumber.EndsWith("1111", StringComparison.Ordinal) ? Koleksi.Application.Features.Sellers.BankNameLookup.Found("SOMEONE ELSE")
            : Koleksi.Application.Features.Sellers.BankNameLookup.Found(accountHolderName));
}

/// <summary>
/// Accepts every payout instantly so the seller's payout list can be seen going from pending to paid. Moves no
/// money. Registered only with the simulators (see above).
/// </summary>
internal sealed class LocalEscrowPayout : IEscrowPayout
{
    public Task<PayoutResult> SendAsync(Payout payout, PayoutDestination destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payout);

        return Task.FromResult(PayoutResult.Sent($"local-{payout.OrderId}"));
    }
}
