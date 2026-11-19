using System.Collections.Concurrent;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Koleksi.Application.Abstractions;

namespace Koleksi.Infrastructure.Persistence;

/// <summary>
/// <see cref="IAccountAliasStore"/> as two small items, written together so the pair can never be half there:
/// <c>ALIAS#{signInId}</c> points at the marketplace account and <c>ALIASOF#{marketplaceId}</c> points back.
/// </summary>
/// <remarks>
/// Every authenticated request asks <see cref="FindMarketplaceIdAsync"/> once. A sign-in account with no alias (nearly
/// all of them) is remembered as such for a minute; an alias is remembered for the life of the process, because it
/// never changes.
/// </remarks>
internal sealed class DynamoAccountAliasStore(IAmazonDynamoDB dynamo, DynamoOptions options) : IAccountAliasStore
{
    private const string Sk = "#META";
    private const string TargetAttr = "target";
    private static readonly TimeSpan NoAliasMemory = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (string? MarketplaceId, DateTimeOffset Until)> _known = new(StringComparer.Ordinal);

    public async Task<string?> FindMarketplaceIdAsync(string signInId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signInId);

        if (_known.TryGetValue(signInId, out var known) && (known.MarketplaceId is not null || known.Until > DateTimeOffset.UtcNow))
        {
            return known.MarketplaceId;
        }

        var found = await ReadAsync($"ALIAS#{signInId}", ct).ConfigureAwait(false);
        _known[signInId] = (found, DateTimeOffset.UtcNow + NoAliasMemory);
        return found;
    }

    public Task<string?> FindSignInIdAsync(string marketplaceId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(marketplaceId);
        return ReadAsync($"ALIASOF#{marketplaceId}", ct);
    }

    public async Task<bool> LinkAsync(string signInId, string marketplaceId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signInId);
        ArgumentException.ThrowIfNullOrWhiteSpace(marketplaceId);

        if (string.Equals(signInId, marketplaceId, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            await dynamo.TransactWriteItemsAsync(
                new TransactWriteItemsRequest
                {
                    TransactItems =
                    [
                        Put($"ALIAS#{signInId}", marketplaceId),
                        Put($"ALIASOF#{marketplaceId}", signInId),
                    ],
                },
                ct).ConfigureAwait(false);
        }
        catch (TransactionCanceledException)
        {
            // Either side already exists. The same pair again is a retry and counts as done; anything else is refused.
            var forward = await ReadAsync($"ALIAS#{signInId}", ct).ConfigureAwait(false);
            var back = await ReadAsync($"ALIASOF#{marketplaceId}", ct).ConfigureAwait(false);
            return string.Equals(forward, marketplaceId, StringComparison.Ordinal)
                && string.Equals(back, signInId, StringComparison.Ordinal);
        }

        _known[signInId] = (marketplaceId, DateTimeOffset.MaxValue);
        return true;
    }

    private TransactWriteItem Put(string pk, string target) => new()
    {
        Put = new Put
        {
            TableName = options.TableName,
            Item = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
            {
                [DynamoTable.Pk] = new AttributeValue { S = pk },
                [DynamoTable.Sk] = new AttributeValue { S = Sk },
                [TargetAttr] = new AttributeValue { S = target },
            },
            ConditionExpression = $"attribute_not_exists({DynamoTable.Pk})",
        },
    };

    private async Task<string?> ReadAsync(string pk, CancellationToken ct)
    {
        var response = await dynamo.GetItemAsync(
            new GetItemRequest
            {
                TableName = options.TableName,
                Key = new Dictionary<string, AttributeValue>(StringComparer.Ordinal)
                {
                    [DynamoTable.Pk] = new AttributeValue { S = pk },
                    [DynamoTable.Sk] = new AttributeValue { S = Sk },
                },
                ConsistentRead = true,
            },
            ct).ConfigureAwait(false);

        return response.Item is { Count: > 0 } item && item.TryGetValue(TargetAttr, out var target) ? target.S : null;
    }
}
