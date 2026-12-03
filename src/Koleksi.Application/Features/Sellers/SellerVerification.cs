using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Users;

namespace Koleksi.Application.Features.Sellers;

/// <summary>What the bank said when asked who holds an account.</summary>
public enum BankNameLookupOutcome
{
    /// <summary>The bank named the holder.</summary>
    Found = 0,

    /// <summary>The bank says there is no such account. Only the seller can fix that.</summary>
    AccountNotFound = 1,

    /// <summary>No answer was obtained (not configured, timeout, provider error). Nothing is known; try again.</summary>
    Unavailable = 2,
}

/// <param name="RegisteredName">The holder name the bank returned. <c>null</c> unless <see cref="Outcome"/> is <see cref="BankNameLookupOutcome.Found"/>.</param>
public sealed record BankNameLookup(BankNameLookupOutcome Outcome, string? RegisteredName)
{
    public static BankNameLookup Unavailable { get; } = new(BankNameLookupOutcome.Unavailable, null);

    public static BankNameLookup NotFound { get; } = new(BankNameLookupOutcome.AccountNotFound, null);

    public static BankNameLookup Found(string registeredName) => new(BankNameLookupOutcome.Found, registeredName);
}

/// <summary>
/// Asks the bank, through the payment provider, whose account a number is. It moves no money and never throws for an answer
/// the provider gave.
/// </summary>
public interface IBankNameLookup
{
    /// <param name="accountHolderName">What the seller typed. The provider's inquiry field takes it; the answer, not this, is what gets recorded.</param>
    Task<BankNameLookup> LookupAsync(string bankCode, string accountNumber, string accountHolderName, CancellationToken ct);
}

/// <summary>
/// Whether publishing needs a verified seller at all. Off by default: until staff can review identity documents (see
/// <c>FeaturesOptions.IdVerificationEnabled</c>) nobody could ever pass, so switching it on would lock every seller out.
/// </summary>
public interface ISellerGatePolicy
{
    bool Required { get; }
}

/// <summary>Refuses a publish from an account that has not been verified as the owner of its payout account.</summary>
public sealed class SellerGate(IProfileRepository profiles, ISellerGatePolicy options)
{
    /// <exception cref="DomainException">
    /// <c>seller.id_required</c>, <c>seller.id_pending</c>, <c>seller.id_rejected</c>, <c>seller.bank_required</c>,
    /// <c>seller.bank_unchecked</c> or <c>seller.name_mismatch</c>: the first thing the seller still has to do.
    /// </exception>
    public async Task EnsureCanPublishAsync(string sellerId, CancellationToken ct)
    {
        if (!options.Required)
        {
            return;
        }

        var profile = await profiles.FindAsync(sellerId, ct).ConfigureAwait(false);
        var blocker = profile is null ? "seller.id_required" : profile.SellingBlocker;
        if (blocker is not null)
        {
            throw DomainException.For(blocker, "Verify your identity and bank account before you sell.");
        }
    }
}

/// <summary>
/// Asks the bank who holds the seller's saved account and records the answer on the profile. Called after the account is
/// saved; a lookup that gets no answer leaves the profile as it was, so the seller (or the next call) simply tries again.
/// </summary>
public sealed class CheckBankAccountNameHandler(IProfileRepository profiles, IBankNameLookup lookup, IClock clock)
{
    /// <returns>The profile's selling blocker after the check, or <c>null</c> when the seller may sell.</returns>
    public async Task<string?> HandleAsync(string userId, CancellationToken ct)
    {
        var profile = await profiles.FindAsync(userId, ct).ConfigureAwait(false);
        if (profile?.BankAccount is not { CanReceivePayouts: true } account)
        {
            return profile?.SellingBlocker ?? "seller.id_required";
        }

        var answer = await lookup.LookupAsync(account.BankCode!, account.AccountNumber, account.AccountHolderName, ct).ConfigureAwait(false);
        switch (answer.Outcome)
        {
            case BankNameLookupOutcome.Found when !string.IsNullOrWhiteSpace(answer.RegisteredName):
                var expectedVersion = profile.Version;
                profile.RecordBankNameCheck(answer.RegisteredName!, clock);
                await profiles.UpdateAsync(profile, expectedVersion, ct).ConfigureAwait(false);
                return profile.SellingBlocker;

            case BankNameLookupOutcome.AccountNotFound:
                throw DomainException.For("seller.bank_account_not_found", "The bank has no account with that number.");

            default:
                throw DomainException.For("seller.bank_check_unavailable", "We could not reach the bank right now. Try again in a moment.");
        }
    }
}
