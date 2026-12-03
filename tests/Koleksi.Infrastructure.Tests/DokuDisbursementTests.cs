using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Orders;
using Koleksi.Domain.Common;
using Koleksi.Domain.Orders;
using Koleksi.Infrastructure;
using Koleksi.Infrastructure.Payments;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Koleksi.Infrastructure.Tests;

/// <summary>
/// The Kirim DOKU adapter against a scripted DOKU: what is signed and sent, and what each answer means. Nothing here
/// touches the network.
/// </summary>
public sealed class DokuDisbursementTests : IDisposable
{
    private const string ClientId = "BRN-0000-0000000000000";
    private const string ClientSecret = "SK-test-secret";
    private const string AccountNumber = "1234567890";

    private static readonly PayoutDestination Bca = new("014", "BCA", AccountNumber, "Penjual Uji Coba");

    private readonly RSA _key = RSA.Create(2048);
    private readonly ScriptedDoku _doku = new();
    private readonly ListLogger _log = new();
    private readonly PayoutOptions _options = new()
    {
        Provider = PayoutOptions.DokuSandbox,
        ClientId = ClientId,
        SecretArn = "arn:aws:secretsmanager:ap-southeast-3:000000000000:secret:test",
    };

    public void Dispose()
    {
        _key.Dispose();
        _doku.Dispose();
    }

    private DokuDisbursement Adapter(bool configured = true) => new(
        new FixedCredentials(configured
            ? new DokuPayoutCredentials
            {
                ClientSecret = Encoding.UTF8.GetBytes(ClientSecret),
                PrivateKey = _key,
                CustomerNumber = "6281200000000",
                SenderFirstName = "Koleksi",
                SenderLastName = "Indonesia",
                SenderPersonalId = "0000000000000000",
                SenderPersonalIdType = "KTP",
                SenderCountryCode = "ID",
            }
            : null),
        _options,
        new SingleClientFactory(_doku),
        _log);

    private static Payout Owed()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 19, 3, 0, 0, TimeSpan.Zero));
        var order = Order.Create(
            "buyer",
            "seller",
            [new OrderLine("L1", "Card", null, Money.FromRupiah(1_000_000), 1)],
            new ShippingAddress("Dwi", "0812", "Jl. Tebet", "Jakarta", "DKI Jakarta", "12810"),
            new CourierSelection("jne", "JNE REG", Money.FromRupiah(15_000), EstimatedDays: 3),
            clock);
        order.ConfirmPayment(order.GrandTotal, clock);
        order.MarkShipped(Shipment.Create("jne", "JNE0012345678", "proof/a.jpg", "proof/b.jpg", new DateOnly(2026, 1, 1)), "seller", clock);
        order.Release(confirmedByBuyer: true, clock);
        return Payout.For(order, clock);
    }

    private void TokenOk() => _doku.On(DokuDisbursement.TokenPath, HttpStatusCode.OK,
        """{"responseCode":"2007300","responseMessage":"Successful","accessToken":"tok-1","tokenType":"Bearer","expiresIn":900}""");

    private void InquiryOk() => _doku.On(DokuDisbursement.InquiryPath, HttpStatusCode.OK,
        """{"responseCode":"2004200","responseMessage":"Successful","sessionId":"SES-1","beneficiaryAccountName":"PENJUAL UJI COBA"}""");

    private void TransferOk() => _doku.On(DokuDisbursement.TransferPath, HttpStatusCode.OK,
        """{"responseCode":"2004300","responseMessage":"Successful","referenceNo":"DK0018353"}""");

    private void Status(string latest) => _doku.On(DokuDisbursement.StatusPath, HttpStatusCode.OK,
        $$"""{"responseCode":"2005300","responseMessage":"Successful","latestTransactionStatus":"{{latest}}"}""");

    // ─── Signatures ────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_token_signature_is_rsa_sha256_over_client_id_bar_timestamp()
    {
        var signature = DokuSnapSignature.SignToken(_key, ClientId, "2026-11-19T10:00:00+07:00");

        DokuSnapSignature.TokenStringToSign(ClientId, "2026-11-19T10:00:00+07:00").ShouldBe($"{ClientId}|2026-11-19T10:00:00+07:00");
        _key.VerifyData(
            Encoding.UTF8.GetBytes($"{ClientId}|2026-11-19T10:00:00+07:00"),
            Convert.FromBase64String(signature),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).ShouldBeTrue();
    }

    [Fact]
    public void The_transaction_string_is_method_path_token_lowercase_body_hash_and_timestamp()
    {
        var body = """{"a":1}"""u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

        DokuSnapSignature.TransactionStringToSign("post", "/snap/v1.1/emoney/transfer-bank", "tok", body, "T")
            .ShouldBe($"POST:/snap/v1.1/emoney/transfer-bank:tok:{hash}:T");
    }

    [Fact]
    public void The_transaction_signature_is_base64_hmac_sha512_under_the_client_secret()
    {
        var body = """{"a":1}"""u8.ToArray();
        var text = DokuSnapSignature.TransactionStringToSign("POST", "/p", "tok", body, "T");
        var expected = Convert.ToBase64String(HMACSHA512.HashData(Encoding.UTF8.GetBytes(ClientSecret), Encoding.UTF8.GetBytes(text)));

        DokuSnapSignature.SignTransaction(Encoding.UTF8.GetBytes(ClientSecret), "POST", "/p", "tok", body, "T").ShouldBe(expected);
    }

    [Fact]
    public void Timestamps_are_jakarta_time_with_offset_and_external_ids_are_eighteen_digits()
    {
        DokuSnapSignature.Timestamp(new DateTimeOffset(2026, 11, 19, 3, 4, 5, TimeSpan.Zero)).ShouldBe("2026-11-19T10:04:05+07:00");

        var id = DokuSnapSignature.ExternalId();
        id.Length.ShouldBe(18);
        id.All(char.IsAsciiDigit).ShouldBeTrue();
    }

    [Theory]
    [InlineData(150_000L, "150000.00")]
    [InlineData(1L, "1.00")]
    public void Amounts_are_whole_rupiah_with_two_zero_decimals(long rupiah, string text) =>
        DokuDisbursement.AmountText(rupiah).ShouldBe(text);

    [Theory]
    [InlineData("Budi", "Budi", "Budi")]
    [InlineData("Budi Santoso", "Budi", "Santoso")]
    [InlineData("Siti Nur Aisyah", "Siti Nur", "Aisyah")]
    public void A_holder_name_is_split_into_first_and_last(string holder, string first, string last) =>
        DokuDisbursement.SplitName(holder).ShouldBe((first, last));

    // ─── Credentials ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_secret_missing_a_field_or_holding_a_bad_key_is_not_usable()
    {
        DokuPayoutCredentials.Parse(null).ShouldBeNull();
        DokuPayoutCredentials.Parse("not json").ShouldBeNull();
        DokuPayoutCredentials.Parse("""{"clientSecret":"x"}""").ShouldBeNull();
        DokuPayoutCredentials.Parse(
            """{"clientSecret":"x","privateKeyPem":"nonsense","customerNumber":"62","senderFirstName":"K","senderPersonalId":"1"}""")
            .ShouldBeNull();
    }

    [Fact]
    public void A_complete_secret_is_read_with_defaults_for_the_optional_sender_fields()
    {
        var json = JsonSerializer.Serialize(new
        {
            clientSecret = "x",
            privateKeyPem = _key.ExportPkcs8PrivateKeyPem(),
            customerNumber = "6281200000000",
            senderFirstName = "Koleksi",
            senderPersonalId = "123",
        });

        var credentials = DokuPayoutCredentials.Parse(json).ShouldNotBeNull();
        credentials.SenderLastName.ShouldBe("Koleksi");
        credentials.SenderPersonalIdType.ShouldBe("KTP");
        credentials.SenderCountryCode.ShouldBe("ID");
    }

    // ─── Sending ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_transfer_doku_settles_at_once_is_paid_and_every_request_is_signed()
    {
        TokenOk();
        InquiryOk();
        TransferOk();
        Status("00");
        var payout = Owed();

        var result = await Adapter().SendAsync(payout, Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Paid);
        _doku.Paths.ShouldBe([DokuDisbursement.TokenPath, DokuDisbursement.InquiryPath, DokuDisbursement.TransferPath, DokuDisbursement.StatusPath]);

        var token = _doku.Requests[0];
        token.Headers["X-CLIENT-KEY"].ShouldBe(ClientId);
        _key.VerifyData(
            Encoding.UTF8.GetBytes($"{ClientId}|{token.Headers["X-TIMESTAMP"]}"),
            Convert.FromBase64String(token.Headers["X-SIGNATURE"]),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1).ShouldBeTrue();

        foreach (var call in _doku.Requests.Skip(1))
        {
            call.Headers["Authorization"].ShouldBe("Bearer tok-1");
            call.Headers["X-PARTNER-ID"].ShouldBe(ClientId);
            call.Headers["CHANNEL-ID"].ShouldBe("H2H");
            call.Headers["X-SIGNATURE"].ShouldBe(DokuSnapSignature.SignTransaction(
                Encoding.UTF8.GetBytes(ClientSecret), "POST", call.Path, "tok-1", call.Body, call.Headers["X-TIMESTAMP"]));
        }

        using var transfer = JsonDocument.Parse(_doku.Requests[2].Body);
        var root = transfer.RootElement;
        root.GetProperty("partnerReferenceNo").GetString().ShouldBe(payout.TransferReference);
        root.GetProperty("sessionId").GetString().ShouldBe("SES-1");
        root.GetProperty("beneficiaryBankCode").GetString().ShouldBe("014");
        root.GetProperty("amount").GetProperty("value").GetString().ShouldBe("950000.00"); // items less the 5% fee
        root.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("IDR");
    }

    [Fact]
    public async Task Nothing_logged_carries_the_account_number_or_the_holder_name()
    {
        TokenOk();
        InquiryOk();
        TransferOk();
        Status("03");

        await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        _log.Lines.ShouldNotBeEmpty();
        _log.Lines.ShouldAllBe(line => !line.Contains(AccountNumber) && !line.Contains("Penjual") && !line.Contains("tok-1"));
    }

    [Fact]
    public async Task A_transfer_doku_is_still_working_on_is_processing()
    {
        TokenOk();
        InquiryOk();
        TransferOk();
        Status("03");

        var result = await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Processing);
        result.Reference.ShouldBe("DK0018353");
    }

    [Fact]
    public async Task An_account_the_bank_refuses_at_inquiry_is_rejected_and_no_transfer_is_made()
    {
        TokenOk();
        _doku.On(DokuDisbursement.InquiryPath, HttpStatusCode.NotFound,
            """{"responseCode":"4044211","responseMessage":"Invalid Card/Account/Customer [info]/Virtual Account"}""");

        var result = await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Rejected);
        result.Error.ShouldBe(PayoutSender.BankAccountRejected);
        _doku.Paths.ShouldNotContain(DokuDisbursement.TransferPath);
    }

    [Fact]
    public async Task An_inquiry_server_error_is_a_plain_retryable_refusal_because_nothing_was_sent()
    {
        TokenOk();
        _doku.On(DokuDisbursement.InquiryPath, HttpStatusCode.InternalServerError, "oops");

        var result = await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Refused);
        result.Retryable.ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task A_transfer_with_no_clear_answer_is_unknown_so_it_is_asked_about_before_any_resend(HttpStatusCode status)
    {
        TokenOk();
        InquiryOk();
        _doku.On(DokuDisbursement.TransferPath, status, """{"responseCode":"5004300"}""");

        var result = await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Unknown);
    }

    [Fact]
    public async Task A_lost_connection_during_the_transfer_is_unknown()
    {
        TokenOk();
        InquiryOk();
        _doku.Throw(DokuDisbursement.TransferPath, new HttpRequestException("reset"));

        var result = await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Unknown);
    }

    [Fact]
    public async Task A_bad_request_at_transfer_is_a_retryable_refusal_since_doku_did_not_act_on_it()
    {
        TokenOk();
        InquiryOk();
        _doku.On(DokuDisbursement.TransferPath, HttpStatusCode.BadRequest, """{"responseCode":"4004301"}""");

        var result = await Adapter().SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Refused);
        result.Retryable.ShouldBeTrue();
    }

    [Fact]
    public async Task Without_usable_credentials_nothing_is_called_and_the_payout_waits_without_spending_retries()
    {
        var result = await Adapter(configured: false).SendAsync(Owed(), Bca, CancellationToken.None);

        result.Outcome.ShouldBe(PayoutOutcome.Refused);
        result.Retryable.ShouldBeFalse();
        result.Error.ShouldBe(DokuDisbursement.NotConfigured);
        _doku.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_token_is_reused_until_it_nears_expiry()
    {
        TokenOk();
        InquiryOk();
        TransferOk();
        Status("00");
        var adapter = Adapter();

        await adapter.SendAsync(Owed(), Bca, CancellationToken.None);
        await adapter.SendAsync(Owed(), Bca, CancellationToken.None);

        _doku.Paths.Count(p => p == DokuDisbursement.TokenPath).ShouldBe(1);
    }

    // ─── Status ────────────────────────────────────────────────────────────────────────────────────

    private static Payout InFlight()
    {
        var payout = Owed();
        payout.MarkSubmitted(Bca, "DK0018353", new FixedClock(payout.CreatedAt));
        return payout;
    }

    [Theory]
    [InlineData("00", PayoutOutcome.Paid)]
    [InlineData("03", PayoutOutcome.Processing)]
    [InlineData("06", PayoutOutcome.Rejected)]
    [InlineData("04", PayoutOutcome.Rejected)]
    [InlineData("99", PayoutOutcome.Unknown)]
    public async Task A_status_answer_maps_to_an_outcome(string latest, PayoutOutcome outcome)
    {
        TokenOk();
        Status(latest);
        var payout = InFlight();

        var result = await Adapter().CheckAsync(payout, CancellationToken.None);

        result.Outcome.ShouldBe(outcome);
        using var body = JsonDocument.Parse(_doku.Requests[^1].Body);
        body.RootElement.GetProperty("originalPartnerReferenceNo").GetString().ShouldBe(payout.TransferReference);
        body.RootElement.GetProperty("serviceCode").GetString().ShouldBe("43");
    }

    [Fact]
    public async Task Transaction_not_found_is_an_answer_but_other_status_failures_are_not()
    {
        TokenOk();
        _doku.On(DokuDisbursement.StatusPath, HttpStatusCode.NotFound, """{"responseCode":"4045301","responseMessage":"Transaction Not Found"}""");
        (await Adapter().CheckAsync(InFlight(), CancellationToken.None)).Outcome.ShouldBe(PayoutOutcome.NotFound);

        _doku.On(DokuDisbursement.StatusPath, HttpStatusCode.InternalServerError, "oops");
        (await Adapter().CheckAsync(InFlight(), CancellationToken.None)).Outcome.ShouldNotBe(PayoutOutcome.NotFound);
    }

    // ─── Call-back ─────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""{"invoiceNumber":"01JABCDEFGHJKMNPQRSTVWXYZ0"}""", "01JABCDEFGHJKMNPQRSTVWXYZ0")]
    [InlineData("""{"invoiceNumber":"01JABCDEFGHJKMNPQRSTVWXYZ0-2"}""", "01JABCDEFGHJKMNPQRSTVWXYZ0-2")]
    [InlineData("""{"partnerReferenceNo":"01JABCDEFGHJKMNPQRSTVWXYZ0"}""", "01JABCDEFGHJKMNPQRSTVWXYZ0")]
    [InlineData("""{"invoiceNumber":"../../etc/passwd"}""", null)]
    [InlineData("""{"invoiceNumber":"KLK-123456"}""", null)]
    [InlineData("""{"invoiceNumber":42}""", null)]
    [InlineData("[]", null)]
    [InlineData("not json", null)]
    public void A_call_back_yields_only_a_reference_of_our_own_shape(string body, string? reference) =>
        new DokuPayoutNotificationReader().ReadReference(body, new Dictionary<string, string>()).ShouldBe(reference);

    // ─── Test doubles ──────────────────────────────────────────────────────────────────────────────

    private sealed class FixedCredentials(DokuPayoutCredentials? credentials) : IDokuPayoutCredentialSource
    {
        public Task<DokuPayoutCredentials?> GetAsync(CancellationToken ct) => Task.FromResult(credentials);
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Recorded(string Path, Dictionary<string, string> Headers, byte[] Body);

    private sealed class ScriptedDoku : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _answers = new(StringComparer.Ordinal);

        public List<Recorded> Requests { get; } = [];

        public List<string> Paths => [.. Requests.Select(r => r.Path)];

        public void On(string path, HttpStatusCode status, string body) =>
            _answers[path] = () => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        public void Throw(string path, Exception failure) => _answers[path] = () => throw failure;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.Host.ShouldBe("api-sandbox.doku.com");
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add(new Recorded(request.RequestUri.AbsolutePath, headers, body));

            return _answers.TryGetValue(request.RequestUri.AbsolutePath, out var answer)
                ? answer()
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        }
    }

    private sealed class ListLogger : ILogger<DokuDisbursement>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (exception?.Message ?? string.Empty));
    }
}
