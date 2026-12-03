using Koleksi.Domain.Catalog;
using Koleksi.Domain.Common;
using Shouldly;

namespace Koleksi.Domain.Tests;

/// <summary>A listing carries the weight of one packed unit, because a courier prices by weight.</summary>
public sealed class ListingWeightTests
{
    private static Listing Draft(TestClock clock) => Listing.CreateDraft(
        "seller-sub", "cards", "PSA 10 Charizard", Money.FromRupiah(250_000), ListingFormat.FixedPrice, "PSA 10", "Medan", clock);

    [Fact]
    public void A_new_listing_starts_at_the_default_weight()
    {
        Draft(new TestClock(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero))).WeightGrams.ShouldBe(Listing.DefaultWeightGrams);
    }

    [Fact]
    public void The_weight_can_be_set_within_bounds()
    {
        var listing = Draft(new TestClock(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero)));

        listing.SetWeight(2_000, new TestClock(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero)));
        listing.WeightGrams.ShouldBe(2_000);

        listing.SetWeight(Listing.MaxWeightGrams, new TestClock(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero)));
        listing.WeightGrams.ShouldBe(Listing.MaxWeightGrams);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(Listing.MaxWeightGrams + 1)]
    public void A_weight_outside_the_bounds_is_refused(int grams)
    {
        var listing = Draft(new TestClock(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero)));

        var refusal = Should.Throw<DomainException>(() => listing.SetWeight(grams, new TestClock(new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero))));

        refusal.Code.ShouldBe("listing.invalid_weight");
        listing.WeightGrams.ShouldBe(Listing.DefaultWeightGrams);
    }

    [Fact]
    public void A_row_stored_without_a_weight_reads_as_the_default()
    {
        var listing = Listing.Rehydrate(
            "id", "seller-sub", "cards", "Title", string.Empty, Money.FromRupiah(1_000), ListingFormat.FixedPrice, ListingStatus.Active,
            "PSA 10", "Medan", [], new Dictionary<string, string>(), 0, 0, null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, 1);

        listing.WeightGrams.ShouldBe(Listing.DefaultWeightGrams);
    }
}
