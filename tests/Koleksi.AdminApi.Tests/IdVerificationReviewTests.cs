using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.AdminApi.Tests;

/// <summary>Staff review of identity submissions: the queue, the private photo, and the two decisions with their audit entries.</summary>
public sealed class IdVerificationReviewTests
{
    private const string Seller = "seller-sub";

    private static async Task<UserProfile> SeedAsync(AdminApiFactory factory, string userId = Seller, bool approved = false)
    {
        var profile = UserProfile.CreateEmpty(userId, factory.Clock);
        profile.SubmitIdVerification($"identity/{userId}/ktp.jpg", "Budi Santoso", factory.Clock);
        if (approved)
        {
            profile.ApproveIdVerification(factory.Clock);
        }

        await factory.AccountProfiles.AddAsync(profile, CancellationToken.None);
        return profile;
    }

    private static string Code(JsonElement body) => body.GetProperty("code").GetString()!;

    private static async Task<JsonElement> RowAsync(HttpClient client, string userId = Seller)
    {
        var rows = await client.GetFromJsonAsync<JsonElement>("/api/admin/id-checks");
        return rows.EnumerateArray().Single(r => r.GetProperty("user").GetProperty("userId").GetString() == userId);
    }

    private static Task<HttpResponseMessage> DecideAsync(HttpClient client, object body, string userId = Seller) =>
        client.PostAsJsonAsync($"/api/admin/id-checks/{userId}/decision", body);

    [Fact]
    public async Task The_queue_lists_only_submissions_that_wait()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory);
        await SeedAsync(factory, "done-sub", approved: true);
        using var client = factory.CreateStaffClient();

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/admin/id-checks?status=Pending");

        rows.GetArrayLength().ShouldBe(1);
        rows[0].GetProperty("user").GetProperty("userId").GetString().ShouldBe(Seller);
        rows[0].GetProperty("nameOnId").GetString().ShouldBe("Budi Santoso");
        rows[0].GetProperty("documentType").GetString().ShouldBe("KTP");
        rows[0].GetProperty("status").GetString().ShouldBe("Pending");
    }

    [Fact]
    public async Task The_decided_tab_is_empty_because_decisions_live_in_the_audit_log()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory, approved: true);
        using var client = factory.CreateStaffClient();

        (await client.GetFromJsonAsync<JsonElement>("/api/admin/id-checks?status=decided")).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task A_row_never_shows_the_photo_key_or_the_account_number_and_listing_is_not_audited()
    {
        using var factory = new AdminApiFactory();
        var profile = await SeedAsync(factory);
        var version = profile.Version;
        profile.SetBankAccount(BankAccount.ForBank("014", "5550001234", "Budi Santoso"), factory.Clock);
        await factory.AccountProfiles.UpdateAsync(profile, version, CancellationToken.None);
        using var client = factory.CreateStaffClient();

        var text = await client.GetStringAsync("/api/admin/id-checks");

        text.ShouldContain("Budi Santoso");
        text.ShouldNotContain("identity/");
        text.ShouldNotContain("5550001234");
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_row_tells_staff_what_the_bank_said_about_the_account()
    {
        using var factory = new AdminApiFactory();
        var profile = await SeedAsync(factory);
        var version = profile.Version;
        profile.SetBankAccount(BankAccount.ForBank("014", "5550001234", "Budi Santoso"), factory.Clock);
        profile.RecordBankNameCheck("BUDI SANTOSO", factory.Clock);
        await factory.AccountProfiles.UpdateAsync(profile, version, CancellationToken.None);
        using var client = factory.CreateStaffClient();

        var row = await RowAsync(client);

        row.GetProperty("bankRegisteredName").GetString().ShouldBe("BUDI SANTOSO");
        row.GetProperty("bankNameMatches").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task A_bank_name_that_differs_from_the_card_is_flagged_not_hidden()
    {
        using var factory = new AdminApiFactory();
        var profile = await SeedAsync(factory);
        var version = profile.Version;
        profile.SetBankAccount(BankAccount.ForBank("014", "5550001234", "Budi Santoso"), factory.Clock);
        profile.RecordBankNameCheck("SITI AMINAH", factory.Clock);
        await factory.AccountProfiles.UpdateAsync(profile, version, CancellationToken.None);
        using var client = factory.CreateStaffClient();

        var row = await RowAsync(client);

        row.GetProperty("bankRegisteredName").GetString().ShouldBe("SITI AMINAH");
        row.GetProperty("bankNameMatches").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Opening_the_photo_gives_a_short_link_and_writes_an_audit_entry()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsync($"/api/admin/id-checks/{Seller}/document", content: null);
        var link = await response.Content.ReadFromJsonAsync<JsonElement>();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        link.GetProperty("url").GetString()!.ShouldContain($"identity/{Seller}/ktp.jpg");
        link.GetProperty("url").GetString()!.ShouldContain("ttl=300");
        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.IdVerificationDocumentViewed);
        entry.TargetType.ShouldBe(AuditTargets.IdVerification);
        entry.TargetId.ShouldBe(Seller);
    }

    [Fact]
    public async Task Approving_verifies_the_seller_and_writes_one_audit_entry_without_the_name()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory);
        using var client = factory.CreateStaffClient();
        var version = (await RowAsync(client)).GetProperty("version").GetInt64();

        using var response = await DecideAsync(client, new { approve = true, version });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await factory.AccountProfiles.FindAsync(Seller, CancellationToken.None))!.IdVerificationStatus.ShouldBe(IdVerificationStatus.Verified);
        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.IdVerificationApproved);
        entry.Before.ShouldBe("Pending");
        entry.After.ShouldBe("Verified");
        entry.ActorId.ShouldBe(AdminApiFactory.StaffAlice);
        JsonSerializer.Serialize(entry).ShouldNotContain("Budi");

        // It has left the queue.
        (await client.GetFromJsonAsync<JsonElement>("/api/admin/id-checks")).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Rejecting_needs_a_reason_and_lets_the_seller_submit_again()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory);
        using var client = factory.CreateStaffClient();
        var version = (await RowAsync(client)).GetProperty("version").GetInt64();

        using var refused = await DecideAsync(client, new { approve = false, version, reason = "abc" });
        Code(await refused.Content.ReadFromJsonAsync<JsonElement>()).ShouldBe("id_verification.reason_invalid");
        (await factory.AccountProfiles.FindAsync(Seller, CancellationToken.None))!.IdVerificationStatus.ShouldBe(IdVerificationStatus.Pending);
        factory.Audit.Entries.ShouldBeEmpty();

        using var response = await DecideAsync(client, new { approve = false, version, reason = "Foto KTP buram, nama tidak terbaca." });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var stored = (await factory.AccountProfiles.FindAsync(Seller, CancellationToken.None))!;
        stored.IdVerificationStatus.ShouldBe(IdVerificationStatus.Rejected);
        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.IdVerificationRejected);
        entry.Reason.ShouldBe("Foto KTP buram, nama tidak terbaca.");

        stored.SubmitIdVerification($"identity/{Seller}/ktp2.jpg", "Budi Santoso", factory.Clock);
        stored.IdVerificationStatus.ShouldBe(IdVerificationStatus.Pending);
    }

    [Fact]
    public async Task A_decision_on_a_version_the_seller_has_since_replaced_is_refused()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory);
        using var client = factory.CreateStaffClient();
        var seen = (await RowAsync(client)).GetProperty("version").GetInt64();

        // The seller swaps the photo and the name after staff opened the submission.
        var profile = (await factory.AccountProfiles.FindAsync(Seller, CancellationToken.None))!;
        var stored = profile.Version;
        profile.SubmitIdVerification($"identity/{Seller}/other.jpg", "Siti Aminah", factory.Clock);
        await factory.AccountProfiles.UpdateAsync(profile, stored, CancellationToken.None);

        using var response = await DecideAsync(client, new { approve = true, version = seen });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        Code(await response.Content.ReadFromJsonAsync<JsonElement>()).ShouldBe("id_verification.changed");
        (await factory.AccountProfiles.FindAsync(Seller, CancellationToken.None))!.IdVerificationStatus.ShouldBe(IdVerificationStatus.Pending);
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_decided_submission_cannot_be_decided_again()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory, approved: true);
        using var client = factory.CreateStaffClient();

        using var response = await DecideAsync(client, new { approve = true, version = 1 });

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        Code(await response.Content.ReadFromJsonAsync<JsonElement>()).ShouldBe("id_verification.not_found");
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("not-there")]
    [InlineData("..%2F..%2Fetc")]
    public async Task An_unknown_or_malformed_id_is_a_404_and_is_not_audited(string userId)
    {
        using var factory = new AdminApiFactory();
        using var client = factory.CreateStaffClient();

        (await client.PostAsync($"/api/admin/id-checks/{userId}/document", content: null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await DecideAsync(client, new { approve = true, version = 1 }, userId)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Every_route_needs_a_staff_sign_in()
    {
        using var factory = new AdminApiFactory();
        await SeedAsync(factory);
        using var client = factory.CreateWebTierClient();

        (await client.GetAsync("/api/admin/id-checks")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.PostAsync($"/api/admin/id-checks/{Seller}/document", content: null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await DecideAsync(client, new { approve = true, version = 1 })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
