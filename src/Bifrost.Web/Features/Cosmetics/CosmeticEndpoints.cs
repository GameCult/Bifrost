using System.Text.Json;
using Bifrost.Web.Configuration;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Shared;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Cosmetics;

public sealed record CreateDeviceClaimRequest(string? DevicePublicKeyBase64);

public sealed record ExchangeDeviceClaimTokenRequest(string? DevicePublicKeyBase64, string? PopSignatureBase64);

public sealed record IssueRefreshChallengeRequest(string? DevicePublicKeyBase64);

public sealed record RefreshTokenRequest(string? DevicePublicKeyBase64, string? Challenge, string? PopSignatureBase64);

public sealed record PurchaseCosmeticsRequest(ushort[]? SkuShortIds);

public sealed record ClaimItchPurchaseRequest(string? DownloadKey);

public static class CosmeticEndpoints
{
    private const int SmallJsonBodyCapBytes = 4 * 1024;
    private const int PurchaseJsonBodyCapBytes = 8 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void MapCosmetics(this IEndpointRouteBuilder app)
    {
        app.MapGet("/.well-known/rtd-cosmetic-keys", (HttpContext http, CosmeticKeyMaterial keyMaterial) =>
        {
            if (!keyMaterial.IsConfigured)
            {
                http.Response.Headers.CacheControl = "no-store";
                return JsonError("Cosmetic issuer is not configured.", StatusCodes.Status503ServiceUnavailable);
            }

            http.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Json(keyMaterial.GetWellKnownResponse(), JsonOptions);
        }).AllowAnonymous();

        app.MapGet("/api/cosmetics/catalog", (HttpContext http, IOptions<CosmeticIssuerOptions> options) =>
        {
            http.Response.Headers.CacheControl = "public, max-age=300";
            decimal rate = options.Value.EurToUsdDisplayRate;
            var items = CosmeticSkuCatalog.All
                .Select(sku => new
                {
                    sku.ShortId,
                    sku.SkuId,
                    sku.DisplayName,
                    sku.Category,
                    sku.Slot,
                    sku.PriceCoins,
                    sku.EurCents,
                    usdCentsApprox = CosmeticSkuCatalog.ComputeUsdCentsApprox(sku.EurCents, rate)
                })
                .ToArray();

            return Results.Json(new
            {
                settlementCurrency = CosmeticSkuCatalog.SettlementCurrency,
                coinsPerEur = CosmeticSkuCatalog.CoinsPerEur,
                eurToUsdDisplayRate = rate,
                items
            }, JsonOptions);
        }).AllowAnonymous();

        app.MapPost("/api/cosmetics/device-claims", async (
            HttpContext http,
            CosmeticRateLimit rateLimit,
            CosmeticTokenService tokenService,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (rateLimit.Refuse(http) is { } refused)
            {
                return refused;
            }

            var (body, readError) = await ReadCappedJsonAsync<CreateDeviceClaimRequest>(http, SmallJsonBodyCapBytes, ct);
            if (readError is not null)
            {
                return readError;
            }

            var result = await tokenService.CreateDeviceClaimAsync(body?.DevicePublicKeyBase64, ct);
            return result.Status switch
            {
                DeviceClaimCreateStatus.Created => Results.Json(new
                {
                    claimId = result.ClaimId,
                    userCode = result.UserCode,
                    verificationUrl = result.VerificationUrl,
                    expiresAtUnix = result.ExpiresAtUnix,
                    pollIntervalSeconds = result.PollIntervalSeconds
                }, JsonOptions),
                DeviceClaimCreateStatus.NotConfigured => JsonError(result.Message, StatusCodes.Status503ServiceUnavailable),
                _ => JsonError(result.Message, StatusCodes.Status400BadRequest)
            };
        }).AllowAnonymous();

        app.MapPost("/api/cosmetics/device-claims/{claimId:guid}/token", async (
            Guid claimId,
            HttpContext http,
            CosmeticRateLimit rateLimit,
            CosmeticTokenService tokenService,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (rateLimit.Refuse(http) is { } refused)
            {
                return refused;
            }

            var (body, readError) = await ReadCappedJsonAsync<ExchangeDeviceClaimTokenRequest>(http, SmallJsonBodyCapBytes, ct);
            if (readError is not null)
            {
                return readError;
            }

            var result = await tokenService.ExchangeApprovedClaimForTokenAsync(
                claimId,
                body?.DevicePublicKeyBase64,
                body?.PopSignatureBase64,
                ct);

            return MapTokenIssueResult(result);
        }).AllowAnonymous();

        app.MapPost("/api/cosmetics/token/challenge", async (
            HttpContext http,
            CosmeticRateLimit rateLimit,
            CosmeticTokenService tokenService,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (rateLimit.Refuse(http) is { } refused)
            {
                return refused;
            }

            var (body, readError) = await ReadCappedJsonAsync<IssueRefreshChallengeRequest>(http, SmallJsonBodyCapBytes, ct);
            if (readError is not null)
            {
                return readError;
            }

            var result = tokenService.IssueRefreshChallenge(body?.DevicePublicKeyBase64);
            return result.Status switch
            {
                RefreshChallengeStatus.Issued => Results.Json(new
                {
                    challenge = result.Challenge,
                    expiresAtUnix = result.ExpiresAtUnix
                }, JsonOptions),
                RefreshChallengeStatus.NotConfigured => JsonError(result.Message, StatusCodes.Status503ServiceUnavailable),
                _ => JsonError(result.Message, StatusCodes.Status400BadRequest)
            };
        }).AllowAnonymous();

        app.MapPost("/api/cosmetics/token/refresh", async (
            HttpContext http,
            CosmeticRateLimit rateLimit,
            CosmeticTokenService tokenService,
            CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (rateLimit.Refuse(http) is { } refused)
            {
                return refused;
            }

            var (body, readError) = await ReadCappedJsonAsync<RefreshTokenRequest>(http, SmallJsonBodyCapBytes, ct);
            if (readError is not null)
            {
                return readError;
            }

            var result = await tokenService.RefreshTokenAsync(
                body?.DevicePublicKeyBase64,
                body?.Challenge,
                body?.PopSignatureBase64,
                ct);

            return MapTokenIssueResult(result);
        }).AllowAnonymous();

        // Explicit 401 JSON auth check (instead of RequireAuthorization's cookie 302 redirect) matching ConsentEndpoints.
        app.MapPost("/api/cosmetics/purchase", async (
            HttpContext http,
            ICurrentBifrostActorAccessor actors,
            CultCoinLedgerService ledger,
            IOptions<BifrostHostOptions> hostOptions,
            CancellationToken ct) =>
        {
            var (account, body, error) = await PrepareAuthenticatedJsonPostAsync<PurchaseCosmeticsRequest>(
                http, actors, hostOptions.Value, PurchaseJsonBodyCapBytes, ct);
            if (error is not null)
            {
                return error;
            }

            var result = await ledger.PurchaseSkusAsync(account!.Id, body?.SkuShortIds, ct);
            return result.Status switch
            {
                CosmeticPurchaseStatus.Purchased => Results.Json(new
                {
                    transactionId = result.TransactionId,
                    balanceCultCoin = result.BalanceCoins,
                    purchasedSkuShortIds = result.PurchasedSkuShortIds,
                    ownedSkuShortIds = result.OwnedSkuShortIds
                }, JsonOptions),
                CosmeticPurchaseStatus.AccountSuspended => JsonError(result.Message, StatusCodes.Status403Forbidden),
                CosmeticPurchaseStatus.AccountNotFound => JsonError(result.Message, StatusCodes.Status404NotFound),
                CosmeticPurchaseStatus.AlreadyOwned => JsonError(result.Message, StatusCodes.Status409Conflict, "already_owned"),
                CosmeticPurchaseStatus.InsufficientBalance => JsonError(result.Message, StatusCodes.Status409Conflict, "insufficient_balance"),
                _ => JsonError(result.Message, StatusCodes.Status400BadRequest)
            };
        }).AllowAnonymous();

        app.MapPost("/api/cosmetics/itch/claim", async (
            HttpContext http,
            ICurrentBifrostActorAccessor actors,
            ItchPurchaseClaimService itchClaims,
            IOptions<BifrostHostOptions> hostOptions,
            CancellationToken ct) =>
        {
            var (account, body, error) = await PrepareAuthenticatedJsonPostAsync<ClaimItchPurchaseRequest>(
                http, actors, hostOptions.Value, SmallJsonBodyCapBytes, ct);
            if (error is not null)
            {
                return error;
            }

            var result = await itchClaims.ClaimDownloadKeyAsync(account!.Id, body?.DownloadKey, ct);
            return result.Status switch
            {
                ItchClaimStatus.Claimed => Results.Json(new
                {
                    receiptId = result.ReceiptId,
                    purchaseId = result.PurchaseId,
                    creditedCultCoin = result.CreditedCultCoin,
                    balanceCultCoin = result.BalanceCultCoin,
                    sourceCurrency = result.SourceCurrency,
                    sourceAmountMinor = result.SourceAmountMinor
                }, JsonOptions),
                ItchClaimStatus.NotConfigured => JsonError(result.Message, StatusCodes.Status503ServiceUnavailable),
                ItchClaimStatus.AlreadyClaimed => JsonError(result.Message, StatusCodes.Status409Conflict, "already_claimed"),
                ItchClaimStatus.PurchaseRefunded => JsonError(result.Message, StatusCodes.Status409Conflict, "purchase_refunded"),
                ItchClaimStatus.UnlinkedDownloadKey => JsonError(result.Message, StatusCodes.Status400BadRequest, "unlinked_download_key"),
                ItchClaimStatus.AccountSuspended => JsonError(result.Message, StatusCodes.Status403Forbidden),
                ItchClaimStatus.AccountNotFound => JsonError(result.Message, StatusCodes.Status404NotFound),
                ItchClaimStatus.UpstreamError => JsonError(result.Message, StatusCodes.Status502BadGateway),
                _ => JsonError(result.Message, StatusCodes.Status400BadRequest)
            };
        }).AllowAnonymous();
    }

    private static async Task<(UserAccount? Account, T? Body, IResult? Error)> PrepareAuthenticatedJsonPostAsync<T>(
        HttpContext http,
        ICurrentBifrostActorAccessor actors,
        BifrostHostOptions host,
        int maxBytes,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!AllowsAuthenticatedJsonPost(http.Request, host))
        {
            return (null, default, JsonError("Cross-site request refused.", StatusCodes.Status403Forbidden));
        }

        var actor = await actors.GetAsync(ct);
        if (!actor.IsAuthenticated || actor.UserAccount is null)
        {
            return (null, default, JsonError("Authentication required.", StatusCodes.Status401Unauthorized));
        }

        if (!http.Request.HasJsonContentType())
        {
            return (null, default, JsonError("Content-Type must be application/json.", StatusCodes.Status415UnsupportedMediaType));
        }

        var (body, readError) = await ReadCappedJsonAsync<T>(http, maxBytes, ct);
        return readError is not null
            ? (null, default, readError)
            : (actor.UserAccount, body, null);
    }

    private static IResult MapTokenIssueResult(CosmeticTokenIssueResult result) =>
        result.Status switch
        {
            CosmeticTokenIssueStatus.Issued => Results.Json(new
            {
                tokenBase64 = result.TokenBase64,
                expiresAtUnix = result.ExpiresAtUnix,
                balanceCultCoin = result.BalanceCultCoin,
                accountName = result.AccountName
            }, JsonOptions),
            CosmeticTokenIssueStatus.NotConfigured => JsonError(result.Message, StatusCodes.Status503ServiceUnavailable),
            CosmeticTokenIssueStatus.AuthorizationPending => JsonError(result.Message, StatusCodes.Status400BadRequest, "authorization_pending"),
            CosmeticTokenIssueStatus.Expired => JsonError(result.Message, StatusCodes.Status400BadRequest, "expired_token"),
            CosmeticTokenIssueStatus.Denied => JsonError(result.Message, StatusCodes.Status403Forbidden, "access_denied"),
            CosmeticTokenIssueStatus.AccountSuspended => JsonError(result.Message, StatusCodes.Status403Forbidden, "account_suspended"),
            CosmeticTokenIssueStatus.AlreadyConsumed => JsonError(result.Message, StatusCodes.Status409Conflict, "already_consumed"),
            CosmeticTokenIssueStatus.DeviceKeyMismatch => JsonError(result.Message, StatusCodes.Status401Unauthorized, "device_key_mismatch"),
            CosmeticTokenIssueStatus.InvalidProofOfPossession => JsonError(result.Message, StatusCodes.Status401Unauthorized, "invalid_pop"),
            CosmeticTokenIssueStatus.ExpiredOrInvalidChallenge => JsonError(result.Message, StatusCodes.Status401Unauthorized, "invalid_challenge"),
            CosmeticTokenIssueStatus.NotFound or CosmeticTokenIssueStatus.DeviceNotBound or CosmeticTokenIssueStatus.AccountNotFound =>
                JsonError(result.Message, StatusCodes.Status404NotFound),
            _ => JsonError(result.Message, StatusCodes.Status400BadRequest)
        };

    // Authenticated JSON API CSRF guard: if browser fetch metadata (Origin / Sec-Fetch-Site) or a session cookie
    // is present, the request must pass RequestOriginGuard.Allows against Host:PublicBaseUrl.
    private static bool AllowsAuthenticatedJsonPost(HttpRequest request, BifrostHostOptions host)
    {
        bool hasBrowserContext =
            request.Headers.ContainsKey("Origin") ||
            request.Headers.ContainsKey("Sec-Fetch-Site") ||
            request.Cookies.Keys.Any(name => name.StartsWith(BifrostCookies.Session, StringComparison.Ordinal));

        return !hasBrowserContext || RequestOriginGuard.Allows(request, host);
    }

    private static async Task<(T? Body, IResult? Error)> ReadCappedJsonAsync<T>(
        HttpContext http,
        int maxBytes,
        CancellationToken ct)
    {
        if (http.Request.ContentLength > maxBytes)
        {
            return (default, JsonError("Request body is too large.", StatusCodes.Status413PayloadTooLarge));
        }

        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = maxBytes;
        }

        byte[] buffer = new byte[maxBytes + 1];
        int read = 0;
        try
        {
            int n;
            while (read < buffer.Length && (n = await http.Request.Body.ReadAsync(buffer.AsMemory(read), ct)) > 0)
            {
                read += n;
            }
        }
        catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (default, JsonError("Request body is too large.", StatusCodes.Status413PayloadTooLarge));
        }

        if (read > maxBytes)
        {
            return (default, JsonError("Request body is too large.", StatusCodes.Status413PayloadTooLarge));
        }

        if (read == 0)
        {
            return (default, JsonError("Request body is required.", StatusCodes.Status400BadRequest));
        }

        try
        {
            var body = JsonSerializer.Deserialize<T>(buffer.AsSpan(0, read), JsonOptions);
            return body is null
                ? (default, JsonError("Request body is malformed.", StatusCodes.Status400BadRequest))
                : (body, null);
        }
        catch (JsonException)
        {
            return (default, JsonError("Request body is malformed JSON.", StatusCodes.Status400BadRequest));
        }
    }

    private static IResult JsonError(string message, int statusCode, string? code = null) =>
        code is null
            ? Results.Json(new { error = message }, JsonOptions, statusCode: statusCode)
            : Results.Json(new { error = code, message }, JsonOptions, statusCode: statusCode);
}
