using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Stores;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.AdminApi.Tests;

/// <summary>Staff review of store verification: the queues, the private documents, and the three decisions with their audit entries.</summary>
public sealed class StoreVerificationReviewTests
{
    private const string Owner = "owner-sub";
    private const string Note = "Toko kartu Pokemon sejak 2019, punya toko fisik di Bandung.";

    private static StoreVerification Seed(AdminApiFactory factory, string userId = Owner, bool approved = false)
    {
        factory.Profiles.Add(PublicProfile.Create(userId, "tokokartu", factory.Clock.UtcNow.AddYears(-1), factory.Clock));
        var application = StoreVerification.Apply(null, userId, Note, [$"storedocs/{userId}/a.jpg", $"storedocs/{userId}/b.jpg"], 14, factory.Clock);
        if (approved)
        {
            application.Approve("alice", factory.Clock);
        }

        factory.StoreVerifications.Seed(application);
        return application;
    }

    private static string Code(JsonElement body) => body.GetProperty("code").GetString()!;

    [Fact]
    public async Task The_pending_queue_lists_the_application_with_the_stores_handle()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/admin/store-verifications");

        rows.GetArrayLength().ShouldBe(1);
        rows[0].GetProperty("userId").GetString().ShouldBe(Owner);
        rows[0].GetProperty("handle").GetString().ShouldBe("tokokartu");
        rows[0].GetProperty("completedSales").GetInt32().ShouldBe(14);
    }

    [Fact]
    public async Task Each_state_has_its_own_queue_and_an_unknown_state_is_the_pending_one()
    {
        using var factory = new AdminApiFactory();
        Seed(factory, approved: true);
        using var client = factory.CreateStaffClient();

        (await client.GetFromJsonAsync<JsonElement>("/api/admin/store-verifications?status=approved")).GetArrayLength().ShouldBe(1);
        (await client.GetFromJsonAsync<JsonElement>("/api/admin/store-verifications?status=pending")).GetArrayLength().ShouldBe(0);
        (await client.GetFromJsonAsync<JsonElement>("/api/admin/store-verifications?status=nonsense")).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task The_detail_shows_what_the_seller_wrote_but_never_the_document_keys()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.GetAsync($"/api/admin/store-verifications/{Owner}");
        var text = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        text.ShouldContain("Toko kartu Pokemon");
        text.ShouldContain("\"documentCount\":2");
        text.ShouldNotContain("storedocs/");
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Opening_a_document_gives_a_short_link_and_writes_an_audit_entry()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsync($"/api/admin/store-verifications/{Owner}/documents/1/link", content: null);
        var link = await response.Content.ReadFromJsonAsync<JsonElement>();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        link.GetProperty("url").GetString()!.ShouldContain($"storedocs/{Owner}/b.jpg");
        link.GetProperty("url").GetString()!.ShouldContain("ttl=300");
        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.StoreVerificationDocumentViewed);
        entry.TargetId.ShouldBe(Owner);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(99)]
    public async Task A_document_that_does_not_exist_is_a_404_and_is_not_audited(int index)
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsync($"/api/admin/store-verifications/{Owner}/documents/{index}/link", content: null);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Approving_verifies_the_store_and_writes_one_audit_entry()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsync($"/api/admin/store-verifications/{Owner}/approve", content: null);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var stored = (await factory.StoreVerifications.FindAsync(Owner, CancellationToken.None))!;
        stored.Status.ShouldBe(StoreVerificationStatus.Approved);
        stored.DecidedBy.ShouldBe("alice");
        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.StoreVerificationApproved);
        entry.Before.ShouldBe("Pending");
        entry.After.ShouldBe("Approved");
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_and_keeps_it_for_the_seller()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        using var refused = await client.PostAsJsonAsync($"/api/admin/store-verifications/{Owner}/reject", new { reason = "abc" });
        Code(await refused.Content.ReadFromJsonAsync<JsonElement>()).ShouldBe("store_verification.reason_invalid");
        (await factory.StoreVerifications.FindAsync(Owner, CancellationToken.None))!.Status.ShouldBe(StoreVerificationStatus.Pending);
        factory.Audit.Entries.ShouldBeEmpty();

        using var response = await client.PostAsJsonAsync($"/api/admin/store-verifications/{Owner}/reject", new { reason = "Dokumen tidak terbaca." });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var stored = (await factory.StoreVerifications.FindAsync(Owner, CancellationToken.None))!;
        stored.Status.ShouldBe(StoreVerificationStatus.Rejected);
        stored.DecisionReason.ShouldBe("Dokumen tidak terbaca.");
        stored.ReapplyAfter.ShouldBe(factory.Clock.UtcNow + TimeSpan.FromDays(30));
        factory.Audit.Entries.ShouldHaveSingleItem().Action.ShouldBe(AuditActions.StoreVerificationRejected);
    }

    [Fact]
    public async Task Revoking_takes_the_badge_away_from_an_approved_store_only()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateStaffClient();

        using var early = await client.PostAsJsonAsync($"/api/admin/store-verifications/{Owner}/revoke", new { reason = "Menjual barang palsu." });
        Code(await early.Content.ReadFromJsonAsync<JsonElement>()).ShouldBe("store_verification.wrong_state");

        (await client.PostAsync($"/api/admin/store-verifications/{Owner}/approve", content: null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        using var response = await client.PostAsJsonAsync($"/api/admin/store-verifications/{Owner}/revoke", new { reason = "Menjual barang palsu." });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.StoreVerifications.FindAsync(Owner, CancellationToken.None))!.Status.ShouldBe(StoreVerificationStatus.Revoked);
        factory.Audit.Entries.Select(e => e.Action).ShouldBe([AuditActions.StoreVerificationApproved, AuditActions.StoreVerificationRevoked]);
    }

    [Fact]
    public async Task A_decided_application_cannot_be_decided_again()
    {
        using var factory = new AdminApiFactory();
        Seed(factory, approved: true);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsync($"/api/admin/store-verifications/{Owner}/approve", content: null);

        Code(await response.Content.ReadFromJsonAsync<JsonElement>()).ShouldBe("store_verification.wrong_state");
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not-there")]
    [InlineData("..%2F..%2Fetc")]
    public async Task An_unknown_or_malformed_id_is_a_404(string userId)
    {
        using var factory = new AdminApiFactory();
        using var client = factory.CreateStaffClient();

        (await client.GetAsync($"/api/admin/store-verifications/{userId}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/admin/store-verifications/{userId}/approve", content: null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Every_route_needs_a_staff_sign_in()
    {
        using var factory = new AdminApiFactory();
        Seed(factory);
        using var client = factory.CreateWebTierClient();

        (await client.GetAsync("/api/admin/store-verifications")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.GetAsync($"/api/admin/store-verifications/{Owner}")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsync($"/api/admin/store-verifications/{Owner}/documents/0/link", content: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsync($"/api/admin/store-verifications/{Owner}/approve", content: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
