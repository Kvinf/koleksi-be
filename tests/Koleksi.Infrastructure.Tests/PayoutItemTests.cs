using Amazon.DynamoDBv2.Model;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Infrastructure;
using Koleksi.Infrastructure.Persistence;
using Shouldly;

namespace Koleksi.Infrastructure.Tests;

/// <summary>A payout's stored item: every field survives a round trip, old rows still read, and each status has one index entry.</summary>
public sealed class PayoutItemTests
{
    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static readonly PayoutDestination Bca = new("014", "BCA", "1234567890", "Penjual Uji");

    private static (Payout Payout, FixedClock Clock) Owed()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 19, 3, 0, 0, TimeSpan.Zero));
        var order = Order.Create(
            "buyer",
            "seller",
            [new OrderLine("L1", "Card", null, Money.FromRupiah(1_000_000), 1)],
            new ShippingAddress("Dwi", "0812", "Jl. Tebet", "Jakarta", "DKI Jakarta", "12810"),
            new CourierSelection("jne", "JNE REG", Money.FromRupiah(15_000), EstimatedDays: 3),
            clock);
        order.ConfirmPayment(order.GrandTotal, clock);
        order.MarkShipped(Shipment.Create("jne", "JNE0012345678", "proof/a.jpg", "proof/b.jpg", new DateOnly(2026, 1, 1)), "seller", clock);
        order.Release(confirmedByBuyer: true, clock);
        return (Payout.For(order, clock), clock);
    }

    [Fact]
    public void A_failed_and_restarted_transfer_round_trips_with_its_destination_and_reference()
    {
        var (payout, clock) = Owed();
        payout.MarkSubmitted(Bca, "DK1", clock);
        payout.RecordStillProcessing(clock);
        payout.MarkRejected("transfer_failed", clock);
        payout.Restart(clock);
        payout.RecordUnconfirmed("provider_no_answer", Bca, clock);

        var read = PayoutItem.ToDomain(PayoutItem.ToItem(payout));

        read.TransferAttempt.ShouldBe(2);
        read.TransferReference.ShouldBe($"{payout.OrderId}-2");
        read.Unconfirmed.ShouldBeTrue();
        read.Destination.ShouldBe(Bca);
        read.Attempts.ShouldBe(payout.Attempts);
        read.LastError.ShouldBe("provider_no_answer");
        read.Version.ShouldBe(payout.Version);
    }

    [Fact]
    public void A_processing_payout_keeps_its_status_checks_and_provider_reference()
    {
        var (payout, clock) = Owed();
        payout.MarkSubmitted(Bca, "DK1", clock);
        payout.RecordStillProcessing(clock);

        var read = PayoutItem.ToDomain(PayoutItem.ToItem(payout));

        read.Status.ShouldBe(PayoutStatus.Processing);
        read.StatusChecks.ShouldBe(1);
        read.ProviderReference.ShouldBe("DK1");
        read.NextAttemptAt.ShouldBe(payout.NextAttemptAt);
    }

    [Fact]
    public void A_row_written_before_transfers_were_tracked_reads_as_a_first_transfer()
    {
        var (payout, _) = Owed();
        var item = PayoutItem.ToItem(payout);
        foreach (var name in new[] { "transferAttempt", "unconfirmed", "statusChecks", "destination" })
        {
            item.Remove(name);
        }

        var read = PayoutItem.ToDomain(item);

        read.TransferAttempt.ShouldBe(1);
        read.Unconfirmed.ShouldBeFalse();
        read.Destination.ShouldBeNull();
        read.StatusChecks.ShouldBe(0);
    }

    [Theory]
    [InlineData(PayoutStatus.Pending, "Payout")]
    [InlineData(PayoutStatus.Processing, "Payout")]
    [InlineData(PayoutStatus.Failed, "PayoutFailed")]
    [InlineData(PayoutStatus.Paid, "PayoutPaid")]
    public void Each_status_sits_in_exactly_one_index_partition(PayoutStatus status, string state)
    {
        var (payout, clock) = Owed();
        switch (status)
        {
            case PayoutStatus.Processing:
                payout.MarkSubmitted(Bca, null, clock);
                break;
            case PayoutStatus.Failed:
                payout.MarkRejected("transfer_failed", clock);
                break;
            case PayoutStatus.Paid:
                payout.MarkPaid("DK1", Bca, clock);
                break;
        }

        var item = PayoutItem.ToItem(payout);

        item[DynamoTable.AuctionEndPk].S.ShouldBe(DynamoTable.AuctionEndPkValue(state, DynamoTable.ShardOf(payout.OrderId)));
    }

    [Fact]
    public void The_stored_destination_is_a_map_and_nothing_else_carries_the_number()
    {
        var (payout, clock) = Owed();
        payout.MarkSubmitted(Bca, null, clock);

        var item = PayoutItem.ToItem(payout);

        item["destination"].M["accountNumber"].S.ShouldBe("1234567890");
        item.Where(pair => pair.Key != "destination")
            .ShouldAllBe(pair => pair.Value.S == null || !pair.Value.S.Contains("1234567890"));
    }

    [Fact]
    public void Payout_options_refuse_any_host_but_the_doku_sandbox()
    {
        var live = new PayoutOptions
        {
            Provider = PayoutOptions.DokuSandbox,
            BaseUrl = "https://api.doku.com",
            ClientId = "BRN-1",
            SecretArn = "arn:aws:secretsmanager:ap-southeast-3:000000000000:secret:x",
        };
        var problems = new List<string>();

        live.Validate(problems);

        problems.ShouldContain(p => p.Contains("sandbox", StringComparison.Ordinal));
    }

    [Fact]
    public void Payout_options_with_no_provider_need_nothing_and_an_unknown_provider_is_refused()
    {
        var problems = new List<string>();
        new PayoutOptions().Validate(problems);
        problems.ShouldBeEmpty();

        new PayoutOptions { Provider = "xendit" }.Validate(problems);
        problems.ShouldHaveSingleItem();
    }

    [Fact]
    public void Payout_options_refuse_inline_credentials()
    {
        var problems = new List<string>();
        new PayoutOptions
        {
            Provider = PayoutOptions.DokuSandbox, ClientId = "BRN-1", SecretArn = "SK-plain-secret",
        }.Validate(problems);

        problems.ShouldContain(p => p.Contains("Secrets Manager ARN", StringComparison.Ordinal));
    }
}
