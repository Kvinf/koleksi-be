using Koleksi.Domain.Common;

namespace Koleksi.Domain.Stores;

/// <summary>Where a store's verification application stands.</summary>
public enum StoreVerificationStatus
{
    /// <summary>Submitted and waiting for staff.</summary>
    Pending = 0,

    /// <summary>Staff approved it: the store shows the verified badge.</summary>
    Approved = 1,

    /// <summary>Staff turned the application down, with a reason the seller can read.</summary>
    Rejected = 2,

    /// <summary>Staff took the badge away after approving it.</summary>
    Revoked = 3,
}

/// <summary>The thresholds and limits of store verification. One place, so the rule and its tests cannot drift apart.</summary>
public static class StoreVerificationRules
{
    /// <summary>Sold listings a store needs before it may apply.</summary>
    public const int MinCompletedSales = 10;

    /// <summary>How long the account must have existed before its store may apply.</summary>
    public static readonly TimeSpan MinAccountAge = TimeSpan.FromDays(30);

    /// <summary>How long a seller waits to apply again after a rejection or a revocation.</summary>
    public static readonly TimeSpan ReapplyWait = TimeSpan.FromDays(30);

    public const int MinNoteLength = 20;
    public const int MaxNoteLength = 1000;
    public const int MinDocuments = 1;
    public const int MaxDocuments = 3;
    public const int MinReasonLength = 5;
    public const int MaxReasonLength = 500;

    /// <summary>
    /// Why a store may not apply, or <c>null</c> when it may. The codes are the API's error codes.
    /// </summary>
    /// <param name="completedSales">Listings the seller has sold.</param>
    /// <param name="memberSince">When the account was created.</param>
    /// <param name="activeWarnings">Warnings that still count against the account today.</param>
    /// <param name="banned">Whether the account is banned.</param>
    /// <param name="now">The current time.</param>
    public static string? EligibilityProblem(int completedSales, DateTimeOffset memberSince, int activeWarnings, bool banned, DateTimeOffset now)
    {
        if (banned || activeWarnings > 0)
        {
            return "store_verification.account_standing";
        }

        if (completedSales < MinCompletedSales)
        {
            return "store_verification.not_enough_sales";
        }

        return now - memberSince < MinAccountAge ? "store_verification.account_too_new" : null;
    }
}

/// <summary>
/// One store's application to be verified, and its outcome. There is one record per store; applying again after a rejection or a
/// revocation replaces it.
/// </summary>
/// <remarks>
/// The documents are keys into the private bucket: they have no public URL, and staff read them through a short-lived link. The
/// seller's note and the keys are for staff only; the seller sees their own status and, on a rejection, the reason.
/// </remarks>
public sealed class StoreVerification
{
    private readonly List<string> _documentKeys;

    private StoreVerification(
        string userId, StoreVerificationStatus status, string note, IEnumerable<string> documentKeys, DateTimeOffset submittedAt, int completedSales)
    {
        UserId = userId;
        Status = status;
        Note = note;
        _documentKeys = [.. documentKeys];
        SubmittedAt = submittedAt;
        CompletedSalesAtApplication = completedSales;
    }

    /// <summary>The store's owner. A store is its owner's account.</summary>
    public string UserId { get; }

    public StoreVerificationStatus Status { get; private set; }

    /// <summary>What the seller told staff about the store.</summary>
    public string Note { get; }

    /// <summary>Private-bucket keys of the documents the seller uploaded.</summary>
    public IReadOnlyList<string> DocumentKeys => _documentKeys;

    public DateTimeOffset SubmittedAt { get; }

    /// <summary>Listings the store had sold when it applied. Recorded so staff see what it qualified with, without re-reading the catalogue.</summary>
    public int CompletedSalesAtApplication { get; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary>The staff member's sign-in name. Never shown to the seller.</summary>
    public string? DecidedBy { get; private set; }

    /// <summary>Why staff rejected or revoked. Shown to the seller.</summary>
    public string? DecisionReason { get; private set; }

    /// <summary>The earliest time the seller may apply again, after a rejection or a revocation.</summary>
    public DateTimeOffset? ReapplyAfter { get; private set; }

    /// <summary>Optimistic-concurrency token.</summary>
    public long Version { get; private set; }

    public bool IsVerified => Status == StoreVerificationStatus.Approved;

    /// <summary>Starts an application, or replaces a finished one once its waiting period has passed.</summary>
    public static StoreVerification Apply(
        StoreVerification? existing, string userId, string? note, IReadOnlyList<string> documentKeys, int completedSales, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(documentKeys);
        ArgumentNullException.ThrowIfNull(clock);

        var now = clock.UtcNow;

        switch (existing?.Status)
        {
            case StoreVerificationStatus.Pending:
                throw DomainException.For("store_verification.already_pending", "Your application is already waiting for review.");
            case StoreVerificationStatus.Approved:
                throw DomainException.For("store_verification.already_verified", "Your store is already verified.");
            case StoreVerificationStatus.Rejected or StoreVerificationStatus.Revoked when existing.ReapplyAfter is { } after && now < after:
                throw DomainException.For("store_verification.reapply_later", "You can apply again later.");
        }

        var trimmed = (note ?? string.Empty).Trim();
        if (trimmed.Length is < StoreVerificationRules.MinNoteLength or > StoreVerificationRules.MaxNoteLength
            || trimmed.Any(c => char.IsControl(c) && c is not '\n' and not '\r'))
        {
            throw DomainException.For("store_verification.note_invalid", "Tell us about your store in 20 to 1000 characters.");
        }

        var keys = documentKeys.Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count is < StoreVerificationRules.MinDocuments or > StoreVerificationRules.MaxDocuments)
        {
            throw DomainException.For("store_verification.documents_invalid", "Attach 1 to 3 documents.");
        }

        return new StoreVerification(userId, StoreVerificationStatus.Pending, trimmed, keys, now, completedSales)
        {
            Version = existing?.Version ?? 0,
        };
    }

    /// <summary>Rebuilds a stored application. No rules: it was valid when it was written.</summary>
    public static StoreVerification Rehydrate(
        string userId,
        StoreVerificationStatus status,
        string note,
        IEnumerable<string> documentKeys,
        DateTimeOffset submittedAt,
        int completedSales,
        DateTimeOffset? decidedAt,
        string? decidedBy,
        string? decisionReason,
        DateTimeOffset? reapplyAfter,
        long version) =>
        new(userId, status, note, documentKeys, submittedAt, completedSales)
        {
            DecidedAt = decidedAt,
            DecidedBy = decidedBy,
            DecisionReason = decisionReason,
            ReapplyAfter = reapplyAfter,
            Version = version,
        };

    public void Approve(string staffName, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffName);
        ArgumentNullException.ThrowIfNull(clock);

        RequireStatus(StoreVerificationStatus.Pending);
        Decide(StoreVerificationStatus.Approved, staffName, reason: null, clock.UtcNow, reapplyAfter: null);
    }

    public void Reject(string staffName, string? reason, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffName);
        ArgumentNullException.ThrowIfNull(clock);

        RequireStatus(StoreVerificationStatus.Pending);
        var now = clock.UtcNow;
        Decide(StoreVerificationStatus.Rejected, staffName, CleanReason(reason), now, now + StoreVerificationRules.ReapplyWait);
    }

    /// <summary>Takes the badge away from a store that was approved.</summary>
    public void Revoke(string staffName, string? reason, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffName);
        ArgumentNullException.ThrowIfNull(clock);

        RequireStatus(StoreVerificationStatus.Approved);
        var now = clock.UtcNow;
        Decide(StoreVerificationStatus.Revoked, staffName, CleanReason(reason), now, now + StoreVerificationRules.ReapplyWait);
    }

    private void RequireStatus(StoreVerificationStatus expected)
    {
        if (Status != expected)
        {
            throw DomainException.For("store_verification.wrong_state", "This application is not in a state that allows that.");
        }
    }

    private void Decide(StoreVerificationStatus status, string staffName, string? reason, DateTimeOffset now, DateTimeOffset? reapplyAfter)
    {
        Status = status;
        DecidedAt = now;
        DecidedBy = staffName;
        DecisionReason = reason;
        ReapplyAfter = reapplyAfter;
    }

    private static string CleanReason(string? reason)
    {
        var trimmed = (reason ?? string.Empty).Trim();
        if (trimmed.Length is < StoreVerificationRules.MinReasonLength or > StoreVerificationRules.MaxReasonLength
            || trimmed.Any(char.IsControl))
        {
            throw DomainException.For("store_verification.reason_invalid", "Give a reason of 5 to 500 characters.");
        }

        return trimmed;
    }
}
