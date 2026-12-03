using Koleksi.Application.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;

namespace Koleksi.Application.Abstractions;

/// <summary>Stores the payouts owed to sellers.</summary>
public interface IPayoutRepository
{
    /// <summary>
    /// Writes the payout unless one already exists for the order (one payout per order, whatever happens twice).
    /// </summary>
    /// <returns><c>true</c> when this call created it, <c>false</c> when it was already there.</returns>
    Task<bool> AddIfAbsentAsync(Payout payout, CancellationToken ct);

    Task<Payout?> FindByOrderAsync(string orderId, CancellationToken ct);

    /// <summary>Saves the payout, conditional on the version that was read.</summary>
    Task UpdateAsync(Payout payout, long expectedVersion, CancellationToken ct);

    /// <summary>Pending payouts whose next attempt time has come, longest-waiting first. Sparse index, never a scan.</summary>
    Task<IReadOnlyList<Payout>> ListDueAsync(DateTimeOffset asOf, int limit, CancellationToken ct);

    /// <summary>A seller's payouts, newest first.</summary>
    Task<Page<Payout>> ListForSellerAsync(string sellerId, string? cursor, int limit, CancellationToken ct);

    /// <summary>
    /// The staff queue: <see cref="PayoutStatus.Pending"/> lists pending and processing payouts (oldest due first);
    /// <see cref="PayoutStatus.Failed"/> and <see cref="PayoutStatus.Paid"/> list those, newest first. Sparse index, never a scan.
    /// </summary>
    Task<IReadOnlyList<Payout>> ListByStatusAsync(PayoutStatus status, int limit, CancellationToken ct);

    /// <summary>A staff change: the payout (conditional on the version read) and its audit entry, in one transaction.</summary>
    Task UpdateWithAuditAsync(Payout payout, long expectedVersion, Koleksi.Domain.Admin.AuditEntry audit, CancellationToken ct);
}

/// <summary>
/// Sends a seller their money through the disbursement provider (Kirim DOKU in the sandbox; the simulator and test fakes
/// stand in elsewhere).
/// </summary>
/// <remarks>
/// <para>
/// Every request carries <see cref="Payout.TransferReference"/> as the provider's own reference, so repeating a request
/// (a retry after a timeout, two senders racing) can never make a second transfer.
/// </para>
/// <para>
/// Neither method throws for an answer the provider gave: the outcome says what happened. An exception means nothing is
/// known, and the caller treats it as <see cref="PayoutOutcome.Unknown"/>.
/// </para>
/// </remarks>
public interface IEscrowPayout
{
    /// <summary>Starts the transfer of <paramref name="payout"/> to <paramref name="destination"/>.</summary>
    Task<PayoutResult> SendAsync(Payout payout, PayoutDestination destination, CancellationToken ct);

    /// <summary>
    /// Asks what became of the transfer with <see cref="Payout.TransferReference"/>, sent to <see cref="Payout.Destination"/>.
    /// A provider that settles at once and never answers <see cref="PayoutOutcome.Processing"/> need not implement it.
    /// </summary>
    Task<PayoutResult> CheckAsync(Payout payout, CancellationToken ct) => Task.FromResult(PayoutResult.NotFound);
}

/// <summary>What the provider said about one transfer.</summary>
public enum PayoutOutcome
{
    /// <summary>The money was sent.</summary>
    Paid = 0,

    /// <summary>The provider has the transfer and is still working on it.</summary>
    Processing = 1,

    /// <summary>Definitely not sent, and it never will be under this reference (bank refused the account, transfer failed).</summary>
    Rejected = 2,

    /// <summary>Not sent, and the provider never took it (not configured, bad request, our credentials). <see cref="PayoutResult.Retryable"/> says whether to try again.</summary>
    Refused = 3,

    /// <summary>No answer: the provider may or may not have it. Asked again before anything is resent.</summary>
    Unknown = 4,

    /// <summary>Asked about a reference, the provider has never heard of it.</summary>
    NotFound = 5,
}

/// <param name="Outcome">What happened.</param>
/// <param name="Reference">The provider's own reference for the transfer, when it gave one.</param>
/// <param name="Error">A short code for why it was not paid. Never a credential, an account number or a payload.</param>
/// <param name="Retryable">For <see cref="PayoutOutcome.Refused"/>: <c>false</c> when only a person (or the seller) can fix it.</param>
public sealed record PayoutResult(PayoutOutcome Outcome, string? Reference, string? Error, bool Retryable)
{
    /// <summary>The provider paid it.</summary>
    public bool Accepted => Outcome == PayoutOutcome.Paid;

    public static PayoutResult NotFound { get; } = new(PayoutOutcome.NotFound, null, null, true);

    public static PayoutResult Sent(string reference) => new(PayoutOutcome.Paid, reference, null, false);

    public static PayoutResult Submitted(string? reference) => new(PayoutOutcome.Processing, reference, null, true);

    public static PayoutResult Rejected(string error) => new(PayoutOutcome.Rejected, null, error, false);

    public static PayoutResult Refused(string error, bool retryable) => new(PayoutOutcome.Refused, null, error, retryable);

    public static PayoutResult Uncertain(string error) => new(PayoutOutcome.Unknown, null, error, true);
}

/// <summary>
/// The disbursement provider's call-back about a transfer: checks it and returns the reference it is about. It is a
/// prompt to ask the provider, never the answer itself: the caller learns the outcome from <see cref="IEscrowPayout.CheckAsync"/>.
/// </summary>
public interface IPayoutNotificationReader
{
    /// <summary>The <see cref="Payout.TransferReference"/> the notification is about, or <c>null</c> when it cannot be read.</summary>
    string? ReadReference(string rawBody, IReadOnlyDictionary<string, string> headers);
}

/// <summary>
/// Asks the courier whether a parcel has been delivered. The real adapter needs a courier-tracking
/// provider; until one is chosen the system relies on the buyer confirming receipt.
/// </summary>
public interface IDeliveryTracker
{
    /// <summary>
    /// Whether delivery will be learned at all: by asking the courier (<see cref="CanPoll"/>) or by the provider
    /// pushing it (<see cref="IDeliveryWebhookProvider"/>). <c>false</c> for the "no provider" stand-in, which is
    /// what makes the order page say only the buyer's confirmation releases the money.
    /// </summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Whether the sweep should ask this tracker about shipped parcels. A provider that only pushes returns
    /// <c>false</c>, so the sweep does not write a "checked, nothing yet" mark on every shipped order every half hour.
    /// </summary>
    bool CanPoll => IsConfigured;

    Task<DeliveryReport> CheckAsync(Order order, CancellationToken ct);

    /// <summary>
    /// Tells the provider a parcel has shipped so it starts following it (most providers must be given the waybill
    /// first). Called once, best effort, right after the seller marks the order shipped; a failure is logged and
    /// never undoes the shipment. The provider must be given <see cref="Order.OrderNumber"/> as its reference for
    /// the parcel, because that is how a pushed notification finds the order again.
    /// </summary>
    Task RegisterShipmentAsync(Order order, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// One courier-tracking provider's webhook: checks it really came from them and turns it into a
/// <see cref="DeliveryNotification"/>. A new provider is one class implementing this (and, if it can also be asked,
/// an <see cref="IDeliveryTracker"/>), registered in <c>InfrastructureServiceCollectionExtensions</c>.
/// </summary>
public interface IDeliveryWebhookProvider
{
    /// <summary>The name in the address, <c>/api/shipping/webhook/{Name}</c>. Lower case, letters and digits.</summary>
    string Name { get; }

    /// <summary>
    /// Verifies the body's signature (or whatever the provider authenticates with) over the raw, unparsed body and
    /// reads it. Returns <c>null</c> when it cannot be trusted or understood, never a half-parsed value.
    /// </summary>
    /// <exception cref="DeliveryVerificationUnavailableException">The key could not be read; the call may be genuine and should be retried.</exception>
    Task<DeliveryNotification?> VerifyAndParseAsync(
        string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

/// <summary>What a provider said happened to one parcel, in our terms.</summary>
/// <param name="EventId">The provider's own id for this event; the same event sent twice is applied once.</param>
/// <param name="OrderNumber">Our <c>KLK-…</c> number, which we gave the provider as its reference.</param>
public sealed record DeliveryNotification(string EventId, string OrderNumber, DeliveryState State);

/// <summary>The signing key could not be read, so a webhook could be neither accepted nor refused.</summary>
public sealed class DeliveryVerificationUnavailableException : Exception
{
    public DeliveryVerificationUnavailableException() { }

    public DeliveryVerificationUnavailableException(string message) : base(message) { }

    public DeliveryVerificationUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>What the courier said about one parcel.</summary>
public enum DeliveryState
{
    /// <summary>No answer (provider down, unknown waybill, or no provider at all). Ask again later.</summary>
    Unknown = 0,

    /// <summary>The parcel is on its way.</summary>
    InTransit = 1,

    /// <summary>The courier reports it delivered.</summary>
    Delivered = 2,
}

/// <param name="DeliveredAt">The courier's own delivery time when it gave one; the check time is used otherwise.</param>
public sealed record DeliveryReport(DeliveryState State, DateTimeOffset? DeliveredAt = null)
{
    public static DeliveryReport Unknown { get; } = new(DeliveryState.Unknown);
}
