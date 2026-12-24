using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Koleksi.Domain.Messaging;
using Koleksi.Domain.Notifications;
using Koleksi.Domain.Offers;
using Microsoft.Extensions.Logging;

namespace Koleksi.Application.Features.Notifications;

/// <summary>
/// Writes rows into the recipient's notification history, next to the realtime push for the same event.
/// </summary>
/// <remarks>
/// Best effort, like the push: the message, offer move or auction close is already saved, and a
/// failure here is logged and swallowed rather than failing it. Sending a message and moving an offer
/// run behind the endpoints' idempotency store (<c>RunOnceAsync</c>), so a retried request replays the
/// stored answer without calling the handler, and adds no second row.
/// </remarks>
public sealed partial class NotificationWriter(
    INotificationRepository notifications,
    IClock clock,
    ILogger<NotificationWriter> logger)
{
    /// <summary>A new message, for the participant who did not send it.</summary>
    public async Task ChatAsync(Conversation conversation, string senderId, string messageText, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        var senderIsBuyer = conversation.RoleOf(senderId) == ConversationRole.Buyer;
        var recipientId = senderIsBuyer ? conversation.SellerId : conversation.BuyerId;
        var senderUsername = senderIsBuyer ? conversation.BuyerUsername : conversation.SellerUsername;
        var now = clock.UtcNow;

        try
        {
            // A burst of messages is one row: the newest few rows are enough to find an open one.
            var recent = await notifications.ListAsync(recipientId, 10, ct).ConfigureAwait(false);
            var open = recent.FirstOrDefault(row => NotificationRules.CanGather(row, conversation.Id, now));
            if (open is not null
                && await notifications.GatherChatAsync(recipientId, open.Id, NotificationRules.Preview(messageText), now, ct).ConfigureAwait(false))
            {
                return;
            }

            await notifications.AddAsync(
                Notification.ForChat(recipientId, conversation.Id, senderUsername, conversation.ListingTitle, messageText, now),
                ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogWriteFailed(logger, "chat", conversation.Id, failure);
        }
    }

    /// <summary>An offer's new state, for the party who did not make the move.</summary>
    public async Task OfferAsync(Offer offer, string actorId, string? listingTitle, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(offer);

        var recipient = offer.PartyOf(actorId) == OfferParty.Buyer ? OfferParty.Seller : OfferParty.Buyer;
        var row = Notification.ForOffer(offer, recipient, listingTitle, clock.UtcNow);
        if (row is null)
        {
            return;
        }

        try
        {
            await notifications.AddAsync(row, ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogWriteFailed(logger, "offer", offer.Id, failure);
        }
    }

    /// <summary>A higher bid came in: a row for the person who was leading. One unread row per lot is enough in a bidding war.</summary>
    public async Task OutbidAsync(string outbidUserId, string listingId, string title, string href, CancellationToken ct)
    {
        try
        {
            var recent = await notifications.ListAsync(outbidUserId, 10, ct).ConfigureAwait(false);
            if (recent.Any(row => row.Kind == NotificationKind.AuctionOutbid && !row.IsRead
                && string.Equals(row.SubjectId, listingId, StringComparison.Ordinal)))
            {
                return;
            }

            await notifications.AddAsync(
                Notification.ForOutbid(outbidUserId, listingId, title, href, clock.UtcNow), ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogWriteFailed(logger, "auction-outbid", listingId, failure);
        }
    }

    /// <summary>An auction closed: one row for the winner, one for the seller.</summary>
    /// <remarks>
    /// The close announcement may run more than once for one close (it is safe to repeat by design),
    /// so a row that is already among the person's newest for this lot is not written again.
    /// </remarks>
    public async Task AuctionClosedAsync(
        string winnerId, string sellerId, string listingId, string title, long priceRupiah, string href, CancellationToken ct)
    {
        var now = clock.UtcNow;
        foreach (var (userId, won) in new[] { (winnerId, true), (sellerId, false) })
        {
            var kind = won ? NotificationKind.AuctionWon : NotificationKind.AuctionSold;
            try
            {
                var recent = await notifications.ListAsync(userId, 10, ct).ConfigureAwait(false);
                if (recent.Any(row => row.Kind == kind && string.Equals(row.SubjectId, listingId, StringComparison.Ordinal)))
                {
                    continue;
                }

                await notifications.AddAsync(
                    Notification.ForAuction(userId, won, listingId, title, priceRupiah, href, now), ct).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is not OperationCanceledException)
            {
                LogWriteFailed(logger, won ? "auction-won" : "auction-sold", listingId, failure);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Saving the {Kind} notification for {SubjectId} failed; the event itself was saved.")]
    private static partial void LogWriteFailed(ILogger logger, string kind, string subjectId, Exception exception);
}

/// <summary>The signed-in person's notification history, newest first, with the unread count.</summary>
public sealed class ListNotificationsHandler(INotificationRepository notifications, ICurrentUser currentUser)
{
    public async Task<NotificationList> HandleAsync(CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var rows = await notifications.ListAsync(userId, NotificationRules.MaxListed, ct).ConfigureAwait(false);
        return new NotificationList(rows, rows.Count(row => !row.IsRead));
    }
}

/// <param name="UnreadCount">Unread among the listed rows; older unread rows past the list are not counted.</param>
public sealed record NotificationList(IReadOnlyList<Notification> Items, int UnreadCount);

/// <summary>Marks some, or all listed, of the signed-in person's notifications read.</summary>
/// <remarks>
/// Naturally idempotent (reading what is read changes nothing), so no idempotency key. Whose rows
/// they are comes from the token: an id is only ever looked up inside the caller's own partition,
/// so naming someone else's id marks nothing.
/// </remarks>
public sealed class MarkNotificationsReadHandler(INotificationRepository notifications, ICurrentUser currentUser, IClock clock)
{
    /// <param name="ids">The rows to mark, or <c>null</c> for every unread row the bell lists.</param>
    public async Task HandleAsync(IReadOnlyCollection<string>? ids, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();

        List<string> targets;
        if (ids is null)
        {
            var rows = await notifications.ListAsync(userId, NotificationRules.MaxListed, ct).ConfigureAwait(false);
            targets = rows.Where(row => !row.IsRead).Select(row => row.Id).ToList();
        }
        else
        {
            if (ids.Count > NotificationRules.MaxMarkedAtOnce)
            {
                throw DomainException.For("notifications.too_many", $"At most {NotificationRules.MaxMarkedAtOnce} at once.");
            }

            // The ids become sort keys, so a malformed one never gets that far.
            targets = ids.Where(EntityId.IsValid).Distinct(StringComparer.Ordinal).ToList();
        }

        if (targets.Count > 0)
        {
            await notifications.MarkReadAsync(userId, targets, clock.UtcNow, ct).ConfigureAwait(false);
        }
    }
}
