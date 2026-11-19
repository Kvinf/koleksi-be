using Koleksi.AdminApi.Security;
using Koleksi.Application.Features.Admin;
using Microsoft.AspNetCore.Mvc;

namespace Koleksi.AdminApi.Endpoints;

/// <summary>
/// The back office's Milestone 1 routes: the overview, disputes, and the holiday list. The paths, bodies and answers are the contract in
/// <c>koleksi-admin/BACKOFFICE.md</c> and <c>backoffice.types.ts</c>. Every route names the capability it needs; every POST is a staff
/// action that writes its audit entry in the same transaction as the change, and honours <c>Idempotency-Key</c>.
/// </summary>
internal static class BackofficeEndpoints
{
    public static IEndpointRouteBuilder MapBackofficeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/api/admin");

        // Only the dispute fields are real so far; see GetOverviewHandler.
        group.MapGet("/overview", async (GetOverviewHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.OverviewRead);

        group.MapGet("/disputes", async (
                [FromQuery] string? status,
                [FromQuery] string? q,
                ListDisputesHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(status ?? "open", q, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.DisputesRead);

        group.MapGet("/disputes/{orderId}", async (string orderId, GetDisputeHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(orderId, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.DisputesRead);

        group.MapPost("/disputes/{orderId}/notes", async (
                string orderId,
                [FromBody] AddDisputeNoteRequest body,
                HttpRequest request,
                AddDisputeNoteHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(orderId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.DisputesNote)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapPost("/disputes/{orderId}/resolve", async (
                string orderId,
                [FromBody] ResolveDisputeRequest body,
                HttpRequest request,
                ResolveDisputeHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(orderId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.DisputesResolve)
            .RequireRateLimiting(AdminRateLimits.Write);

        // Decides a remainder that was held when the buyer was refunded only part of the order. Same capability as ruling.
        group.MapPost("/disputes/{orderId}/settle-remainder", async (
                string orderId,
                [FromBody] SettleRemainderRequest body,
                HttpRequest request,
                SettleRemainderHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(orderId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.DisputesResolve)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapGet("/holidays", async ([FromQuery] int? year, ListHolidaysHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(year, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.HolidaysRead);

        group.MapPost("/holidays", async (
                [FromBody] AddHolidayRequest body,
                HttpRequest request,
                AddHolidayHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.HolidaysEdit)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapPost("/holidays/{date}/remove", async (
                string date,
                HttpRequest request,
                RemoveHolidayHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(date, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.HolidaysEdit)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapGet("/bounties/reported", async (ListReportedBountiesHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.BountiesRead);

        group.MapGet("/bounties/{bountyId}", async (string bountyId, GetReportedBountyHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(bountyId, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.BountiesRead);

        group.MapPost("/bounties/{bountyId}/remove", async (
                string bountyId,
                [FromBody] RemoveBountyRequest body,
                HttpRequest request,
                RemoveBountyHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(bountyId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.BountiesModerate)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapPost("/bounties/{bountyId}/dismiss", async (
                string bountyId,
                [FromBody] DismissBountyReportsRequest body,
                HttpRequest request,
                DismissBountyReportsHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(bountyId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.BountiesModerate)
            .RequireRateLimiting(AdminRateLimits.Write);

        // Store verification. The documents are private: opening one is its own audited call, so listing and reading an
        // application never touches them.
        group.MapGet("/store-verifications", async (
                [FromQuery] string? status,
                ListStoreVerificationsHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(status, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.StoreVerificationRead);

        group.MapGet("/store-verifications/{userId}", async (string userId, GetStoreVerificationHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(userId, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.StoreVerificationRead);

        group.MapPost("/store-verifications/{userId}/documents/{index:int}/link", async (
                string userId,
                int index,
                GetStoreDocumentLinkHandler handler,
                CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(userId, index, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.StoreVerificationDocuments)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapPost("/store-verifications/{userId}/approve", async (
                string userId,
                HttpRequest request,
                ApproveStoreVerificationHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(userId, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.StoreVerificationDecide)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapPost("/store-verifications/{userId}/reject", async (
                string userId,
                [FromBody] RejectStoreVerificationRequest body,
                HttpRequest request,
                RejectStoreVerificationHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(userId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.StoreVerificationDecide)
            .RequireRateLimiting(AdminRateLimits.Write);

        group.MapPost("/store-verifications/{userId}/revoke", async (
                string userId,
                [FromBody] RevokeStoreVerificationRequest body,
                HttpRequest request,
                RevokeStoreVerificationHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(userId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.StoreVerificationDecide)
            .RequireRateLimiting(AdminRateLimits.Write);

        // Ban appeals. Reversing one lifts the account's ban.
        group.MapGet("/appeals", async ([FromQuery] string? status, ListAppealsHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(status, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.AppealsRead);

        group.MapGet("/appeals/{id}", async (string id, GetAppealHandler handler, CancellationToken ct) =>
                Results.Ok(await handler.HandleAsync(id, ct).ConfigureAwait(false)))
            .RequireAuthorization(AdminCapabilities.AppealsRead);

        group.MapPost("/appeals/{id}/decision", async (
                string id,
                [FromBody] DecideAppealRequest body,
                HttpRequest request,
                DecideAppealHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(id, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.AppealsDecide)
            .RequireRateLimiting(AdminRateLimits.Write);

        // Accounts. Only "unban" is built; the other standing actions answer account.action_unavailable (409).
        group.MapPost("/users/{userId}/standing", async (
                string userId,
                [FromBody] AccountStandingActionRequest body,
                HttpRequest request,
                ActOnAccountStandingHandler handler,
                CancellationToken ct) =>
            {
                await handler.HandleAsync(userId, body, IdempotencyHeader.Read(request), ct).ConfigureAwait(false);
                return Results.NoContent();
            })
            .RequireAuthorization(AdminCapabilities.AccountsUnban)
            .RequireRateLimiting(AdminRateLimits.Write);

        return app;
    }
}
