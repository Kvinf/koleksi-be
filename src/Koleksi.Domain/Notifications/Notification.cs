using Koleksi.Domain.Common;
using Koleksi.Domain.Offers;

namespace Koleksi.Domain.Notifications;

/// <summary>What a notification is about. Stored by name.</summary>
public enum NotificationKind
{
    /// <summary>New messages in a conversation.</summary>
    Chat,

    /// <summary>An offer moved: new, countered, accepted, declined or withdrawn.</summary>
    Offer,

    /// <summary>An auction the person was leading closed with them as the winner.</summary>
    AuctionWon,

    /// <summary>The person's own auction closed with a winner.</summary>
    AuctionSold,

    /// <summary>Someone bid higher on an auction the person was leading.</summary>
    AuctionOutbid,
}

/// <summary>
/// One row in a person's notification history (the bell).
/// </summary>
/// <remarks>
/// <para>
/// It holds the facts of the event, never a sentence: the kind, the offer status and the
/// recipient's side of it, the other person's public username, the item title, the amounts and a
/// short preview of a chat message. The web tier turns those into a line in Indonesian or English,
/// so every notification reads in the reader's language, including ones written before they switched.
/// </para>
/// <para>
/// Everything in it is something the recipient may already see on the page it links to, so the
/// list endpoint can return it as is. It never names a third party, and it never carries a user id.
/// </para>
/// </remarks>
public sealed class Notification
{
    private Notification(
        string id,
        string userId,
        NotificationKind kind,
        string subjectId,
        string href,
        DateTimeOffset createdAt)
    {
        Id = id;
        UserId = userId;
        Kind = kind;
        SubjectId = subjectId;
        Href = href;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
        Count = 1;
    }

    /// <summary>Time-ordered (<see cref="EntityId"/>), so the newest come first on a reverse key read.</summary>
    public string Id { get; }

    /// <summary>The recipient.</summary>
    public string UserId { get; }

    public NotificationKind Kind { get; }

    /// <summary>The conversation, offer or listing id the notification is about.</summary>
    public string SubjectId { get; }

    /// <summary>The site path it leads to.</summary>
    public string Href { get; }

    /// <summary>The other person's public username, when there is one to name.</summary>
    public string? Actor { get; private init; }

    /// <summary>The item's title, when known.</summary>
    public string? Title { get; private init; }

    public long? AmountRupiah { get; private init; }

    public long? CounterAmountRupiah { get; private init; }

    /// <summary>For <see cref="NotificationKind.Offer"/>: the status the offer moved to.</summary>
    public OfferStatus? OfferStatus { get; private init; }

    /// <summary>For <see cref="NotificationKind.Offer"/>: the recipient's side of the offer.</summary>
    public OfferParty? Role { get; private init; }

    /// <summary>For <see cref="NotificationKind.Chat"/>: the start of the newest message.</summary>
    public string? Preview { get; private set; }

    /// <summary>For <see cref="NotificationKind.Chat"/>: how many messages this row stands for.</summary>
    public int Count { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the row last changed (a chat row gains messages).</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? ReadAt { get; private set; }

    public bool IsRead => ReadAt is not null;

    /// <summary>A new message in a conversation, for the person who did not send it.</summary>
    public static Notification ForChat(
        string userId, string conversationId, string senderUsername, string listingTitle, string messageText, DateTimeOffset now) =>
        new(EntityId.New(now), Require(userId), NotificationKind.Chat, Require(conversationId), $"/pesan/{conversationId}", now)
        {
            Actor = senderUsername,
            Title = listingTitle,
            Preview = NotificationRules.Preview(messageText),
        };

    /// <summary>
    /// The offer's new state as news for <paramref name="recipient"/>, or <c>null</c> when that state
    /// is not news to them (see <see cref="NotificationRules.IsOfferNews"/>).
    /// </summary>
    public static Notification? ForOffer(Offer offer, OfferParty recipient, string? listingTitle, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(offer);

        if (!NotificationRules.IsOfferNews(recipient, offer.Status))
        {
            return null;
        }

        var userId = recipient == OfferParty.Seller ? offer.SellerId : offer.BuyerId;
        var actor = recipient == OfferParty.Seller ? offer.BuyerUsername : offer.SellerUsername;

        return new(EntityId.New(now), Require(userId), NotificationKind.Offer, offer.Id, NotificationRules.OffersHref, now)
        {
            Actor = actor,
            Title = listingTitle,
            AmountRupiah = offer.Amount.Rupiah,
            CounterAmountRupiah = offer.CounterAmount?.Rupiah,
            OfferStatus = offer.Status,
            Role = recipient,
        };
    }

    /// <summary>An auction closed: the winner's or the seller's notice. The seller's never names the winner.</summary>
    public static Notification ForAuction(
        string userId, bool won, string listingId, string title, long priceRupiah, string href, DateTimeOffset now) =>
        new(EntityId.New(now), Require(userId), won ? NotificationKind.AuctionWon : NotificationKind.AuctionSold, Require(listingId), href, now)
        {
            Title = title,
            AmountRupiah = priceRupiah,
        };

    /// <summary>Someone else took the lead in an auction this person was leading. Never says who.</summary>
    public static Notification ForOutbid(string userId, string listingId, string title, string href, DateTimeOffset now) =>
        new(EntityId.New(now), Require(userId), NotificationKind.AuctionOutbid, Require(listingId), href, now) { Title = title };

    /// <summary>Rebuilds a stored row. Persistence only.</summary>
    public static Notification Rehydrate(
        string id,
        string userId,
        NotificationKind kind,
        string subjectId,
        string href,
        string? actor,
        string? title,
        long? amountRupiah,
        long? counterAmountRupiah,
        OfferStatus? offerStatus,
        OfferParty? role,
        string? preview,
        int count,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        DateTimeOffset? readAt) =>
        new(id, userId, kind, subjectId, href, createdAt)
        {
            Actor = actor,
            Title = title,
            AmountRupiah = amountRupiah,
            CounterAmountRupiah = counterAmountRupiah,
            OfferStatus = offerStatus,
            Role = role,
            Preview = preview,
            Count = Math.Max(1, count),
            UpdatedAt = updatedAt,
            ReadAt = readAt,
        };

    private static string Require(string value) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Required.", nameof(value)) : value;
}

/// <summary>The rules of the notification history.</summary>
public static class NotificationRules
{
    /// <summary>The most rows the bell lists.</summary>
    public const int MaxListed = 30;

    /// <summary>The most ids one "mark read" call may name.</summary>
    public const int MaxMarkedAtOnce = 50;

    /// <summary>How long a row is kept before the table's TTL removes it.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    /// <summary>The longest chat preview kept, in characters.</summary>
    public const int PreviewMaxLength = 120;

    /// <summary>
    /// How long an unread chat row keeps gathering new messages from the same conversation before a
    /// new row starts. A burst of ten messages is one line ("10 new messages"), not ten; a message
    /// after a quiet spell, or after the person read the row, is a new line in the history.
    /// </summary>
    public static readonly TimeSpan ChatGatherWindow = TimeSpan.FromMinutes(30);

    /// <summary>Where offer notifications lead: the dashboard's Offers tab.</summary>
    public const string OffersHref = "/dasbor?tab=nego";

    /// <summary>
    /// Whether an offer's state is news to one side. Each side only hears about the other side's
    /// move: a seller about a new offer, an answer to their counter, or a withdrawal; a buyer about
    /// a counter or an answer to their offer.
    /// </summary>
    public static bool IsOfferNews(OfferParty recipient, OfferStatus status) => recipient switch
    {
        OfferParty.Seller => status is OfferStatus.Pending or OfferStatus.Accepted or OfferStatus.Declined or OfferStatus.Withdrawn,
        OfferParty.Buyer => status is OfferStatus.Countered or OfferStatus.Accepted or OfferStatus.Declined,
        _ => false,
    };

    /// <summary>Whether a new message may be gathered into <paramref name="existing"/> instead of starting a row.</summary>
    public static bool CanGather(Notification existing, string conversationId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(existing);
        return existing.Kind == NotificationKind.Chat
            && string.Equals(existing.SubjectId, conversationId, StringComparison.Ordinal)
            && !existing.IsRead
            && now - existing.UpdatedAt <= ChatGatherWindow;
    }

    /// <summary>The message's first line, whitespace collapsed, cut to <see cref="PreviewMaxLength"/>.</summary>
    public static string Preview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= PreviewMaxLength)
        {
            return collapsed;
        }

        // Never cut a surrogate pair in half (an emoji would turn into a replacement glyph).
        var cut = PreviewMaxLength - 1;
        if (char.IsHighSurrogate(collapsed[cut - 1]))
        {
            cut--;
        }

        return string.Concat(collapsed.AsSpan(0, cut), "…");
    }
}
