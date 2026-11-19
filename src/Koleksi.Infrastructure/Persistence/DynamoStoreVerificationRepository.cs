using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Stores;

namespace Koleksi.Infrastructure.Persistence;

/// <summary>
/// Store verification applications. See <see cref="IStoreVerificationRepository"/>.
/// </summary>
/// <remarks>
/// One item per store, in its owner's partition. The whole item is written each time: it holds no counter that something
/// else advances, so a conditional whole-item write loses nothing. Every write names the version it read, so two staff members
/// (or a staff member and the seller) cannot both succeed on the same application.
/// </remarks>
internal sealed class DynamoStoreVerificationRepository(IAmazonDynamoDB dynamo, DynamoOptions options) : IStoreVerificationRepository
{
    private const int MaxQueue = 200;

    public async Task<StoreVerification?> FindAsync(string userId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var response = await dynamo.GetItemAsync(
            new GetItemRequest { TableName = options.TableName, Key = StoreVerificationItem.KeyOf(userId), ConsistentRead = true },
            ct).ConfigureAwait(false);

        return response.Item is { Count: > 0 } item ? StoreVerificationItem.ToDomain(item) : null;
    }

    public async Task SubmitAsync(StoreVerification application, long expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(application);

        try
        {
            await dynamo.PutItemAsync(PutRequest(application, expectedVersion), ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            throw new ConcurrencyConflictException($"The verification application of '{application.UserId}' changed since it was read.");
        }
    }

    public async Task DecideAsync(StoreVerification application, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(audit);

        var put = PutRequest(application, expectedVersion);
        var writes = new List<TransactWriteItem>
        {
            new()
            {
                Put = new Put
                {
                    TableName = put.TableName,
                    Item = put.Item,
                    ConditionExpression = put.ConditionExpression,
                    ExpressionAttributeNames = put.ExpressionAttributeNames,
                    ExpressionAttributeValues = put.ExpressionAttributeValues,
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
            throw new ConcurrencyConflictException($"The verification application of '{application.UserId}' changed since it was read.");
        }
    }

    public async Task<IReadOnlyList<StoreVerification>> ListByStatusAsync(StoreVerificationStatus status, int limit, CancellationToken ct)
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
                    [":pk"] = Attr.S(DynamoTable.StoreVerificationQueuePkValue(status.ToString())),
                },
                ScanIndexForward = false,
                Limit = Math.Min(limit, MaxQueue),
            },
            ct).ConfigureAwait(false);

        return [.. (response.Items ?? []).Select(StoreVerificationItem.ToDomain)];
    }

    private PutItemRequest PutRequest(StoreVerification application, long expectedVersion)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal) { ["#v"] = StoreVerificationItem.VersionAttribute };
        var values = new Dictionary<string, AttributeValue>(StringComparer.Ordinal);

        // Version 0 means the application does not exist yet. Anything else must still be at the version that was read.
        string condition;
        if (expectedVersion == 0)
        {
            condition = $"attribute_not_exists({DynamoTable.Pk})";
            names.Remove("#v");
        }
        else
        {
            condition = "#v = :expected";
            values[":expected"] = Attr.N(expectedVersion);
        }

        return new PutItemRequest
        {
            TableName = options.TableName,
            Item = StoreVerificationItem.ToItem(application, expectedVersion + 1),
            ConditionExpression = condition,
            ExpressionAttributeNames = names.Count > 0 ? names : null,
            ExpressionAttributeValues = values.Count > 0 ? values : null,
        };
    }
}

internal static class StoreVerificationItem
{
    public const string TypeName = "StoreVerification";
    public const string VersionAttribute = "version";

    private const string UserIdAttr = "userId";
    private const string StatusAttr = "status";
    private const string NoteAttr = "note";
    private const string DocumentKeysAttr = "documentKeys";
    private const string SubmittedAtAttr = "submittedAt";
    private const string CompletedSalesAttr = "completedSales";
    private const string DecidedAtAttr = "decidedAt";
    private const string DecidedByAttr = "decidedBy";
    private const string DecisionReasonAttr = "decisionReason";
    private const string ReapplyAfterAttr = "reapplyAfter";

    public static Dictionary<string, AttributeValue> KeyOf(string userId) =>
        new(StringComparer.Ordinal)
        {
            [DynamoTable.Pk] = Attr.S(DynamoTable.UserPk(userId)),
            [DynamoTable.Sk] = Attr.S(DynamoTable.StoreVerificationSk()),
        };

    public static Dictionary<string, AttributeValue> ToItem(StoreVerification application, long version)
    {
        var item = KeyOf(application.UserId);
        item[DynamoTable.EntityType] = Attr.S(TypeName);
        item[UserIdAttr] = Attr.S(application.UserId);
        item[StatusAttr] = Attr.EnumValue(application.Status);
        item[NoteAttr] = Attr.S(application.Note);
        item[DocumentKeysAttr] = Attr.ListValue([.. application.DocumentKeys.Select(Attr.S)]);
        item[SubmittedAtAttr] = Attr.Instant(application.SubmittedAt);
        item[CompletedSalesAttr] = Attr.N(application.CompletedSalesAtApplication);
        item[DecidedAtAttr] = Attr.InstantOrNull(application.DecidedAt);
        item[DecidedByAttr] = Attr.SOrNull(application.DecidedBy);
        item[DecisionReasonAttr] = Attr.SOrNull(application.DecisionReason);
        item[ReapplyAfterAttr] = Attr.InstantOrNull(application.ReapplyAfter);
        item[VersionAttribute] = Attr.N(version);

        // The staff queue: one partition per state, newest first. A pending application is queued by when it was submitted, a
        // decided one by when it was decided.
        item[DynamoTable.AuctionEndPk] = Attr.S(DynamoTable.StoreVerificationQueuePkValue(application.Status.ToString()));
        item[DynamoTable.AuctionEndSk] = Attr.S(
            DynamoTable.StoreVerificationQueueSkValue(application.DecidedAt ?? application.SubmittedAt, application.UserId));

        return item;
    }

    public static StoreVerification ToDomain(Dictionary<string, AttributeValue> item) =>
        StoreVerification.Rehydrate(
            userId: item.GetString(UserIdAttr),
            status: item.GetEnum<StoreVerificationStatus>(StatusAttr),
            note: item.GetString(NoteAttr),
            documentKeys: item.TryGetValue(DocumentKeysAttr, out var keys) && keys.L is { } list
                ? list.Select(v => v.S).Where(s => s is not null).Select(s => s!)
                : [],
            submittedAt: item.GetInstant(SubmittedAtAttr),
            completedSales: item.GetInt(CompletedSalesAttr),
            decidedAt: item.GetInstantOrNull(DecidedAtAttr),
            decidedBy: item.GetStringOrNull(DecidedByAttr),
            decisionReason: item.GetStringOrNull(DecisionReasonAttr),
            reapplyAfter: item.GetInstantOrNull(ReapplyAfterAttr),
            version: item.GetLongOrDefault(VersionAttribute));
}
