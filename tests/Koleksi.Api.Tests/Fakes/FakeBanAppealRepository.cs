using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;

namespace Koleksi.Api.Tests.Fakes;

/// <summary>An in-memory <see cref="IBanAppealRepository"/>.</summary>
public sealed class FakeBanAppealRepository : FakeAdapter, IBanAppealRepository
{
    private readonly object _gate = new();
    private readonly Dictionary<string, BanAppeal> _appeals = new(StringComparer.Ordinal);

    public Task<BanAppeal?> FindAsync(string userId, DateTimeOffset bannedAt, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_gate)
        {
            return Task.FromResult(_appeals.TryGetValue(BanAppeal.IdFor(userId, bannedAt), out var found) ? Copy(found, found.Version) : null);
        }
    }

    public Task<bool> FileAsync(BanAppeal appeal, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_gate)
        {
            return Task.FromResult(_appeals.TryAdd(appeal.Id, Copy(appeal, 1)));
        }
    }

    public Task DecideAsync(BanAppeal appeal, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_gate)
        {
            if (!_appeals.TryGetValue(appeal.Id, out var stored) || stored.Version != expectedVersion)
            {
                throw new ConcurrencyConflictException($"Appeal '{appeal.Id}' changed since it was read.");
            }

            _appeals[appeal.Id] = Copy(appeal, expectedVersion + 1);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<BanAppeal>> ListAsync(bool open, int limit, CancellationToken ct)
    {
        ThrowIfFailing();
        lock (_gate)
        {
            IReadOnlyList<BanAppeal> list = [.. _appeals.Values
                .Where(a => (a.Status == BanAppealStatus.Open) == open)
                .OrderByDescending(a => a.DecidedAt ?? a.FiledAt)
                .Take(limit)];
            return Task.FromResult(list);
        }
    }

    private static BanAppeal Copy(BanAppeal a, long version) =>
        BanAppeal.Rehydrate(a.UserId, a.BannedAt, a.Text, a.FiledAt, a.Status, a.DecidedAt, a.DecidedBy, a.DecisionReason, version);
}
