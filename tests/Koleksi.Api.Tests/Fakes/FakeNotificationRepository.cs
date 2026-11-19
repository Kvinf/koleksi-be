using Koleksi.Application.Abstractions;
using Koleksi.Domain.Notifications;

namespace Koleksi.Api.Tests.Fakes;

/// <summary>
/// An in-memory <see cref="INotificationRepository"/> with the production contract: rows per person,
/// newest first by id, a chat row gathers only while unread, and marking reads only the caller's rows.
/// </summary>
public sealed class FakeNotificationRepository : FakeAdapter, INotificationRepository
{
    private readonly Dictionary<string, List<Notification>> _rows = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Every row of one person, newest first.</summary>
    public IReadOnlyList<Notification> For(string userId)
    {
        lock (_gate)
        {
            return _rows.TryGetValue(userId, out var rows)
                ? rows.OrderByDescending(row => row.Id, StringComparer.Ordinal).ToList()
                : [];
        }
    }

    public Task AddAsync(Notification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ThrowIfFailing();

        lock (_gate)
        {
            if (!_rows.TryGetValue(notification.UserId, out var rows))
            {
                rows = [];
                _rows[notification.UserId] = rows;
            }

            rows.Add(notification);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Notification>> ListAsync(string userId, int limit, CancellationToken ct)
    {
        ThrowIfFailing();
        return Task.FromResult<IReadOnlyList<Notification>>(For(userId).Take(limit).ToList());
    }

    public Task<bool> GatherChatAsync(string userId, string notificationId, string preview, DateTimeOffset now, CancellationToken ct)
    {
        ThrowIfFailing();

        lock (_gate)
        {
            if (!_rows.TryGetValue(userId, out var rows))
            {
                return Task.FromResult(false);
            }

            var index = rows.FindIndex(row => string.Equals(row.Id, notificationId, StringComparison.Ordinal));
            if (index < 0 || rows[index].IsRead || rows[index].Kind != NotificationKind.Chat)
            {
                return Task.FromResult(false);
            }

            var row = rows[index];
            rows[index] = Notification.Rehydrate(
                row.Id, row.UserId, row.Kind, row.SubjectId, row.Href, row.Actor, row.Title, row.AmountRupiah,
                row.CounterAmountRupiah, row.OfferStatus, row.Role, preview, row.Count + 1, row.CreatedAt, now, row.ReadAt);
            return Task.FromResult(true);
        }
    }

    public Task MarkReadAsync(string userId, IReadOnlyCollection<string> notificationIds, DateTimeOffset now, CancellationToken ct)
    {
        ThrowIfFailing();

        lock (_gate)
        {
            if (!_rows.TryGetValue(userId, out var rows))
            {
                return Task.CompletedTask;
            }

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (!row.IsRead && notificationIds.Contains(row.Id))
                {
                    rows[i] = Notification.Rehydrate(
                        row.Id, row.UserId, row.Kind, row.SubjectId, row.Href, row.Actor, row.Title, row.AmountRupiah,
                        row.CounterAmountRupiah, row.OfferStatus, row.Role, row.Preview, row.Count, row.CreatedAt, row.UpdatedAt, now);
                }
            }
        }

        return Task.CompletedTask;
    }
}
