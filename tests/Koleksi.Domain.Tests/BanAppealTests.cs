using Koleksi.Domain.Common;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Domain.Tests;

/// <summary>Appealing a ban: within seven days, one appeal per ban, decided once; reversing lifts the ban to a clean record.</summary>
public sealed class BanAppealTests
{
    private const string User = "user-sub";
    private const string Text = "I paid late because the payment page failed twice. Please look again.";

    private static (AccountStanding Standing, TestClock Clock) Banned()
    {
        var clock = TestClock.AtEpoch();
        var standing = AccountStanding.Clean(User);
        for (var i = 0; i < AccountStanding.WarningsToBan; i++)
        {
            standing.Record(ViolationType.AuctionWinNotPaid, $"auction:{i}", clock);
        }

        return (standing, clock);
    }

    [Fact]
    public void An_appeal_within_seven_days_is_filed_open()
    {
        var (standing, clock) = Banned();
        clock.Advance(TimeSpan.FromDays(6));

        var appeal = BanAppeal.File(User, standing.BannedAt!.Value, $"  {Text}  ", clock);

        appeal.Status.ShouldBe(BanAppealStatus.Open);
        appeal.Text.ShouldBe(Text);
    }

    [Fact]
    public void An_appeal_after_seven_days_is_refused()
    {
        var (standing, clock) = Banned();
        clock.Advance(BanAppeal.Window + TimeSpan.FromSeconds(1));

        Should.Throw<DomainException>(() => BanAppeal.File(User, standing.BannedAt!.Value, Text, clock))
            .Code.ShouldBe("ban_appeal.window_closed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("too short")]
    public void An_appeal_needs_enough_words(string text)
    {
        var (standing, clock) = Banned();

        Should.Throw<DomainException>(() => BanAppeal.File(User, standing.BannedAt!.Value, text, clock))
            .Code.ShouldBe("ban_appeal.text_invalid");
    }

    [Fact]
    public void An_appeal_is_decided_once()
    {
        var (standing, clock) = Banned();
        var appeal = BanAppeal.File(User, standing.BannedAt!.Value, Text, clock);

        appeal.Decide(reverse: false, "Staff A", "The payments were genuinely missed.", clock);

        appeal.Status.ShouldBe(BanAppealStatus.Upheld);
        Should.Throw<DomainException>(() => appeal.Decide(reverse: true, "Staff B", "Changed my mind about it.", clock))
            .Code.ShouldBe("appeal.already_decided");
    }

    [Fact]
    public void The_id_round_trips_to_the_account_and_the_ban()
    {
        var (standing, clock) = Banned();
        var appeal = BanAppeal.File(User, standing.BannedAt!.Value, Text, clock);

        BanAppeal.TryParseId(appeal.Id, out var user, out var bannedAt).ShouldBeTrue();
        user.ShouldBe(User);
        bannedAt.ShouldBe(appeal.BannedAt);
        BanAppeal.TryParseId("no-dot", out _, out _).ShouldBeFalse();
        BanAppeal.TryParseId("../x.1", out _, out _).ShouldBeFalse();
    }

    [Fact]
    public void Lifting_a_ban_leaves_a_clean_record_so_one_more_warning_does_not_ban_again()
    {
        var (standing, clock) = Banned();

        standing.LiftBan();

        standing.IsBanned.ShouldBeFalse();
        standing.WarningsAt(clock.UtcNow).ShouldBe(0);
        standing.Record(ViolationType.AuctionWinNotPaid, "auction:new", clock).ShouldBe(StandingOutcome.Warned);
        Should.Throw<DomainException>(() => AccountStanding.Clean("other").LiftBan()).Code.ShouldBe("account.not_banned");
    }
}
