using Koleksi.Application.Features.Notifications;

namespace Koleksi.Api.Endpoints;

/// <summary>The signed-in person's notification history (the bell).</summary>
/// <remarks>
/// <para>
/// No <c>AllowAnonymous</c>: whose history it is comes from the access token, never from the route
/// or body, so there is no parameter that could name someone else's.
/// </para>
/// <para>
/// Rows carry facts, not sentences (kind, offer status and side, the other person's public
/// username, the item title, amounts, a short chat preview); the web tier writes the line in the
/// reader's language. Nothing here is a user id.
/// </para>
/// </remarks>
internal static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/api/notifications").WithTags("Notifications");

        group.MapGet("", ListAsync).WithName("ListNotifications");
        group.MapPost("/read", MarkReadAsync).WithName("MarkNotificationsRead");

        return app;
    }

    private static async Task<IResult> ListAsync(ListNotificationsHandler handler, HttpContext http, CancellationToken ct)
    {
        var result = await handler.HandleAsync(ct).ConfigureAwait(false);

        // Personal and changing: never cached by anything between here and the person.
        http.Response.Headers.CacheControl = "private, no-store";

        return Results.Ok(new
        {
            items = result.Items.Select(row => new
            {
                row.Id,
                Kind = row.Kind.ToString(),
                row.SubjectId,
                row.Href,
                row.Actor,
                row.Title,
                row.AmountRupiah,
                row.CounterAmountRupiah,
                OfferStatus = row.OfferStatus?.ToString(),
                Role = row.Role?.ToString(),
                row.Preview,
                row.Count,
                row.CreatedAt,
                row.UpdatedAt,
                Read = row.IsRead,
            }),
            unreadCount = result.UnreadCount,
        });
    }

    private static async Task<IResult> MarkReadAsync(MarkNotificationsReadRequest? body, MarkNotificationsReadHandler handler, CancellationToken ct)
    {
        // "all" marks every unread row the bell lists; otherwise exactly the ids named.
        var ids = body is { All: true } ? null : (IReadOnlyCollection<string>)(body?.Ids ?? []);
        await handler.HandleAsync(ids, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}

/// <param name="Ids">The rows to mark read.</param>
/// <param name="All">Mark every unread row the bell lists instead.</param>
internal sealed record MarkNotificationsReadRequest(string[]? Ids, bool? All);
