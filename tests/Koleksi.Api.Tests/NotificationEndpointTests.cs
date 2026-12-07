using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koleksi.Domain.Catalog;
using Koleksi.Domain.Common;
using Koleksi.Domain.Messaging;
using Koleksi.Domain.Notifications;
using Koleksi.Domain.Offers;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>The notification history (the bell), end to end: written where events happen, read and marked by its owner only.</summary>
public sealed class NotificationEndpointTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    // A fresh buyer per test: the seller is shared across the fixture, so seller-side assertions
    // look only at rows about this test's own conversation or offer.
    private readonly string _buyerId = Guid.NewGuid().ToString();
    private readonly string _buyerName = "buyer." + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task A_message_puts_a_chat_row_in_the_recipients_history_and_not_the_senders()
    {
        var listing = SeedListing();
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);

        var conversationId = await StartAsync(buyer, listing, "Masih ada kak?");

        using var seller = SellerClient();
        var row = (await ListAsync(seller)).Single(item => item.GetProperty("subjectId").GetString() == conversationId);
        row.GetProperty("kind").GetString().ShouldBe("Chat");
        row.GetProperty("preview").GetString().ShouldBe("Masih ada kak?");
        row.GetProperty("title").GetString().ShouldBe(listing.Title);
        row.GetProperty("href").GetString().ShouldBe($"/pesan/{conversationId}");
        row.GetProperty("count").GetInt32().ShouldBe(1);
        row.GetProperty("read").GetBoolean().ShouldBeFalse();

        (await ListAsync(buyer)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_burst_of_messages_is_one_row_until_it_is_read_then_the_next_message_starts_a_new_row()
    {
        var listing = SeedListing();
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        var conversationId = await StartAsync(buyer, listing, "Halo");
        await StartAsync(buyer, listing, "Ada kak?");

        var rows = factory.Notifications.For(TestData.SellerId).Where(row => row.SubjectId == conversationId).ToList();
        rows.Count.ShouldBe(1);
        rows[0].Count.ShouldBe(2);
        rows[0].Preview.ShouldBe("Ada kak?");

        using var seller = SellerClient();
        using var marked = await seller.PostAsJsonAsync("/api/notifications/read", new { ids = new[] { rows[0].Id } });
        marked.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Ids order by their millisecond; two made on the frozen clock sort at random, so let time pass as it would.
        factory.Clock.Advance(TimeSpan.FromSeconds(1));
        await StartAsync(buyer, listing, "Kak?");

        var after = factory.Notifications.For(TestData.SellerId).Where(row => row.SubjectId == conversationId).ToList();
        after.Count.ShouldBe(2, "the read row stays as history and the new message is its own row");
        after[0].IsRead.ShouldBeFalse();
        after[0].Preview.ShouldBe("Kak?");
        after[1].IsRead.ShouldBeTrue();
    }

    [Fact]
    public async Task A_new_offer_is_news_to_the_seller_and_a_counter_is_news_to_the_buyer()
    {
        var listing = TestData.ActiveListing(price: Money.FromRupiah(3_000_000), format: ListingFormat.AcceptOffers);
        factory.Listings.Seed(listing);
        var offer = Offer.Create(
            listing.Id, _buyerId, listing.SellerId, Money.FromRupiah(2_000_000), listing.Price,
            null, autoDeclineBelowPercent: null, factory.Clock, _buyerName, TestData.SellerUsername);
        factory.Offers.Seed(offer);

        using var seller = SellerClient();
        using var countered = await seller.PostAsJsonAsync($"/api/offers/{offer.Id}/counter", new { counterAmountRupiah = 2_500_000 });
        countered.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        var row = (await ListAsync(buyer)).Single(item => item.GetProperty("subjectId").GetString() == offer.Id);
        row.GetProperty("kind").GetString().ShouldBe("Offer");
        row.GetProperty("offerStatus").GetString().ShouldBe("Countered");
        row.GetProperty("role").GetString().ShouldBe("Buyer");
        row.GetProperty("counterAmountRupiah").GetInt64().ShouldBe(2_500_000);
        row.GetProperty("title").GetString().ShouldBe(listing.Title);
        row.GetProperty("actor").GetString().ShouldBe(TestData.SellerUsername);

        // The seller made the move, so it is not news to them.
        factory.Notifications.For(TestData.SellerId).ShouldNotContain(item => item.SubjectId == offer.Id);
    }

    [Fact]
    public async Task Marking_all_read_clears_the_unread_count()
    {
        var listing = SeedListing();
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        await StartAsync(buyer, listing, "Halo");

        // The buyer gets a reply, so the buyer's own history has an unread row.
        using var seller = SellerClient();
        using var reply = await seller.PostAsJsonAsync(
            $"/api/conversations/{Conversation.IdFor(listing.Id, _buyerId)}/messages", new { body = "Masih kak" });
        reply.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await UnreadAsync(buyer)).ShouldBe(1);

        using var marked = await buyer.PostAsJsonAsync("/api/notifications/read", new { all = true });

        marked.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await UnreadAsync(buyer)).ShouldBe(0);
        (await ListAsync(buyer)).Count.ShouldBe(1, "marking read keeps the row");
    }

    [Fact]
    public async Task Naming_someone_elses_notification_marks_nothing()
    {
        var listing = SeedListing();
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        var conversationId = await StartAsync(buyer, listing, "Halo");
        var sellersRow = factory.Notifications.For(TestData.SellerId).First(row => row.SubjectId == conversationId);

        using var marked = await buyer.PostAsJsonAsync("/api/notifications/read", new { ids = new[] { sellersRow.Id } });

        marked.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        factory.Notifications.For(TestData.SellerId).First(row => row.Id == sellersRow.Id).IsRead.ShouldBeFalse();
    }

    [Fact]
    public async Task Too_many_ids_at_once_are_refused()
    {
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        var ids = Enumerable.Range(0, NotificationRules.MaxMarkedAtOnce + 1).Select(_ => EntityId.New()).ToArray();

        using var response = await buyer.PostAsJsonAsync("/api/notifications/read", new { ids });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("notifications.too_many");
    }

    [Fact]
    public async Task The_history_is_never_cached_and_needs_a_session()
    {
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        using var response = await buyer.GetAsync("/api/notifications");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.CacheControl.Private.ShouldBeTrue();

        using var anonymous = factory.CreateClientFrom("203.0.113.78");
        using var refused = await anonymous.GetAsync("/api/notifications");
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_failing_history_store_never_fails_the_message()
    {
        var listing = SeedListing();
        using var buyer = factory.CreateClientAs(_buyerId, _buyerName);
        factory.Notifications.FailWith = new InvalidOperationException("store down");
        try
        {
            using var started = await buyer.PostAsJsonAsync("/api/conversations", new { listingId = listing.Id, body = "Halo" });
            started.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        finally
        {
            factory.Notifications.FailWith = null;
        }
    }

    private HttpClient SellerClient() => factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

    private Listing SeedListing()
    {
        var listing = TestData.ActiveListing();
        factory.Listings.Seed(listing);
        factory.Listings.SellerUsernames[listing.Id] = TestData.SellerUsername;
        return listing;
    }

    private static async Task<string> StartAsync(HttpClient buyer, Listing listing, string body)
    {
        using var response = await buyer.PostAsJsonAsync("/api/conversations", new { listingId = listing.Id, body });
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.ReadJsonAsync()).GetProperty("conversationId").GetString()!;
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/notifications");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.ReadJsonAsync()).GetProperty("items").EnumerateArray().ToList();
    }

    private static async Task<int> UnreadAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/notifications");
        return (await response.ReadJsonAsync()).GetProperty("unreadCount").GetInt32();
    }
}
