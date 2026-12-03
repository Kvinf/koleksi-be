using System.Net;
using System.Net.Http.Json;
using Koleksi.Api.Tests.Fakes;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Catalog;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>
/// The seller asks us to book the courier instead of typing a waybill: what is sent, what is refused before any
/// booking is made, and that a typed waybill still works.
/// </summary>
public sealed class ShipmentBookingTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    private static int counter;

    private Order SeedPaidOrder(string courierCode = "jne")
    {
        var listing = TestData.ActiveListing(price: Money.FromRupiah(3_000_000));
        factory.Listings.Seed(listing);

        var order = Order.Create(
            TestData.BidderId, listing.SellerId,
            [new OrderLine(listing.Id, listing.Title, null, listing.Price, Quantity: 1)],
            new ShippingAddress("Rangga Wijaya", "081234567890", "Jl. Merdeka No. 1", "Bandung", "Jawa Barat", "40111"),
            new CourierSelection(courierCode, "Test courier", Money.FromRupiah(15_000), 3),
            factory.Clock);
        order.ConfirmPayment(order.GrandTotal, factory.Clock);
        factory.Orders.Seed(order);
        return order;
    }

    private async Task SeedSellerAddressAsync()
    {
        if (await factory.Profiles.FindAsync(TestData.SellerId, CancellationToken.None) is not null)
        {
            return;
        }

        var profile = UserProfile.CreateEmpty(TestData.SellerId, factory.Clock);
        profile.UpdateDetails(
            "Penjual Uji",
            [
                new Address("alamat-1", "Gudang", "Penjual Uji", "081111111111", "Jl. Braga 5", "Bandung", "Jawa Barat", "40111", true),
                new Address("alamat-2", "Toko", "Penjual Uji", "082222222222", "Jl. Dago 9", "Bandung", "Jawa Barat", "40135", false),
            ],
            factory.Clock);
        await factory.Profiles.AddAsync(profile, CancellationToken.None);
    }

    private static object Body(string? trackingNumber = null, int? weightGrams = null)
    {
        var n = Interlocked.Increment(ref counter);
        return new
        {
            trackingNumber,
            weightGrams,
            packedParcelPhotoKey = TestData.MediaKey(MediaPurpose.ShippingProof, TestData.SellerId, $"book-packed-{n}"),
            trackingLabelPhotoKey = TestData.MediaKey(MediaPurpose.ShippingProof, TestData.SellerId, $"book-label-{n}"),
            shippedOn = "2026-01-05",
        };
    }

    private void Reset(bool configured)
    {
        factory.Booker.IsConfigured = configured;
        factory.Booker.FailWith = null;
        factory.Booker.Unsupported.Clear();
        factory.Booker.Requests.Clear();
        factory.Booker.Waybill = $"BK{Interlocked.Increment(ref counter):D10}";
    }

    [Fact]
    public async Task With_no_waybill_the_courier_is_booked_and_its_waybill_is_the_shipment()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(weightGrams: 1500));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var saved = (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!;
        saved.EscrowState.ShouldBe(EscrowState.Shipped);
        saved.Shipment!.TrackingNumber.ShouldBe(factory.Booker.Waybill);

        var request = factory.Booker.Requests.ShouldHaveSingleItem();
        request.Reference.ShouldBe(order.OrderNumber);
        request.CourierCode.ShouldBe("jne");
        request.WeightGrams.ShouldBe(1500);
        request.ItemValueRupiah.ShouldBe(3_000_000);
        request.Origin.PostalCode.ShouldBe("40111");
        request.Origin.ContactName.ShouldBe("Penjual Uji");
        request.Destination.ContactName.ShouldBe("Rangga Wijaya");
        request.Destination.Address.ShouldContain("Jl. Merdeka No. 1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(50_001)]
    public async Task A_missing_or_impossible_weight_is_refused_before_anything_is_booked(int? weight)
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(weightGrams: weight));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("shipment.weight_invalid");
        factory.Booker.Requests.ShouldBeEmpty();
        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.EscrowState.ShouldBe(EscrowState.Paid);
    }

    [Fact]
    public async Task A_courier_that_cannot_be_booked_is_refused_and_the_seller_can_still_type_a_waybill()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        factory.Booker.Unsupported.Add("gosend");
        var order = SeedPaidOrder("gosend");
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var refused = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(weightGrams: 1000));
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refused.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("shipment.courier_unsupported");
        factory.Booker.Requests.ShouldBeEmpty();

        using var typed = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(trackingNumber: "GOSEND-12345678"));
        typed.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Booker.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_seller_with_no_saved_address_is_told_so_before_anything_is_booked()
    {
        Reset(configured: true);
        var sellerId = Guid.NewGuid().ToString();
        var listing = TestData.ActiveListingBy(sellerId, "Kartu uji tanpa alamat", Money.FromRupiah(1_000_000));
        factory.Listings.Seed(listing);
        var order = Order.Create(
            TestData.BidderId, sellerId,
            [new OrderLine(listing.Id, listing.Title, null, listing.Price, Quantity: 1)],
            new ShippingAddress("Rangga Wijaya", "081234567890", "Jl. Merdeka No. 1", "Bandung", "Jawa Barat", "40111"),
            new CourierSelection("jne", "JNE REG", Money.FromRupiah(15_000), 3),
            factory.Clock);
        order.ConfirmPayment(order.GrandTotal, factory.Clock);
        factory.Orders.Seed(order);

        using var seller = factory.CreateClientAs(sellerId, "penjual.tanpa.alamat");
        var n = Interlocked.Increment(ref counter);
        using var response = await seller.PostAsJsonAsync(
            $"/api/orders/{order.Id}/shipment",
            new
            {
                weightGrams = 1000,
                packedParcelPhotoKey = TestData.MediaKey(MediaPurpose.ShippingProof, sellerId, $"na-packed-{n}"),
                trackingLabelPhotoKey = TestData.MediaKey(MediaPurpose.ShippingProof, sellerId, $"na-label-{n}"),
                shippedOn = "2026-01-05",
            });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("shipment.origin_address_missing");
        factory.Booker.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task When_the_booking_service_refuses_nothing_is_shipped_and_the_code_reaches_the_seller()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        factory.Booker.FailWith = new ShipmentBookingException("shipment.address_invalid", "postal code unknown");
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(weightGrams: 1000));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("shipment.address_invalid");
        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.EscrowState.ShouldBe(EscrowState.Paid);
    }

    [Fact]
    public async Task A_typed_waybill_is_used_as_given_and_nothing_is_booked()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(trackingNumber: "JNE-TYPED-0001"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Booker.Requests.ShouldBeEmpty();
        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.Shipment!.TrackingNumber.ShouldBe("JNE-TYPED-0001");
    }

    /// <summary>A booking request: no waybill, no label photo (it does not exist yet), optionally a pickup choice.</summary>
    private static Dictionary<string, object?> BookingBody(object? pickup = null, string? pickupAddressId = null)
    {
        var n = Interlocked.Increment(ref counter);
        return new Dictionary<string, object?>
        {
            ["weightGrams"] = 1200,
            ["packedParcelPhotoKey"] = TestData.MediaKey(MediaPurpose.ShippingProof, TestData.SellerId, $"pk-packed-{n}"),
            ["shippedOn"] = "2026-01-05",
            ["pickupAddressId"] = pickupAddressId,
            ["pickup"] = pickup,
        };
    }

    [Fact]
    public async Task A_booked_shipment_needs_only_the_packed_parcel_photo_and_stores_no_label_photo()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", BookingBody());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var shipment = (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.Shipment!;
        shipment.TrackingNumber.ShouldBe(factory.Booker.Waybill);
        shipment.TrackingLabelPhotoKey.ShouldBeNull();
        shipment.PackedParcelPhotoKey.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_typed_waybill_still_needs_both_proof_photos()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);
        var body = BookingBody();
        body["trackingNumber"] = "JNE-TYPED-0002";

        using var response = await seller.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", body);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("shipment.proof_required");
        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.EscrowState.ShouldBe(EscrowState.Paid);
    }

    [Fact]
    public async Task The_seller_can_pick_one_of_their_saved_addresses_as_the_pickup()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync(
            $"/api/orders/{order.Id}/shipment", BookingBody(pickupAddressId: "alamat-2"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var origin = factory.Booker.Requests.ShouldHaveSingleItem().Origin;
        origin.PostalCode.ShouldBe("40135");
        origin.Address.ShouldContain("Jl. Dago 9");
    }

    [Fact]
    public async Task The_seller_can_type_a_new_pickup_address_for_this_shipment()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsJsonAsync(
            $"/api/orders/{order.Id}/shipment",
            BookingBody(pickup: new
            {
                contactName = "Pak Budi",
                phone = "083333333333",
                line = "Jl. Asia Afrika 1",
                city = "Bandung",
                province = "Jawa Barat",
                postalCode = "40261",
            }));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var origin = factory.Booker.Requests.ShouldHaveSingleItem().Origin;
        origin.ContactName.ShouldBe("Pak Budi");
        origin.PostalCode.ShouldBe("40261");
        origin.Address.ShouldContain("Jl. Asia Afrika 1");
    }

    [Fact]
    public async Task A_pickup_address_that_is_not_the_sellers_or_is_malformed_is_refused_before_anything_is_booked()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var unknown = await seller.PostAsJsonAsync(
            $"/api/orders/{order.Id}/shipment", BookingBody(pickupAddressId: "someone-elses-address"));
        unknown.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await unknown.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("shipment.pickup_address_unknown");

        using var malformed = await seller.PostAsJsonAsync(
            $"/api/orders/{order.Id}/shipment",
            BookingBody(pickup: new { contactName = "Pak Budi", phone = "083", line = "Jl. X", city = "Bandung", province = "Jawa Barat", postalCode = "12" }));
        malformed.StatusCode.ShouldNotBe(HttpStatusCode.OK);

        factory.Booker.Requests.ShouldBeEmpty();
        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.EscrowState.ShouldBe(EscrowState.Paid);
    }

    [Fact]
    public async Task A_stranger_or_the_buyer_cannot_make_us_book_a_courier_for_someone_elses_order()
    {
        Reset(configured: true);
        await SeedSellerAddressAsync();
        var order = SeedPaidOrder();
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);
        using var stranger = factory.CreateClientAs(TestData.RivalId, TestData.RivalUsername);

        using var byBuyer = await buyer.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(weightGrams: 1000));
        using var byStranger = await stranger.PostAsJsonAsync($"/api/orders/{order.Id}/shipment", Body(weightGrams: 1000));

        byBuyer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        byStranger.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        factory.Booker.Requests.ShouldBeEmpty();
    }
}
