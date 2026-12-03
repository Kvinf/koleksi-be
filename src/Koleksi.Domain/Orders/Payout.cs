using Koleksi.Domain.Common;

namespace Koleksi.Domain.Orders;

/// <summary>Where a payout is in its life.</summary>
public enum PayoutStatus
{
    /// <summary>Owed to the seller and not yet sent (or sent and refused, and waiting to be tried again).</summary>
    Pending = 0,

    /// <summary>The payment provider accepted it.</summary>
    Paid = 1,

    /// <summary>
    /// Retries ran out, or the provider said the transfer failed for good (the bank refused the account). No money
    /// moved; it is still owed, and a person (staff, or the seller fixing their bank account) has to start it again.
    /// </summary>
    Failed = 2,

    /// <summary>
    /// The provider took the transfer and has not finished it. It is asked again on a schedule (and when it calls back)
    /// until it says paid or failed; it is never sent a second time while in this state.
    /// </summary>
    Processing = 3,
}

/// <summary>
/// Where a payout's transfer was sent, copied from the seller's bank account when it was submitted, so the record keeps
/// saying where the money went after the seller changes their account, and a status check asks about the transfer that
/// was actually made.
/// </summary>
public sealed record PayoutDestination(string BankCode, string BankName, string AccountNumber, string AccountHolderName)
{
    public static PayoutDestination From(Koleksi.Domain.Users.BankAccount account) =>
        account.BankCode is { } code
            ? new PayoutDestination(code, account.BankName, account.AccountNumber, account.AccountHolderName)
            : throw DomainException.For("payout.bank_code_missing", "The bank account has no bank code.");

    public string MaskedAccountNumber => Koleksi.Domain.Users.BankAccount.MaskNumber(AccountNumber);

    /// <summary>Never the full number, so a log line or an exception message cannot leak it.</summary>
    public override string ToString() => $"{BankCode} {MaskedAccountNumber}";
}

/// <summary>
/// What the seller is owed once an order's escrow is released, kept as its own record so the debt survives
/// whatever happens to the transfer.
/// </summary>
/// <remarks>
/// <para>
/// <b>Release and payout are two steps on purpose.</b> Releasing escrow is a decision (the buyer confirmed,
/// or two days passed) and is recorded at once. Sending the money is a call to an outside provider that can
/// be down, slow, or refuse. If the two were one step, a provider outage would either block the release or
/// lose the debt. As separate steps, release always sticks, a <see cref="Payout"/> row is written with it,
/// and a sweep keeps trying until the provider accepts.
/// </para>
/// <para>
/// One payout per order, enforced by the storage key, so a repeated release can never owe the seller twice.
/// The amount is the order's seller payout (items less the fee that applied when the order was created),
/// copied here so a later change to the fee cannot change what was owed.
/// </para>
/// </remarks>
public sealed class Payout
{
    /// <summary>Attempts after which a payout stops retrying and needs a person.</summary>
    public const int MaxAttempts = 8;

    private Payout(string orderId, string orderNumber, string sellerId, Money amount, Money fee, DateTimeOffset createdAt)
    {
        OrderId = orderId;
        OrderNumber = orderNumber;
        SellerId = sellerId;
        Amount = amount;
        Fee = fee;
        CreatedAt = createdAt;
        NextAttemptAt = createdAt;
        Status = PayoutStatus.Pending;
    }

    public string OrderId { get; }
    public string OrderNumber { get; }
    public string SellerId { get; }

    /// <summary>What is sent to the seller: the items total less the platform fee. Shipping is not part of it.</summary>
    public Money Amount { get; }

    /// <summary>The platform's fee, kept for the record.</summary>
    public Money Fee { get; }

    public PayoutStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }

    /// <summary>The provider's own reference for the transfer, once it accepted one.</summary>
    public string? ProviderReference { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>The last reason the provider (or this system) gave for not sending. Never a secret.</summary>
    public string? LastError { get; private set; }

    /// <summary>Optimistic-concurrency token.</summary>
    public long Version { get; private set; }

    /// <summary>
    /// Which transfer this is: 1 for the first, one more each time a definitively failed transfer is started again.
    /// Part of <see cref="TransferReference"/>, so a new transfer never reuses the reference of one the provider saw.
    /// </summary>
    public int TransferAttempt { get; private set; } = 1;

    /// <summary>
    /// The reference the provider is given for the current transfer (Kirim DOKU <c>partnerReferenceNo</c>): the payout's
    /// id (its order id) for the first transfer, with <c>-2</c>, <c>-3</c>... for a transfer started again after a
    /// definitive failure. Every retry of the <b>same</b> transfer carries the same reference, which is what stops a
    /// retried request from paying twice.
    /// </summary>
    public string TransferReference => TransferAttempt <= 1 ? OrderId : $"{OrderId}-{TransferAttempt}";

    /// <summary>
    /// The last transfer request ended without an answer (timeout, connection lost, a server error), so the provider may
    /// or may not have it. The next attempt asks the provider about <see cref="TransferReference"/> before sending again.
    /// </summary>
    public bool Unconfirmed { get; private set; }

    /// <summary>Where the current transfer was sent; <c>null</c> until one is submitted.</summary>
    public PayoutDestination? Destination { get; private set; }

    /// <summary>Times the provider has been asked about a transfer it is still working on.</summary>
    public int StatusChecks { get; private set; }

    /// <summary>The payout a released order owes its seller.</summary>
    public static Payout For(Order order, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(clock);

        if (order.EscrowState != EscrowState.Released)
        {
            throw DomainException.For("payout.order_not_released", "Only a released order produces a payout.");
        }

        return new Payout(order.Id, order.OrderNumber, order.SellerId, order.SellerPayout, order.PlatformFee, clock.UtcNow);
    }

    /// <summary>
    /// What the seller is owed out of the part of a refunded order the refund did not cover, when staff decide to pay it to them.
    /// The amount is staff's decision, bounded by <see cref="Refund"/>, and copied here like any payout.
    /// </summary>
    public static Payout ForRemainder(Order order, Money amount, Money fee, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(clock);

        if (order.EscrowState != EscrowState.Refunded || order.Dispute is not { Resolution: DisputeResolution.RefundToBuyer })
        {
            throw DomainException.For("payout.order_not_refunded", "Only an order refunded by a dispute ruling can pay out its remainder.");
        }

        return amount.IsZero
            ? throw DomainException.For("payout.amount_invalid", "A payout must be more than zero.")
            : new Payout(order.Id, order.OrderNumber, order.SellerId, amount, fee, clock.UtcNow);
    }

    public static Payout Rehydrate(
        string orderId,
        string orderNumber,
        string sellerId,
        Money amount,
        Money fee,
        PayoutStatus status,
        DateTimeOffset createdAt,
        DateTimeOffset nextAttemptAt,
        DateTimeOffset? paidAt,
        string? providerReference,
        int attempts,
        string? lastError,
        long version,
        int transferAttempt = 1,
        bool unconfirmed = false,
        PayoutDestination? destination = null,
        int statusChecks = 0) =>
        new(orderId, orderNumber, sellerId, amount, fee, createdAt)
        {
            Status = status,
            NextAttemptAt = nextAttemptAt,
            PaidAt = paidAt,
            ProviderReference = providerReference,
            Attempts = attempts,
            LastError = lastError,
            Version = version,
            TransferAttempt = Math.Max(1, transferAttempt),
            Unconfirmed = unconfirmed,
            Destination = destination,
            StatusChecks = statusChecks,
        };

    /// <summary>How long one attempt owns the payout before another sender may take over (a crashed sender's claim lapses).</summary>
    public static readonly TimeSpan AttemptLease = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Claims the payout for one attempt by pushing its next-attempt time out by <see cref="AttemptLease"/>.
    /// The caller saves this with a version check before calling the provider, so only one sender proceeds.
    /// </summary>
    public void BeginAttempt(IClock clock)
    {
        if (Status is not (PayoutStatus.Pending or PayoutStatus.Processing))
        {
            return;
        }

        NextAttemptAt = clock.UtcNow + AttemptLease;
        Version++;
    }

    /// <summary>
    /// Makes a waiting payout due now. Used when what it was waiting for has been fixed (the seller added
    /// a bank account), so the money goes out at once rather than after the slow end of the backoff.
    /// </summary>
    public void RetryNow(IClock clock)
    {
        if (Status != PayoutStatus.Pending)
        {
            return;
        }

        NextAttemptAt = clock.UtcNow;
        Version++;
    }

    /// <summary>The provider accepted the transfer.</summary>
    public void MarkPaid(string providerReference, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerReference);

        if (Status == PayoutStatus.Paid)
        {
            return;
        }

        Status = PayoutStatus.Paid;
        ProviderReference = providerReference;
        PaidAt = clock.UtcNow;
        LastError = null;
        Unconfirmed = false;
        Version++;
    }

    /// <summary>The provider paid it at once (no processing step). Records where it went.</summary>
    public void MarkPaid(string providerReference, PayoutDestination destination, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (Status == PayoutStatus.Paid)
        {
            return;
        }

        Destination = destination;
        MarkPaid(providerReference, clock);
    }

    /// <summary>First wait before asking the provider about a transfer it is processing.</summary>
    public static readonly TimeSpan FirstStatusCheck = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The provider took the transfer and is working on it. From here it is only ever asked about, never sent again.
    /// </summary>
    public void MarkSubmitted(PayoutDestination destination, string? providerReference, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (Status != PayoutStatus.Pending)
        {
            return;
        }

        Status = PayoutStatus.Processing;
        Destination = destination;
        ProviderReference = string.IsNullOrWhiteSpace(providerReference) ? ProviderReference : providerReference;
        Unconfirmed = false;
        LastError = null;
        StatusChecks = 0;
        NextAttemptAt = clock.UtcNow + FirstStatusCheck;
        Version++;
    }

    /// <summary>
    /// The provider is still working on the transfer (or could not be asked). Asked again later: 5 minutes, 15, an hour,
    /// 6 hours, then once a day. Silence never fails a transfer: the money may have moved, and only the provider saying
    /// "failed" makes it safe to send again.
    /// </summary>
    public void RecordStillProcessing(IClock clock)
    {
        if (Status != PayoutStatus.Processing)
        {
            return;
        }

        StatusChecks++;
        NextAttemptAt = clock.UtcNow + BackoffAfter(StatusChecks, retryable: true);
        Version++;
    }

    /// <summary>
    /// A transfer request ended without an answer. Counts as a failed attempt (so it is bounded), and remembers that the
    /// provider may have it, so the next attempt asks before it sends.
    /// </summary>
    public void RecordUnconfirmed(string reason, PayoutDestination destination, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (Status != PayoutStatus.Pending)
        {
            return;
        }

        Unconfirmed = true;
        Destination = destination;
        RecordFailure(reason, retryable: true, clock);
    }

    /// <summary>
    /// The provider, asked about an unconfirmed request, has never heard of it: it did not arrive, so sending it again
    /// (with the same reference) is safe.
    /// </summary>
    public void ClearUnconfirmed()
    {
        if (Status == PayoutStatus.Pending && Unconfirmed)
        {
            Unconfirmed = false;
            Version++;
        }
    }

    /// <summary>
    /// The provider said, for certain, that this transfer did not and will not happen (the bank refused the account, the
    /// transfer failed or was returned). No money moved. The payout waits for a person.
    /// </summary>
    /// <param name="sentTo">Where the refused transfer was sent, when the provider saw one (so a restart uses a new reference).</param>
    public void MarkRejected(string reason, IClock clock, PayoutDestination? sentTo = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentNullException.ThrowIfNull(clock);

        if (Status is not (PayoutStatus.Pending or PayoutStatus.Processing))
        {
            return;
        }

        Destination = sentTo ?? Destination;
        Status = PayoutStatus.Failed;
        LastError = reason.Length > 300 ? reason[..300] : reason;
        Unconfirmed = false;
        Version++;
    }

    /// <summary>
    /// Starts a payout again because someone asked (staff pressing retry, or the seller saving a new bank account after a
    /// refusal). A waiting payout is made due now. A failed one goes back to pending with fresh attempts and, when its last
    /// transfer is known not to have happened, a new <see cref="TransferReference"/>. One whose last request is still
    /// unconfirmed keeps its reference, so the next attempt asks the provider about it first.
    /// </summary>
    /// <exception cref="DomainException"><c>payout.already_paid</c>, or <c>payout.in_progress</c> while the provider is processing it.</exception>
    public void Restart(IClock clock)
    {
        switch (Status)
        {
            case PayoutStatus.Paid:
                throw DomainException.For("payout.already_paid", "This payout has already been paid.");
            case PayoutStatus.Processing:
                throw DomainException.For("payout.in_progress", "The provider is still processing this payout.");
            case PayoutStatus.Pending:
                RetryNow(clock);
                return;
        }

        // A transfer the provider saw and failed gets a new reference; one it never saw (no destination yet) keeps it.
        if (!Unconfirmed && Destination is not null)
        {
            TransferAttempt++;
            Destination = null;
            ProviderReference = null;
        }

        Status = PayoutStatus.Pending;
        Attempts = 0;
        StatusChecks = 0;
        NextAttemptAt = clock.UtcNow;
        Version++;
    }

    /// <summary>
    /// The transfer was not sent. A later attempt is scheduled with a growing wait, and after
    /// <see cref="MaxAttempts"/> the payout is marked <see cref="PayoutStatus.Failed"/> for a person.
    /// </summary>
    /// <param name="retryable"><c>false</c> for a refusal retrying cannot fix (no bank account on file).</param>
    public void RecordFailure(string reason, bool retryable, IClock clock)
    {
        if (Status == PayoutStatus.Paid)
        {
            return;
        }

        Attempts++;
        LastError = reason.Length > 300 ? reason[..300] : reason;
        Version++;

        // A refusal retrying cannot fix still waits and tries again: the seller adding a bank account
        // fixes it, so it is retried at the slow end of the schedule rather than given up on.
        if (Attempts >= MaxAttempts && retryable)
        {
            Status = PayoutStatus.Failed;
            return;
        }

        NextAttemptAt = clock.UtcNow + BackoffAfter(Attempts, retryable);
    }

    /// <summary>5 minutes, then 15, then an hour, 6 hours and a day; a refusal that needs the seller waits an hour at least.</summary>
    internal static TimeSpan BackoffAfter(int attempts, bool retryable)
    {
        var wait = attempts switch
        {
            <= 1 => TimeSpan.FromMinutes(5),
            2 => TimeSpan.FromMinutes(15),
            3 => TimeSpan.FromHours(1),
            4 => TimeSpan.FromHours(6),
            _ => TimeSpan.FromDays(1),
        };

        return retryable ? wait : (wait < TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : wait);
    }
}
