using Koleksi.Domain.Common;
using Koleksi.Domain.Users;
using Koleksi.Infrastructure.Persistence;
using Shouldly;

namespace Koleksi.Infrastructure.Tests;

/// <summary>The staff queue of identity submissions lives on the profile item itself: present while pending, absent otherwise.</summary>
public sealed class ProfileIdQueueTests
{
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 11, 27, 3, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public void A_pending_submission_is_queued_and_a_decision_takes_it_out()
    {
        var clock = new FixedClock();
        var profile = UserProfile.CreateEmpty("seller-1", clock);

        ProfileItem.ToItem(profile).ContainsKey(DynamoTable.AuctionEndPk).ShouldBeFalse();

        profile.SubmitIdVerification("identity/seller-1/ktp.jpg", "Budi Santoso", clock);
        var queued = ProfileItem.ToItem(profile);
        queued[DynamoTable.AuctionEndPk].S.ShouldBe(DynamoTable.IdVerificationQueuePkValue());
        queued[DynamoTable.AuctionEndSk].S.ShouldEndWith("#seller-1");

        profile.ApproveIdVerification(clock);
        ProfileItem.ToItem(profile).ContainsKey(DynamoTable.AuctionEndPk).ShouldBeFalse();
        ProfileItem.ToItem(profile).ContainsKey(DynamoTable.AuctionEndSk).ShouldBeFalse();
    }

    [Fact]
    public void The_queue_prefix_is_not_the_one_any_other_queue_uses()
    {
        DynamoTable.IdVerificationQueuePkValue().ShouldNotBe(DynamoTable.StoreVerificationQueuePkValue("Pending"));
        DynamoTable.IdVerificationQueuePkValue().ShouldStartWith("IDVERIF#");
    }

    [Fact]
    public void The_name_on_the_card_and_the_bank_check_survive_a_round_trip()
    {
        var clock = new FixedClock();
        var profile = UserProfile.CreateEmpty("seller-2", clock);
        profile.SubmitIdVerification("identity/seller-2/ktp.jpg", "Budi Santoso", clock);

        var back = ProfileItem.ToDomain(ProfileItem.ToItem(profile));

        back.IdName.ShouldBe("Budi Santoso");
        back.IdDocumentKey.ShouldBe("identity/seller-2/ktp.jpg");
        back.IdVerificationStatus.ShouldBe(IdVerificationStatus.Pending);
    }
}
