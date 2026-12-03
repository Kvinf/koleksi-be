using System.Net;
using System.Net.Http.Json;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Users;
using Koleksi.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>
/// The selling gate end to end: publishing needs a staff-verified identity and a bank account the bank itself says belongs
/// to the person on that identity. Its own class so the feature switch it turns on is not seen by other tests.
/// </summary>
public sealed class SellerVerificationEndpointTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    private static string NewUserId() => Guid.NewGuid().ToString();

    private static object Listing(string userId, bool publish) => new
    {
        categoryId = TestData.CardsCategoryId,
        title = "PSA 10 Charizard Base Set Holo 1999",
        priceRupiah = 2_500_000,
        format = "FixedPrice",
        condition = "PSA 10",
        city = "Bandung",
        description = "Kondisi mulus, kartu asli.",
        photos = new[] { new { storageKey = TestData.PhotoKey(userId, "gate-photo"), width = 1200, height = 1200 } },
        publish,
    };

    private async Task SeedAsync(string userId, bool approved, string? account = null)
    {
        var clock = factory.Services.GetRequiredService<IClock>();
        var profile = UserProfile.CreateEmpty(userId, clock);
        profile.SubmitIdVerification($"identity/{userId}/ktp.jpg", "Budi Santoso", clock);
        if (approved)
        {
            profile.ApproveIdVerification(clock);
        }

        if (account is not null)
        {
            profile.SetBankAccount(BankAccount.ForBank("014", account, "Budi Santoso"), clock);
        }

        await factory.Profiles.AddAsync(profile, CancellationToken.None);
    }

    private static async Task<string> PublishRefusalAsync(HttpClient client, string userId)
    {
        using var response = await client.PostAsJsonAsync("/api/listings", Listing(userId, publish: true));
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        return (await response.ReadJsonAsync()).GetProperty("code").GetString()!;
    }

    [Fact]
    public async Task While_the_gate_is_off_anyone_can_still_publish()
    {
        var userId = NewUserId();
        using var client = factory.CreateClientAs(userId, "gate.off");

        using var response = await client.PostAsJsonAsync("/api/listings", Listing(userId, publish: true));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_the_gate_on_each_unfinished_step_refuses_a_publish_but_not_a_draft()
    {
        var features = factory.Services.GetRequiredService<FeaturesOptions>();
        features.SellerVerificationRequired = true;
        try
        {
            var none = NewUserId();
            using var noneClient = factory.CreateClientAs(none, "gate.none");
            (await PublishRefusalAsync(noneClient, none)).ShouldBe("seller.id_required");

            var pending = NewUserId();
            await SeedAsync(pending, approved: false);
            using var pendingClient = factory.CreateClientAs(pending, "gate.pending");
            (await PublishRefusalAsync(pendingClient, pending)).ShouldBe("seller.id_pending");

            var noBank = NewUserId();
            await SeedAsync(noBank, approved: true);
            using var noBankClient = factory.CreateClientAs(noBank, "gate.nobank");
            (await PublishRefusalAsync(noBankClient, noBank)).ShouldBe("seller.bank_required");

            var unchecked_ = NewUserId();
            await SeedAsync(unchecked_, approved: true, account: "5550001111");
            using var uncheckedClient = factory.CreateClientAs(unchecked_, "gate.unchecked");
            (await PublishRefusalAsync(uncheckedClient, unchecked_)).ShouldBe("seller.bank_unchecked");

            // A draft is private, so it is never refused by the gate.
            using var draft = await noneClient.PostAsJsonAsync("/api/listings", Listing(none, publish: false));
            draft.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            features.SellerVerificationRequired = false;
        }
    }

    [Fact]
    public async Task Saving_a_bank_account_asks_the_bank_and_a_matching_name_opens_selling()
    {
        var features = factory.Services.GetRequiredService<FeaturesOptions>();
        features.SellerVerificationRequired = true;
        try
        {
            var userId = NewUserId();
            await SeedAsync(userId, approved: true);
            factory.BankNames.Holder("5550002222", "BUDI SANTOSO");
            using var client = factory.CreateClientAs(userId, "gate.match");

            using var save = await client.PostAsJsonAsync(
                "/api/profile/bank-account", new { bankCode = "014", accountNumber = "5550002222", accountHolderName = "Budi Santoso" });

            save.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await save.ReadJsonAsync();
            body.GetProperty("canSell").GetBoolean().ShouldBeTrue();
            body.TryGetProperty("sellingBlocker", out var blocker).ShouldBeFalse(blocker.ToString());

            using var publish = await client.PostAsJsonAsync("/api/listings", Listing(userId, publish: true));
            publish.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            features.SellerVerificationRequired = false;
        }
    }

    [Fact]
    public async Task An_account_the_bank_says_is_someone_elses_is_saved_but_does_not_open_selling()
    {
        var features = factory.Services.GetRequiredService<FeaturesOptions>();
        features.SellerVerificationRequired = true;
        try
        {
            var userId = NewUserId();
            await SeedAsync(userId, approved: true);

            // The seller types the right name; the bank holds the account under another.
            factory.BankNames.Holder("5550003333", "SITI AMINAH");
            using var client = factory.CreateClientAs(userId, "gate.mismatch");

            using var save = await client.PostAsJsonAsync(
                "/api/profile/bank-account", new { bankCode = "014", accountNumber = "5550003333", accountHolderName = "Budi Santoso" });

            save.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await save.ReadJsonAsync();
            body.GetProperty("canSell").GetBoolean().ShouldBeFalse();
            body.GetProperty("sellingBlocker").GetString().ShouldBe("seller.name_mismatch");

            // The bank's name is never sent back, only that it did not match.
            (await save.ReadTextAsync()).ShouldNotContain("SITI");

            (await PublishRefusalAsync(client, userId)).ShouldBe("seller.name_mismatch");
        }
        finally
        {
            features.SellerVerificationRequired = false;
        }
    }

    [Fact]
    public async Task A_bank_that_cannot_be_reached_keeps_the_saved_account_and_says_to_try_again()
    {
        var features = factory.Services.GetRequiredService<FeaturesOptions>();
        features.SellerVerificationRequired = true;
        factory.BankNames.Down = true;
        try
        {
            var userId = NewUserId();
            await SeedAsync(userId, approved: true);
            using var client = factory.CreateClientAs(userId, "gate.down");

            using var save = await client.PostAsJsonAsync(
                "/api/profile/bank-account", new { bankCode = "014", accountNumber = "5550004444", accountHolderName = "Budi Santoso" });

            save.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await save.ReadJsonAsync();
            body.GetProperty("bankCheck").GetString().ShouldBe("seller.bank_check_unavailable");
            body.GetProperty("bankAccount").GetProperty("payoutReady").GetBoolean().ShouldBeTrue();
            body.GetProperty("canSell").GetBoolean().ShouldBeFalse();
        }
        finally
        {
            factory.BankNames.Down = false;
            features.SellerVerificationRequired = false;
        }
    }

    [Fact]
    public async Task An_account_the_bank_does_not_know_is_reported_as_such()
    {
        var features = factory.Services.GetRequiredService<FeaturesOptions>();
        features.SellerVerificationRequired = true;
        try
        {
            var userId = NewUserId();
            await SeedAsync(userId, approved: true);
            using var client = factory.CreateClientAs(userId, "gate.unknown");

            using var save = await client.PostAsJsonAsync(
                "/api/profile/bank-account", new { bankCode = "014", accountNumber = "5550005555", accountHolderName = "Budi Santoso" });

            (await save.ReadJsonAsync()).GetProperty("bankCheck").GetString().ShouldBe("seller.bank_account_not_found");
        }
        finally
        {
            features.SellerVerificationRequired = false;
        }
    }

    [Fact]
    public async Task The_profile_read_says_whether_the_gate_is_on_so_the_page_knows_to_show_the_steps()
    {
        var features = factory.Services.GetRequiredService<FeaturesOptions>();
        var userId = NewUserId();
        using var client = factory.CreateClientAs(userId, "gate.flag");

        (await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/profile"))
            .GetProperty("sellerVerificationRequired").GetBoolean().ShouldBeFalse();

        features.SellerVerificationRequired = true;
        try
        {
            (await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/profile"))
                .GetProperty("sellerVerificationRequired").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            features.SellerVerificationRequired = false;
        }
    }

    [Fact]
    public async Task With_the_gate_off_saving_a_bank_account_does_not_call_the_bank()
    {
        var userId = NewUserId();
        using var client = factory.CreateClientAs(userId, "gate.nocall");
        var before = factory.BankNames.Calls;

        using var save = await client.PostAsJsonAsync(
            "/api/profile/bank-account", new { bankCode = "014", accountNumber = "5550006666", accountHolderName = "Budi Santoso" });

        save.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.BankNames.Calls.ShouldBe(before);
    }
}
