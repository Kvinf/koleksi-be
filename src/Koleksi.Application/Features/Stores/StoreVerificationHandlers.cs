using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Standing;
using Koleksi.Domain.Catalog;
using Koleksi.Domain.Common;
using Koleksi.Domain.Stores;

namespace Koleksi.Application.Features.Stores;

/// <summary>What a store needs to apply, and where it stands against it.</summary>
public sealed record StoreVerificationEligibility(
    bool Eligible,
    string? Problem,
    int CompletedSales,
    int RequiredSales,
    int AccountAgeDays,
    int RequiredAccountAgeDays);

/// <summary>A seller's view of their own application. Nothing here is staff-only: no reviewer, no documents.</summary>
/// <param name="Status"><c>none</c>, <c>pending</c>, <c>approved</c>, <c>rejected</c> or <c>revoked</c>.</param>
/// <param name="Reason">Why staff rejected or revoked.</param>
/// <param name="ReapplyAfter">When the seller may apply again, after a rejection or a revocation.</param>
/// <param name="CanApply">Whether the apply action would be accepted right now.</param>
public sealed record MyStoreVerificationView(
    string Status,
    StoreVerificationEligibility Eligibility,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? DecidedAt,
    string? Reason,
    DateTimeOffset? ReapplyAfter,
    bool CanApply);

/// <param name="Note">What the seller tells staff about the store.</param>
/// <param name="DocumentKeys">Keys from <c>MediaPurpose.StoreDocument</c> upload grants, one per document.</param>
public sealed record ApplyForStoreVerificationRequest(string? Note, IReadOnlyList<string>? DocumentKeys);

/// <summary>Works out whether a store may apply. One place, so the status screen and the apply action cannot disagree.</summary>
public sealed class StoreEligibilityCheck(
    IPublicProfileRepository publicProfiles,
    IListingRepository listings,
    IAccountStandingRepository standing,
    IClock clock)
{
    /// <summary>The store's eligibility, or <c>null</c> when the account has no public store yet.</summary>
    public async Task<StoreVerificationEligibility?> CheckAsync(string userId, CancellationToken ct)
    {
        var profile = await publicProfiles.FindByUserAsync(userId, ct).ConfigureAwait(false);
        if (profile is null)
        {
            return null;
        }

        var salesTask = listings.CountBySellerAsync(userId, ListingStatus.Sold, ct);
        var standingTask = standing.FindAsync(userId, ct);
        await Task.WhenAll(salesTask, standingTask).ConfigureAwait(false);

        var now = clock.UtcNow;
        var sales = await salesTask.ConfigureAwait(false);
        var record = await standingTask.ConfigureAwait(false);
        var problem = StoreVerificationRules.EligibilityProblem(
            sales, profile.MemberSince, record?.WarningsAt(now) ?? 0, record?.IsBanned ?? false, now);

        return new StoreVerificationEligibility(
            problem is null,
            problem,
            sales,
            StoreVerificationRules.MinCompletedSales,
            Math.Max(0, (int)(now - profile.MemberSince).TotalDays),
            (int)StoreVerificationRules.MinAccountAge.TotalDays);
    }
}

/// <summary>The caller's own application and whether they may apply.</summary>
public sealed class GetMyStoreVerificationHandler(
    ICurrentUser user,
    IStoreVerificationRepository repository,
    StoreEligibilityCheck eligibility,
    IClock clock)
{
    public async Task<MyStoreVerificationView> HandleAsync(CancellationToken ct)
    {
        var userId = user.RequireUserId();

        var applicationTask = repository.FindAsync(userId, ct);
        var eligibilityTask = eligibility.CheckAsync(userId, ct);
        await Task.WhenAll(applicationTask, eligibilityTask).ConfigureAwait(false);

        var application = await applicationTask.ConfigureAwait(false);

        // An account with no public store has nothing to verify: shown as "not eligible", never as an error.
        var facts = await eligibilityTask.ConfigureAwait(false) ?? new StoreVerificationEligibility(
            false, "store_verification.no_store", 0, StoreVerificationRules.MinCompletedSales, 0, (int)StoreVerificationRules.MinAccountAge.TotalDays);

        var waiting = application is { Status: StoreVerificationStatus.Rejected or StoreVerificationStatus.Revoked, ReapplyAfter: { } after } && clock.UtcNow < after;
        var canApply = facts.Eligible && (application is null || (application.Status is StoreVerificationStatus.Rejected or StoreVerificationStatus.Revoked && !waiting));

        return new MyStoreVerificationView(
            application is null ? "none" : application.Status.ToString().ToLowerInvariant(),
            facts,
            application?.SubmittedAt,
            application?.DecidedAt,
            application?.DecisionReason,
            application?.ReapplyAfter,
            canApply);
    }
}

/// <summary>
/// Submits the caller's store for verification. Refused unless the store is eligible, every document is the caller's own private
/// upload, and the domain accepts the note and the documents.
/// </summary>
public sealed class ApplyForStoreVerificationHandler(
    ICurrentUser user,
    IStoreVerificationRepository repository,
    StoreEligibilityCheck eligibility,
    IMediaStorage media,
    IIdempotencyStore idempotency,
    IClock clock)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public Task<MyStoreVerificationAck> HandleAsync(ApplyForStoreVerificationRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = user.RequireUserId();
        return idempotency.RunOnceAsync(
            $"store-verification-apply:{userId}",
            idempotencyKey,
            Retention,
            () => ApplyAsync(userId, request, ct),
            ct,
            InFlightPolicy.Reject);
    }

    private async Task<MyStoreVerificationAck> ApplyAsync(string userId, ApplyForStoreVerificationRequest request, CancellationToken ct)
    {
        var facts = await eligibility.CheckAsync(userId, ct).ConfigureAwait(false)
            ?? throw DomainException.For("store_verification.no_store", "Set up your store before applying.");

        if (facts.Problem is { } problem)
        {
            throw DomainException.For(problem, "This store cannot apply yet.");
        }

        // Keys come from the browser. Each must be the caller's own, of the right purpose, and actually uploaded; a key that is
        // someone else's answers like one that was never uploaded.
        var keys = request.DocumentKeys ?? [];
        if (keys.Count is < StoreVerificationRules.MinDocuments or > StoreVerificationRules.MaxDocuments)
        {
            throw DomainException.For("store_verification.documents_invalid", "Attach 1 to 3 documents.");
        }

        foreach (var key in keys)
        {
            if (!await media.VerifyOwnedUploadAsync(MediaPurpose.StoreDocument, userId, key, ct).ConfigureAwait(false))
            {
                throw DomainException.For("store_verification.document_not_uploaded", "One of the documents did not upload. Upload it again.");
            }
        }

        var existing = await repository.FindAsync(userId, ct).ConfigureAwait(false);
        var application = StoreVerification.Apply(existing, userId, request.Note, keys, facts.CompletedSales, clock);

        try
        {
            await repository.SubmitAsync(application, existing?.Version ?? 0, ct).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException)
        {
            throw DomainException.For("store_verification.changed", "Your application changed. Open the page again.");
        }

        return new MyStoreVerificationAck();
    }
}

/// <summary>The answer to a submitted application. Recorded for an idempotent replay.</summary>
public sealed record MyStoreVerificationAck(string Status = "pending");
