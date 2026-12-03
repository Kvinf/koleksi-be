using System.Collections.Concurrent;
using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Orders;

namespace Koleksi.Infrastructure.Delivery;

/// <summary>
/// Biteship's live price for each of our couriers on a route, for a parcel of a given weight and value.
/// </summary>
/// <remarks>
/// <para>
/// Fail-open by design: if Biteship cannot answer, the answer is "not known" and the flat table prices the order. Blocking
/// checkout on a third party's outage would cost sales.
/// </para>
/// <para>
/// A quote is remembered 10 minutes per route, weight and value (an unknown answer, 1 minute), per Lambda instance, with the
/// map capped. The same inputs therefore give the same price on the courier list and again when the order is placed, so the
/// buyer is not charged a figure other than the one they saw. Cost: a rates call is billed per request on Biteship's live plans.
/// </para>
/// </remarks>
internal sealed class BiteshipCourierRates(BiteshipClient client, TimeProvider time) : ICourierRates
{
    private static readonly TimeSpan KnownFor = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(1);
    private const int MaxEntries = 2_000;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, IReadOnlyDictionary<string, CourierRate>? Rates)> cache =
        new(StringComparer.Ordinal);

    public async Task<IReadOnlyDictionary<string, CourierRate>?> QuoteAsync(
        string originPostalCode, string destinationPostalCode, int weightGrams, long itemValueRupiah, CancellationToken ct)
    {
        var key = $"{originPostalCode}>{destinationPostalCode}|{weightGrams}|{itemValueRupiah}";
        var now = time.GetUtcNow();
        if (cache.TryGetValue(key, out var hit) && hit.Expires > now)
        {
            return hit.Rates;
        }

        IReadOnlyDictionary<string, CourierRate>? rates;
        try
        {
            var asked = BiteshipShipmentBooker.Couriers.Values.Select(courier => courier.Company).Distinct().ToList();
            var quoted = await client.GetRatesAsync(
                originPostalCode, destinationPostalCode, weightGrams, itemValueRupiah, asked, ct).ConfigureAwait(false);
            rates = quoted is null ? null : Pick(quoted);
        }
        catch (ShipmentBookingException)
        {
            rates = null;
        }

        if (cache.Count >= MaxEntries)
        {
            cache.Clear();
        }

        cache[key] = (now + (rates is null ? UnknownFor : KnownFor), rates);
        return rates;
    }

    /// <summary>One price per courier of ours: the service the booker actually books (for example JNE REG), never a dearer one.</summary>
    private static Dictionary<string, CourierRate> Pick(IReadOnlyList<BiteshipRate> quoted)
    {
        var picked = new Dictionary<string, CourierRate>(StringComparer.Ordinal);
        foreach (var (code, (company, type)) in BiteshipShipmentBooker.Couriers)
        {
            var match = quoted.FirstOrDefault(rate =>
                string.Equals(rate.Company, company, StringComparison.OrdinalIgnoreCase)
                && string.Equals(rate.Service, type, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                continue;
            }

            var name = FlatRateCouriers.Find(code)?.ServiceName ?? match.ServiceName ?? code;
            picked[code] = new CourierRate(name, match.Price, Math.Max(match.Days, 1));
        }

        return picked;
    }
}
