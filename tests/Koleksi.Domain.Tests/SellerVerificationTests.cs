using Koleksi.Domain.Common;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Domain.Tests;

/// <summary>
/// The selling gate: a seller may publish only with a staff-verified identity and a bank account whose holder, as the bank
/// itself names them, is the person on that identity.
/// </summary>
public sealed class SellerVerificationTests
{
    private static (UserProfile Profile, TestClock Clock) Fresh()
    {
        var clock = TestClock.AtEpoch();
        return (UserProfile.CreateEmpty("u1", clock), clock);
    }

    private static BankAccount Bca(string number = "1234567890", string holder = "Budi Santoso") =>
        BankAccount.ForBank("014", number, holder);

    [Theory]
    [InlineData("Budi Santoso", "BUDI SANTOSO", true)]
    [InlineData("Budi Santoso", "SANTOSO BUDI", true)]
    [InlineData("Budi Santoso", "Budi  Santoso.", true)]
    [InlineData("H. Budi Santoso, S.Kom.", "BUDI SANTOSO", true)]
    [InlineData("Budi Santoso", "BUDI SANTOSA", false)]
    [InlineData("Budi Santoso", "SITI SANTOSO", false)]
    [InlineData("Budi Santoso", "BUDI", false)]
    [InlineData("Budi Santoso", "", false)]
    [InlineData("", "Budi Santoso", false)]
    [InlineData("Muhammad Alfarizi Wijaya Kusuma", "MUHAMMAD ALFARIZI WIJ", true)]
    [InlineData("Muhammad Alfarizi Wijaya Kusuma", "MUHAMMAD ALFAR", true)]
    [InlineData("Budi Santoso Wijaya", "BUDI SANT", false)]
    public void Names_are_compared_the_way_a_bank_prints_them(string nameOnId, string nameAtBank, bool expected) =>
        PersonNameMatch.Matches(nameOnId, nameAtBank).ShouldBe(expected);

    [Fact]
    public void A_new_account_cannot_sell_and_is_told_to_verify_identity_first()
    {
        var (profile, _) = Fresh();

        profile.CanSell.ShouldBeFalse();
        profile.SellingBlocker.ShouldBe("seller.id_required");
    }

    [Fact]
    public void Each_missing_step_has_its_own_blocker_in_order()
    {
        var (profile, clock) = Fresh();

        profile.SubmitIdVerification("id/key", "Budi Santoso", clock);
        profile.SellingBlocker.ShouldBe("seller.id_pending");

        profile.ApproveIdVerification(clock);
        profile.SellingBlocker.ShouldBe("seller.bank_required");

        profile.SetBankAccount(Bca(), clock);
        profile.SellingBlocker.ShouldBe("seller.bank_unchecked");

        profile.RecordBankNameCheck("BUDI SANTOSO", clock);
        profile.SellingBlocker.ShouldBeNull();
        profile.CanSell.ShouldBeTrue();
    }

    [Fact]
    public void A_bank_name_that_is_someone_else_blocks_selling()
    {
        var (profile, clock) = Fresh();
        profile.SubmitIdVerification("id/key", "Budi Santoso", clock);
        profile.ApproveIdVerification(clock);
        profile.SetBankAccount(Bca(), clock);

        profile.RecordBankNameCheck("SITI AMINAH", clock);

        profile.CanSell.ShouldBeFalse();
        profile.SellingBlocker.ShouldBe("seller.name_mismatch");
    }

    [Fact]
    public void What_the_seller_typed_as_holder_does_not_count_only_what_the_bank_returned()
    {
        var (profile, clock) = Fresh();
        profile.SubmitIdVerification("id/key", "Budi Santoso", clock);
        profile.ApproveIdVerification(clock);

        // The seller typed the right name, but the bank says the account is someone else's.
        profile.SetBankAccount(Bca(holder: "Budi Santoso"), clock);
        profile.RecordBankNameCheck("SITI AMINAH", clock);

        profile.CanSell.ShouldBeFalse();
    }

    [Fact]
    public void Changing_the_account_discards_the_bank_answer_for_the_old_one()
    {
        var (profile, clock) = Fresh();
        profile.SubmitIdVerification("id/key", "Budi Santoso", clock);
        profile.ApproveIdVerification(clock);
        profile.SetBankAccount(Bca("1234567890"), clock);
        profile.RecordBankNameCheck("BUDI SANTOSO", clock);
        profile.CanSell.ShouldBeTrue();

        profile.SetBankAccount(Bca("9999999999"), clock);

        profile.CanSell.ShouldBeFalse();
        profile.BankCheck.ShouldBeNull();
        profile.SellingBlocker.ShouldBe("seller.bank_unchecked");
    }

    [Fact]
    public void Saving_the_same_account_again_keeps_the_answer()
    {
        var (profile, clock) = Fresh();
        profile.SubmitIdVerification("id/key", "Budi Santoso", clock);
        profile.ApproveIdVerification(clock);
        profile.SetBankAccount(Bca(holder: "Budi Santoso"), clock);
        profile.RecordBankNameCheck("BUDI SANTOSO", clock);

        profile.SetBankAccount(Bca(holder: "Budi S"), clock);

        profile.CanSell.ShouldBeTrue();
    }

    [Fact]
    public void A_name_check_needs_a_saved_account()
    {
        var (profile, clock) = Fresh();

        Should.Throw<DomainException>(() => profile.RecordBankNameCheck("BUDI SANTOSO", clock))
            .Code.ShouldBe("profile.bank_required");
    }

    [Fact]
    public void A_rejected_submission_can_be_made_again_and_a_decision_needs_a_pending_one()
    {
        var (profile, clock) = Fresh();

        Should.Throw<DomainException>(() => profile.ApproveIdVerification(clock)).Code.ShouldBe("profile.id_not_pending");

        profile.SubmitIdVerification("id/key", "Budi Santoso", clock);
        profile.RejectIdVerification(clock);
        profile.IdVerificationStatus.ShouldBe(IdVerificationStatus.Rejected);
        profile.SellingBlocker.ShouldBe("seller.id_rejected");

        profile.SubmitIdVerification("id/key2", "Budi Santoso", clock);
        profile.IdVerificationStatus.ShouldBe(IdVerificationStatus.Pending);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Budi 123")]
    [InlineData("H.")]
    public void The_name_on_the_id_must_be_letters(string name)
    {
        var (profile, clock) = Fresh();

        Should.Throw<DomainException>(() => profile.SubmitIdVerification("id/key", name, clock))
            .Code.ShouldBe("profile.id_name_invalid");
    }
}
