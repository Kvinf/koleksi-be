using Koleksi.Domain.Common;

namespace Koleksi.Domain.Users;

/// <summary>The account a seller's payouts are sent to.</summary>
/// <remarks>
/// <para>
/// The full <see cref="AccountNumber"/> is persisted — a payout has to be sent somewhere —
/// but nothing outside this type or its repository is meant to see it in full.
/// <see cref="Masked"/> is what every API response and the profile screen actually render.
/// </para>
/// <para>
/// <see cref="BankCode"/> is the bank's numeric Bank Indonesia code from <see cref="PayoutBanks"/>, which is what the
/// payout provider needs. Accounts saved before banks were picked from a list have only a free-text
/// <see cref="BankName"/> and no code; a payout to one waits until the seller picks their bank again
/// (<see cref="CanReceivePayouts"/>).
/// </para>
/// </remarks>
public readonly record struct BankAccount(string BankName, string AccountNumber, string AccountHolderName, string? BankCode = null)
{
    public const int MaxBankNameLength = 60;
    public const int MaxAccountHolderNameLength = 100;

    /// <summary>The longest holder name the payout provider accepts (Kirim DOKU <c>beneficiaryAccountName</c>).</summary>
    public const int MaxPayoutHolderNameLength = 64;

    /// <summary>Whether a payout can be sent here: the bank is one from the list.</summary>
    public bool CanReceivePayouts => BankCode is not null && PayoutBanks.Find(BankCode) is not null;

    /// <summary>An account at a bank picked from <see cref="PayoutBanks"/>. The bank's name comes from the list.</summary>
    public static BankAccount ForBank(string bankCode, string accountNumber, string accountHolderName)
    {
        var bank = PayoutBanks.Find(bankCode?.Trim() ?? string.Empty)
            ?? throw DomainException.For("profile.bank_unknown", "Choose your bank from the list.");

        var holder = NormalizeHolder(accountHolderName);
        if (holder.Length > MaxPayoutHolderNameLength)
        {
            throw DomainException.For(
                "profile.bank_holder_invalid", $"The account holder name is at most {MaxPayoutHolderNameLength} characters.");
        }

        return new BankAccount(bank.Name, NormalizeNumber(accountNumber), holder, bank.Code);
    }

    /// <summary>A free-text bank, as accounts were saved before the bank list. Kept for old rows and tests.</summary>
    public static BankAccount Create(string bankName, string accountNumber, string accountHolderName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bankName);

        if (bankName.Trim().Length > MaxBankNameLength)
        {
            throw DomainException.For(
                "profile.bank_account_invalid", $"Bank name is at most {MaxBankNameLength} characters.");
        }

        var holder = NormalizeHolder(accountHolderName);
        if (holder.Length > MaxAccountHolderNameLength)
        {
            throw DomainException.For(
                "profile.bank_account_invalid", $"The holder name is at most {MaxAccountHolderNameLength} characters.");
        }

        return new BankAccount(bankName.Trim(), NormalizeNumber(accountNumber), holder);
    }

    private static string NormalizeNumber(string accountNumber)
    {
        // Spaces and dashes are how people copy a number off a card or an app; anything else is refused.
        var digits = (accountNumber ?? string.Empty).Trim().Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);

        return digits.Length is < 6 or > 20 || !digits.All(char.IsAsciiDigit)
            ? throw DomainException.For("profile.bank_number_invalid", "Account number must be 6 to 20 digits.")
            : digits;
    }

    private static string NormalizeHolder(string accountHolderName)
    {
        var holder = string.Join(' ', (accountHolderName ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (holder.Length == 0)
        {
            throw DomainException.For("profile.bank_holder_invalid", "Enter the name on the account.");
        }

        // Banks print holder names in Latin letters; digits or symbols are almost always a typo, and a control
        // character would end up in a provider request.
        return holder.All(c => char.IsAsciiLetter(c) || c is ' ' or '.' or ',' or '\'' or '-')
            ? holder
            : throw DomainException.For("profile.bank_holder_invalid", "The holder name may contain only letters, spaces and . , ' -");
    }

    /// <summary>Which account this is, for "was the name check done on this one": the bank and the number, not the typed holder name.</summary>
    public string Fingerprint => $"{BankCode}:{AccountNumber}";

    /// <summary>Every digit but the last four, replaced with a bullet.</summary>
    public string Masked => MaskNumber(AccountNumber);

    /// <summary>Every digit of <paramref name="accountNumber"/> but the last four, replaced with a bullet.</summary>
    public static string MaskNumber(string accountNumber)
    {
        ArgumentNullException.ThrowIfNull(accountNumber);
        var visible = Math.Min(4, accountNumber.Length);
        return new string('•', accountNumber.Length - visible) + accountNumber[^visible..];
    }
}

/// <summary>A bank a seller can be paid at.</summary>
/// <param name="Code">Bank Indonesia's numeric bank code, which the payout provider takes for a bank-deposit transfer.</param>
public sealed record PayoutBank(string Code, string Name);

/// <summary>
/// The banks a payout can go to. The codes are Bank Indonesia's, as Kirim DOKU lists them for the bank-deposit
/// channel. Adding one is adding a line; a code must never be reused for another bank, because saved accounts keep it.
/// </summary>
public static class PayoutBanks
{
    public static IReadOnlyList<PayoutBank> All { get; } =
    [
        new("014", "BCA"),
        new("002", "BRI"),
        new("008", "Mandiri"),
        new("009", "BNI"),
        new("451", "BSI (Bank Syariah Indonesia)"),
        new("022", "CIMB Niaga"),
        new("013", "Permata"),
        new("011", "Danamon"),
        new("200", "BTN"),
        new("016", "Maybank Indonesia"),
        new("028", "OCBC"),
        new("019", "Panin"),
        new("426", "Bank Mega"),
        new("213", "SMBC Indonesia"),
        new("547", "BTPN Syariah"),
        new("542", "Bank Jago"),
        new("535", "SeaBank"),
        new("490", "Bank Neo Commerce"),
        new("567", "Allo Bank"),
        new("536", "BCA Syariah"),
        new("147", "Bank Muamalat"),
        new("153", "Bank Sinarmas"),
        new("023", "UOB Indonesia"),
        new("087", "HSBC Indonesia"),
        new("046", "DBS Indonesia"),
        new("950", "Bank Commonwealth"),
        new("111", "Bank DKI"),
        new("110", "Bank BJB"),
        new("114", "Bank Jatim"),
        new("113", "Bank Jateng"),
    ];

    private static readonly Dictionary<string, PayoutBank> ByCode = All.ToDictionary(b => b.Code, StringComparer.Ordinal);

    public static PayoutBank? Find(string code) =>
        code is not null && ByCode.TryGetValue(code, out var bank) ? bank : null;
}
