using Koleksi.Application.Abstractions;

namespace Koleksi.Api.Tests.Fakes;

/// <summary>An in-memory <see cref="IAccountAliasStore"/>.</summary>
public sealed class FakeAccountAliasStore : FakeAdapter, IAccountAliasStore
{
    private readonly Dictionary<string, string> _toMarketplace = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toSignIn = new(StringComparer.Ordinal);

    public Task<string?> FindMarketplaceIdAsync(string signInId, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult(_toMarketplace.GetValueOrDefault(signInId));
    }

    public Task<string?> FindSignInIdAsync(string marketplaceId, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult(_toSignIn.GetValueOrDefault(marketplaceId));
    }

    public Task<bool> LinkAsync(string signInId, string marketplaceId, CancellationToken ct)
    {
        ThrowIfFailing();

        if (_toMarketplace.TryGetValue(signInId, out var existing) || _toSignIn.ContainsKey(marketplaceId))
        {
            return Task.FromResult(existing == marketplaceId);
        }

        _toMarketplace[signInId] = marketplaceId;
        _toSignIn[marketplaceId] = signInId;
        return Task.FromResult(true);
    }
}
