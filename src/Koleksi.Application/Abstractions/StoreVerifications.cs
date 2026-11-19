using Koleksi.Domain.Admin;
using Koleksi.Domain.Stores;

namespace Koleksi.Application.Abstractions;

/// <summary>Stores each store's verification application, and the staff queues built from them.</summary>
public interface IStoreVerificationRepository
{
    /// <summary>A store's application, or <c>null</c> if it never applied.</summary>
    Task<StoreVerification?> FindAsync(string userId, CancellationToken ct);

    /// <summary>
    /// Saves an application a seller submitted. <paramref name="expectedVersion"/> <c>0</c> means "must not exist yet"; otherwise
    /// the stored application must still be at that version.
    /// </summary>
    /// <exception cref="ConcurrencyConflictException">Another write got there first.</exception>
    Task SubmitAsync(StoreVerification application, long expectedVersion, CancellationToken ct);

    /// <summary>
    /// Saves a staff decision and its audit entry in one transaction, conditional on the version staff read.
    /// </summary>
    /// <exception cref="ConcurrencyConflictException">The application changed since staff opened it.</exception>
    Task DecideAsync(StoreVerification application, long expectedVersion, AuditEntry audit, CancellationToken ct);

    /// <summary>Applications in one state, newest first, for the staff queue. One indexed read, never a scan.</summary>
    Task<IReadOnlyList<StoreVerification>> ListByStatusAsync(StoreVerificationStatus status, int limit, CancellationToken ct);
}
