using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Users;

namespace Koleksi.Application.Features.Standing;

/// <summary>
/// A banned person's view of their ban and their appeal. Nothing staff-only is in it: who decided is left out.
/// </summary>
/// <param name="Banned">Whether the account is banned right now.</param>
/// <param name="BannedAt">When the current ban started.</param>
/// <param name="AppealBy">The last moment an appeal against the current ban can be filed.</param>
/// <param name="CanAppeal">Whether filing an appeal would be accepted right now.</param>
/// <param name="Appeal">The appeal against the current ban, or the last decided one when the ban was lifted on appeal.</param>
public sealed record MyBanAppealView(
    bool Banned,
    DateTimeOffset? BannedAt,
    DateTimeOffset? AppealBy,
    bool CanAppeal,
    MyBanAppeal? Appeal);

/// <param name="Status"><c>open</c>, <c>upheld</c> or <c>reversed</c>.</param>
/// <param name="Reason">What staff wrote for the person, once decided.</param>
public sealed record MyBanAppeal(string Status, string Text, DateTimeOffset FiledAt, DateTimeOffset? DecidedAt, string? Reason);

public sealed record FileBanAppealRequest(string? Text);

internal static class BanAppealViews
{
    public static MyBanAppeal Mine(BanAppeal appeal) =>
        new(appeal.Status.ToString().ToLowerInvariant(), appeal.Text, appeal.FiledAt, appeal.DecidedAt, appeal.DecisionReason);
}

/// <summary>Where the caller's ban and appeal stand.</summary>
public sealed class GetMyBanAppealHandler(
    ICurrentUser user, IAccountStandingRepository standing, IBanAppealRepository appeals, IClock clock)
{
    public async Task<MyBanAppealView> HandleAsync(CancellationToken ct)
    {
        var userId = user.RequireUserId();
        var record = await standing.FindAsync(userId, ct).ConfigureAwait(false);

        if (record?.BannedAt is not { } bannedAt)
        {
            return new MyBanAppealView(false, null, null, false, null);
        }

        var appeal = await appeals.FindAsync(userId, bannedAt, ct).ConfigureAwait(false);
        var appealBy = bannedAt + BanAppeal.Window;
        var canAppeal = appeal is null && clock.UtcNow <= appealBy;

        return new MyBanAppealView(true, bannedAt, appealBy, canAppeal, appeal is null ? null : BanAppealViews.Mine(appeal));
    }
}

/// <summary>Files an appeal against the caller's current ban. A banned account may call this (see BannedAccountMiddleware).</summary>
public sealed class FileBanAppealHandler(
    ICurrentUser user, IAccountStandingRepository standing, IBanAppealRepository appeals, IIdempotencyStore idempotency, IClock clock)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    public Task<MyBanAppeal> HandleAsync(FileBanAppealRequest request, string? idempotencyKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var userId = user.RequireUserId();

        return idempotency.RunOnceAsync(
            $"ban-appeal:{userId}",
            idempotencyKey,
            Retention,
            async () =>
            {
                var record = await standing.FindAsync(userId, ct).ConfigureAwait(false);
                if (record?.BannedAt is not { } bannedAt)
                {
                    throw DomainException.For("ban_appeal.not_banned", "This account is not banned, so there is nothing to appeal.");
                }

                // The domain checks the 7-day window and the text.
                var appeal = BanAppeal.File(userId, bannedAt, request.Text, clock);

                if (!await appeals.FileAsync(appeal, ct).ConfigureAwait(false))
                {
                    throw DomainException.For("ban_appeal.already_filed", "An appeal against this ban was already sent.");
                }

                return BanAppealViews.Mine(appeal);
            },
            ct);
    }
}
