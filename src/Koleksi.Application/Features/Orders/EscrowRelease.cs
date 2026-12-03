using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace Koleksi.Application.Features.Orders;

/// <summary>
/// Releases an order's escrow and makes sure the seller is owed (and, as soon as possible, paid) for it.
/// </summary>
/// <remarks>
/// <para>
/// Every way escrow ends in the seller's favour goes through here: the buyer confirming receipt, and the
/// timed release two days after the courier reports delivery. The order is released first and the payout
/// is a separate, retried step (see <see cref="Payout"/>), so a payment-provider outage never blocks a
/// release and never loses the debt.
/// </para>
/// <para>
/// <b>A release cannot exist without its payout.</b> The released order and the payout row are written in
/// one transaction (<see cref="IOrderRepository.UpdateWithPayoutAsync"/>), so there is no state where the
/// escrow was released and the seller is not owed.
/// </para>
/// </remarks>
public sealed class EscrowReleaseService(
    IOrderRepository orders,
    PayoutSender sender,
    IClock clock)
{
    /// <summary>
    /// Releases <paramref name="order"/> (the domain decides whether it may be) and starts the payout.
    /// </summary>
    /// <exception cref="DomainException">The order cannot be released (not delivered, disputed, or the window is still open).</exception>
    /// <exception cref="ConcurrencyConflictException">The order changed since it was read.</exception>
    public async Task ReleaseAsync(Order order, bool confirmedByBuyer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);

        // Already released (a repeat of the same confirmation): nothing to write, nothing owed twice.
        if (order.EscrowState == EscrowState.Released)
        {
            return;
        }

        var expectedVersion = order.Version;
        order.Release(confirmedByBuyer, clock);

        var payout = Payout.For(order, clock);
        await orders.UpdateWithPayoutAsync(order, expectedVersion, payout, ct).ConfigureAwait(false);

        // Sending is a separate step that may fail without undoing the release; the payout sweep retries it.
        await sender.TrySendAsync(payout, ct).ConfigureAwait(false);
    }
}

