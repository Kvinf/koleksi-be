namespace Koleksi.Application.Abstractions;

/// <summary>
/// Which of our couriers can carry a parcel between two postal codes, so a buyer is never offered one the seller
/// could not book from where they ship.
/// </summary>
public interface ICourierAvailability
{
    /// <summary>
    /// Our courier codes (<c>jne</c>, <c>sicepat</c>, ...) that serve the route. <c>null</c> means "not known" (no aggregator is
    /// configured, or it could not be asked): the caller then offers every courier rather than blocking a sale on an outage.
    /// </summary>
    Task<IReadOnlySet<string>?> AvailableAsync(string originPostalCode, string destinationPostalCode, CancellationToken ct);
}

/// <summary>The stand-in for a stage with no aggregator: nothing is known, so nothing is screened.</summary>
public sealed class NoCourierScreening : ICourierAvailability
{
    public Task<IReadOnlySet<string>?> AvailableAsync(string originPostalCode, string destinationPostalCode, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>?>(null);
}
