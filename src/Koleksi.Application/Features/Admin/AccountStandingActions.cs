using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Standing;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;

namespace Koleksi.Application.Features.Admin;

/// <param name="Action">Only <c>unban</c> is built so far. The other actions in the contract (warn, suspend, ban, lift suspension) answer <c>account.action_unavailable</c>.</param>
/// <param name="Reason">Why staff are doing this; five to a thousand characters, kept in the audit entry.</param>
/// <param name="Days">Reserved for suspensions; ignored by <c>unban</c>.</param>
public sealed record AccountStandingActionRequest(string? Action, string? Reason, int? Days);

/// <summary>
/// Staff lifting an account ban directly (the accounts page "Unban"), as opposed to reversing it on appeal. The ban and the
/// strikes that caused it are cleared together (<see cref="Koleksi.Domain.Users.AccountStanding.LiftBan"/>) and the audit entry is
/// written in the same transaction as the record.
/// </summary>
public sealed class ActOnAccountStandingHandler(
    ICurrentStaff staff,
    IAccountStandingRepository standing,
    IIdempotencyStore idempotency,
    IClock clock)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public Task<ChangeDone> HandleAsync(string userId, AccountStandingActionRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!string.Equals(request.Action, "unban", StringComparison.Ordinal))
        {
            throw DomainException.For("account.action_unavailable", "This action is not available yet.");
        }

        if (string.IsNullOrWhiteSpace(userId) || userId.Length > AuditEntry.MaxIdLength)
        {
            throw DomainException.For("user.not_found", "This account could not be found.");
        }

        // Refused before anything is read or written.
        var reason = AdminReason.Require(request.Reason);

        return idempotency.RunOnceAsync(
            $"account-unban:{staff.StaffId}:{userId}",
            idempotencyKey,
            Retention,
            async () =>
            {
                // An account that was never warned has no record: it is not banned, the same answer as an account that is not.
                var record = await standing.FindAsync(userId, ct).ConfigureAwait(false)
                    ?? throw DomainException.For("account.not_banned", "This account is not banned.");

                var expectedVersion = record.Version;
                record.LiftBan();

                var audit = AuditEntry.Create(
                    clock, staff.StaffId, staff.StaffName, AuditActions.AccountUnbanned,
                    AuditTargets.Account, userId, staff.RequestId,
                    reason: reason, before: "banned", after: "active");

                try
                {
                    await standing.SaveWithAuditAsync(record, expectedVersion, audit, ct).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    throw DomainException.For("account.changed", "The account changed while you were reading it. Open it again.");
                }

                return new ChangeDone();
            },
            ct,
            InFlightPolicy.Reject);
    }
}
