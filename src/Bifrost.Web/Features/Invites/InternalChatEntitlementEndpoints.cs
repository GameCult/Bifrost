using System.Security.Cryptography;
using System.Text;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Invites;

/// <summary>
/// Loopback entitlement snapshot endpoint for internal chat services (Matrix / MAS bridge / concierge).
/// Mapped only when <c>Bifrost:InternalChat:TokenPath</c> is configured; guarded by a constant-time bearer check.
/// </summary>
public static class InternalChatEntitlementEndpoints
{
    public static void MapInternalChatEntitlements(this IEndpointRouteBuilder app)
    {
        app.MapGet("/internal/chat/entitlements/{localpart}", async (
            string localpart,
            HttpContext http,
            BifrostDbContext db,
            IOptions<InternalChatOptions> options,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";

            var expectedToken = options.Value.ResolveToken();
            if (string.IsNullOrEmpty(expectedToken))
            {
                return Results.NotFound();
            }

            var authHeader = http.Request.Headers.Authorization.ToString();
            if (!authHeader.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            var presented = authHeader["Bearer ".Length..];
            var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
            var presentedBytes = Encoding.UTF8.GetBytes(presented);
            if (!CryptographicOperations.FixedTimeEquals(presentedBytes, expectedBytes))
            {
                http.Response.Headers.WWWAuthenticate = "Bearer";
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            var snapshot = await ChatEntitlements.ResolveByLocalpartAsync(db, localpart, ct);
            return snapshot is null ? Results.NotFound() : Results.Json(snapshot);
        }).AllowAnonymous();
    }
}
