using Koleksi.Application.Abstractions;
using Koleksi.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace Koleksi.Infrastructure.Payments;

/// <summary>
/// The payout provider for a stage with none configured (<c>Koleksi:Payout:Provider</c> is <c>none</c>): it sends nothing.
/// </summary>
/// <remarks>
/// Every attempt is answered "not configured" and is <b>not</b> retryable, so it never burns the payout's attempts into
/// <see cref="PayoutStatus.Failed"/>: the payout stays pending, visible to the seller as "being prepared", and goes out on
/// the first sweep after a provider is configured. Nothing is lost: the release and the debt are already recorded. The
/// real adapter is <see cref="DokuDisbursement"/>.
/// </remarks>
internal sealed partial class GatewayEscrowPayout(ILogger<GatewayEscrowPayout> logger) : IEscrowPayout
{
    public const string NotConfigured = "payout.not_configured";

    public Task<PayoutResult> SendAsync(Payout payout, PayoutDestination destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payout);

        LogNotConfigured(logger, payout.OrderNumber);
        return Task.FromResult(PayoutResult.Refused(NotConfigured, retryable: false));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Payout for order {OrderNumber} is waiting: no payout provider is configured on this stage. It is sent once one is.")]
    private static partial void LogNotConfigured(ILogger logger, string orderNumber);
}

/// <summary>
/// The delivery tracker for a stage with no courier-tracking provider: it cannot answer, so parcels are
/// released only when the buyer confirms receipt.
/// </summary>
/// <remarks>
/// Courier tracking is not something the payment gateway provides, so it needs its own provider and
/// credentials. Until one is chosen, "two days after delivery" cannot start by itself; the buyer's
/// confirmation (always available from the moment the order is shipped) is the only trigger.
/// </remarks>
internal sealed class NotConfiguredDeliveryTracker : IDeliveryTracker
{
    public bool IsConfigured => false;

    public Task<DeliveryReport> CheckAsync(Order order, CancellationToken ct) => Task.FromResult(DeliveryReport.Unknown);
}
