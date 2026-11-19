using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;

namespace Koleksi.Application.Features.Orders;

/// <summary>
/// Starts a new payment for an order the buyer has not paid yet: a fresh transaction at the payment gateway, the
/// same order.
/// </summary>
/// <remarks>
/// <para>
/// The buyer may have closed the payment window, lost the connection, or picked a method that then failed. The order
/// is still waiting, so instead of making them check out again (a second order, a second hold on the item) this asks
/// the gateway for another payment session against the same order. Every call is a new gateway transaction.
/// </para>
/// <para>
/// <b>Never past the order's own deadline.</b> The deadline is when the item's hold lapses and it goes back on sale.
/// A payment session that outlived it could take money for something already sold to someone else, so the new session
/// is capped to the order's deadline and an expired order is refused (<c>order.payment_expired</c>).
/// </para>
/// <para>
/// An earlier session is not cancelled: DOKU can only cancel some channels. If the buyer pays twice, the order takes
/// the first payment and the second is recorded as an orphan for refund (see <see cref="ConfirmOrderPaymentHandler"/>).
/// </para>
/// <para>
/// A stranger gets the answer a missing order gets, so the route cannot be used to probe which order ids exist.
/// </para>
/// </remarks>
public sealed class RetryOrderPaymentHandler(
    IOrderRepository orders,
    IPaymentGateway payments,
    ICurrentUser currentUser,
    IClock clock)
{
    public async Task<CheckoutResult> HandleAsync(string orderId, string buyerEmail, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(buyerEmail);

        var callerId = currentUser.RequireUserId();
        var order = await orders.FindAsync(orderId, ct).ConfigureAwait(false);

        if (order is null
            || (!string.Equals(order.BuyerId, callerId, StringComparison.Ordinal)
                && !string.Equals(order.SellerId, callerId, StringComparison.Ordinal)))
        {
            return CheckoutResult.NotFound;
        }

        if (!string.Equals(order.BuyerId, callerId, StringComparison.Ordinal))
        {
            throw DomainException.For("order.forbidden", "Only the buyer can pay for an order.");
        }

        if (order.EscrowState != EscrowState.AwaitingPayment)
        {
            throw DomainException.For("order.not_payable", "This order is not waiting for payment.");
        }

        if (order.HasPaymentExpired(clock))
        {
            throw DomainException.For(
                "order.payment_expired",
                "The time to pay for this order has run out. Start a new checkout to buy the item.");
        }

        try
        {
            var session = await payments.CreateSessionAsync(
                new PaymentRequest(order.OrderNumber, order.GrandTotal, buyerEmail, order.PaymentDueAt),
                ct).ConfigureAwait(false);

            return CheckoutResult.Success(order, session);
        }
        catch (DomainException failure) when (failure.Code == "payment.not_configured")
        {
            return CheckoutResult.PaymentNotAvailable(order);
        }
    }
}
