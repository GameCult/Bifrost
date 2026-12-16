using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Cosmetics;

public enum ItchClaimStatus
{
    Claimed,
    NotConfigured,
    InvalidRequest,
    InvalidDownloadKey,
    UnlinkedDownloadKey,
    PurchaseRefunded,
    NonPositiveAmount,
    UnsupportedCurrency,
    AlreadyClaimed,
    AccountNotFound,
    AccountSuspended,
    UpstreamError
}

public sealed record ItchClaimResult(
    ItchClaimStatus Status,
    string Message,
    Guid? ReceiptId = null,
    string? PurchaseId = null,
    long CreditedCultCoin = 0,
    long BalanceCultCoin = 0,
    string? SourceCurrency = null,
    long SourceAmountMinor = 0);

/// <summary>
/// Verifies an Itch.io download key via the official Itch.io Server-Side API v2:
/// 1) <c>GET {ApiBaseUrl}/games/{gameId}/download_keys?download_key=...</c> (with <c>Authorization: Bearer {apiKey}</c>)
/// 2) <c>GET {ApiBaseUrl}/games/{gameId}/purchases?user_id={ownerId}</c> (with <c>Authorization: Bearer {apiKey}</c>)
/// Exact EUR receipts credit 1:1; USD receipts convert via <see cref="CosmeticIssuerOptions.UsdToEurConversionRate"/>.
/// </summary>
public sealed class ItchPurchaseClaimService(
    HttpClient httpClient,
    BifrostDbContext db,
    CultCoinLedgerService ledger,
    IOptions<ItchOptions> itchOptions,
    IOptions<CosmeticIssuerOptions> cosmeticOptions)
{
    public async Task<ItchClaimResult> ClaimDownloadKeyAsync(
        Guid userAccountId,
        string? downloadKey,
        CancellationToken ct)
    {
        var itch = itchOptions.Value;
        if (!itch.IsConfigured)
        {
            return new ItchClaimResult(ItchClaimStatus.NotConfigured, "Itch purchase claiming is not configured.");
        }

        if (string.IsNullOrWhiteSpace(downloadKey))
        {
            return new ItchClaimResult(ItchClaimStatus.InvalidRequest, "DownloadKey is required.");
        }

        string trimmedKey = downloadKey.Trim();
        if (trimmedKey.Length > 256 || trimmedKey.Any(char.IsWhiteSpace) || trimmedKey.Any(char.IsControl))
        {
            return new ItchClaimResult(ItchClaimStatus.InvalidRequest, "DownloadKey format is invalid.");
        }

        var (account, isSuspended) = await CosmeticPersistenceHelpers.LoadAccountAsync(db, userAccountId, ct);
        if (account is null)
        {
            return new ItchClaimResult(ItchClaimStatus.AccountNotFound, "Account not found.");
        }

        if (isSuspended)
        {
            return new ItchClaimResult(ItchClaimStatus.AccountSuspended, "Suspended accounts cannot claim Itch purchases.");
        }

        string? apiKey = itch.ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ItchClaimResult(ItchClaimStatus.NotConfigured, "Itch API key is not configured.");
        }

        string baseUrl = itch.ApiBaseUrl.Trim().TrimEnd('/');
        string gameIdText = itch.GameId.Trim();
        long? expectedGameId = long.TryParse(gameIdText, NumberStyles.None, CultureInfo.InvariantCulture, out long parsedGameId)
            ? parsedGameId
            : null;

        // Step 1: Resolve download_key -> owner.id (+ optional purchase_id)
        string downloadKeyUrl =
            $"{baseUrl}/games/{Uri.EscapeDataString(gameIdText)}/download_keys?download_key={Uri.EscapeDataString(trimmedKey)}";

        var (keyDoc, keyFetchError) = await FetchItchJsonAsync(downloadKeyUrl, apiKey, ct);
        if (keyFetchError is not null)
        {
            return keyFetchError;
        }

        long ownerId;
        string? linkedPurchaseId;
        using (keyDoc!)
        {
            var root = keyDoc.RootElement;
            if (ClassifyItchErrors(root) is { } errResult)
            {
                return errResult;
            }

            if (!root.TryGetProperty("download_key", out var keyObj) || keyObj.ValueKind != JsonValueKind.Object)
            {
                return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch download key not found.");
            }

            if (expectedGameId is { } configuredGameId &&
                TryReadInt64(keyObj, "game_id", out long keyGameId) &&
                keyGameId != configuredGameId)
            {
                return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch download key belongs to a different game.");
            }

            if (!keyObj.TryGetProperty("owner", out var ownerObj) ||
                ownerObj.ValueKind != JsonValueKind.Object ||
                !TryReadInt64(ownerObj, "id", out ownerId) ||
                ownerId <= 0)
            {
                return new ItchClaimResult(
                    ItchClaimStatus.UnlinkedDownloadKey,
                    "This Itch download key is not linked to an Itch user account.");
            }

            linkedPurchaseId = ReadIdentifier(keyObj, "purchase_id");
        }

        // Step 2: Fetch purchases for owner.id on this game
        string purchasesUrl =
            $"{baseUrl}/games/{Uri.EscapeDataString(gameIdText)}/purchases?user_id={ownerId.ToString(CultureInfo.InvariantCulture)}";

        var (purchasesDoc, purchasesFetchError) = await FetchItchJsonAsync(purchasesUrl, apiKey, ct);
        if (purchasesFetchError is not null)
        {
            return purchasesFetchError;
        }

        using (purchasesDoc!)
        {
            var root = purchasesDoc.RootElement;
            if (ClassifyItchErrors(root) is { } errResult)
            {
                return errResult;
            }

            if (!root.TryGetProperty("purchases", out var purchasesArr) ||
                purchasesArr.ValueKind != JsonValueKind.Array ||
                purchasesArr.GetArrayLength() == 0)
            {
                return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "No Itch purchase found for this download key.");
            }

            var (selectedPurchase, selectionError) = SelectPurchase(purchasesArr, linkedPurchaseId, expectedGameId);
            if (selectionError is not null)
            {
                return selectionError;
            }

            var purchaseObj = selectedPurchase!.Value;
            string? purchaseId = ReadIdentifier(purchaseObj, "id");
            if (string.IsNullOrWhiteSpace(purchaseId))
            {
                return new ItchClaimResult(ItchClaimStatus.UpstreamError, "Itch purchase record is missing an id.");
            }

            if (!TryExtractPriceAndCurrency(purchaseObj, out long sourceAmountMinor, out string currency))
            {
                return new ItchClaimResult(ItchClaimStatus.NonPositiveAmount, "Itch purchase does not have a valid positive price.");
            }

            if (sourceAmountMinor <= 0)
            {
                return new ItchClaimResult(ItchClaimStatus.NonPositiveAmount, "Itch purchase amount must be positive.");
            }

            long grossCoins;
            switch (currency)
            {
                case "EUR":
                    grossCoins = sourceAmountMinor;
                    break;
                case "USD":
                    grossCoins = (long)Math.Round(
                        sourceAmountMinor * cosmeticOptions.Value.UsdToEurConversionRate,
                        MidpointRounding.AwayFromZero);
                    break;
                default:
                    return new ItchClaimResult(
                        ItchClaimStatus.UnsupportedCurrency,
                        $"Unsupported Itch purchase currency '{currency}'.");
            }

            if (grossCoins <= 0)
            {
                return new ItchClaimResult(ItchClaimStatus.NonPositiveAmount, "Converted CultCoin amount must be positive.");
            }

            var credit = await ledger.CreditFromReceiptAsync(
                provider: "itch",
                externalPaymentId: purchaseId,
                userAccountId: userAccountId,
                sourceCurrency: currency,
                sourceAmountMinor: sourceAmountMinor,
                grossCoins: grossCoins,
                checkoutSessionId: null,
                note: $"Itch download-key claim (purchase {purchaseId})",
                ct: ct);

            return credit.Status switch
            {
                CultCoinCreditStatus.Credited => new ItchClaimResult(
                    ItchClaimStatus.Claimed,
                    $"Claimed {grossCoins} CultCoin from Itch purchase {purchaseId}.",
                    credit.Receipt!.Id,
                    purchaseId,
                    grossCoins,
                    credit.BalanceCoins,
                    currency,
                    sourceAmountMinor),
                CultCoinCreditStatus.AlreadyRecorded => new ItchClaimResult(
                    ItchClaimStatus.AlreadyClaimed,
                    "This Itch purchase has already been claimed.",
                    credit.Receipt?.Id,
                    purchaseId),
                CultCoinCreditStatus.AccountSuspended => new ItchClaimResult(
                    ItchClaimStatus.AccountSuspended,
                    credit.Message),
                CultCoinCreditStatus.AccountNotFound => new ItchClaimResult(
                    ItchClaimStatus.AccountNotFound,
                    credit.Message),
                _ => new ItchClaimResult(ItchClaimStatus.InvalidRequest, credit.Message)
            };
        }
    }

    private async Task<(JsonDocument? Doc, ItchClaimResult? Error)> FetchItchJsonAsync(
        string requestUrl,
        string apiKey,
        CancellationToken ct)
    {
        HttpStatusCode statusCode;
        string responseBody;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("Bifrost");

            using var response = await httpClient.SendAsync(request, ct);
            statusCode = response.StatusCode;
            responseBody = await response.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException)
        {
            return (null, new ItchClaimResult(ItchClaimStatus.UpstreamError, "Failed to contact Itch API."));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, new ItchClaimResult(ItchClaimStatus.UpstreamError, "Timed out contacting Itch API."));
        }

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)statusCode >= 500)
        {
            return (null, new ItchClaimResult(ItchClaimStatus.UpstreamError, $"Itch API returned HTTP {(int)statusCode}."));
        }

        if (statusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            // Distinguish server auth error payloads returned with 400 from invalid download key errors.
            if (TryParseJson(responseBody) is { } errDoc)
            {
                using (errDoc)
                {
                    if (ClassifyItchErrors(errDoc.RootElement) is { } classified)
                    {
                        return (null, classified);
                    }
                }
            }

            return (null, new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch download key was not found."));
        }

        if ((int)statusCode < 200 || (int)statusCode >= 300)
        {
            return (null, new ItchClaimResult(ItchClaimStatus.UpstreamError, $"Itch API returned HTTP {(int)statusCode}."));
        }

        var doc = TryParseJson(responseBody);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            doc?.Dispose();
            return (null, new ItchClaimResult(ItchClaimStatus.UpstreamError, "Itch API returned malformed JSON."));
        }

        return (doc, null);
    }

    private static JsonDocument? TryParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ItchClaimResult? ClassifyItchErrors(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("errors", out var errorsElement) ||
            errorsElement.ValueKind != JsonValueKind.Array ||
            errorsElement.GetArrayLength() == 0)
        {
            return null;
        }

        foreach (var item in errorsElement.EnumerateArray())
        {
            string? text = item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText();
            if (!string.IsNullOrWhiteSpace(text) &&
                (text.Contains("invalid key", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("invalid api key", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)))
            {
                return new ItchClaimResult(ItchClaimStatus.UpstreamError, "Itch API authentication failed.");
            }
        }

        return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch rejected the download key.");
    }

    private static (JsonElement? Purchase, ItchClaimResult? Error) SelectPurchase(
        JsonElement purchasesArr,
        string? linkedPurchaseId,
        long? expectedGameId)
    {
        if (!string.IsNullOrWhiteSpace(linkedPurchaseId))
        {
            foreach (var item in purchasesArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!string.Equals(ReadIdentifier(item, "id"), linkedPurchaseId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (expectedGameId is { } configuredGameId &&
                    TryReadInt64(item, "game_id", out long purchaseGameId) &&
                    purchaseGameId != configuredGameId)
                {
                    return (null, new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Linked Itch purchase belongs to a different game."));
                }

                if (IsRefunded(item))
                {
                    return (null, new ItchClaimResult(ItchClaimStatus.PurchaseRefunded, "Refunded Itch purchases cannot be claimed."));
                }

                if (!IsCompletedStatus(item))
                {
                    return (null, new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Linked Itch purchase is not complete."));
                }

                return (item, null);
            }

            return (null, new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Linked Itch purchase was not found."));
        }

        JsonElement? bestCompleted = null;
        long bestId = long.MinValue;
        bool sawAnyForGame = false;
        bool sawRefundedForGame = false;

        foreach (var item in purchasesArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (expectedGameId is { } configuredGameId &&
                TryReadInt64(item, "game_id", out long purchaseGameId) &&
                purchaseGameId != configuredGameId)
            {
                continue;
            }

            sawAnyForGame = true;
            if (IsRefunded(item))
            {
                sawRefundedForGame = true;
                continue;
            }

            if (!IsCompletedStatus(item))
            {
                continue;
            }

            long numericId = TryReadInt64(item, "id", out long parsed) ? parsed : 0;
            if (bestCompleted is null || numericId > bestId)
            {
                bestCompleted = item;
                bestId = numericId;
            }
        }

        if (bestCompleted is not null)
        {
            return (bestCompleted, null);
        }

        if (sawAnyForGame && sawRefundedForGame)
        {
            return (null, new ItchClaimResult(ItchClaimStatus.PurchaseRefunded, "Refunded Itch purchases cannot be claimed."));
        }

        return (null, new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "No completed Itch purchase found for this game."));
    }

    private static bool IsRefunded(JsonElement obj)
    {
        if (obj.TryGetProperty("refunded", out var refundedProp))
        {
            if (refundedProp.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (refundedProp.ValueKind == JsonValueKind.String &&
                bool.TryParse(refundedProp.GetString(), out bool parsed) &&
                parsed)
            {
                return true;
            }
        }

        if (obj.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
        {
            string? status = statusProp.GetString()?.Trim();
            if (string.Equals(status, "refunded", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "revoked", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCompletedStatus(JsonElement obj)
    {
        if (!obj.TryGetProperty("status", out var statusProp) ||
            statusProp.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (statusProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string status = (statusProp.GetString() ?? string.Empty).Trim();
        return status.Length == 0 ||
            string.Equals(status, "complete", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractPriceAndCurrency(
        JsonElement purchaseObj,
        out long sourceAmountMinor,
        out string currency)
    {
        sourceAmountMinor = 0;
        currency = string.Empty;

        string? explicitCurrency = ReadString(purchaseObj, "currency");

        if (!TryReadPriceElement(purchaseObj, "price", out sourceAmountMinor, out string? inferredCurrency))
        {
            return false;
        }

        currency = (!string.IsNullOrWhiteSpace(explicitCurrency) ? explicitCurrency : inferredCurrency ?? string.Empty)
            .Trim()
            .ToUpperInvariant();
        return !string.IsNullOrEmpty(currency);
    }

    private static string? ReadIdentifier(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static bool TryReadInt64(JsonElement obj, string propertyName, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
        {
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }

    private static string? ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryReadPriceElement(
        JsonElement obj,
        string propertyName,
        out long minorUnits,
        out string? inferredCurrency)
    {
        minorUnits = 0;
        inferredCurrency = null;

        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out decimal numericMajor))
        {
            minorUnits = (long)Math.Round(numericMajor * 100m, MidpointRounding.AwayFromZero);
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            string raw = (prop.GetString() ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                return false;
            }

            if (raw.StartsWith("€", StringComparison.Ordinal))
            {
                inferredCurrency = "EUR";
                raw = raw[1..].Trim();
            }
            else if (raw.StartsWith("$", StringComparison.Ordinal))
            {
                inferredCurrency = "USD";
                raw = raw[1..].Trim();
            }
            else if (raw.StartsWith("EUR", StringComparison.OrdinalIgnoreCase))
            {
                inferredCurrency = "EUR";
                raw = raw[3..].Trim();
            }
            else if (raw.StartsWith("USD", StringComparison.OrdinalIgnoreCase))
            {
                inferredCurrency = "USD";
                raw = raw[3..].Trim();
            }

            const NumberStyles style = NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands | NumberStyles.AllowLeadingSign;
            if (decimal.TryParse(raw, style, CultureInfo.InvariantCulture, out decimal parsedMajor))
            {
                minorUnits = (long)Math.Round(parsedMajor * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
        }

        return false;
    }
}
