using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.AdminApi.Tests;

/// <summary>Staff lifting a ban directly from the accounts page: <c>POST /api/admin/users/{id}/standing</c> with <c>unban</c>.</summary>
public sealed class AccountUnbanTests
{
    private const string Banned = "banned-sub";
    private const string Reason = "Verified with the buyer; the payments failed on our side.";

    private static void SeedBanned(AdminApiFactory factory, string userId = Banned)
    {
        var standing = AccountStanding.Clean(userId);
        for (var i = 0; i < AccountStanding.WarningsToBan; i++)
        {
            standing.Record(ViolationType.AuctionWinNotPaid, $"auction:{i}", factory.Clock);
        }

        factory.Standings.Seed(standing);
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    [Fact]
    public async Task Unbanning_lifts_the_ban_clears_the_strikes_and_writes_an_audit_entry()
    {
        using var factory = new AdminApiFactory();
        SeedBanned(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsJsonAsync($"/api/admin/users/{Banned}/standing", new { action = "unban", reason = Reason });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var record = await factory.Standings.FindAsync(Banned, CancellationToken.None);
        record!.IsBanned.ShouldBeFalse();
        record.StoredWarnings.ShouldBe(0);

        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.AccountUnbanned);
        entry.TargetType.ShouldBe(AuditTargets.Account);
        entry.TargetId.ShouldBe(Banned);
        entry.Reason.ShouldBe(Reason);
    }

    [Fact]
    public async Task An_account_that_is_not_banned_cannot_be_unbanned_and_nothing_is_audited()
    {
        using var factory = new AdminApiFactory();
        factory.Standings.Seed(AccountStanding.Clean("warned-sub"));
        using var client = factory.CreateStaffClient();

        using var clean = await client.PostAsJsonAsync("/api/admin/users/warned-sub/standing", new { action = "unban", reason = Reason });
        clean.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await CodeOf(clean)).ShouldBe("account.not_banned");

        using var unknown = await client.PostAsJsonAsync("/api/admin/users/nobody/standing", new { action = "unban", reason = Reason });
        unknown.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await CodeOf(unknown)).ShouldBe("account.not_banned");

        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_or_short_reason_is_refused_and_the_ban_stays()
    {
        using var factory = new AdminApiFactory();
        SeedBanned(factory);
        using var client = factory.CreateStaffClient();

        using var none = await client.PostAsJsonAsync($"/api/admin/users/{Banned}/standing", new { action = "unban" });
        none.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await CodeOf(none)).ShouldBe("admin.reason_invalid");

        using var tiny = await client.PostAsJsonAsync($"/api/admin/users/{Banned}/standing", new { action = "unban", reason = "ok" });
        tiny.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await factory.Standings.FindAsync(Banned, CancellationToken.None))!.IsBanned.ShouldBeTrue();
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_other_standing_actions_are_not_built_yet_and_change_nothing()
    {
        using var factory = new AdminApiFactory();
        SeedBanned(factory);
        using var client = factory.CreateStaffClient();

        foreach (var action in new[] { "warn", "suspend", "ban", "liftSuspension", "nonsense" })
        {
            using var response = await client.PostAsJsonAsync($"/api/admin/users/{Banned}/standing", new { action, reason = Reason, days = 7 });
            response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await CodeOf(response)).ShouldBe("account.action_unavailable");
        }

        (await factory.Standings.FindAsync(Banned, CancellationToken.None))!.IsBanned.ShouldBeTrue();
        factory.Audit.Entries.ShouldBeEmpty();
    }
}
