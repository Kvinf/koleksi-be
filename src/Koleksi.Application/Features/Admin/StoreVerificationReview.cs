using Koleksi.Application.Abstractions;
using Koleksi.Application.Common;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;
using Koleksi.Domain.Stores;

namespace Koleksi.Application.Features.Admin;

/// <summary>One application in a staff queue.</summary>
/// <param name="UserId">The store owner's account id: what every other call names.</param>
/// <param name="Handle">The store's public handle, or <c>-</c> if it has none.</param>
public sealed record StoreVerificationRow(
    string UserId,
    string Handle,
    string? DisplayName,
    string Status,
    DateTimeOffset SubmittedAt,
    DateTimeOffset? DecidedAt,
    int CompletedSales);

/// <summary>An application in full, for the decision.</summary>
/// <param name="DocumentCount">How many documents there are. Each is opened through its own audited link.</param>
public sealed record StoreVerificationDetail(
    StoreVerificationRow Summary,
    string Note,
    int DocumentCount,
    DateTimeOffset MemberSince,
    string? DecidedBy,
    string? Reason,
    DateTimeOffset? ReapplyAfter);

/// <summary>A short-lived link to one private document. <c>Url</c> is <c>null</c> when documents cannot be read in this setup.</summary>
public sealed record StoreDocumentLink(string? Url, DateTimeOffset ExpiresAt);

public sealed record ApproveStoreVerificationRequest(string? Note);

public sealed record RejectStoreVerificationRequest(string? Reason);

public sealed record RevokeStoreVerificationRequest(string? Reason);

internal static class StoreVerificationLookup
{
    public static DomainException NotFound() =>
        DomainException.For("store_verification.not_found", "That application does not exist.");

    /// <summary>The application of an account, or <c>store_verification.not_found</c>. The id is caller input: only a plausible one reaches a key.</summary>
    public static async Task<StoreVerification> FindAsync(IStoreVerificationRepository repository, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > 64 || !userId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw NotFound();
        }

        return await repository.FindAsync(userId, ct).ConfigureAwait(false) ?? throw NotFound();
    }

    public static StoreVerificationRow Row(StoreVerification application, Koleksi.Domain.Users.PublicProfile? profile) =>
        new(
            application.UserId,
            profile?.Handle ?? "-",
            profile?.DisplayName,
            application.Status.ToString(),
            application.SubmittedAt,
            application.DecidedAt,
            application.CompletedSalesAtApplication);
}

/// <summary>The applications in one state, newest first. One index read, then one batched read of the stores' public names.</summary>
public sealed class ListStoreVerificationsHandler(IStoreVerificationRepository repository, IPublicProfileRepository profiles)
{
    private const int Limit = 100;

    public async Task<IReadOnlyList<StoreVerificationRow>> HandleAsync(string? status, CancellationToken ct)
    {
        // An unknown state is the default queue, not an error: it is a tab name from the URL.
        var parsed = Enum.TryParse<StoreVerificationStatus>(status, ignoreCase: true, out var value) && Enum.IsDefined(value)
            ? value
            : StoreVerificationStatus.Pending;

        var applications = await repository.ListByStatusAsync(parsed, Limit, ct).ConfigureAwait(false);
        var names = applications.Count == 0
            ? new Dictionary<string, Koleksi.Domain.Users.PublicProfile>()
            : await profiles.FindManyByUserAsync([.. applications.Select(a => a.UserId)], ct).ConfigureAwait(false);

        return [.. applications.Select(a => StoreVerificationLookup.Row(a, names.GetValueOrDefault(a.UserId)))];
    }
}

/// <summary>One application with what the seller wrote. The documents are not in it: each is fetched, and audited, on its own.</summary>
public sealed class GetStoreVerificationHandler(IStoreVerificationRepository repository, IPublicProfileRepository profiles)
{
    public async Task<StoreVerificationDetail> HandleAsync(string userId, CancellationToken ct)
    {
        var application = await StoreVerificationLookup.FindAsync(repository, userId, ct).ConfigureAwait(false);
        var profile = await profiles.FindByUserAsync(application.UserId, ct).ConfigureAwait(false);

        return new StoreVerificationDetail(
            StoreVerificationLookup.Row(application, profile),
            application.Note,
            application.DocumentKeys.Count,
            profile?.MemberSince ?? application.SubmittedAt,
            application.DecidedBy,
            application.DecisionReason,
            application.ReapplyAfter);
    }
}

/// <summary>
/// A link to one document of an application. Opening a document is itself an audited staff action, written before the link is
/// handed out: a private identity or business document is never read without a record of who read it.
/// </summary>
public sealed class GetStoreDocumentLinkHandler(
    ICurrentStaff staff,
    IStoreVerificationRepository repository,
    IPrivateDocumentLinks links,
    IAuditLog audit,
    IClock clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public async Task<StoreDocumentLink> HandleAsync(string userId, int index, CancellationToken ct)
    {
        var application = await StoreVerificationLookup.FindAsync(repository, userId, ct).ConfigureAwait(false);
        if (index < 0 || index >= application.DocumentKeys.Count)
        {
            throw StoreVerificationLookup.NotFound();
        }

        var entry = AuditEntry.Create(
            clock, staff.StaffId, staff.StaffName, AuditActions.StoreVerificationDocumentViewed, AuditTargets.StoreVerification,
            application.UserId, staff.RequestId, after: $"document {index + 1} of {application.DocumentKeys.Count}");
        await audit.AppendAsync(entry, ct).ConfigureAwait(false);

        var url = await links.CreateReadUrlAsync(application.DocumentKeys[index], Lifetime, ct).ConfigureAwait(false);
        return new StoreDocumentLink(url?.ToString(), clock.UtcNow + Lifetime);
    }
}

/// <summary>Shared shape of the three decisions: find, apply the domain change, save with the audit entry in one transaction.</summary>
internal static class StoreVerificationDecision
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public static Task<ChangeDone> RunAsync(
        IIdempotencyStore idempotency,
        ICurrentStaff staff,
        IStoreVerificationRepository repository,
        IClock clock,
        string kind,
        string userId,
        string? idempotencyKey,
        string action,
        Func<StoreVerification, string?> decide,
        CancellationToken ct) =>
        idempotency.RunOnceAsync(
            $"store-verification-{kind}:{staff.StaffId}:{userId}",
            idempotencyKey,
            Retention,
            async () =>
            {
                var application = await StoreVerificationLookup.FindAsync(repository, userId, ct).ConfigureAwait(false);
                var before = application.Status.ToString();
                var expectedVersion = application.Version;

                // The domain refuses a decision the state does not allow, and a reason that is not acceptable.
                var reason = decide(application);

                var audit = AuditEntry.Create(
                    clock, staff.StaffId, staff.StaffName, action, AuditTargets.StoreVerification, application.UserId, staff.RequestId,
                    reason: reason, before: before, after: application.Status.ToString());

                try
                {
                    await repository.DecideAsync(application, expectedVersion, audit, ct).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    throw DomainException.For("store_verification.changed", "The application changed while you were reading it. Open it again.");
                }

                return new ChangeDone();
            },
            ct,
            InFlightPolicy.Reject);
}

/// <summary>Approves an application: the store shows the verified badge.</summary>
public sealed class ApproveStoreVerificationHandler(
    ICurrentStaff staff, IStoreVerificationRepository repository, IIdempotencyStore idempotency, IClock clock)
{
    public Task<ChangeDone> HandleAsync(string userId, string? idempotencyKey, CancellationToken ct) =>
        StoreVerificationDecision.RunAsync(
            idempotency, staff, repository, clock, "approve", userId, idempotencyKey, AuditActions.StoreVerificationApproved,
            application =>
            {
                application.Approve(staff.StaffName, clock);
                return null;
            },
            ct);
}

/// <summary>Rejects an application with a reason the seller will read. They may apply again after the waiting period.</summary>
public sealed class RejectStoreVerificationHandler(
    ICurrentStaff staff, IStoreVerificationRepository repository, IIdempotencyStore idempotency, IClock clock)
{
    public Task<ChangeDone> HandleAsync(string userId, RejectStoreVerificationRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return StoreVerificationDecision.RunAsync(
            idempotency, staff, repository, clock, "reject", userId, idempotencyKey, AuditActions.StoreVerificationRejected,
            application =>
            {
                application.Reject(staff.StaffName, request.Reason, clock);
                return application.DecisionReason;
            },
            ct);
    }
}

/// <summary>Takes the badge away from an approved store, with a reason the seller will read.</summary>
public sealed class RevokeStoreVerificationHandler(
    ICurrentStaff staff, IStoreVerificationRepository repository, IIdempotencyStore idempotency, IClock clock)
{
    public Task<ChangeDone> HandleAsync(string userId, RevokeStoreVerificationRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return StoreVerificationDecision.RunAsync(
            idempotency, staff, repository, clock, "revoke", userId, idempotencyKey, AuditActions.StoreVerificationRevoked,
            application =>
            {
                application.Revoke(staff.StaffName, request.Reason, clock);
                return application.DecisionReason;
            },
            ct);
    }
}
