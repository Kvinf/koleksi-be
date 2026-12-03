using Koleksi.Application.Abstractions;
using Koleksi.Application.Common;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;
using Koleksi.Domain.Users;

namespace Koleksi.Application.Features.Admin;

/// <summary>Who an identity submission belongs to, as the staff screen names them.</summary>
public sealed record IdCheckParty(string UserId, string Handle, string DisplayName);

/// <summary>One identity submission in the staff queue, with everything staff compare. The photo and the document key are not in it.</summary>
/// <param name="NameOnAccount">The name on the marketplace account.</param>
/// <param name="NameOnId">The name the seller typed from the card, which staff check against the photo.</param>
/// <param name="BankRegisteredName">The name the bank gave for the seller's saved account, or <c>null</c> if it was not checked.</param>
/// <param name="BankNameMatches">Whether that name is the one on the card.</param>
/// <param name="Version">
/// The version staff are looking at. A decision must name it: if the seller resubmitted a different photo or name since, the
/// decision is refused, so staff never approve a document they did not see.
/// </param>
public sealed record IdCheckRow(
    IdCheckParty User,
    DateTimeOffset SubmittedAt,
    string DocumentType,
    string Status,
    string NameOnAccount,
    string NameOnId,
    string? BankRegisteredName,
    bool BankNameMatches,
    long Version);

/// <summary>A short-lived link to the private identity photo. <c>Url</c> is <c>null</c> when documents cannot be read in this setup.</summary>
public sealed record IdDocumentView(string? Url, DateTimeOffset ExpiresAt);

/// <summary>A staff decision. <c>Version</c> is the one the row carried when staff opened it.</summary>
public sealed record IdCheckDecisionRequest(bool Approve, string? Reason, long Version);

internal static class IdVerificationLookup
{
    public static DomainException NotFound() =>
        DomainException.For("id_verification.not_found", "That identity submission does not exist.");

    /// <summary>The profile of an account whose identity waits for a decision. The id is caller input: only a plausible one reaches a key.</summary>
    public static async Task<UserProfile> FindPendingAsync(IProfileRepository repository, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > 64 || !userId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw NotFound();
        }

        var profile = await repository.FindAsync(userId, ct).ConfigureAwait(false);
        return profile is { IdVerificationStatus: IdVerificationStatus.Pending, IdName: not null } ? profile : throw NotFound();
    }
}

/// <summary>
/// The submissions waiting for staff, newest first. One index read, then one batched read of the sellers' public names. Decided
/// submissions are not listed: each decision is in the audit log, and a decided profile is no longer in the queue's index.
/// </summary>
public sealed class ListIdChecksHandler(IProfileRepository profiles, IPublicProfileRepository publicProfiles)
{
    private const int Limit = 100;

    public async Task<IReadOnlyList<IdCheckRow>> HandleAsync(string? status, CancellationToken ct)
    {
        if (string.Equals(status, "decided", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var pending = (await profiles.ListPendingIdVerificationsAsync(Limit, ct).ConfigureAwait(false))
            .Where(p => p is { IdVerificationStatus: IdVerificationStatus.Pending, IdName: not null })
            .ToList();
        if (pending.Count == 0)
        {
            return [];
        }

        var names = await publicProfiles.FindManyByUserAsync([.. pending.Select(p => p.Id)], ct).ConfigureAwait(false);

        return [.. pending.Select(p => Row(p, names.GetValueOrDefault(p.Id)))];
    }

    private static IdCheckRow Row(UserProfile profile, Koleksi.Domain.Users.PublicProfile? publicProfile)
    {
        var bankName = profile.BankCheck?.RegisteredName;
        var account = string.IsNullOrWhiteSpace(profile.FullName) ? (publicProfile?.DisplayName ?? "-") : profile.FullName;

        return new IdCheckRow(
            new IdCheckParty(profile.Id, publicProfile?.Handle ?? "-", publicProfile?.DisplayName ?? account),
            profile.UpdatedAt,
            "KTP",
            nameof(IdVerificationStatus.Pending),
            account,
            profile.IdName ?? string.Empty,
            bankName,
            bankName is not null && PersonNameMatch.Matches(profile.IdName, bankName),
            profile.Version);
    }
}

/// <summary>
/// A link to the identity photo. Opening it is itself an audited staff action, written before the link is handed out: a private
/// identity document is never read without a record of who read it.
/// </summary>
public sealed class GetIdDocumentLinkHandler(
    ICurrentStaff staff, IProfileRepository profiles, IPrivateDocumentLinks links, IAuditLog audit, IClock clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public async Task<IdDocumentView> HandleAsync(string userId, CancellationToken ct)
    {
        var profile = await IdVerificationLookup.FindPendingAsync(profiles, userId, ct).ConfigureAwait(false);
        var key = profile.IdDocumentKey ?? throw IdVerificationLookup.NotFound();

        var entry = AuditEntry.Create(
            clock, staff.StaffId, staff.StaffName, AuditActions.IdVerificationDocumentViewed, AuditTargets.IdVerification,
            profile.Id, staff.RequestId);
        await audit.AppendAsync(entry, ct).ConfigureAwait(false);

        var url = await links.CreateReadUrlAsync(key, Lifetime, ct).ConfigureAwait(false);
        return new IdDocumentView(url?.ToString(), clock.UtcNow + Lifetime);
    }
}

/// <summary>Shared shape of the two decisions: find, check the version staff saw, apply the domain change, save with the audit entry.</summary>
internal static class IdVerificationDecision
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public static Task<ChangeDone> RunAsync(
        IIdempotencyStore idempotency,
        ICurrentStaff staff,
        IProfileRepository profiles,
        IClock clock,
        string kind,
        string userId,
        long seenVersion,
        string? idempotencyKey,
        string action,
        string after,
        Func<UserProfile, string?> decide,
        CancellationToken ct) =>
        idempotency.RunOnceAsync(
            $"id-verification-{kind}:{staff.StaffId}:{userId}",
            idempotencyKey,
            Retention,
            async () =>
            {
                var profile = await IdVerificationLookup.FindPendingAsync(profiles, userId, ct).ConfigureAwait(false);
                if (profile.Version != seenVersion)
                {
                    throw Changed();
                }

                var expectedVersion = profile.Version;
                var reason = decide(profile);

                var entry = AuditEntry.Create(
                    clock, staff.StaffId, staff.StaffName, action, AuditTargets.IdVerification, profile.Id, staff.RequestId,
                    reason: reason, before: nameof(IdVerificationStatus.Pending), after: after);

                try
                {
                    await profiles.DecideIdVerificationAsync(profile, expectedVersion, entry, ct).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    throw Changed();
                }

                return new ChangeDone();
            },
            ct,
            InFlightPolicy.Reject);

    private static DomainException Changed() =>
        DomainException.For("id_verification.changed", "The submission changed while you were reading it. Open it again.");
}

/// <summary>Approves a submission: the seller's identity is verified and the next step of the selling gate opens.</summary>
public sealed class ApproveIdVerificationHandler(
    ICurrentStaff staff, IProfileRepository profiles, IIdempotencyStore idempotency, IClock clock)
{
    public Task<ChangeDone> HandleAsync(string userId, long seenVersion, string? idempotencyKey, CancellationToken ct) =>
        IdVerificationDecision.RunAsync(
            idempotency, staff, profiles, clock, "approve", userId, seenVersion, idempotencyKey,
            AuditActions.IdVerificationApproved, nameof(IdVerificationStatus.Verified),
            profile =>
            {
                profile.ApproveIdVerification(clock);
                return null;
            },
            ct);
}

/// <summary>Rejects a submission with a reason for the audit trail. The seller may submit again.</summary>
public sealed class RejectIdVerificationHandler(
    ICurrentStaff staff, IProfileRepository profiles, IIdempotencyStore idempotency, IClock clock)
{
    private const int MinReason = 5;
    private const int MaxReason = 1000;

    public Task<ChangeDone> HandleAsync(string userId, long seenVersion, string? reasonText, string? idempotencyKey, CancellationToken ct)
    {
        var reason = reasonText?.Trim();
        if (reason is null || reason.Length < MinReason || reason.Length > MaxReason)
        {
            throw DomainException.For(
                "id_verification.reason_invalid", $"Give a reason of {MinReason} to {MaxReason} characters.");
        }

        return IdVerificationDecision.RunAsync(
            idempotency, staff, profiles, clock, "reject", userId, seenVersion, idempotencyKey,
            AuditActions.IdVerificationRejected, nameof(IdVerificationStatus.Rejected),
            profile =>
            {
                profile.RejectIdVerification(clock);
                return reason;
            },
            ct);
    }
}
