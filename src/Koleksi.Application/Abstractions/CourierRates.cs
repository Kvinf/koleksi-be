namespace Koleksi.Application.Abstractions;

/// <summary>What one courier charges, and how long it takes, for one parcel on one route.</summary>
/// <param name="ServiceName">The label shown to the buyer, for example "JNE REG".</param>
/// <param name="CostRupiah">The shipping charge in whole rupiah.</param>
/// <param name="EstimatedDays">The slowest delivery time the courier quotes, in days; at least 1.</param>
public sealed record CourierRate(string ServiceName, long CostRupiah, int EstimatedDays);

/// <summary>
/// Live shipping prices between two postal codes for a parcel of a given weight, so the buyer is charged what the courier
/// will bill the seller rather than a fixed table.
/// </summary>
public interface ICourierRates
{
    /// <summary>
    /// Our courier codes (<c>jne</c>, <c>sicepat</c>, ...) mapped to their price for this parcel. A courier that does not
    /// serve the route is absent. <c>null</c> means "not known" (no aggregator is configured, or it could not be asked): the
    /// caller then falls back to the flat table rather than blocking a sale on an outage.
    /// </summary>
    Task<IReadOnlyDictionary<string, CourierRate>?> QuoteAsync(
        string originPostalCode, string destinationPostalCode, int weightGrams, long itemValueRupiah, CancellationToken ct);
}

/// <summary>The stand-in for a stage with no aggregator: nothing is quoted, so the flat table prices the order.</summary>
public sealed class NoCourierRates : ICourierRates
{
    public Task<IReadOnlyDictionary<string, CourierRate>?> QuoteAsync(
        string originPostalCode, string destinationPostalCode, int weightGrams, long itemValueRupiah, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, CourierRate>?>(null);
}
