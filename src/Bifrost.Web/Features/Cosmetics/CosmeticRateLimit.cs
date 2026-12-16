using System.Globalization;
using Bifrost.Web.Configuration;
using Bifrost.Web.Features.Shared;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Cosmetics;

/// <summary>
/// Per-address fixed-window rate limiter protecting anonymous cosmetic device-claim and PoP token refresh endpoints.
/// Fails closed (503) if the limiter cannot decide.
/// </summary>
public sealed class CosmeticRateLimit(
    IOptions<CosmeticIssuerOptions> options,
    TimeProvider clock,
    ILogger<CosmeticRateLimit> logger)
{
    private readonly FixedWindowBudget _addresses = new(
        options.Value.Limits.PerAddressPermits,
        options.Value.Limits.Window,
        options.Value.Limits.MaxTrackedKeys,
        clock);

    /// <summary>Null when the request may proceed; otherwise the 429/503 refusal to return.</summary>
    public IResult? Refuse(HttpContext http)
    {
        try
        {
            if (_addresses.Spend(ClientAddress.BudgetKey(http.Connection.RemoteIpAddress)) is not { } denial)
            {
                return null;
            }

            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(denial.RetryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
            return Results.Json(
                new { error = "rate_limited", message = "Too many cosmetic token requests from this address." },
                statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(
                "Cosmetic rate limit could not decide ({ExceptionType}); the request is refused.",
                exception.GetType().Name);
            http.Response.Headers.RetryAfter = "60";
            return Results.Json(
                new { error = "rate_limiter_unavailable", message = "Cosmetic token service is temporarily unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
