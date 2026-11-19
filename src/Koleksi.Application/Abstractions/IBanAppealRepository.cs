using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;

namespace Koleksi.Application.Abstractions;

/// <summary>Stores ban appeals, and the staff queues built from them.</summary>
public interface IBanAppealRepository
{
    /// <summary>The appeal against one ban, or <c>null</c> when none was filed.</summary>
    Task<BanAppeal?> FindAsync(string userId, DateTimeOffset bannedAt, CancellationToken ct);

    /// <summary>Stores a new appeal. Returns <c>false</c> when one already exists for that ban.</summary>
    Task<bool> FileAsync(BanAppeal appeal, CancellationToken ct);

    /// <summary>
    /// Saves staff's decision and its audit entry in one transaction, conditional on the version staff read.
    /// </summary>
    /// <exception cref="ConcurrencyConflictException">The appeal changed since staff opened it.</exception>
    Task DecideAsync(BanAppeal appeal, long expectedVersion, AuditEntry audit, CancellationToken ct);

    /// <summary>Appeals still waiting (<paramref name="open"/>) or already decided, newest first. One indexed read, never a scan.</summary>
    Task<IReadOnlyList<BanAppeal>> ListAsync(bool open, int limit, CancellationToken ct);
}
