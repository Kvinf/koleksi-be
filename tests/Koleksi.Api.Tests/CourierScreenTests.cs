using Koleksi.Api.Tests.Fakes;
using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Orders;
using Koleksi.Domain.Common;
using Koleksi.Domain.Users;
using Shouldly;

namespace Koleksi.Api.Tests;

/// <summary>Couriers a buyer is offered are narrowed to the ones that serve the seller's area, and never block a sale when nothing is known.</summary>
public sealed class CourierScreenTests
{
    private sealed class StubAvailability(IReadOnlySet<string>? served) : ICourierAvailability
    {
        public string? Origin { get; private set; }

        public Task<IReadOnlySet<string>?> AvailableAsync(string origin, string destination, CancellationToken ct)
        {
            Origin = origin;
            return Task.FromResult(served);
        }
    }

    private sealed class StubRates(IReadOnlyDictionary<string, CourierRate>? quoted) : ICourierRates
    {
        public (string Origin, string Destination, int Grams, long Value)? Asked { get; private set; }

        public Task<IReadOnlyDictionary<string, CourierRate>?> QuoteAsync(
            string origin, string destination, int weightGrams, long itemValueRupiah, CancellationToken ct)
        {
            Asked = (origin, destination, weightGrams, itemValueRupiah);
            return Task.FromResult(quoted);
        }
    }

    private static async Task<(CourierScreen Screen, StubAvailability Stub)> BuildAsync(
        IReadOnlySet<string>? served, bool withAddress = true, ICourierRates? rates = null)
    {
        var clock = new MutableClock();
        var profiles = new FakeProfileRepository();
        var profile = UserProfile.CreateEmpty("seller-1", clock);
        if (withAddress)
        {
            profile.UpdateDetails(
                "Penjual Uji",
                [
                    new Address("a1", "Toko", "Penjual Uji", "082222222222", "Jl. Dago 9", "Bandung", "Jawa Barat", "40135", false),
                    new Address("a2", "Gudang", "Penjual Uji", "081111111111", "Jl. Braga 5", "Bandung", "Jawa Barat", "40111", true),
                ],
                clock);
        }

        await profiles.AddAsync(profile, CancellationToken.None);
        var stub = new StubAvailability(served);
        return (new CourierScreen(profiles, stub, rates ?? new NoCourierRates()), stub);
    }

    [Fact]
    public async Task The_buyer_is_charged_the_live_quote_for_the_parcels_weight()
    {
        var rates = new StubRates(new Dictionary<string, CourierRate> { ["jne"] = new("JNE REG", 18_000, 2) });
        var (screen, _) = await BuildAsync(served: null, rates: rates);

        var courier = await screen.PriceAsync("seller-1", "20232", "jne", 2_000, 250_000, CancellationToken.None);

        courier.Cost.Rupiah.ShouldBe(18_000);
        courier.EstimatedDays.ShouldBe(2);
        courier.PricedForGrams.ShouldBe(2_000);
        rates.Asked.ShouldBe(("40111", "20232", 2_000, 250_000L)); // from the seller's default address
    }

    [Fact]
    public async Task The_flat_table_prices_the_order_when_no_quote_is_available()
    {
        var (screen, _) = await BuildAsync(served: null, rates: new StubRates(quoted: null));

        var courier = await screen.PriceAsync("seller-1", "20232", "jne", 2_000, 250_000, CancellationToken.None);

        courier.Cost.Rupiah.ShouldBe(15_000);
        courier.PricedForGrams.ShouldBe(0);
    }

    [Fact]
    public async Task The_flat_table_prices_a_courier_the_quote_does_not_cover()
    {
        var rates = new StubRates(new Dictionary<string, CourierRate> { ["jne"] = new("JNE REG", 18_000, 2) });
        var (screen, _) = await BuildAsync(served: null, rates: rates);

        var courier = await screen.PriceAsync("seller-1", "20232", "gosend", 2_000, 250_000, CancellationToken.None);

        courier.Cost.Rupiah.ShouldBe(20_000);
    }

    [Fact]
    public async Task A_courier_we_do_not_offer_cannot_be_priced()
    {
        var (screen, _) = await BuildAsync(served: null);

        var refusal = await Should.ThrowAsync<DomainException>(
            () => screen.PriceAsync("seller-1", "20232", "pigeon", 1_000, 100_000, CancellationToken.None));

        refusal.Code.ShouldBe("order.invalid_courier");
    }

    [Fact]
    public async Task Offers_only_the_served_couriers_plus_the_unscreened_instant_one()
    {
        var (screen, stub) = await BuildAsync(new HashSet<string> { "jne", "sicepat" });

        var offered = await screen.AvailableAsync("seller-1", "40111", CancellationToken.None);

        offered.ShouldNotBeNull();
        offered.OrderBy(code => code).ShouldBe(["gosend", "jne", "sicepat"]);
        stub.Origin.ShouldBe("40111"); // the seller's default address, not the first one saved
    }

    [Fact]
    public async Task Nothing_is_screened_when_the_aggregator_does_not_know()
    {
        var (screen, _) = await BuildAsync(served: null);

        (await screen.AvailableAsync("seller-1", "40111", CancellationToken.None)).ShouldBeNull();
        await screen.EnsureAvailableAsync("seller-1", "40111", "jnt", CancellationToken.None);
    }

    [Fact]
    public async Task A_seller_without_an_address_is_not_screened()
    {
        var (screen, _) = await BuildAsync(new HashSet<string> { "jne" }, withAddress: false);

        (await screen.AvailableAsync("seller-1", "40111", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task An_unserved_courier_is_refused_with_its_own_code()
    {
        var (screen, _) = await BuildAsync(new HashSet<string> { "jne" });

        var refusal = await Should.ThrowAsync<DomainException>(
            () => screen.EnsureAvailableAsync("seller-1", "40111", "anteraja", CancellationToken.None));

        refusal.Code.ShouldBe("order.courier_unavailable");
        await screen.EnsureAvailableAsync("seller-1", "40111", "jne", CancellationToken.None);
    }
}
