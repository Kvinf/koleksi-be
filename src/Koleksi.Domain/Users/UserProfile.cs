using Koleksi.Domain.Common;

namespace Koleksi.Domain.Users;

/// <summary>What stage identity verification is at.</summary>
/// <remarks>
/// Manual review, not an automated KYC integration — out of scope for this pass. An
/// operator moves an account from <see cref="Pending"/> to <see cref="Verified"/>; this
/// domain only knows the three states, not how the middle one resolves.
/// </remarks>
public enum IdVerificationStatus
{
    None = 0,
    Pending = 1,
    Verified = 2,

    /// <summary>Staff looked and the document or name did not check out. The account may submit again.</summary>
    Rejected = 3,
}

/// <summary>What the bank's own records said about one account, kept so the name check is not repeated on every read.</summary>
/// <param name="Fingerprint"><see cref="BankAccount.Fingerprint"/> of the account that was asked about.</param>
/// <param name="RegisteredName">The holder name the bank gave back, never what the seller typed.</param>
public sealed record BankNameCheck(string Fingerprint, string RegisteredName, DateTimeOffset CheckedAt);

/// <summary>
/// A buyer or seller's account details: identity, shipping addresses, and the two
/// verifications the marketplace gates buying and selling on.
/// </summary>
/// <remarks>
/// <para>
/// Keyed by the Cognito subject, not a separately minted id — a profile has no identity
/// apart from the account it belongs to, and there is exactly one per account.
/// </para>
/// <para>
/// Deliberately does not hold the handle/shop name or the email address. Both live on the
/// Cognito user pool and are read from the validated token via <c>ICurrentUser</c>; a copy
/// here would be a second place either could drift out of sync with sign-in.
/// </para>
/// </remarks>
public sealed class UserProfile
{
    public const int MaxAddresses = 10;

    /// <summary>Longest full name accepted. The name rides on profile reads, so it is bounded.</summary>
    public const int MaxFullNameLength = 100;

    private readonly List<Address> _addresses = [];

    private UserProfile(string id, DateTimeOffset createdAt)
    {
        Id = id;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
        FullName = string.Empty;
        IdVerificationStatus = IdVerificationStatus.None;
    }

    /// <summary>The Cognito subject this profile belongs to.</summary>
    public string Id { get; }

    public string FullName { get; private set; }

    public string? Phone { get; private set; }

    public bool PhoneVerified { get; private set; }

    public string? AvatarKey { get; private set; }

    public IdVerificationStatus IdVerificationStatus { get; private set; }

    /// <summary>
    /// Storage key of the submitted identity document, in the private bucket. Kept so the upload
    /// is referenced by something a reviewer can find. Never part of any response: an identity
    /// document has no public URL by construction, and neither does its key.
    /// </summary>
    public string? IdDocumentKey { get; private set; }

    /// <summary>The name the seller says is on their identity card. Staff compare it with the photo; never in a public response.</summary>
    public string? IdName { get; private set; }

    public BankAccount? BankAccount { get; private set; }

    /// <summary>The bank's answer for <see cref="BankAccount"/>, or <c>null</c> when none was asked for the current account.</summary>
    public BankNameCheck? BankCheck { get; private set; }

    /// <summary>
    /// Whether this account may publish a listing: the identity was verified by staff, the bank account can receive payouts,
    /// the bank itself named the holder of exactly this account, and that name is the one on the identity card.
    /// </summary>
    public bool CanSell =>
        IdVerificationStatus == IdVerificationStatus.Verified
        && BankAccount is { CanReceivePayouts: true } account
        && BankCheck is { } check
        && check.Fingerprint == account.Fingerprint
        && PersonNameMatch.Matches(IdName, check.RegisteredName);

    /// <summary>The first thing still missing before <see cref="CanSell"/>, as a stable code; <c>null</c> when nothing is.</summary>
    public string? SellingBlocker
    {
        get
        {
            if (IdVerificationStatus != IdVerificationStatus.Verified)
            {
                return IdVerificationStatus switch
                {
                    IdVerificationStatus.Pending => "seller.id_pending",
                    IdVerificationStatus.Rejected => "seller.id_rejected",
                    _ => "seller.id_required",
                };
            }

            if (BankAccount is not { CanReceivePayouts: true } account)
            {
                return "seller.bank_required";
            }

            if (BankCheck is not { } check || check.Fingerprint != account.Fingerprint)
            {
                return "seller.bank_unchecked";
            }

            return PersonNameMatch.Matches(IdName, check.RegisteredName) ? null : "seller.name_mismatch";
        }
    }

    public IReadOnlyList<Address> Addresses => _addresses;

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Optimistic-concurrency token. See <c>Listing.Version</c> for why this exists.</summary>
    public long Version { get; private set; }

    /// <summary>A blank profile for an account that has never saved one.</summary>
    public static UserProfile CreateEmpty(string userId, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(clock);

        return new UserProfile(userId, clock.UtcNow);
    }

    /// <summary>Reconstructs a profile from storage without re-running creation rules.</summary>
    public static UserProfile Rehydrate(
        string id,
        string fullName,
        string? phone,
        bool phoneVerified,
        string? avatarKey,
        IdVerificationStatus idVerificationStatus,
        BankAccount? bankAccount,
        IEnumerable<Address> addresses,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        long version,
        string? idDocumentKey = null,
        string? idName = null,
        BankNameCheck? bankCheck = null)
    {
        var profile = new UserProfile(id, createdAt)
        {
            FullName = fullName,
            Phone = phone,
            PhoneVerified = phoneVerified,
            AvatarKey = avatarKey,
            IdVerificationStatus = idVerificationStatus,
            IdDocumentKey = idDocumentKey,
            IdName = idName,
            BankCheck = bankCheck,
            BankAccount = bankAccount,
            UpdatedAt = updatedAt,
            Version = version,
        };

        profile._addresses.AddRange(addresses);
        return profile;
    }

    /// <summary>
    /// Applies a save-profile submission: the display name and the full address list.
    /// </summary>
    /// <remarks>
    /// The address list is replaced wholesale rather than diffed. The profile screen edits
    /// addresses in a local list and submits the result as one save, exactly like the name
    /// field beside it — there is no independent "add one address" request to reconcile
    /// against, so there is nothing a diff would buy that a replace does not already give.
    /// </remarks>
    public void UpdateDetails(string fullName, IReadOnlyList<Address> addresses, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullName);
        ArgumentNullException.ThrowIfNull(addresses);
        ArgumentNullException.ThrowIfNull(clock);

        if (fullName.Trim().Length > MaxFullNameLength)
        {
            throw DomainException.For(
                "profile.name_too_long", $"The name must be at most {MaxFullNameLength} characters.");
        }

        if (addresses.Count > MaxAddresses)
        {
            throw DomainException.For(
                "profile.too_many_addresses", $"A profile may hold at most {MaxAddresses} addresses.");
        }

        // Two rows flagged default is something the screen's own editing can produce (tick a
        // second one before unticking the first), not a malformed request, so it is repaired
        // rather than refused: the last one marked wins and the rest are cleared. Refusing it
        // cost people their whole save, address edits included.
        var lastDefault = -1;
        for (var i = 0; i < addresses.Count; i++)
        {
            if (addresses[i].IsDefault)
            {
                lastDefault = i;
            }
        }

        FullName = fullName.Trim();
        _addresses.Clear();
        for (var i = 0; i < addresses.Count; i++)
        {
            _addresses.Add(addresses[i].IsDefault && i != lastDefault
                ? addresses[i] with { IsDefault = false }
                : addresses[i]);
        }

        Touch(clock);
    }

    public void SetAvatar(string? avatarKey, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);

        AvatarKey = string.IsNullOrWhiteSpace(avatarKey) ? null : avatarKey;
        Touch(clock);
    }

    /// <summary>
    /// Records verification as complete, after the OTP flow confirms it.
    /// </summary>
    /// <param name="phone">
    /// The number that was texted, or <c>null</c> when the reader had not entered one yet
    /// and verification went to the account's own email instead. A real destination that
    /// answers is what proves reachability — it does not have to specifically be an
    /// SMS-capable one — so <see cref="PhoneVerified"/> still becomes <c>true</c> either
    /// way; only <see cref="Phone"/> itself is left unset when there was no number to
    /// record.
    /// </param>
    /// <remarks>
    /// The only way <see cref="PhoneVerified"/> ever becomes <c>true</c>. There is
    /// deliberately no "set phone" method that skips verification — an unverified number on
    /// file is worse than none, because shipping and disputes both treat its presence as a
    /// promise that it works.
    /// </remarks>
    public void MarkPhoneVerified(string? phone, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);

        if (!string.IsNullOrWhiteSpace(phone))
        {
            Phone = phone.Trim();
        }

        PhoneVerified = true;
        Touch(clock);
    }

    public void SetBankAccount(BankAccount account, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);

        // A different account is a different question for the bank. The old answer says nothing about it.
        if (BankCheck is { } check && check.Fingerprint != account.Fingerprint)
        {
            BankCheck = null;
        }

        BankAccount = account;
        Touch(clock);
    }

    /// <summary>Records the holder name the bank returned for the current account.</summary>
    public void RecordBankNameCheck(string registeredName, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registeredName);
        ArgumentNullException.ThrowIfNull(clock);

        if (BankAccount is not { } account)
        {
            throw DomainException.For("profile.bank_required", "Save a bank account first.");
        }

        BankCheck = new BankNameCheck(account.Fingerprint, registeredName.Trim(), clock.UtcNow);
        Touch(clock);
    }

    /// <summary>Staff found the document genuine and the typed name the one on it.</summary>
    public void ApproveIdVerification(IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        RequirePendingId();

        IdVerificationStatus = IdVerificationStatus.Verified;
        Touch(clock);
    }

    /// <summary>Staff found the document or the typed name wrong. The account may submit again.</summary>
    public void RejectIdVerification(IClock clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        RequirePendingId();

        IdVerificationStatus = IdVerificationStatus.Rejected;
        Touch(clock);
    }

    private void RequirePendingId()
    {
        if (IdVerificationStatus != IdVerificationStatus.Pending)
        {
            throw DomainException.For("profile.id_not_pending", "There is no identity submission waiting for a decision.");
        }
    }

    /// <summary>
    /// Moves identity verification to <see cref="IdVerificationStatus.Pending"/> once the
    /// ID photo is uploaded.
    /// </summary>
    /// <remarks>
    /// Re-submitting from <see cref="IdVerificationStatus.Pending"/> is allowed — a second
    /// upload after a blurry first attempt should not be blocked — but re-submitting once
    /// already <see cref="IdVerificationStatus.Verified"/> is refused: a verified account
    /// should not fall back to "pending" through a page nobody but the account holder can
    /// reach, since that is also the account holder an attacker took over would use to hide
    /// the takeover from a reviewer.
    /// </remarks>
    /// <param name="idDocumentKey">
    /// The private-bucket key of the uploaded document. A resubmission replaces it: the latest
    /// upload is the one a reviewer should look at.
    /// </param>
    /// <param name="nameOnId">The name as printed on the card, which staff compare with the photo.</param>
    public void SubmitIdVerification(string idDocumentKey, string nameOnId, IClock clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idDocumentKey);
        ArgumentNullException.ThrowIfNull(clock);

        var name = string.Join(' ', (nameOnId ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (PersonNameMatch.Words(name).Count == 0
            || name.Length > Koleksi.Domain.Users.BankAccount.MaxAccountHolderNameLength
            || !name.All(c => char.IsAsciiLetter(c) || c is ' ' or '.' or ',' or '\'' or '-'))
        {
            throw DomainException.For("profile.id_name_invalid", "Enter the name exactly as printed on your ID card, letters only.");
        }

        if (IdVerificationStatus == IdVerificationStatus.Verified)
        {
            throw DomainException.For(
                "profile.already_verified", "Identity is already verified and cannot be resubmitted.");
        }

        IdDocumentKey = idDocumentKey;
        IdName = name;
        IdVerificationStatus = IdVerificationStatus.Pending;
        Touch(clock);
    }

    private void Touch(IClock clock)
    {
        UpdatedAt = clock.UtcNow;
        Version++;
    }
}
