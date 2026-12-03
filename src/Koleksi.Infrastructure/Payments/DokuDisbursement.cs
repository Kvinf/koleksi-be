using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Orders;
using Koleksi.Application.Features.Sellers;
using Koleksi.Domain.Orders;
using Microsoft.Extensions.Logging;

namespace Koleksi.Infrastructure.Payments;

/// <summary>The Kirim DOKU credentials, read once from Secrets Manager (<see cref="PayoutOptions.SecretArn"/>).</summary>
/// <remarks>
/// The secret is one JSON object, put in place by a person (never by code or a template):
/// <code>
/// { "clientSecret": "...", "privateKeyPem": "-----BEGIN PRIVATE KEY-----...", "customerNumber": "62812...",
///   "senderFirstName": "...", "senderLastName": "...", "senderPersonalId": "...", "senderPersonalIdType": "KTP",
///   "senderCountryCode": "ID" }
/// </code>
/// The sender fields are the platform's own details, which DOKU asks for on every transfer. Nothing here is logged.
/// </remarks>
internal sealed class DokuPayoutCredentials
{
    public required byte[] ClientSecret { get; init; }
    public required RSA PrivateKey { get; init; }
    public required string CustomerNumber { get; init; }
    public required string SenderFirstName { get; init; }
    public required string SenderLastName { get; init; }
    public required string SenderPersonalId { get; init; }
    public required string SenderPersonalIdType { get; init; }
    public required string SenderCountryCode { get; init; }

    /// <summary>Reads the secret's JSON. Returns <c>null</c> (never throws) when a field is missing or the key is unreadable.</summary>
    public static DokuPayoutCredentials? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            string? Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                    ? value.GetString()!.Trim()
                    : null;

            var secret = Text("clientSecret");
            var pem = Text("privateKeyPem");
            var customer = Text("customerNumber");
            var first = Text("senderFirstName");
            var personalId = Text("senderPersonalId");
            if (secret is null || pem is null || customer is null || first is null || personalId is null)
            {
                return null;
            }

            var rsa = RSA.Create();
            try
            {
                rsa.ImportFromPem(pem.Replace("\\n", "\n", StringComparison.Ordinal));
            }
            catch (Exception failure) when (failure is ArgumentException or CryptographicException)
            {
                rsa.Dispose();
                return null;
            }

            return new DokuPayoutCredentials
            {
                ClientSecret = Encoding.UTF8.GetBytes(secret),
                PrivateKey = rsa,
                CustomerNumber = customer,
                SenderFirstName = first,
                SenderLastName = Text("senderLastName") ?? first,
                SenderPersonalId = personalId,
                SenderPersonalIdType = Text("senderPersonalIdType") ?? "KTP",
                SenderCountryCode = Text("senderCountryCode") ?? "ID",
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Fetches and caches <see cref="DokuPayoutCredentials"/>. A missing or unfinished secret is retried after a minute, not on every call.</summary>
/// <summary>Where the adapter gets its credentials; a seam so the adapter can be tested without Secrets Manager.</summary>
internal interface IDokuPayoutCredentialSource
{
    /// <summary>The credentials, or <c>null</c> when the secret does not hold usable values yet.</summary>
    Task<DokuPayoutCredentials?> GetAsync(CancellationToken ct);
}

internal sealed class DokuPayoutSecret(IAmazonSecretsManager secrets, PayoutOptions options) : IDokuPayoutCredentialSource, IDisposable
{
    private static readonly TimeSpan RetryUnusableAfter = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DokuPayoutCredentials? _cached;
    private DateTimeOffset _retryAt = DateTimeOffset.MinValue;

    /// <summary>The credentials, or <c>null</c> when the secret does not hold usable values yet.</summary>
    public async Task<DokuPayoutCredentials?> GetAsync(CancellationToken ct)
    {
        if (_cached is { } ready)
        {
            return ready;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cached is { } raced)
            {
                return raced;
            }

            if (DateTimeOffset.UtcNow < _retryAt)
            {
                return null;
            }

            var response = await secrets.GetSecretValueAsync(new GetSecretValueRequest { SecretId = options.SecretArn }, ct)
                .ConfigureAwait(false);
            _cached = DokuPayoutCredentials.Parse(response.SecretString);
            if (_cached is null)
            {
                _retryAt = DateTimeOffset.UtcNow + RetryUnusableAfter;
            }

            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        _cached?.PrivateKey.Dispose();
    }
}

/// <summary>
/// Pays sellers through Kirim DOKU (SNAP), in DOKU's <b>sandbox</b> only (<see cref="PayoutOptions.Validate"/> refuses
/// any other host).
/// </summary>
/// <remarks>
/// <para>
/// One send is: a B2B access token (cached for most of its 15 minutes), an account inquiry (checks the account and
/// returns the <c>sessionId</c> a transfer needs), the transfer itself with <see cref="Payout.TransferReference"/> as
/// <c>partnerReferenceNo</c>, then one status check so a transfer DOKU settles at once is recorded as paid at once.
/// </para>
/// <para>
/// <b>What a failure means.</b> Anything before the transfer request leaves DOKU without a transfer, so it is a plain
/// refusal and may simply be tried again. Once the transfer request is on the wire, a timeout, a server error or an
/// unreadable answer is "unknown": the caller asks about the reference before it would ever send again.
/// </para>
/// <para>
/// Logged: the order number, the step, the HTTP status and DOKU's <c>responseCode</c>. Never the account number, the
/// holder name, a body, a token or a signature.
/// </para>
/// <para>
/// <b>Not confirmed from DOKU's documentation</b> (their response-code table is missing): the <c>CHANNEL-ID</c> value
/// (<see cref="PayoutOptions.ChannelId"/>), the status check's <c>serviceCode</c> (<see cref="PayoutOptions.StatusServiceCode"/>),
/// and which client id SNAP expects. All three are configuration, so a sandbox run can correct them without a code change.
/// </para>
/// </remarks>
internal sealed partial class DokuDisbursement(
    IDokuPayoutCredentialSource secret,
    PayoutOptions options,
    IHttpClientFactory httpClientFactory,
    ILogger<DokuDisbursement> logger) : IEscrowPayout, Koleksi.Application.Features.Sellers.IBankNameLookup, IDisposable
{
    public const string HttpClientName = "doku-payout";
    public const string NotConfigured = "payout.not_configured";

    internal const string TokenPath = "/authorization/v1/access-token/b2b";
    internal const string InquiryPath = "/snap/v1.1/emoney/bank-account-inquiry";
    internal const string TransferPath = "/snap/v1.1/emoney/transfer-bank";

    // DOKU's documented path for the Kirim DOKU status check. It reads like a QRIS path; it is what the page says.
    internal const string StatusPath = "/snap/v1.1/qr/qr-mpm-status";

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpiresAt;

    public void Dispose() => _tokenGate.Dispose();

    public async Task<PayoutResult> SendAsync(Payout payout, PayoutDestination destination, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payout);
        ArgumentNullException.ThrowIfNull(destination);

        var credentials = await CredentialsAsync(payout, ct).ConfigureAwait(false);
        if (credentials is null)
        {
            return PayoutResult.Refused(NotConfigured, retryable: false);
        }

        var amount = new { value = AmountText(payout.Amount.Rupiah), currency = "IDR" };

        // 1. Account inquiry. Nothing has been sent if this fails.
        var inquiry = await CallAsync(
            credentials, InquiryPath, payout.OrderNumber, "inquiry",
            new
            {
                customerNumber = credentials.CustomerNumber,
                amount,
                beneficiaryAccountNumber = destination.AccountNumber,
                partnerReferenceNo = payout.TransferReference,
                additionalInfo = new
                {
                    beneficiaryBankCode = destination.BankCode,
                    beneficiaryAccountName = destination.AccountHolderName,
                    senderCountryCode = credentials.SenderCountryCode,
                    channelCode = options.ChannelCode,
                },
            },
            ct).ConfigureAwait(false);

        if (inquiry.Failure is { } inquiryFailure)
        {
            return inquiryFailure.Outcome == PayoutOutcome.Unknown
                ? PayoutResult.Refused(inquiryFailure.Error ?? "provider_unavailable", retryable: true)
                : inquiryFailure;
        }

        var sessionId = inquiry.Text("sessionId");
        if (sessionId is null)
        {
            LogUnexpected(logger, payout.OrderNumber, "inquiry", inquiry.Code ?? "none");
            return PayoutResult.Refused("provider_unreadable", retryable: true);
        }

        var (first, last) = SplitName(destination.AccountHolderName);

        // 2. The transfer. From here on, no answer means "ask before sending again".
        var transfer = await CallAsync(
            credentials, TransferPath, payout.OrderNumber, "transfer",
            new
            {
                partnerReferenceNo = payout.TransferReference,
                customerNumber = credentials.CustomerNumber,
                beneficiaryAccountNumber = destination.AccountNumber,
                beneficiaryBankCode = destination.BankCode,
                amount,
                sessionId,
                additionalInfo = new
                {
                    beneficiaryFirstName = first,
                    beneficiaryLastName = last,
                    beneficiaryPhoneNumber = credentials.CustomerNumber,
                    beneficiaryAccountName = destination.AccountHolderName,
                    beneficiaryBankName = destination.BankName,
                    senderCountryCode = credentials.SenderCountryCode,
                    senderFirstName = credentials.SenderFirstName,
                    senderLastName = credentials.SenderLastName,
                    senderPersonalId = credentials.SenderPersonalId,
                    senderPersonalIdType = credentials.SenderPersonalIdType,
                    channelCode = options.ChannelCode,
                    remark = $"Crade {payout.OrderNumber}",
                },
            },
            ct,
            afterSend: true).ConfigureAwait(false);

        if (transfer.Failure is { } transferFailure)
        {
            return transferFailure;
        }

        var reference = transfer.Text("referenceNo") ?? payout.TransferReference;

        // 3. One status check: a transfer DOKU settled at once is paid now rather than at the next sweep.
        var status = await CheckAsync(payout, destination, credentials, ct).ConfigureAwait(false);
        return status.Outcome switch
        {
            PayoutOutcome.Paid => PayoutResult.Sent(status.Reference ?? reference),
            PayoutOutcome.Rejected => status,
            _ => PayoutResult.Submitted(reference),
        };
    }

    /// <summary>
    /// Asks DOKU's account inquiry who holds an account, without sending money. This is the same call a payout opens with;
    /// here only its answer is used.
    /// </summary>
    /// <remarks>
    /// <b>Not confirmed against DOKU's sandbox:</b> that the answer carries the holder name as <c>beneficiaryAccountName</c>
    /// (SNAP's standard field), and that the inquiry accepts <see cref="NameCheckAmount"/>. If the name is absent the
    /// result is "unavailable", never a pass.
    /// </remarks>
    public async Task<BankNameLookup> LookupAsync(string bankCode, string accountNumber, string accountHolderName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bankCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountNumber);

        DokuPayoutCredentials? credentials;
        try
        {
            credentials = await secret.GetAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogSecretUnavailable(logger, failure);
            return BankNameLookup.Unavailable;
        }

        if (credentials is null)
        {
            LogNotConfigured(logger, NameCheckLabel);
            return BankNameLookup.Unavailable;
        }

        var inquiry = await CallAsync(
            credentials, InquiryPath, NameCheckLabel, "inquiry",
            new
            {
                customerNumber = credentials.CustomerNumber,
                amount = new { value = AmountText(NameCheckAmount), currency = "IDR" },
                beneficiaryAccountNumber = accountNumber,
                partnerReferenceNo = DokuSnapSignature.ExternalId(),
                additionalInfo = new
                {
                    beneficiaryBankCode = bankCode,
                    beneficiaryAccountName = accountHolderName,
                    senderCountryCode = credentials.SenderCountryCode,
                    channelCode = options.ChannelCode,
                },
            },
            ct).ConfigureAwait(false);

        if (inquiry.Failure is { } failed)
        {
            return failed.Outcome == PayoutOutcome.Rejected ? BankNameLookup.NotFound : BankNameLookup.Unavailable;
        }

        return inquiry.Text("beneficiaryAccountName") is { } name ? BankNameLookup.Found(name) : BankNameLookup.Unavailable;
    }

    /// <summary>Log label for name checks, which belong to no order.</summary>
    private const string NameCheckLabel = "name-check";

    /// <summary>An inquiry names an amount; a name check moves none, so this is only the figure the call needs.</summary>
    private const long NameCheckAmount = 10_000;

    public async Task<PayoutResult> CheckAsync(Payout payout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payout);

        if (payout.Destination is not { } destination)
        {
            return PayoutResult.NotFound;
        }

        var credentials = await CredentialsAsync(payout, ct).ConfigureAwait(false);
        return credentials is null
            ? PayoutResult.Uncertain(NotConfigured)
            : await CheckAsync(payout, destination, credentials, ct).ConfigureAwait(false);
    }

    private async Task<PayoutResult> CheckAsync(
        Payout payout, PayoutDestination destination, DokuPayoutCredentials credentials, CancellationToken ct)
    {
        var answer = await CallAsync(
            credentials, StatusPath, payout.OrderNumber, "status",
            new
            {
                originalPartnerReferenceNo = payout.TransferReference,
                serviceCode = options.StatusServiceCode,
                beneficiaryAccountNumber = destination.AccountNumber,
                beneficiaryBankCode = destination.BankCode,
            },
            ct).ConfigureAwait(false);

        if (answer.Failure is { } failure)
        {
            // "Transaction not found" (404, case 01) is the one refusal that is an answer.
            return answer.Status == HttpStatusCode.NotFound && answer.Code is { Length: 7 } code && code.EndsWith("01", StringComparison.Ordinal)
                ? PayoutResult.NotFound
                : failure.Outcome == PayoutOutcome.Rejected ? PayoutResult.Uncertain(failure.Error ?? "status_refused") : failure;
        }

        return answer.Text("latestTransactionStatus") switch
        {
            "00" => PayoutResult.Sent(answer.Text("originalReferenceNo") ?? payout.ProviderReference ?? payout.TransferReference),
            "06" => PayoutResult.Rejected("transfer_failed"),
            "04" => PayoutResult.Rejected("transfer_returned"),
            "03" or "01" or "02" => PayoutResult.Submitted(null),
            var other => Unexpected(payout, other),
        };
    }

    private PayoutResult Unexpected(Payout payout, string? status)
    {
        LogUnexpected(logger, payout.OrderNumber, "status", status ?? "none");
        return PayoutResult.Uncertain("provider_unreadable");
    }

    private async Task<DokuPayoutCredentials?> CredentialsAsync(Payout payout, CancellationToken ct)
    {
        try
        {
            var credentials = await secret.GetAsync(ct).ConfigureAwait(false);
            if (credentials is null)
            {
                LogNotConfigured(logger, payout.OrderNumber);
            }

            return credentials;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            LogSecretUnavailable(logger, failure);
            return null;
        }
    }

    /// <summary>One signed SNAP call. Never throws for anything DOKU or the network did.</summary>
    /// <param name="afterSend">The request moves money: no answer is "unknown", not "not sent".</param>
    private async Task<SnapAnswer> CallAsync(
        DokuPayoutCredentials credentials, string path, string orderNumber, string step, object payload, CancellationToken ct,
        bool afterSend = false)
    {
        var token = await TokenAsync(credentials, orderNumber, ct).ConfigureAwait(false);
        if (token is null)
        {
            return SnapAnswer.Failed(PayoutResult.Refused("provider_auth", retryable: true));
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        var timestamp = DokuSnapSignature.Timestamp(DateTimeOffset.UtcNow);

        using var message = new HttpRequestMessage(HttpMethod.Post, options.BaseUrl.TrimEnd('/') + path)
        {
            Content = new ByteArrayContent(body),
        };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        message.Headers.TryAddWithoutValidation("X-PARTNER-ID", options.ClientId);
        message.Headers.TryAddWithoutValidation("X-EXTERNAL-ID", DokuSnapSignature.ExternalId());
        message.Headers.TryAddWithoutValidation("X-TIMESTAMP", timestamp);
        message.Headers.TryAddWithoutValidation("CHANNEL-ID", options.ChannelId);
        message.Headers.TryAddWithoutValidation(
            "X-SIGNATURE", DokuSnapSignature.SignTransaction(credentials.ClientSecret, "POST", path, token, body, timestamp));

        HttpStatusCode status;
        string text;
        try
        {
            using var http = httpClientFactory.CreateClient(HttpClientName);
            using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
            status = response.StatusCode;
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogCallFailed(logger, orderNumber, step, failure.GetType().Name);
            return SnapAnswer.Failed(PayoutResult.Uncertain("provider_no_answer"));
        }

        var answer = SnapAnswer.Read(status, text);
        LogCall(logger, orderNumber, step, (int)status, answer.Code ?? "none");

        if (status == HttpStatusCode.Unauthorized)
        {
            // A token DOKU no longer accepts: drop it so the next call gets a new one.
            _token = null;
        }

        answer = answer with { Failure = Classify(answer, afterSend) };
        return answer;
    }

    /// <summary>What a non-success answer means. <c>null</c> for success.</summary>
    private static PayoutResult? Classify(SnapAnswer answer, bool afterSend)
    {
        // SNAP codes are HTTP status + service + case: 200xx00 is success, 202xx00 "accepted, in progress".
        var ok = (int)answer.Status is >= 200 and < 300
            && answer.Code is { } code
            && (code.StartsWith("200", StringComparison.Ordinal) || code.StartsWith("202", StringComparison.Ordinal));
        if (ok)
        {
            return null;
        }

        var caseCode = answer.Code is { Length: 7 } full ? full[^2..] : null;
        return (int)answer.Status switch
        {
            // Invalid account (404, case 11): the bank refused it. Only the seller can fix that.
            404 when caseCode == "11" => PayoutResult.Rejected(PayoutSender.BankAccountRejected),

            // A duplicate reference: DOKU already has this transfer. Ask about it.
            409 => PayoutResult.Uncertain("provider_duplicate"),
            401 or 403 => PayoutResult.Refused("provider_auth", retryable: true),

            // Any other 4xx but a timeout: DOKU refused the request, so it did not act on it. Bounded by the retry schedule,
            // after which staff see it failed.
            >= 400 and < 500 and not 408 => PayoutResult.Refused($"provider_refused_{(int)answer.Status}", retryable: true),

            // 5xx, 408, an unreadable 2xx: the request may have been acted on.
            _ => afterSend ? PayoutResult.Uncertain("provider_error") : PayoutResult.Refused("provider_unavailable", retryable: true),
        };
    }

    private async Task<string?> TokenAsync(DokuPayoutCredentials credentials, string orderNumber, CancellationToken ct)
    {
        if (_token is { } cached && DateTimeOffset.UtcNow < _tokenExpiresAt)
        {
            return cached;
        }

        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_token is { } raced && DateTimeOffset.UtcNow < _tokenExpiresAt)
            {
                return raced;
            }

            var timestamp = DokuSnapSignature.Timestamp(DateTimeOffset.UtcNow);
            using var message = new HttpRequestMessage(HttpMethod.Post, options.BaseUrl.TrimEnd('/') + TokenPath)
            {
                Content = new ByteArrayContent("{\"grantType\":\"client_credentials\"}"u8.ToArray()),
            };
            message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            message.Headers.TryAddWithoutValidation("X-CLIENT-KEY", options.ClientId);
            message.Headers.TryAddWithoutValidation("X-TIMESTAMP", timestamp);
            message.Headers.TryAddWithoutValidation("X-SIGNATURE", DokuSnapSignature.SignToken(credentials.PrivateKey, options.ClientId, timestamp));

            HttpStatusCode status;
            string text;
            try
            {
                using var http = httpClientFactory.CreateClient(HttpClientName);
                using var response = await http.SendAsync(message, ct).ConfigureAwait(false);
                status = response.StatusCode;
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                LogCallFailed(logger, orderNumber, "token", failure.GetType().Name);
                return null;
            }

            var answer = SnapAnswer.Read(status, text);
            LogCall(logger, orderNumber, "token", (int)status, answer.Code ?? "none");

            var token = answer.Text("accessToken");
            if ((int)status is < 200 or > 299 || token is null)
            {
                return null;
            }

            // Renewed a few minutes early, so a token never expires between being read and being used.
            var lifetime = answer.Number("expiresIn") is { } seconds and > 120 ? seconds : 900;
            _token = token;
            _tokenExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(lifetime - 120);
            return token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    /// <summary>Whole rupiah as SNAP's decimal string: 150000 is <c>150000.00</c>.</summary>
    internal static string AmountText(long rupiah) => rupiah.ToString(CultureInfo.InvariantCulture) + ".00";

    /// <summary>DOKU wants a first and a last name. A one-word name is both, as banks themselves do.</summary>
    internal static (string First, string Last) SplitName(string holder)
    {
        var name = holder.Trim();
        var space = name.LastIndexOf(' ');
        return space <= 0 ? (name, name) : (name[..space].Trim(), name[(space + 1)..].Trim());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Kirim DOKU {Step} for order {OrderNumber}: HTTP {Status}, responseCode {ResponseCode}.")]
    private static partial void LogCall(ILogger logger, string orderNumber, string step, int status, string responseCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kirim DOKU {Step} for order {OrderNumber} got no answer ({Failure}).")]
    private static partial void LogCallFailed(ILogger logger, string orderNumber, string step, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kirim DOKU {Step} for order {OrderNumber} answered something this code does not understand ({Value}).")]
    private static partial void LogUnexpected(ILogger logger, string orderNumber, string step, string value);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Payout for order {OrderNumber} is waiting: the Kirim DOKU secret does not hold usable credentials yet.")]
    private static partial void LogNotConfigured(ILogger logger, string orderNumber);

    [LoggerMessage(Level = LogLevel.Error, Message = "The Kirim DOKU secret could not be read.")]
    private static partial void LogSecretUnavailable(ILogger logger, Exception exception);

    /// <summary>A SNAP answer, read loosely: only the fields this code uses.</summary>
    private sealed record SnapAnswer(HttpStatusCode Status, string? Code, Dictionary<string, string> Fields, PayoutResult? Failure)
    {
        public static SnapAnswer Failed(PayoutResult failure) => new(0, null, [], failure);

        public string? Text(string name) => Fields.TryGetValue(name, out var value) && value.Length > 0 ? value : null;

        public long? Number(string name) =>
            long.TryParse(Text(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

        public static SnapAnswer Read(HttpStatusCode status, string text)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        {
                            fields[property.Name] = property.Value.ToString();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // An unreadable body is classified by its status alone.
            }

            return new SnapAnswer(status, fields.GetValueOrDefault("responseCode"), fields, null);
        }
    }
}

/// <summary>
/// Reads a Kirim DOKU call-back (the "unpaid notification" DOKU sends when a transfer finishes) far enough to know which
/// transfer it is about.
/// </summary>
/// <remarks>
/// DOKU does not document how this notification is signed (its schema lists a <c>signature</c> header with no
/// verification rule), so <b>nothing in the body is trusted</b>. The reference only tells the API which payout to ask
/// DOKU about, through the signed status call; the answer to that call is what changes a payout. A forged or replayed
/// call-back can therefore at most cause one extra status question, for a payout already in flight.
/// </remarks>
internal sealed class DokuPayoutNotificationReader : IPayoutNotificationReader
{
    /// <summary>Our reference: a 26-character id, optionally <c>-n</c> for a restarted transfer.</summary>
    private static readonly System.Text.RegularExpressions.Regex ReferencePattern =
        new("^[0-9A-Z]{26}(-[0-9]{1,3})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public string? ReadReference(string rawBody, IReadOnlyDictionary<string, string> headers)
    {
        ArgumentNullException.ThrowIfNull(rawBody);

        try
        {
            using var document = JsonDocument.Parse(rawBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var name in (string[])["invoiceNumber", "partnerReferenceNo", "originalPartnerReferenceNo"])
            {
                if (document.RootElement.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { } reference
                    && ReferencePattern.IsMatch(reference))
                {
                    return reference;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
