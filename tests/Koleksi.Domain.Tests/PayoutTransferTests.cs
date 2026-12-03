using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Domain.Tests;

/// <summary>
/// The rules that keep a real disbursement from paying twice or never: a transfer in flight is only asked about, a
/// definitive failure starts a new transfer with a new reference, and an unanswered request keeps its reference.
/// </summary>
public sealed class PayoutTransferTests
{
    private static readonly PayoutDestination Bca = new("014", "BCA", "1234567890", "Penjual Uji");

    private static (Payout Payout, TestClock Clock) Owed()
    {
        var clock = TestClock.AtEpoch();
        var order = Order.Create(
            "buyer",
            "seller",
            [new OrderLine("L1", "Card", "listings/L1/0.jpg", Money.FromRupiah(500_000), 1)],
            new ShippingAddress("Dwi", "0812", "Jl. Tebet", "Jakarta", "DKI Jakarta", "12810"),
            new CourierSelection("jne", "JNE REG", Money.FromRupiah(15_000), EstimatedDays: 3),
            clock);
        order.ConfirmPayment(order.GrandTotal, clock);
        order.MarkShipped(Shipment.Create("jne", "JNE0012345678", "proof/a.jpg", "proof/b.jpg", new DateOnly(2026, 1, 1)), "seller", clock);
        order.Release(confirmedByBuyer: true, clock);
        return (Payout.For(order, clock), clock);
    }

    [Fact]
    public void The_first_transfer_is_referenced_by_the_payout_id_alone()
    {
        var (payout, _) = Owed();

        payout.TransferAttempt.ShouldBe(1);
        payout.TransferReference.ShouldBe(payout.OrderId);
    }

    [Fact]
    public void A_submitted_transfer_is_processing_and_asked_about_in_five_minutes()
    {
        var (payout, clock) = Owed();

        payout.MarkSubmitted(Bca, "DK001", clock);

        payout.Status.ShouldBe(PayoutStatus.Processing);
        payout.Destination.ShouldBe(Bca);
        payout.ProviderReference.ShouldBe("DK001");
        payout.NextAttemptAt.ShouldBe(clock.UtcNow + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Silence_never_fails_a_transfer_in_flight()
    {
        var (payout, clock) = Owed();
        payout.MarkSubmitted(Bca, null, clock);

        for (var i = 0; i < 50; i++)
        {
            payout.RecordStillProcessing(clock);
        }

        payout.Status.ShouldBe(PayoutStatus.Processing);
        payout.NextAttemptAt.ShouldBe(clock.UtcNow + TimeSpan.FromDays(1)); // bounded: once a day at most
    }

    [Fact]
    public void A_transfer_in_flight_cannot_be_restarted_and_a_paid_one_cannot_be_restarted()
    {
        var (payout, clock) = Owed();
        payout.MarkSubmitted(Bca, null, clock);

        Should.Throw<DomainException>(() => payout.Restart(clock)).Code.ShouldBe("payout.in_progress");

        payout.MarkPaid("DK001", clock);
        Should.Throw<DomainException>(() => payout.Restart(clock)).Code.ShouldBe("payout.already_paid");
    }

    [Fact]
    public void A_definitive_failure_waits_for_a_person_and_a_restart_uses_a_new_reference()
    {
        var (payout, clock) = Owed();
        payout.MarkSubmitted(Bca, "DK001", clock);

        payout.MarkRejected("transfer_failed", clock);
        payout.Status.ShouldBe(PayoutStatus.Failed);
        payout.LastError.ShouldBe("transfer_failed");

        payout.Restart(clock);

        payout.Status.ShouldBe(PayoutStatus.Pending);
        payout.TransferAttempt.ShouldBe(2);
        payout.TransferReference.ShouldBe($"{payout.OrderId}-2");
        payout.Destination.ShouldBeNull(); // the next transfer goes to the seller's account as it is now
        payout.ProviderReference.ShouldBeNull();
        payout.Attempts.ShouldBe(0);
        payout.NextAttemptAt.ShouldBe(clock.UtcNow);
    }

    [Fact]
    public void A_refusal_before_any_transfer_keeps_the_reference_on_restart()
    {
        var (payout, clock) = Owed();

        // The account inquiry refused the account: no transfer was ever made under this reference.
        payout.MarkRejected("bank_account_rejected", clock);
        payout.Restart(clock);

        payout.TransferAttempt.ShouldBe(1);
        payout.TransferReference.ShouldBe(payout.OrderId);
    }

    [Fact]
    public void An_unanswered_request_is_remembered_and_even_after_retries_run_out_a_restart_keeps_its_reference()
    {
        var (payout, clock) = Owed();

        for (var i = 0; i < Payout.MaxAttempts; i++)
        {
            payout.BeginAttempt(clock);
            payout.RecordUnconfirmed("provider_no_answer", Bca, clock);
        }

        payout.Status.ShouldBe(PayoutStatus.Failed);
        payout.Unconfirmed.ShouldBeTrue();

        payout.Restart(clock);

        // The provider may hold that request; a new reference could pay twice. The next attempt asks first.
        payout.TransferReference.ShouldBe(payout.OrderId);
        payout.Unconfirmed.ShouldBeTrue();
        payout.Destination.ShouldBe(Bca);
    }

    [Fact]
    public void An_unconfirmed_request_the_provider_never_saw_can_be_sent_again()
    {
        var (payout, clock) = Owed();
        payout.RecordUnconfirmed("provider_no_answer", Bca, clock);

        payout.ClearUnconfirmed();

        payout.Unconfirmed.ShouldBeFalse();
        payout.Status.ShouldBe(PayoutStatus.Pending);
    }

    [Fact]
    public void A_payout_rehydrated_from_an_old_row_is_a_first_transfer_with_nothing_in_flight()
    {
        var (owed, _) = Owed();

        var old = Payout.Rehydrate(
            owed.OrderId, owed.OrderNumber, owed.SellerId, owed.Amount, owed.Fee, PayoutStatus.Pending,
            owed.CreatedAt, owed.NextAttemptAt, null, null, 0, null, 0);

        old.TransferAttempt.ShouldBe(1);
        old.Unconfirmed.ShouldBeFalse();
        old.Destination.ShouldBeNull();
    }

    [Fact]
    public void A_destination_never_prints_its_full_number()
    {
        Bca.ToString().ShouldNotContain("1234567890");
        Bca.MaskedAccountNumber.ShouldBe("••••••7890");
    }
}

public sealed class BankAccountTests
{
    [Fact]
    public void An_account_at_a_listed_bank_takes_its_name_from_the_list_and_can_be_paid()
    {
        var account = BankAccount.ForBank("014", "1234 5678-90", "  Budi   Santoso ");

        account.BankName.ShouldBe("BCA");
        account.BankCode.ShouldBe("014");
        account.AccountNumber.ShouldBe("1234567890");
        account.AccountHolderName.ShouldBe("Budi Santoso");
        account.CanReceivePayouts.ShouldBeTrue();
    }

    [Theory]
    [InlineData("999", "1234567890", "Budi", "profile.bank_unknown")]
    [InlineData("014", "12345", "Budi", "profile.bank_number_invalid")]
    [InlineData("014", "123456789012345678901", "Budi", "profile.bank_number_invalid")]
    [InlineData("014", "12345abc90", "Budi", "profile.bank_number_invalid")]
    [InlineData("014", "1234567890", "   ", "profile.bank_holder_invalid")]
    [InlineData("014", "1234567890", "Budi 2", "profile.bank_holder_invalid")]
    [InlineData("014", "1234567890", "Budi\nSantoso", "profile.bank_holder_invalid")]
    public void Each_bad_field_is_refused_with_its_own_code(string bank, string number, string holder, string code) =>
        Should.Throw<DomainException>(() => BankAccount.ForBank(bank, number, holder)).Code.ShouldBe(code);

    [Fact]
    public void A_holder_name_longer_than_the_provider_takes_is_refused() =>
        Should.Throw<DomainException>(() => BankAccount.ForBank("014", "1234567890", new string('a', BankAccount.MaxPayoutHolderNameLength + 1)))
            .Code.ShouldBe("profile.bank_holder_invalid");

    [Fact]
    public void An_account_saved_before_the_bank_list_cannot_be_paid_until_saved_again()
    {
        var old = new BankAccount("Bank Central Asia", "1234567890", "Budi");

        old.CanReceivePayouts.ShouldBeFalse();
        Should.Throw<DomainException>(() => PayoutDestination.From(old)).Code.ShouldBe("payout.bank_code_missing");
    }

    [Fact]
    public void Every_listed_bank_has_a_unique_numeric_code() =>
        PayoutBanks.All.Select(b => b.Code).ShouldBeUnique();
}
