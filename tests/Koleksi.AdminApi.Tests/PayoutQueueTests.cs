using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koleksi.Application.Abstractions;
using Koleksi.Application.Common;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.AdminApi.Tests;

/// <summary>An in-memory payout store. A staff change hands its audit entry to the audit fake, as the real transaction writes both.</summary>
public sealed class FakeAdminPayoutRepository(Action<AuditEntry> onAudit) : IPayoutRepository
{
    private readonly Dictionary<string, Payout> _payouts = new(StringComparer.Ordinal);

    public void Seed(Payout payout) => _payouts[payout.OrderId] = payout;

    public Payout Get(string orderId) => _payouts[orderId];

    public Task<bool> AddIfAbsentAsync(Payout payout, CancellationToken ct) => Task.FromResult(_payouts.TryAdd(payout.OrderId, payout));

    public Task<Payout?> FindByOrderAsync(string orderId, CancellationToken ct) =>
        Task.FromResult(_payouts.TryGetValue(orderId, out var found) ? Copy(found) : null);

    public Task UpdateAsync(Payout payout, long expectedVersion, CancellationToken ct)
    {
        if (!_payouts.TryGetValue(payout.OrderId, out var stored) || stored.Version != expectedVersion)
        {
            throw new ConcurrencyConflictException("changed");
        }

        _payouts[payout.OrderId] = Copy(payout);
        return Task.CompletedTask;
    }

    public async Task UpdateWithAuditAsync(Payout payout, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        await UpdateAsync(payout, expectedVersion, ct);
        onAudit(audit);
    }

    public Task<IReadOnlyList<Payout>> ListDueAsync(DateTimeOffset asOf, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Payout>>([]);

    public Task<Page<Payout>> ListForSellerAsync(string sellerId, string? cursor, int limit, CancellationToken ct) =>
        Task.FromResult(new Page<Payout>([], null, 0));

    public Task<IReadOnlyList<Payout>> ListByStatusAsync(PayoutStatus status, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Payout>>([.. _payouts.Values
            .Where(p => status == PayoutStatus.Pending ? p.Status is PayoutStatus.Pending or PayoutStatus.Processing : p.Status == status)
            .Select(Copy)]);

    private static Payout Copy(Payout p) => Payout.Rehydrate(
        p.OrderId, p.OrderNumber, p.SellerId, p.Amount, p.Fee, p.Status, p.CreatedAt, p.NextAttemptAt, p.PaidAt,
        p.ProviderReference, p.Attempts, p.LastError, p.Version, p.TransferAttempt, p.Unconfirmed, p.Destination, p.StatusChecks);
}

/// <summary>Staff's payouts queue: failed, waiting/in flight and paid, and putting one back in the queue, audited.</summary>
public sealed class PayoutQueueTests
{
    private const string Seller = "seller-sub";

    private static readonly PayoutDestination Bca = new("014", "BCA", "1234567890", "Penjual Uji");

    private static Payout Owed(AdminApiFactory factory)
    {
        var order = Order.Create(
            "buyer-sub",
            Seller,
            [new OrderLine("L1", "Kartu", null, Money.FromRupiah(1_000_000), 1)],
            new ShippingAddress("Dwi", "0812", "Jl. Tebet", "Jakarta", "DKI Jakarta", "12810"),
            new CourierSelection("jne", "JNE REG", Money.FromRupiah(15_000), EstimatedDays: 3),
            factory.Clock);
        order.ConfirmPayment(order.GrandTotal, factory.Clock);
        order.MarkShipped(Shipment.Create("jne", "JNE0012345678", "proof/a.jpg", "proof/b.jpg", new DateOnly(2026, 1, 1)), Seller, factory.Clock);
        order.Release(confirmedByBuyer: true, factory.Clock);
        return Payout.For(order, factory.Clock);
    }

    private static Payout Failed(AdminApiFactory factory)
    {
        factory.Profiles.Add(PublicProfile.Create(Seller, "toko-uji", factory.Clock.UtcNow.AddYears(-1), factory.Clock));
        var payout = Owed(factory);
        payout.MarkSubmitted(Bca, "DK1", factory.Clock);
        payout.MarkRejected("transfer_failed", factory.Clock);
        factory.Payouts.Seed(payout);
        return payout;
    }

    [Fact]
    public async Task The_failed_queue_shows_the_payout_with_its_bank_masked()
    {
        using var factory = new AdminApiFactory();
        var payout = Failed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.GetAsync("/api/admin/payouts?status=Failed");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("1234567890");

        var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
        rows.GetArrayLength().ShouldBe(1);
        var row = rows[0];
        row.GetProperty("id").GetString().ShouldBe(payout.OrderId);
        row.GetProperty("status").GetString().ShouldBe("Failed");
        row.GetProperty("lastError").GetString().ShouldBe("transfer_failed");
        row.GetProperty("amount").GetInt64().ShouldBe(950_000);
        row.GetProperty("seller").GetProperty("handle").GetString().ShouldBe("toko-uji");
        row.GetProperty("bank").GetProperty("bankName").GetString().ShouldBe("BCA");
        row.GetProperty("bank").GetProperty("accountMasked").GetString().ShouldBe("••••••7890");

        (await client.GetFromJsonAsync<JsonElement>("/api/admin/payouts?status=Paid")).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Retrying_a_failed_payout_starts_a_new_transfer_and_writes_an_audit_entry()
    {
        using var factory = new AdminApiFactory();
        var payout = Failed(factory);
        using var client = factory.CreateStaffClient();

        using var response = await client.PostAsJsonAsync($"/api/admin/payouts/{payout.OrderId}/retry", new { reason = "Seller fixed the account." });

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var restarted = factory.Payouts.Get(payout.OrderId);
        restarted.Status.ShouldBe(PayoutStatus.Pending);
        restarted.TransferReference.ShouldBe($"{payout.OrderId}-2");
        var entry = factory.Audit.Entries.ShouldHaveSingleItem();
        entry.Action.ShouldBe(AuditActions.PayoutRetried);
        entry.TargetId.ShouldBe(payout.OrderId);

        (await client.GetFromJsonAsync<JsonElement>("/api/admin/payouts?status=Pending")).GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task A_paid_or_in_flight_payout_cannot_be_retried_and_an_unknown_one_is_not_found()
    {
        using var factory = new AdminApiFactory();
        var paid = Owed(factory);
        paid.MarkPaid("DK1", Bca, factory.Clock);
        factory.Payouts.Seed(paid);
        using var client = factory.CreateStaffClient();

        using var again = await client.PostAsJsonAsync($"/api/admin/payouts/{paid.OrderId}/retry", new { });
        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("payout.already_paid");

        using var missing = await client.PostAsJsonAsync("/api/admin/payouts/nope/retry", new { });
        missing.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        factory.Audit.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_queue_needs_a_staff_sign_in()
    {
        using var factory = new AdminApiFactory();
        using var anonymous = factory.CreateWebTierClient();

        (await anonymous.GetAsync("/api/admin/payouts?status=Failed")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.PostAsJsonAsync("/api/admin/payouts/x/retry", new { })).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
