using Koleksi.Domain.Common;
using Koleksi.Domain.Notifications;
using Koleksi.Domain.Offers;
using Shouldly;

namespace Koleksi.Domain.Tests;

public sealed class NotificationRulesTests
{
    private const string Buyer = "buyer-sub";
    private const string Seller = "seller-sub";

    [Theory]
    [InlineData(OfferParty.Seller, OfferStatus.Pending, true)]
    [InlineData(OfferParty.Seller, OfferStatus.Accepted, true)]
    [InlineData(OfferParty.Seller, OfferStatus.Declined, true)]
    [InlineData(OfferParty.Seller, OfferStatus.Withdrawn, true)]
    [InlineData(OfferParty.Seller, OfferStatus.Countered, false)]
    [InlineData(OfferParty.Buyer, OfferStatus.Countered, true)]
    [InlineData(OfferParty.Buyer, OfferStatus.Accepted, true)]
    [InlineData(OfferParty.Buyer, OfferStatus.Declined, true)]
    [InlineData(OfferParty.Buyer, OfferStatus.Pending, false)]
    [InlineData(OfferParty.Buyer, OfferStatus.Withdrawn, false)]
    public void Each_side_only_hears_about_the_other_sides_move(OfferParty recipient, OfferStatus status, bool news) =>
        NotificationRules.IsOfferNews(recipient, status).ShouldBe(news);

    [Fact]
    public void An_offer_row_names_the_other_party_and_carries_the_amounts()
    {
        var clock = TestClock.AtEpoch();
        var offer = Offer.Create("L1", Buyer, Seller, Money.FromRupiah(1_500_000), Money.FromRupiah(2_000_000), null, null, clock, "rangga", "toko-kartu");
        offer.Counter(Money.FromRupiah(1_800_000), Seller, clock);

        var row = Notification.ForOffer(offer, OfferParty.Buyer, "Charizard PSA 10", clock.UtcNow)!;

        row.UserId.ShouldBe(Buyer);
        row.Actor.ShouldBe("toko-kartu");
        row.OfferStatus.ShouldBe(OfferStatus.Countered);
        row.AmountRupiah.ShouldBe(1_500_000);
        row.CounterAmountRupiah.ShouldBe(1_800_000);
        row.Href.ShouldBe(NotificationRules.OffersHref);
        Notification.ForOffer(offer, OfferParty.Seller, "Charizard PSA 10", clock.UtcNow).ShouldBeNull("the seller made the counter");
    }

    [Fact]
    public void A_chat_row_gathers_messages_only_while_unread_recent_and_about_the_same_conversation()
    {
        var start = TestClock.AtEpoch().UtcNow;
        var row = Notification.ForChat(Seller, "C1", "rangga", "Charizard", "Halo", start);

        NotificationRules.CanGather(row, "C1", start.AddMinutes(10)).ShouldBeTrue();
        NotificationRules.CanGather(row, "C2", start.AddMinutes(10)).ShouldBeFalse();
        NotificationRules.CanGather(row, "C1", start + NotificationRules.ChatGatherWindow + TimeSpan.FromSeconds(1)).ShouldBeFalse();

        var read = Notification.Rehydrate(
            row.Id, row.UserId, row.Kind, row.SubjectId, row.Href, row.Actor, row.Title, null, null, null, null,
            row.Preview, row.Count, row.CreatedAt, row.UpdatedAt, start.AddMinutes(1));
        NotificationRules.CanGather(read, "C1", start.AddMinutes(2)).ShouldBeFalse();
    }

    [Fact]
    public void A_preview_is_one_line_and_cut_without_splitting_an_emoji()
    {
        NotificationRules.Preview("  Halo\n\nkak   ada?  ").ShouldBe("Halo kak ada?");
        NotificationRules.Preview(null).ShouldBe(string.Empty);

        var longText = new string('a', NotificationRules.PreviewMaxLength - 2) + "😀😀😀";
        var cut = NotificationRules.Preview(longText);
        cut.Length.ShouldBeLessThanOrEqualTo(NotificationRules.PreviewMaxLength);
        cut.ShouldEndWith("…");
        char.IsHighSurrogate(cut[^2]).ShouldBeFalse();
    }

    [Fact]
    public void Rows_are_time_ordered_by_id()
    {
        var start = TestClock.AtEpoch().UtcNow;
        var older = Notification.ForChat(Seller, "C1", "a", "t", "x", start);
        var newer = Notification.ForChat(Seller, "C1", "a", "t", "x", start.AddSeconds(1));

        string.CompareOrdinal(newer.Id, older.Id).ShouldBeGreaterThan(0);
    }
}
