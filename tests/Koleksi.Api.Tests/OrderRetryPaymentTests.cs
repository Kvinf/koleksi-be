using System.Net;
using Koleksi.Api.Tests.Fakes;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>
/// "Pay again" on an unpaid order: a new payment session against the same order, never past its deadline.
/// </summary>
public sealed class OrderRetryPaymentTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>
{
    private sealed class FixedTestClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = MutableClock.Origin;
    }

    private Order Seed(Action<Order>? advance = null)
    {
        factory.Clock.UtcNow = MutableClock.Origin;

        var listing = TestData.ActiveListing(price: Money.FromRupiah(3_000_000));
        factory.Listings.Seed(listing);
        var order = Order.Create(
            TestData.BidderId, listing.SellerId,
            [new OrderLine(listing.Id, listing.Title, null, listing.Price, Quantity: 1)],
            new ShippingAddress("Rangga Wijaya", "081234567890", "Jl. Merdeka No. 1", "Bandung", "Jawa Barat", "40111"),
            Koleksi.Application.Features.Orders.FlatRateCouriers.Find("jne")!, new FixedTestClock());
        advance?.Invoke(order);
        factory.Orders.Seed(order);
        return order;
    }

    [Fact]
    public async Task An_unpaid_order_gets_a_new_payment_session_for_the_same_order()
    {
        var order = Seed();
        factory.Payments.NextSession = new PaymentSession(
            order.OrderNumber, new Uri("https://sandbox.doku.com/checkout-link-v2/abc"), null, order.PaymentDueAt);
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);

        using var response = await buyer.PostAsync($"/api/orders/{order.Id}/payment", null);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.ReadJsonAsync();
        body.GetProperty("orderId").GetString().ShouldBe(order.Id);
        body.GetProperty("orderNumber").GetString().ShouldBe(order.OrderNumber);
        body.GetProperty("paymentRedirectUrl").GetString().ShouldBe("https://sandbox.doku.com/checkout-link-v2/abc");
        body.GetProperty("paymentUnavailable").GetBoolean().ShouldBeFalse();
        (await factory.Orders.FindAsync(order.Id, CancellationToken.None))!.EscrowState.ShouldBe(EscrowState.AwaitingPayment);
    }

    [Fact]
    public async Task When_the_gateway_has_no_session_the_order_is_reported_unavailable_not_failed()
    {
        var order = Seed();
        factory.Payments.CreateSessionFailsWith = DomainException.For("payment.not_configured", "not yet");
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);

        try
        {
            using var response = await buyer.PostAsync($"/api/orders/{order.Id}/payment", null);

            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await response.ReadJsonAsync()).GetProperty("paymentUnavailable").GetBoolean().ShouldBeTrue();
        }
        finally
        {
            factory.Payments.CreateSessionFailsWith = null;
        }
    }

    [Fact]
    public async Task An_order_past_its_payment_deadline_is_refused_because_its_item_is_released()
    {
        var order = Seed();
        factory.Clock.Advance(Order.PaymentWindow + TimeSpan.FromMinutes(1));
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);

        try
        {
            using var response = await buyer.PostAsync($"/api/orders/{order.Id}/payment", null);

            response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("order.payment_expired");
        }
        finally
        {
            factory.Clock.UtcNow = MutableClock.Origin;
        }
    }

    [Fact]
    public async Task A_paid_order_cannot_be_paid_again()
    {
        var order = Seed(o => o.ConfirmPayment(o.GrandTotal, new FixedTestClock()));
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);

        using var response = await buyer.PostAsync($"/api/orders/{order.Id}/payment", null);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("order.not_payable");
    }

    [Fact]
    public async Task A_cancelled_order_cannot_be_paid()
    {
        var order = Seed(o => o.Cancel(new FixedTestClock()));
        using var buyer = factory.CreateClientAs(TestData.BidderId, TestData.BidderUsername);

        using var response = await buyer.PostAsync($"/api/orders/{order.Id}/payment", null);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("order.not_payable");
    }

    [Fact]
    public async Task A_stranger_gets_the_same_not_found_for_a_real_order_as_for_a_missing_one()
    {
        var order = Seed();
        using var stranger = factory.CreateClientAs(TestData.RivalId, TestData.RivalUsername);

        using var real = await stranger.PostAsync($"/api/orders/{order.Id}/payment", null);
        using var missing = await stranger.PostAsync("/api/orders/no-such-order/payment", null);

        real.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_seller_cannot_pay_for_the_buyers_order()
    {
        var order = Seed();
        using var seller = factory.CreateClientAs(TestData.SellerId, TestData.SellerUsername);

        using var response = await seller.PostAsync($"/api/orders/{order.Id}/payment", null);

        response.StatusCode.ShouldNotBe(HttpStatusCode.OK);
        (await response.ReadJsonAsync()).GetProperty("code").GetString().ShouldBe("order.forbidden");
    }
}
