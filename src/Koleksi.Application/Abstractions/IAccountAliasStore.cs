namespace Koleksi.Application.Abstractions;

/// <summary>
/// Which sign-in accounts stand for which marketplace account.
/// </summary>
/// <remarks>
/// <para>
/// A Google account has no password and cannot be given one by the identity provider, so when its owner adds a
/// password the provider creates a second, password-only sign-in account for the same address. The marketplace
/// account (listings, orders, profile) stays the Google one. This store records that the password account is
/// just another way in to it: the API swaps the caller's id for the marketplace id after validating the token,
/// so every handler keeps seeing one stable id.
/// </para>
/// <para>Written once, never changed: a sign-in account cannot be re-pointed at another marketplace account.</para>
/// </remarks>
public interface IAccountAliasStore
{
    /// <summary>The marketplace account a sign-in account stands for, or <c>null</c> when it is its own.</summary>
    Task<string?> FindMarketplaceIdAsync(string signInId, CancellationToken ct);

    /// <summary>The password sign-in account added to a marketplace account, or <c>null</c> when it has none.</summary>
    Task<string?> FindSignInIdAsync(string marketplaceId, CancellationToken ct);

    /// <summary>
    /// Records that <paramref name="signInId"/> stands for <paramref name="marketplaceId"/>. Idempotent for the same
    /// pair; refuses (returns <c>false</c>) when either side is already tied to something else.
    /// </summary>
    Task<bool> LinkAsync(string signInId, string marketplaceId, CancellationToken ct);
}
