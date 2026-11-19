using System.Net;
using System.Net.Http.Json;
using Koleksi.Api.Tests.Fakes;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Stores;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>A seller's side of store verification: who may apply, what an application needs, and the public badge.</summary>
public sealed class StoreVerificationEndpointTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    private const string Note = "Toko kartu Pokemon sejak 2019, punya toko fisik di Bandung.";

    private static string NewUserId() => Guid.NewGuid().ToString();

    private static string DocKey(string userId, string name = "ktp.jpg") => $"storedocs/{MediaKeys.OwnerSegment(userId)}/{name}";

    /// <summary>A store whose account is <paramref name="ageDays"/> old and that has sold <paramref name="sales"/> items.</summary>
    private string SeedStore(int sales, int ageDays = 90)
    {
        var owner = NewUserId();
        var handle = "toko" + owner[..8];
        factory.PublicProfiles.Seed(PublicProfile.Create(owner, handle, factory.Clock.UtcNow.AddDays(-ageDays), factory.Clock));

        for (var i = 0; i < sales; i++)
        {
            var listing = TestData.ActiveListingBy(owner, $"Kartu Pokemon langka nomor {i}");
            listing.MarkSold(factory.Clock);
            factory.Listings.Seed(listing);
        }

        return owner;
    }

    private static object Body(string owner, string? note = Note, params string[] keys) =>
        new { note, documentKeys = keys.Length == 0 ? [DocKey(owner)] : keys };

    [Fact]
    public async Task Both_routes_need_a_signed_in_user()
    {
        using var anonymous = factory.CreateClient();

        (await anonymous.GetAsync("/api/profile/store-verification")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsJsonAsync("/api/profile/store-verification", new { })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_account_without_a_store_cannot_apply_and_is_told_why()
    {
        var user = NewUserId();
        using var client = factory.CreateClientAs(user, "tanpa.toko");

        var status = await (await client.GetAsync("/api/profile/store-verification")).ReadJsonAsync();
        status.GetProperty("status").GetString().ShouldBe("none");
        status.GetProperty("canApply").GetBoolean().ShouldBeFalse();
        status.GetProperty("eligibility").GetProperty("problem").GetString().ShouldBe("store_verification.no_store");

        using var response = await client.PostAsJsonAsync("/api/profile/store-verification", Body(user));
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.no_store");
    }

    [Fact]
    public async Task A_store_with_too_few_sales_is_shown_its_progress_and_refused()
    {
        var owner = SeedStore(sales: StoreVerificationRules.MinCompletedSales - 1);
        using var client = factory.CreateClientAs(owner, "toko.baru");

        var eligibility = (await (await client.GetAsync("/api/profile/store-verification")).ReadJsonAsync()).GetProperty("eligibility");
        eligibility.GetProperty("completedSales").GetInt32().ShouldBe(StoreVerificationRules.MinCompletedSales - 1);
        eligibility.GetProperty("requiredSales").GetInt32().ShouldBe(StoreVerificationRules.MinCompletedSales);

        using var response = await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner));
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.not_enough_sales");
        (await factory.StoreVerifications.FindAsync(owner, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task A_store_on_a_new_account_is_refused()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales, ageDays: 5);
        using var client = factory.CreateClientAs(owner, "akun.baru");

        using var response = await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner));

        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.account_too_new");
    }

    [Fact]
    public async Task An_eligible_store_applies_and_then_sees_its_application_waiting()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        using var client = factory.CreateClientAs(owner, "toko.layak");

        (await (await client.GetAsync("/api/profile/store-verification")).ReadJsonAsync()).GetProperty("canApply").GetBoolean().ShouldBeTrue();

        using var response = await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var status = await (await client.GetAsync("/api/profile/store-verification")).ReadJsonAsync();
        status.GetProperty("status").GetString().ShouldBe("pending");
        status.GetProperty("canApply").GetBoolean().ShouldBeFalse();
        (await factory.StoreVerifications.FindAsync(owner, CancellationToken.None))!.CompletedSalesAtApplication
            .ShouldBe(StoreVerificationRules.MinCompletedSales);
    }

    [Fact]
    public async Task Applying_twice_is_refused_while_the_first_is_waiting()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        using var client = factory.CreateClientAs(owner, "toko.dua.kali");
        (await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner))).StatusCode.ShouldBe(HttpStatusCode.OK);

        using var again = await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner));

        (await again.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.already_pending");
    }

    [Fact]
    public async Task Another_accounts_document_cannot_be_attached()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        using var client = factory.CreateClientAs(owner, "toko.curang");

        using var response = await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner, Note, DocKey(NewUserId())));

        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.document_not_uploaded");
        (await factory.StoreVerifications.FindAsync(owner, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task A_public_listing_photo_key_cannot_be_attached_as_a_document()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        using var client = factory.CreateClientAs(owner, "toko.salah.jenis");

        using var response = await client.PostAsJsonAsync(
            "/api/profile/store-verification", Body(owner, Note, $"listings/{MediaKeys.OwnerSegment(owner)}/photo.jpg"));

        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.document_not_uploaded");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task One_to_three_documents_are_required(int count)
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        using var client = factory.CreateClientAs(owner, "toko.dokumen");
        var keys = Enumerable.Range(0, count).Select(i => DocKey(owner, $"d{i}.jpg")).ToArray();

        using var response = await client.PostAsJsonAsync("/api/profile/store-verification", new { note = Note, documentKeys = keys });

        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.documents_invalid");
    }

    [Fact]
    public async Task A_rejected_store_sees_the_reason_and_waits_before_applying_again()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        using var client = factory.CreateClientAs(owner, "toko.ditolak");
        (await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var stored = (await factory.StoreVerifications.FindAsync(owner, CancellationToken.None))!;
        var version = stored.Version;
        stored.Reject("staff-name", "Dokumen tidak terbaca.", factory.Clock);
        await factory.StoreVerifications.DecideAsync(stored, version, Koleksi.Domain.Admin.AuditEntry.Create(
            factory.Clock, "s1", "staff-name", "store_verification.rejected", "store_verification", owner, "req"), CancellationToken.None);

        var status = await (await client.GetAsync("/api/profile/store-verification")).ReadJsonAsync();
        status.GetProperty("status").GetString().ShouldBe("rejected");
        status.GetProperty("reason").GetString().ShouldBe("Dokumen tidak terbaca.");
        status.GetProperty("canApply").GetBoolean().ShouldBeFalse();
        status.GetRawText().ShouldNotContain("staff-name");

        using var early = await client.PostAsJsonAsync("/api/profile/store-verification", Body(owner));
        (await early.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("store_verification.reapply_later");
    }

    [Fact]
    public async Task The_storefront_shows_the_badge_only_after_approval_and_never_shows_the_application()
    {
        var owner = SeedStore(StoreVerificationRules.MinCompletedSales);
        var handle = (await factory.PublicProfiles.FindByUserAsync(owner, CancellationToken.None))!.Handle;
        using var seller = factory.CreateClientAs(owner, "toko.lencana");
        using var anonymous = factory.CreateClient();

        (await anonymous.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/sellers/{handle}")).GetProperty("storeVerified").GetBoolean().ShouldBeFalse();

        (await seller.PostAsJsonAsync("/api/profile/store-verification", Body(owner))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var pending = await anonymous.GetStringAsync($"/api/sellers/{handle}");
        pending.ShouldContain("\"storeVerified\":false");

        var stored = (await factory.StoreVerifications.FindAsync(owner, CancellationToken.None))!;
        var version = stored.Version;
        stored.Approve("staff-name", factory.Clock);
        await factory.StoreVerifications.DecideAsync(stored, version, Koleksi.Domain.Admin.AuditEntry.Create(
            factory.Clock, "s1", "staff-name", "store_verification.approved", "store_verification", owner, "req"), CancellationToken.None);

        var approved = await anonymous.GetStringAsync($"/api/sellers/{handle}");
        approved.ShouldContain("\"storeVerified\":true");
        approved.ShouldNotContain("storedocs/");
        approved.ShouldNotContain("Toko kartu Pokemon");
    }
}
