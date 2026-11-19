using Koleksi.Application.Abstractions;
using Koleksi.Application.Common;
using Koleksi.Application.Features.Standing;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;
using Koleksi.Domain.Users;

namespace Koleksi.Application.Features.Admin;

/// <summary>Who an appeal is from, as the admin site's <c>PartyRef</c>.</summary>
public sealed record AppealParty(string UserId, string Handle, string DisplayName);

/// <summary>One appeal in a staff queue, in the shape the admin site's <c>AppealSummary</c> reads.</summary>
/// <param name="DecisionType">Always <c>ban</c> today: bans are the only decision that can be appealed.</param>
/// <param name="DecisionRef">The ban the appeal answers: when it started.</param>
/// <param name="NotifiedAt">When the person was banned. The 7-day window counts from here.</param>
/// <param name="Status"><c>open</c>, <c>upheld</c> or <c>reversed</c>.</param>
public sealed record AppealRow(
    string Id,
    AppealParty User,
    string DecisionType,
    string DecisionRef,
    DateTimeOffset FiledAt,
    DateTimeOffset NotifiedAt,
    string Status);

public sealed record AppealOutcome(DateTimeOffset At, string StaffName, string Reason);

/// <summary>An appeal in full, in the shape the admin site's <c>AppealDetail</c> reads.</summary>
public sealed record AppealDetailView(
    string Id,
    AppealParty User,
    string DecisionType,
    string DecisionRef,
    DateTimeOffset FiledAt,
    DateTimeOffset NotifiedAt,
    string Status,
    string Text,
    string DecisionReason,
    DateTimeOffset DecidedAt,
    string DecidedBy,
    AppealOutcome? Outcome);

/// <param name="Outcome"><c>upheld</c> keeps the ban; <c>reversed</c> lifts it.</param>
public sealed record DecideAppealRequest(string? Outcome, string? Reason);

internal static class BanAppealLookup
{
    /// <summary>The ban itself was not a staff decision: three warnings for unpaid deals ban the account automatically.</summary>
    public const string BanDecidedBy = "System";

    public const string BanReason = "Reached 3 warnings for not paying a won auction or an accepted offer on time.";

    public static DomainException NotFound() => DomainException.For("appeal.not_found", "That appeal was not found.");

    public static async Task<BanAppeal> FindAsync(IBanAppealRepository repository, string id, CancellationToken ct)
    {
        if (!BanAppeal.TryParseId(id, out var userId, out var bannedAt))
        {
            throw NotFound();
        }

        return await repository.FindAsync(userId, bannedAt, ct).ConfigureAwait(false) ?? throw NotFound();
    }

    public static AppealParty Party(string userId, Koleksi.Domain.Users.PublicProfile? profile) =>
        new(userId, profile?.Handle ?? "-", profile?.DisplayName ?? profile?.Handle ?? "-");

    public static string Status(BanAppeal appeal) => appeal.Status.ToString().ToLowerInvariant();

    public static AppealRow Row(BanAppeal appeal, Koleksi.Domain.Users.PublicProfile? profile) =>
        new(appeal.Id, Party(appeal.UserId, profile), "ban", appeal.BannedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture),
            appeal.FiledAt, appeal.BannedAt, Status(appeal));
}

/// <summary>Appeals waiting, or decided, newest first. One index read, then one batched read of public names.</summary>
public sealed class ListAppealsHandler(IBanAppealRepository repository, IPublicProfileRepository profiles)
{
    private const int Limit = 100;

    public async Task<IReadOnlyList<AppealRow>> HandleAsync(string? status, CancellationToken ct)
    {
        // An unknown tab name is the default queue, not an error.
        var open = !string.Equals(status, "decided", StringComparison.OrdinalIgnoreCase);
        var appeals = await repository.ListAsync(open, Limit, ct).ConfigureAwait(false);
        var names = appeals.Count == 0
            ? new Dictionary<string, Koleksi.Domain.Users.PublicProfile>()
            : await profiles.FindManyByUserAsync([.. appeals.Select(a => a.UserId).Distinct(StringComparer.Ordinal)], ct).ConfigureAwait(false);

        return [.. appeals.Select(a => BanAppealLookup.Row(a, names.GetValueOrDefault(a.UserId)))];
    }
}

public sealed class GetAppealHandler(IBanAppealRepository repository, IPublicProfileRepository profiles)
{
    public async Task<AppealDetailView> HandleAsync(string id, CancellationToken ct)
    {
        var appeal = await BanAppealLookup.FindAsync(repository, id, ct).ConfigureAwait(false);
        var profile = await profiles.FindByUserAsync(appeal.UserId, ct).ConfigureAwait(false);
        var row = BanAppealLookup.Row(appeal, profile);

        return new AppealDetailView(
            row.Id, row.User, row.DecisionType, row.DecisionRef, row.FiledAt, row.NotifiedAt, row.Status,
            appeal.Text,
            BanAppealLookup.BanReason,
            appeal.BannedAt,
            BanAppealLookup.BanDecidedBy,
            appeal.DecidedAt is { } at && appeal.DecidedBy is { } by && appeal.DecisionReason is { } reason
                ? new AppealOutcome(at, by, reason)
                : null);
    }
}

/// <summary>
/// Staff's answer to an appeal. Reversing lifts the ban first and records the decision second: if the second write fails, the
/// appeal is still open and deciding it again finishes the job (the ban is already gone, so only the record is written). The
/// other order could leave an appeal marked reversed on an account that is still banned.
/// </summary>
public sealed class DecideAppealHandler(
    ICurrentStaff staff,
    IBanAppealRepository repository,
    IAccountStandingRepository standing,
    IIdempotencyStore idempotency,
    IClock clock)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public Task<ChangeDone> HandleAsync(string id, DecideAppealRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var reverse = request.Outcome switch
        {
            "reversed" => true,
            "upheld" => false,
            _ => throw DomainException.For("appeal.outcome_invalid", "Choose to uphold or reverse the decision."),
        };

        return idempotency.RunOnceAsync(
            $"appeal-decide:{staff.StaffId}:{id}",
            idempotencyKey,
            Retention,
            async () =>
            {
                var appeal = await BanAppealLookup.FindAsync(repository, id, ct).ConfigureAwait(false);
                var expectedVersion = appeal.Version;

                // Refuses a decided appeal and an unacceptable reason before anything is written.
                appeal.Decide(reverse, staff.StaffName, request.Reason, clock);

                if (reverse)
                {
                    var record = await standing.FindAsync(appeal.UserId, ct).ConfigureAwait(false);

                    // Lift only the ban this appeal answers. A ban that is already gone (an earlier attempt got this far) is fine.
                    if (record is { IsBanned: true } && record.BannedAt?.ToUnixTimeSeconds() == appeal.BannedAt.ToUnixTimeSeconds())
                    {
                        var version = record.Version;
                        record.LiftBan();
                        try
                        {
                            await standing.SaveAsync(record, version, ct).ConfigureAwait(false);
                        }
                        catch (ConcurrencyConflictException)
                        {
                            throw DomainException.For("appeal.changed", "The account changed while you were reading it. Open the appeal again.");
                        }
                    }
                }

                var audit = AuditEntry.Create(
                    clock, staff.StaffId, staff.StaffName,
                    reverse ? AuditActions.BanAppealReversed : AuditActions.BanAppealUpheld,
                    AuditTargets.BanAppeal, appeal.Id, staff.RequestId,
                    reason: appeal.DecisionReason, before: "open", after: BanAppealLookup.Status(appeal));

                try
                {
                    await repository.DecideAsync(appeal, expectedVersion, audit, ct).ConfigureAwait(false);
                }
                catch (ConcurrencyConflictException)
                {
                    throw DomainException.For("appeal.changed", "The appeal changed while you were reading it. Open it again.");
                }

                return new ChangeDone();
            },
            ct,
            InFlightPolicy.Reject);
    }
}
