using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Cosmetics;
using Bifrost.Web.Features.Invites;
using Bifrost.Web.Features.Membership;
using Bifrost.Web.Features.Patronage;
using Bifrost.Web.Features.Shared;
using Bifrost.Web.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Tests;

public sealed partial class Cut28cStripeUiAndUserEstateTests
{
    private const string WebhookSecret = "whsec_test_webhook_secret";

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex AntiforgeryTokenRegex();

    [GeneratedRegex("<textarea id=\"minted-token-base64\"[^>]*>([^<]+)</textarea>", RegexOptions.CultureInvariant)]
    private static partial Regex MintedTokenRegex();

    // -------------------------------------------------------------------------
    // 1. Exact-shortfall Stripe EUR Checkout + Webhook auto-fulfill + no fallback
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Exact_shortfall_stripe_eur_checkout_and_webhook_leaves_zero_cc_and_never_creates_patronage_event()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var stripeRecorder = new RecordingStripeHandler();
        var (issuerSeed, _) = CosmeticTokenTestCodec.GenerateKeyPair();
        using var factory = new Cut28cWebFactory(
            clock: clock,
            stripeHandler: stripeRecorder,
            issuerKeyId: "k28c",
            issuerSeedBase64: Convert.ToBase64String(issuerSeed));

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "shortfall-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            var seedCredit = await ledger.CreditFromReceiptAsync(
                "stripe", "pi_seed_70", userId, "EUR", 70, 70, "cs_seed", "seed", CancellationToken.None);
            Assert.Equal(CultCoinCreditStatus.Credited, seedCredit.Status);
        }

        // User has 70 CC and wants SKU 101 (200 CC / €2.00) -> exact shortfall is 130 CC (€1.30).
        using var authedClient = CreateCookieClient(factory, "shortfall-pilot");
        using var getShop = await authedClient.GetAsync("/Cosmetics");
        Assert.Equal(HttpStatusCode.OK, getShop.StatusCode);
        Assert.Contains("no-store", getShop.Headers.CacheControl?.ToString());
        string shopHtml = await getShop.Content.ReadAsStringAsync();
        Assert.Contains("Buy exact shortfall: €1.30", WebUtility.HtmlDecode(shopHtml));
        string afToken = ExtractAntiforgeryToken(shopHtml);

        using var buyResp = await authedClient.PostAsync(
            "/Cosmetics?handler=BuyShortfall",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = afToken,
                ["skuShortId"] = "101"
            }));

        Assert.Equal(HttpStatusCode.Redirect, buyResp.StatusCode);
        Assert.Equal("https://checkout.stripe.com/c/pay/cs_recorded_1", buyResp.Headers.Location?.ToString());

        var captured = Assert.Single(stripeRecorder.CapturedForms);
        Assert.Equal("payment", captured["mode"]);
        Assert.Equal("eur", captured["line_items[0][price_data][currency]"]);
        Assert.Equal("130", captured["line_items[0][price_data][unit_amount]"]);
        Assert.Equal("https://localhost/Cosmetics?checkout=success", captured["success_url"]);
        Assert.Equal("https://localhost/Cosmetics?checkout=cancelled", captured["cancel_url"]);
        Assert.Equal("cultcoin_checkout", captured["metadata[purpose]"]);
        Assert.Equal(userId.ToString("D"), captured["metadata[bifrost_user_account_id]"]);
        Assert.Equal("101", captured["metadata[auto_fulfill_skus]"]);
        Assert.Equal("cultcoin_checkout", captured["payment_intent_data[metadata][purpose]"]);
        Assert.Equal(userId.ToString("D"), captured["payment_intent_data[metadata][bifrost_user_account_id]"]);

        // Now deliver the Stripe checkout.session.completed webhook -> credits 130 CC and auto-unlocks SKU 101 -> 0 CC leftover!
        using var anonClient = CreateCookieClient(factory, anonymous: true);
        string webhookPayload = BuildCheckoutCompletedPayload(
            sessionId: "cs_recorded_1",
            paymentIntentId: "pi_shortfall_130",
            currency: "eur",
            amountTotal: 130,
            paymentStatus: "paid",
            metadata: new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D"),
                ["auto_fulfill_skus"] = "101"
            },
            createdUnix: clock.GetUtcNow().ToUnixTimeSeconds());

        using var webhookResp = await SendStripeWebhookAsync(anonClient, webhookPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.Accepted, webhookResp.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var wallet = await db.CultCoinWallets.SingleAsync(x => x.UserAccountId == userId);
            Assert.Equal(0L, wallet.BalanceCoins);

            var unlock = await db.CosmeticUnlocks.SingleAsync(x => x.UserAccountId == userId && x.RevokedAtUtc == null);
            Assert.Equal(101, unlock.SkuShortId);

            Assert.Empty(await db.PatronSupportEvents.ToListAsync());
            Assert.Empty(await db.PointTransactions.ToListAsync());
        }

        // Negative: cultcoin_checkout missing bifrost_user_account_id must return 400 and NEVER fall back to test-admin!
        string missingAccountPayload = BuildCheckoutCompletedPayload(
            sessionId: "cs_bad_no_user",
            paymentIntentId: "pi_bad_no_user",
            currency: "eur",
            amountTotal: 500,
            paymentStatus: "paid",
            metadata: new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout"
            },
            createdUnix: clock.GetUtcNow().ToUnixTimeSeconds());

        using var badResp = await SendStripeWebhookAsync(anonClient, missingAccountPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);

        // Negative: non-EUR currency for cultcoin_checkout must be rejected with 400.
        string usdPayload = BuildCheckoutCompletedPayload(
            sessionId: "cs_bad_usd",
            paymentIntentId: "pi_bad_usd",
            currency: "usd",
            amountTotal: 500,
            paymentStatus: "paid",
            metadata: new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D")
            },
            createdUnix: clock.GetUtcNow().ToUnixTimeSeconds());

        using var usdResp = await SendStripeWebhookAsync(anonClient, usdPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.BadRequest, usdResp.StatusCode);

        // Resilient auto-fulfill: if SKU 101 is ALREADY owned, webhook still succeeds (202) and leaves coins safely in wallet!
        string alreadyOwnedAutoFulfill = BuildCheckoutCompletedPayload(
            sessionId: "cs_already_owned",
            paymentIntentId: "pi_already_owned",
            currency: "eur",
            amountTotal: 200,
            paymentStatus: "paid",
            metadata: new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D"),
                ["auto_fulfill_skus"] = "101"
            },
            createdUnix: clock.GetUtcNow().ToUnixTimeSeconds());

        using var alreadyOwnedResp = await SendStripeWebhookAsync(anonClient, alreadyOwnedAutoFulfill, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.Accepted, alreadyOwnedResp.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var wallet = await db.CultCoinWallets.SingleAsync(x => x.UserAccountId == userId);
            Assert.Equal(200L, wallet.BalanceCoins);
            Assert.DoesNotContain(db.ExternalPaymentReceipts, x => x.ExternalPaymentId is "pi_bad_no_user" or "pi_bad_usd");
        }
    }

    [Fact]
    public async Task Shortfall_below_stripe_minimum_charges_eur050_minimum_and_leaves_minimal_remainder()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var stripeRecorder = new RecordingStripeHandler();
        using var factory = new Cut28cWebFactory(clock: clock, stripeHandler: stripeRecorder);

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "tiny-shortfall-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            await ledger.CreditFromReceiptAsync("stripe", "pi_seed_170", userId, "EUR", 170, 170, "cs_s", "seed", CancellationToken.None);
        }

        // User has 170 CC and wants SKU 101 (200 CC) -> shortfall is 30 CC (< 50 CC Stripe minimum).
        using var client = CreateCookieClient(factory, "tiny-shortfall-pilot");
        using var getShop = await client.GetAsync("/Cosmetics");
        Assert.Equal(HttpStatusCode.OK, getShop.StatusCode);
        string html = await getShop.Content.ReadAsStringAsync();
        Assert.Contains("Pay €0.50 minimum", WebUtility.HtmlDecode(html));
        string af = ExtractAntiforgeryToken(html);

        using var buyResp = await client.PostAsync(
            "/Cosmetics?handler=BuyShortfall",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = af,
                ["skuShortId"] = "101"
            }));
        Assert.Equal(HttpStatusCode.Redirect, buyResp.StatusCode);

        var captured = Assert.Single(stripeRecorder.CapturedForms);
        Assert.Equal("eur", captured["line_items[0][price_data][currency]"]);
        Assert.Equal("50", captured["line_items[0][price_data][unit_amount]"]);
        Assert.Equal("101", captured["metadata[auto_fulfill_skus]"]);

        using var anonClient = CreateCookieClient(factory, anonymous: true);
        string webhookPayload = BuildCheckoutCompletedPayload(
            "cs_min_50", "pi_min_50", "eur", 50, "paid",
            new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D"),
                ["auto_fulfill_skus"] = "101"
            },
            clock.GetUtcNow().ToUnixTimeSeconds());
        using var whResp = await SendStripeWebhookAsync(anonClient, webhookPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.Accepted, whResp.StatusCode);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var wallet = await verifyDb.CultCoinWallets.SingleAsync(x => x.UserAccountId == userId);
        Assert.Equal(20L, wallet.BalanceCoins);
        Assert.Single(verifyDb.CosmeticUnlocks, x => x.UserAccountId == userId && x.SkuShortId == 101 && x.RevokedAtUtc == null);
    }

    // -------------------------------------------------------------------------
    // 2. Stripe webhook t= replay window (±300s)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Stripe_webhook_rejects_stale_and_future_timestamps_outside_300s_window()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        using var factory = new Cut28cWebFactory(clock: clock);

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "replay-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        using var client = CreateCookieClient(factory, anonymous: true);
        long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();
        string payload = BuildCheckoutCompletedPayload(
            sessionId: "cs_replay_test",
            paymentIntentId: "pi_replay_test",
            currency: "eur",
            amountTotal: 100,
            paymentStatus: "paid",
            metadata: new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D")
            },
            createdUnix: nowUnix);

        // Stale by 301s -> 400 Bad Request
        using var staleResp = await SendStripeWebhookAsync(client, payload, nowUnix - 301);
        Assert.Equal(HttpStatusCode.BadRequest, staleResp.StatusCode);

        // Future by 301s -> 400 Bad Request
        using var futureResp = await SendStripeWebhookAsync(client, payload, nowUnix + 301);
        Assert.Equal(HttpStatusCode.BadRequest, futureResp.StatusCode);

        // Invalid signature -> 401 Unauthorized
        using var badSigReq = new HttpRequestMessage(HttpMethod.Post, "/patronage/stripe/webhook")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        badSigReq.Headers.Add("Stripe-Signature", $"t={nowUnix},v1=deadbeef");
        using var badSigResp = await client.SendAsync(badSigReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badSigResp.StatusCode);

        // Valid current timestamp (at exact boundary -300s) -> 202 Accepted
        using var okResp = await SendStripeWebhookAsync(client, payload, nowUnix - 300);
        Assert.Equal(HttpStatusCode.Accepted, okResp.StatusCode);
    }

    // -------------------------------------------------------------------------
    // 3. Stripe charge.refunded (partial & full) -> clawback -> PoP token refresh
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Stripe_charge_refunded_claws_back_newest_first_and_strips_pop_refreshed_token()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (deviceSeed, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string devicePubB64 = Convert.ToBase64String(devicePub);
        var trustedKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k28c"] = issuerPub };

        using var factory = new Cut28cWebFactory(
            clock: clock,
            issuerKeyId: "k28c",
            issuerSeedBase64: Convert.ToBase64String(issuerSeed));

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "refund-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        using var client = CreateCookieClient(factory, anonymous: true);

        // Credit €5.00 (500 CC) via Stripe webhook
        string checkoutPayload = BuildCheckoutCompletedPayload(
            sessionId: "cs_refund_500",
            paymentIntentId: "pi_refund_500",
            currency: "eur",
            amountTotal: 500,
            paymentStatus: "paid",
            metadata: new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D")
            },
            createdUnix: clock.GetUtcNow().ToUnixTimeSeconds());
        using var creditResp = await SendStripeWebhookAsync(client, checkoutPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.Accepted, creditResp.StatusCode);

        // Purchase 3 SKUs in chronological order: 301 (100 CC), 101 (200 CC), 102 (200 CC) -> 0 CC remaining.
        using (var scope = factory.Services.CreateScope())
        {
            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            var tokens = scope.ServiceProvider.GetRequiredService<CosmeticTokenService>();

            Assert.Equal(CosmeticPurchaseStatus.Purchased, (await ledger.PurchaseSkusAsync(userId, [301], CancellationToken.None)).Status);
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(CosmeticPurchaseStatus.Purchased, (await ledger.PurchaseSkusAsync(userId, [101], CancellationToken.None)).Status);
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(CosmeticPurchaseStatus.Purchased, (await ledger.PurchaseSkusAsync(userId, [102], CancellationToken.None)).Status);

            var bound = await tokens.BindDeviceAndMintDirectAsync(userId, devicePubB64, "Rig", CancellationToken.None);
            Assert.Equal(CosmeticTokenIssueStatus.Issued, bound.Status);
        }

        // Verify PoP refresh initially grants [101, 102, 301]
        var initialToken = await RefreshAndVerifyTokenAsync(client, deviceSeed, devicePub, trustedKeys);
        Assert.Equal([101, 102, 301], initialToken.GrantedSkuIds);

        // Partial refund of €1.50 (150 CC) -> claws back newest SKU 102 (200 CC), leaving 50 CC balance and [101, 301].
        string partialRefundPayload = BuildChargeRefundedPayload("pi_refund_500", amountRefunded: 150, currency: "eur", clock.GetUtcNow().ToUnixTimeSeconds());
        using var partialResp = await SendStripeWebhookAsync(client, partialRefundPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.Accepted, partialResp.StatusCode);

        var afterPartial = await RefreshAndVerifyTokenAsync(client, deviceSeed, devicePub, trustedKeys);
        Assert.Equal([101, 301], afterPartial.GrantedSkuIds);

        // Full refund (€5.00 = 500 CC cumulative) -> claws back remaining 101 and 301 -> [] granted!
        string fullRefundPayload = BuildChargeRefundedPayload("pi_refund_500", amountRefunded: 500, currency: "eur", clock.GetUtcNow().ToUnixTimeSeconds());
        using var fullResp = await SendStripeWebhookAsync(client, fullRefundPayload, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.Accepted, fullResp.StatusCode);

        var afterFull = await RefreshAndVerifyTokenAsync(client, deviceSeed, devicePub, trustedKeys);
        Assert.Empty(afterFull.GrantedSkuIds);

        // Non-CultCoin refund is ignored cleanly (200 OK)
        string unknownRefund = BuildChargeRefundedPayload("pi_non_cultcoin_999", amountRefunded: 1000, currency: "usd", clock.GetUtcNow().ToUnixTimeSeconds());
        using var unknownResp = await SendStripeWebhookAsync(client, unknownRefund, clock.GetUtcNow().ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.OK, unknownResp.StatusCode);
    }

    // -------------------------------------------------------------------------
    // 4. Stripe charge.dispute.created + charge.dispute.funds_withdrawn idempotency
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Stripe_dispute_created_and_funds_withdrawn_for_same_dispute_id_are_idempotent_no_double_clawback()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        using var factory = new Cut28cWebFactory(clock: clock);

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "dispute-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            await ledger.CreditFromReceiptAsync("stripe", "pi_disp_600", userId, "EUR", 600, 600, "cs_disp", "checkout", CancellationToken.None);
            await ledger.PurchaseSkusAsync(userId, [101], CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(5));
            await ledger.PurchaseSkusAsync(userId, [102], CancellationToken.None);
            clock.Advance(TimeSpan.FromSeconds(5));
            await ledger.PurchaseSkusAsync(userId, [103], CancellationToken.None);
        }

        using var client = CreateCookieClient(factory, anonymous: true);
        long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();

        string createdPayload = BuildDisputePayload(
            eventType: "charge.dispute.created",
            disputeId: "dp_same_001",
            paymentIntentId: "pi_disp_600",
            amount: 200,
            status: "needs_response",
            currency: "eur",
            createdUnix: nowUnix);

        using var createdResp = await SendStripeWebhookAsync(client, createdPayload, nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, createdResp.StatusCode);

        string withdrawnPayload = BuildDisputePayload(
            eventType: "charge.dispute.funds_withdrawn",
            disputeId: "dp_same_001",
            paymentIntentId: "pi_disp_600",
            amount: 200,
            status: "under_review",
            currency: "eur",
            createdUnix: nowUnix);

        using var withdrawnResp = await SendStripeWebhookAsync(client, withdrawnPayload, nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, withdrawnResp.StatusCode);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var receipt = await verifyDb.ExternalPaymentReceipts.SingleAsync(x => x.ExternalPaymentId == "pi_disp_600");
        Assert.Equal(200L, receipt.RefundedCoins);
        Assert.Equal("dp_same_001", receipt.DisputeId);
        Assert.Equal("under_review", receipt.DisputeStatus);

        var liveSkus = await verifyDb.CosmeticUnlocks
            .Where(x => x.UserAccountId == userId && x.RevokedAtUtc == null)
            .OrderBy(x => x.SkuShortId)
            .Select(x => x.SkuShortId)
            .ToArrayAsync();
        Assert.Equal([101, 102], liveSkus);
    }

    [Fact]
    public async Task Stripe_multiple_distinct_disputes_and_replayed_funds_withdrawn_never_over_reverse()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        using var factory = new Cut28cWebFactory(clock: clock);

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "multi-dispute-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            await ledger.CreditFromReceiptAsync(
                "stripe", "pi_multi_disp_1000", userId, "EUR", 1000, 1000, "cs_md", "checkout", CancellationToken.None);
        }

        using var client = CreateCookieClient(factory, anonymous: true);
        long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();

        using var dispA = await SendStripeWebhookAsync(
            client,
            BuildDisputePayload("charge.dispute.created", "dp_a", "pi_multi_disp_1000", 400, "needs_response", "eur", nowUnix),
            nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, dispA.StatusCode);

        using var dispB = await SendStripeWebhookAsync(
            client,
            BuildDisputePayload("charge.dispute.created", "dp_b", "pi_multi_disp_1000", 400, "needs_response", "eur", nowUnix),
            nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, dispB.StatusCode);

        using var dispAWithdrawn = await SendStripeWebhookAsync(
            client,
            BuildDisputePayload("charge.dispute.funds_withdrawn", "dp_a", "pi_multi_disp_1000", 400, "under_review", "eur", nowUnix),
            nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, dispAWithdrawn.StatusCode);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var receipt = await verifyDb.ExternalPaymentReceipts.SingleAsync(x => x.ExternalPaymentId == "pi_multi_disp_1000");
        Assert.Equal(0L, receipt.DirectRefundedCoins);
        Assert.Equal(800L, receipt.RefundedCoins);

        var wallet = await verifyDb.CultCoinWallets.SingleAsync(x => x.UserAccountId == userId);
        Assert.Equal(200L, wallet.BalanceCoins);

        var disputes = await verifyDb.ExternalPaymentDisputes
            .Where(x => x.ExternalPaymentReceiptId == receipt.Id)
            .OrderBy(x => x.DisputeId)
            .ToListAsync();
        Assert.Equal(2, disputes.Count);
        Assert.Equal("dp_a", disputes[0].DisputeId);
        Assert.Equal(400L, disputes[0].AmountCoins);
        Assert.Equal("under_review", disputes[0].Status);
        Assert.Equal("dp_b", disputes[1].DisputeId);
        Assert.Equal(400L, disputes[1].AmountCoins);
        Assert.Equal("needs_response", disputes[1].Status);
    }

    [Fact]
    public async Task Stripe_mixed_direct_refunds_and_disputes_accumulate_independently_in_both_orders()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        using var factory = new Cut28cWebFactory(clock: clock);

        Guid userAId;
        Guid userBId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var userA = SeedNativeUser(db, "mix-order-a", MembershipStatus.Authenticated, clock.GetUtcNow());
            var userB = SeedNativeUser(db, "mix-order-b", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userAId = userA.Id;
            userBId = userB.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            await ledger.CreditFromReceiptAsync("stripe", "pi_mix_a", userAId, "EUR", 1000, 1000, "cs_a", "checkout", CancellationToken.None);
            await ledger.CreditFromReceiptAsync("stripe", "pi_mix_b", userBId, "EUR", 1000, 1000, "cs_b", "checkout", CancellationToken.None);
        }

        using var client = CreateCookieClient(factory, anonymous: true);
        long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();

        // Sequence A: refund 300 -> dp_c 400 -> refund cumulative 500 => RefundedCoins == 900
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(client, BuildChargeRefundedPayload("pi_mix_a", 300, "eur", nowUnix), nowUnix)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(client, BuildDisputePayload("charge.dispute.created", "dp_c", "pi_mix_a", 400, "needs_response", "eur", nowUnix), nowUnix)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(client, BuildChargeRefundedPayload("pi_mix_a", 500, "eur", nowUnix), nowUnix)).StatusCode);

        // Sequence B: dp_d 400 -> refund cumulative 300 => RefundedCoins == 700
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(client, BuildDisputePayload("charge.dispute.created", "dp_d", "pi_mix_b", 400, "needs_response", "eur", nowUnix), nowUnix)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(client, BuildChargeRefundedPayload("pi_mix_b", 300, "eur", nowUnix), nowUnix)).StatusCode);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();

        var receiptA = await verifyDb.ExternalPaymentReceipts.SingleAsync(x => x.ExternalPaymentId == "pi_mix_a");
        Assert.Equal(500L, receiptA.DirectRefundedCoins);
        Assert.Equal(900L, receiptA.RefundedCoins);
        Assert.Equal(100L, (await verifyDb.CultCoinWallets.SingleAsync(x => x.UserAccountId == userAId)).BalanceCoins);

        var receiptB = await verifyDb.ExternalPaymentReceipts.SingleAsync(x => x.ExternalPaymentId == "pi_mix_b");
        Assert.Equal(300L, receiptB.DirectRefundedCoins);
        Assert.Equal(700L, receiptB.RefundedCoins);
        Assert.Equal(300L, (await verifyDb.CultCoinWallets.SingleAsync(x => x.UserAccountId == userBId)).BalanceCoins);
    }

    [Fact]
    public async Task Suspended_user_partial_refund_above_threshold_stays_blocked_while_suspended_and_restores_user_estate_on_unsuspend()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        using var factory = new Cut28cWebFactory(clock: clock);

        Guid userId;
        Guid adminId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "susp-estate-pilot", MembershipStatus.Authenticated, clock.GetUtcNow());
            var admin = SeedNativeUser(db, "estate-admin", MembershipStatus.Active, clock.GetUtcNow());
            admin.Membership!.IsPlatformAdmin = true;
            await db.SaveChangesAsync();
            userId = user.Id;
            adminId = admin.Id;
        }

        using var anonClient = CreateCookieClient(factory, anonymous: true);
        long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();

        // €15.00 spend grants User Estate
        string spend1500 = BuildCheckoutCompletedPayload(
            "cs_susp_1500", "pi_susp_1500", "eur", 1500, "paid",
            new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D")
            },
            nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(anonClient, spend1500, nowUnix)).StatusCode);

        // Suspend user
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var suspension = scope.ServiceProvider.GetRequiredService<MembershipSuspensionService>();
            var adminAccount = await db.UserAccounts.Include(x => x.Membership).SingleAsync(x => x.Id == adminId);
            var adminActor = new CurrentBifrostActor(true, adminAccount);

            Assert.Equal(
                SuspensionOutcome.Done,
                await suspension.SuspendAsync(adminActor, userId, "temporary investigation", CancellationToken.None));
        }

        // €3.00 partial refund while suspended -> €12.00 net (>= €10.00 threshold)
        string refund300 = BuildChargeRefundedPayload("pi_susp_1500", amountRefunded: 300, currency: "eur", nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(anonClient, refund300, nowUnix)).StatusCode);

        // While suspended, ChatEntitlements remains the single authority blocking chat/estates,
        // while the economic TierSnapshotKind.User standing stays intact.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var whileSuspended = await ChatEntitlements.ResolveByAccountIdAsync(db, userId, CancellationToken.None);
            Assert.NotNull(whileSuspended);
            Assert.Equal("suspended", whileSuspended!.Status);
            Assert.Empty(whileSuspended.Estates);
            Assert.False(whileSuspended.CanChat);

            var currentSnapshots = await db.TierSnapshots
                .Where(x => x.Membership.UserAccountId == userId && x.Kind == TierSnapshotKind.User && x.IsCurrent)
                .ToListAsync();
            Assert.Single(currentSnapshots);
        }

        // Unsuspend -> "user" estate is immediately live again without any manual refresh
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var suspension = scope.ServiceProvider.GetRequiredService<MembershipSuspensionService>();
            var adminAccount = await db.UserAccounts.Include(x => x.Membership).SingleAsync(x => x.Id == adminId);
            var adminActor = new CurrentBifrostActor(true, adminAccount);

            Assert.Equal(
                SuspensionOutcome.Done,
                await suspension.UnsuspendAsync(adminActor, userId, "investigation cleared", CancellationToken.None));

            var afterUnsuspend = await ChatEntitlements.ResolveByAccountIdAsync(db, userId, CancellationToken.None);
            Assert.NotNull(afterUnsuspend);
            Assert.Equal("active", afterUnsuspend!.Status);
            Assert.Equal(["user"], afterUnsuspend.Estates);
            Assert.True(afterUnsuspend.CanChat);
            Assert.False(afterUnsuspend.ScopedOnly);
        }
    }

    // -------------------------------------------------------------------------
    // 5. User Estate €10.00 (1000 CC) lifecycle + loopback /internal/chat/entitlements + Active member voting weight
    // -------------------------------------------------------------------------

    [Fact]
    public async Task User_estate_upgrades_rtd_account_at_eur10_across_stripe_and_itch_revokes_on_refund_and_preserves_member_weight()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        string tokenDir = Path.Combine(Path.GetTempPath(), "bifrost-cut28c2-chat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tokenDir);
        string tokenPath = Path.Combine(tokenDir, "internal-chat.token");
        string internalToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        File.WriteAllText(tokenPath, internalToken);

        var fakeItch = new SimpleItchHandler(
            apiKey: "test-itch-api-key",
            gameId: "424242",
            downloadKeys: new Dictionary<string, string>
            {
                ["itch-key-eur1"] = """{"download_key":{"id":10,"game_id":424242,"purchase_id":7771,"owner":{"id":5001}}}"""
            },
            purchasesByUserId: new Dictionary<string, string>
            {
                ["5001"] = """{"purchases":[{"id":7771,"game_id":424242,"price":"€1.00","currency":"EUR","status":"complete","refunded":false}]}"""
            });

        try
        {
            using var factory = new Cut28cWebFactory(
                clock: clock,
                itchHandler: fakeItch,
                internalChatTokenPath: tokenPath);

            Guid rtdUserId;
            Guid activeMemberId;
            string rtdLocalpart = "rtd-estate-pilot";

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
                var rtdUser = SeedNativeUser(db, rtdLocalpart, MembershipStatus.Authenticated, clock.GetUtcNow());
                db.ChatRoomGrants.Add(new ChatRoomGrant
                {
                    UserAccountId = rtdUser.Id,
                    RoomAlias = "rtd",
                    GrantedAtUtc = clock.GetUtcNow()
                });

                var activeMember = SeedNativeUser(db, "active-estate-member", MembershipStatus.Active, clock.GetUtcNow());
                await db.SaveChangesAsync();
                rtdUserId = rtdUser.Id;
                activeMemberId = activeMember.Id;
            }

            using var anonClient = CreateCookieClient(factory, anonymous: true);
            long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();

            // Step A: €9.00 (900 CC) via Stripe webhook -> still below €10.00 threshold -> scopedOnly: true
            string stripe900 = BuildCheckoutCompletedPayload(
                "cs_estate_900", "pi_estate_900", "eur", 900, "paid",
                new Dictionary<string, string>
                {
                    ["purpose"] = "cultcoin_checkout",
                    ["bifrost_user_account_id"] = rtdUserId.ToString("D")
                },
                nowUnix);
            using var r900 = await SendStripeWebhookAsync(anonClient, stripe900, nowUnix);
            Assert.Equal(HttpStatusCode.Accepted, r900.StatusCode);

            var entAt900 = await GetInternalEntitlementAsync(anonClient, internalToken, rtdLocalpart);
            Assert.Equal(rtdUserId.ToString("D"), entAt900.GetProperty("accountId").GetString());
            Assert.Empty(entAt900.GetProperty("estates").EnumerateArray().ToArray());
            Assert.Equal(["rtd"], entAt900.GetProperty("rooms").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.True(entAt900.GetProperty("canChat").GetBoolean());
            Assert.True(entAt900.GetProperty("scopedOnly").GetBoolean());

            // Step B: Additional €1.00 (100 CC) via Itch claim -> reaches €10.00 (1000 CC) -> upgrades in place!
            using var rtdClient = CreateCookieClient(factory, rtdLocalpart);
            using var itchClaimReq = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/itch/claim")
            {
                Content = JsonContent.Create(new { downloadKey = "itch-key-eur1" })
            };
            itchClaimReq.Headers.Add("Origin", "https://localhost");
            using var itchResp = await rtdClient.SendAsync(itchClaimReq);
            Assert.Equal(HttpStatusCode.OK, itchResp.StatusCode);

            var entAt1000 = await GetInternalEntitlementAsync(anonClient, internalToken, rtdLocalpart);
            Assert.Equal(rtdUserId.ToString("D"), entAt1000.GetProperty("accountId").GetString());
            Assert.Equal(["user"], entAt1000.GetProperty("estates").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.Equal(["rtd"], entAt1000.GetProperty("rooms").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.True(entAt1000.GetProperty("canChat").GetBoolean());
            Assert.False(entAt1000.GetProperty("scopedOnly").GetBoolean());

            // Step C: €2.00 (200 CC) Stripe refund -> net drops to €8.00 (800 CC) -> User Estate revoked cleanly!
            string refund200 = BuildChargeRefundedPayload("pi_estate_900", amountRefunded: 200, currency: "eur", nowUnix);
            using var refResp = await SendStripeWebhookAsync(anonClient, refund200, nowUnix);
            Assert.Equal(HttpStatusCode.Accepted, refResp.StatusCode);

            var entAt800 = await GetInternalEntitlementAsync(anonClient, internalToken, rtdLocalpart);
            Assert.Equal(rtdUserId.ToString("D"), entAt800.GetProperty("accountId").GetString());
            Assert.Empty(entAt800.GetProperty("estates").EnumerateArray().ToArray());
            Assert.Equal(["rtd"], entAt800.GetProperty("rooms").EnumerateArray().Select(x => x.GetString()!).ToArray());
            Assert.True(entAt800.GetProperty("canChat").GetBoolean());
            Assert.True(entAt800.GetProperty("scopedOnly").GetBoolean());

            // Step D: Active member hitting €10.00 spend gets "user" estate with ZERO change to EffectiveVotingWeight!
            string member1000 = BuildCheckoutCompletedPayload(
                "cs_member_1000", "pi_member_1000", "eur", 1000, "paid",
                new Dictionary<string, string>
                {
                    ["purpose"] = "cultcoin_checkout",
                    ["bifrost_user_account_id"] = activeMemberId.ToString("D")
                },
                nowUnix);
            using var mResp = await SendStripeWebhookAsync(anonClient, member1000, nowUnix);
            Assert.Equal(HttpStatusCode.Accepted, mResp.StatusCode);

            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
                var member = await db.UserAccounts
                    .Include(x => x.Membership!)
                        .ThenInclude(x => x.TierSnapshots)
                    .SingleAsync(x => x.Id == activeMemberId);

                Assert.Equal(1m, member.Membership!.EffectiveVotingWeight);
                var userSnapshot = Assert.Single(member.Membership.TierSnapshots, x => x.Kind == TierSnapshotKind.User && x.IsCurrent);
                Assert.Equal(0m, userSnapshot.Weight);

                var ent = await ChatEntitlements.ResolveAsync(db, member, CancellationToken.None);
                Assert.Equal(["member", "user"], ent.Estates);
                Assert.True(ent.CanChat);
                Assert.False(ent.ScopedOnly);

                Assert.Contains(db.AuditEvents, x => x.Action == "estate.user.granted");
                Assert.Contains(db.AuditEvents, x => x.Action == "estate.user.revoked");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tokenDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // 6. Razor Pages: /Cosmetics, /Cosmetics/Claim, /Cosmetics/Devices
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Cosmetics_index_page_works_for_authenticated_non_active_user_shows_eur_cc_usd_and_supports_unlock_and_itch_claim()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var fakeItch = new SimpleItchHandler(
            apiKey: "test-itch-api-key",
            gameId: "424242",
            downloadKeys: new Dictionary<string, string>
            {
                ["page-itch-key-300"] = """{"download_key":{"id":20,"game_id":424242,"purchase_id":8881,"owner":{"id":6001}}}"""
            },
            purchasesByUserId: new Dictionary<string, string>
            {
                ["6001"] = """{"purchases":[{"id":8881,"game_id":424242,"price":"€3.00","currency":"EUR","status":"complete","refunded":false}]}"""
            });

        using var factory = new Cut28cWebFactory(clock: clock, itchHandler: fakeItch);

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "shop-page-user", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        // Anonymous visitor is challenged (302 to /auth/sign-in)
        using var anonClient = CreateCookieClient(factory, anonymous: true);
        using var anonResp = await anonClient.GetAsync("/Cosmetics");
        Assert.Equal(HttpStatusCode.Redirect, anonResp.StatusCode);
        Assert.Contains("/auth/sign-in", anonResp.Headers.Location?.ToString());

        // Non-Active Authenticated user gets 200 OK + Cache-Control: no-store + EUR / CC / approx USD
        using var client = CreateCookieClient(factory, "shop-page-user");
        using var getResp = await client.GetAsync("/Cosmetics");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Contains("no-store", getResp.Headers.CacheControl?.ToString());
        string html = await getResp.Content.ReadAsStringAsync();
        string decodedHtml = WebUtility.HtmlDecode(html);
        Assert.Contains("Paint Liveries", decodedHtml);
        Assert.Contains("Hull Bolt-Ons", decodedHtml);
        Assert.Contains("Drop-Pod Accents", decodedHtml);
        Assert.Contains("€2.00", decodedHtml);
        Assert.Contains("200 CC", decodedHtml);
        Assert.Contains("$2.16", decodedHtml);
        Assert.Contains("€0.00 / €10.00", decodedHtml);
        Assert.Contains("0 / 1,000 CC (approx. $0.00 / $10.80 USD)", decodedHtml);
        Assert.Contains("€10.00 (1,000 CC, approx. $10.80 USD)", decodedHtml);

        string afToken = ExtractAntiforgeryToken(html);

        // Claim Itch purchase (€3.00 = 300 CC) via Razor Page handler
        using var itchPost = await client.PostAsync(
            "/Cosmetics?handler=ClaimItch",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = afToken,
                ["ItchDownloadKey"] = "page-itch-key-300"
            }));
        Assert.Equal(HttpStatusCode.Redirect, itchPost.StatusCode);

        using var afterItch = await client.GetAsync("/Cosmetics");
        string htmlAfterItch = await afterItch.Content.ReadAsStringAsync();
        string decodedAfterItch = WebUtility.HtmlDecode(htmlAfterItch);
        Assert.Contains("€3.00", decodedAfterItch);
        Assert.Contains("300 CC", decodedAfterItch);
        Assert.Contains("Unlock with balance", decodedAfterItch);
        string afToken2 = ExtractAntiforgeryToken(htmlAfterItch);

        // Unlock SKU 101 (200 CC) using wallet balance -> leaves 100 CC
        using var unlockPost = await client.PostAsync(
            "/Cosmetics?handler=Unlock",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = afToken2,
                ["skuShortId"] = "101"
            }));
        Assert.Equal(HttpStatusCode.Redirect, unlockPost.StatusCode);

        using var scopeVerify = factory.Services.CreateScope();
        var verifyDb = scopeVerify.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var wallet = await verifyDb.CultCoinWallets.SingleAsync(x => x.UserAccountId == userId);
        Assert.Equal(100L, wallet.BalanceCoins);
        Assert.Single(verifyDb.CosmeticUnlocks, x => x.UserAccountId == userId && x.SkuShortId == 101 && x.RevokedAtUtc == null);
    }

    [Fact]
    public async Task Cosmetics_index_user_estate_card_shows_eur_cc_and_approx_usd_when_active()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var (issuerSeed, _) = CosmeticTokenTestCodec.GenerateKeyPair();
        using var factory = new Cut28cWebFactory(
            clock: clock,
            issuerKeyId: "k28c",
            issuerSeedBase64: Convert.ToBase64String(issuerSeed));

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "estate-card-user", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        using var anonClient = CreateCookieClient(factory, anonymous: true);
        long nowUnix = clock.GetUtcNow().ToUnixTimeSeconds();
        string spend1200 = BuildCheckoutCompletedPayload(
            "cs_card_1200", "pi_card_1200", "eur", 1200, "paid",
            new Dictionary<string, string>
            {
                ["purpose"] = "cultcoin_checkout",
                ["bifrost_user_account_id"] = userId.ToString("D")
            },
            nowUnix);
        Assert.Equal(HttpStatusCode.Accepted, (await SendStripeWebhookAsync(anonClient, spend1200, nowUnix)).StatusCode);

        using var client = CreateCookieClient(factory, "estate-card-user");
        using var resp = await client.GetAsync("/Cosmetics");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string decodedHtml = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());

        Assert.Contains("User Estate active", decodedHtml);
        Assert.Contains("€12.00 (1,200 CC, approx. $12.96 USD)", decodedHtml);
        Assert.Contains("€10.00 (1,000 CC, approx. $10.80 USD)", decodedHtml);
    }

    [Fact]
    public async Task Cosmetics_claim_page_approves_denies_and_refuses_suspended_users()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var trustedKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k28c"] = issuerPub };

        using var factory = new Cut28cWebFactory(
            clock: clock,
            issuerKeyId: "k28c",
            issuerSeedBase64: Convert.ToBase64String(issuerSeed));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "claim-user", MembershipStatus.Authenticated, clock.GetUtcNow());
            var suspended = SeedNativeUser(db, "suspended-claimer", MembershipStatus.Suspended, clock.GetUtcNow());
            var (_, dummyDevPub) = CosmeticTokenTestCodec.GenerateKeyPair();
            db.CosmeticDeviceBindings.Add(new CosmeticDeviceBinding
            {
                UserAccountId = suspended.Id,
                DevicePublicKeyBase64 = Convert.ToBase64String(dummyDevPub),
                Label = "Prior device",
                CreatedAtUtc = clock.GetUtcNow(),
                LastRefreshedAtUtc = clock.GetUtcNow()
            });
            await db.SaveChangesAsync();
            _ = user;
        }

        using var anonClient = CreateCookieClient(factory, anonymous: true);
        using var authedClient = CreateCookieClient(factory, "claim-user");
        using var suspendedClient = CreateCookieClient(factory, "suspended-claimer");

        // Flow 1: Approve -> client PoP exchange returns valid Ed25519 token
        var (dev1Seed, dev1Pub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string dev1PubB64 = Convert.ToBase64String(dev1Pub);
        var (claim1Id, userCode1) = await CreateDeviceClaimViaApiAsync(anonClient, dev1PubB64);

        using var getClaim1 = await authedClient.GetAsync($"/Cosmetics/Claim?code={Uri.EscapeDataString(userCode1)}");
        Assert.Equal(HttpStatusCode.OK, getClaim1.StatusCode);
        Assert.Contains("no-store", getClaim1.Headers.CacheControl?.ToString());
        string claim1Html = await getClaim1.Content.ReadAsStringAsync();
        Assert.Contains(userCode1, claim1Html);
        string af1 = ExtractAntiforgeryToken(claim1Html);

        using var approveResp = await authedClient.PostAsync(
            "/Cosmetics/Claim?handler=Approve",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = af1,
                ["Code"] = userCode1
            }));
        Assert.Equal(HttpStatusCode.Redirect, approveResp.StatusCode);

        byte[] pop1 = CosmeticTokenService.SignPopPayload(CosmeticTokenService.BuildClaimPopPayload(claim1Id, dev1Pub), dev1Seed);
        using var exchange1 = await anonClient.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claim1Id:D}/token",
            new { devicePublicKeyBase64 = dev1PubB64, popSignatureBase64 = Convert.ToBase64String(pop1) });
        Assert.Equal(HttpStatusCode.OK, exchange1.StatusCode);
        using var exchange1Doc = JsonDocument.Parse(await exchange1.Content.ReadAsStringAsync());
        byte[] rawToken = Convert.FromBase64String(exchange1Doc.RootElement.GetProperty("tokenBase64").GetString()!);
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(rawToken, trustedKeys, out _, out _));

        // Flow 2: Deny -> client PoP exchange returns 403 / access_denied
        var (dev2Seed, dev2Pub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string dev2PubB64 = Convert.ToBase64String(dev2Pub);
        var (claim2Id, userCode2) = await CreateDeviceClaimViaApiAsync(anonClient, dev2PubB64);

        using var getClaim2 = await authedClient.GetAsync($"/Cosmetics/Claim?code={Uri.EscapeDataString(userCode2)}");
        string af2 = ExtractAntiforgeryToken(await getClaim2.Content.ReadAsStringAsync());

        using var denyResp = await authedClient.PostAsync(
            "/Cosmetics/Claim?handler=Deny",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = af2,
                ["Code"] = userCode2
            }));
        Assert.Equal(HttpStatusCode.Redirect, denyResp.StatusCode);

        byte[] pop2 = CosmeticTokenService.SignPopPayload(CosmeticTokenService.BuildClaimPopPayload(claim2Id, dev2Pub), dev2Seed);
        using var exchange2 = await anonClient.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claim2Id:D}/token",
            new { devicePublicKeyBase64 = dev2PubB64, popSignatureBase64 = Convert.ToBase64String(pop2) });
        Assert.Equal(HttpStatusCode.Forbidden, exchange2.StatusCode);
        Assert.Contains("access_denied", await exchange2.Content.ReadAsStringAsync());

        // Flow 3: Suspended user attempting approval is refused with 403 and claim stays pending
        var (_, dev3Pub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (claim3Id, userCode3) = await CreateDeviceClaimViaApiAsync(anonClient, Convert.ToBase64String(dev3Pub));

        // Grab an antiforgery token from /Cosmetics/Devices (Revoke form is available to suspended users) and verify server rejects POST Approve with 403!
        using var suspDevicesGet = await suspendedClient.GetAsync("/Cosmetics/Devices");
        Assert.Equal(HttpStatusCode.OK, suspDevicesGet.StatusCode);
        string suspAf = ExtractAntiforgeryToken(await suspDevicesGet.Content.ReadAsStringAsync());

        using var suspClaimGet = await suspendedClient.GetAsync($"/Cosmetics/Claim?code={Uri.EscapeDataString(userCode3)}");
        Assert.Equal(HttpStatusCode.OK, suspClaimGet.StatusCode);
        string suspClaimHtml = await suspClaimGet.Content.ReadAsStringAsync();
        Assert.Contains("Suspended accounts cannot approve", suspClaimHtml);
        Assert.DoesNotContain("Approve device</button>", suspClaimHtml);

        using var suspPost = await suspendedClient.PostAsync(
            "/Cosmetics/Claim?handler=Approve",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = suspAf,
                ["Code"] = userCode3
            }));
        Assert.Equal(HttpStatusCode.Forbidden, suspPost.StatusCode);

        using var verifyScope = factory.Services.CreateScope();
        var dbVerify = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var claim3 = await dbVerify.CosmeticDeviceClaims.SingleAsync(x => x.Id == claim3Id);
        Assert.Null(claim3.ApprovedAtUtc);
    }

    [Fact]
    public async Task Cosmetics_devices_page_mints_manual_token_with_no_store_and_revoke_blocks_pop_refresh()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (deviceSeed, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string devicePubB64 = Convert.ToBase64String(devicePub);
        var trustedKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k28c"] = issuerPub };

        using var factory = new Cut28cWebFactory(
            clock: clock,
            issuerKeyId: "k28c",
            issuerSeedBase64: Convert.ToBase64String(issuerSeed));

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedNativeUser(db, "device-page-user", MembershipStatus.Authenticated, clock.GetUtcNow());
            await db.SaveChangesAsync();
            userId = user.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            await ledger.CreditFromReceiptAsync("stripe", "pi_dev_200", userId, "EUR", 200, 200, null, "seed", CancellationToken.None);
            await ledger.PurchaseSkusAsync(userId, [101], CancellationToken.None);
        }

        using var authedClient = CreateCookieClient(factory, "device-page-user");
        using var anonClient = CreateCookieClient(factory, anonymous: true);

        using var getDevices = await authedClient.GetAsync("/Cosmetics/Devices");
        Assert.Equal(HttpStatusCode.OK, getDevices.StatusCode);
        Assert.Contains("no-store", getDevices.Headers.CacheControl?.ToString());
        string devicesHtml = await getDevices.Content.ReadAsStringAsync();
        string af1 = ExtractAntiforgeryToken(devicesHtml);

        // Manual bind & direct token mint
        using var bindResp = await authedClient.PostAsync(
            "/Cosmetics/Devices?handler=BindManual",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = af1,
                ["DevicePublicKeyBase64"] = devicePubB64,
                ["Label"] = "Steam Deck"
            }));
        Assert.Equal(HttpStatusCode.OK, bindResp.StatusCode);
        Assert.Contains("no-store", bindResp.Headers.CacheControl?.ToString());

        string bindHtml = await bindResp.Content.ReadAsStringAsync();
        var tokenMatch = MintedTokenRegex().Match(bindHtml);
        Assert.True(tokenMatch.Success, "Expected minted token textarea in /Cosmetics/Devices POST response.");
        string tokenBase64 = WebUtility.HtmlDecode(tokenMatch.Groups[1].Value).Trim();

        // Never leak the minted token into any Set-Cookie / TempData cookie
        if (bindResp.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (string cookie in setCookies)
            {
                Assert.DoesNotContain(tokenBase64, cookie, StringComparison.Ordinal);
            }
        }

        byte[] rawToken = Convert.FromBase64String(tokenBase64);
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(rawToken, trustedKeys, out var decoded, out var err), err);
        Assert.Equal(userId.ToString("D"), decoded!.AccountId);
        Assert.Equal([101], decoded.GrantedSkuIds);

        // PoP refresh succeeds while bound
        var refreshed = await RefreshAndVerifyTokenAsync(anonClient, deviceSeed, devicePub, trustedKeys);
        Assert.Equal([101], refreshed.GrantedSkuIds);

        // Revoke binding via POST handler=Revoke
        Guid bindingId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            bindingId = (await db.CosmeticDeviceBindings.SingleAsync(x => x.UserAccountId == userId && x.RevokedAtUtc == null)).Id;
        }

        string af2 = ExtractAntiforgeryToken(bindHtml);
        using var revokeResp = await authedClient.PostAsync(
            "/Cosmetics/Devices?handler=Revoke",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = af2,
                ["bindingId"] = bindingId.ToString("D")
            }));
        Assert.Equal(HttpStatusCode.Redirect, revokeResp.StatusCode);

        // Subsequent PoP refresh MUST fail with 404 (DeviceNotBound)
        using var chalResp = await anonClient.PostAsJsonAsync(
            "/api/cosmetics/token/challenge",
            new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, chalResp.StatusCode);
        using var chalDoc = JsonDocument.Parse(await chalResp.Content.ReadAsStringAsync());
        string challenge = chalDoc.RootElement.GetProperty("challenge").GetString()!;

        byte[] refreshPop = CosmeticTokenService.SignPopPayload(CosmeticTokenService.BuildRefreshPopPayload(challenge, devicePub), deviceSeed);
        using var refreshAfterRevoke = await anonClient.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new
            {
                devicePublicKeyBase64 = devicePubB64,
                challenge,
                popSignatureBase64 = Convert.ToBase64String(refreshPop)
            });
        Assert.Equal(HttpStatusCode.NotFound, refreshAfterRevoke.StatusCode);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static HttpClient CreateCookieClient(
        WebApplicationFactory<Program> factory,
        string? bifrostIdentity = null,
        bool anonymous = false)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        if (anonymous)
        {
            client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        }
        else if (bifrostIdentity is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-Bifrost-Identity", bifrostIdentity);
        }

        return client;
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = AntiforgeryTokenRegex().Match(html);
        Assert.True(match.Success, "Missing __RequestVerificationToken in HTML.");
        return match.Groups[1].Value;
    }

    private static UserAccount SeedNativeUser(
        BifrostDbContext db,
        string identity,
        MembershipStatus status,
        DateTimeOffset now)
    {
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            BifrostIdentity = identity,
            NormalizedBifrostIdentity = identity.ToLowerInvariant(),
            DisplayName = identity,
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            MemberProfile = new MemberProfile
            {
                Nickname = identity,
                UpdatedAtUtc = now
            },
            Membership = new Membership
            {
                Id = Guid.NewGuid(),
                Status = status,
                CreatedAtUtc = now,
                ApprovedAtUtc = status == MembershipStatus.Active ? now : null
            }
        };
        db.UserAccounts.Add(user);
        return user;
    }

    private static async Task<HttpResponseMessage> SendStripeWebhookAsync(
        HttpClient client,
        string payload,
        long timestampUnix)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/patronage/stripe/webhook")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Stripe-Signature", ComputeStripeSignature(WebhookSecret, payload, timestampUnix));
        return await client.SendAsync(req);
    }

    private static string ComputeStripeSignature(string secret, string payload, long timestampUnix)
    {
        string ts = timestampUnix.ToString(CultureInfo.InvariantCulture);
        using var hasher = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        string sig = Convert.ToHexString(hasher.ComputeHash(Encoding.UTF8.GetBytes($"{ts}.{payload}"))).ToLowerInvariant();
        return $"t={ts},v1={sig}";
    }

    private static string BuildCheckoutCompletedPayload(
        string sessionId,
        string paymentIntentId,
        string currency,
        long amountTotal,
        string paymentStatus,
        Dictionary<string, string> metadata,
        long createdUnix) =>
        JsonSerializer.Serialize(new
        {
            id = $"evt_{Guid.NewGuid():N}",
            type = "checkout.session.completed",
            created = createdUnix,
            data = new
            {
                @object = new
                {
                    id = sessionId,
                    customer = "cus_test",
                    currency,
                    amount_total = amountTotal,
                    payment_status = paymentStatus,
                    payment_intent = paymentIntentId,
                    metadata
                }
            }
        });

    private static string BuildChargeRefundedPayload(
        string paymentIntentId,
        long amountRefunded,
        string currency,
        long createdUnix) =>
        JsonSerializer.Serialize(new
        {
            id = $"evt_{Guid.NewGuid():N}",
            type = "charge.refunded",
            created = createdUnix,
            data = new
            {
                @object = new
                {
                    id = $"ch_{Guid.NewGuid():N}",
                    payment_intent = paymentIntentId,
                    amount_refunded = amountRefunded,
                    currency
                }
            }
        });

    private static string BuildDisputePayload(
        string eventType,
        string disputeId,
        string paymentIntentId,
        long amount,
        string status,
        string currency,
        long createdUnix) =>
        JsonSerializer.Serialize(new
        {
            id = $"evt_{Guid.NewGuid():N}",
            type = eventType,
            created = createdUnix,
            data = new
            {
                @object = new
                {
                    id = disputeId,
                    payment_intent = paymentIntentId,
                    amount,
                    status,
                    currency
                }
            }
        });

    private static async Task<(Guid ClaimId, string UserCode)> CreateDeviceClaimViaApiAsync(
        HttpClient anonClient,
        string devicePubB64)
    {
        using var resp = await anonClient.PostAsJsonAsync(
            "/api/cosmetics/device-claims",
            new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Guid claimId = doc.RootElement.GetProperty("claimId").GetGuid();
        string userCode = doc.RootElement.GetProperty("userCode").GetString()!;
        return (claimId, userCode);
    }

    private static async Task<DecodedCosmeticEntitlementToken> RefreshAndVerifyTokenAsync(
        HttpClient anonClient,
        byte[] deviceSeed,
        byte[] devicePub,
        IReadOnlyDictionary<string, byte[]> trustedKeys)
    {
        string devicePubB64 = Convert.ToBase64String(devicePub);
        using var chalResp = await anonClient.PostAsJsonAsync(
            "/api/cosmetics/token/challenge",
            new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, chalResp.StatusCode);
        using var chalDoc = JsonDocument.Parse(await chalResp.Content.ReadAsStringAsync());
        string challenge = chalDoc.RootElement.GetProperty("challenge").GetString()!;

        byte[] pop = CosmeticTokenService.SignPopPayload(CosmeticTokenService.BuildRefreshPopPayload(challenge, devicePub), deviceSeed);
        using var refResp = await anonClient.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new
            {
                devicePublicKeyBase64 = devicePubB64,
                challenge,
                popSignatureBase64 = Convert.ToBase64String(pop)
            });
        Assert.Equal(HttpStatusCode.OK, refResp.StatusCode);
        using var refDoc = JsonDocument.Parse(await refResp.Content.ReadAsStringAsync());
        byte[] rawToken = Convert.FromBase64String(refDoc.RootElement.GetProperty("tokenBase64").GetString()!);
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(rawToken, trustedKeys, out var decoded, out var err), err);
        return decoded!;
    }

    private static async Task<JsonElement> GetInternalEntitlementAsync(
        HttpClient client,
        string bearerToken,
        string localpart)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/internal/chat/entitlements/{Uri.EscapeDataString(localpart)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class RecordingStripeHandler : HttpMessageHandler
    {
        private int _counter;
        public List<Dictionary<string, string>> CapturedForms { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var parsed = QueryHelpers.ParseQuery(body)
                .ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
            CapturedForms.Add(parsed);

            int n = Interlocked.Increment(ref _counter);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""
                    {
                      "id": "cs_recorded_{{n}}",
                      "url": "https://checkout.stripe.com/c/pay/cs_recorded_{{n}}"
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class SimpleItchHandler(
        string apiKey,
        string gameId,
        IReadOnlyDictionary<string, string> downloadKeys,
        IReadOnlyDictionary<string, string> purchasesByUserId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization?.Scheme != "Bearer" ||
                !string.Equals(request.Headers.Authorization.Parameter, apiKey, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"errors":["invalid key"]}""", Encoding.UTF8, "application/json")
                });
            }

            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = QueryHelpers.ParseQuery(request.RequestUri?.Query ?? string.Empty);

            if (string.Equals(path, $"/games/{gameId}/download_keys", StringComparison.Ordinal))
            {
                string key = query.TryGetValue("download_key", out var values) ? values.ToString() : string.Empty;
                if (downloadKeys.TryGetValue(key, out string? json))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(json, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"errors":["invalid download key"]}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(path, $"/games/{gameId}/purchases", StringComparison.Ordinal))
            {
                string userId = query.TryGetValue("user_id", out var values) ? values.ToString() : string.Empty;
                string json = purchasesByUserId.TryGetValue(userId, out string? found) ? found : """{"purchases":[]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Cut28cWebFactory(
        ManualClock? clock = null,
        HttpMessageHandler? stripeHandler = null,
        HttpMessageHandler? itchHandler = null,
        string? issuerKeyId = null,
        string? issuerSeedBase64 = null,
        string? internalChatTokenPath = null) : TestWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                var settings = new Dictionary<string, string?>();

                if (!string.IsNullOrWhiteSpace(issuerKeyId) && !string.IsNullOrWhiteSpace(issuerSeedBase64))
                {
                    settings["CosmeticIssuer:ActiveKeyId"] = issuerKeyId;
                    settings[$"CosmeticIssuer:InlineSeeds:{issuerKeyId}"] = issuerSeedBase64;
                    settings["CosmeticIssuer:ChallengeSecret"] = "cut28c2-test-challenge-secret-12345";
                    settings["CosmeticIssuer:EurToUsdDisplayRate"] = "1.08";
                    settings["CosmeticIssuer:Limits:PerAddressPermits"] = "1000";
                }

                if (itchHandler is not null)
                {
                    settings["Itch:ApiKey"] = "test-itch-api-key";
                    settings["Itch:GameId"] = "424242";
                    settings["Itch:ApiBaseUrl"] = "https://api.itch.test";
                }

                if (!string.IsNullOrWhiteSpace(internalChatTokenPath))
                {
                    settings["Bifrost:InternalChat:TokenPath"] = internalChatTokenPath;
                }

                configBuilder.AddInMemoryCollection(settings);
            });

            builder.ConfigureServices(services =>
            {
                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                }

                if (stripeHandler is not null)
                {
                    services.RemoveAll<StripeCheckoutService>();
                    services.AddTransient(sp =>
                    {
                        var client = new HttpClient(stripeHandler, disposeHandler: false)
                        {
                            BaseAddress = new Uri("https://api.stripe.test/")
                        };
                        return new StripeCheckoutService(
                            client,
                            sp.GetRequiredService<BifrostDbContext>(),
                            sp.GetRequiredService<IOptions<StripeOptions>>(),
                            sp.GetRequiredService<IOptions<BifrostHostOptions>>());
                    });
                }

                if (itchHandler is not null)
                {
                    services.RemoveAll<ItchPurchaseClaimService>();
                    services.AddTransient(sp =>
                    {
                        var client = new HttpClient(itchHandler, disposeHandler: false);
                        return new ItchPurchaseClaimService(
                            client,
                            sp.GetRequiredService<BifrostDbContext>(),
                            sp.GetRequiredService<CultCoinLedgerService>(),
                            sp.GetRequiredService<UserEstateService>(),
                            sp.GetRequiredService<IOptions<ItchOptions>>(),
                            sp.GetRequiredService<IOptions<CosmeticIssuerOptions>>());
                    });
                }
            });
        }
    }
}
