using System.Net;
using System.Text;
using System.Text.Json;
using Koleksi.Application.Abstractions;
using Koleksi.Infrastructure.Delivery;
using Shouldly;

namespace Koleksi.Infrastructure.Tests;

/// <summary>Biteship's booking call and its webhook, against a stand-in for Biteship's API.</summary>
public sealed class BiteshipTests
{
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("a-shared-biteship-webhook-secret");

    private sealed class FixedSecret(byte[]? key) : IDeliveryWebhookSecret
    {
        public int Reads { get; private set; }

        public Task<byte[]> GetAsync(CancellationToken ct)
        {
            Reads++;
            return key is null ? throw new DeliveryVerificationUnavailableException("no key") : Task.FromResult(key);
        }
    }

    private sealed class FixedApiKey(string key) : IBiteshipApiKey
    {
        public Task<string> GetAsync(CancellationToken ct) => Task.FromResult(key);
    }

    /// <summary>Answers each call from a queue and remembers what was asked.</summary>
    private sealed class StubBiteship : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> answers = new();

        public List<(HttpMethod Method, string Path, string? Authorization, string Body)> Calls { get; } = [];

        public StubBiteship Answer(HttpStatusCode status, string body)
        {
            answers.Enqueue((status, body));
            return this;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false)
        {
            BaseAddress = new Uri("https://api.biteship.test"),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((
                request.Method,
                request.RequestUri!.AbsolutePath,
                request.Headers.Authorization?.ToString(),
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = answers.Count > 0 ? answers.Dequeue() : throw new InvalidOperationException("Unexpected call to Biteship.");
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static BiteshipClient ClientFor(StubBiteship stub) => new(stub, new FixedApiKey("biteship_test.abc"));

    private static ShipmentBookingRequest Request(string courier = "jne") => new(
        "KLK-AB12CD34", courier,
        new ShipmentParty("Penjual", "0811", "Jl. Braga 5, Bandung, Jawa Barat", "40111"),
        new ShipmentParty("Pembeli", "0822", "Jl. Merdeka 1, Jakarta, DKI Jakarta", "10110"),
        "Kartu Charizard", 3_000_000, 1500);

    private const string CreatedOrder =
        "{\"success\":true,\"id\":\"bs-1\",\"reference_id\":\"KLK-AB12CD34\",\"status\":\"confirmed\",\"courier\":{\"waybill_id\":\"WYB-1112223333443\"}}";

    // ─── booking ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Booking_sends_our_order_number_as_the_reference_and_returns_the_waybill()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.OK, CreatedOrder);

        var booked = await new BiteshipShipmentBooker(ClientFor(stub)).BookAsync(Request(), CancellationToken.None);

        booked.ProviderOrderId.ShouldBe("bs-1");
        booked.Waybill.ShouldBe("WYB-1112223333443");

        var call = stub.Calls.ShouldHaveSingleItem();
        call.Method.ShouldBe(HttpMethod.Post);
        call.Path.ShouldBe("/v1/orders");
        call.Authorization.ShouldBe("Bearer biteship_test.abc");

        using var sent = JsonDocument.Parse(call.Body);
        var root = sent.RootElement;
        root.GetProperty("reference_id").GetString().ShouldBe("KLK-AB12CD34");
        root.GetProperty("courier_company").GetString().ShouldBe("jne");
        root.GetProperty("courier_type").GetString().ShouldBe("reg");
        root.GetProperty("delivery_type").GetString().ShouldBe("now");
        root.GetProperty("origin_postal_code").GetInt32().ShouldBe(40111);
        root.GetProperty("destination_postal_code").GetInt32().ShouldBe(10110);
        var item = root.GetProperty("items")[0];
        item.GetProperty("weight").GetInt32().ShouldBe(1500);
        item.GetProperty("value").GetInt64().ShouldBe(3_000_000);
        item.GetProperty("quantity").GetInt32().ShouldBe(1);
    }

    [Theory]
    [InlineData("jne", true)]
    [InlineData("jnt", true)]
    [InlineData("sicepat", true)]
    [InlineData("anteraja", true)]
    [InlineData("gosend", false)]
    public void Only_couriers_that_need_no_map_coordinates_are_bookable(string courier, bool expected) =>
        new BiteshipShipmentBooker(ClientFor(new StubBiteship())).Supports(courier).ShouldBe(expected);

    [Fact]
    public async Task A_repeated_reference_returns_the_booking_already_made_instead_of_failing()
    {
        var stub = new StubBiteship().Answer(
            HttpStatusCode.BadRequest,
            "{\"success\":false,\"error\":\"Reference id has already been used before.\",\"code\":40002060,"
            + "\"details\":{\"order_id\":\"bs-1\",\"waybill_id\":\"WYB-1112223333443\",\"reference_id\":\"KLK-AB12CD34\"}}");

        var booked = await new BiteshipShipmentBooker(ClientFor(stub)).BookAsync(Request(), CancellationToken.None);

        booked.ProviderOrderId.ShouldBe("bs-1");
        booked.Waybill.ShouldBe("WYB-1112223333443");
    }

    [Theory]
    [InlineData(40002020, "shipment.address_invalid")]
    [InlineData(40009001, "shipment.booking_unavailable")]
    [InlineData(40002026, "shipment.booking_failed")]
    public async Task A_refusal_becomes_a_stable_shipment_code(long biteshipCode, string expected)
    {
        var stub = new StubBiteship().Answer(
            HttpStatusCode.BadRequest, $"{{\"success\":false,\"error\":\"nope\",\"code\":{biteshipCode}}}");

        var failure = await Should.ThrowAsync<ShipmentBookingException>(
            () => new BiteshipShipmentBooker(ClientFor(stub)).BookAsync(Request(), CancellationToken.None));

        failure.Code.ShouldBe(expected);
    }

    [Fact]
    public async Task A_biteship_outage_is_reported_as_unavailable_not_as_a_bad_request()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.BadGateway, "<html>bad gateway</html>");

        var failure = await Should.ThrowAsync<ShipmentBookingException>(
            () => new BiteshipShipmentBooker(ClientFor(stub)).BookAsync(Request(), CancellationToken.None));

        failure.Code.ShouldBe("shipment.booking_unavailable");
    }

    [Fact]
    public async Task A_booking_with_no_waybill_yet_says_so()
    {
        var stub = new StubBiteship().Answer(
            HttpStatusCode.OK, "{\"success\":true,\"id\":\"bs-1\",\"reference_id\":\"KLK-AB12CD34\",\"courier\":{\"waybill_id\":null}}");

        var failure = await Should.ThrowAsync<ShipmentBookingException>(
            () => new BiteshipShipmentBooker(ClientFor(stub)).BookAsync(Request(), CancellationToken.None));

        failure.Code.ShouldBe("shipment.waybill_pending");
    }

    [Fact]
    public async Task An_instant_courier_is_refused_without_calling_biteship()
    {
        var stub = new StubBiteship();

        var failure = await Should.ThrowAsync<ShipmentBookingException>(
            () => new BiteshipShipmentBooker(ClientFor(stub)).BookAsync(Request("gosend"), CancellationToken.None));

        failure.Code.ShouldBe("shipment.courier_unsupported");
        stub.Calls.ShouldBeEmpty();
    }

    // ─── the webhook ────────────────────────────────────────────────────────────

    private static Dictionary<string, string> Headers(string? key, string? deliveryId = "dlv-1")
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (key is not null)
        {
            headers[BiteshipDeliveryWebhookProvider.AuthHeader] = key;
        }

        if (deliveryId is not null)
        {
            headers["X-Biteship-Delivery-Id"] = deliveryId;
        }

        return headers;
    }

    private static string Event(string status = "delivered", string eventName = "order.status", string orderId = "bs-1") =>
        $"{{\"event\":\"{eventName}\",\"order_id\":\"{orderId}\",\"status\":\"{status}\"}}";

    private static string Retrieved(string status, string? reference = "KLK-AB12CD34") =>
        "{\"success\":true,\"id\":\"bs-1\",\"reference_id\":" + (reference is null ? "null" : $"\"{reference}\"") + ",\"status\":\"" + status + "\"}";

    private static BiteshipDeliveryWebhookProvider Provider(StubBiteship stub, FixedSecret? secret = null) =>
        new(secret ?? new FixedSecret(Secret), ClientFor(stub));

    private const string GoodKey = "a-shared-biteship-webhook-secret";

    [Fact]
    public async Task A_delivered_event_is_confirmed_with_biteship_and_found_by_our_reference()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.OK, Retrieved("delivered"));

        var notification = await Provider(stub).VerifyAndParseAsync(Event(), Headers(GoodKey), CancellationToken.None);

        notification.ShouldNotBeNull();
        notification.EventId.ShouldBe("dlv-1");
        notification.OrderNumber.ShouldBe("KLK-AB12CD34");
        notification.State.ShouldBe(DeliveryState.Delivered);
        stub.Calls.ShouldHaveSingleItem().Path.ShouldBe("/v1/orders/bs-1");
    }

    [Fact]
    public async Task The_state_comes_from_biteships_answer_not_from_the_body_that_was_posted()
    {
        // Someone who knows the header secret posts "delivered"; Biteship says the parcel is still being picked up.
        var stub = new StubBiteship().Answer(HttpStatusCode.OK, Retrieved("picking_up"));

        var notification = await Provider(stub).VerifyAndParseAsync(Event("delivered"), Headers(GoodKey), CancellationToken.None);

        notification.ShouldNotBeNull();
        notification.State.ShouldBe(DeliveryState.Unknown);
    }

    [Theory]
    [InlineData("delivered", DeliveryState.Delivered)]
    [InlineData("DELIVERED", DeliveryState.Delivered)]
    [InlineData("picked", DeliveryState.InTransit)]
    [InlineData("in_transit", DeliveryState.InTransit)]
    [InlineData("dropping_off", DeliveryState.InTransit)]
    [InlineData("confirmed", DeliveryState.Unknown)]
    [InlineData("allocated", DeliveryState.Unknown)]
    [InlineData("picking_up", DeliveryState.Unknown)]
    [InlineData("on_hold", DeliveryState.Unknown)]
    [InlineData("returned", DeliveryState.Unknown)]
    [InlineData("cancelled", DeliveryState.Unknown)]
    [InlineData(null, DeliveryState.Unknown)]
    public void Biteship_statuses_map_to_our_states(string? status, DeliveryState expected) =>
        BiteshipDeliveryWebhookProvider.Map(status).ShouldBe(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("the-wrong-secret")]
    public async Task A_missing_or_wrong_header_is_refused_and_biteship_is_not_asked(string? key)
    {
        var stub = new StubBiteship();

        var notification = await Provider(stub).VerifyAndParseAsync(Event(), Headers(key), CancellationToken.None);

        notification.ShouldBeNull();
        stub.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_with_no_header_never_reads_the_key()
    {
        var secret = new FixedSecret(Secret);

        await Provider(new StubBiteship(), secret).VerifyAndParseAsync(Event(), Headers(null), CancellationToken.None);

        secret.Reads.ShouldBe(0);
    }

    [Fact]
    public async Task The_empty_body_biteship_sends_when_a_webhook_is_saved_is_acknowledged_with_the_right_header()
    {
        var stub = new StubBiteship();

        var notification = await Provider(stub).VerifyAndParseAsync(string.Empty, Headers(GoodKey, deliveryId: null), CancellationToken.None);

        notification.ShouldNotBeNull();
        notification.State.ShouldBe(DeliveryState.Unknown);
        stub.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_empty_body_is_refused_without_the_header_like_any_other_request()
    {
        var notification = await Provider(new StubBiteship()).VerifyAndParseAsync(string.Empty, Headers(null), CancellationToken.None);

        notification.ShouldBeNull();
    }

    [Theory]
    [InlineData("order.price")]
    [InlineData("order.waybill_id")]
    [InlineData("something.else")]
    public async Task Other_events_are_acknowledged_without_asking_biteship(string eventName)
    {
        var stub = new StubBiteship();

        var notification = await Provider(stub).VerifyAndParseAsync(
            Event(eventName: eventName), Headers(GoodKey), CancellationToken.None);

        notification.ShouldNotBeNull();
        notification.State.ShouldBe(DeliveryState.Unknown);
        stub.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_order_biteship_does_not_know_or_that_has_no_reference_is_acknowledged_and_ignored()
    {
        var unknown = new StubBiteship().Answer(
            HttpStatusCode.NotFound, "{\"success\":false,\"error\":\"Order not found\",\"code\":40002057}");
        var noReference = new StubBiteship().Answer(HttpStatusCode.OK, Retrieved("delivered", reference: null));

        (await Provider(unknown).VerifyAndParseAsync(Event(), Headers(GoodKey), CancellationToken.None))!
            .State.ShouldBe(DeliveryState.Unknown);
        (await Provider(noReference).VerifyAndParseAsync(Event(), Headers(GoodKey), CancellationToken.None))!
            .State.ShouldBe(DeliveryState.Unknown);
    }

    [Fact]
    public async Task When_biteship_cannot_be_asked_the_notice_is_not_refused_so_it_is_sent_again()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.ServiceUnavailable, "down");

        await Should.ThrowAsync<DeliveryVerificationUnavailableException>(
            () => Provider(stub).VerifyAndParseAsync(Event(), Headers(GoodKey), CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_delivery_id_each_call_gets_its_own_event_id()
    {
        var stub = new StubBiteship()
            .Answer(HttpStatusCode.OK, Retrieved("picked"))
            .Answer(HttpStatusCode.OK, Retrieved("picked"));
        var provider = Provider(stub);

        var first = await provider.VerifyAndParseAsync(Event("picked"), Headers(GoodKey, deliveryId: null), CancellationToken.None);
        var second = await provider.VerifyAndParseAsync(Event("picked"), Headers(GoodKey, deliveryId: null), CancellationToken.None);

        first!.EventId.ShouldNotBe(second!.EventId);
    }

    // ─── options ────────────────────────────────────────────────────────────────

    [Fact]
    public void Biteship_needs_both_its_webhook_secret_and_its_api_key_as_arns()
    {
        var problems = new List<string>();
        new DeliveryOptions
        {
            Provider = "biteship",
            WebhookSecretArn = "arn:aws:secretsmanager:ap-southeast-3:123456789012:secret:koleksi-webhook-AbCdEf",
        }.Validate(problems);
        problems.ShouldNotBeEmpty();

        var inline = new List<string>();
        new DeliveryOptions
        {
            Provider = "biteship",
            WebhookSecretArn = "arn:aws:secretsmanager:ap-southeast-3:123456789012:secret:koleksi-webhook-AbCdEf",
            ApiKeySecretArn = "biteship_test.hunter2",
        }.Validate(inline);
        inline.ShouldContain(p => p.Contains("Secrets Manager ARN", StringComparison.Ordinal));

        var good = new List<string>();
        new DeliveryOptions
        {
            Provider = "biteship",
            WebhookSecretArn = "arn:aws:secretsmanager:ap-southeast-3:123456789012:secret:koleksi-webhook-AbCdEf",
            ApiKeySecretArn = "arn:aws:secretsmanager:ap-southeast-3:123456789012:secret:koleksi-biteship-AbCdEf",
        }.Validate(good);
        good.ShouldBeEmpty();
    }

    [Fact]
    public async Task Inline_keys_from_the_environment_need_no_secret_and_no_call_to_Secrets_Manager()
    {
        var options = new DeliveryOptions { Provider = "biteship", ApiKey = " biteship_test.abc ", WebhookKey = " hook-key " };

        var problems = new List<string>();
        options.Validate(problems);
        problems.ShouldBeEmpty();

        // null client: the inline path must never reach for Secrets Manager (that is the cost being avoided).
        (await new BiteshipApiKey(null!, options).GetAsync(CancellationToken.None)).ShouldBe("biteship_test.abc");
        (await new DeliveryWebhookSecret(null!, options).GetAsync(CancellationToken.None))
            .ShouldBe(System.Text.Encoding.UTF8.GetBytes("hook-key"));
    }

    [Fact]
    public async Task An_inline_live_key_is_refused_like_any_other_live_key()
    {
        var options = new DeliveryOptions { Provider = "biteship", ApiKey = "biteship_live.abc", WebhookKey = "hook-key" };

        var failure = await Should.ThrowAsync<ShipmentBookingException>(
            () => new BiteshipApiKey(null!, options).GetAsync(CancellationToken.None));
        failure.Code.ShouldBe("shipment.booking_unavailable");
    }

    private const string TwoKilosRates =
        """
        {"success":true,"pricing":[
          {"courier_code":"jne","courier_service_code":"reg","courier_service_name":"Reguler","shipment_duration_range":"1 - 2","shipment_duration_unit":"days","price":18000},
          {"courier_code":"jne","courier_service_code":"yes","courier_service_name":"Yes","shipment_duration_range":"1 - 1","shipment_duration_unit":"days","price":22000},
          {"courier_code":"sicepat","courier_service_code":"reg","courier_service_name":"Reguler","shipment_duration_range":"2 - 3","shipment_duration_unit":"days","price":14000}
        ]}
        """;

    [Fact]
    public async Task The_rate_is_the_booked_service_priced_for_the_parcels_weight_and_value()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.OK, TwoKilosRates);
        var rates = new BiteshipCourierRates(ClientFor(stub), TimeProvider.System);

        var quoted = await rates.QuoteAsync("20232", "20232", 2_000, 250_000, CancellationToken.None);

        quoted.ShouldNotBeNull();
        quoted["jne"].ShouldBe(new CourierRate("JNE REG", 18_000, 2)); // REG, not the dearer YES
        quoted["sicepat"].ShouldBe(new CourierRate("SiCepat REG", 14_000, 3));
        quoted.ContainsKey("jnt").ShouldBeFalse(); // not quoted on this route

        var call = stub.Calls.ShouldHaveSingleItem();
        call.Path.ShouldBe("/v1/rates/couriers");
        using var body = JsonDocument.Parse(call.Body);
        var item = body.RootElement.GetProperty("items")[0];
        item.GetProperty("weight").GetInt32().ShouldBe(2_000);
        item.GetProperty("value").GetInt64().ShouldBe(250_000);
    }

    [Fact]
    public async Task The_same_parcel_on_the_same_route_is_quoted_once_so_the_list_and_the_charge_agree()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.OK, TwoKilosRates);
        var rates = new BiteshipCourierRates(ClientFor(stub), TimeProvider.System);

        var first = await rates.QuoteAsync("20232", "20232", 2_000, 250_000, CancellationToken.None);
        var second = await rates.QuoteAsync("20232", "20232", 2_000, 250_000, CancellationToken.None);

        second.ShouldBeSameAs(first);
        stub.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_outage_means_not_known_so_the_flat_table_can_take_over()
    {
        var stub = new StubBiteship().Answer(HttpStatusCode.ServiceUnavailable, "{}");
        var rates = new BiteshipCourierRates(ClientFor(stub), TimeProvider.System);

        (await rates.QuoteAsync("20232", "20232", 2_000, 250_000, CancellationToken.None)).ShouldBeNull();
    }

    [Theory]
    [InlineData("1 - 2", "days", 2)]
    [InlineData("1", "days", 1)]
    [InlineData("2 - 3", "days", 3)]
    [InlineData("1 - 3", "hours", 1)]
    [InlineData(null, null, 3)]
    [InlineData("soon", "days", 3)]
    public void The_slowest_quoted_time_is_the_estimate(string? range, string? unit, int expected)
    {
        BiteshipClient.SlowestDays(range, unit).ShouldBe(expected);
    }
}
