using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Cosmetics;
using Bifrost.Web.Features.Shared;
using Bifrost.Web.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Bifrost.Web.Tests;

public sealed class CultCoinAndCosmeticsTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // -------------------------------------------------------------------------
    // 1. Golden binary wire format & Ed25519 verification (wire-identical to RustToDust)
    // -------------------------------------------------------------------------

    [Fact]
    public void Token_encoder_matches_RustToDust_golden_wire_layout_and_detects_any_byte_tamper()
    {
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (_, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();

        var accountId = Guid.Parse("11111111-2222-3333-4444-555555555555").ToString("D");
        const string keyId = "bifrost-2026-12";
        const long issuedAt = 1_797_400_000L;
        const long expiresAt = 1_797_486_400L;
        ushort[] inputSkus = [302, 101, 0, 205, 101, 302];

        byte[] blob = CosmeticEntitlementTokenEncoder.MintSignedToken(
            accountId,
            keyId,
            issuedAt,
            expiresAt,
            devicePub,
            inputSkus,
            issuerSeed);

        byte[] expectedDomain = Encoding.ASCII.GetBytes("rtd.entitlement.v1\0");
        Assert.Equal(19, expectedDomain.Length);
        Assert.Equal(expectedDomain, blob[..19]);

        int offset = 19;
        Assert.Equal((byte)0x01, blob[offset++]);

        ushort accountLen = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(offset, 2));
        offset += 2;
        Assert.Equal(36, accountLen);
        Assert.Equal(accountId, Encoding.UTF8.GetString(blob, offset, accountLen));
        offset += accountLen;

        ushort keyLen = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(offset, 2));
        offset += 2;
        Assert.Equal(keyId.Length, keyLen);
        Assert.Equal(keyId, Encoding.UTF8.GetString(blob, offset, keyLen));
        offset += keyLen;

        Assert.Equal(issuedAt, BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(offset, 8)));
        offset += 8;
        Assert.Equal(expiresAt, BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(offset, 8)));
        offset += 8;

        Assert.Equal(devicePub, blob.AsSpan(offset, 32).ToArray());
        offset += 32;

        ushort skuCount = BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(offset, 2));
        offset += 2;
        Assert.Equal((ushort)3, skuCount);
        Assert.Equal((ushort)101, BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(offset, 2)));
        offset += 2;
        Assert.Equal((ushort)205, BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(offset, 2)));
        offset += 2;
        Assert.Equal((ushort)302, BinaryPrimitives.ReadUInt16LittleEndian(blob.AsSpan(offset, 2)));
        offset += 2;

        Assert.Equal(offset + 64, blob.Length);
        byte[] sig = blob.AsSpan(offset, 64).ToArray();
        Assert.True(Ed25519.Verify(sig, 0, issuerPub, 0, blob, 0, offset));

        var trusted = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [keyId] = issuerPub };
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(blob, trusted, out var decoded, out var err));
        Assert.Null(err);
        Assert.NotNull(decoded);
        Assert.Equal(accountId, decoded!.AccountId);
        Assert.Equal(keyId, decoded.KeyId);
        Assert.Equal([101, 205, 302], decoded.GrantedSkuIds);

        for (int i = 0; i < blob.Length; i++)
        {
            byte[] tampered = (byte[])blob.Clone();
            tampered[i] ^= 0x01;
            Assert.False(
                CosmeticTokenTestCodec.TryDecodeAndVerify(tampered, trusted, out _, out _),
                $"Tampering byte index {i} unexpectedly passed verification.");
        }
    }

    [Fact]
    public void Token_encoder_supports_valid_zero_sku_token()
    {
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (_, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();

        byte[] blob = CosmeticEntitlementTokenEncoder.MintSignedToken(
            Guid.NewGuid().ToString("D"),
            "k1",
            1_797_400_000L,
            1_797_486_400L,
            devicePub,
            [],
            issuerSeed);

        var trusted = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = issuerPub };
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(blob, trusted, out var decoded, out _));
        Assert.NotNull(decoded);
        Assert.Empty(decoded!.GrantedSkuIds);
    }

    // -------------------------------------------------------------------------
    // 2. KeyId delimiter rejection, config validation, and /.well-known/rtd-cosmetic-keys
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad:kid")]
    [InlineData("bad=kid")]
    [InlineData("bad,kid")]
    [InlineData("bad;kid")]
    [InlineData("bad kid")]
    [InlineData("bad\tkid")]
    [InlineData("123456789012345678901234567890123")]
    public void KeyId_rejects_delimiters_whitespace_and_bad_lengths(string invalidKeyId)
    {
        Assert.False(CosmeticEntitlementTokenEncoder.IsValidKeyId(invalidKeyId));

        var (seed, _) = CosmeticTokenTestCodec.GenerateKeyPair();
        var options = new CosmeticIssuerOptions
        {
            ActiveKeyId = invalidKeyId,
            InlineSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [invalidKeyId] = Convert.ToBase64String(seed)
            },
            ChallengeSecret = "test-challenge-secret-value-12345"
        };

        Assert.Throws<InvalidOperationException>(() => new CosmeticKeyMaterial(options, allowInlineSecrets: true));
    }

    [Fact]
    public void CosmeticKeyMaterial_rejects_missing_file_bad_seed_length_invalid_rates_and_bad_limits()
    {
        var missingFileOptions = new CosmeticIssuerOptions
        {
            ActiveKeyId = "k1",
            KeyFiles = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["k1"] = Path.Combine(Path.GetTempPath(), $"missing-cosmetic-seed-{Guid.NewGuid():N}.key")
            },
            ChallengeSecret = "secret-1234567890"
        };
        Assert.Throws<InvalidOperationException>(() => new CosmeticKeyMaterial(missingFileOptions, allowInlineSecrets: true));

        var shortSeedOptions = new CosmeticIssuerOptions
        {
            ActiveKeyId = "k1",
            InlineSeeds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["k1"] = Convert.ToBase64String(new byte[16])
            },
            ChallengeSecret = "secret-1234567890"
        };
        Assert.Throws<InvalidOperationException>(() => new CosmeticKeyMaterial(shortSeedOptions, allowInlineSecrets: true));

        Assert.Throws<InvalidOperationException>(() =>
            new CosmeticKeyMaterial(new CosmeticIssuerOptions { EurToUsdDisplayRate = 0m }, allowInlineSecrets: true));
        Assert.Throws<InvalidOperationException>(() =>
            new CosmeticKeyMaterial(new CosmeticIssuerOptions { TokenLifetimeSeconds = 120 }, allowInlineSecrets: true));
        Assert.Throws<InvalidOperationException>(() =>
            new CosmeticKeyMaterial(new CosmeticIssuerOptions { Limits = new CosmeticRateLimitOptions { PerAddressPermits = 0 } }, allowInlineSecrets: true));
    }

    [Fact]
    public void StartupConfigurationValidator_refuses_inline_Itch_ApiKey_in_production()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AllowedHosts"] = "bifrost.gamecult.org",
                ["ConnectionStrings:Bifrost"] = "Host=127.0.0.1;Database=bifrost;Username=postgres;Password=postgres",
                ["DataProtection:KeysPath"] = "/tmp/dp"
            })
            .Build();

        var validator = new StartupConfigurationValidator(
            config,
            new StubHostEnvironment("Production"),
            Options.Create(new GitHubOAuthOptions { ClientId = "cid", ClientSecret = "csec" }),
            Options.Create(new GitHubAppOptions { EnableWebhookSync = false }),
            Options.Create(new HeimdallOptions { AppSecret = "heimdall-secret", EnablePatronSupportIntake = false }),
            Options.Create(new StripeOptions { EnableCheckout = false }),
            Options.Create(new BifrostHostOptions { PublicBaseUrl = "https://bifrost.gamecult.org", ExpectedHost = "bifrost.gamecult.org" }),
            Options.Create(new ConceptVoteOptions { NetworkTagSecret = new string('s', 40) }),
            Options.Create(new DeskOptions()),
            Options.Create(new RegistrationOptions()),
            itchOptions: Options.Create(new ItchOptions
            {
                GameId = "424242",
                ApiKey = "inline-secret-forbidden-in-prod",
                ApiBaseUrl = "https://api.itch.io"
            }));

        var ex = Assert.Throws<InvalidOperationException>(() => validator.Validate());
        Assert.Contains("Itch:ApiKey is allowed only in Development or Testing", ex.Message);
    }

    [Fact]
    public async Task Unconfigured_issuer_and_itch_start_cleanly_and_answer_503()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient();

        var keysResponse = await client.GetAsync("/.well-known/rtd-cosmetic-keys");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, keysResponse.StatusCode);

        var (_, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var claimResponse = await client.PostAsJsonAsync(
            "/api/cosmetics/device-claims",
            new { devicePublicKeyBase64 = Convert.ToBase64String(devicePub) });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, claimResponse.StatusCode);

        using var itchReq = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/itch/claim")
        {
            Content = JsonContent.Create(new { downloadKey = "some-key" })
        };
        itchReq.Headers.Add("Origin", "https://localhost");
        var itchResponse = await client.SendAsync(itchReq);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, itchResponse.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_purchase_and_itch_claim_return_401_json_not_302_redirect()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using (var buyReq = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/purchase")
        {
            Content = JsonContent.Create(new { skuShortIds = new ushort[] { 101 } })
        })
        {
            buyReq.Headers.Add("X-Test-Anonymous", "1");
            buyReq.Headers.Add("Origin", "https://localhost");
            var buyResp = await client.SendAsync(buyReq);
            Assert.Equal(HttpStatusCode.Unauthorized, buyResp.StatusCode);
            Assert.Equal("application/json", buyResp.Content.Headers.ContentType?.MediaType);
            Assert.Null(buyResp.Headers.Location);
        }

        using (var itchReq = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/itch/claim")
        {
            Content = JsonContent.Create(new { downloadKey = "any-key" })
        })
        {
            itchReq.Headers.Add("X-Test-Anonymous", "1");
            itchReq.Headers.Add("Origin", "https://localhost");
            var itchResp = await client.SendAsync(itchReq);
            Assert.Equal(HttpStatusCode.Unauthorized, itchResp.StatusCode);
            Assert.Equal("application/json", itchResp.Content.Headers.ContentType?.MediaType);
            Assert.Null(itchResp.Headers.Location);
        }
    }

    [Fact]
    public async Task WellKnown_keys_and_catalog_endpoints_return_exact_contracts()
    {
        var (seed1, pub1) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (seed2, pub2) = CosmeticTokenTestCodec.GenerateKeyPair();
        using var factory = new CosmeticsWebFactory(
            activeKeyId: "bifrost-2026-12",
            inlineSeeds: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bifrost-2026-12"] = Convert.ToBase64String(seed1),
                ["bifrost-2026-11"] = Convert.ToBase64String(seed2)
            },
            eurToUsdRate: 1.08m);
        using var client = factory.CreateClient();

        var keysResponse = await client.GetAsync("/.well-known/rtd-cosmetic-keys");
        Assert.Equal(HttpStatusCode.OK, keysResponse.StatusCode);
        Assert.Contains("public", keysResponse.Headers.CacheControl?.ToString() ?? string.Empty);
        Assert.Equal(TimeSpan.FromSeconds(300), keysResponse.Headers.CacheControl?.MaxAge);

        using var keysDoc = JsonDocument.Parse(await keysResponse.Content.ReadAsStringAsync());
        var root = keysDoc.RootElement;
        Assert.Equal("bifrost-2026-12", root.GetProperty("activeKeyId").GetString());

        string expectedArg1 = $"bifrost-2026-12:{Convert.ToBase64String(pub1)}";
        string expectedArg2 = $"bifrost-2026-11:{Convert.ToBase64String(pub2)}";
        Assert.Equal($"{expectedArg1},{expectedArg2}", root.GetProperty("envValue").GetString());

        var keysArr = root.GetProperty("keys");
        Assert.Equal(2, keysArr.GetArrayLength());
        Assert.Equal(expectedArg1, keysArr[0].GetProperty("cliArg").GetString());
        Assert.Equal(expectedArg2, keysArr[1].GetProperty("cliArg").GetString());
        Assert.Equal(32, Convert.FromBase64String(keysArr[0].GetProperty("publicKeyBase64").GetString()!).Length);

        var catalogResponse = await client.GetAsync("/api/cosmetics/catalog");
        Assert.Equal(HttpStatusCode.OK, catalogResponse.StatusCode);
        using var catalogDoc = JsonDocument.Parse(await catalogResponse.Content.ReadAsStringAsync());
        var catRoot = catalogDoc.RootElement;
        Assert.Equal("EUR", catRoot.GetProperty("settlementCurrency").GetString());
        Assert.Equal(100, catRoot.GetProperty("coinsPerEur").GetInt32());

        var items = catRoot.GetProperty("items");
        Assert.Equal(20, items.GetArrayLength());

        var byId = items.EnumerateArray().ToDictionary(x => x.GetProperty("shortId").GetInt32());
        for (int id = 101; id <= 108; id++)
        {
            Assert.Equal(200, byId[id].GetProperty("priceCoins").GetInt64());
            Assert.Equal(200, byId[id].GetProperty("eurCents").GetInt64());
            Assert.Equal(216, byId[id].GetProperty("usdCentsApprox").GetInt64());
        }

        for (int id = 201; id <= 207; id++)
        {
            Assert.Equal(300, byId[id].GetProperty("priceCoins").GetInt64());
            Assert.Equal(300, byId[id].GetProperty("eurCents").GetInt64());
            Assert.Equal(324, byId[id].GetProperty("usdCentsApprox").GetInt64());
        }

        Assert.Equal("pod.match_livery", byId[301].GetProperty("skuId").GetString());
        Assert.Equal(100, byId[301].GetProperty("priceCoins").GetInt64());
        Assert.Equal(100, byId[301].GetProperty("eurCents").GetInt64());
        Assert.Equal(108, byId[301].GetProperty("usdCentsApprox").GetInt64());

        for (int id = 302; id <= 305; id++)
        {
            Assert.Equal(150, byId[id].GetProperty("priceCoins").GetInt64());
            Assert.Equal(150, byId[id].GetProperty("eurCents").GetInt64());
            Assert.Equal(162, byId[id].GetProperty("usdCentsApprox").GetInt64());
        }
    }

    // -------------------------------------------------------------------------
    // 3. Double-entry zero-sum, closed-loop, overdraft, duplicate SKU, suspended, idempotency, negative reversal
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Double_entry_ledger_enforces_zero_sum_closed_loop_overdraft_duplicate_suspended_and_negative_reversal()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        await using var db = CreateInMemoryDb();
        var audit = new AuditTrailService(db, clock);
        var ledger = new CultCoinLedgerService(db, audit, clock);

        var activeUser = SeedUser(db, "alice", MembershipStatus.Active);
        var otherUser = SeedUser(db, "bob", MembershipStatus.Active);
        var suspendedUser = SeedUser(db, "mallory", MembershipStatus.Suspended);
        await db.SaveChangesAsync();

        var suspendedCredit = await ledger.CreditFromReceiptAsync(
            "stripe", "pi_susp_1", suspendedUser.Id, "EUR", 500, 500, "cs_1", "topup", CancellationToken.None);
        Assert.Equal(CultCoinCreditStatus.AccountSuspended, suspendedCredit.Status);

        var suspendedPurchase = await ledger.PurchaseSkusAsync(suspendedUser.Id, [101], CancellationToken.None);
        Assert.Equal(CosmeticPurchaseStatus.AccountSuspended, suspendedPurchase.Status);

        var credit1 = await ledger.CreditFromReceiptAsync(
            "stripe", "pi_alice_1", activeUser.Id, "EUR", 500, 500, "cs_alice_1", "topup", CancellationToken.None);
        Assert.Equal(CultCoinCreditStatus.Credited, credit1.Status);
        Assert.Equal(500, credit1.BalanceCoins);

        var dupSame = await ledger.CreditFromReceiptAsync(
            "stripe", "pi_alice_1", activeUser.Id, "EUR", 500, 500, "cs_alice_1", "topup", CancellationToken.None);
        Assert.Equal(CultCoinCreditStatus.AlreadyRecorded, dupSame.Status);
        Assert.Equal(500, dupSame.BalanceCoins);

        var dupOther = await ledger.CreditFromReceiptAsync(
            "stripe", "pi_alice_1", otherUser.Id, "EUR", 500, 500, "cs_alice_1", "topup", CancellationToken.None);
        Assert.Equal(CultCoinCreditStatus.AlreadyRecorded, dupOther.Status);
        Assert.Equal(0, (await ledger.GetWalletAndUnlocksAsync(otherUser.Id, CancellationToken.None)).BalanceCoins);

        // Negative reversal target must be rejected with InvalidRequest.
        var negReversal = await ledger.ProcessReversalAsync(
            "stripe", "pi_alice_1", targetCumulativeRefundedCoins: -100, null, null, "bad", CancellationToken.None);
        Assert.Equal(CultCoinReversalStatus.InvalidRequest, negReversal.Status);

        var badSku = await ledger.PurchaseSkusAsync(activeUser.Id, [999], CancellationToken.None);
        Assert.Equal(CosmeticPurchaseStatus.InvalidSku, badSku.Status);

        var overdraft = await ledger.PurchaseSkusAsync(activeUser.Id, [101, 201, 302], CancellationToken.None);
        Assert.Equal(CosmeticPurchaseStatus.InsufficientBalance, overdraft.Status);
        Assert.Equal(500, overdraft.BalanceCoins);

        var purchase = await ledger.PurchaseSkusAsync(activeUser.Id, [201, 101, 101], CancellationToken.None);
        Assert.Equal(CosmeticPurchaseStatus.Purchased, purchase.Status);
        Assert.Equal(0, purchase.BalanceCoins);
        Assert.Equal([101, 201], purchase.OwnedSkuShortIds);

        await ledger.CreditFromReceiptAsync("stripe", "pi_alice_2", activeUser.Id, "EUR", 500, 500, null, "topup2", CancellationToken.None);
        var dupSku = await ledger.PurchaseSkusAsync(activeUser.Id, [101], CancellationToken.None);
        Assert.Equal(CosmeticPurchaseStatus.AlreadyOwned, dupSku.Status);
        Assert.Equal(500, dupSku.BalanceCoins);

        var allEntries = await db.CultCoinLedgerEntries.AsNoTracking().ToListAsync();
        Assert.NotEmpty(allEntries);
        foreach (var txGroup in allEntries.GroupBy(x => x.TransactionId))
        {
            Assert.Equal(0L, txGroup.Sum(x => x.DeltaCoins));
            Assert.All(txGroup, e => Assert.NotEqual(0L, e.DeltaCoins));
            var distinctUsers = txGroup.Where(x => x.UserAccountId is not null).Select(x => x.UserAccountId!.Value).Distinct().ToList();
            Assert.True(distinctUsers.Count <= 1, "Closed-loop invariant violated: transaction touched multiple users.");
        }
    }

    // -------------------------------------------------------------------------
    // 4. Deterministic newest-first partial & full refund clawback + immediate PoP refresh reflection
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Deterministic_newest_first_partial_and_full_clawback_updates_wallet_and_refreshed_tokens()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (deviceSeed, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string devicePubB64 = Convert.ToBase64String(devicePub);

        await using var db = CreateInMemoryDb();
        var audit = new AuditTrailService(db, clock);
        var ledger = new CultCoinLedgerService(db, audit, clock);
        var keyMaterial = new CosmeticKeyMaterial(
            new CosmeticIssuerOptions
            {
                ActiveKeyId = "k1",
                InlineSeeds = new Dictionary<string, string>(StringComparer.Ordinal) { ["k1"] = Convert.ToBase64String(issuerSeed) },
                ChallengeSecret = "clawback-test-challenge-secret"
            },
            allowInlineSecrets: true);
        var tokens = new CosmeticTokenService(
            db,
            keyMaterial,
            audit,
            clock,
            Options.Create(new BifrostHostOptions { PublicBaseUrl = "https://localhost" }));

        var user = SeedUser(db, "clawback-user", MembershipStatus.Active);
        await db.SaveChangesAsync();

        var bound = await tokens.BindDeviceAndMintDirectAsync(user.Id, devicePubB64, "PC", CancellationToken.None);
        Assert.Equal(CosmeticTokenIssueStatus.Issued, bound.Status);

        await ledger.CreditFromReceiptAsync("stripe", "pi_claw_1", user.Id, "EUR", 1000, 1000, null, "€10 pack", CancellationToken.None);

        Assert.Equal(CosmeticPurchaseStatus.Purchased, (await ledger.PurchaseSkusAsync(user.Id, [101], CancellationToken.None)).Status);

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(CosmeticPurchaseStatus.Purchased, (await ledger.PurchaseSkusAsync(user.Id, [201, 301], CancellationToken.None)).Status);

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(CosmeticPurchaseStatus.Purchased, (await ledger.PurchaseSkusAsync(user.Id, [302, 303], CancellationToken.None)).Status);

        clock.Advance(TimeSpan.FromSeconds(5));
        var partial = await ledger.ProcessReversalAsync(
            "stripe", "pi_claw_1", targetCumulativeRefundedCoins: 350, "dp_1", "needs_response", "partial_refund", CancellationToken.None);
        Assert.Equal(CultCoinReversalStatus.Processed, partial.Status);
        Assert.Equal(350, partial.DebitedCoins);
        Assert.Equal([303, 302], partial.RevokedSkuShortIds);
        Assert.Equal(50, partial.BalanceCoins);

        var repeatPartial = await ledger.ProcessReversalAsync(
            "stripe", "pi_claw_1", targetCumulativeRefundedCoins: 350, "dp_1", "lost", "partial_refund", CancellationToken.None);
        Assert.Equal(CultCoinReversalStatus.NoOp, repeatPartial.Status);
        Assert.Equal(0, repeatPartial.DebitedCoins);
        Assert.Equal(50, repeatPartial.BalanceCoins);

        var chal1 = tokens.IssueRefreshChallenge(devicePubB64);
        Assert.Equal(RefreshChallengeStatus.Issued, chal1.Status);
        byte[] sig1 = CosmeticTokenService.SignPopPayload(CosmeticTokenService.BuildRefreshPopPayload(chal1.Challenge!, devicePub), deviceSeed);
        var refresh1 = await tokens.RefreshTokenAsync(devicePubB64, chal1.Challenge!, Convert.ToBase64String(sig1), CancellationToken.None);
        Assert.Equal(CosmeticTokenIssueStatus.Issued, refresh1.Status);
        Assert.Equal(50, refresh1.BalanceCultCoin);
        var trusted = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["k1"] = issuerPub };
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(
            Convert.FromBase64String(refresh1.TokenBase64!), trusted, out var decoded1, out _));
        Assert.Equal([101, 201, 301], decoded1!.GrantedSkuIds);

        clock.Advance(TimeSpan.FromSeconds(5));
        var full = await ledger.ProcessReversalAsync(
            "stripe", "pi_claw_1", targetCumulativeRefundedCoins: 1000, "dp_1", "lost", "chargeback_full", CancellationToken.None);
        Assert.Equal(CultCoinReversalStatus.Processed, full.Status);
        Assert.Equal(650, full.DebitedCoins);
        Assert.Equal([301, 201, 101], full.RevokedSkuShortIds);
        Assert.Equal(0, full.BalanceCoins);

        var chal2 = tokens.IssueRefreshChallenge(devicePubB64);
        byte[] sig2 = CosmeticTokenService.SignPopPayload(CosmeticTokenService.BuildRefreshPopPayload(chal2.Challenge!, devicePub), deviceSeed);
        var refresh2 = await tokens.RefreshTokenAsync(devicePubB64, chal2.Challenge!, Convert.ToBase64String(sig2), CancellationToken.None);
        Assert.Equal(CosmeticTokenIssueStatus.Issued, refresh2.Status);
        Assert.Equal(0, refresh2.BalanceCultCoin);
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(
            Convert.FromBase64String(refresh2.TokenBase64!), trusted, out var decoded2, out _));
        Assert.Empty(decoded2!.GrantedSkuIds);

        var entries = await db.CultCoinLedgerEntries.AsNoTracking().ToListAsync();
        foreach (var txGroup in entries.GroupBy(x => x.TransactionId))
        {
            Assert.Equal(0L, txGroup.Sum(x => x.DeltaCoins));
        }
    }

    // -------------------------------------------------------------------------
    // 5. Full RFC 8628 device claim -> approve/deny -> PoP exchange -> challenge -> PoP refresh + rate limit & pruning
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Device_claim_and_stateless_PoP_refresh_end_to_end_and_security_refusals()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 14, 0, 0, TimeSpan.Zero));
        var (issuerSeed, issuerPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (deviceSeed, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (wrongSeed, wrongPub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string devicePubB64 = Convert.ToBase64String(devicePub);

        using var factory = new CosmeticsWebFactory(
            activeKeyId: "bifrost-2026-12",
            inlineSeeds: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bifrost-2026-12"] = Convert.ToBase64String(issuerSeed)
            },
            clock: clock);
        using var client = factory.CreateClient();

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var user = SeedUser(db, "pilot-zero", MembershipStatus.Active, displayName: "Pilot Zero", gitHubId: 77701, gitHubLogin: "pilot-zero");
            await db.SaveChangesAsync();
            userId = user.Id;

            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            await ledger.CreditFromReceiptAsync("stripe", "pi_e2e_1", userId, "EUR", 500, 500, null, "pack", CancellationToken.None);
        }

        // Cross-site Origin on /api/cosmetics/purchase must be refused with 403.
        using (var evilReq = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/purchase")
        {
            Content = JsonContent.Create(new { skuShortIds = new ushort[] { 101 } })
        })
        {
            evilReq.Headers.Add("X-Test-GitHub-Id", "77701");
            evilReq.Headers.Add("X-Test-GitHub-Login", "pilot-zero");
            evilReq.Headers.Add("Origin", "https://evil.example");
            var evilResp = await client.SendAsync(evilReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilResp.StatusCode);
        }

        // Valid purchase of SKU 101 (200 CC) -> 300 CC left.
        using (var buyReq = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/purchase")
        {
            Content = JsonContent.Create(new { skuShortIds = new ushort[] { 101 } })
        })
        {
            buyReq.Headers.Add("X-Test-GitHub-Id", "77701");
            buyReq.Headers.Add("X-Test-GitHub-Login", "pilot-zero");
            buyReq.Headers.Add("Origin", "https://localhost");
            var buyResp = await client.SendAsync(buyReq);
            Assert.Equal(HttpStatusCode.OK, buyResp.StatusCode);
            using var buyDoc = JsonDocument.Parse(await buyResp.Content.ReadAsStringAsync());
            Assert.Equal(300, buyDoc.RootElement.GetProperty("balanceCultCoin").GetInt64());
        }

        // Step 1: Device creates claim (anonymous).
        var createResp = await client.PostAsJsonAsync(
            "/api/cosmetics/device-claims",
            new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);
        using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        Guid claimId = createDoc.RootElement.GetProperty("claimId").GetGuid();
        string userCode = createDoc.RootElement.GetProperty("userCode").GetString()!;
        Assert.StartsWith("RTD-", userCode);
        Assert.Contains($"/Cosmetics/Claim?code={userCode}", createDoc.RootElement.GetProperty("verificationUrl").GetString());

        // Step 2: Before approval, valid PoP returns authorization_pending (400).
        byte[] claimPopSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildClaimPopPayload(claimId, devicePub),
            deviceSeed);
        var pendingResp = await client.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claimId}/token",
            new { devicePublicKeyBase64 = devicePubB64, popSignatureBase64 = Convert.ToBase64String(claimPopSig) });
        Assert.Equal(HttpStatusCode.BadRequest, pendingResp.StatusCode);
        Assert.Contains("authorization_pending", await pendingResp.Content.ReadAsStringAsync());

        // Step 3: Approve claim for userId.
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<CosmeticTokenService>();
            var approved = await tokenService.ApproveDeviceClaimAsync(userId, userCode, CancellationToken.None);
            Assert.Equal(DeviceClaimApproveStatus.Approved, approved.Status);
        }

        // Wrong PoP signature refused (401) and does NOT consume the claim.
        byte[] wrongSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildClaimPopPayload(claimId, devicePub),
            wrongSeed);
        var wrongPopResp = await client.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claimId}/token",
            new { devicePublicKeyBase64 = devicePubB64, popSignatureBase64 = Convert.ToBase64String(wrongSig) });
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPopResp.StatusCode);

        // Cross-domain PoP signature refused (401).
        byte[] crossDomainSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildRefreshPopPayload(claimId.ToString("D"), devicePub),
            deviceSeed);
        var crossDomainResp = await client.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claimId}/token",
            new { devicePublicKeyBase64 = devicePubB64, popSignatureBase64 = Convert.ToBase64String(crossDomainSig) });
        Assert.Equal(HttpStatusCode.Unauthorized, crossDomainResp.StatusCode);

        // Step 4: Valid claim PoP exchange returns signed token, balanceCultCoin, and accountName.
        var exchangeResp = await client.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claimId}/token",
            new { devicePublicKeyBase64 = devicePubB64, popSignatureBase64 = Convert.ToBase64String(claimPopSig) });
        Assert.Equal(HttpStatusCode.OK, exchangeResp.StatusCode);
        using var exchangeDoc = JsonDocument.Parse(await exchangeResp.Content.ReadAsStringAsync());
        string token1B64 = exchangeDoc.RootElement.GetProperty("tokenBase64").GetString()!;
        Assert.Equal(300, exchangeDoc.RootElement.GetProperty("balanceCultCoin").GetInt64());
        Assert.Equal("Pilot Zero", exchangeDoc.RootElement.GetProperty("accountName").GetString());

        var trusted = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["bifrost-2026-12"] = issuerPub };
        Assert.True(CosmeticTokenTestCodec.TryDecodeAndVerify(
            Convert.FromBase64String(token1B64), trusted, out var decoded1, out _));
        Assert.Equal(userId.ToString("D"), decoded1!.AccountId);
        Assert.Equal([101], decoded1.GrantedSkuIds);

        // Consumed claim replay refused (409).
        var replayResp = await client.PostAsJsonAsync(
            $"/api/cosmetics/device-claims/{claimId}/token",
            new { devicePublicKeyBase64 = devicePubB64, popSignatureBase64 = Convert.ToBase64String(claimPopSig) });
        Assert.Equal(HttpStatusCode.Conflict, replayResp.StatusCode);

        // Step 5: Stateless refresh challenge -> PoP refresh.
        var chalResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/challenge",
            new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, chalResp.StatusCode);
        using var chalDoc = JsonDocument.Parse(await chalResp.Content.ReadAsStringAsync());
        string challenge = chalDoc.RootElement.GetProperty("challenge").GetString()!;

        byte[] badRefreshSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildClaimPopPayload(claimId, devicePub),
            deviceSeed);
        var badRefreshResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new { devicePublicKeyBase64 = devicePubB64, challenge, popSignatureBase64 = Convert.ToBase64String(badRefreshSig) });
        Assert.Equal(HttpStatusCode.Unauthorized, badRefreshResp.StatusCode);

        clock.Advance(TimeSpan.FromSeconds(15));
        byte[] refreshSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildRefreshPopPayload(challenge, devicePub),
            deviceSeed);
        var refreshResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new { devicePublicKeyBase64 = devicePubB64, challenge, popSignatureBase64 = Convert.ToBase64String(refreshSig) });
        Assert.Equal(HttpStatusCode.OK, refreshResp.StatusCode);
        using var refreshDoc = JsonDocument.Parse(await refreshResp.Content.ReadAsStringAsync());
        Assert.Equal(300, refreshDoc.RootElement.GetProperty("balanceCultCoin").GetInt64());
        Assert.Equal("Pilot Zero", refreshDoc.RootElement.GetProperty("accountName").GetString());

        // Expired challenge (>30s) refused (401).
        clock.Advance(TimeSpan.FromSeconds(20));
        var expiredResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new { devicePublicKeyBase64 = devicePubB64, challenge, popSignatureBase64 = Convert.ToBase64String(refreshSig) });
        Assert.Equal(HttpStatusCode.Unauthorized, expiredResp.StatusCode);

        // Challenge bound to devicePub cannot be used by wrongPub (401).
        var chalForWrong = await client.PostAsJsonAsync(
            "/api/cosmetics/token/challenge",
            new { devicePublicKeyBase64 = devicePubB64 });
        string chal2 = JsonDocument.Parse(await chalForWrong.Content.ReadAsStringAsync()).RootElement.GetProperty("challenge").GetString()!;
        byte[] wrongDeviceSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildRefreshPopPayload(chal2, wrongPub),
            wrongSeed);
        var mismatchResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new { devicePublicKeyBase64 = Convert.ToBase64String(wrongPub), challenge = chal2, popSignatureBase64 = Convert.ToBase64String(wrongDeviceSig) });
        Assert.Equal(HttpStatusCode.Unauthorized, mismatchResp.StatusCode);

        // Suspended account refused on refresh (403).
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var membership = await db.Memberships.SingleAsync(x => x.UserAccountId == userId);
            membership.Status = MembershipStatus.Suspended;
            await db.SaveChangesAsync();
        }

        byte[] suspRefreshSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildRefreshPopPayload(chal2, devicePub),
            deviceSeed);
        var suspResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new { devicePublicKeyBase64 = devicePubB64, challenge = chal2, popSignatureBase64 = Convert.ToBase64String(suspRefreshSig) });
        Assert.Equal(HttpStatusCode.Forbidden, suspResp.StatusCode);

        // Unsuspend and revoke device binding -> refresh refused (404).
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var membership = await db.Memberships.SingleAsync(x => x.UserAccountId == userId);
            membership.Status = MembershipStatus.Active;
            var binding = await db.CosmeticDeviceBindings.SingleAsync(x => x.UserAccountId == userId && x.RevokedAtUtc == null);
            binding.RevokedAtUtc = clock.GetUtcNow();
            await db.SaveChangesAsync();
        }

        var revokedResp = await client.PostAsJsonAsync(
            "/api/cosmetics/token/refresh",
            new { devicePublicKeyBase64 = devicePubB64, challenge = chal2, popSignatureBase64 = Convert.ToBase64String(suspRefreshSig) });
        Assert.Equal(HttpStatusCode.NotFound, revokedResp.StatusCode);
    }

    [Fact]
    public async Task DenyDeviceClaim_refuses_token_exchange_and_CreateDeviceClaim_prunes_expired_unapproved_claims()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 15, 0, 0, TimeSpan.Zero));
        var (issuerSeed, _) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (deviceSeed, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string devicePubB64 = Convert.ToBase64String(devicePub);

        await using var db = CreateInMemoryDb();
        var audit = new AuditTrailService(db, clock);
        var keyMaterial = new CosmeticKeyMaterial(
            new CosmeticIssuerOptions
            {
                ActiveKeyId = "k1",
                InlineSeeds = new Dictionary<string, string>(StringComparer.Ordinal) { ["k1"] = Convert.ToBase64String(issuerSeed) },
                ChallengeSecret = "deny-prune-test-secret"
            },
            allowInlineSecrets: true);
        var tokens = new CosmeticTokenService(
            db,
            keyMaterial,
            audit,
            clock,
            Options.Create(new BifrostHostOptions { PublicBaseUrl = "https://localhost" }));

        var user = SeedUser(db, "deny-user", MembershipStatus.Active);
        await db.SaveChangesAsync();

        // Create an unapproved claim, let it expire, then create another -> expired claim is pruned!
        var expiredClaim = await tokens.CreateDeviceClaimAsync(devicePubB64, CancellationToken.None);
        Assert.Equal(DeviceClaimCreateStatus.Created, expiredClaim.Status);

        clock.Advance(CosmeticTokenService.ClaimLifetime + TimeSpan.FromSeconds(1));

        var liveClaim = await tokens.CreateDeviceClaimAsync(devicePubB64, CancellationToken.None);
        Assert.Equal(DeviceClaimCreateStatus.Created, liveClaim.Status);
        Assert.False(await db.CosmeticDeviceClaims.AnyAsync(x => x.Id == expiredClaim.ClaimId!.Value));
        Assert.True(await db.CosmeticDeviceClaims.AnyAsync(x => x.Id == liveClaim.ClaimId!.Value));

        // Deny the live claim and confirm token exchange is rejected with Denied.
        var denied = await tokens.DenyDeviceClaimAsync(user.Id, liveClaim.UserCode, CancellationToken.None);
        Assert.Equal(DeviceClaimDenyStatus.Denied, denied.Status);

        byte[] popSig = CosmeticTokenService.SignPopPayload(
            CosmeticTokenService.BuildClaimPopPayload(liveClaim.ClaimId!.Value, devicePub),
            deviceSeed);
        var exchanged = await tokens.ExchangeApprovedClaimForTokenAsync(
            liveClaim.ClaimId.Value,
            devicePubB64,
            Convert.ToBase64String(popSig),
            CancellationToken.None);
        Assert.Equal(CosmeticTokenIssueStatus.Denied, exchanged.Status);
    }

    [Fact]
    public async Task Anonymous_cosmetic_endpoints_enforce_rate_limit_with_429()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 16, 16, 0, 0, TimeSpan.Zero));
        var (issuerSeed, _) = CosmeticTokenTestCodec.GenerateKeyPair();
        var (_, devicePub) = CosmeticTokenTestCodec.GenerateKeyPair();
        string devicePubB64 = Convert.ToBase64String(devicePub);

        using var factory = new CosmeticsWebFactory(
            activeKeyId: "k1",
            inlineSeeds: new Dictionary<string, string>(StringComparer.Ordinal) { ["k1"] = Convert.ToBase64String(issuerSeed) },
            clock: clock,
            rateLimitPermits: 2);
        using var client = factory.CreateClient();

        var first = await client.PostAsJsonAsync("/api/cosmetics/token/challenge", new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await client.PostAsJsonAsync("/api/cosmetics/device-claims", new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        // 3rd request in the same window must be refused with 429 + Retry-After.
        var third = await client.PostAsJsonAsync("/api/cosmetics/token/challenge", new { devicePublicKeyBase64 = devicePubB64 });
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.True(third.Headers.Contains("Retry-After"));
    }

    // -------------------------------------------------------------------------
    // 6. Official Itch.io Server-Side API v2 download-key claim tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Itch_v2_download_key_claim_handles_eur_usd_thousands_comma_decimal_bundle_promo_unlinked_auth_errors_duplicates_and_refunded()
    {
        var downloadKeyPayloads = new Dictionary<string, (HttpStatusCode Status, string Body)>(StringComparer.Ordinal)
        {
            ["key-eur-10"] = (HttpStatusCode.OK, """{"download_key":{"id":9001,"key":"key-eur-10","game_id":424242,"purchase_id":11501,"owner":{"id":46501,"username":"alice"}}}"""),
            ["key-usd-10"] = (HttpStatusCode.OK, """{"download_key":{"id":9002,"key":"key-usd-10","game_id":424242,"purchase_id":11502,"owner":{"id":46502,"username":"bob"}}}"""),
            ["key-usd-big"] = (HttpStatusCode.OK, """{"download_key":{"id":9006,"key":"key-usd-big","game_id":424242,"purchase_id":11506,"owner":{"id":46506,"username":"whale"}}}"""),
            ["key-refunded"] = (HttpStatusCode.OK, """{"download_key":{"id":9003,"key":"key-refunded","game_id":424242,"purchase_id":11503,"owner":{"id":46503,"username":"charlie"}}}"""),
            ["key-zero"] = (HttpStatusCode.OK, """{"download_key":{"id":9004,"key":"key-zero","game_id":424242,"purchase_id":11504,"owner":{"id":46504,"username":"dave"}}}"""),
            ["key-unlinked"] = (HttpStatusCode.OK, """{"download_key":{"id":9005,"key":"key-unlinked","game_id":424242}}"""),
            ["key-promo-no-purchase-id"] = (HttpStatusCode.OK, """{"download_key":{"id":9007,"key":"key-promo-no-purchase-id","game_id":424242,"owner":{"id":46501,"username":"alice"}}}"""),
            ["key-comma-eur"] = (HttpStatusCode.OK, """{"download_key":{"id":9008,"key":"key-comma-eur","game_id":424242,"purchase_id":11508,"owner":{"id":46508,"username":"eu-comma"}}}"""),
            ["key-comma-usd"] = (HttpStatusCode.OK, """{"download_key":{"id":9009,"key":"key-comma-usd","game_id":424242,"purchase_id":11509,"owner":{"id":46509,"username":"us-comma"}}}"""),
            ["key-bundle"] = (HttpStatusCode.OK, """{"download_key":{"id":9010,"key":"key-bundle","game_id":424242,"purchase_id":11510,"owner":{"id":46510,"username":"bundler"}}}"""),
            ["key-auth-err"] = (HttpStatusCode.OK, """{"errors":["invalid key"]}"""),
            ["key-http-401"] = (HttpStatusCode.Unauthorized, """{"errors":["invalid api key"]}""")
        };

        var purchasesByUserId = new Dictionary<string, (HttpStatusCode Status, string Body)>(StringComparer.Ordinal)
        {
            ["46501"] = (HttpStatusCode.OK, """{"purchases":[{"id":11501,"created_at":"2026-12-16 12:00:00","currency":"EUR","price":"€10.00","status":"complete","game_id":424242}]}"""),
            ["46502"] = (HttpStatusCode.OK, """{"purchases":[{"id":11502,"created_at":"2026-12-16 12:00:00","currency":"USD","price":"$10.00","status":"complete","game_id":424242}]}"""),
            ["46506"] = (HttpStatusCode.OK, """{"purchases":[{"id":11506,"created_at":"2026-12-16 12:00:00","currency":"USD","price":"$1,234.50","status":"complete","game_id":424242}]}"""),
            ["46503"] = (HttpStatusCode.OK, """{"purchases":[{"id":11503,"created_at":"2026-12-16 12:00:00","currency":"EUR","price":"€10.00","status":"refunded","game_id":424242}]}"""),
            ["46504"] = (HttpStatusCode.OK, """{"purchases":[{"id":11504,"created_at":"2026-12-16 12:00:00","currency":"EUR","price":"€0.00","status":"complete","game_id":424242}]}"""),
            ["46508"] = (HttpStatusCode.OK, """{"purchases":[{"id":11508,"created_at":"2026-12-16 12:00:00","currency":"EUR","price":"€10,50","status":"complete","game_id":424242}]}"""),
            ["46509"] = (HttpStatusCode.OK, """{"purchases":[{"id":11509,"created_at":"2026-12-16 12:00:00","currency":"USD","price":"$1,23","status":"complete","game_id":424242}]}"""),
            ["46510"] = (HttpStatusCode.OK, """{"purchases":[{"id":11510,"created_at":"2026-12-16 12:00:00","currency":"USD","price":"$25.00","status":"complete","game_id":[424242,999999]}]}""")
        };

        var (issuerSeed, _) = CosmeticTokenTestCodec.GenerateKeyPair();
        using var factory = new CosmeticsWebFactory(
            activeKeyId: "k1",
            inlineSeeds: new Dictionary<string, string>(StringComparer.Ordinal) { ["k1"] = Convert.ToBase64String(issuerSeed) },
            itchHandler: new FakeItchV2Handler("test-itch-api-key", "424242", downloadKeyPayloads, purchasesByUserId),
            usdToEurRate: 0.92m);
        using var client = factory.CreateClient();

        Guid bobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            SeedUser(db, "itch-alice", MembershipStatus.Active, gitHubId: 88801, gitHubLogin: "itch-alice");
            var bob = SeedUser(db, "itch-bob", MembershipStatus.Active, gitHubId: 88802, gitHubLogin: "itch-bob");
            await db.SaveChangesAsync();
            bobId = bob.Id;
        }

        // 1. EUR exact 1:1 ("€10.00" -> 1000 CC) via purchase_id lookup.
        using (var req = MakeItchClaimRequest("key-eur-10", "88801", "itch-alice"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("11501", doc.RootElement.GetProperty("purchaseId").GetString());
            Assert.Equal(1000, doc.RootElement.GetProperty("creditedCultCoin").GetInt64());
            Assert.Equal(1000, doc.RootElement.GetProperty("balanceCultCoin").GetInt64());
            Assert.Equal("EUR", doc.RootElement.GetProperty("sourceCurrency").GetString());
        }

        // 2. Duplicate claim by SAME user -> 409 Conflict.
        using (var req = MakeItchClaimRequest("key-eur-10", "88801", "itch-alice"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        }

        // 3. Duplicate claim by DIFFERENT user -> 409 Conflict (Bob stays at 0 CC).
        using (var req = MakeItchClaimRequest("key-eur-10", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        }

        // 4. Giveaway/promo key omitting purchase_id (even when owner has paid purchases) -> 400 unlinked_download_key, 0 CC!
        using (var req = MakeItchClaimRequest("key-promo-no-purchase-id", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Contains("unlinked_download_key", await resp.Content.ReadAsStringAsync());
        }

        // 5. Comma-decimal prices ("€10,50" and "$1,23") MUST be rejected (400, 0 CC — never 100x overcredit!).
        using (var req = MakeItchClaimRequest("key-comma-eur", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        using (var req = MakeItchClaimRequest("key-comma-usd", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // 6. Multi-game bundle purchase ("game_id": [424242, 999999]) MUST be rejected (400, 0 CC!).
        using (var req = MakeItchClaimRequest("key-bundle", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // Verify Bob's wallet is still strictly 0 CC after all rejected claims!
        using (var scope = factory.Services.CreateScope())
        {
            var ledger = scope.ServiceProvider.GetRequiredService<CultCoinLedgerService>();
            Assert.Equal(0L, (await ledger.GetWalletAndUnlocksAsync(bobId, CancellationToken.None)).BalanceCoins);
        }

        // 7. USD -> EUR conversion ("$10.00" * 0.92 = 920 CC) with linked purchase_id.
        using (var req = MakeItchClaimRequest("key-usd-10", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("11502", doc.RootElement.GetProperty("purchaseId").GetString());
            Assert.Equal(920, doc.RootElement.GetProperty("creditedCultCoin").GetInt64());
            Assert.Equal(920, doc.RootElement.GetProperty("balanceCultCoin").GetInt64());
            Assert.Equal("USD", doc.RootElement.GetProperty("sourceCurrency").GetString());
        }

        // 8. Valid thousands separator ("$1,234.50" -> 123450 * 0.92 = 113574 CC).
        using (var req = MakeItchClaimRequest("key-usd-big", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal(113574, doc.RootElement.GetProperty("creditedCultCoin").GetInt64());
        }

        // 9. Unlinked download key (missing owner.id) -> 400 Bad Request (unlinked_download_key).
        using (var req = MakeItchClaimRequest("key-unlinked", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Contains("unlinked_download_key", await resp.Content.ReadAsStringAsync());
        }

        // 10. Upstream server auth errors ({"errors":["invalid key"]} & HTTP 401) -> 502 Bad Gateway.
        using (var req = MakeItchClaimRequest("key-auth-err", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        }

        using (var req = MakeItchClaimRequest("key-http-401", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        }

        // 11. Refunded purchase -> 409 Conflict.
        using (var req = MakeItchClaimRequest("key-refunded", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        }

        // 12. Zero price -> 400 Bad Request.
        using (var req = MakeItchClaimRequest("key-zero", "88802", "itch-bob"))
        {
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
    }

    // -------------------------------------------------------------------------
    // 7. TierSnapshotKind.User voting-weight guard regression test
    // -------------------------------------------------------------------------

    [Fact]
    public void TierSnapshotKind_User_never_contributes_voting_weight()
    {
        var activeWithUserOnly = new Membership
        {
            Status = MembershipStatus.Active,
            TierSnapshots =
            [
                new TierSnapshot { Kind = TierSnapshotKind.User, Weight = 10m, IsCurrent = true }
            ]
        };
        Assert.Equal(1m, activeWithUserOnly.EffectiveVotingWeight);

        var activeWithPatronContributorAndUser = new Membership
        {
            Status = MembershipStatus.Active,
            TierSnapshots =
            [
                new TierSnapshot { Kind = TierSnapshotKind.Patron, Weight = 2m, IsCurrent = true },
                new TierSnapshot { Kind = TierSnapshotKind.Contributor, Weight = 3m, IsCurrent = true },
                new TierSnapshot { Kind = TierSnapshotKind.User, Weight = 50m, IsCurrent = true }
            ]
        };
        Assert.Equal(5m, activeWithPatronContributorAndUser.EffectiveVotingWeight);

        var nonActiveWithUser = new Membership
        {
            Status = MembershipStatus.Authenticated,
            TierSnapshots =
            [
                new TierSnapshot { Kind = TierSnapshotKind.User, Weight = 10m, IsCurrent = true }
            ]
        };
        Assert.Equal(0m, nonActiveWithUser.EffectiveVotingWeight);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static HttpRequestMessage MakeItchClaimRequest(string downloadKey, string gitHubId, string gitHubLogin)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/cosmetics/itch/claim")
        {
            Content = JsonContent.Create(new { downloadKey }, options: WebJson)
        };
        req.Headers.Add("X-Test-GitHub-Id", gitHubId);
        req.Headers.Add("X-Test-GitHub-Login", gitHubLogin);
        req.Headers.Add("Origin", "https://localhost");
        return req;
    }

    private static BifrostDbContext CreateInMemoryDb() =>
        new(new DbContextOptionsBuilder<BifrostDbContext>()
            .UseInMemoryDatabase($"cultcoin-tests-{Guid.NewGuid():N}")
            .Options);

    private static UserAccount SeedUser(
        BifrostDbContext db,
        string identity,
        MembershipStatus status,
        string? displayName = null,
        long? gitHubId = null,
        string? gitHubLogin = null)
    {
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            BifrostIdentity = identity,
            NormalizedBifrostIdentity = identity.ToLowerInvariant(),
            GitHubUserId = gitHubId,
            GitHubLogin = gitHubLogin ?? string.Empty,
            NormalizedGitHubLogin = (gitHubLogin ?? string.Empty).ToLowerInvariant(),
            DisplayName = displayName ?? identity,
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            MemberProfile = new MemberProfile
            {
                Nickname = displayName ?? identity,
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

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Bifrost.Web.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CosmeticsWebFactory(
        string activeKeyId,
        Dictionary<string, string> inlineSeeds,
        decimal eurToUsdRate = 1.08m,
        decimal usdToEurRate = 0.92m,
        ManualClock? clock = null,
        HttpMessageHandler? itchHandler = null,
        int rateLimitPermits = 1000) : TestWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["CosmeticIssuer:ActiveKeyId"] = activeKeyId,
                    ["CosmeticIssuer:ChallengeSecret"] = "test-cosmetic-challenge-secret-123456",
                    ["CosmeticIssuer:EurToUsdDisplayRate"] = eurToUsdRate.ToString(CultureInfo.InvariantCulture),
                    ["CosmeticIssuer:UsdToEurConversionRate"] = usdToEurRate.ToString(CultureInfo.InvariantCulture),
                    ["CosmeticIssuer:Limits:PerAddressPermits"] = rateLimitPermits.ToString(CultureInfo.InvariantCulture)
                };
                foreach (var kv in inlineSeeds)
                {
                    settings[$"CosmeticIssuer:InlineSeeds:{kv.Key}"] = kv.Value;
                }

                if (itchHandler is not null)
                {
                    settings["Itch:ApiKey"] = "test-itch-api-key";
                    settings["Itch:GameId"] = "424242";
                    settings["Itch:ApiBaseUrl"] = "https://api.itch.test";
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

    private sealed class FakeItchV2Handler(
        string expectedBearerToken,
        string expectedGameId,
        IReadOnlyDictionary<string, (HttpStatusCode Status, string Body)> downloadKeys,
        IReadOnlyDictionary<string, (HttpStatusCode Status, string Body)> purchasesByUserId) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization?.Scheme != "Bearer" ||
                !string.Equals(request.Headers.Authorization.Parameter, expectedBearerToken, StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"errors":["invalid key"]}""", Encoding.UTF8, "application/json")
                });
            }

            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri?.Query ?? string.Empty);

            if (string.Equals(path, $"/games/{expectedGameId}/download_keys", StringComparison.Ordinal))
            {
                string key = query.TryGetValue("download_key", out var values) ? values.ToString() : string.Empty;
                if (downloadKeys.TryGetValue(key, out var reply))
                {
                    return Task.FromResult(new HttpResponseMessage(reply.Status)
                    {
                        Content = new StringContent(reply.Body, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"errors":["invalid download key"]}""", Encoding.UTF8, "application/json")
                });
            }

            if (string.Equals(path, $"/games/{expectedGameId}/purchases", StringComparison.Ordinal))
            {
                string userId = query.TryGetValue("user_id", out var values) ? values.ToString() : string.Empty;
                if (purchasesByUserId.TryGetValue(userId, out var reply))
                {
                    return Task.FromResult(new HttpResponseMessage(reply.Status)
                    {
                        Content = new StringContent(reply.Body, Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"purchases":[]}""", Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"errors":["not found"]}""", Encoding.UTF8, "application/json")
            });
        }
    }
}
