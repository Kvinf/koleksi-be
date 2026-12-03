using System.Collections.Concurrent;
using Koleksi.Application.Abstractions;

namespace Koleksi.Infrastructure.Delivery;

/// <summary>
/// Which of our couriers Biteship quotes between two postal codes, remembered per route so a busy route costs one rates call.
/// </summary>
/// <remarks>
/// <para>
/// Fail-open by design: if Biteship cannot answer, the answer is "not known" and every courier stays on offer. Blocking checkout
/// on a third party's outage would cost sales; the seller's booking is refused with its own message if the courier truly cannot go.
/// </para>
/// <para>
/// Cost: a rates call is billed per request on Biteship's live plans (about Rp5, sandbox unconfirmed). A known answer is kept
/// 12 hours, an unknown one 1 minute, per Lambda instance, and the map is capped so it cannot grow without bound.
/// </para>
/// </remarks>
internal sealed class BiteshipCourierAvailability(BiteshipClient client, TimeProvider time) : ICourierAvailability
{
    private static readonly TimeSpan KnownFor = TimeSpan.FromHours(12);
    private static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(1);
    private const int MaxRoutes = 2_000;

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, IReadOnlySet<string>? Served)> cache = new(StringComparer.Ordinal);

    public async Task<IReadOnlySet<string>?> AvailableAsync(string originPostalCode, string destinationPostalCode, CancellationToken ct)
    {
        var key = $"{originPostalCode}>{destinationPostalCode}";
        var now = time.GetUtcNow();
        if (cache.TryGetValue(key, out var hit) && hit.Expires > now)
        {
            return hit.Served;
        }

        IReadOnlySet<string>? companies;
        try
        {
            var asked = BiteshipShipmentBooker.Couriers.Values.Select(courier => courier.Company).Distinct().ToList();
            companies = await client.GetServedCompaniesAsync(originPostalCode, destinationPostalCode, asked, ct).ConfigureAwait(false);
        }
        catch (ShipmentBookingException)
        {
            companies = null;
        }

        IReadOnlySet<string>? ours = companies is null
            ? null
            : BiteshipShipmentBooker.Couriers
                .Where(pair => companies.Contains(pair.Value.Company))
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);

        if (cache.Count >= MaxRoutes)
        {
            cache.Clear();
        }

        cache[key] = (now + (ours is null ? UnknownFor : KnownFor), ours);
        return ours;
    }
}
