using Koleksi.Application.Abstractions;
using Koleksi.Application.Features.Orders;
using Koleksi.Application.Features.Sellers;
using Koleksi.Domain.Orders;
using Koleksi.Domain.Users;
using Microsoft.AspNetCore.RateLimiting;

using static Koleksi.Api.Endpoints.IdempotencyHeader;

namespace Koleksi.Api.Endpoints;

/// <summary>Checkout, and a buyer's or seller's own orders.</summary>
/// <remarks>
/// <para>
/// No <c>AllowAnonymous</c> anywhere here — every route needs an identity, either as the
/// buyer checking out or reading their own purchases, or as the seller fulfilling one.
/// The payment gateway's own callback is a separate group entirely: see
/// <c>PaymentEndpoints</c>, which is anonymous by necessity and authenticates by HMAC
/// signature instead of a bearer token.
/// </para>
/// <para>
/// Responses never carry an account id. The two parties are named by their public handle
/// (<c>buyerHandle</c>, <c>sellerHandle</c>) and the caller's own side by <c>viewerRole</c>.
/// </para>
/// </remarks>
internal static class OrderEndpoints
{
    /// <summary>
    /// How long a double-submitted fulfilment or checkout request keeps replaying its first
    /// answer. A payment window is fifteen minutes; ten is ample for a retry and short enough
    /// that a deliberate second checkout later is a new request.
    /// </summary>
    private static readonly TimeSpan IdempotencyRetention = TimeSpan.FromMinutes(10);

    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/api/orders").WithTags("Orders");

        group.MapPost("/checkout", CheckoutAsync)
            .RequireRateLimiting(RateLimitPolicies.Checkout)
            .WithName("Checkout");
        group.MapGet("/courier-options", CourierOptionsAsync)
            .RequireRateLimiting(RateLimitPolicies.Checkout)
            .WithName("CourierOptions");
        group.MapGet("/mine", ListMyOrdersAsync).WithName("ListMyOrders");
        group.MapGet("/selling", ListMySalesAsync).WithName("ListMySales");
        group.MapGet("/{orderId}", GetOrderAsync).WithName("GetOrder");
        group.MapPost("/{orderId}/shipment", MarkShippedAsync).WithName("MarkOrderShipped");
        group.MapGet("/{orderId}/tracking", GetTrackingAsync).WithName("GetOrderTracking");
        group.MapGet("/{orderId}/label", GetLabelAsync).WithName("GetOrderLabel");
        group.MapPost("/{orderId}/release", ConfirmDeliveryAsync).WithName("ConfirmOrderDelivery");
        group.MapPost("/{orderId}/dispute", OpenDisputeAsync).WithName("OpenOrderDispute");
        group.MapPost("/{orderId}/cancel", CancelOrderAsync).WithName("CancelOrder");
        group.MapPost("/{orderId}/payment", RetryPaymentAsync)
            .RequireRateLimiting(RateLimitPolicies.Checkout)
            .WithName("RetryOrderPayment");

        return app;
    }

    /// <summary>
    /// The buyer asks for a new payment on an order they have not paid. Every call (with a new idempotency key) is a
    /// new transaction at the gateway; the same key replays the first answer. Answers like checkout does.
    /// </summary>
    private static async Task<IResult> RetryPaymentAsync(
        string orderId,
        RetryOrderPaymentHandler handler,
        IIdentityService identity,
        ICurrentUser user,
        IIdempotencyStore idempotency,
        HttpRequest http,
        CancellationToken ct)
    {
        if (Require(http, out var payKey) is { } missingPayKey)
        {
            return missingPayKey;
        }

        // Resolved from the caller's own bearer token, never trusted from the body (see CheckoutAsync).
        var bearerToken = BearerToken.Read(http);
        var email = bearerToken is null ? null : await identity.GetEmailAsync(bearerToken, ct).ConfigureAwait(false);
        if (email is null)
        {
            return Results.Json(new { code = "order.forbidden" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        var result = await idempotency.RunOnceAsync(
            $"order.pay:{user.RequireUserId()}:{orderId}",
            payKey,
            IdempotencyRetention,
            () => handler.HandleAsync(orderId, email, ct),
            ct,
            inFlight: InFlightPolicy.Reject).ConfigureAwait(false);

        if (!result.Found)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        return Results.Ok(new
        {
            orderId = result.OrderId,
            orderNumber = result.OrderNumber,
            grandTotalRupiah = result.GrandTotalRupiah,
            paymentRedirectUrl = result.PaymentRedirectUrl?.ToString(),
            paymentQrisPayload = result.PaymentQrisPayload,
            paymentUnavailable = result.PaymentUnavailable,
        });
    }

    /// <summary>
    /// Which couriers serve the seller of a listing to a postal code, so the buyer is only offered ones that can ship.
    /// <c>couriers: null</c> means nothing is known and every courier stays on offer.
    /// </summary>
    private static async Task<IResult> CourierOptionsAsync(
        string? listingId, string? postalCode, int? quantity, string? lines,
        IListingRepository listings, CourierScreen screen, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(listingId) || string.IsNullOrWhiteSpace(postalCode)
            || postalCode.Trim().Length > ShippingAddressInput.MaxPostalCodeLength)
        {
            return Results.BadRequest(new { code = "checkout.invalid_details" });
        }

        var listing = await listings.FindAsync(listingId, ct).ConfigureAwait(false);
        if (listing is null)
        {
            return Results.NotFound(new { code = "listing.not_found" });
        }

        var offered = await screen.AvailableAsync(listing.SellerId, postalCode, ct).ConfigureAwait(false);

        // The parcel being priced: this listing and quantity, or (for a cart shop) every "id:quantity" in `lines` that is
        // this seller's. The weight and value come from the stored listings, never from the request.
        var wanted = ParseLines(lines) ?? [(listing.Id, Math.Clamp(quantity ?? 1, 1, IListingHoldStore.MaxQuantityPerOrder))];
        long grams = 0;
        long value = 0;
        foreach (var (wantedId, wantedQuantity) in wanted)
        {
            var line = string.Equals(wantedId, listing.Id, StringComparison.Ordinal)
                ? listing
                : await listings.FindAsync(wantedId, ct).ConfigureAwait(false);
            if (line is null || !string.Equals(line.SellerId, listing.SellerId, StringComparison.Ordinal))
            {
                continue;
            }

            grams += (long)line.WeightGrams * wantedQuantity;
            value += line.Price.Rupiah * wantedQuantity;
        }

        var quotes = grams is > 0 and <= int.MaxValue
            ? await screen.QuoteAsync(listing.SellerId, postalCode, (int)grams, value, ct).ConfigureAwait(false)
            : null;

        return Results.Ok(new
        {
            couriers = offered?.Order(StringComparer.Ordinal).ToArray(),
            pricedForGrams = grams,
            quotes = quotes?.ToDictionary(
                pair => pair.Key,
                pair => new { pair.Value.ServiceName, pair.Value.CostRupiah, pair.Value.EstimatedDays },
                StringComparer.Ordinal),
        });
    }

    /// <summary>"id:2,id:1" as pairs; <c>null</c> when absent or malformed. At most the cart's own item limit.</summary>
    private static List<(string ListingId, int Quantity)>? ParseLines(string? lines)
    {
        if (string.IsNullOrWhiteSpace(lines) || lines.Length > 1_000)
        {
            return null;
        }

        var parsed = new List<(string, int)>();
        foreach (var part in lines.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(20))
        {
            var pair = part.Split(':', 2);
            if (pair.Length != 2 || pair[0].Length == 0 || !int.TryParse(pair[1], out var count) || count < 1)
            {
                return null;
            }

            parsed.Add((pair[0], Math.Min(count, IListingHoldStore.MaxQuantityPerOrder)));
        }

        return parsed.Count == 0 ? null : parsed;
    }

    private static async Task<IResult> CheckoutAsync(
        CheckoutRequest request,
        CheckoutHandler handler,
        IIdentityService identity,
        ICurrentUser user,
        IIdempotencyStore idempotency,
        HttpRequest http,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (Require(http, out var checkoutKey) is { } missingKey)
        {
            return missingKey;
        }

        if (!Enum.TryParse<CheckoutSource>(request.Source, ignoreCase: false, out var source))
        {
            return Results.BadRequest(new { code = "order.invalid_source" });
        }

        // A missing or half-empty address is a malformed request, not a server fault, and it is
        // stored on the order as evidence: every field present and bounded before anything runs.
        var shipTo = request.ShipTo?.ToInput();

        if (string.IsNullOrWhiteSpace(request.ReferenceId) || shipTo is null || !shipTo.IsValid())
        {
            return Results.BadRequest(new { code = "checkout.invalid_details" });
        }

        if (string.IsNullOrWhiteSpace(request.CourierCode))
        {
            return Results.BadRequest(new { code = "order.invalid_courier" });
        }

        // Resolved from the caller's own bearer token, never trusted from the body — see
        // CheckoutCommand.BuyerEmail's own remarks.
        var bearerToken = BearerToken.Read(http);
        var email = bearerToken is null ? null : await identity.GetEmailAsync(bearerToken, ct).ConfigureAwait(false);
        if (email is null)
        {
            // Cannot happen for a real, authenticated caller — the fallback policy already
            // required a valid token — but a coarse refusal is cheaper than trusting it.
            return Results.Json(new { code = "order.forbidden" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        var command = new CheckoutCommand(source, request.ReferenceId, email, shipTo, request.CourierCode, request.Quantity ?? 1);

        // A double-tap on "Pay", or a retry of a request whose answer never arrived, must not
        // create a second order: the same key replays the first result. No key, no protection.
        var result = await idempotency.RunOnceAsync(
            $"order.checkout:{user.RequireUserId()}",
            checkoutKey,
            IdempotencyRetention,
            () => handler.HandleAsync(command, ct),
            ct,
            inFlight: InFlightPolicy.Reject,
            fingerprint: RequestFingerprint.Of(
                source, request.ReferenceId, command.Quantity, request.CourierCode,
                shipTo.RecipientName, shipTo.Phone, shipTo.Street, shipTo.City, shipTo.Province, shipTo.PostalCode)).ConfigureAwait(false);

        if (!result.Found)
        {
            return Results.NotFound(new { code = "order.reference_not_found" });
        }

        return Results.Ok(new
        {
            orderId = result.OrderId,
            orderNumber = result.OrderNumber,
            grandTotalRupiah = result.GrandTotalRupiah,
            paymentRedirectUrl = result.PaymentRedirectUrl?.ToString(),
            paymentQrisPayload = result.PaymentQrisPayload,
            paymentUnavailable = result.PaymentUnavailable,
        });
    }

    private static async Task<IResult> GetOrderAsync(
        string orderId,
        ICurrentUser user,
        IOrderRepository orders,
        PublicIdentityResolver identities,
        IDeliveryTracker tracker,
        IShipmentBooker booker,
        IMediaStorage media,
        CancellationToken ct)
    {
        var order = await orders.FindAsync(orderId, ct).ConfigureAwait(false);
        if (order is null)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        // Same coarse answer for "does not exist" and "not yours" — distinguishing them
        // would let this endpoint be used to probe which order ids are real.
        var callerId = user.RequireUserId();
        var viewerRole = RoleOf(order, callerId);
        if (viewerRole is null)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        // The frontend only ever knows the caller's own username, never their raw Cognito
        // subject — SessionUser carries no id — so it cannot compare the parties itself the
        // way GetListingHandler.IsOwnListing does server-side. Naming the role here is that
        // same derivation, just returned instead of applied. It is also on the order itself,
        // so a row and its detail read alike.
        var handles = await HandlesAsync(identities, [order], ct).ConfigureAwait(false);
        var bookable = booker.IsConfigured && booker.Supports(order.Courier.CourierCode);
        return Results.Ok(new { order = ToOrderDetail(order, viewerRole, handles, tracker.IsConfigured, media, bookable), viewerRole });
    }

    /// <summary>Bounds on what a courier's free text can make us send on: a history is short and each note shorter.</summary>
    private const int MaxTrackingEvents = 50;

    private const int MaxTrackingNoteLength = 300;

    /// <summary>
    /// The parcel's journey, read live from the booking service. Both parties may read it; anyone else gets the same
    /// <c>404</c> a missing order gets. A shipment with no booking behind it (the seller typed the waybill) has no history here.
    /// </summary>
    private static async Task<IResult> GetTrackingAsync(
        string orderId, ICurrentUser user, IOrderRepository orders, IShipmentBooker booker, CancellationToken ct)
    {
        var order = await orders.FindAsync(orderId, ct).ConfigureAwait(false);
        if (order is null || RoleOf(order, user.RequireUserId()) is null)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        var providerOrderId = order.Shipment?.ProviderOrderId;
        if (string.IsNullOrWhiteSpace(providerOrderId) || !booker.IsConfigured)
        {
            return Results.Ok(new { available = false });
        }

        try
        {
            var tracking = await booker.GetTrackingAsync(providerOrderId, ct).ConfigureAwait(false);
            if (tracking is null)
            {
                return Results.Ok(new { available = false });
            }

            return Results.Ok(new
            {
                available = true,
                status = tracking.Status,
                link = tracking.TrackingLink is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                    ? link
                    : null,
                history = tracking.History
                    .TakeLast(MaxTrackingEvents)
                    .Select(step => new
                    {
                        status = step.Status,
                        note = step.Note is { Length: > MaxTrackingNoteLength } note ? note[..MaxTrackingNoteLength] : step.Note,
                        at = step.At,
                    }),
            });
        }
        catch (ShipmentBookingException failure)
        {
            // The booking service is down or refused: say so and let the page keep working without the timeline.
            return Results.Json(new { code = failure.Code }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>
    /// A link to the courier's printable label (PDF), for the seller only. <c>url</c> is <c>null</c> when the booking service has
    /// none to give (its plan may not include labels, or the waybill was typed), and the page then prints its own label.
    /// </summary>
    private static async Task<IResult> GetLabelAsync(
        string orderId, ICurrentUser user, IOrderRepository orders, IShipmentBooker booker, CancellationToken ct)
    {
        var order = await orders.FindAsync(orderId, ct).ConfigureAwait(false);
        var callerId = user.RequireUserId();
        if (order is null || RoleOf(order, callerId) is null)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        if (!string.Equals(order.SellerId, callerId, StringComparison.Ordinal))
        {
            return Results.Json(new { code = "order.forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        }

        var providerOrderId = order.Shipment?.ProviderOrderId;
        if (order.Shipment is null)
        {
            return Results.Json(new { code = "order.not_shipped" }, statusCode: StatusCodes.Status409Conflict);
        }

        if (string.IsNullOrWhiteSpace(providerOrderId) || !booker.IsConfigured)
        {
            return Results.Ok(new { url = (string?)null });
        }

        try
        {
            return Results.Ok(new { url = await booker.GetLabelUrlAsync(providerOrderId, ct).ConfigureAwait(false) });
        }
        catch (ShipmentBookingException)
        {
            // An outage must not stop a seller printing: no PDF link, so the page falls back to its own label.
            return Results.Ok(new { url = (string?)null });
        }
    }

    private static async Task<IResult> ListMyOrdersAsync(
        ICurrentUser user, IOrderRepository orders, PublicIdentityResolver identities, string? cursor, CancellationToken ct)
    {
        var callerId = user.RequireUserId();
        var page = await orders.ListForBuyerAsync(callerId, cursor, limit: 20, ct).ConfigureAwait(false);
        var handles = await HandlesAsync(identities, page.Items, ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            items = page.Items.Select(order => ToOrderRow(order, RoleOf(order, callerId) ?? "buyer", handles)),
            nextCursor = page.NextCursor,
        });
    }

    private static async Task<IResult> ListMySalesAsync(
        ICurrentUser user, IOrderRepository orders, PublicIdentityResolver identities, string? cursor, CancellationToken ct)
    {
        var callerId = user.RequireUserId();
        var page = await orders.ListForSellerAsync(callerId, cursor, limit: 20, ct).ConfigureAwait(false);
        var handles = await HandlesAsync(identities, page.Items, ct).ConfigureAwait(false);

        return Results.Ok(new
        {
            items = page.Items.Select(order => ToOrderRow(order, RoleOf(order, callerId) ?? "seller", handles)),
            nextCursor = page.NextCursor,
        });
    }

    private static async Task<IResult> MarkShippedAsync(
        string orderId,
        MarkShippedRequest request,
        MarkOrderShippedHandler handler,
        ICurrentUser user,
        IIdempotencyStore idempotency,
        HttpRequest http,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The packed-parcel photo is always required. The label photo is required with a typed waybill: the handler checks it,
        // because a booked shipment has no label to photograph yet.
        if (string.IsNullOrWhiteSpace(request.PackedParcelPhotoKey))
        {
            return Results.BadRequest(new { code = "shipment.proof_required" });
        }

        // The waybill's length rules (too short, too long) are the domain's, raised by
        // Shipment.Create with their own codes; a blank one is simply "too short".
        var pickup = request.Pickup is { } typed
            ? new PickupAddressInput(typed.ContactName ?? "", typed.Phone ?? "", typed.Line ?? "", typed.City ?? "", typed.Province, typed.PostalCode ?? "")
            : null;
        var command = new MarkOrderShippedCommand(
            orderId, request.TrackingNumber, request.PackedParcelPhotoKey,
            request.TrackingLabelPhotoKey, request.ShippedOn, request.WeightGrams, request.PickupAddressId, pickup);

        var outcome = await idempotency.RunOnceAsync(
            $"order.ship:{user.RequireUserId()}:{orderId}",
            Read(http),
            IdempotencyRetention,
            () => handler.HandleAsync(command, ct),
            ct,
            inFlight: InFlightPolicy.Reject,
            fingerprint: RequestFingerprint.Of(
                request.TrackingNumber, request.PackedParcelPhotoKey, request.TrackingLabelPhotoKey, request.ShippedOn,
                request.WeightGrams, request.PickupAddressId,
                request.Pickup?.ContactName, request.Pickup?.Phone, request.Pickup?.Line, request.Pickup?.City,
                request.Pickup?.Province, request.Pickup?.PostalCode)).ConfigureAwait(false);

        return outcome.Found
            ? Results.Ok(new { escrowState = outcome.EscrowState.ToString() })
            : Results.NotFound(new { code = "order.not_found" });
    }

    private static async Task<IResult> ConfirmDeliveryAsync(
        string orderId,
        ConfirmDeliveryHandler handler,
        ICurrentUser user,
        IIdempotencyStore idempotency,
        HttpRequest http,
        CancellationToken ct)
    {
        var outcome = await idempotency.RunOnceAsync(
            $"order.release:{user.RequireUserId()}:{orderId}",
            Read(http),
            IdempotencyRetention,
            () => handler.HandleAsync(orderId, ct),
            ct,
            inFlight: InFlightPolicy.Reject).ConfigureAwait(false);

        return outcome.Found
            ? Results.Ok(new { escrowState = outcome.EscrowState.ToString() })
            : Results.NotFound(new { code = "order.not_found" });
    }

    private static async Task<IResult> OpenDisputeAsync(
        string orderId,
        OpenDisputeRequest request,
        OpenOrderDisputeHandler handler,
        ICurrentUser user,
        IIdempotencyStore idempotency,
        HttpRequest http,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return Results.BadRequest(new { code = "order.dispute_reason_required" });
        }

        if (reason.Length > Dispute.MaxReasonLength)
        {
            return Results.BadRequest(new { code = "order.dispute_reason_too_long" });
        }

        var outcome = await idempotency.RunOnceAsync(
            $"order.dispute:{user.RequireUserId()}:{orderId}",
            Read(http),
            IdempotencyRetention,
            () => handler.HandleAsync(orderId, reason, ct),
            ct,
            inFlight: InFlightPolicy.Reject).ConfigureAwait(false);

        return outcome.Found
            ? Results.Ok(new { escrowState = outcome.EscrowState.ToString() })
            : Results.NotFound(new { code = "order.not_found" });
    }

    /// <summary>
    /// The buyer cancels an order they have not paid for. Answers the updated order exactly as
    /// <c>GET /api/orders/{orderId}</c> would.
    /// </summary>
    private static async Task<IResult> CancelOrderAsync(
        string orderId,
        CancelOrderHandler handler,
        IOrderRepository orders,
        PublicIdentityResolver identities,
        IDeliveryTracker tracker,
        IMediaStorage media,
        ICurrentUser user,
        IIdempotencyStore idempotency,
        HttpRequest http,
        CancellationToken ct)
    {
        var callerId = user.RequireUserId();

        // A retry with the same key replays the first outcome instead of failing on the order
        // already being cancelled. The scope names the order, so one key cannot cross orders.
        var outcome = await idempotency.RunOnceAsync(
            $"order.cancel:{callerId}:{orderId}",
            Read(http),
            IdempotencyRetention,
            () => handler.HandleAsync(orderId, ct),
            ct).ConfigureAwait(false);

        if (!outcome.Found || outcome.OrderId is null)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        var order = await orders.FindAsync(outcome.OrderId, ct).ConfigureAwait(false);
        var viewerRole = order is null ? null : RoleOf(order, callerId);
        if (order is null || viewerRole is null)
        {
            return Results.NotFound(new { code = "order.not_found" });
        }

        var handles = await HandlesAsync(identities, [order], ct).ConfigureAwait(false);
        return Results.Ok(new
        {
            order = ToOrderDetail(order, viewerRole, handles, tracker.IsConfigured, media),
            viewerRole,
            escrowState = order.EscrowState.ToString(),
        });
    }

    /// <summary>"buyer", "seller", or <c>null</c> for someone who is neither.</summary>
    private static string? RoleOf(Order order, string callerId) =>
        string.Equals(order.BuyerId, callerId, StringComparison.Ordinal) ? "buyer"
        : string.Equals(order.SellerId, callerId, StringComparison.Ordinal) ? "seller"
        : null;

    /// <summary>The public handle of every party to the given orders, keyed by account id.</summary>
    private static Task<IReadOnlyDictionary<string, PublicProfile>> HandlesAsync(
        PublicIdentityResolver identities, IEnumerable<Order> orders, CancellationToken ct) =>
        identities.ResolveManyAsync(orders.SelectMany(order => new[] { order.BuyerId, order.SellerId }), ct);

    private static object ToOrderRow(Order order, string viewerRole, IReadOnlyDictionary<string, PublicProfile> handles) => new
    {
        order.Id,
        order.OrderNumber,
        buyerHandle = handles[order.BuyerId].Handle,
        sellerHandle = handles[order.SellerId].Handle,
        viewerRole,
        title = order.Lines.Count > 0 ? order.Lines[0].Title : null,
        grandTotalRupiah = order.GrandTotal.Rupiah,
        escrowState = order.EscrowState.ToString(),
        bountyCode = order.BountyId is null ? null : Koleksi.Domain.Bounties.BountyCode.For(order.BountyId),
        order.CreatedAt,
    };

    /// <summary>
    /// The delivery address, as the viewer may see it. The buyer always sees their own. The
    /// seller sees it only once the order is paid: before that anyone could list an item,
    /// watch checkouts and harvest names, phone numbers and streets (QA S-02), and a cancelled
    /// order never ships, so it never reveals one either. Omitted from the JSON when null.
    /// </summary>
    private static object? ShipToFor(Order order, string viewerRole)
    {
        var revealed = string.Equals(viewerRole, "buyer", StringComparison.Ordinal)
            || order.EscrowState is not (EscrowState.AwaitingPayment or EscrowState.Cancelled);
        if (!revealed)
        {
            return null;
        }

        return new
        {
            order.ShipTo.RecipientName,
            order.ShipTo.Phone,
            order.ShipTo.Street,
            order.ShipTo.City,
            order.ShipTo.Province,
            order.ShipTo.PostalCode,
        };
    }

    private static object ToOrderDetail(
        Order order, string viewerRole, IReadOnlyDictionary<string, PublicProfile> handles, bool courierTracking, IMediaStorage media,
        bool courierBookable = false) => new
    {
        order.Id,
        order.OrderNumber,
        buyerHandle = handles[order.BuyerId].Handle,
        sellerHandle = handles[order.SellerId].Handle,
        viewerRole,
        lines = order.Lines.Select(line => new
        {
            line.ListingId,
            line.Title,
            line.PhotoKey,
            photoUrl = media.OriginalUrl(line.PhotoKey),
            unitPriceRupiah = line.UnitPrice.Rupiah,
            line.Quantity,
        }),
        shipTo = ShipToFor(order, viewerRole),
        courier = new
        {
            order.Courier.CourierCode,
            order.Courier.ServiceName,
            costRupiah = order.Courier.Cost.Rupiah,
            order.Courier.EstimatedDays,
            order.Courier.PricedForGrams,
        },
        itemsTotalRupiah = order.ItemsTotal.Rupiah,
        shippingTotalRupiah = order.ShippingTotal.Rupiah,
        grandTotalRupiah = order.GrandTotal.Rupiah,
        escrowState = order.EscrowState.ToString(),
        order.CreatedAt,
        order.PaidAt,
        order.ShippedAt,
        order.DeliveredAt,
        order.ReleasedAt,
        autoReleaseAt = order.AutoReleaseAt,

        // Two promises the order page makes, so it says exactly what will happen: the unpaid order's own
        // deadline (fifteen minutes, thirty for an auction win), and whether the courier is asked about the
        // parcel (when it is not, only the buyer's confirmation releases the money).
        paymentDueAt = order.PaymentDueAt,
        source = order.Source.ToString(),
        bountyId = order.BountyId,
        bountyCode = order.BountyId is null ? null : Koleksi.Domain.Bounties.BountyCode.For(order.BountyId),
        courierTracking,

        // Whether we can book this order's courier for the seller (then the ship form asks for a weight, not a waybill).
        // Only the order page's own read says so; the lists and a cancel answer false.
        courierBookable,

        // What the seller will receive when escrow releases. Only the seller needs it; the buyer's view omits it.
        sellerPayoutRupiah = string.Equals(viewerRole, "seller", StringComparison.Ordinal) ? order.SellerPayout.Rupiah : (long?)null,
        trackingNumber = order.Shipment?.TrackingNumber,

        // Whether a booking stands behind the shipment, so the page can offer the parcel's history.
        trackable = !string.IsNullOrWhiteSpace(order.Shipment?.ProviderOrderId),
        disputeOpen = order.Dispute is { Resolution: null },

        // A paid order that has not shipped cannot be disputed until this moment (the seller's time to ship). Null once it
        // no longer matters, so the page shows the dispute action whenever this is absent.
        disputableFrom = order.EscrowState == EscrowState.Paid ? order.DisputableFrom : null,
    };

    private sealed record ShippingAddressRequest(
        string? RecipientName, string? Phone, string? Street, string? City, string? Province, string? PostalCode)
    {
        public ShippingAddressInput ToInput() => new(
            RecipientName ?? string.Empty, Phone ?? string.Empty, Street ?? string.Empty,
            City ?? string.Empty, Province ?? string.Empty, PostalCode ?? string.Empty);
    }

    private sealed record CheckoutRequest(
        string Source, string ReferenceId, ShippingAddressRequest? ShipTo, string CourierCode, int? Quantity = null);

    /// <summary>A blank <c>TrackingNumber</c> asks for the courier to be booked, which needs <c>WeightGrams</c>.</summary>
    private sealed record MarkShippedRequest(
        string? TrackingNumber, string PackedParcelPhotoKey, string? TrackingLabelPhotoKey, DateOnly ShippedOn, int? WeightGrams = null,
        string? PickupAddressId = null, PickupAddressRequest? Pickup = null);

    /// <summary>A pickup address typed for one shipment. Every field is validated by the domain, not trusted.</summary>
    private sealed record PickupAddressRequest(
        string? ContactName, string? Phone, string? Line, string? City, string? Province, string? PostalCode);

    private sealed record OpenDisputeRequest(string? Reason);
}
