using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Stores;
using Shouldly;

namespace Koleksi.Infrastructure.IntegrationTests;

/// <summary><c>DynamoStoreVerificationRepository</c> against a real table: the version conditions and the per-state staff queues.</summary>
public sealed class StoreVerificationRepositoryTests : DynamoTestBase
{
    private const string Note = "Toko kartu Pokemon sejak 2019, punya toko fisik di Bandung.";

    private static string NewOwner() => $"owner-{Guid.NewGuid():N}";

    private static StoreVerification NewApplication(string owner, StoreVerification? existing = null) =>
        StoreVerification.Apply(existing, owner, Note, [$"storedocs/{owner}/a.jpg", $"storedocs/{owner}/b.jpg"], 14, Fixtures.Clock);

    private static AuditEntry Audit(string owner, string action) =>
        AuditEntry.Create(Fixtures.Clock, "staff-1", "alice", action, AuditTargets.StoreVerification, owner, "req-1");

    [DynamoLocalFact]
    public async Task An_application_survives_the_round_trip()
    {
        var owner = NewOwner();

        await Table.StoreVerifications.SubmitAsync(NewApplication(owner), 0, Ct);

        var stored = (await Table.StoreVerifications.FindAsync(owner, Ct))!;
        stored.Status.ShouldBe(StoreVerificationStatus.Pending);
        stored.Note.ShouldBe(Note);
        stored.DocumentKeys.ShouldBe([$"storedocs/{owner}/a.jpg", $"storedocs/{owner}/b.jpg"]);
        stored.CompletedSalesAtApplication.ShouldBe(14);
        stored.DecidedAt.ShouldBeNull();
        stored.Version.ShouldBe(1);
        (await Table.StoreVerifications.FindAsync(NewOwner(), Ct)).ShouldBeNull();
    }

    [DynamoLocalFact]
    public async Task A_second_first_submission_is_refused()
    {
        var owner = NewOwner();
        await Table.StoreVerifications.SubmitAsync(NewApplication(owner), 0, Ct);

        await Should.ThrowAsync<ConcurrencyConflictException>(() => Table.StoreVerifications.SubmitAsync(NewApplication(owner), 0, Ct));
    }

    [DynamoLocalFact]
    public async Task Pending_applications_are_in_the_pending_queue_and_move_to_the_decided_one()
    {
        var owner = NewOwner();
        await Table.StoreVerifications.SubmitAsync(NewApplication(owner), 0, Ct);
        (await Table.StoreVerifications.ListByStatusAsync(StoreVerificationStatus.Pending, 200, Ct)).ShouldContain(a => a.UserId == owner);

        var application = (await Table.StoreVerifications.FindAsync(owner, Ct))!;
        var version = application.Version;
        application.Approve("alice", Fixtures.Clock);
        await Table.StoreVerifications.DecideAsync(application, version, Audit(owner, AuditActions.StoreVerificationApproved), Ct);

        (await Table.StoreVerifications.ListByStatusAsync(StoreVerificationStatus.Pending, 200, Ct)).ShouldNotContain(a => a.UserId == owner);
        var approved = (await Table.StoreVerifications.ListByStatusAsync(StoreVerificationStatus.Approved, 200, Ct)).Single(a => a.UserId == owner);
        approved.IsVerified.ShouldBeTrue();
        approved.DecidedBy.ShouldBe("alice");
        approved.Version.ShouldBe(2);
    }

    [DynamoLocalFact]
    public async Task A_decision_made_on_a_stale_read_is_refused_and_writes_no_audit_entry()
    {
        var owner = NewOwner();
        await Table.StoreVerifications.SubmitAsync(NewApplication(owner), 0, Ct);
        var first = (await Table.StoreVerifications.FindAsync(owner, Ct))!;
        var second = (await Table.StoreVerifications.FindAsync(owner, Ct))!;

        var version = first.Version;
        first.Reject("alice", "Dokumen tidak terbaca.", Fixtures.Clock);
        await Table.StoreVerifications.DecideAsync(first, version, Audit(owner, AuditActions.StoreVerificationRejected), Ct);

        var staleVersion = second.Version;
        second.Approve("bob", Fixtures.Clock);
        await Should.ThrowAsync<ConcurrencyConflictException>(
            () => Table.StoreVerifications.DecideAsync(second, staleVersion, Audit(owner, AuditActions.StoreVerificationApproved), Ct));

        (await Table.StoreVerifications.FindAsync(owner, Ct))!.Status.ShouldBe(StoreVerificationStatus.Rejected);
    }

    [DynamoLocalFact]
    public async Task Applying_again_after_a_rejection_replaces_the_record_and_leaves_the_old_queue()
    {
        var owner = NewOwner();
        await Table.StoreVerifications.SubmitAsync(NewApplication(owner), 0, Ct);
        var rejected = (await Table.StoreVerifications.FindAsync(owner, Ct))!;
        var version = rejected.Version;
        rejected.Reject("alice", "Dokumen tidak terbaca.", Fixtures.Clock);
        await Table.StoreVerifications.DecideAsync(rejected, version, Audit(owner, AuditActions.StoreVerificationRejected), Ct);
        (await Table.StoreVerifications.ListByStatusAsync(StoreVerificationStatus.Rejected, 200, Ct)).ShouldContain(a => a.UserId == owner);

        var rejectedNow = (await Table.StoreVerifications.FindAsync(owner, Ct))!;
        var later = new FixedLaterClock(Fixtures.Clock.UtcNow + TimeSpan.FromDays(31));
        var again = StoreVerification.Apply(rejectedNow, owner, Note, [$"storedocs/{owner}/c.jpg"], 15, later);
        await Table.StoreVerifications.SubmitAsync(again, rejectedNow.Version, Ct);

        (await Table.StoreVerifications.ListByStatusAsync(StoreVerificationStatus.Rejected, 200, Ct)).ShouldNotContain(a => a.UserId == owner);
        var pending = (await Table.StoreVerifications.ListByStatusAsync(StoreVerificationStatus.Pending, 200, Ct)).Single(a => a.UserId == owner);
        pending.DecisionReason.ShouldBeNull();
        pending.ReapplyAfter.ShouldBeNull();
        pending.DocumentKeys.ShouldBe([$"storedocs/{owner}/c.jpg"]);
    }

    private sealed class FixedLaterClock(DateTimeOffset now) : Koleksi.Domain.Common.IClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }
}
