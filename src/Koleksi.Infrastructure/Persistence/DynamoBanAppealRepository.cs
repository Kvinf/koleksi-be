using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;

namespace Koleksi.Infrastructure.Persistence;

/// <summary>
/// Ban appeals. See <see cref="IBanAppealRepository"/>.
/// </summary>
/// <remarks>
/// One item per ban, in the banned person's partition. Filing is <c>attribute_not_exists</c>, so a double submit or a second
/// appeal for the same ban cannot overwrite the first. A decision names the version it read and is written together with its
/// audit entry. The staff queue rides on <see cref="DynamoTable.AuctionEndIndex"/> under its own prefix, like the store
/// verification queue, so no new index (and no table change) is needed.
/// </remarks>
internal sealed class DynamoBanAppealRepository(IAmazonDynamoDB dynamo, DynamoOptions options) : IBanAppealRepository
{
    private const int MaxQueue = 200;

    public async Task<BanAppeal?> FindAsync(string userId, DateTimeOffset bannedAt, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var response = await dynamo.GetItemAsync(
            new GetItemRequest
            {
                TableName = options.TableName,
                Key = BanAppealItem.KeyOf(userId, bannedAt),
                ConsistentRead = true,
            },
            ct).ConfigureAwait(false);

        return response.Item is { Count: > 0 } item ? BanAppealItem.ToDomain(item) : null;
    }

    public async Task<bool> FileAsync(BanAppeal appeal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(appeal);

        try
        {
            await dynamo.PutItemAsync(
                new PutItemRequest
                {
                    TableName = options.TableName,
                    Item = BanAppealItem.ToItem(appeal, 1),
                    ConditionExpression = $"attribute_not_exists({DynamoTable.Pk})",
                },
                ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public async Task DecideAsync(BanAppeal appeal, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(appeal);
        ArgumentNullException.ThrowIfNull(audit);

        var writes = new List<TransactWriteItem>
        {
            new()
            {
                Put = new Put
                {
                    TableName = options.TableName,
                    Item = BanAppealItem.ToItem(appeal, expectedVersion + 1),
                    ConditionExpression = "#v = :expected",
                    ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["#v"] = BanAppealItem.VersionAttribute,
                    },
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        [":expected"] = Attr.N(expectedVersion),
                    },
                },
            },
        };
        writes.AddRange(AuditItems.For(audit, options.TableName));

        try
        {
            await dynamo.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = writes }, ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException cancelled) when (DynamoTransactionConflicts.IsConflict(cancelled))
        {
            throw new ConcurrencyConflictException($"Appeal '{appeal.Id}' changed since it was read.");
        }
    }

    public async Task<IReadOnlyList<BanAppeal>> ListAsync(bool open, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        var response = await dynamo.QueryAsync(
            new QueryRequest
            {
                TableName = options.TableName,
                IndexName = DynamoTable.AuctionEndIndex,
                KeyConditionExpression = "#pk = :pk",
                ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal) { ["#pk"] = DynamoTable.AuctionEndPk },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [":pk"] = Attr.S(DynamoTable.BanAppealQueuePkValue(open)),
                },
                ScanIndexForward = false,
                Limit = Math.Min(limit, MaxQueue),
            },
            ct).ConfigureAwait(false);

        return [.. (response.Items ?? []).Select(BanAppealItem.ToDomain)];
    }
}

internal static class BanAppealItem
{
    public const string TypeName = "BanAppeal";
    public const string VersionAttribute = "version";

    private const string UserIdAttr = "userId";
    private const string BannedAtAttr = "bannedAt";
    private const string TextAttr = "text";
    private const string FiledAtAttr = "filedAt";
    private const string StatusAttr = "status";
    private const string DecidedAtAttr = "decidedAt";
    private const string DecidedByAttr = "decidedBy";
    private const string DecisionReasonAttr = "decisionReason";

    public static Dictionary<string, AttributeValue> KeyOf(string userId, DateTimeOffset bannedAt) =>
        new(StringComparer.Ordinal)
        {
            [DynamoTable.Pk] = Attr.S(DynamoTable.UserPk(userId)),
            [DynamoTable.Sk] = Attr.S(DynamoTable.BanAppealSk(bannedAt.ToUnixTimeSeconds())),
        };

    public static Dictionary<string, AttributeValue> ToItem(BanAppeal appeal, long version)
    {
        var item = KeyOf(appeal.UserId, appeal.BannedAt);
        item[DynamoTable.EntityType] = Attr.S(TypeName);
        item[UserIdAttr] = Attr.S(appeal.UserId);
        item[BannedAtAttr] = Attr.Instant(appeal.BannedAt);
        item[TextAttr] = Attr.S(appeal.Text);
        item[FiledAtAttr] = Attr.Instant(appeal.FiledAt);
        item[StatusAttr] = Attr.EnumValue(appeal.Status);
        item[DecidedAtAttr] = Attr.InstantOrNull(appeal.DecidedAt);
        item[DecidedByAttr] = Attr.SOrNull(appeal.DecidedBy);
        item[DecisionReasonAttr] = Attr.SOrNull(appeal.DecisionReason);
        item[VersionAttribute] = Attr.N(version);

        // The staff queue: waiting appeals by when they were filed, decided ones by when they were decided, newest first.
        var open = appeal.Status == BanAppealStatus.Open;
        item[DynamoTable.AuctionEndPk] = Attr.S(DynamoTable.BanAppealQueuePkValue(open));
        item[DynamoTable.AuctionEndSk] = Attr.S(DynamoTable.BanAppealQueueSkValue(appeal.DecidedAt ?? appeal.FiledAt, appeal.Id));

        return item;
    }

    public static BanAppeal ToDomain(Dictionary<string, AttributeValue> item) =>
        BanAppeal.Rehydrate(
            userId: item.GetString(UserIdAttr),
            bannedAt: item.GetInstant(BannedAtAttr),
            text: item.GetString(TextAttr),
            filedAt: item.GetInstant(FiledAtAttr),
            status: item.GetEnum<BanAppealStatus>(StatusAttr),
            decidedAt: item.GetInstantOrNull(DecidedAtAttr),
            decidedBy: item.GetStringOrNull(DecidedByAttr),
            decisionReason: item.GetStringOrNull(DecisionReasonAttr),
            version: item.GetLongOrDefault(VersionAttribute));
}
