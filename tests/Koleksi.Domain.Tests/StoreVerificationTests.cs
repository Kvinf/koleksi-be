using Koleksi.Domain.Common;
using Koleksi.Domain.Stores;
using Shouldly;

namespace Koleksi.Domain.Tests;

public sealed class StoreVerificationTests
{
    private const string Owner = "owner-sub";
    private const string Note = "Toko kartu Pokemon sejak 2019, punya toko fisik di Bandung.";
    private static readonly string[] Docs = ["storedocs/owner-sub/a.jpg"];

    private static string CodeOf(Action act) => Should.Throw<DomainException>(act).Code;

    private static StoreVerification Pending(TestClock clock) => StoreVerification.Apply(null, Owner, Note, Docs, 12, clock);

    [Fact]
    public void Eligibility_needs_enough_sales_an_old_enough_account_and_a_clean_standing()
    {
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var old = now - TimeSpan.FromDays(60);

        StoreVerificationRules.EligibilityProblem(10, old, 0, false, now).ShouldBeNull();
        StoreVerificationRules.EligibilityProblem(9, old, 0, false, now).ShouldBe("store_verification.not_enough_sales");
        StoreVerificationRules.EligibilityProblem(50, now - TimeSpan.FromDays(29), 0, false, now).ShouldBe("store_verification.account_too_new");
        StoreVerificationRules.EligibilityProblem(50, now - TimeSpan.FromDays(30), 0, false, now).ShouldBeNull();
        StoreVerificationRules.EligibilityProblem(50, old, 1, false, now).ShouldBe("store_verification.account_standing");
        StoreVerificationRules.EligibilityProblem(50, old, 0, true, now).ShouldBe("store_verification.account_standing");
    }

    [Fact]
    public void An_application_starts_pending_with_a_trimmed_note_and_its_documents()
    {
        var clock = TestClock.AtEpoch();

        var application = StoreVerification.Apply(null, Owner, $"  {Note}  ", Docs, 12, clock);

        application.Status.ShouldBe(StoreVerificationStatus.Pending);
        application.Note.ShouldBe(Note);
        application.DocumentKeys.ShouldBe(Docs);
        application.SubmittedAt.ShouldBe(clock.UtcNow);
        application.CompletedSalesAtApplication.ShouldBe(12);
        application.IsVerified.ShouldBeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("too short")]
    public void A_note_that_is_too_short_is_refused(string note) =>
        CodeOf(() => StoreVerification.Apply(null, Owner, note, Docs, 12, TestClock.AtEpoch())).ShouldBe("store_verification.note_invalid");

    [Fact]
    public void A_note_that_is_too_long_or_has_control_characters_is_refused()
    {
        var clock = TestClock.AtEpoch();

        CodeOf(() => StoreVerification.Apply(null, Owner, new string('a', 1001), Docs, 12, clock)).ShouldBe("store_verification.note_invalid");
        CodeOf(() => StoreVerification.Apply(null, Owner, Note + "\u0007", Docs, 12, clock)).ShouldBe("store_verification.note_invalid");
    }

    [Fact]
    public void One_to_three_distinct_documents_are_required()
    {
        var clock = TestClock.AtEpoch();

        CodeOf(() => StoreVerification.Apply(null, Owner, Note, [], 12, clock)).ShouldBe("store_verification.documents_invalid");
        CodeOf(() => StoreVerification.Apply(null, Owner, Note, ["a", "b", "c", "d"], 12, clock)).ShouldBe("store_verification.documents_invalid");
        StoreVerification.Apply(null, Owner, Note, ["a", "a", "b"], 12, clock).DocumentKeys.Count.ShouldBe(2);
    }

    [Fact]
    public void A_pending_or_approved_store_cannot_apply_again()
    {
        var clock = TestClock.AtEpoch();
        var application = Pending(clock);

        CodeOf(() => StoreVerification.Apply(application, Owner, Note, Docs, 12, clock)).ShouldBe("store_verification.already_pending");

        application.Approve("staff", clock);
        CodeOf(() => StoreVerification.Apply(application, Owner, Note, Docs, 12, clock)).ShouldBe("store_verification.already_verified");
    }

    [Fact]
    public void Approving_marks_the_store_verified_and_records_who_and_when()
    {
        var clock = TestClock.AtEpoch();
        var application = Pending(clock);
        clock.Advance(TimeSpan.FromHours(3));

        application.Approve("staff-one", clock);

        application.Status.ShouldBe(StoreVerificationStatus.Approved);
        application.IsVerified.ShouldBeTrue();
        application.DecidedBy.ShouldBe("staff-one");
        application.DecidedAt.ShouldBe(clock.UtcNow);
        application.ReapplyAfter.ShouldBeNull();
    }

    [Fact]
    public void Rejecting_needs_a_reason_and_starts_the_thirty_day_wait()
    {
        var clock = TestClock.AtEpoch();
        var application = Pending(clock);

        CodeOf(() => application.Reject("staff", "  ", clock)).ShouldBe("store_verification.reason_invalid");
        CodeOf(() => application.Reject("staff", "abc", clock)).ShouldBe("store_verification.reason_invalid");
        application.Status.ShouldBe(StoreVerificationStatus.Pending);

        application.Reject("staff", "  Dokumen tidak terbaca  ", clock);

        application.Status.ShouldBe(StoreVerificationStatus.Rejected);
        application.DecisionReason.ShouldBe("Dokumen tidak terbaca");
        application.ReapplyAfter.ShouldBe(clock.UtcNow + TimeSpan.FromDays(30));
    }

    [Fact]
    public void A_rejected_store_may_apply_again_only_after_the_wait()
    {
        var clock = TestClock.AtEpoch();
        var rejected = Pending(clock);
        rejected.Reject("staff", "Dokumen tidak terbaca", clock);

        clock.Advance(TimeSpan.FromDays(29));
        CodeOf(() => StoreVerification.Apply(rejected, Owner, Note, Docs, 12, clock)).ShouldBe("store_verification.reapply_later");

        clock.Advance(TimeSpan.FromDays(1));
        var again = StoreVerification.Apply(rejected, Owner, Note, Docs, 12, clock);

        again.Status.ShouldBe(StoreVerificationStatus.Pending);
        again.DecisionReason.ShouldBeNull();
        again.ReapplyAfter.ShouldBeNull();
    }

    [Fact]
    public void Revoking_needs_an_approved_store_and_a_reason_and_starts_the_same_wait()
    {
        var clock = TestClock.AtEpoch();
        var application = Pending(clock);

        CodeOf(() => application.Revoke("staff", "Menjual barang palsu", clock)).ShouldBe("store_verification.wrong_state");

        application.Approve("staff", clock);
        CodeOf(() => application.Revoke("staff", "", clock)).ShouldBe("store_verification.reason_invalid");

        application.Revoke("staff", "Menjual barang palsu", clock);

        application.Status.ShouldBe(StoreVerificationStatus.Revoked);
        application.IsVerified.ShouldBeFalse();
        application.ReapplyAfter.ShouldBe(clock.UtcNow + TimeSpan.FromDays(30));
    }

    [Fact]
    public void A_decided_application_cannot_be_decided_again()
    {
        var clock = TestClock.AtEpoch();
        var application = Pending(clock);
        application.Approve("staff", clock);

        CodeOf(() => application.Approve("staff", clock)).ShouldBe("store_verification.wrong_state");
        CodeOf(() => application.Reject("staff", "Dokumen tidak terbaca", clock)).ShouldBe("store_verification.wrong_state");
    }

    [Fact]
    public void Rehydrating_keeps_every_field()
    {
        var at = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var stored = StoreVerification.Rehydrate(
            Owner, StoreVerificationStatus.Rejected, Note, Docs, at, 12, at.AddDays(1), "staff", "Dokumen tidak terbaca", at.AddDays(31), 4);

        stored.Status.ShouldBe(StoreVerificationStatus.Rejected);
        stored.DecidedBy.ShouldBe("staff");
        stored.DecisionReason.ShouldBe("Dokumen tidak terbaca");
        stored.ReapplyAfter.ShouldBe(at.AddDays(31));
        stored.Version.ShouldBe(4);
    }
}
