using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Notifications;
using Koleksi.Domain.Offers;

namespace Koleksi.Infrastructure.Persistence;

/// <summary>
/// A person's notification history, one row per notification under <c>NOTIF#{userId}</c>, keyed by
/// the notification's time-ordered id.
/// </summary>
/// <remarks>
/// <para>
/// Listing the bell is one <c>Query</c> on the partition, newest first, capped at
/// <see cref="NotificationRules.MaxListed"/>. Every write names the caller's own partition, so an id
/// from somebody else's bell can never reach a row that is not the caller's.
/// </para>
/// <para>
/// Rows carry <c>expiresAt</c>, the table's TTL attribute, set <see cref="NotificationRules.Retention"/>
/// after they were written, so the history trims itself at no cost and without a sweep.
/// </para>
/// </remarks>
internal sealed class DynamoNotificationRepository(IAmazonDynamoDB dynamo, DynamoOptions options) : INotificationRepository
{
    private const string EntityName = "Notification";
    private const string KindAttr = "kind";
    private const string SubjectAttr = "subjectId";
    private const string HrefAttr = "href";
    private const string ActorAttr = "actor";
    private const string TitleAttr = "title";
    private const string AmountAttr = "amountRupiah";
    private const string CounterAmountAttr = "counterAmountRupiah";
    private const string OfferStatusAttr = "offerStatus";
    private const string RoleAttr = "role";
    private const string PreviewAttr = "preview";
    private const string CountAttr = "count";
    private const string CreatedAtAttr = "createdAt";
    private const string UpdatedAtAttr = "updatedAt";
    private const string ReadAtAttr = "readAt";
    private const string TtlAttr = "expiresAt";

    public async Task AddAsync(Notification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var item = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
        {
            [DynamoTable.Pk] = Attr.S(DynamoTable.NotificationPk(notification.UserId)),
            [DynamoTable.Sk] = Attr.S(DynamoTable.NotificationSk(notification.Id)),
            [DynamoTable.EntityType] = Attr.S(EntityName),
            [KindAttr] = Attr.EnumValue(notification.Kind),
            [SubjectAttr] = Attr.S(notification.SubjectId),
            [HrefAttr] = Attr.S(notification.Href),
            [CountAttr] = Attr.N(notification.Count),
            [CreatedAtAttr] = Attr.Instant(notification.CreatedAt),
            [UpdatedAtAttr] = Attr.Instant(notification.UpdatedAt),
            [TtlAttr] = Attr.N(DynamoTable.ToTtl(notification.CreatedAt + NotificationRules.Retention)),
        };

        // Optional facts are left out rather than stored as NULL: a row has only what its kind uses.
        AddIfPresent(item, ActorAttr, notification.Actor);
        AddIfPresent(item, TitleAttr, notification.Title);
        AddIfPresent(item, PreviewAttr, notification.Preview);
        if (notification.AmountRupiah is { } amount)
        {
            item[AmountAttr] = Attr.N(amount);
        }

        if (notification.CounterAmountRupiah is { } counter)
        {
            item[CounterAmountAttr] = Attr.N(counter);
        }

        if (notification.OfferStatus is { } status)
        {
            item[OfferStatusAttr] = Attr.EnumValue(status);
        }

        if (notification.Role is { } role)
        {
            item[RoleAttr] = Attr.EnumValue(role);
        }

        await dynamo.PutItemAsync(
            new PutItemRequest
            {
                TableName = options.TableName,
                Item = item,

                // A new id per notification; never overwrite a row that somehow already exists.
                ConditionExpression = $"attribute_not_exists({DynamoTable.Pk})",
            },
            ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Notification>> ListAsync(string userId, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var response = await dynamo.QueryAsync(
            new QueryRequest
            {
                TableName = options.TableName,
                KeyConditionExpression = $"{DynamoTable.Pk} = :pk",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":pk"] = Attr.S(DynamoTable.NotificationPk(userId)),
                },
                ScanIndexForward = false,
                Limit = limit,

                // A row marked read a moment ago must not come back unread on the next open of the bell.
                ConsistentRead = true,
            },
            ct).ConfigureAwait(false);

        return (response.Items ?? []).Select(item => FromItem(userId, item)).ToList();
    }

    public async Task<bool> GatherChatAsync(
        string userId, string notificationId, string preview, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await dynamo.UpdateItemAsync(
                new UpdateItemRequest
                {
                    TableName = options.TableName,
                    Key = Key(userId, notificationId),
                    UpdateExpression = "ADD #count :one SET #preview = :preview, #updated = :now",

                    // Only into a row that is still there and still unread: once read, the next
                    // message is a new line in the history.
                    ConditionExpression = $"attribute_exists({DynamoTable.Pk}) AND attribute_not_exists(#readAt) AND #kind = :chat",
                    ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["#count"] = CountAttr,
                        ["#preview"] = PreviewAttr,
                        ["#updated"] = UpdatedAtAttr,
                        ["#readAt"] = ReadAtAttr,
                        ["#kind"] = KindAttr,
                    },
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        [":one"] = Attr.N(1),
                        [":preview"] = Attr.S(preview),
                        [":now"] = Attr.Instant(now),
                        [":chat"] = Attr.EnumValue(NotificationKind.Chat),
                    },
                },
                ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public async Task MarkReadAsync(
        string userId, IReadOnlyCollection<string> notificationIds, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(notificationIds);

        // One small conditional update per row, a handful at a time: at most MaxMarkedAtOnce rows,
        // and the condition makes an unknown id (or one already read) a no-op instead of creating a row.
        foreach (var batch in notificationIds.Chunk(10))
        {
            await Task.WhenAll(batch.Select(id => MarkOneAsync(userId, id, now, ct))).ConfigureAwait(false);
        }
    }

    private async Task MarkOneAsync(string userId, string notificationId, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await dynamo.UpdateItemAsync(
                new UpdateItemRequest
                {
                    TableName = options.TableName,
                    Key = Key(userId, notificationId),
                    UpdateExpression = "SET #readAt = :now",
                    ConditionExpression = $"attribute_exists({DynamoTable.Pk}) AND attribute_not_exists(#readAt)",
                    ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal) { ["#readAt"] = ReadAtAttr },
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal) { [":now"] = Attr.Instant(now) },
                },
                ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            // Not this person's, gone, or already read: nothing to do.
        }
    }

    private static Dictionary<string, AttributeValue> Key(string userId, string notificationId) =>
        new(StringComparer.Ordinal)
        {
            [DynamoTable.Pk] = Attr.S(DynamoTable.NotificationPk(userId)),
            [DynamoTable.Sk] = Attr.S(DynamoTable.NotificationSk(notificationId)),
        };

    private static void AddIfPresent(Dictionary<string, AttributeValue> item, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            item[name] = Attr.S(value);
        }
    }

    private static Notification FromItem(string userId, Dictionary<string, AttributeValue> item)
    {
        long? OptionalLong(string name) =>
            item.TryGetValue(name, out var value) && value.N is not null ? item.GetLong(name) : null;

        TEnum? OptionalEnum<TEnum>(string name) where TEnum : struct, Enum =>
            item.GetStringOrNull(name) is { } text && Enum.TryParse<TEnum>(text, ignoreCase: false, out var parsed) ? parsed : null;

        return Notification.Rehydrate(
            id: item.GetString(DynamoTable.Sk),
            userId: userId,
            kind: item.GetEnum<NotificationKind>(KindAttr),
            subjectId: item.GetString(SubjectAttr),
            href: item.GetString(HrefAttr),
            actor: item.GetStringOrNull(ActorAttr),
            title: item.GetStringOrNull(TitleAttr),
            amountRupiah: OptionalLong(AmountAttr),
            counterAmountRupiah: OptionalLong(CounterAmountAttr),
            offerStatus: OptionalEnum<OfferStatus>(OfferStatusAttr),
            role: OptionalEnum<OfferParty>(RoleAttr),
            preview: item.GetStringOrNull(PreviewAttr),
            count: (int)Math.Min(int.MaxValue, item.GetLongOrDefault(CountAttr)),
            createdAt: item.GetInstant(CreatedAtAttr),
            updatedAt: item.GetInstantOrNull(UpdatedAtAttr) ?? item.GetInstant(CreatedAtAttr),
            readAt: item.GetInstantOrNull(ReadAtAttr));
    }
}
