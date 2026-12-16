using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Cosmetics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Patronage;

public sealed class StripeWebhookService(
    BifrostDbContext dbContext,
    PatronageService patronageService,
    CultCoinLedgerService cultCoinLedger,
    UserEstateService userEstateService,
    TimeProvider timeProvider,
    IOptions<StripeOptions> options,
    ILogger<StripeWebhookService> logger)
{
    public const long MaxSignatureAgeSeconds = 300L;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<StripeWebhookResult> ProcessAsync(
        string signatureHeader,
        string payload,
        CancellationToken cancellationToken)
    {
        var stripeOptions = options.Value;
        if (!stripeOptions.IsWebhookConfigured)
        {
            return StripeWebhookResult.NotConfigured("Stripe webhook processing is not configured.");
        }

        var signatureValidation = ValidateSignature(signatureHeader, payload, stripeOptions.WebhookSecret);
        if (signatureValidation == SignatureValidationResult.InvalidSignature)
        {
            return StripeWebhookResult.Unauthorized("Invalid Stripe webhook signature.");
        }

        if (signatureValidation == SignatureValidationResult.TimestampOutsideWindow)
        {
            return StripeWebhookResult.BadRequest("Stripe webhook signature timestamp is outside the 5-minute replay window.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return StripeWebhookResult.BadRequest("Stripe webhook payload is not valid JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return StripeWebhookResult.BadRequest("Stripe webhook payload must be a JSON object.");
            }

            string? eventId = ReadString(root, "id");
            if (string.IsNullOrWhiteSpace(eventId))
            {
                return StripeWebhookResult.BadRequest("Stripe webhook payload is missing an event id.");
            }

            string eventType = ReadString(root, "type") ?? string.Empty;
            long eventCreated = ReadInt64(root, "created") ?? 0L;

            if (!root.TryGetProperty("data", out var dataElement) ||
                dataElement.ValueKind != JsonValueKind.Object ||
                !dataElement.TryGetProperty("object", out var dataObject) ||
                dataObject.ValueKind != JsonValueKind.Object)
            {
                return StripeWebhookResult.BadRequest("Stripe webhook payload is missing data.object.");
            }

            if (string.Equals(eventType, "checkout.session.completed", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleCheckoutSessionCompletedAsync(
                    eventId,
                    eventCreated,
                    dataObject,
                    stripeOptions,
                    cancellationToken);
            }

            if (string.Equals(eventType, "charge.refunded", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleChargeRefundedAsync(dataObject, cancellationToken);
            }

            if (string.Equals(eventType, "charge.dispute.created", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(eventType, "charge.dispute.funds_withdrawn", StringComparison.OrdinalIgnoreCase))
            {
                return await HandleChargeDisputeAsync(dataObject, cancellationToken);
            }

            return StripeWebhookResult.Ignored($"Ignored Stripe event type '{eventType}'.");
        }
    }

    private async Task<StripeWebhookResult> HandleCheckoutSessionCompletedAsync(
        string eventId,
        long eventCreated,
        JsonElement sessionElement,
        StripeOptions stripeOptions,
        CancellationToken cancellationToken)
    {
        StripeCheckoutSession? session;
        try
        {
            session = sessionElement.Deserialize<StripeCheckoutSession>(JsonOptions);
        }
        catch (JsonException)
        {
            return StripeWebhookResult.BadRequest("Stripe checkout session payload is invalid.");
        }

        if (session is null)
        {
            return StripeWebhookResult.BadRequest("Stripe checkout session payload is missing.");
        }

        session.Metadata ??= [];

        if (session.Metadata.TryGetValue("purpose", out var purpose) &&
            string.Equals(purpose, StripeCheckoutService.CultCoinCheckoutPurpose, StringComparison.OrdinalIgnoreCase))
        {
            return await HandleCultCoinCheckoutCompletedAsync(session, cancellationToken);
        }

        if (!string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
        {
            return StripeWebhookResult.Ignored($"Ignored Stripe checkout session with payment status '{session.PaymentStatus}'.");
        }

        if (session.AmountTotal is null or <= 0)
        {
            return StripeWebhookResult.BadRequest("Stripe checkout session is missing a positive amount_total.");
        }

        var patronageAccount = await ResolvePatronageAccountAsync(session, stripeOptions, cancellationToken);

        if (patronageAccount?.Membership is null || patronageAccount.Membership.Status == MembershipStatus.Suspended)
        {
            return StripeWebhookResult.NotConfigured(
                "Stripe checkout session is not linked to an unsuspended Bifrost patron account.");
        }

        var projectId = await ResolveProjectIdAsync(session, cancellationToken);
        if (projectId.Status != StripeWebhookProjectStatus.Resolved)
        {
            return StripeWebhookResult.BadRequest(projectId.Message);
        }

        var amount = session.AmountTotal.Value / 100m;
        var currencyCode = string.IsNullOrWhiteSpace(session.Currency)
            ? "USD"
            : session.Currency.ToUpperInvariant();

        await patronageService.RecordSupportEventAsync(
            actorUserAccountId: null,
            patronageAccount.Id,
            PatronSupportEventKind.OneTimeDonation,
            amount,
            currencyCode,
            session.Id,
            ExternalPatronProvider.Stripe,
            eventId,
            session.Customer,
            string.Empty,
            DateTimeOffset.FromUnixTimeSeconds(eventCreated),
            isCurrentRecurringSupport: false,
            BuildNotes(session),
            cancellationToken,
            projectId.ProjectId);

        return StripeWebhookResult.Processed("Stripe patronage support event recorded.");
    }

    private async Task<StripeWebhookResult> HandleCultCoinCheckoutCompletedAsync(
        StripeCheckoutSession session,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(session.PaymentStatus, "paid", StringComparison.OrdinalIgnoreCase))
        {
            return StripeWebhookResult.BadRequest(
                $"CultCoin checkout session payment_status must be 'paid' (was '{session.PaymentStatus}').");
        }

        if (!string.Equals(session.Currency, "eur", StringComparison.OrdinalIgnoreCase))
        {
            return StripeWebhookResult.BadRequest(
                $"CultCoin checkout session must settle in EUR (was '{session.Currency}').");
        }

        if (session.AmountTotal is null or <= 0)
        {
            return StripeWebhookResult.BadRequest("CultCoin checkout session is missing a positive amount_total.");
        }

        if (string.IsNullOrWhiteSpace(session.PaymentIntent))
        {
            return StripeWebhookResult.BadRequest("CultCoin checkout session is missing payment_intent.");
        }

        if (!session.Metadata.TryGetValue("bifrost_user_account_id", out var userAccountIdText) ||
            !Guid.TryParse(userAccountIdText, out var userAccountId))
        {
            return StripeWebhookResult.BadRequest("CultCoin checkout session is missing a valid bifrost_user_account_id.");
        }

        long amountTotal = session.AmountTotal.Value;
        string paymentIntentId = session.PaymentIntent.Trim();
        string note = $"Stripe CultCoin checkout ({session.Id})";

        var credit = await cultCoinLedger.CreditFromReceiptAsync(
            provider: "stripe",
            externalPaymentId: paymentIntentId,
            userAccountId: userAccountId,
            sourceCurrency: "eur",
            sourceAmountMinor: amountTotal,
            grossCoins: amountTotal,
            checkoutSessionId: session.Id,
            note: note,
            ct: cancellationToken);

        if (credit.Status is CultCoinCreditStatus.AccountNotFound or CultCoinCreditStatus.AccountSuspended or CultCoinCreditStatus.InvalidRequest)
        {
            return StripeWebhookResult.BadRequest(credit.Message);
        }

        if (credit.Status == CultCoinCreditStatus.Credited)
        {
            if (session.Metadata.TryGetValue("auto_fulfill_skus", out var autoSkusText) &&
                !string.IsNullOrWhiteSpace(autoSkusText))
            {
                var skus = ParseValidAutoFulfillSkus(autoSkusText);
                if (skus.Length > 0)
                {
                    var purchase = await cultCoinLedger.PurchaseSkusAsync(userAccountId, skus, cancellationToken);
                    if (purchase.Status != CosmeticPurchaseStatus.Purchased)
                    {
                        logger.LogWarning(
                            "CultCoin Stripe checkout {SessionId} credited {Amount} CC for account {AccountId}, but auto-fulfill of [{Skus}] returned {Status}: {Message}. Coins remain in wallet.",
                            session.Id,
                            amountTotal,
                            userAccountId,
                            string.Join(",", skus),
                            purchase.Status,
                            purchase.Message);
                    }
                }
            }

            await userEstateService.RefreshUserEstateAsync(userAccountId, cancellationToken);
            return StripeWebhookResult.Processed("Stripe CultCoin checkout credited.");
        }

        if (credit.Receipt is not null)
        {
            await userEstateService.RefreshUserEstateAsync(credit.Receipt.UserAccountId, cancellationToken);
        }

        return StripeWebhookResult.Processed("Stripe CultCoin checkout already recorded.");
    }

    private async Task<StripeWebhookResult> HandleChargeRefundedAsync(
        JsonElement chargeElement,
        CancellationToken cancellationToken)
    {
        string? paymentIntentId = ReadString(chargeElement, "payment_intent");
        if (string.IsNullOrWhiteSpace(paymentIntentId))
        {
            return StripeWebhookResult.Ignored("Ignored Stripe charge.refunded event without payment_intent.");
        }

        long? amountRefunded = ReadInt64(chargeElement, "amount_refunded");
        if (amountRefunded is null or < 0)
        {
            return StripeWebhookResult.BadRequest("Stripe charge.refunded event is missing a valid amount_refunded.");
        }

        string normalizedPaymentIntentId = paymentIntentId.Trim();
        var receipt = await dbContext.ExternalPaymentReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Provider == "stripe" && x.ExternalPaymentId == normalizedPaymentIntentId,
                cancellationToken);
        if (receipt is null)
        {
            return StripeWebhookResult.Ignored(
                $"Ignored Stripe charge.refunded for non-CultCoin payment intent '{normalizedPaymentIntentId}'.");
        }

        string? currency = ReadString(chargeElement, "currency");
        if (!string.IsNullOrWhiteSpace(currency) &&
            !string.Equals(currency, "eur", StringComparison.OrdinalIgnoreCase))
        {
            return StripeWebhookResult.BadRequest($"CultCoin refund currency must be EUR (was '{currency}').");
        }

        var reversal = await cultCoinLedger.ProcessReversalAsync(
            provider: "stripe",
            externalPaymentId: normalizedPaymentIntentId,
            targetCumulativeRefundedCoins: amountRefunded.Value,
            disputeId: null,
            disputeStatus: null,
            revocationReason: "stripe_refund",
            ct: cancellationToken);

        await userEstateService.RefreshUserEstateAsync(receipt.UserAccountId, cancellationToken);

        return StripeWebhookResult.Processed(
            reversal.Status == CultCoinReversalStatus.Processed
                ? $"Stripe CultCoin refund processed ({reversal.DebitedCoins} CC reversed)."
                : "Stripe CultCoin refund already accounted for.");
    }

    private async Task<StripeWebhookResult> HandleChargeDisputeAsync(
        JsonElement disputeElement,
        CancellationToken cancellationToken)
    {
        string? disputeId = ReadString(disputeElement, "id");
        string? paymentIntentId = ReadString(disputeElement, "payment_intent");
        if (string.IsNullOrWhiteSpace(disputeId) || string.IsNullOrWhiteSpace(paymentIntentId))
        {
            return StripeWebhookResult.Ignored("Ignored Stripe dispute event without dispute id or payment_intent.");
        }

        long? disputeAmount = ReadInt64(disputeElement, "amount");
        if (disputeAmount is null or <= 0)
        {
            return StripeWebhookResult.BadRequest("Stripe dispute event is missing a positive amount.");
        }

        string normalizedDisputeId = disputeId.Trim();
        string normalizedPaymentIntentId = paymentIntentId.Trim();
        string? disputeStatus = ReadString(disputeElement, "status");

        var receipt = await dbContext.ExternalPaymentReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Provider == "stripe" && x.ExternalPaymentId == normalizedPaymentIntentId,
                cancellationToken);
        if (receipt is null)
        {
            return StripeWebhookResult.Ignored(
                $"Ignored Stripe dispute '{normalizedDisputeId}' for non-CultCoin payment intent '{normalizedPaymentIntentId}'.");
        }

        string? currency = ReadString(disputeElement, "currency");
        if (!string.IsNullOrWhiteSpace(currency) &&
            !string.Equals(currency, "eur", StringComparison.OrdinalIgnoreCase))
        {
            return StripeWebhookResult.BadRequest($"CultCoin dispute currency must be EUR (was '{currency}').");
        }

        // Idempotency across charge.dispute.created and charge.dispute.funds_withdrawn for the same dp_...:
        // if this dispute id was already applied, update DisputeStatus only and do not add disputeAmount again.
        long targetRefunded = string.Equals(receipt.DisputeId, normalizedDisputeId, StringComparison.Ordinal)
            ? receipt.RefundedCoins
            : Math.Min(receipt.GrossCoins, receipt.RefundedCoins + disputeAmount.Value);

        var reversal = await cultCoinLedger.ProcessReversalAsync(
            provider: "stripe",
            externalPaymentId: normalizedPaymentIntentId,
            targetCumulativeRefundedCoins: targetRefunded,
            disputeId: normalizedDisputeId,
            disputeStatus: disputeStatus,
            revocationReason: "stripe_dispute",
            ct: cancellationToken);

        await userEstateService.RefreshUserEstateAsync(receipt.UserAccountId, cancellationToken);

        return StripeWebhookResult.Processed(
            reversal.Status == CultCoinReversalStatus.Processed
                ? $"Stripe CultCoin dispute '{normalizedDisputeId}' processed ({reversal.DebitedCoins} CC reversed)."
                : $"Stripe CultCoin dispute '{normalizedDisputeId}' status synchronized.");
    }

    private static ushort[] ParseValidAutoFulfillSkus(string rawCsv)
    {
        var valid = new SortedSet<ushort>();
        foreach (string part in rawCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ushort.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out ushort skuId) &&
                CosmeticSkuCatalog.TryGetByShortId(skuId, out _))
            {
                valid.Add(skuId);
            }
        }

        return [.. valid];
    }

    private async Task<UserAccount?> ResolvePatronageAccountAsync(
        StripeCheckoutSession session,
        StripeOptions stripeOptions,
        CancellationToken cancellationToken)
    {
        if (session.Metadata.TryGetValue("bifrost_user_account_id", out var userAccountIdText) &&
            Guid.TryParse(userAccountIdText, out var userAccountId))
        {
            return await dbContext.UserAccounts
                .Include(x => x.Membership)
                .SingleOrDefaultAsync(x => x.Id == userAccountId, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(stripeOptions.GeneralPatronageGitHubLogin))
        {
            var normalizedLogin = stripeOptions.GeneralPatronageGitHubLogin.Trim().ToUpperInvariant();
            return await dbContext.UserAccounts
                .Include(x => x.Membership)
                .SingleOrDefaultAsync(x => x.NormalizedGitHubLogin == normalizedLogin, cancellationToken);
        }

        return null;
    }

    private async Task<StripeWebhookProjectResolution> ResolveProjectIdAsync(
        StripeCheckoutSession session,
        CancellationToken cancellationToken)
    {
        if (session.Metadata.TryGetValue("project_id", out var projectIdText) &&
            Guid.TryParse(projectIdText, out var projectId))
        {
            var project = await dbContext.Projects
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == projectId, cancellationToken);
            if (project is null || project.Status != ProjectStatus.Active)
            {
                return StripeWebhookProjectResolution.Invalid(
                    $"Stripe checkout session references inactive or unknown project id '{projectIdText}'.");
            }

            if (session.Metadata.TryGetValue("project", out var metadataProjectSlug) &&
                !string.IsNullOrWhiteSpace(metadataProjectSlug) &&
                !string.Equals(project.Slug, metadataProjectSlug.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return StripeWebhookProjectResolution.Invalid(
                    $"Stripe checkout session project slug '{metadataProjectSlug}' does not match project id '{projectIdText}'.");
            }

            return StripeWebhookProjectResolution.Resolved(projectId);
        }

        if (session.Metadata.TryGetValue("project", out var projectSlug) &&
            !string.IsNullOrWhiteSpace(projectSlug))
        {
            var normalizedSlug = projectSlug.Trim();
            var project = await dbContext.Projects
                .AsNoTracking()
                .Where(x => x.Slug == normalizedSlug)
                .OrderBy(x => x.CreatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);
            return project is not null && project.Status == ProjectStatus.Active
                ? StripeWebhookProjectResolution.Resolved(project.Id)
                : StripeWebhookProjectResolution.Invalid($"Stripe checkout session references inactive or unknown project '{normalizedSlug}'.");
        }

        return StripeWebhookProjectResolution.Resolved(null);
    }

    private static string BuildNotes(StripeCheckoutSession session)
    {
        session.Metadata.TryGetValue("project", out var project);
        session.Metadata.TryGetValue("item", out var item);
        session.Metadata.TryGetValue("tier", out var tier);
        session.Metadata.TryGetValue("source", out var source);
        if (!string.IsNullOrWhiteSpace(project) || !string.IsNullOrWhiteSpace(item))
        {
            return $"Verified Stripe checkout session for {source ?? "unknown source"} project {project ?? "unknown project"} item {item ?? "unknown item"}.";
        }

        return $"Verified Stripe checkout session for {source ?? "unknown source"} tier {tier ?? "unknown tier"}.";
    }

    private SignatureValidationResult ValidateSignature(string signatureHeader, string payload, string webhookSecret)
    {
        var pieces = signatureHeader
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(piece => piece.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0], parts => parts[1])
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        if (!pieces.TryGetValue("t", out var timestamps) ||
            !pieces.TryGetValue("v1", out var signatures) ||
            timestamps.Length == 0 ||
            !long.TryParse(timestamps[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long timestamp))
        {
            return SignatureValidationResult.InvalidSignature;
        }

        var signedPayload = $"{timestamps[0]}.{payload}";
        using var hasher = new HMACSHA256(Encoding.UTF8.GetBytes(webhookSecret));
        var expected = Convert.ToHexString(hasher.ComputeHash(Encoding.UTF8.GetBytes(signedPayload))).ToLowerInvariant();
        if (!signatures.Any(signature => FixedTimeEquals(signature, expected)))
        {
            return SignatureValidationResult.InvalidSignature;
        }

        long nowUnix = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (Math.Abs(nowUnix - timestamp) > MaxSignatureAgeSeconds)
        {
            return SignatureValidationResult.TimestampOutsideWindow;
        }

        return SignatureValidationResult.Valid;
    }

    private static bool FixedTimeEquals(string actual, string expected)
    {
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return actualBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    private static string? ReadString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static long? ReadInt64(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt64(out long value)
            ? value
            : null;

    private enum SignatureValidationResult
    {
        Valid,
        InvalidSignature,
        TimestampOutsideWindow
    }
}

public sealed record StripeWebhookResult(
    StripeWebhookStatus Status,
    string Message)
{
    public static StripeWebhookResult Processed(string message) => new(StripeWebhookStatus.Processed, message);

    public static StripeWebhookResult Ignored(string message) => new(StripeWebhookStatus.Ignored, message);

    public static StripeWebhookResult BadRequest(string message) => new(StripeWebhookStatus.BadRequest, message);

    public static StripeWebhookResult Unauthorized(string message) => new(StripeWebhookStatus.Unauthorized, message);

    public static StripeWebhookResult NotConfigured(string message) => new(StripeWebhookStatus.NotConfigured, message);
}

public enum StripeWebhookStatus
{
    Processed,
    Ignored,
    BadRequest,
    Unauthorized,
    NotConfigured
}

internal sealed record StripeWebhookProjectResolution(
    StripeWebhookProjectStatus Status,
    Guid? ProjectId,
    string Message)
{
    public static StripeWebhookProjectResolution Resolved(Guid? projectId) =>
        new(StripeWebhookProjectStatus.Resolved, projectId, "Project resolved.");

    public static StripeWebhookProjectResolution Invalid(string message) =>
        new(StripeWebhookProjectStatus.Invalid, null, message);
}

internal enum StripeWebhookProjectStatus
{
    Resolved,
    Invalid
}

public sealed class StripeCheckoutSession
{
    public string Id { get; set; } = string.Empty;

    public string Customer { get; set; } = string.Empty;

    public string Currency { get; set; } = "usd";

    [JsonPropertyName("amount_total")]
    public long? AmountTotal { get; set; }

    [JsonPropertyName("payment_status")]
    public string PaymentStatus { get; set; } = string.Empty;

    [JsonPropertyName("payment_intent")]
    public string? PaymentIntent { get; set; }

    public Dictionary<string, string> Metadata { get; set; } = [];
}
