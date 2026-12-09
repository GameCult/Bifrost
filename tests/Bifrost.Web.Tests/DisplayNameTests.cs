using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Invites;
using Bifrost.Web.Features.Membership;
using Bifrost.Web.Features.Registration;
using Bifrost.Web.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Bifrost.Web.Tests;

public sealed class DisplayNameTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static readonly Regex AntiforgeryTokenRegex = new(
        "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"",
        RegexOptions.Compiled);

    private sealed class HeimdallOidcHost : IDisposable
    {
        public HeimdallHost HeimdallHost { get; } = new(realSessions: true);

        public OidcTestKit Kit { get; } = new();

        public WebApplicationFactory<Program> App { get; }

        public HeimdallOidcHost()
        {
            App = HeimdallHost.WithWebHostBuilder(builder =>
            {
                foreach (var (key, value) in Kit.Configuration)
                {
                    builder.UseSetting(key, value);
                }
            });
        }

        public IServiceProvider Services => App.Services;

        public TestClock Clock => HeimdallHost.Clock;

        public FakeHeimdall Heimdall => HeimdallHost.Heimdall;

        public string Token(string accountId, string? displayName = "Genuine Name") =>
            HeimdallHost.Token(accountId, displayName: displayName);

        public string CodeFor(StartedAttempt attempt, string accountId, string accessToken, string returnTo) =>
            HeimdallHost.CodeFor(attempt, accountId, accessToken: accessToken, returnTo: returnTo);

        public async Task<T> Db<T>(Func<BifrostDbContext, Task<T>> query)
        {
            using var scope = App.Services.CreateScope();
            return await query(scope.ServiceProvider.GetRequiredService<BifrostDbContext>());
        }

        public Task<UserAccount?> Account(string heimdallAccountId) =>
            Db(db => db.UserAccounts
                .Include(x => x.Membership!).ThenInclude(x => x.RoleAssignments)
                .SingleOrDefaultAsync(x => x.HeimdallAccountId == heimdallAccountId));

        public void Dispose()
        {
            App.Dispose();
            HeimdallHost.Dispose();
            Kit.Dispose();
        }
    }

    private static HttpClient CookieClient(WebApplicationFactory<Program> appFactory, string? bifrostIdentity = null, bool anonymous = false)
    {
        var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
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
        var match = AntiforgeryTokenRegex.Match(html);
        Assert.True(match.Success, "Missing __RequestVerificationToken in HTML.");
        return match.Groups[1].Value;
    }

    private static async Task<string> FetchOidcUserInfoNameAsync(
        HttpClient authedClient,
        HttpClient bareClient,
        OidcTestKit kit)
    {
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        var state = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authPath = "/connect/authorize?response_type=code" +
            $"&client_id={Uri.EscapeDataString(OidcTestKit.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(OidcTestKit.RedirectUri)}" +
            "&scope=openid%20profile" +
            $"&state={state}&nonce={nonce}&code_challenge={challenge}&code_challenge_method=S256";

        var authResponse = await authedClient.GetAsync(authPath);
        for (var hops = 0; hops < 4 && authResponse.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found; hops++)
        {
            var next = authResponse.Headers.Location!;
            if (next.GetLeftPart(UriPartial.Path).StartsWith(OidcTestKit.RedirectUri, StringComparison.Ordinal))
            {
                break;
            }

            authResponse.Dispose();
            authResponse = await authedClient.GetAsync(next.IsAbsoluteUri ? next.PathAndQuery : next.OriginalString);
        }

        Assert.NotNull(authResponse.Headers.Location);
        Assert.StartsWith(OidcTestKit.RedirectUri, authResponse.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var code = QueryHelpers.ParseQuery(authResponse.Headers.Location.Query)["code"].ToString();
        authResponse.Dispose();
        Assert.False(string.IsNullOrEmpty(code));

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "/connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = OidcTestKit.RedirectUri,
                ["code_verifier"] = verifier
            })
        };
        tokenRequest.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{OidcTestKit.ClientId}:{kit.ClientSecret}")));
        using var tokenResponse = await bareClient.SendAsync(tokenRequest);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var accessToken = tokens.GetProperty("access_token").GetString()!;

        using var userInfoReq = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        userInfoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var userInfoRes = await bareClient.SendAsync(userInfoReq);
        Assert.Equal(HttpStatusCode.OK, userInfoRes.StatusCode);
        var userInfo = await userInfoRes.Content.ReadFromJsonAsync<JsonElement>();
        return userInfo.GetProperty("name").GetString()!;
    }

    private static async Task SignInWithHeimdallAsync(
        HeimdallOidcHost host,
        HttpClient client,
        string heimdallAccountId,
        string claimDisplayName,
        string? inviteToken = null)
    {
        if (inviteToken is not null)
        {
            using var opened = await client.OpenInviteAsync(inviteToken);
            Assert.Equal(HttpStatusCode.Redirect, opened.StatusCode);
        }

        using var startRes = await client.GetAsync("/auth/heimdall/discord?returnUrl=%2FMembership%2FStatus");
        Assert.Equal(HttpStatusCode.Redirect, startRes.StatusCode);
        var returnTo = JsonDocument.Parse(host.Heimdall.StartBodies[^1]).RootElement.GetProperty("returnTo").GetString()!;
        var nonce = QueryHelpers.ParseQuery(new Uri(returnTo).Query)["attempt"].ToString();
        var accessToken = host.Token(heimdallAccountId, displayName: claimDisplayName);
        var code = host.CodeFor(
            new StartedAttempt(nonce, null, null, returnTo, startRes),
            heimdallAccountId,
            accessToken: accessToken,
            returnTo: returnTo);

        using var done = await client.PostAsync("/auth/heimdall/complete", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["attempt"] = nonce,
            ["code"] = code
        }));
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal("/Membership/Status", done.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Heimdall_relogin_preserves_custom_display_name_and_nickname_and_serves_it_over_oidc()
    {
        using var host = new HeimdallOidcHost();
        var heimdallId = HeimdallShapes.NewAccountId();
        string inviteToken;
        using (var scope = host.Services.CreateScope())
        {
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await invites.MintAsync(Guid.NewGuid(), "heimdall rename", CancellationToken.None);
            inviteToken = minted;
        }

        using var client = CookieClient(host.App);
        await SignInWithHeimdallAsync(host, client, heimdallId, "Old Legal Name", inviteToken);

        var account = await host.Account(heimdallId);
        Assert.NotNull(account);
        Assert.Equal("Old Legal Name", account!.DisplayName);

        // Agree to training notice so OIDC authorize succeeds, then rename to "Deru Vens".
        DateTimeOffset renamedProfileAt;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.ConsentReceipts.Add(new ConsentReceipt
            {
                UserAccountId = account.Id,
                NoticeVersion = TrainingNotice.Version,
                AcceptedAtUtc = host.Clock.Now
            });
            await db.SaveChangesAsync();

            host.Clock.Advance(TimeSpan.FromMinutes(5));
            var displayNameService = scope.ServiceProvider.GetRequiredService<DisplayNameService>();
            var result = await displayNameService.UpdateAsync(account.Id, "Deru Vens", CancellationToken.None);
            Assert.True(result.Succeeded);
            renamedProfileAt = host.Clock.Now;
        }

        // Re-sign in via Heimdall carrying "Old Legal Name" at a later time.
        host.Clock.Advance(TimeSpan.FromMinutes(10));
        await SignInWithHeimdallAsync(host, client, heimdallId, "Old Legal Name");

        await host.Db(async db =>
        {
            var reloaded = await db.UserAccounts.AsNoTracking()
                .Include(x => x.MemberProfile)
                .SingleAsync(x => x.Id == account.Id);
            Assert.Equal("Deru Vens", reloaded.DisplayName);
            Assert.Equal("Deru Vens", reloaded.MemberProfile!.Nickname);
            Assert.Equal(renamedProfileAt, reloaded.MemberProfile.UpdatedAtUtc);
            return true;
        });

        using var bare = CookieClient(host.App);
        var oidcName = await FetchOidcUserInfoNameAsync(client, bare, host.Kit);
        Assert.Equal("Deru Vens", oidcName);
    }

    [Fact]
    public async Task GitHub_relogin_preserves_custom_display_name()
    {
        var gitHubId = Random.Shared.NextInt64(100_000, 999_999);
        var login = $"gh-{Guid.NewGuid():N}"[..16];

        static ClaimsPrincipal GitHubPrincipal(long id, string ghLogin, string displayName) =>
            new(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, id.ToString()),
                    new Claim(ClaimTypes.Name, ghLogin),
                    new Claim(BifrostClaimTypes.GitHubLogin, ghLogin),
                    new Claim(BifrostClaimTypes.DisplayName, displayName)
                ],
                "GitHub"));

        Guid accountId;
        DateTimeOffset beforeReloginProfileAt;
        using (var scope = factory.Services.CreateScope())
        {
            var sync = scope.ServiceProvider.GetRequiredService<MembershipSynchronizationService>();
            await sync.SynchronizeAsync(GitHubPrincipal(gitHubId, login, "GitHub Name"), CancellationToken.None);

            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var account = await db.UserAccounts.Include(x => x.MemberProfile).SingleAsync(x => x.GitHubUserId == gitHubId);
            accountId = account.Id;
            Assert.Equal("GitHub Name", account.DisplayName);

            var displayNameService = scope.ServiceProvider.GetRequiredService<DisplayNameService>();
            var update = await displayNameService.UpdateAsync(accountId, "Custom Name", CancellationToken.None);
            Assert.True(update.Succeeded);
            beforeReloginProfileAt = (await db.MemberProfiles.AsNoTracking().SingleAsync(x => x.UserAccountId == accountId)).UpdatedAtUtc;
        }

        using (var scope = factory.Services.CreateScope())
        {
            var sync = scope.ServiceProvider.GetRequiredService<MembershipSynchronizationService>();
            await sync.SynchronizeAsync(GitHubPrincipal(gitHubId, login, "GitHub Name"), CancellationToken.None);

            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var reloaded = await db.UserAccounts.AsNoTracking()
                .Include(x => x.MemberProfile)
                .SingleAsync(x => x.Id == accountId);
            Assert.Equal("Custom Name", reloaded.DisplayName);
            Assert.Equal("Custom Name", reloaded.MemberProfile!.Nickname);
            Assert.Equal(beforeReloginProfileAt, reloaded.MemberProfile.UpdatedAtUtc);
        }
    }

    [Fact]
    public async Task Non_active_rtd_user_updates_display_name_via_membership_status_and_oidc_and_relogin_preserve_it()
    {
        using var host = new HeimdallOidcHost();
        var heimdallId = HeimdallShapes.NewAccountId();
        string inviteToken;
        using (var scope = host.Services.CreateScope())
        {
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd status edit", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            inviteToken = minted;
        }

        using var client = CookieClient(host.App);
        await SignInWithHeimdallAsync(host, client, heimdallId, "Deadname Example", inviteToken);

        var account = await host.Account(heimdallId);
        Assert.NotNull(account);
        Assert.Equal(MembershipStatus.Authenticated, account!.Membership!.Status);
        var originalNormalizedIdentity = account.NormalizedBifrostIdentity;

        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.ConsentReceipts.Add(new ConsentReceipt
            {
                UserAccountId = account.Id,
                NoticeVersion = TrainingNotice.Version,
                AcceptedAtUtc = host.Clock.Now
            });
            await db.SaveChangesAsync();
        }

        using var statusGet = await client.GetAsync("/Membership/Status");
        Assert.Equal(HttpStatusCode.OK, statusGet.StatusCode);
        var statusHtml = await statusGet.Content.ReadAsStringAsync();
        Assert.Contains("Deadname Example", statusHtml);
        Assert.Contains("Save display name", statusHtml);
        var token = ExtractAntiforgeryToken(statusHtml);

        using var post = await client.PostAsync("/Membership/Status?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["DisplayNameInput"] = "  Deru Vens  "
        }));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);

        using var landed = await client.GetAsync(post.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, landed.StatusCode);
        var landedHtml = await landed.Content.ReadAsStringAsync();
        Assert.Contains("Display name updated.", landedHtml);
        Assert.Contains("Deru Vens", landedHtml);
        Assert.Matches(@"<span\b[^>]*class=""session-pill""[^>]*>Deru Vens</span>", landedHtml);
        Assert.DoesNotContain("Deadname Example", landedHtml);

        await host.Db(async db =>
        {
            var reloaded = await db.UserAccounts.AsNoTracking()
                .Include(x => x.MemberProfile)
                .SingleAsync(x => x.Id == account.Id);
            Assert.Equal("Deru Vens", reloaded.DisplayName);
            Assert.Equal("Deru Vens", reloaded.MemberProfile!.Nickname);
            Assert.Equal(originalNormalizedIdentity, reloaded.NormalizedBifrostIdentity);

            var audit = await db.AuditEvents.AsNoTracking()
                .SingleOrDefaultAsync(x =>
                    x.ActorUserAccountId == account.Id
                    && x.EntityType == nameof(UserAccount)
                    && x.EntityId == account.Id.ToString()
                    && x.Action == "account.display_name.updated");
            Assert.NotNull(audit);
            return true;
        });

        using var bare = CookieClient(host.App);
        Assert.Equal("Deru Vens", await FetchOidcUserInfoNameAsync(client, bare, host.Kit));

        // Subsequent Heimdall re-login carrying "Deadname Example" must not clobber it.
        await SignInWithHeimdallAsync(host, client, heimdallId, "Deadname Example");
        await host.Db(async db =>
        {
            var reloaded = await db.UserAccounts.AsNoTracking()
                .Include(x => x.MemberProfile)
                .SingleAsync(x => x.Id == account.Id);
            Assert.Equal("Deru Vens", reloaded.DisplayName);
            Assert.Equal("Deru Vens", reloaded.MemberProfile!.Nickname);
            return true;
        });
    }

    [Fact]
    public async Task Signed_in_rtd_invitee_updates_display_name_inline_on_invite_accepted()
    {
        using var host = new HeimdallOidcHost();
        var heimdallId = HeimdallShapes.NewAccountId();
        string inviteToken;
        using (var scope = host.Services.CreateScope())
        {
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd accepted inline", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            inviteToken = minted;
        }

        using var client = CookieClient(host.App);
        await SignInWithHeimdallAsync(host, client, heimdallId, "Initial Handle", inviteToken);

        using var acceptedGet = await client.GetAsync("/invite/accepted?room=rtd");
        Assert.Equal(HttpStatusCode.OK, acceptedGet.StatusCode);
        Assert.Contains("no-store", acceptedGet.Headers.CacheControl?.ToString());
        var getHtml = await acceptedGet.Content.ReadAsStringAsync();
        Assert.Contains("You will appear in chat as <strong>Initial Handle</strong>", getHtml);
        Assert.Contains("href=\"https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/\"", getHtml);
        var token = ExtractAntiforgeryToken(getHtml);

        using var post = await client.PostAsync("/invite/accepted?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Room"] = "rtd",
            ["DisplayNameInput"] = "Rtd Explorer"
        }));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Contains("no-store", post.Headers.CacheControl?.ToString());
        Assert.Equal("/invite/accepted?room=rtd", post.Headers.Location!.OriginalString);

        using var landed = await client.GetAsync(post.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, landed.StatusCode);
        Assert.Contains("no-store", landed.Headers.CacheControl?.ToString());
        var landedHtml = await landed.Content.ReadAsStringAsync();
        Assert.Contains("Display name updated.", landedHtml);
        Assert.Contains("You will appear in chat as <strong>Rtd Explorer</strong>", landedHtml);
        Assert.Contains("href=\"https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/\"", landedHtml);

        var reloaded = await host.Account(heimdallId);
        Assert.Equal("Rtd Explorer", reloaded!.DisplayName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Bad\nName")]
    [InlineData("Bad\rName")]
    [InlineData("Trailing\n")]
    [InlineData("Null\0Byte")]
    [InlineData("Tab\tChar")]
    [InlineData("Evil\u202EName")]
    [InlineData("LeftToRight\u200EMark")]
    [InlineData("ArabicLetter\u061CMark")]
    [InlineData("Isolate\u2066Start")]
    public async Task Validation_rejects_blank_control_and_bidi_inputs_without_writing_db(string badInput)
    {
        await AssertRejectedOnBothPagesAsync(badInput);
    }

    [Fact]
    public async Task Validation_rejects_over_80_chars_without_writing_db()
    {
        await AssertRejectedOnBothPagesAsync(new string('x', 81));
    }

    [Fact]
    public async Task Boundary_80_chars_and_unicode_display_names_are_accepted()
    {
        var maxLen = new string('x', 80);
        Assert.True(DisplayNameService.Validate(maxLen).IsValid);
        Assert.Equal(maxLen, DisplayNameService.Validate($"  {maxLen}  ").CleanedName);

        var unicode = "Metacrat めたみつ";
        var unicodeValidation = DisplayNameService.Validate(unicode);
        Assert.True(unicodeValidation.IsValid);
        Assert.Equal(unicode, unicodeValidation.CleanedName);

        var identity = $"ok-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Initial",
                MemberProfile = new MemberProfile { Nickname = "Initial" },
                Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Authenticated }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;
        }

        using var client = CookieClient(factory, bifrostIdentity: identity);
        foreach (var candidate in new[] { maxLen, unicode })
        {
            using var getRes = await client.GetAsync("/Membership/Status");
            Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
            var token = ExtractAntiforgeryToken(await getRes.Content.ReadAsStringAsync());

            using var postRes = await client.PostAsync("/Membership/Status?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["DisplayNameInput"] = candidate
            }));
            Assert.Equal(HttpStatusCode.Redirect, postRes.StatusCode);

            using var verifyScope = factory.Services.CreateScope();
            var db = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var reloaded = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.Id == accountId);
            Assert.Equal(candidate, reloaded.DisplayName);
        }
    }

    [Theory]
    [InlineData("../../evil")]
    [InlineData("<script>alert(1)</script>")]
    public async Task Post_invite_accepted_with_malicious_room_redirects_safely_without_reflection(string maliciousRoom)
    {
        var identity = $"room-{Guid.NewGuid():N}"[..20];
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.UserAccounts.Add(new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Before",
                MemberProfile = new MemberProfile { Nickname = "Before" },
                Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Authenticated }
            });
            await db.SaveChangesAsync();
        }

        using var client = CookieClient(factory, bifrostIdentity: identity);
        using var getRes = await client.GetAsync("/invite/accepted");
        Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
        var token = ExtractAntiforgeryToken(await getRes.Content.ReadAsStringAsync());

        using var postRes = await client.PostAsync("/invite/accepted?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["Room"] = maliciousRoom,
            ["DisplayNameInput"] = "After"
        }));
        Assert.Equal(HttpStatusCode.Redirect, postRes.StatusCode);
        Assert.Equal("/invite/accepted", postRes.Headers.Location!.OriginalString);

        using var landed = await client.GetAsync(postRes.Headers.Location);
        Assert.Equal(HttpStatusCode.OK, landed.StatusCode);
        var html = await landed.Content.ReadAsStringAsync();
        Assert.DoesNotContain(maliciousRoom, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"https://chat.gamecult.org\"", html);
        Assert.Contains("You will appear in chat as <strong>After</strong>", html);
    }

    [Fact]
    public async Task App_members_profile_update_enforces_display_name_service_validation()
    {
        var identity = $"mem-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Member Stable",
                MemberProfile = new MemberProfile { Nickname = "Member Stable" },
                Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Active, ApprovedAtUtc = DateTimeOffset.UtcNow }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;
        }

        using var client = CookieClient(factory, bifrostIdentity: identity);
        foreach (var bad in new[] { new string('z', 81), "Bad\nName", "Evil\u202EName", "   " })
        {
            using var getRes = await client.GetAsync("/App/Members");
            Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
            var token = ExtractAntiforgeryToken(await getRes.Content.ReadAsStringAsync());

            using var postRes = await client.PostAsync("/App/Members?handler=UpdateProfile", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["Profile.DisplayName"] = bad,
                ["Profile.Nickname"] = "Member Stable"
            }));
            Assert.Equal(HttpStatusCode.OK, postRes.StatusCode);

            using var verifyScope = factory.Services.CreateScope();
            var db = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            Assert.Equal("Member Stable", (await db.UserAccounts.AsNoTracking().SingleAsync(x => x.Id == accountId)).DisplayName);
        }
    }

    private async Task AssertRejectedOnBothPagesAsync(string badInput)
    {
        var identity = $"val-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Stable Name",
                MemberProfile = new MemberProfile { Nickname = "Stable Name" },
                Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Authenticated }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;
        }

        using var client = CookieClient(factory, bifrostIdentity: identity);

        foreach (var (getPath, postPath, extraFields) in new (string, string, Dictionary<string, string>)[]
        {
            ("/Membership/Status", "/Membership/Status?handler=DisplayName", []),
            ("/invite/accepted?room=rtd", "/invite/accepted?handler=DisplayName", new Dictionary<string, string> { ["Room"] = "rtd" })
        })
        {
            using var getRes = await client.GetAsync(getPath);
            Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
            var token = ExtractAntiforgeryToken(await getRes.Content.ReadAsStringAsync());

            var form = new Dictionary<string, string>(extraFields)
            {
                ["__RequestVerificationToken"] = token,
                ["DisplayNameInput"] = badInput
            };
            Assert.False(DisplayNameService.Validate(badInput).IsValid);
            using var postRes = await client.PostAsync(postPath, new FormUrlEncodedContent(form));
            if (badInput.Contains('\0'))
            {
                Assert.True(postRes.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.OK, $"Unexpected status {postRes.StatusCode}");
                if (postRes.StatusCode == HttpStatusCode.OK)
                {
                    Assert.Contains("field-validation-error", await postRes.Content.ReadAsStringAsync());
                }
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, postRes.StatusCode);
                var postHtml = await postRes.Content.ReadAsStringAsync();
                Assert.Contains("field-validation-error", postHtml);
            }

            using var verifyScope = factory.Services.CreateScope();
            var db = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var reloaded = await db.UserAccounts.AsNoTracking().Include(x => x.MemberProfile).SingleAsync(x => x.Id == accountId);
            Assert.Equal("Stable Name", reloaded.DisplayName);
            Assert.Equal("Stable Name", reloaded.MemberProfile!.Nickname);
        }
    }

    [Fact]
    public async Task Suspended_user_is_refused_without_db_write()
    {
        var identity = $"susp-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Frozen Name",
                MemberProfile = new MemberProfile { Nickname = "Frozen Name" },
                Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Suspended }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;
        }

        using var client = CookieClient(factory, bifrostIdentity: identity);

        using var statusGet = await client.GetAsync("/Membership/Status");
        Assert.Equal(HttpStatusCode.OK, statusGet.StatusCode);
        Assert.DoesNotContain("Save display name", await statusGet.Content.ReadAsStringAsync());

        // Use an antiforgery token from /invite/accepted (or any page) by first hitting an anonymous GET with antiforgery or checking direct service + HTTP POST.
        // Note: suspended user sees no form on Status or Accepted, so we also obtain a valid antiforgery token via a helper page or verify both DisplayNameService and HTTP POST.
        using (var scope = factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider.GetRequiredService<DisplayNameService>();
            var refused = await svc.UpdateAsync(accountId, "New Name", CancellationToken.None);
            Assert.False(refused.Succeeded);
        }

        var (afCookie, token) = GenerateAntiforgeryPair(
            factory.Services,
            new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(BifrostClaimTypes.BifrostIdentity, identity)],
                TestAuthHandler.SchemeName)));
        using var rawClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
        rawClient.DefaultRequestHeaders.Add("X-Test-Bifrost-Identity", identity);

        foreach (var postPath in new[] { "/Membership/Status?handler=DisplayName", "/invite/accepted?handler=DisplayName" })
        {
            using var postReq = new HttpRequestMessage(HttpMethod.Post, postPath)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = token,
                    ["DisplayNameInput"] = "Sneaky Rename"
                })
            };
            postReq.Headers.Add("Cookie", afCookie);
            using var postRes = await rawClient.SendAsync(postReq);
            Assert.Equal(HttpStatusCode.OK, postRes.StatusCode);
            Assert.Contains("Suspended accounts cannot change their display name.", await postRes.Content.ReadAsStringAsync());

            using var verifyScope = factory.Services.CreateScope();
            var db = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var reloaded = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.Id == accountId);
            Assert.Equal("Frozen Name", reloaded.DisplayName);
        }
    }

    [Fact]
    public async Task Auth_and_antiforgery_and_anonymous_invite_accepted_contracts_hold()
    {
        // Unauthenticated POST to /Membership/Status?handler=DisplayName is refused (redirect to sign-in).
        using var anonClient = CookieClient(factory, anonymous: true);
        using var unauthStatusPost = await anonClient.PostAsync("/Membership/Status?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["DisplayNameInput"] = "Anon"
        }));
        Assert.Equal(HttpStatusCode.Redirect, unauthStatusPost.StatusCode);
        Assert.Contains("/auth/sign-in", unauthStatusPost.Headers.Location!.OriginalString);

        // Anonymous GET /invite/accepted?room=rtd returns 200, Cache-Control: no-store, exact CTA URL, and no editor.
        using var anonAcceptedGet = await anonClient.GetAsync("/invite/accepted?room=rtd");
        Assert.Equal(HttpStatusCode.OK, anonAcceptedGet.StatusCode);
        Assert.Contains("no-store", anonAcceptedGet.Headers.CacheControl?.ToString());
        var anonHtml = await anonAcceptedGet.Content.ReadAsStringAsync();
        Assert.Contains("href=\"https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/\"", anonHtml);
        Assert.DoesNotContain("Save display name", anonHtml);

        // XSS ?room=<script> is rejected and falls back cleanly.
        using var xssGet = await anonClient.GetAsync("/invite/accepted?room=%3Cscript%3Ealert(1)%3C/script%3E");
        Assert.Equal(HttpStatusCode.OK, xssGet.StatusCode);
        var xssHtml = await xssGet.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>", xssHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"https://chat.gamecult.org\"", xssHtml);

        // Missing antiforgery token on POST -> 400 Bad Request (both /invite/accepted and authenticated /Membership/Status).
        using var missingAfAccepted = await anonClient.PostAsync("/invite/accepted?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["DisplayNameInput"] = "No Token"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, missingAfAccepted.StatusCode);

        var identity = $"af-{Guid.NewGuid():N}"[..20];
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            db.UserAccounts.Add(new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Valid User",
                MemberProfile = new MemberProfile { Nickname = "Valid User" },
                Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Authenticated }
            });
            await db.SaveChangesAsync();
        }

        using var authedClient = CookieClient(factory, bifrostIdentity: identity);
        using var missingAfStatus = await authedClient.PostAsync("/Membership/Status?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["DisplayNameInput"] = "No Token"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, missingAfStatus.StatusCode);

        using var missingAfAcceptedAuthed = await authedClient.PostAsync("/invite/accepted?handler=DisplayName", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["DisplayNameInput"] = "No Token"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, missingAfAcceptedAuthed.StatusCode);

        // Unauthenticated POST to /invite/accepted?handler=DisplayName WITH a valid antiforgery token -> Challenge (redirect to sign-in).
        using var oidcHost = new HeimdallOidcHost();
        using var anonOidcClient = oidcHost.App.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
        var (afCookie, afFormToken) = GenerateAntiforgeryPair(oidcHost.Services);
        using var unauthAcceptedReq = new HttpRequestMessage(HttpMethod.Post, "/invite/accepted?handler=DisplayName")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = afFormToken,
                ["DisplayNameInput"] = "Anon"
            })
        };
        unauthAcceptedReq.Headers.Add("Cookie", afCookie);
        using var unauthAcceptedRes = await anonOidcClient.SendAsync(unauthAcceptedReq);
        Assert.Equal(HttpStatusCode.Redirect, unauthAcceptedRes.StatusCode);
        Assert.Contains("no-store", unauthAcceptedRes.Headers.CacheControl?.ToString());
        Assert.Contains("/auth/sign-in", unauthAcceptedRes.Headers.Location!.OriginalString);
    }

    private static (string CookieHeader, string FormToken) GenerateAntiforgeryPair(
        IServiceProvider services,
        ClaimsPrincipal? user = null)
    {
        using var scope = services.CreateScope();
        var antiforgery = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
        if (user is not null)
        {
            httpContext.User = user;
        }
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        var tokens = antiforgery.GetAndStoreTokens(httpContext);
        var setCookie = httpContext.Response.Headers.SetCookie.ToString();
        var cookiePair = setCookie.Split(';')[0];
        return (cookiePair, tokens.RequestToken!);
    }
}
