using Koleksi.Application.Features.Sellers;

namespace Koleksi.Infrastructure.Payments;

/// <summary>
/// The name check where no provider is configured. It never says "found": a check that cannot be made must not pass, so a
/// seller stays unverified until a real provider (or, in development, the local stand-in) answers.
/// </summary>
internal sealed class UnavailableBankNameLookup : IBankNameLookup
{
    public Task<BankNameLookup> LookupAsync(string bankCode, string accountNumber, string accountHolderName, CancellationToken ct) =>
        Task.FromResult(BankNameLookup.Unavailable);
}
