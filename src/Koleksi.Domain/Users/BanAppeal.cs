using System.Globalization;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;

namespace Koleksi.Domain.Users;

/// <summary>Where an appeal stands.</summary>
public enum BanAppealStatus
{
    /// <summary>Waiting for staff.</summary>
    Open = 0,

    /// <summary>Staff looked at it and the ban stays.</summary>
    Upheld = 1,

    /// <summary>Staff lifted the ban.</summary>
    Reversed = 2,
}

/// <summary>
/// A banned person's request to have the ban looked at again.
/// </summary>
/// <remarks>
/// <para>
/// <b>One appeal per ban.</b> The appeal belongs to the ban it answers, named by the moment the ban started
/// (<see cref="BannedAt"/>), so a second appeal for the same ban cannot be filed, and a person who is banned again
/// after a reversal has a fresh appeal for the new ban.
/// </para>
/// <para>
/// <b>Seven days.</b> The appeal must be filed within <see cref="Window"/> of the ban. After that the way to be heard
/// is customer support, not a form that stays open for ever.
/// </para>
/// </remarks>
public sealed class BanAppeal
{
    public const int MinTextLength = 20;

    public const int MaxTextLength = 2000;

    /// <summary>How long after a ban an appeal may be filed.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private BanAppeal(string userId, DateTimeOffset bannedAt)
    {
        UserId = userId;
        BannedAt = bannedAt;
        Text = string.Empty;
    }

    public string UserId { get; }

    /// <summary>When the ban this appeal answers started.</summary>
    public DateTimeOffset BannedAt { get; }

    public string Text { get; private set; }

    public DateTimeOffset FiledAt { get; private set; }

    public BanAppealStatus Status { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public string? DecidedBy { get; private set; }

    /// <summary>What staff wrote for the person to read.</summary>
    public string? DecisionReason { get; private set; }

    /// <summary>Optimistic-concurrency token. Zero means not stored yet.</summary>
    public long Version { get; private set; }

    /// <summary>What staff call this appeal. Stable for the life of the ban.</summary>
    public string Id => IdFor(UserId, BannedAt);

    public static string IdFor(string userId, DateTimeOffset bannedAt) =>
        string.Create(CultureInfo.InvariantCulture, $"{userId}.{bannedAt.ToUnixTimeSeconds()}");

    /// <summary>Splits an appeal id back into the account and the ban, or <c>false</c> when it is not one.</summary>
    public static bool TryParseId(string? id, out string userId, out DateTimeOffset bannedAt)
    {
        userId = string.Empty;
        bannedAt = default;

        if (id is null || id.Length > 100)
        {
            return false;
        }

        var dot = id.LastIndexOf('.');
        if (dot <= 0 || dot == id.Length - 1)
        {
            return false;
        }

        var user = id[..dot];
        if (!user.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            || !long.TryParse(id[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds > 253402300799)
        {
            return false;
        }

        userId = user;
        bannedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    /// <summary>Files an appeal against the ban that started at <paramref name="bannedAt"/>.</summary>
    public static BanAppeal File(string userId, DateTimeOffset bannedAt, string? text, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(clock);

        var now = clock.UtcNow;
        if (now > bannedAt + Window)
        {
            throw DomainException.For("ban_appeal.window_closed", "An appeal has to be filed within 7 days of the ban.");
        }

        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length is < MinTextLength or > MaxTextLength || trimmed.Contains('\0', StringComparison.Ordinal))
        {
            throw DomainException.For(
                "ban_appeal.text_invalid",
                $"An appeal must be {MinTextLength} to {MaxTextLength} characters.");
        }

        // Keyed by whole seconds, so the stored ban moment matches the id exactly.
        var ban = DateTimeOffset.FromUnixTimeSeconds(bannedAt.ToUnixTimeSeconds());
        return new BanAppeal(userId, ban) { Text = trimmed, FiledAt = now, Status = BanAppealStatus.Open };
    }

    /// <summary>Records staff's answer. Lifting the ban itself is the caller's job (see <c>AccountStanding.LiftBan</c>).</summary>
    public void Decide(bool reverse, string staffName, string? reason, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffName);
        ArgumentNullException.ThrowIfNull(clock);

        if (Status != BanAppealStatus.Open)
        {
            throw DomainException.For("appeal.already_decided", "This appeal has already been decided.");
        }

        DecisionReason = AdminReason.Require(reason);
        DecidedBy = staffName;
        DecidedAt = clock.UtcNow;
        Status = reverse ? BanAppealStatus.Reversed : BanAppealStatus.Upheld;
    }

    /// <summary>Reconstructs a stored appeal. Only the persistence layer calls this.</summary>
    public static BanAppeal Rehydrate(
        string userId,
        DateTimeOffset bannedAt,
        string text,
        DateTimeOffset filedAt,
        BanAppealStatus status,
        DateTimeOffset? decidedAt,
        string? decidedBy,
        string? decisionReason,
        long version) =>
        new(userId, bannedAt)
        {
            Text = text,
            FiledAt = filedAt,
            Status = status,
            DecidedAt = decidedAt,
            DecidedBy = decidedBy,
            DecisionReason = decisionReason,
            Version = version,
        };
}
