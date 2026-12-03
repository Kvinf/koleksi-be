using System.Net;
using System.Net.Http.Json;
using Koleksi.Api.Tests.Fakes;
using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Orders;
using Koleksi.Application.Features.Sweeps;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>
/// A real disbursement, through the real handlers, sweep and endpoints, with the provider faked: a transfer in flight is
/// asked about and never resent, a definitive failure is shown and restarted with a new reference, an unanswered request
/// is asked about before anything is resent, and the provider's call-back only ever prompts a status question.
/// </summary>
public sealed class PayoutDisbursementTests(KoleksiApiFactory factory) : IClassFixture<KoleksiApiFactory>, IDisposable
{
    private static readonly CourierSelection Jne = new("jne", "JNE REG", Money.FromRupiah(24_000), EstimatedDays: 3);

    private static readonly ShippingAddress Address =
        new("Dwi Prasetyo", "0812", "Jl. Tebet Barat", "Jakarta Selatan", "DKI Jakarta", "12810");

    private static string NewId() => Guid.NewGuid().ToString("N").ToUpperInvariant()[..26];

    public void Dispose()
    {
        // The factory is shared by the class: leave the fake provider as the other tests expect it.
        factory.PayoutProvider.NextResult = PayoutResult.Sent("fake-ref");
        factory.PayoutProvider.NextCheck = PayoutResult.NotFound;
        factory.PayoutProvider.ThrowOnSend = null;
        factory.Clock.UtcNow = MutableClock.Origin;
    }

    private Order ShippedOrder(string buyerId, string sellerId)
    {
        var order = Order.Create(
            buyerId,
            sellerId,
            [new OrderLine(NewId(), "Kartu uji", null, Money.FromRupiah(1_000_000), 1)],
            Address,
            Jne,
            factory.Clock);
        order.ConfirmPayment(order.GrandTotal, factory.Clock);
        order.MarkShipped(
            Shipment.Create("jne", "JNE0012345678", "proof/packed.jpg", "proof/label.jpg", new DateOnly(2026, 3, 1)),
            sellerId,
            factory.Clock);
        factory.Orders.Seed(order);
        return order;
    }

    private async Task SeedBankAccountAsync(string sellerId, BankAccount? account = null)
    {
        var profile = UserProfile.CreateEmpty(sellerId, factory.Clock);
        profile.SetBankAccount(account ?? BankAccount.ForBank("014", "1234567890", "Penjual Uji"), factory.Clock);
        await factory.Profiles.AddAsync(profile, CancellationToken.None);
    }

    private Payout PayoutOf(Order order) => factory.Payouts.All.Single(p => p.OrderId == order.Id);

    private List<string> SendsFor(Order order) =>
        factory.PayoutProvider.Sent.Where(s => s.OrderId == order.Id).Select(s => s.Reference).ToList();

    private async Task ReleaseAsync(Order order, string buyerId)
    {
        using var client = factory.CreateClientAs(buyerId, "payout.buyer");
        (await client.PostAsync($"/api/orders/{order.Id}/release", null)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private async Task SweepAtAsync(DateTimeOffset at)
    {
        factory.Clock.UtcNow = at;
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SweepOrchestrator>().RunAsync(CancellationToken.None);
    }

    private async Task<System.Text.Json.JsonElement> MyPayoutAsync(string sellerId, Order order)
    {
        using var client = factory.CreateClientAs(sellerId, "payout.seller");
        using var response = await client.GetAsync("/api/payouts");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = await response.ReadTextAsync();
        text.ShouldNotContain("1234567890");
        var body = await response.ReadJsonAsync();
        return body.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("orderNumber").GetString() == order.OrderNumber);
    }

    [Fact]
    public async Task A_transfer_the_provider_is_processing_is_asked_about_and_never_sent_twice()
    {
        var buyer = NewId();
        var seller = NewId();
        await SeedBankAccountAsync(seller);
        var order = ShippedOrder(buyer, seller);
        factory.PayoutProvider.NextResult = PayoutResult.Submitted("DK-1");
        factory.PayoutProvider.NextCheck = PayoutResult.Submitted(null);

        await ReleaseAsync(order, buyer);

        PayoutOf(order).Status.ShouldBe(PayoutStatus.Processing);
        (await MyPayoutAsync(seller, order)).GetProperty("status").GetString().ShouldBe("Processing");

        // Still processing at the next sweep: asked, not resent.
        await SweepAtAsync(MutableClock.Origin + TimeSpan.FromMinutes(6));
        PayoutOf(order).Status.ShouldBe(PayoutStatus.Processing);
        SendsFor(order).Count.ShouldBe(1);
        factory.PayoutProvider.Checked.ShouldContain(order.Id);

        // Then the provider says paid.
        factory.PayoutProvider.NextCheck = PayoutResult.Sent("DK-1");
        await SweepAtAsync(MutableClock.Origin + TimeSpan.FromHours(1));

        var paid = PayoutOf(order);
        paid.Status.ShouldBe(PayoutStatus.Paid);
        SendsFor(order).Count.ShouldBe(1);
        var entry = await MyPayoutAsync(seller, order);
        entry.GetProperty("status").GetString().ShouldBe("Paid");
        entry.GetProperty("destination").GetProperty("maskedAccountNumber").GetString().ShouldBe("••••••7890");
        entry.GetProperty("destination").GetProperty("bankName").GetString().ShouldBe("BCA");
    }

    [Fact]
    public async Task A_bank_refusal_is_shown_to_the_seller_and_saving_the_account_again_starts_a_new_transfer()
    {
        var buyer = NewId();
        var seller = NewId();
        await SeedBankAccountAsync(seller);
        var order = ShippedOrder(buyer, seller);
        factory.PayoutProvider.NextResult = PayoutResult.Rejected(PayoutSender.BankAccountRejected);

        await ReleaseAsync(order, buyer);

        PayoutOf(order).Status.ShouldBe(PayoutStatus.Failed);
        var entry = await MyPayoutAsync(seller, order);
        entry.GetProperty("status").GetString().ShouldBe("Failed");
        entry.GetProperty("failedBecause").GetString().ShouldBe("bank_account");

        // A failed payout is out of the sweep: nothing is sent again by itself.
        await SweepAtAsync(MutableClock.Origin + TimeSpan.FromDays(2));
        SendsFor(order).Count.ShouldBe(1);

        factory.PayoutProvider.NextResult = PayoutResult.Sent("DK-2");
        using var sellerClient = factory.CreateClientAs(seller, "payout.seller");
        using var save = new HttpRequestMessage(HttpMethod.Post, "/api/profile/bank-account")
        {
            Content = JsonContent.Create(new { bankCode = "002", accountNumber = "9876543210", accountHolderName = "Penjual Uji" }),
        };
        save.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        (await sellerClient.SendAsync(save)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var paid = PayoutOf(order);
        paid.Status.ShouldBe(PayoutStatus.Paid);
        paid.Destination!.BankCode.ShouldBe("002");
        SendsFor(order).ShouldBe([order.Id, $"{order.Id}-2"]);
    }

    [Fact]
    public async Task An_unanswered_transfer_is_asked_about_before_it_would_be_sent_again()
    {
        var buyer = NewId();
        var seller = NewId();
        await SeedBankAccountAsync(seller);
        var order = ShippedOrder(buyer, seller);
        factory.PayoutProvider.ThrowOnSend = new HttpRequestException("connection reset");

        await ReleaseAsync(order, buyer);

        var unconfirmed = PayoutOf(order);
        unconfirmed.Status.ShouldBe(PayoutStatus.Pending);
        unconfirmed.Unconfirmed.ShouldBeTrue();

        // The provider did get it, and paid: the sweep learns that by asking, and sends nothing.
        factory.PayoutProvider.ThrowOnSend = null;
        factory.PayoutProvider.NextCheck = PayoutResult.Sent("DK-3");
        await SweepAtAsync(MutableClock.Origin + TimeSpan.FromMinutes(6));

        PayoutOf(order).Status.ShouldBe(PayoutStatus.Paid);
        SendsFor(order).Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_unanswered_transfer_the_provider_never_saw_is_sent_again_with_the_same_reference()
    {
        var buyer = NewId();
        var seller = NewId();
        await SeedBankAccountAsync(seller);
        var order = ShippedOrder(buyer, seller);
        factory.PayoutProvider.ThrowOnSend = new HttpRequestException("connection reset");
        await ReleaseAsync(order, buyer);

        factory.PayoutProvider.ThrowOnSend = null;
        factory.PayoutProvider.NextCheck = PayoutResult.NotFound;
        factory.PayoutProvider.NextResult = PayoutResult.Sent("DK-4");
        await SweepAtAsync(MutableClock.Origin + TimeSpan.FromMinutes(6));

        PayoutOf(order).Status.ShouldBe(PayoutStatus.Paid);
        SendsFor(order).ShouldBe([order.Id, order.Id]);
    }

    [Fact]
    public async Task An_account_saved_before_the_bank_list_waits_for_the_seller_to_pick_their_bank()
    {
        var buyer = NewId();
        var seller = NewId();
        await SeedBankAccountAsync(seller, new BankAccount("Bank Central Asia", "1234567890", "Penjual Uji"));
        var order = ShippedOrder(buyer, seller);

        await ReleaseAsync(order, buyer);

        var waiting = PayoutOf(order);
        waiting.Status.ShouldBe(PayoutStatus.Pending);
        waiting.LastError.ShouldBe(PayoutSender.MissingBankAccount);
        SendsFor(order).ShouldBeEmpty();
        (await MyPayoutAsync(seller, order)).GetProperty("waitingFor").GetString().ShouldBe("bank_account");
    }

    [Fact]
    public async Task The_provider_call_back_prompts_a_status_question_and_nothing_else()
    {
        var buyer = NewId();
        var seller = NewId();
        await SeedBankAccountAsync(seller);
        var order = ShippedOrder(buyer, seller);
        factory.PayoutProvider.NextResult = PayoutResult.Submitted("DK-5");
        factory.PayoutProvider.NextCheck = PayoutResult.Submitted(null);
        await ReleaseAsync(order, buyer);
        PayoutOf(order).Status.ShouldBe(PayoutStatus.Processing);

        using var anonymous = factory.CreateClient();

        // A call-back claiming success does not make it paid: the provider is asked, and it still says processing.
        using var first = await anonymous.PostAsJsonAsync(
            "/api/payouts/webhook/doku", new { invoiceNumber = order.Id, transactionStatus = "50" });
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await first.ReadJsonAsync()).GetProperty("responseCode").GetString().ShouldBe("00");
        PayoutOf(order).Status.ShouldBe(PayoutStatus.Processing);

        // Once the provider says paid, the call-back finishes it at once, without waiting for the sweep.
        factory.PayoutProvider.NextCheck = PayoutResult.Sent("DK-5");
        using var second = await anonymous.PostAsJsonAsync(
            "/api/payouts/webhook/doku", new { invoiceNumber = order.Id, transactionStatus = "50" });
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        PayoutOf(order).Status.ShouldBe(PayoutStatus.Paid);

        // Delivered again (at-least-once): acknowledged, nothing changes, nothing is sent.
        using var repeat = await anonymous.PostAsJsonAsync(
            "/api/payouts/webhook/doku", new { invoiceNumber = order.Id, transactionStatus = "50" });
        repeat.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await repeat.ReadJsonAsync()).GetProperty("responseCode").GetString().ShouldBe("01");
        SendsFor(order).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_call_back_about_nothing_we_know_is_acknowledged_the_same_way()
    {
        using var anonymous = factory.CreateClient();

        foreach (var body in new object[] { new { invoiceNumber = NewId() }, new { invoiceNumber = "../etc" }, new { other = 1 } })
        {
            using var response = await anonymous.PostAsJsonAsync("/api/payouts/webhook/doku", body);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await response.ReadJsonAsync()).GetProperty("responseCode").GetString().ShouldBe("01");
        }

        using var garbage = await anonymous.PostAsync("/api/payouts/webhook/doku", new StringContent("not json"));
        garbage.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_bank_list_is_public_and_has_codes_and_names()
    {
        using var anonymous = factory.CreateClient();
        using var response = await anonymous.GetAsync("/api/payout-banks");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var items = (await response.ReadJsonAsync()).GetProperty("items").EnumerateArray().ToList();
        items.ShouldContain(i => i.GetProperty("code").GetString() == "014" && i.GetProperty("name").GetString() == "BCA");
    }
}
