using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Koleksi.Application.Abstractions;

namespace Koleksi.Infrastructure.Delivery;

/// <summary>Where the Biteship API key comes from. Secrets Manager in a stage; a fixed value in a test.</summary>
internal interface IBiteshipApiKey
{
    /// <exception cref="ShipmentBookingException">The key could not be read, or is a live key where only the sandbox is allowed.</exception>
    Task<string> GetAsync(CancellationToken ct);
}

/// <summary>
/// The Biteship API key, read once from Secrets Manager (<see cref="DeliveryOptions.ApiKeySecretArn"/>) and kept in memory.
/// </summary>
/// <remarks>
/// A gate rather than <c>Lazy&lt;Task&gt;</c> so a failed first read is not cached for the life of the instance. The secret
/// is the bare key, put in place by a person. A <c>biteship_live.</c> key is refused unless the stage allows live keys, which
/// is what keeps a stage on the sandbox until someone decides otherwise.
/// </remarks>
internal sealed class BiteshipApiKey(IAmazonSecretsManager secrets, DeliveryOptions options) : IBiteshipApiKey, IDisposable
{
    internal const string LivePrefix = "biteship_live.";

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? cached;

    public void Dispose() => gate.Dispose();

    public async Task<string> GetAsync(CancellationToken ct)
    {
        if (cached is { } ready)
        {
            return ready;
        }

        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (cached is { } raced)
            {
                return raced;
            }

            string key;
            if (!string.IsNullOrWhiteSpace(options.ApiKey))
            {
                // Supplied inline from a free SSM parameter through the environment; same live-key rule applies below.
                key = options.ApiKey.Trim();
            }
            else
            {
                try
                {
                    var response = await secrets.GetSecretValueAsync(
                        new GetSecretValueRequest { SecretId = options.ApiKeySecretArn }, ct).ConfigureAwait(false);
                    key = response.SecretString?.Trim() ?? string.Empty;
                }
                catch (Exception failure) when (failure is AmazonSecretsManagerException or HttpRequestException or TimeoutException)
                {
                    throw new ShipmentBookingException(
                        "shipment.booking_unavailable", "The Biteship API key could not be read.", failure);
                }
            }

            if (key.Length == 0)
            {
                throw new ShipmentBookingException("shipment.booking_unavailable", "The Biteship API key secret is empty.");
            }

            if (key.StartsWith(LivePrefix, StringComparison.Ordinal) && !options.AllowLiveKeys)
            {
                // Never cached and never logged: the refusal names the rule, not the key.
                throw new ShipmentBookingException(
                    "shipment.booking_unavailable",
                    "This stage only allows Biteship's sandbox, and the configured key is a live key.");
            }

            cached = key;
            return key;
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>What Biteship says about one order. Every field may be absent: the docs say to treat them all as nullable.</summary>
internal sealed record BiteshipOrder(
    string Id, string? ReferenceId, string? Waybill, string? Status, IReadOnlyList<BiteshipHistoryItem>? History = null, string? Link = null);

/// <summary>One courier service's price for a parcel, as Biteship quotes it.</summary>
internal sealed record BiteshipRate(string Company, string Service, string? ServiceName, long Price, int Days);

/// <summary>One step of a parcel's journey as Biteship reports it.</summary>
internal sealed record BiteshipHistoryItem(string? Status, string? Note, DateTimeOffset? UpdatedAt);

/// <summary>The two Biteship calls this system makes: create an order, and read one back.</summary>
internal sealed class BiteshipClient(IHttpClientFactory httpClients, IBiteshipApiKey apiKey)
{
    public const string HttpClientName = "biteship";

    /// <summary>Biteship's error code for "this reference id was used before": the earlier booking is the answer.</summary>
    internal const long DuplicateReferenceCode = 40002060;

    /// <summary>Biteship's code for an order id it does not know.</summary>
    internal const long OrderNotFoundCode = 40002057;

    /// <summary>Creates an order. A repeat of a reference id returns the order already made.</summary>
    /// <exception cref="ShipmentBookingException">Refused, unreachable, or answered in a shape we cannot read.</exception>
    public async Task<BiteshipOrder> CreateOrderAsync(IReadOnlyDictionary<string, object?> body, CancellationToken ct)
    {
        using var request = await BuildAsync(HttpMethod.Post, "/v1/orders", ct).ConfigureAwait(false);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        var (status, document) = await SendAsync(request, ct).ConfigureAwait(false);
        using (document)
        {
            var root = document.RootElement;
            if (IsSuccess(root))
            {
                return Read(root) ?? throw new ShipmentBookingException(
                    "shipment.booking_failed", "Biteship accepted the order but returned no order id.");
            }

            var code = Number(root, "code");
            if (code == DuplicateReferenceCode && root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                var existingId = Text(details, "order_id");
                if (existingId is not null)
                {
                    return new BiteshipOrder(existingId, Text(details, "reference_id"), Text(details, "waybill_id"), null);
                }
            }

            throw Refusal(status, code, Text(root, "error"));
        }
    }

    /// <summary>Reads an order back. <c>null</c> when Biteship says it does not exist.</summary>
    /// <exception cref="ShipmentBookingException">Unreachable, or refused for another reason.</exception>
    public async Task<BiteshipOrder?> GetOrderAsync(string orderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        using var request = await BuildAsync(HttpMethod.Get, $"/v1/orders/{Uri.EscapeDataString(orderId)}", ct).ConfigureAwait(false);
        var (status, document) = await SendAsync(request, ct).ConfigureAwait(false);
        using (document)
        {
            var root = document.RootElement;
            if (IsSuccess(root))
            {
                return Read(root);
            }

            var code = Number(root, "code");
            if (code == OrderNotFoundCode || status == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            throw Refusal(status, code, Text(root, "error"));
        }
    }

    private async Task<HttpRequestMessage> BuildAsync(HttpMethod method, string path, CancellationToken ct)
    {
        var key = await apiKey.GetAsync(ct).ConfigureAwait(false);
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private async Task<(System.Net.HttpStatusCode Status, JsonDocument Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var client = httpClients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if ((int)response.StatusCode >= 500)
            {
                throw new ShipmentBookingException(
                    "shipment.booking_unavailable", $"Biteship answered {(int)response.StatusCode}.");
            }

            try
            {
                var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    document.Dispose();
                    throw new ShipmentBookingException("shipment.booking_failed", "Biteship answered with something that is not an object.");
                }

                return (response.StatusCode, document);
            }
            catch (JsonException failure)
            {
                throw new ShipmentBookingException("shipment.booking_failed", "Biteship's answer was not JSON.", failure);
            }
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new ShipmentBookingException("shipment.booking_unavailable", "Biteship could not be reached.", failure);
        }
    }

    private static bool IsSuccess(JsonElement root) =>
        root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;

    private static BiteshipOrder? Read(JsonElement root)
    {
        var id = Text(root, "id");
        if (id is null)
        {
            return null;
        }

        string? waybill = null;
        string? link = null;
        List<BiteshipHistoryItem>? history = null;
        if (root.TryGetProperty("courier", out var courier) && courier.ValueKind == JsonValueKind.Object)
        {
            waybill = Text(courier, "waybill_id");
            link = Text(courier, "link");

            if (courier.TryGetProperty("history", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                history = [];
                foreach (var item in items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
                {
                    DateTimeOffset? at = DateTimeOffset.TryParse(
                        Text(item, "updated_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                        ? parsed
                        : null;
                    history.Add(new BiteshipHistoryItem(Text(item, "status"), Text(item, "note"), at));
                }
            }
        }

        return new BiteshipOrder(id, Text(root, "reference_id"), waybill, Text(root, "status"), history, link);
    }

    /// <summary>
    /// The printable label's PDF link. <c>null</c> when Biteship will not give one (the plan may not include it, or the
    /// order is unknown): the caller prints its own label instead. An outage still throws.
    /// </summary>
    public async Task<string?> GetLabelUrlAsync(string orderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        using var request = await BuildAsync(
            HttpMethod.Get, $"/v1/orders/{Uri.EscapeDataString(orderId)}/shipping_labels?paper_size=10x15cm", ct).ConfigureAwait(false);
        var (_, document) = await SendAsync(request, ct).ConfigureAwait(false);
        using (document)
        {
            var root = document.RootElement;
            if (IsSuccess(root) && root.TryGetProperty("shipping_label", out var label) && label.ValueKind == JsonValueKind.Object)
            {
                var url = Text(label, "file_url");

                // Only ever hand the browser an https link.
                return url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps
                    ? url
                    : null;
            }

            return null;
        }
    }

    /// <summary>
    /// The courier companies (Biteship's codes, e.g. <c>jne</c>) that quote a price between two postal codes, i.e. that serve the route.
    /// An empty set means none do; <c>null</c> means Biteship could not answer.
    /// </summary>
    public async Task<IReadOnlySet<string>?> GetServedCompaniesAsync(
        string originPostalCode, string destinationPostalCode, IReadOnlyCollection<string> companies, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["origin_postal_code"] = int.TryParse(originPostalCode, NumberStyles.None, CultureInfo.InvariantCulture, out var from) ? from : 0,
            ["destination_postal_code"] = int.TryParse(destinationPostalCode, NumberStyles.None, CultureInfo.InvariantCulture, out var to) ? to : 0,
            ["couriers"] = string.Join(',', companies),
            ["items"] = new[]
            {
                new Dictionary<string, object?> { ["name"] = "parcel", ["value"] = 100_000, ["quantity"] = 1, ["weight"] = 1000 },
            },
        };

        using var request = await BuildAsync(HttpMethod.Post, "/v1/rates/couriers", ct).ConfigureAwait(false);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        var (_, document) = await SendAsync(request, ct).ConfigureAwait(false);
        using (document)
        {
            var root = document.RootElement;
            if (!IsSuccess(root))
            {
                // 40001010: "no courier serves this route". Any other refusal (plan, key, quota) says nothing about the route.
                return Number(root, "code") == 40001010 ? new HashSet<string>(StringComparer.Ordinal) : null;
            }

            var served = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pricing.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
                {
                    if (Text(item, "courier_code") is { } company)
                    {
                        served.Add(company);
                    }
                }
            }

            return served;
        }
    }

    /// <summary>
    /// What each requested courier service charges for this parcel on this route. An empty list means no courier serves the
    /// route; <c>null</c> means Biteship could not answer (plan, key, quota, outage), which says nothing about the route.
    /// </summary>
    public async Task<IReadOnlyList<BiteshipRate>?> GetRatesAsync(
        string originPostalCode, string destinationPostalCode, int weightGrams, long itemValueRupiah,
        IReadOnlyCollection<string> companies, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["origin_postal_code"] = int.TryParse(originPostalCode, NumberStyles.None, CultureInfo.InvariantCulture, out var from) ? from : 0,
            ["destination_postal_code"] = int.TryParse(destinationPostalCode, NumberStyles.None, CultureInfo.InvariantCulture, out var to) ? to : 0,
            ["couriers"] = string.Join(',', companies),
            ["items"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["name"] = "parcel", ["value"] = Math.Max(itemValueRupiah, 0), ["quantity"] = 1, ["weight"] = Math.Max(weightGrams, 1),
                },
            },
        };

        using var request = await BuildAsync(HttpMethod.Post, "/v1/rates/couriers", ct).ConfigureAwait(false);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        var (_, document) = await SendAsync(request, ct).ConfigureAwait(false);
        using (document)
        {
            var root = document.RootElement;
            if (!IsSuccess(root))
            {
                return Number(root, "code") == 40001010 ? [] : null;
            }

            var rates = new List<BiteshipRate>();
            if (root.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in pricing.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
                {
                    var company = Text(item, "courier_code");
                    var service = Text(item, "courier_service_code");
                    var price = Number(item, "price");
                    if (company is null || service is null || price is null or < 0)
                    {
                        continue;
                    }

                    rates.Add(new BiteshipRate(
                        company, service, Text(item, "courier_service_name"), price.Value,
                        SlowestDays(Text(item, "shipment_duration_range"), Text(item, "shipment_duration_unit"))));
                }
            }

            return rates;
        }
    }

    /// <summary>"2 - 3" days is 3; a single "1" is 1; hours or anything unreadable counts as 1 to 3 days at the least.</summary>
    internal static int SlowestDays(string? range, string? unit)
    {
        if (string.Equals(unit, "hours", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        var slowest = 0;
        foreach (var part in (range ?? string.Empty).Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days > slowest)
            {
                slowest = days;
            }
        }

        return slowest > 0 ? slowest : 3;
    }

    /// <summary>The refusal, without echoing anything the seller or buyer typed.</summary>
    private static ShipmentBookingException Refusal(System.Net.HttpStatusCode status, long? code, string? error)
    {
        var shipmentCode = code switch
        {
            // Address problems the seller or buyer can fix: a postal code Biteship does not know, a missing contact or address.
            40002010 or 40002011 or 40002020 or 40002014 or 40002015 or 40002016 or 40002017 or 40002018 or 40002019
                => "shipment.address_invalid",
            // Not the seller's doing and not fixable by retrying with the same input: balance, plan, quota, key.
            40009001 or 40009002 or 40009003 or 40009004 or 42200000 or 42200002 or 40200000 or 40002001 or 40002002 or 40002003
                or 40000001 or 40101001 or 40101002 or 40101003 or 40301001 or 40301002
                => "shipment.booking_unavailable",
            _ => "shipment.booking_failed",
        };

        return new ShipmentBookingException(
            shipmentCode,
            string.Create(CultureInfo.InvariantCulture, $"Biteship refused the request ({(int)status}, code {code?.ToString(CultureInfo.InvariantCulture) ?? "none"}): {error}"));
    }

    private static string? Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;
}
