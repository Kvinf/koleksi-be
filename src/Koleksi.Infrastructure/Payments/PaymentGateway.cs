using System.Text.Json;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Koleksi.Application.Abstractions;
using Koleksi.Domain.Common;
using Microsoft.Extensions.Logging;

namespace Koleksi.Infrastructure.Payments;

/// <summary>
/// Holds the webhook signing key, fetched once from Secrets Manager.
/// </summary>
/// <remarks>
/// <para>
/// The key is read by ARN using the Lambda's own role and kept in memory only. It is never
/// an environment variable, never in a template, and never in configuration — all three
/// are readable by anyone with console access to the function, and environment variables
/// in particular are printed by well-meaning diagnostic code.
/// </para>
/// <para>
/// Registered as a singleton so a warm execution environment fetches it once rather than
/// on every webhook, and so a Secrets Manager outage cannot stall payment processing that
/// was already working.
/// </para>
/// </remarks>
internal sealed class PaymentSecret(IAmazonSecretsManager secrets, PaymentOptions options) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _cached;

    // A gate rather than Lazy<Task<byte[]>>: Lazy caches a faulted task permanently, so a
    // single Secrets Manager blip on a cold start would leave this instance unable to
    // verify a webhook for the rest of the execution environment's life. Here a failed
    // fetch simply leaves the cache empty and the next webhook tries again.
    public void Dispose() => _gate.Dispose();

    public async Task<byte[]> GetAsync(CancellationToken ct)
    {
        if (_cached is { } ready)
        {
            return ready;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-check inside the gate: several concurrent webhooks on a cold start would
            // otherwise each make their own Secrets Manager call.
            if (_cached is { } raced)
            {
                return raced;
            }

            var response = await secrets.GetSecretValueAsync(
                new GetSecretValueRequest { SecretId = options.SecretArn },
                ct).ConfigureAwait(false);

            _cached = System.Text.Encoding.UTF8.GetBytes(
                response.SecretString
                ?? throw new InvalidOperationException(
                    "The payment webhook secret is empty. Signature verification cannot proceed."));

            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Talks to the payment processor and interprets its callbacks.
/// </summary>
/// <remarks>
/// <para>
/// The design specifies a gateway hand-off with no in-app method picker: the processor
/// owns QRIS, the e-wallets, and the virtual accounts. We never see a card number, a
/// wallet credential, or a bank token, which keeps the whole cardholder-data problem
/// outside our boundary.
/// </para>
/// <para>
/// <b>Checkout is scaffolded, verification is not.</b> Creating a payment session needs
/// the processor's live API contract and credentials, which are not part of this pass —
/// see <c>CONTINUATION.md</c>. Webhook verification is implemented in full regardless,
/// because it is the half that decides whether money moved, and shipping it half-done
/// would be worse than not shipping it.
/// </para>
/// </remarks>
internal sealed partial class PaymentGateway(
    PaymentSecret secret,
    PaymentOptions options,
    IHttpClientFactory httpClientFactory,
    ILogger<PaymentGateway> logger) : IPaymentGateway
{
    /// <summary>Name of the <see cref="IHttpClientFactory"/> client used for DOKU calls.</summary>
    public const string HttpClientName = "doku";

    /// <summary>Header the processor puts its signature in.</summary>
    private const string SignatureHeader = "Signature";

    /// <summary>DOKU Checkout's create-payment path; also the signed <c>Request-Target</c>.</summary>
    private const string CreatePaymentPath = "/checkout/v1/payment";

    /// <summary>
    /// Path DOKU posts notifications to (see <c>PaymentEndpoints</c>). DOKU signs the path of the Notification URL
    /// configured in its back office, so that URL must end in exactly this.
    /// </summary>
    internal const string NotificationPath = "/api/payments/webhook";

    /// <summary>DOKU reports <c>expired_date</c> as <c>yyyyMMddHHmmss</c> in UTC+7.</summary>
    private static readonly TimeSpan DokuOffset = TimeSpan.FromHours(7);

    public async Task<PaymentSession> CreateSessionAsync(PaymentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = DateTimeOffset.UtcNow;

        // Minutes, rounded up, at least one: DOKU takes a whole number of minutes and refuses zero.
        var dueMinutes = (int)Math.Max(1, Math.Ceiling((request.ExpiresAt - now).TotalMinutes));

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            order = new
            {
                amount = request.Amount.Rupiah,
                invoice_number = InvoiceFor(request.ReferenceId, now),
                callback_url = ReturnUrlFor(options.ReturnUrl, request.ReferenceId),
            },
            payment = new { payment_due_date = dueMinutes },
            customer = new { email = request.BuyerEmail },
        });

        byte[] key;
        try
        {
            key = await secret.GetAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogSecretUnavailable(logger, failure);
            throw DomainException.For(
                "payment.not_configured", "Online payment is not available right now. Please try again later.");
        }

        var requestId = Guid.NewGuid().ToString();
        var timestamp = DokuSignature.Timestamp(now);
        var signature = DokuSignature.Sign(
            key,
            DokuSignature.Component(options.ClientId, requestId, timestamp, CreatePaymentPath, DokuSignature.Digest(body)));

        using var message = new HttpRequestMessage(HttpMethod.Post, options.BaseUrl.TrimEnd('/') + CreatePaymentPath)
        {
            Content = new ByteArrayContent(body),
        };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        message.Headers.TryAddWithoutValidation("Client-Id", options.ClientId);
        message.Headers.TryAddWithoutValidation("Request-Id", requestId);
        message.Headers.TryAddWithoutValidation("Request-Timestamp", timestamp);
        message.Headers.TryAddWithoutValidation(SignatureHeader, signature);

        string responseText;
        System.Net.HttpStatusCode status;
        try
        {
            using var http = httpClientFactory.CreateClient(HttpClientName);
            using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
            status = response.StatusCode;
            responseText = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogCreateFailed(logger, request.ReferenceId, failure);
            throw DomainException.For(
                "payment.not_configured", "Online payment is not available right now. Please try again later.");
        }

        if ((int)status is < 200 or > 299)
        {
            // The body names the offending field ("order.amount must greater than 0"); it carries no secret.
            LogCreateRejected(logger, request.ReferenceId, (int)status, Truncate(responseText));
            throw DomainException.For(
                "payment.not_configured", "Online payment is not available right now. Please try again later.");
        }

        try
        {
            using var document = JsonDocument.Parse(responseText);
            var payment = document.RootElement.GetProperty("response").GetProperty("payment");
            var url = payment.GetProperty("url").GetString();

            if (!Uri.TryCreate(url, UriKind.Absolute, out var redirect) || redirect.Scheme != Uri.UriSchemeHttps)
            {
                throw new JsonException("DOKU returned no https payment url.");
            }

            // The shape only (host and path length): the last path segment is the buyer's one-time payment token.
            var path = redirect.AbsolutePath;
            var tokenOffset = path.LastIndexOf('/') + 1;
            LogSessionCreated(logger, request.ReferenceId, redirect.Host, tokenOffset, path.Length);

            var expiresAt = request.ExpiresAt;
            if (payment.TryGetProperty("expired_date", out var expired)
                && DateTime.TryParseExact(
                    expired.GetString(), "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var local))
            {
                expiresAt = new DateTimeOffset(local, DokuOffset);
            }

            return new PaymentSession(request.ReferenceId, redirect, null, expiresAt);
        }
        catch (Exception failure) when (failure is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            LogCreateRejected(logger, request.ReferenceId, (int)status, "unreadable response");
            throw DomainException.For(
                "payment.not_configured", "Online payment is not available right now. Please try again later.");
        }
    }

    private static string Truncate(string text) => text.Length <= 300 ? text : text[..300];

    /// <summary>
    /// The invoice number sent to DOKU: the order number plus an attempt suffix, <c>KLK-2ZC9RG3C-T1794816000</c>.
    /// </summary>
    /// <remarks>
    /// Every payment attempt for an order is its own DOKU transaction, and DOKU wants a fresh invoice number for
    /// each, so a retry cannot reuse the order number. Letters, digits and hyphens only (DOKU refuses symbols on
    /// some channels) and 24 characters, inside the 30 allowed when cards are enabled.
    /// </remarks>
    internal static string InvoiceFor(string orderNumber, DateTimeOffset now) =>
        $"{orderNumber}-T{now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Where DOKU sends the buyer back to: the configured return page with the order number appended, so that page
    /// knows which order to wait for. The number is not a secret; the page still reads the order through the API as
    /// the signed-in buyer, which checks ownership.
    /// </summary>
    internal static string ReturnUrlFor(string returnUrl, string orderNumber) =>
        $"{returnUrl}{(returnUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?')}order={Uri.EscapeDataString(orderNumber)}";

    /// <summary>The order number inside an invoice number from <see cref="InvoiceFor"/>; a plain one is returned as is.</summary>
    internal static string OrderNumberFrom(string invoice)
    {
        var cut = invoice.LastIndexOf("-T", StringComparison.Ordinal);
        if (cut > 0)
        {
            var attempt = invoice.AsSpan(cut + 2);
            if (attempt.Length is >= 9 and <= 12 && attempt.IndexOfAnyExceptInRange('0', '9') < 0)
            {
                return invoice[..cut];
            }
        }

        return invoice;
    }

    public PaymentNotification? VerifyAndParseWebhook(
        string rawBody, IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(rawBody);
        ArgumentNullException.ThrowIfNull(headers);

        // Blocking on an async fetch is not something to do lightly, but the interface is
        // synchronous by design — it must be callable from a request filter before the
        // body is bound — and the secret is cached after the first webhook, so this waits
        // only on a cold start.
        byte[] key;
        try
        {
            key = secret.GetAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // Not a forged webhook and not a bug in the notification: the signing key could not be read
            // (Secrets Manager unreachable or throttled, an empty secret). The cause is logged here, at
            // error level; the caller answers 503 so the gateway delivers the notification again, rather
            // than a generic 500 that hides what is wrong.
            LogSecretUnavailable(logger, failure);
            throw new PaymentVerificationUnavailableException(
                "The payment webhook signing key could not be read.", failure);
        }

        headers.TryGetValue(SignatureHeader, out var signature);
        headers.TryGetValue("Request-Id", out var requestId);
        headers.TryGetValue("Request-Timestamp", out var timestamp);

        if (!DokuSignature.IsAuthentic(
                key, options.ClientId, requestId, timestamp, NotificationPath, rawBody, signature, DateTimeOffset.UtcNow))
        {
            // Logged without the body and without the offered signature. A forged webhook
            // is attacker-controlled text, and writing it to CloudWatch puts it in front of
            // whoever reads the logs.
            LogSignatureRejected(logger);
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(rawBody);
            var root = document.RootElement;

            var invoice = Text(root, "order", "invoice_number");
            var amountText = Text(root, "order", "amount");
            var statusText = Text(root, "transaction", "status");

            if (string.IsNullOrWhiteSpace(invoice)
                || !long.TryParse(amountText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rupiah)
                || Money.TryFromRupiah(rupiah) is not { } amount)
            {
                LogPayloadUnreadable(logger);
                return null;
            }

            var status = MapStatus(statusText);

            // Our Request-Id from the create call, echoed back; the best reconciliation handle DOKU gives.
            var reference = Text(root, "transaction", "original_request_id") ?? string.Empty;

            // Deliberately not DOKU's per-delivery Request-Id: it may change on a retry, which would defeat
            // deduplication. Invoice + status + our own reference is stable across redeliveries.
            return new PaymentNotification(
                ReferenceId: OrderNumberFrom(invoice),
                Status: status,
                SettledAmount: amount,
                ProcessorReference: reference,
                EventId: DeriveEventId(null, invoice, status, reference));
        }
        catch (JsonException)
        {
            // The signature verified, so this is our processor sending a shape we do not
            // understand — a contract change, not an attack. Still refused: acting on a
            // payload we cannot read is how an order gets marked paid by accident.
            LogPayloadUnreadable(logger);
            return null;
        }
    }

    /// <summary>
    /// The key a notification is deduplicated on: the processor's own event id when it sends one,
    /// otherwise order + status + transaction.
    /// </summary>
    /// <remarks>
    /// Keyed on the transaction id alone (the old fallback), a "pending" notification and the later
    /// "settled" one for the same transaction shared a key, and the idempotency store replayed the
    /// first answer for the second, so a payment was never applied (QA D-02). The status is part of
    /// the key so each state change is its own event, while a redelivery of the same one still matches.
    /// </remarks>
    internal static string DeriveEventId(string? eventId, string orderId, PaymentStatus status, string? transactionId) =>
        !string.IsNullOrWhiteSpace(eventId)
            ? eventId
            : $"{orderId}:{status}:{transactionId}";

    /// <summary>Reads <c>parent.child</c> as text whether DOKU sent it as a string or a number; <c>null</c> if absent.</summary>
    private static string? Text(JsonElement root, string parent, string child)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(parent, out var outer)
            || outer.ValueKind != JsonValueKind.Object
            || !outer.TryGetProperty(child, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    internal static PaymentStatus MapStatus(string? status) => status?.ToUpperInvariant() switch
    {
        "SUCCESS" => PaymentStatus.Settled,
        "PENDING" => PaymentStatus.Pending,
        "EXPIRED" => PaymentStatus.Expired,

        // Everything else (FAILED, REFUNDED, VOIDED, anything unrecognised) is treated as not-paid. The
        // default must never be "settled": an unknown status that defaults to paid is an
        // order shipped for free.
        _ => PaymentStatus.Failed,
    };

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "A payment webhook could not be verified because its signing key could not be read. The gateway will be told to retry.")]
    private static partial void LogSecretUnavailable(ILogger logger, Exception failure);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "DOKU could not be reached to create a payment for {ReferenceId}.")]
    private static partial void LogCreateFailed(ILogger logger, string referenceId, Exception failure);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "DOKU refused or returned an unreadable payment for {ReferenceId}: HTTP {Status}, {Detail}")]
    private static partial void LogCreateRejected(ILogger logger, string referenceId, int status, string detail);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "DOKU created a payment for {ReferenceId}: host {Host}, token starts at path offset {TokenOffset} of {PathLength}.")]
    private static partial void LogSessionCreated(ILogger logger, string referenceId, string host, int tokenOffset, int pathLength);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "A payment webhook failed signature verification and was discarded.")]
    private static partial void LogSignatureRejected(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "A payment webhook verified but could not be parsed. Check the processor's contract.")]
    private static partial void LogPayloadUnreadable(ILogger logger);
}
