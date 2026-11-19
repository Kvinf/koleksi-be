using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.AdminApi.Tests;

/// <summary>Staff review of ban appeals: the queue, the detail, and the two decisions, with reversing lifting the ban.</summary>
public sealed class BanAppealReviewTests
{
    private const string Banned = "banned-sub";
    private const string Text = "I paid late because the payment page failed twice. Please look again.";

    private static BanAppeal Seed(AdminApiFactory factory)
    {
        factory.Profiles.Add(PublicProfile.Create(Banned, "pembeli-lama", factory.Clock.UtcNow.AddYears(-1), factory.Clock));

        var standing = AccountStanding.Clean(Banned);
        for (var i = 0; i < AccountStanding.WarningsToBan; i++)
        {
            standing.Record(ViolationType.AuctionWinNotPaid, $"auction:{i}", factory.Clock);
        }

        factory.Standings.Seed(standing);
        var appeal = BanAppeal.File(Banned, standing.BannedAt!.Value, Text, factory.Clock);
        factory.BanAppeals.Seed(appeal);
        return appeal;
    }

    [Fact]
    public async Task The_open_queue_and_the_detail_show_the_appeal_in_the_admin_sites_shape()
    {
        using var factory = new AdminApiFactory();
        var appeal = Seed(factory);
        using var client = factory.CreateStaffClient();

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/admin/appeals?status=open");
        rows.GetArrayLength().ShouldBe(1);
        rows[0].GetProperty("id").GetString().ShouldBe(appeal.Id);
        rows[0].GetProperty("decisionType").GetString().ShouldBe("ban");
        rows[0].GetProperty("user").GetProperty("handle").GetString().ShouldBe("pembeli-lama");
        (await client.GetFromJsonAsync<JsonElement>("/api/admin/appeals?status=decided")).GetArrayLength().ShouldBe(0);

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/admin/appeals/{Uri.EscapeDataString(appeal.Id)}");
        detail.GetProperty("text").GetString().ShouldBe(Text);
        detail.GetProperty("status").GetString().ShouldBe("open");
    }

    [Fact]
    public async Task Reversing_lifts_the_ban_and_writes_an_audit_entry()
    {
        using var factory = new AdminApiFactory();
        var appeal = Seed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/admin/appeals/{Uri.EscapeDataString(appeal.Id)}/decision",
            new { outcome = "reversed", reason = "The payment provider was down on both days." });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.Standings.FindAsync(Banned, CancellationToken.None))!.IsBanned.ShouldBeFalse();
        factory.Audit.Entries.ShouldContain(e => e.Action == AuditActions.BanAppealReversed && e.TargetId == appeal.Id);

        using var again = await client.PostAsJsonAsync(
            $"/api/admin/appeals/{Uri.EscapeDataString(appeal.Id)}/decision",
            new { outcome = "upheld", reason = "Second thoughts on this one." });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Upholding_keeps_the_ban()
    {
        using var factory = new AdminApiFactory();
        var appeal = Seed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsJsonAsync(
            $"/api/admin/appeals/{Uri.EscapeDataString(appeal.Id)}/decision",
            new { outcome = "upheld", reason = "Three unpaid auctions in a week." });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.Standings.FindAsync(Banned, CancellationToken.None))!.IsBanned.ShouldBeTrue();
    }

    [Fact]
    public async Task An_unknown_or_malformed_appeal_id_is_not_found()
    {
        using var factory = new AdminApiFactory();
        using var client = factory.CreateStaffClient();

        (await client.GetAsync("/api/admin/appeals/nobody.123")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/admin/appeals/not-an-id")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
