using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Admin;
using Koleksi.Domain.Users;

namespace Koleksi.Infrastructure.Persistence;

/// <summary>
/// Stores each account's one profile document in the single table.
/// </summary>
/// <remarks>
/// A plain conditional put for both add and update, unlike <c>DynamoListingRepository</c>'s
/// update: a profile has no externally maintained counter analogous to a listing's view
/// count, so there is no attribute a put would have to be careful not to clobber.
/// </remarks>
internal sealed class DynamoProfileRepository(IAmazonDynamoDB dynamo, DynamoOptions options)
    : IProfileRepository
{
    private const int MaxQueue = 200;

    public async Task<UserProfile?> FindAsync(string userId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var response = await dynamo.GetItemAsync(
            new GetItemRequest
            {
                TableName = options.TableName,
                Key = KeyOf(userId),

                // A save must be visible on the very next read — the profile screen
                // reloads onto the just-saved copy after every submit.
                ConsistentRead = true,
            },
            ct).ConfigureAwait(false);

        return response.Item is { Count: > 0 } item ? ProfileItem.ToDomain(item) : null;
    }

    public async Task AddAsync(UserProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        try
        {
            await dynamo.PutItemAsync(
                new PutItemRequest
                {
                    TableName = options.TableName,
                    Item = ProfileItem.ToItem(profile),
                    ConditionExpression = $"attribute_not_exists({DynamoTable.Pk})",
                },
                ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            throw new ConcurrencyConflictException($"Account '{profile.Id}' already has a profile.");
        }
    }

    public async Task UpdateAsync(UserProfile profile, long expectedVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        try
        {
            await dynamo.PutItemAsync(
                new PutItemRequest
                {
                    TableName = options.TableName,
                    Item = ProfileItem.ToItem(profile),
                    ConditionExpression = "#v = :expected",
                    ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["#v"] = ProfileItem.VersionAttribute,
                    },
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                    {
                        [":expected"] = Attr.N(expectedVersion),
                    },
                },
                ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            throw new ConcurrencyConflictException($"Profile for '{profile.Id}' changed concurrently.");
        }
    }

    public async Task DecideIdVerificationAsync(UserProfile profile, long expectedVersion, AuditEntry audit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(audit);

        var writes = new List<TransactWriteItem>
        {
            new()
            {
                Put = new Put
                {
                    TableName = options.TableName,
                    Item = ProfileItem.ToItem(profile),
                    ConditionExpression = "#v = :expected",
                    ExpressionAttributeNames = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["#v"] = ProfileItem.VersionAttribute,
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
            throw new ConcurrencyConflictException($"Profile for '{profile.Id}' changed concurrently.");
        }
    }

    public async Task<IReadOnlyList<UserProfile>> ListPendingIdVerificationsAsync(int limit, CancellationToken ct)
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
                    [":pk"] = Attr.S(DynamoTable.IdVerificationQueuePkValue()),
                },
                ScanIndexForward = false,
                Limit = Math.Min(limit, MaxQueue),
            },
            ct).ConfigureAwait(false);

        return [.. (response.Items ?? []).Select(ProfileItem.ToDomain)];
    }

    private static Dictionary<string, AttributeValue> KeyOf(string userId) =>
        new(StringComparer.Ordinal)
        {
            [DynamoTable.Pk] = Attr.S(DynamoTable.UserPk(userId)),
            [DynamoTable.Sk] = Attr.S(DynamoTable.ProfileSk()),
        };
}
