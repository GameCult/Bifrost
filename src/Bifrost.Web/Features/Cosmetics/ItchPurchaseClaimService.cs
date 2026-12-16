using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Cosmetics;

public enum ItchClaimStatus
{
    Claimed,
    NotConfigured,
    InvalidRequest,
    InvalidDownloadKey,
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
/// Verifies an Itch.io download key via the Itch server API and credits the corresponding CultCoin
/// once via <see cref="CultCoinLedgerService.CreditFromReceiptAsync"/>.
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

        var account = await db.UserAccounts
            .AsNoTracking()
            .Include(x => x.Membership)
            .SingleOrDefaultAsync(x => x.Id == userAccountId, ct);
        if (account is null)
        {
            return new ItchClaimResult(ItchClaimStatus.AccountNotFound, "Account not found.");
        }

        if (account.Membership?.Status == MembershipStatus.Suspended)
        {
            return new ItchClaimResult(ItchClaimStatus.AccountSuspended, "Suspended accounts cannot claim Itch purchases.");
        }

        string? apiKey = itch.ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new ItchClaimResult(ItchClaimStatus.NotConfigured, "Itch API key is not configured.");
        }

        string baseUrl = itch.ApiBaseUrl.Trim().TrimEnd('/');
        string requestUrl =
            $"{baseUrl}/api/1/{Uri.EscapeDataString(apiKey)}/games/{Uri.EscapeDataString(itch.GameId.Trim())}/download-keys?download_key={Uri.EscapeDataString(trimmedKey)}";

        string responseBody;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("Bifrost");

            using var response = await httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return new ItchClaimResult(
                    ItchClaimStatus.UpstreamError,
                    $"Itch API returned HTTP {(int)response.StatusCode}.");
            }

            responseBody = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            return new ItchClaimResult(ItchClaimStatus.UpstreamError, "Failed to contact Itch API.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(responseBody);
        }
        catch (JsonException)
        {
            return new ItchClaimResult(ItchClaimStatus.UpstreamError, "Itch API returned malformed JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ItchClaimResult(ItchClaimStatus.UpstreamError, "Itch API returned an unexpected payload.");
            }

            if (root.TryGetProperty("errors", out var errorsElement) &&
                errorsElement.ValueKind == JsonValueKind.Array &&
                errorsElement.GetArrayLength() > 0)
            {
                return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch rejected the download key.");
            }

            if (!root.TryGetProperty("download_key", out var keyObj) || keyObj.ValueKind != JsonValueKind.Object)
            {
                return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch download key not found.");
            }

            var purchaseObj = keyObj.TryGetProperty("purchase", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : keyObj;

            string? purchaseId =
                ReadIdentifier(purchaseObj, "purchase_id")
                ?? ReadIdentifier(keyObj, "purchase_id")
                ?? ReadIdentifier(purchaseObj, "id")
                ?? ReadIdentifier(keyObj, "id");

            if (string.IsNullOrWhiteSpace(purchaseId))
            {
                return new ItchClaimResult(ItchClaimStatus.InvalidDownloadKey, "Itch response is missing a purchase identifier.");
            }

            if (IsRefunded(keyObj) || IsRefunded(purchaseObj))
            {
                return new ItchClaimResult(ItchClaimStatus.PurchaseRefunded, "Refunded Itch purchases cannot be claimed.");
            }

            if (!TryExtractAmountAndCurrency(keyObj, purchaseObj, out long sourceAmountMinor, out string currency))
            {
                return new ItchClaimResult(ItchClaimStatus.NonPositiveAmount, "Itch purchase does not have a valid positive amount.");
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
                note: $"Itch download-key claim ({purchaseId})",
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

    private static bool TryExtractAmountAndCurrency(
        JsonElement keyObj,
        JsonElement purchaseObj,
        out long sourceAmountMinor,
        out string currency)
    {
        sourceAmountMinor = 0;
        currency = string.Empty;

        string? explicitCurrency =
            ReadString(purchaseObj, "currency")
            ?? ReadString(keyObj, "currency");

        // Prefer integer minor-unit `amount` when supplied.
        if (TryReadMinorUnits(purchaseObj, "amount", out sourceAmountMinor) ||
            TryReadMinorUnits(keyObj, "amount", out sourceAmountMinor))
        {
            currency = (explicitCurrency ?? string.Empty).Trim().ToUpperInvariant();
            return !string.IsNullOrEmpty(currency);
        }

        // Fall back to `price` (e.g. "€10.00", "$10.00", "10.00", or numeric major units).
        if (TryReadPriceElement(purchaseObj, "price", out sourceAmountMinor, out string? inferredCurrency) ||
            TryReadPriceElement(keyObj, "price", out sourceAmountMinor, out inferredCurrency))
        {
            currency = (!string.IsNullOrWhiteSpace(explicitCurrency) ? explicitCurrency : inferredCurrency ?? string.Empty)
                .Trim()
                .ToUpperInvariant();
            return !string.IsNullOrEmpty(currency);
        }

        return false;
    }

    private static string? ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryReadMinorUnits(JsonElement obj, string propertyName, out long minorUnits)
    {
        minorUnits = 0;
        if (!obj.TryGetProperty(propertyName, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out minorUnits))
        {
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            long.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minorUnits))
        {
            return true;
        }

        return false;
    }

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

            if (decimal.TryParse(raw, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal parsedMajor))
            {
                minorUnits = (long)Math.Round(parsedMajor * 100m, MidpointRounding.AwayFromZero);
                return true;
            }
        }

        return false;
    }
}
