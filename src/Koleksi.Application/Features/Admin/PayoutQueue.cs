using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;

namespace Koleksi.Application.Features.Admin;

/// <summary>Where a payout went, masked: the admin site's <c>PayoutRow.bank</c>. Empty until a transfer was submitted.</summary>
public sealed record PayoutBankView(string BankName, string AccountMasked);

/// <summary>One payout in the staff queue, in the shape the admin site's <c>PayoutRow</c> reads.</summary>
/// <param name="Id">The payout's id, which is its order id.</param>
/// <param name="Status"><c>Pending</c>, <c>Processing</c>, <c>Paid</c> or <c>Failed</c>.</param>
/// <param name="LastError">A short code (for example <c>bank_account_rejected</c>, <c>provider_refused_400</c>). Never a payload.</param>
public sealed record PayoutRowView(
    string Id,
    string OrderNumber,
    AppealParty Seller,
    long Amount,
    long Fee,
    string Status,
    int Attempts,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? PaidAt,
    PayoutBankView Bank,
    string TransferReference);

/// <summary>The payouts queue: failed (newest first), waiting or in flight (oldest due first), or paid.</summary>
public sealed class ListPayoutsHandler(IPayoutRepository payouts, IPublicProfileRepository profiles)
{
    private const int Limit = 100;

    public async Task<IReadOnlyList<PayoutRowView>> HandleAsync(string? status, CancellationToken ct)
    {
        // An unknown tab is the default queue (failed: the one that needs people), not an error.
        var wanted = status switch
        {
            "Pending" or "Processing" => PayoutStatus.Pending,
            "Paid" => PayoutStatus.Paid,
            _ => PayoutStatus.Failed,
        };

        var found = await payouts.ListByStatusAsync(wanted, Limit, ct).ConfigureAwait(false);
        var sellers = found.Count == 0
            ? new Dictionary<string, Koleksi.Domain.Users.PublicProfile>()
            : await profiles.FindManyByUserAsync([.. found.Select(p => p.SellerId).Distinct(StringComparer.Ordinal)], ct).ConfigureAwait(false);

        return [.. found.Select(p => Row(p, sellers.GetValueOrDefault(p.SellerId)))];
    }

    internal static PayoutRowView Row(Payout payout, Koleksi.Domain.Users.PublicProfile? seller) => new(
        payout.OrderId,
        payout.OrderNumber,
        BanAppealLookup.Party(payout.SellerId, seller),
        payout.Amount.Rupiah,
        payout.Fee.Rupiah,
        payout.Status.ToString(),
        payout.Attempts,
        payout.LastError,
        payout.CreatedAt,
        payout.Status is PayoutStatus.Pending or PayoutStatus.Processing ? payout.NextAttemptAt : null,
        payout.PaidAt,
        payout.Destination is { } sentTo
            ? new PayoutBankView(sentTo.BankName, sentTo.MaskedAccountNumber)
            : new PayoutBankView(string.Empty, string.Empty),
        payout.TransferReference);
}

/// <param name="Reason">Optional note for the audit log.</param>
public sealed record RetryPayoutRequest(string? Reason);

/// <summary>
/// Staff put a payout back in the queue. A waiting one is made due now; a failed one starts again (a new transfer, with a new
/// provider reference, unless its last request is still unconfirmed). The admin API never calls the provider itself: the
/// public API's sweep sends it within minutes, which keeps the admin Lambda without payment credentials.
/// </summary>
public sealed class RetryPayoutHandler(
    ICurrentStaff staff,
    IPayoutRepository payouts,
    IIdempotencyStore idempotency,
    IClock clock)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public Task<ChangeDone> HandleAsync(string orderId, RetryPayoutRequest? request, string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(orderId) || orderId.Length > AuditEntry.MaxIdLength)
        {
            throw DomainException.For("payout.not_found", "This payout could not be found.");
        }

        return idempotency.RunOnceAsync(
            $"payout-retry:{staff.StaffId}:{orderId}",
            idempotencyKey,
            Retention,
            async () =>
            {
                var payout = await payouts.FindByOrderAsync(orderId, ct).ConfigureAwait(false)
                    ?? throw DomainException.For("payout.not_found", "This payout could not be found.");

                var before = payout.Status.ToString();
                var expectedVersion = payout.Version;
                payout.Restart(clock);

                var audit = AuditEntry.Create(
                    clock, staff.StaffId, staff.StaffName, AuditActions.PayoutRetried,
                    AuditTargets.Payout, orderId, staff.RequestId,
                    reason: string.IsNullOrWhiteSpace(request?.Reason) ? null : request!.Reason!.Trim(),
                    before: before, after: payout.Status.ToString());

                try
                {
                    await payouts.UpdateWithAuditAsync(payout, expectedVersion, audit, ct).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    throw DomainException.For("payout.changed", "The payout changed while you were reading it. Open it again.");
                }

                return new ChangeDone();
            },
            ct,
            InFlightPolicy.Reject);
    }
}
