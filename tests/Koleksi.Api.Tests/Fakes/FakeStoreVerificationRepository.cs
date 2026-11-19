using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Stores;

namespace Koleksi.Api.Tests.Fakes;

/// <summary>
/// In-memory store verification applications. Enforces the same version conditions the real repository does, and hands a
/// decision's audit entry to a callback so a test sees the change and its entry land together.
/// </summary>
public sealed class FakeStoreVerificationRepository(Action<AuditEntry>? onAudit = null) : FakeAdapter, IStoreVerificationRepository
{
    private readonly Dictionary<string, StoreVerification> _byUser = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public void Seed(StoreVerification application)
    {
        lock (_gate)
        {
            _byUser[application.UserId] = application;
        }
    }

    public Task<StoreVerification?> FindAsync(string userId, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_gate)
        {
            return Task.FromResult(_byUser.GetValueOrDefault(userId));
        }
    }

    public Task SubmitAsync(StoreVerification application, long expectedVersion, CancellationToken ct)
    {
        ThrowIfFailing();
        Write(application, expectedVersion);
        return Task.CompletedTask;
    }

    public Task DecideAsync(StoreVerification application, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        ThrowIfFailing();
        Write(application, expectedVersion);
        onAudit?.Invoke(audit);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoreVerification>> ListByStatusAsync(StoreVerificationStatus status, int limit, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_gate)
        {
            IReadOnlyList<StoreVerification> items =
            [
                .. _byUser.Values
                    .Where(a => a.Status == status)
                    .OrderByDescending(a => a.DecidedAt ?? a.SubmittedAt)
                    .Take(limit),
            ];
            return Task.FromResult(items);
        }
    }

    private void Write(StoreVerification application, long expectedVersion)
    {
        lock (_gate)
        {
            var stored = _byUser.GetValueOrDefault(application.UserId);
            if ((stored?.Version ?? 0) != expectedVersion)
            {
                throw new ConcurrencyConflictException($"The application of '{application.UserId}' changed since it was read.");
            }

            // Stored at the next version, like the real item, so a second write that still holds the old one is refused.
            _byUser[application.UserId] = StoreVerification.Rehydrate(
                application.UserId, application.Status, application.Note, application.DocumentKeys, application.SubmittedAt,
                application.CompletedSalesAtApplication, application.DecidedAt, application.DecidedBy, application.DecisionReason,
                application.ReapplyAfter, expectedVersion + 1);
        }
    }
}

/// <summary>Signs nothing: returns a recognisable link for a private-document key and <c>null</c> for any other key.</summary>
public sealed class FakePrivateDocumentLinks : IPrivateDocumentLinks
{
    public Task<Uri?> CreateReadUrlAsync(string storageKey, TimeSpan lifetime, CancellationToken ct) =>
        Task.FromResult<Uri?>(
            storageKey.StartsWith("storedocs/", StringComparison.Ordinal) || storageKey.StartsWith("identity/", StringComparison.Ordinal)
                ? new Uri($"https://private.koleksi.test/{storageKey}?ttl={lifetime.TotalSeconds:0}")
                : null);
}
