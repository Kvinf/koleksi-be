using System.Net;
using System.Net.Http.Json;
using Koleksi.Api.Tests.Fakes;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>The parcel's history and its printable label: who may read them, and what a booking without either looks like.</summary>
public sealed class ShipmentTrackingTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    private static int counter;

    private async Task<Order> SeedShippedOrderAsync(bool booked)
    {
        factory.Booker.IsConfigured = true;
        factory.Booker.FailWith = null;
        factory.Booker.TrackingFailsWith = null;
        factory.Booker.Tracking = null;
        factory.Booker.LabelUrl = null;
        factory.Booker.Waybill = $"TR{Interlocked.Increment(ref counter):D10}";

        if (await factory.Profiles.FindAsync(TestData.SellerId, CancellationToken.None) is null)
        {
            var profile = UserProfile.CreateEmpty(TestData.SellerId, factory.Clock);
            profile.UpdateDetails(
                "Penjual Uji",
                [new Address("alamat-1", "Gudang", "Penjual Uji", "081111111111", "Jl. Braga 5", "Bandung", "Jawa Barat", "40111", true)],
                factory.Clock);
            await factory.Profiles.AddAsync(profile, CancellationToken.None);
        }

        var listing = TestData.ActiveListing(price: Money.FromRupiah(3_000_000));
        factory.Listings.Seed(listing);
        var order = Order.Create(
            TestData.BidderId, listing.SellerId,
            [new OrderLine(listing.Id, listing.Title, null, listing.Price, Quantity: 1)],
            new ShippingAddress("Rangga Wijaya", "081234567890", "Jl. Merdeka No. 1", "Bandung", "Jawa Barat", "40111"),
            new CourierSelection("jne", "JNE REG", Money.FromRupiah(15_000), 3),
            factory.Clock);
        order.ConfirmPayment(order.GrandTotal, factory.Clock);
        factory.Orders.Seed(order);

        var n = Interlocked.Increment(ref counter);
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);
        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", booked
            ? new Dictionary<string, object?>
            {
                ["weightGrams"] = 1000,
                ["packedParcelPhotoKey"] = TestData.MediaKey(MediaPurpose.ShippingProof, TestData.SellerId, $"tr-packed-{n}"),
                ["shippedOn"] = "2026-01-05",
            }
            : new Dictionary<string, object?>
            {
                ["trackingNumber"] = $"TYPED{n:D8}",
                ["packedParcelPhotoKey"] = TestData.MediaKey(MediaPurpose.ShippingProof, TestData.SellerId, $"tr-packed-{n}"),
                ["trackingLabelPhotoKey"] = TestData.MediaKey(MediaPurpose.ShippingProof, TestData.SellerId, $"tr-label-{n}"),
                ["shippedOn"] = "2026-01-05",
            });
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return order;
    }

    [Fact]
    public async Task A_booked_shipment_remembers_the_booking_and_the_order_page_says_it_can_show_history()
    {
        var order = await SeedShippedOrderAsync(booked: true);

        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.Shipment!.ProviderOrderId.ShouldBe($"bk-{order.OrderNumber}");

        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);
        var detail = await (await seller.GetAsync($"/api/orders/{order.Id}")).ReadJsonAsync();
        detail.GetProperty("order").GetProperty("trackable").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Both_parties_can_read_the_history_oldest_first_and_a_stranger_cannot()
    {
        var order = await SeedShippedOrderAsync(booked: true);
        var at = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        factory.Booker.Tracking = new ShipmentTracking(
            "in_transit", "https://courier.example/track/1",
            [new ShipmentTrackingEvent("picked", "Paket diambil", at), new ShipmentTrackingEvent("in_transit", "Dalam perjalanan", at.AddHours(5))]);

        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);
        using var stranger = factory.CreateClientAs(TestData.RivalId, TestData.RivalUsername);

        foreach (var party in new[] { buyer, seller })
        {
            using var response = await party.GetAsync($"/api/orders/{order.Id}/tracking");
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var body = await response.ReadJsonAsync();
            body.GetProperty("available").GetBoolean().ShouldBeTrue();
            body.GetProperty("status").GetString().ShouldBe("in_transit");
            body.GetProperty("link").GetString().ShouldBe("https://courier.example/track/1");
            var history = body.GetProperty("history");
            history.GetArrayLength().ShouldBe(2);
            history[0].GetProperty("note").GetString().ShouldBe("Paket diambil");
        }

        using var denied = await stranger.GetAsync($"/api/orders/{order.Id}/tracking");
        denied.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_typed_waybill_has_no_history_and_a_down_booking_service_does_not_break_the_page()
    {
        var typed = await SeedShippedOrderAsync(booked: false);
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        var none = await (await seller.GetAsync($"/api/orders/{typed.Id}/tracking")).ReadJsonAsync();
        none.GetProperty("available").GetBoolean().ShouldBeFalse();

        var booked = await SeedShippedOrderAsync(booked: true);
        factory.Booker.TrackingFailsWith = new ShipmentBookingException("shipment.booking_unavailable", "down");
        using var outage = await seller.GetAsync($"/api/orders/{booked.Id}/tracking");
        outage.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Only_the_seller_gets_the_label_link_and_none_is_fine()
    {
        var order = await SeedShippedOrderAsync(booked: true);
        factory.Booker.LabelUrl = "https://labels.example/order.pdf";

        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);

        var label = await (await seller.GetAsync($"/api/orders/{order.Id}/label")).ReadJsonAsync();
        label.GetProperty("url").GetString().ShouldBe("https://labels.example/order.pdf");

        using var byBuyer = await buyer.GetAsync($"/api/orders/{order.Id}/label");
        byBuyer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        factory.Booker.LabelUrl = null;
        var none = await (await seller.GetAsync($"/api/orders/{order.Id}/label")).ReadJsonAsync();
        // A null is left out of the JSON by the API's serializer: absent and null both mean "no PDF".
        (none.TryGetProperty("url", out var absent) ? absent.ValueKind : System.Text.Json.JsonValueKind.Null)
            .ShouldBe(System.Text.Json.JsonValueKind.Null);
    }
}
