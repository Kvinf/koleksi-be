using Koleksi.Domain.Notifications;

namespace Koleksi.Application.Abstractions;

/// <summary>A person's notification history: one row per notification, in their own partition.</summary>
public interface INotificationRepository
{
    /// <summary>Stores a new row. Rows expire on their own after <see cref="NotificationRules.Retention"/>.</summary>
    Task AddAsync(Notification notification, CancellationToken ct);

    /// <summary>The newest rows, newest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<Notification>> ListAsync(string userId, int limit, CancellationToken ct);

    /// <summary>
    /// Adds one message to an unread chat row: the count goes up by one and the preview becomes the
    /// newest message.
    /// </summary>
    /// <returns>
    /// <c>false</c> when the row is gone or was read in the meantime; the caller then starts a new row.
    /// </returns>
    Task<bool> GatherChatAsync(string userId, string notificationId, string preview, DateTimeOffset now, CancellationToken ct);

    /// <summary>Marks the named rows read. Ids that are not this person's, or already read, are skipped.</summary>
    Task MarkReadAsync(string userId, IReadOnlyCollection<string> notificationIds, DateTimeOffset now, CancellationToken ct);
}
