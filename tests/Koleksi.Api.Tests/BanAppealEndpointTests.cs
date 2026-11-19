using System.Net;
using System.Net.Http.Json;
using Koleksi.Application.Features.Standing;
using Koleksi.Domain.Users;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>
/// A banned person's appeal: the ban does not block filing it, it is filed once per ban, and an account that is not
/// banned has nothing to appeal.
/// </summary>
public sealed class BanAppealEndpointTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    private const string Text = "I paid late because the payment page failed twice. Please look again.";

    private static string NewId() => Guid.NewGuid().ToString("N")[..26];

    private async Task BanAsync(string userId)
    {
        using var scope = factory.Services.CreateScope();
        var standing = scope.ServiceProvider.GetRequiredService<AccountStandingService>();
        for (var i = 0; i < AccountStanding.WarningsToBan; i++)
        {
            await standing.RecordViolationAsync(userId, ViolationType.AuctionWinNotPaid, $"auction:{NewId()}", CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_banned_account_sees_it_may_appeal_and_files_once()
    {
        var user = NewId();
        await BanAsync(user);
        using var client = factory.CreateClientAs(user, "banned.appeals");

        var before = await (await client.GetAsync("/api/profile/ban-appeal")).ReadJsonAsync();
        before.GetProperty("banned").GetBoolean().ShouldBeTrue();
        before.GetProperty("canAppeal").GetBoolean().ShouldBeTrue();

        using var filed = await client.PostAsJsonAsync("/api/profile/ban-appeal", new { text = Text });
        filed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await filed.ReadJsonAsync()).GetProperty("status").GetString().ShouldBe("open");

        var after = await (await client.GetAsync("/api/profile/ban-appeal")).ReadJsonAsync();
        after.GetProperty("canAppeal").GetBoolean().ShouldBeFalse();
        after.GetProperty("appeal").GetProperty("status").GetString().ShouldBe("open");

        using var again = await client.PostAsJsonAsync("/api/profile/ban-appeal", new { text = Text });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("ban_appeal.already_filed");
    }

    [Fact]
    public async Task A_short_appeal_is_refused_with_its_own_code()
    {
        var user = NewId();
        await BanAsync(user);
        using var client = factory.CreateClientAs(user, "banned.short");

        using var response = await client.PostAsJsonAsync("/api/profile/ban-appeal", new { text = "too short" });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("ban_appeal.text_invalid");
    }

    [Fact]
    public async Task An_account_that_is_not_banned_has_nothing_to_appeal()
    {
        using var client = factory.CreateClientAs(NewId(), "not.banned");

        var view = await (await client.GetAsync("/api/profile/ban-appeal")).ReadJsonAsync();
        view.GetProperty("banned").GetBoolean().ShouldBeFalse();
        view.GetProperty("canAppeal").GetBoolean().ShouldBeFalse();

        using var response = await client.PostAsJsonAsync("/api/profile/ban-appeal", new { text = Text });
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("ban_appeal.not_banned");
    }

    [Fact]
    public async Task Signed_out_callers_are_refused()
    {
        using var anonymous = factory.CreateClient();

        (await anonymous.GetAsync("/api/profile/ban-appeal")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
