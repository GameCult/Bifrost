using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Patronage;
using Bifrost.Web.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bifrost.Web.Tests;

public sealed class InternalChatEntitlementUnconfiguredTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    [Fact]
    public async Task Unconfigured_token_path_leaves_internal_entitlements_unmapped_with_404()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        using var response = await client.GetAsync("/internal/chat/entitlements/someone");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

public sealed class InternalChatEntitlementTests : IDisposable
{
    private readonly string _tokenDir;
    private readonly string _tokenPath;
    private readonly string _token;
    private readonly ConfiguredFactory _factory;

    public InternalChatEntitlementTests()
    {
        _tokenDir = Path.Combine(Path.GetTempPath(), "bifrost-internal-chat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tokenDir);
        _tokenPath = Path.Combine(_tokenDir, "internal-chat.token");
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        File.WriteAllText(_tokenPath, _token + "\n");
        _factory = new ConfiguredFactory(_tokenPath);
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_tokenDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private HttpClient Client() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        BaseAddress = new Uri("https://localhost")
    });

    [Fact]
    public async Task Bearer_auth_and_lookup_responses_are_strict_and_never_cached()
    {
        using var client = Client();

        // Missing Authorization -> 401 + WWW-Authenticate: Bearer + no-store
        using var missing = await client.GetAsync("/internal/chat/entitlements/nobody");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("Bearer", Assert.Single(missing.Headers.GetValues("WWW-Authenticate")));
        Assert.Contains("no-store", missing.Headers.CacheControl?.ToString());

        // Wrong / differing-length / lowercase-scheme bearer tokens -> 401
        foreach (var header in new[]
        {
            "Bearer wrong-secret",
            "Bearer x",
            $"Bearer {_token}extra",
            "Bearer ",
            $"bearer {_token}"
        })
        {
            using var badReq = new HttpRequestMessage(HttpMethod.Get, "/internal/chat/entitlements/nobody");
            badReq.Headers.TryAddWithoutValidation("Authorization", header);
            using var bad = await client.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            Assert.Equal("Bearer", Assert.Single(bad.Headers.GetValues("WWW-Authenticate")));
            Assert.Contains("no-store", bad.Headers.CacheControl?.ToString());
        }

        // Unknown localpart -> 404 + no-store
        using var unknownReq = new HttpRequestMessage(HttpMethod.Get, "/internal/chat/entitlements/does-not-exist");
        unknownReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var unknown = await client.SendAsync(unknownReq);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("no-store", unknown.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Uppercase_localpart_lookup_normalizes_and_returns_canonical_lowercase_localpart()
    {
        var accountId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.UserAccounts.Add(new UserAccount
            {
                Id = accountId,
                BifrostIdentity = "CaseUser",
                NormalizedBifrostIdentity = "caseuser",
                DisplayName = "Case User",
                ChatInvitedAtUtc = now,
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Authenticated,
                    CreatedAtUtc = now
                }
            });
            await db.SaveChangesAsync();
        }

        using var client = Client();
        var payload = await GetEntitlementAsync(client, "CASEUSER");
        Assert.Equal(accountId.ToString("D"), payload.GetProperty("accountId").GetString());
        Assert.Equal("caseuser", payload.GetProperty("localpart").GetString());
        Assert.True(payload.GetProperty("unscopedChatInvite").GetBoolean());
        Assert.True(payload.GetProperty("canChat").GetBoolean());
        Assert.False(payload.GetProperty("scopedOnly").GetBoolean());
    }

    [Fact]
    public async Task In_place_patron_upgrade_promotes_scoped_rtd_account_on_same_account_id_and_localpart()
    {
        var accountId = Guid.NewGuid();
        var localpart = $"rtd-patron-{Guid.NewGuid():N}"[..24];
        var now = DateTimeOffset.UtcNow;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.UserAccounts.Add(new UserAccount
            {
                Id = accountId,
                BifrostIdentity = localpart,
                NormalizedBifrostIdentity = localpart,
                DisplayName = "RTD Upgrade Test",
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Authenticated,
                    CreatedAtUtc = now
                }
            });
            db.ChatRoomGrants.Add(new ChatRoomGrant
            {
                UserAccountId = accountId,
                RoomAlias = "rtd",
                GrantedAtUtc = now
            });
            await db.SaveChangesAsync();
        }

        using var client = Client();

        // Initially scoped-only #rtd
        var before = await GetEntitlementAsync(client, localpart);
        Assert.Equal(["accountId", "canChat", "estates", "localpart", "rooms", "scopedOnly", "status", "unscopedChatInvite"],
            before.EnumerateObject().Select(x => x.Name).Order().ToArray());
        Assert.Equal(accountId.ToString("D"), before.GetProperty("accountId").GetString());
        Assert.Equal(localpart, before.GetProperty("localpart").GetString());
        Assert.Equal("active", before.GetProperty("status").GetString());
        Assert.Empty(before.GetProperty("estates").EnumerateArray().ToArray());
        Assert.False(before.GetProperty("unscopedChatInvite").GetBoolean());
        Assert.Equal(["rtd"], before.GetProperty("rooms").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(before.GetProperty("canChat").GetBoolean());
        Assert.True(before.GetProperty("scopedOnly").GetBoolean());

        // Record Patron support -> PatronageService creates a current Patron TierSnapshot in place.
        using (var scope = _factory.Services.CreateScope())
        {
            var patronage = scope.ServiceProvider.GetRequiredService<PatronageService>();
            await patronage.RecordSupportEventAsync(
                actorUserAccountId: null,
                userAccountId: accountId,
                kind: PatronSupportEventKind.RecurringSupportSnapshot,
                amount: 10m,
                currencyCode: "USD",
                externalSupportId: "sup-" + Guid.NewGuid().ToString("N"),
                provider: ExternalPatronProvider.Stripe,
                providerEventId: "evt-" + Guid.NewGuid().ToString("N"),
                providerPayerId: "cus_test",
                providerSubscriptionId: "sub_test",
                supportedAtUtc: now,
                isCurrentRecurringSupport: true,
                notes: "Upgrade test",
                cancellationToken: CancellationToken.None);
        }

        var after = await GetEntitlementAsync(client, localpart);
        Assert.Equal(accountId.ToString("D"), after.GetProperty("accountId").GetString());
        Assert.Equal(localpart, after.GetProperty("localpart").GetString());
        Assert.Equal("active", after.GetProperty("status").GetString());
        Assert.Equal(["patron"], after.GetProperty("estates").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.False(after.GetProperty("unscopedChatInvite").GetBoolean());
        Assert.Equal(["rtd"], after.GetProperty("rooms").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(after.GetProperty("canChat").GetBoolean());
        Assert.False(after.GetProperty("scopedOnly").GetBoolean());
    }

    [Fact]
    public async Task Suspended_account_reports_suspended_and_zero_entitlements()
    {
        var accountId = Guid.NewGuid();
        var localpart = $"suspended-{Guid.NewGuid():N}"[..24];
        var now = DateTimeOffset.UtcNow;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.UserAccounts.Add(new UserAccount
            {
                Id = accountId,
                BifrostIdentity = localpart,
                NormalizedBifrostIdentity = localpart,
                DisplayName = "Suspended User",
                ChatInvitedAtUtc = now,
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Suspended,
                    CreatedAtUtc = now,
                    TierSnapshots =
                    [
                        new TierSnapshot
                        {
                            Kind = TierSnapshotKind.Patron,
                            Label = "Patron",
                            Weight = 1m,
                            IsCurrent = true,
                            EffectiveFromUtc = now,
                            CapturedAtUtc = now
                        }
                    ]
                }
            });
            db.ChatRoomGrants.Add(new ChatRoomGrant
            {
                UserAccountId = accountId,
                RoomAlias = "rtd",
                GrantedAtUtc = now
            });
            await db.SaveChangesAsync();
        }

        using var client = Client();
        var payload = await GetEntitlementAsync(client, localpart);
        Assert.Equal(accountId.ToString("D"), payload.GetProperty("accountId").GetString());
        Assert.Equal(localpart, payload.GetProperty("localpart").GetString());
        Assert.Equal("suspended", payload.GetProperty("status").GetString());
        Assert.Empty(payload.GetProperty("estates").EnumerateArray().ToArray());
        Assert.False(payload.GetProperty("unscopedChatInvite").GetBoolean());
        Assert.Empty(payload.GetProperty("rooms").EnumerateArray().ToArray());
        Assert.False(payload.GetProperty("canChat").GetBoolean());
        Assert.False(payload.GetProperty("scopedOnly").GetBoolean());
    }

    private async Task<JsonElement> GetEntitlementAsync(HttpClient client, string localpart)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/internal/chat/entitlements/{localpart}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("no-store", res.Headers.CacheControl?.ToString());
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private sealed class ConfiguredFactory(string tokenPath) : TestWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Bifrost:InternalChat:TokenPath", tokenPath);
        }
    }
}

public sealed class InternalChatStartupFailureTests
{
    [Fact]
    public void Missing_or_empty_token_path_stops_startup_naming_option_and_path()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bifrost-internal-chat-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var missingPath = Path.Combine(dir, "missing.token");
            using var missingFactory = new BadTokenFactory(missingPath);
            var missingEx = Assert.ThrowsAny<Exception>(() => missingFactory.CreateClient());
            Assert.Contains("Bifrost:InternalChat:TokenPath", missingEx.ToString());
            Assert.Contains("missing.token", missingEx.ToString());

            var emptyPath = Path.Combine(dir, "empty.token");
            File.WriteAllText(emptyPath, "   \n");
            using var emptyFactory = new BadTokenFactory(emptyPath);
            var emptyEx = Assert.ThrowsAny<Exception>(() => emptyFactory.CreateClient());
            Assert.Contains("Bifrost:InternalChat:TokenPath", emptyEx.ToString());
            Assert.Contains("empty.token", emptyEx.ToString());

            using var dirFactory = new BadTokenFactory(dir);
            var dirEx = Assert.ThrowsAny<Exception>(() => dirFactory.CreateClient());
            Assert.Contains("Bifrost:InternalChat:TokenPath", dirEx.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative/path")]
    [InlineData("not a valid uri")]
    public void Invalid_chat_base_url_stops_startup_naming_option(string badUrl)
    {
        using var factory = new BadChatBaseUrlFactory(badUrl);
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Bifrost:InternalChat:ChatBaseUrl", ex.ToString());
    }

    private sealed class BadTokenFactory(string tokenPath) : TestWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Bifrost:InternalChat:TokenPath", tokenPath);
        }
    }

    private sealed class BadChatBaseUrlFactory(string chatBaseUrl) : TestWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Bifrost:InternalChat:ChatBaseUrl", chatBaseUrl);
        }
    }
}
