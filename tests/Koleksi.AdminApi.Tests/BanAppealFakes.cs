using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Standing;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;

namespace Koleksi.AdminApi.Tests;

/// <summary>An in-memory ban appeal store. A decision hands its audit entry to the audit fake, as the real transaction writes both.</summary>
public sealed class FakeBanAppealRepository(Action<AuditEntry> onAudit) : IBanAppealRepository
{
    private readonly Dictionary<string, BanAppeal> _appeals = new(StringComparer.Ordinal);

    public void Seed(BanAppeal appeal) => _appeals[appeal.Id] = Copy(appeal, 1);

    public Task<BanAppeal?> FindAsync(string userId, DateTimeOffset bannedAt, CancellationToken ct) =>
        Task.FromResult(_appeals.TryGetValue(BanAppeal.IdFor(userId, bannedAt), out var a) ? Copy(a, a.Version) : null);

    public Task<bool> FileAsync(BanAppeal appeal, CancellationToken ct) => Task.FromResult(_appeals.TryAdd(appeal.Id, Copy(appeal, 1)));

    public Task DecideAsync(BanAppeal appeal, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        if (!_appeals.TryGetValue(appeal.Id, out var stored) || stored.Version != expectedVersion)
        {
            throw new ConcurrencyConflictException("changed");
        }

        _appeals[appeal.Id] = Copy(appeal, expectedVersion + 1);
        onAudit(audit);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BanAppeal>> ListAsync(bool open, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BanAppeal>>([.. _appeals.Values.Where(a => (a.Status == BanAppealStatus.Open) == open).Take(limit)]);

    private static BanAppeal Copy(BanAppeal a, long version) =>
        BanAppeal.Rehydrate(a.UserId, a.BannedAt, a.Text, a.FiledAt, a.Status, a.DecidedAt, a.DecidedBy, a.DecisionReason, version);
}

/// <summary>An in-memory account standing store, keyed by account.</summary>
public sealed class FakeStandingRepository : IAccountStandingRepository
{
    private readonly Dictionary<string, AccountStanding> _standings = new(StringComparer.Ordinal);

    /// <summary>Where a staff action hands its audit entry, as the real transaction writes both.</summary>
    public Action<AuditEntry>? OnAudit { get; set; }

    public void Seed(AccountStanding standing) => _standings[standing.UserId] = standing;

    public Task SaveWithAuditAsync(AccountStanding standing, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        if (!_standings.TryGetValue(standing.UserId, out var stored) || stored.Version != expectedVersion)
        {
            throw new ConcurrencyConflictException("changed");
        }

        _standings[standing.UserId] = Copy(standing);
        OnAudit?.Invoke(audit);
        return Task.CompletedTask;
    }

    public Task<AccountStanding?> FindAsync(string userId, CancellationToken ct) =>
        Task.FromResult(_standings.TryGetValue(userId, out var s) ? Copy(s) : null);

    public Task SaveAsync(AccountStanding standing, long expectedVersion, CancellationToken ct)
    {
        if (_standings.TryGetValue(standing.UserId, out var stored) && stored.Version != expectedVersion)
        {
            throw new ConcurrencyConflictException("changed");
        }

        _standings[standing.UserId] = Copy(standing);
        return Task.CompletedTask;
    }

    private static AccountStanding Copy(AccountStanding s) =>
        AccountStanding.Rehydrate(s.UserId, s.StoredWarnings, s.LastWarningAt, s.BannedAt, s.Recent, s.Version);
}
