using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;

namespace Koleksi.Application.Features.Orders;

/// <summary>
/// Screens the couriers a buyer may pick by what the seller can actually book from where they ship.
/// </summary>
/// <remarks>
/// The route's origin is the seller's default saved address (else their first). A seller with no address, an unknown answer
/// from the aggregator, or an instant courier the aggregator cannot book anyway (GoSend) is never screened out: the screen
/// narrows the list when it knows, and stays out of the way when it does not.
/// </remarks>
public sealed class CourierScreen(IProfileRepository profiles, ICourierAvailability availability, ICourierRates rates)
{
    /// <summary>Codes the aggregator is never asked about; the seller books these by hand, so they stay on offer.</summary>
    private static readonly HashSet<string> Unscreened = new(StringComparer.Ordinal) { "gosend" };

    /// <summary>
    /// The courier codes to offer this buyer. <c>null</c> when every courier stays on offer (nothing is known).
    /// </summary>
    public async Task<IReadOnlySet<string>?> AvailableAsync(string sellerId, string destinationPostalCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destinationPostalCode))
        {
            return null;
        }

        var originPostalCode = await OriginPostalCodeAsync(sellerId, ct).ConfigureAwait(false);
        if (originPostalCode is null)
        {
            return null;
        }

        var served = await availability.AvailableAsync(originPostalCode, destinationPostalCode.Trim(), ct).ConfigureAwait(false);
        if (served is null)
        {
            return null;
        }

        var offered = new HashSet<string>(served, StringComparer.Ordinal);
        offered.UnionWith(Unscreened);
        return offered;
    }

    /// <summary>
    /// What each courier charges for this parcel from the seller's address to the buyer's, quoted live. <c>null</c> when it
    /// is not known (no aggregator, the seller has no address, or the aggregator could not answer): the flat table then
    /// prices the order. A courier missing from a known answer does not serve the route.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, CourierRate>?> QuoteAsync(
        string sellerId, string destinationPostalCode, int weightGrams, long itemValueRupiah, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destinationPostalCode) || weightGrams < 1)
        {
            return null;
        }

        var originPostalCode = await OriginPostalCodeAsync(sellerId, ct).ConfigureAwait(false);
        return originPostalCode is null
            ? null
            : await rates.QuoteAsync(originPostalCode, destinationPostalCode.Trim(), weightGrams, itemValueRupiah, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The courier as the buyer will be charged for it: the live quote when there is one, else the flat table's figure. The
    /// weight it was priced for rides along so the seller's shipping form can start from it.
    /// </summary>
    /// <exception cref="DomainException"><c>order.invalid_courier</c>: not a courier we offer.</exception>
    public async Task<CourierSelection> PriceAsync(
        string sellerId, string destinationPostalCode, string courierCode, int weightGrams, long itemValueRupiah, CancellationToken ct)
    {
        var flat = FlatRateCouriers.Find(courierCode)
            ?? throw DomainException.For("order.invalid_courier", "Choose a courier from the list.");

        var quotes = await QuoteAsync(sellerId, destinationPostalCode, weightGrams, itemValueRupiah, ct).ConfigureAwait(false);
        return quotes is not null && quotes.TryGetValue(courierCode, out var quote)
            ? new CourierSelection(courierCode, quote.ServiceName, Money.FromRupiah(quote.CostRupiah), quote.EstimatedDays, weightGrams)
            : flat;
    }

    /// <summary>The postal code the seller ships from: their default saved address, else their first. <c>null</c> when they have none.</summary>
    private async Task<string?> OriginPostalCodeAsync(string sellerId, CancellationToken ct)
    {
        var profile = await profiles.FindAsync(sellerId, ct).ConfigureAwait(false);
        var addresses = profile?.Addresses ?? [];
        if (addresses.Count == 0)
        {
            return null;
        }

        var origin = addresses.FirstOrDefault(candidate => candidate.IsDefault);
        if (string.IsNullOrEmpty(origin.Id))
        {
            origin = addresses[0];
        }

        return origin.PostalCode;
    }

    /// <exception cref="DomainException"><c>order.courier_unavailable</c>: the courier does not serve the seller's region to this address.</exception>
    public async Task EnsureAvailableAsync(string sellerId, string destinationPostalCode, string courierCode, CancellationToken ct)
    {
        var offered = await AvailableAsync(sellerId, destinationPostalCode, ct).ConfigureAwait(false);
        if (offered is not null && !offered.Contains(courierCode))
        {
            throw DomainException.For(
                "order.courier_unavailable", "This courier does not deliver from the seller's area to this address. Choose another.");
        }
    }
}
