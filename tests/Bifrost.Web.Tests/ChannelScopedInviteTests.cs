using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Invites;
using Bifrost.Web.Features.Oidc;
using Bifrost.Web.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Bifrost.Web.Tests;

public sealed class ChannelScopedInviteTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static readonly Regex Link = new("https://localhost/invite#([A-Za-z0-9_-]+)", RegexOptions.Compiled);

    private HttpClient Client(string? bifrostIdentity = null, bool anonymous = false)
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

    private static void AssertNoInviteCookie(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            Assert.DoesNotContain(cookies, x => x.StartsWith(ChatInviteService.CookieName + "=", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("rtd", "rtd")]
    [InlineData("#RTD", "rtd")]
    [InlineData("  #room_1.dev-test  ", "room_1.dev-test")]
    public void NormalizeRoomAlias_normalizes_valid_values(string? raw, string? expected)
    {
        Assert.Equal(expected, ChatInviteService.NormalizeRoomAlias(raw));
    }

    [Theory]
    [InlineData("#")]
    [InlineData("rtd:gamecult.org")]
    [InlineData("#rtd:gamecult.org")]
    [InlineData("_leading")]
    [InlineData("bad space")]
    [InlineData("bad/slash")]
    public void NormalizeRoomAlias_rejects_invalid_values(string raw)
    {
        Assert.Throws<ArgumentException>(() => ChatInviteService.NormalizeRoomAlias(raw));
    }

    [Fact]
    public void NormalizeRoomAlias_rejects_over_64_characters()
    {
        Assert.Throws<ArgumentException>(() => ChatInviteService.NormalizeRoomAlias(new string('a', 65)));
        Assert.Equal(new string('a', 64), ChatInviteService.NormalizeRoomAlias(new string('a', 64)));
    }

    [Fact]
    public async Task Multi_use_channel_invite_caps_redemptions_and_allows_mid_flight_revocation()
    {
        using var host = new HeimdallHost();
        string token;
        Guid inviteId;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (invite, minted) = await service.MintAsync(
                Guid.NewGuid(),
                "rtd rally",
                roomAlias: "#RTD",
                maxUses: 2,
                lifetime: null,
                CancellationToken.None);
            token = minted;
            inviteId = invite.Id;
            Assert.Equal("rtd", invite.RoomAlias);
            Assert.Null(invite.ExpiresAtUtc);
            Assert.Equal(2, invite.MaxUses);
            Assert.Equal(0, invite.UseCount);
        }

        var jar = $"{ChatInviteService.CookieName}={token}";

        // Account 1 & 2 redeem -> both get ChatRoomGrant("rtd"), UseCount reaches 2.
        var first = HeimdallShapes.NewAccountId();
        var second = HeimdallShapes.NewAccountId();
        foreach (var heimdallId in new[] { first, second })
        {
            var attempt = await host.StartAsync(cookieHeader: jar);
            var done = await host.CompleteWithHeaderAsync(attempt.Nonce, host.CodeFor(attempt, heimdallId), $"{attempt.CookieName}={attempt.Cookie}; {jar}");
            Assert.True(done.SignedIn);
        }

        var firstAccount = await host.Account(first);
        var secondAccount = await host.Account(second);
        Assert.NotNull(firstAccount);
        Assert.NotNull(secondAccount);
        Assert.Null(firstAccount!.ChatInvitedAtUtc);
        Assert.Null(secondAccount!.ChatInvitedAtUtc);

        await host.Db(async db =>
        {
            var row = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
            Assert.Equal(2, row.UseCount);
            Assert.Null(row.RedeemedAtUtc);

            var grants = await db.ChatRoomGrants.AsNoTracking().Where(x => x.SourceInviteId == inviteId).ToListAsync();
            Assert.Equal(2, grants.Count);
            Assert.All(grants, g => Assert.Equal("rtd", g.RoomAlias));
            Assert.Contains(grants, g => g.UserAccountId == firstAccount.Id);
            Assert.Contains(grants, g => g.UserAccountId == secondAccount.Id);

            Assert.Contains(await db.AuditEvents.AsNoTracking().Select(x => x.Action).ToListAsync(), a => a == "chat.room_grant.granted");
            return true;
        });

        // Exhausted invite is no longer live; 3rd account is refused.
        using (var scope = host.Services.CreateScope())
        {
            Assert.False(await scope.ServiceProvider.GetRequiredService<ChatInviteService>().IsLiveAsync(token, CancellationToken.None));
        }

        var third = HeimdallShapes.NewAccountId();
        var thirdAttempt = await host.StartAsync(cookieHeader: jar);
        var thirdDone = await host.CompleteWithHeaderAsync(thirdAttempt.Nonce, host.CodeFor(thirdAttempt, third), $"{thirdAttempt.CookieName}={thirdAttempt.Cookie}; {jar}");
        Assert.True(thirdDone.SignedIn);
        var thirdAccount = await host.Account(third);
        await host.Db(async db =>
        {
            Assert.Equal(2, (await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId)).UseCount);
            Assert.False(await db.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == thirdAccount!.Id));
            return true;
        });

        // Partially used unlimited invite can be revoked mid-flight without harming existing grants.
        string unlimitedToken;
        Guid unlimitedId;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (invite, minted) = await service.MintAsync(Guid.NewGuid(), "rally open", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            unlimitedToken = minted;
            unlimitedId = invite.Id;
        }

        var fourth = HeimdallShapes.NewAccountId();
        var fourthAttempt = await host.StartAsync(cookieHeader: $"{ChatInviteService.CookieName}={unlimitedToken}");
        await host.CompleteWithHeaderAsync(fourthAttempt.Nonce, host.CodeFor(fourthAttempt, fourth), $"{fourthAttempt.CookieName}={fourthAttempt.Cookie}; {ChatInviteService.CookieName}={unlimitedToken}");

        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            Assert.True(await service.RevokeAsync(unlimitedId, Guid.NewGuid(), CancellationToken.None));
            Assert.False(await service.IsLiveAsync(unlimitedToken, CancellationToken.None));
        }

        var fifth = HeimdallShapes.NewAccountId();
        var fifthAttempt = await host.StartAsync(cookieHeader: $"{ChatInviteService.CookieName}={unlimitedToken}");
        await host.CompleteWithHeaderAsync(fifthAttempt.Nonce, host.CodeFor(fifthAttempt, fifth), $"{fifthAttempt.CookieName}={fifthAttempt.Cookie}; {ChatInviteService.CookieName}={unlimitedToken}");

        var fourthAccount = await host.Account(fourth);
        var fifthAccount = await host.Account(fifth);
        await host.Db(async db =>
        {
            var row = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == unlimitedId);
            Assert.Equal(1, row.UseCount);
            Assert.NotNull(row.RevokedAtUtc);
            Assert.True(await db.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == fourthAccount!.Id && x.RoomAlias == "rtd" && x.RevokedAtUtc == null));
            Assert.False(await db.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == fifthAccount!.Id));
            return true;
        });
    }

    [Fact]
    public async Task Same_account_redeeming_channel_invite_twice_is_idempotent_and_spends_once()
    {
        using var host = new HeimdallHost();
        string token;
        Guid inviteId;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (invite, minted) = await service.MintAsync(Guid.NewGuid(), "rtd idempotent", "rtd", maxUses: 5, lifetime: null, CancellationToken.None);
            token = minted;
            inviteId = invite.Id;
        }

        var heimdallId = HeimdallShapes.NewAccountId();
        var jar = $"{ChatInviteService.CookieName}={token}";

        var firstAttempt = await host.StartAsync(cookieHeader: jar);
        await host.CompleteWithHeaderAsync(firstAttempt.Nonce, host.CodeFor(firstAttempt, heimdallId), $"{firstAttempt.CookieName}={firstAttempt.Cookie}; {jar}");

        var secondAttempt = await host.StartAsync(cookieHeader: jar);
        await host.CompleteWithHeaderAsync(secondAttempt.Nonce, host.CodeFor(secondAttempt, heimdallId), $"{secondAttempt.CookieName}={secondAttempt.Cookie}; {jar}");

        var account = await host.Account(heimdallId);
        await host.Db(async db =>
        {
            var row = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
            Assert.Equal(1, row.UseCount);

            var grants = await db.ChatRoomGrants.AsNoTracking().Where(x => x.UserAccountId == account!.Id).ToListAsync();
            var grant = Assert.Single(grants);
            Assert.Equal("rtd", grant.RoomAlias);
            return true;
        });
    }

    [Fact]
    public async Task Members_page_mints_channel_scoped_unlimited_never_expiring_invite_and_routes_to_chat_cta()
    {
        var admin = Client();
        var membersHtml = await (await admin.GetAsync("/App/Members")).Content.ReadAsStringAsync();
        var antiforgery = Regex.Match(membersHtml, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.True(antiforgery.Length > 0);

        using var minted = await admin.PostAsync("/App/Members?handler=Invite", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = antiforgery,
            ["Input.Note"] = "RTD community rally",
            ["Input.RoomAlias"] = "#RTD",
            ["Input.MaxUses"] = "",
            ["Input.Expiry"] = "never"
        }));
        Assert.Equal(HttpStatusCode.OK, minted.StatusCode);
        var mintedHtml = await minted.Content.ReadAsStringAsync();
        var token = Link.Match(mintedHtml).Groups[1].Value;
        Assert.True(token.Length > 0);

        var listing = WebUtility.HtmlDecode(await (await admin.GetAsync("/App/Members")).Content.ReadAsStringAsync());
        Assert.Contains("#rtd", listing);
        Assert.Contains("0 / ∞", listing);
        Assert.Contains("Never", listing);

        // Invalid room alias or non-positive max uses is refused with ModelState error.
        using var badRoom = await admin.PostAsync("/App/Members?handler=Invite", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = antiforgery,
            ["Input.Note"] = "bad room",
            ["Input.RoomAlias"] = "bad:room",
            ["Input.Expiry"] = "14d"
        }));
        Assert.Equal(HttpStatusCode.OK, badRoom.StatusCode);
        Assert.Contains("Channel alias must be", await badRoom.Content.ReadAsStringAsync());

        // POST /invite redirects to sign-in with returnUrl=/invite/accepted?room=rtd
        var visitor = Client(anonymous: true);
        using var opened = await visitor.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, opened.StatusCode);
        Assert.Equal("/auth/sign-in?returnUrl=%2Finvite%2Faccepted%3Froom%3Drtd", opened.Headers.Location!.OriginalString);

        // GET /invite/accepted?room=rtd renders CTA pointing directly to the Matrix room + no-store; invalid ?room= falls back safely.
        using var accepted = await visitor.GetAsync("/invite/accepted?room=rtd");
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Contains("no-store", accepted.Headers.CacheControl?.ToString());
        var acceptedHtml = await accepted.Content.ReadAsStringAsync();
        Assert.Contains("Invite accepted — open GameCult Chat", acceptedHtml);
        Assert.Contains("#rtd", acceptedHtml);
        Assert.Contains("href=\"https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/\"", acceptedHtml);

        using var badQuery = await visitor.GetAsync("/invite/accepted?room=evil:domain");
        Assert.Equal(HttpStatusCode.OK, badQuery.StatusCode);
        var badQueryHtml = await badQuery.Content.ReadAsStringAsync();
        Assert.DoesNotContain("evil:domain", badQueryHtml);
        Assert.Contains("href=\"https://chat.gamecult.org\"", badQueryHtml);

        using var noQuery = await visitor.GetAsync("/invite/accepted");
        Assert.Equal(HttpStatusCode.OK, noQuery.StatusCode);
        Assert.Contains("href=\"https://chat.gamecult.org\"", await noQuery.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Google_invite_sign_in_works_with_multi_use_channel_invite_and_redirects_to_accepted_cta()
    {
        using var host = new HeimdallHost();
        string token;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await service.MintAsync(Guid.NewGuid(), "google rtd", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            token = minted;
        }

        // Open the invite link as an anonymous visitor so POST /invite sets the cookie and returnUrl -> /invite/accepted?room=rtd
        using var client = host.NewClient();
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        using var opened = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, opened.StatusCode);
        var signInLocation = opened.Headers.Location!.OriginalString;
        Assert.Equal("/auth/sign-in?returnUrl=%2Finvite%2Faccepted%3Froom%3Drtd", signInLocation);

        var jar = $"{ChatInviteService.CookieName}={token}";
        var accountId = HeimdallShapes.NewAccountId();
        var attempt = await host.StartAsync(
            provider: "google",
            returnUrl: "/invite/accepted?room=rtd",
            cookieHeader: jar);

        var startBody = JsonDocument.Parse(host.Heimdall.StartBodies[^1]).RootElement;
        Assert.Equal("invite", startBody.GetProperty("firstLoginGrant").GetString());

        var done = await host.CompleteWithHeaderAsync(
            attempt.Nonce,
            host.CodeFor(attempt, accountId),
            $"{attempt.CookieName}={attempt.Cookie}; {jar}");

        Assert.True(done.SignedIn);
        Assert.Equal("/invite/accepted?room=rtd", done.Response.Headers.Location!.OriginalString);

        var account = await host.Account(accountId);
        Assert.NotNull(account);
        Assert.Null(account!.ChatInvitedAtUtc);
        await host.Db(async db =>
        {
            var row = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.TokenHash == ChatInviteService.Hash(token));
            Assert.Equal(1, row.UseCount);
            var grant = await db.ChatRoomGrants.AsNoTracking().SingleAsync(x => x.UserAccountId == account.Id);
            Assert.Equal("rtd", grant.RoomAlias);
            Assert.Null(grant.RevokedAtUtc);
            return true;
        });
    }

    [Fact]
    public async Task Account_with_unscoped_chat_invite_does_not_spend_channel_scoped_invite()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
        var now = DateTimeOffset.UtcNow;

        var account = new UserAccount
        {
            BifrostIdentity = $"unscoped-{Guid.NewGuid():N}"[..20],
            NormalizedBifrostIdentity = $"unscoped-{Guid.NewGuid():N}"[..20],
            DisplayName = "Already Invited",
            ChatInvitedAtUtc = now,
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            Membership = new Bifrost.Web.Domain.Membership
            {
                Status = MembershipStatus.Authenticated,
                CreatedAtUtc = now
            }
        };
        db.UserAccounts.Add(account);
        await db.SaveChangesAsync();

        var (invite, token) = await invites.MintAsync(Guid.NewGuid(), "rtd single", "rtd", maxUses: 1, lifetime: null, CancellationToken.None);

        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = $"{ChatInviteService.CookieName}={token}";
        await invites.RedeemCarriedAsync(http, account.Id, CancellationToken.None);

        var row = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == invite.Id);
        Assert.Equal(0, row.UseCount);
        Assert.Null(row.RedeemedAtUtc);
        Assert.False(await db.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == account.Id));
    }

    [Fact]
    public async Task Suspended_account_carrying_unscoped_and_channel_invites_spends_neither()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
        var now = DateTimeOffset.UtcNow;
        var identity = $"susp-inv-{Guid.NewGuid():N}"[..20];

        var account = new UserAccount
        {
            BifrostIdentity = identity,
            NormalizedBifrostIdentity = identity,
            DisplayName = "Suspended Account",
            CreatedAtUtc = now,
            LastSeenAtUtc = now,
            Membership = new Bifrost.Web.Domain.Membership
            {
                Status = MembershipStatus.Suspended,
                CreatedAtUtc = now
            }
        };
        db.UserAccounts.Add(account);
        await db.SaveChangesAsync();

        var (unscopedInvite, unscopedToken) = await invites.MintAsync(Guid.NewGuid(), "global single", CancellationToken.None);
        var (channelInvite, channelToken) = await invites.MintAsync(Guid.NewGuid(), "rtd single", "rtd", maxUses: 1, lifetime: null, CancellationToken.None);

        foreach (var token in new[] { unscopedToken, channelToken })
        {
            var http = new DefaultHttpContext();
            http.Request.Headers.Cookie = $"{ChatInviteService.CookieName}={token}";
            await invites.RedeemCarriedAsync(http, account.Id, CancellationToken.None);
        }

        var reloadedAccount = await db.UserAccounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
        Assert.Null(reloadedAccount.ChatInvitedAtUtc);

        var reloadedUnscoped = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == unscopedInvite.Id);
        Assert.Equal(0, reloadedUnscoped.UseCount);
        Assert.Null(reloadedUnscoped.RedeemedAtUtc);

        var reloadedChannel = await db.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == channelInvite.Id);
        Assert.Equal(0, reloadedChannel.UseCount);
        Assert.Null(reloadedChannel.RedeemedAtUtc);

        Assert.False(await db.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == account.Id));
    }

    [Fact]
    public async Task Signed_in_active_member_opening_channel_invite_shortcuts_to_room_without_cookie_or_use_burn()
    {
        var identity = $"active-rtd-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        Guid inviteId;
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var now = DateTimeOffset.UtcNow;

            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Active Member",
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Active,
                    ApprovedAtUtc = now,
                    CreatedAtUtc = now
                }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;

            var (invite, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd active shortcut", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            inviteId = invite.Id;
            token = minted;
        }

        using var client = Client(bifrostIdentity: identity);
        using var response = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/", response.Headers.Location!.OriginalString);
        AssertNoInviteCookie(response);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var row = await verifyDb.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
        Assert.Equal(0, row.UseCount);
        Assert.False(await verifyDb.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == accountId));
    }

    [Fact]
    public async Task Signed_in_active_member_opening_unscoped_invite_shortcuts_to_chat_without_cookie_or_use_burn()
    {
        var identity = $"active-glb-{Guid.NewGuid():N}"[..20];
        Guid inviteId;
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var now = DateTimeOffset.UtcNow;

            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Active Unscoped",
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Active,
                    ApprovedAtUtc = now,
                    CreatedAtUtc = now
                }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();

            var (invite, minted) = await invites.MintAsync(Guid.NewGuid(), "global active shortcut", CancellationToken.None);
            inviteId = invite.Id;
            token = minted;
        }

        using var client = Client(bifrostIdentity: identity);
        using var response = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("https://chat.gamecult.org", response.Headers.Location!.OriginalString);
        AssertNoInviteCookie(response);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var row = await verifyDb.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
        Assert.Equal(0, row.UseCount);
        Assert.Null(row.RedeemedAtUtc);
    }

    [Fact]
    public async Task Signed_in_user_already_holding_live_room_grant_shortcuts_to_room_without_cookie_or_use_burn()
    {
        var identity = $"has-rtd-{Guid.NewGuid():N}"[..20];
        Guid inviteId;
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var now = DateTimeOffset.UtcNow;

            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Existing Grant User",
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Authenticated,
                    CreatedAtUtc = now
                }
            };
            db.UserAccounts.Add(account);
            db.ChatRoomGrants.Add(new ChatRoomGrant
            {
                UserAccountId = account.Id,
                RoomAlias = "rtd",
                GrantedAtUtc = now
            });
            await db.SaveChangesAsync();

            var (invite, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd existing grant", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            inviteId = invite.Id;
            token = minted;
        }

        using var client = Client(bifrostIdentity: identity);
        using var response = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/", response.Headers.Location!.OriginalString);
        AssertNoInviteCookie(response);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var row = await verifyDb.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
        Assert.Equal(0, row.UseCount);
    }

    [Fact]
    public async Task Signed_in_user_without_room_grant_redeems_directly_then_shortcuts_on_second_click()
    {
        var identity = $"need-rtd-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        Guid inviteId;
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var now = DateTimeOffset.UtcNow;

            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Needs RTD Grant",
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Authenticated,
                    CreatedAtUtc = now
                }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;

            var (invite, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd direct redeem", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            inviteId = invite.Id;
            token = minted;
        }

        using var client = Client(bifrostIdentity: identity);

        // First click: redeems directly, skips /auth/sign-in, no invite cookie, lands on /invite/accepted?room=rtd.
        using var first = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/invite/accepted?room=rtd", first.Headers.Location!.OriginalString);
        AssertNoInviteCookie(first);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var row = await verifyDb.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
            Assert.Equal(1, row.UseCount);
            var grant = Assert.Single(await verifyDb.ChatRoomGrants.AsNoTracking().Where(x => x.UserAccountId == accountId).ToListAsync());
            Assert.Equal("rtd", grant.RoomAlias);
            Assert.Null(grant.RevokedAtUtc);
            Assert.True(await verifyDb.AuditEvents.AsNoTracking().AnyAsync(
                x => x.EntityId == inviteId.ToString() && x.Action == "chat.room_grant.granted" && x.ActorUserAccountId == accountId));
        }

        // Second click: already entitled -> 302 straight to Matrix room, UseCount stays 1, no invite cookie.
        using var second = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Equal("https://chat.gamecult.org/#/home/%23rtd%3Agamecult.org/", second.Headers.Location!.OriginalString);
        AssertNoInviteCookie(second);

        using (var verifyScope = factory.Services.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var row = await verifyDb.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
            Assert.Equal(1, row.UseCount);
        }
    }

    [Fact]
    public async Task Signed_in_suspended_user_opening_channel_invite_redirects_to_status_without_cookie_or_use_burn()
    {
        var identity = $"susp-rtd-{Guid.NewGuid():N}"[..20];
        Guid accountId;
        Guid inviteId;
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var now = DateTimeOffset.UtcNow;

            var account = new UserAccount
            {
                BifrostIdentity = identity,
                NormalizedBifrostIdentity = identity,
                DisplayName = "Suspended Visitor",
                CreatedAtUtc = now,
                LastSeenAtUtc = now,
                Membership = new Bifrost.Web.Domain.Membership
                {
                    Status = MembershipStatus.Suspended,
                    CreatedAtUtc = now
                }
            };
            db.UserAccounts.Add(account);
            await db.SaveChangesAsync();
            accountId = account.Id;

            var (invite, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd suspended", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            inviteId = invite.Id;
            token = minted;
        }

        using var client = Client(bifrostIdentity: identity);
        using var response = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Membership/Status", response.Headers.Location!.OriginalString);
        AssertNoInviteCookie(response);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        var row = await verifyDb.ChatInvites.AsNoTracking().SingleAsync(x => x.Id == inviteId);
        Assert.Equal(0, row.UseCount);
        Assert.False(await verifyDb.ChatRoomGrants.AsNoTracking().AnyAsync(x => x.UserAccountId == accountId));
    }

    [Fact]
    public async Task Anonymous_visitor_opening_channel_invite_sets_cookie_and_redirects_to_sign_in()
    {
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await invites.MintAsync(Guid.NewGuid(), "rtd anon", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            token = minted;
        }

        using var visitor = Client(anonymous: true);
        using var response = await visitor.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/auth/sign-in?returnUrl=%2Finvite%2Faccepted%3Froom%3Drtd", response.Headers.Location!.OriginalString);
        Assert.Contains(
            response.Headers.GetValues("Set-Cookie"),
            x => x.StartsWith(ChatInviteService.CookieName + "=", StringComparison.Ordinal));
    }
}

public sealed class ChannelScopedOidcTests : IClassFixture<OidcWebApplicationFactory>
{
    private readonly OidcWebApplicationFactory _factory;

    public ChannelScopedOidcTests(OidcWebApplicationFactory factory) => _factory = factory;

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true,
        BaseAddress = new Uri("https://localhost")
    });

    [Fact]
    public async Task Account_with_only_ChatRoomGrant_passes_oidc_until_revoked()
    {
        string token;
        using (var scope = _factory.Services.CreateScope())
        {
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await invites.MintAsync(Guid.NewGuid(), "oidc rtd", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            token = minted;
        }

        using var client = NewClient();
        using var opened = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, opened.StatusCode);

        var identity = $"rtd-{Guid.NewGuid():N}";
        using var registered = await RegistrationKit.RegisterAsync(client, identity, agree: true);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var accountId = _factory.AccountId(identity);

        // Verify standing: only ChatRoomGrant("rtd"), no Estate, no ChatInvitedAtUtc.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var snapshot = await ChatEntitlements.ResolveByAccountIdAsync(db, accountId, CancellationToken.None);
            Assert.NotNull(snapshot);
            Assert.True(snapshot!.CanChat);
            Assert.True(snapshot.ScopedOnly);
            Assert.False(snapshot.UnscopedChatInvite);
            Assert.Empty(snapshot.Estates);
            Assert.Equal(["rtd"], snapshot.Rooms);
        }

        // Complete OIDC authorize + token + userinfo.
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        var state = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var nonce = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var authPath = "/connect/authorize?response_type=code" +
            $"&client_id={Uri.EscapeDataString(OidcTestKit.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(OidcTestKit.RedirectUri)}" +
            "&scope=openid%20profile" +
            $"&state={state}&nonce={nonce}&code_challenge={challenge}&code_challenge_method=S256";

        var authResponse = await client.GetAsync(authPath);
        for (var hops = 0; hops < 4 && authResponse.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found; hops++)
        {
            var next = authResponse.Headers.Location!;
            if (next.GetLeftPart(UriPartial.Path).StartsWith(OidcTestKit.RedirectUri, StringComparison.Ordinal))
            {
                break;
            }

            authResponse.Dispose();
            authResponse = await client.GetAsync(next.IsAbsoluteUri ? next.PathAndQuery : next.OriginalString);
        }

        var callbackQuery = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(authResponse.Headers.Location!.Query);
        var code = callbackQuery["code"].ToString();
        Assert.False(string.IsNullOrEmpty(code));

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "/connect/token");
        tokenRequest.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{OidcTestKit.ClientId}:{_factory.Kit.ClientSecret}")));
        tokenRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = OidcTestKit.RedirectUri,
            ["code_verifier"] = verifier
        });
        using var bare = NewClient();
        using var tokenResponse = await bare.SendAsync(tokenRequest);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var accessToken = tokens.GetProperty("access_token").GetString()!;

        using var userinfoReq = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        userinfoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var userinfoRes = await bare.SendAsync(userinfoReq);
        Assert.Equal(HttpStatusCode.OK, userinfoRes.StatusCode);

        // Revoke the ChatRoomGrant -> ChatRefusalAsync refuses with NotInvitedDescription and userinfo returns 403.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var grant = await db.ChatRoomGrants.SingleAsync(x => x.UserAccountId == accountId && x.RevokedAtUtc == null);
            grant.RevokedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();

            var refusal = await OidcEndpoints.ChatRefusalAsync(db, accountId.ToString("D"), CancellationToken.None);
            Assert.Equal(OidcEndpoints.NotInvitedDescription, refusal);
        }

        using var deniedInfoReq = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        deniedInfoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var deniedInfoRes = await bare.SendAsync(deniedInfoReq);
        Assert.Equal(HttpStatusCode.Forbidden, deniedInfoRes.StatusCode);
    }

    [Fact]
    public async Task Revoking_ChatRoomGrant_causes_logout_reconciler_to_emit_backchannel_logout_and_revoke_authorizations()
    {
        using var logoutFactory = new OidcLogoutFactory();
        string token;
        using (var scope = logoutFactory.Services.CreateScope())
        {
            var invites = scope.ServiceProvider.GetRequiredService<ChatInviteService>();
            var (_, minted) = await invites.MintAsync(Guid.NewGuid(), "reconciler rtd", "rtd", maxUses: null, lifetime: null, CancellationToken.None);
            token = minted;
        }

        using var client = logoutFactory.CreateClient(logoutFactory.HostClientOptions());
        using var opened = await client.OpenInviteAsync(token);
        Assert.Equal(HttpStatusCode.Redirect, opened.StatusCode);

        var identity = $"reconcile-rtd-{Guid.NewGuid():N}";
        using var registered = await RegistrationKit.RegisterAsync(client, identity, agree: true);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var accountId = logoutFactory.AccountId(identity);
        var subject = accountId.ToString("D");

        // Complete OIDC authorize + token so MAS holds a valid OpenIddict authorization.
        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(48));
        var state = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(24));
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var response = await client.GetAsync(
            "/connect/authorize?response_type=code" +
            $"&client_id={Uri.EscapeDataString(OidcTestKit.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(OidcTestKit.RedirectUri)}" +
            $"&scope=openid%20profile&state={state}&nonce=n-{state}" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
        for (var hops = 0; hops < 4 && response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found; hops++)
        {
            var next = response.Headers.Location!;
            if (next.GetLeftPart(UriPartial.Path).StartsWith(OidcTestKit.RedirectUri, StringComparison.Ordinal))
            {
                break;
            }

            response.Dispose();
            response = await client.GetAsync(next.IsAbsoluteUri ? next.PathAndQuery : next.OriginalString);
        }

        var code = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(response.Headers.Location!.Query)["code"].ToString();
        response.Dispose();

        using var bare = logoutFactory.CreateClient(logoutFactory.HostClientOptions());
        using var exchange = new HttpRequestMessage(HttpMethod.Post, "/connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = OidcTestKit.RedirectUri,
                ["code_verifier"] = verifier
            })
        };
        exchange.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{OidcTestKit.ClientId}:{logoutFactory.Kit.ClientSecret}")));
        using var exchanged = await bare.SendAsync(exchange);
        Assert.Equal(HttpStatusCode.OK, exchanged.StatusCode);

        Assert.True(logoutFactory.ValidAuthorizations(subject) > 0);

        // Before revocation, reconciler leaves the session alone.
        await logoutFactory.Reconciler.ReconcileOnceAsync(CancellationToken.None);
        Assert.Empty(logoutFactory.Mas.LogoutTokens());
        Assert.True(logoutFactory.ValidAuthorizations(subject) > 0);

        // Revoke the ChatRoomGrant -> reconciler emits back-channel logout and revokes authorizations.
        using (var scope = logoutFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
            var grant = await db.ChatRoomGrants.SingleAsync(x => x.UserAccountId == accountId && x.RevokedAtUtc == null);
            grant.RevokedAtUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        await logoutFactory.Reconciler.ReconcileOnceAsync(CancellationToken.None);

        var logoutToken = new JsonWebToken(Assert.Single(logoutFactory.Mas.LogoutTokens()));
        Assert.Equal(subject, logoutToken.Subject);
        Assert.Equal(0, logoutFactory.ValidAuthorizations(subject));
    }
}
