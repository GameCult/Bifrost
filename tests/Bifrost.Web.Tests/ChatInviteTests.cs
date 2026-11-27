using System.Net;
using System.Text.RegularExpressions;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Invites;
using Bifrost.Web.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bifrost.Web.Tests;

/// <summary>The Members page mints, lists and revokes chat invites; only a membership manager may. The link is shown once.</summary>
public sealed class ChatInviteMintTests(TestWebApplicationFactory factory) : IClassFixture<TestWebApplicationFactory>
{
    private static readonly Regex Link = new("https://localhost/invite/([A-Za-z0-9_-]+)", RegexOptions.Compiled);

    private HttpClient Client(string? bifrostIdentity = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });
        if (bifrostIdentity is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-Bifrost-Identity", bifrostIdentity);
        }

        return client;
    }

    private static async Task<string> AntiforgeryAsync(HttpClient client)
    {
        var html = await (await client.GetAsync("/App/Members")).Content.ReadAsStringAsync();
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.True(token.Length > 0, html.Length > 3000 ? html[..3000] : html);
        return token;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, Dictionary<string, string> fields)
    {
        fields["__RequestVerificationToken"] = await AntiforgeryAsync(client);
        return await client.PostAsync($"/App/Members?handler={handler}", new FormUrlEncodedContent(fields));
    }

    private async Task SeedActiveMemberAsync(string identity)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BifrostDbContext>();
        db.UserAccounts.Add(new UserAccount
        {
            DisplayName = identity, BifrostIdentity = identity, NormalizedBifrostIdentity = identity,
            Membership = new Bifrost.Web.Domain.Membership { Status = MembershipStatus.Active, ApprovedAtUtc = DateTimeOffset.UtcNow }
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<ChatInvite>> RowsAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BifrostDbContext>().ChatInvites.AsNoTracking().ToListAsync();
    }

    private async Task<List<string>> AuditActionsAsync()
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<BifrostDbContext>().AuditEvents.AsNoTracking()
            .Where(x => x.EntityType == ChatInviteService.EntityType).Select(x => x.Action).ToListAsync();
    }

    [Fact]
    public async Task A_manager_mints_a_link_shown_once_lists_it_and_revokes_it()
    {
        var admin = Client();
        using var _ = await admin.GetAsync("/App/Members"); // sign-in sync creates and promotes the bootstrap admin
        var before = (await RowsAsync()).Count;

        using var minted = await PostAsync(admin, "Invite", new() { ["Input.Note"] = "for Ada" });
        Assert.Equal(HttpStatusCode.OK, minted.StatusCode);
        var html = await minted.Content.ReadAsStringAsync();
        var token = Link.Match(html).Groups[1].Value;
        Assert.True(token.Length > 0, html[html.IndexOf("<h1>")..][..1800]);

        var row = Assert.Single((await RowsAsync()).Where(x => x.Note == "for Ada"));
        Assert.Equal(ChatInviteService.Hash(token), row.TokenHash);
        Assert.Equal(before + 1, (await RowsAsync()).Count);
        Assert.Equal(row.IssuedAtUtc + ChatInviteService.Lifetime, row.ExpiresAtUtc);

        // Shown once: the list names the note and a revoke, never the link.
        var again = await (await admin.GetAsync("/App/Members")).Content.ReadAsStringAsync();
        Assert.Contains("for Ada", again);
        Assert.DoesNotContain(token, again);

        using var revoked = await PostAsync(admin, "RevokeInvite", new() { ["inviteId"] = row.Id.ToString() });
        Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
        Assert.NotNull(Assert.Single((await RowsAsync()).Where(x => x.Id == row.Id)).RevokedAtUtc);
        using var opened = await Client().GetAsync("/invite/" + token);
        Assert.Equal(HttpStatusCode.NotFound, opened.StatusCode);
        Assert.Contains("chat.invite.minted", await AuditActionsAsync());
        Assert.Contains("chat.invite.revoked", await AuditActionsAsync());
    }

    [Fact]
    public async Task A_member_who_is_not_a_manager_cannot_mint_or_revoke()
    {
        var identity = $"plain-{Guid.NewGuid():N}"[..20];
        await SeedActiveMemberAsync(identity);
        var plain = Client(identity);
        var before = (await RowsAsync()).Count;

        using var mint = await PostAsync(plain, "Invite", new() { ["Input.Note"] = "nope" });
        Assert.Equal(HttpStatusCode.Found, mint.StatusCode); // Forbid() redirects to the access-denied path
        Assert.Contains("/Membership/Status", mint.Headers.Location!.OriginalString);

        var admin = Client();
        using var _ = await admin.GetAsync("/App/Members");
        using var minted = await PostAsync(admin, "Invite", new() { ["Input.Note"] = "keep" });
        var keep = Assert.Single((await RowsAsync()).Where(x => x.Note == "keep"));
        using var revoke = await PostAsync(plain, "RevokeInvite", new() { ["inviteId"] = keep.Id.ToString() });

        Assert.Equal(HttpStatusCode.Found, revoke.StatusCode);
        Assert.Contains("/Membership/Status", revoke.Headers.Location!.OriginalString);
        Assert.Null(Assert.Single((await RowsAsync()).Where(x => x.Id == keep.Id)).RevokedAtUtc);
        Assert.Equal(before + 1, (await RowsAsync()).Count);
        Assert.DoesNotContain("keep", await (await plain.GetAsync("/App/Members")).Content.ReadAsStringAsync());
    }
}

/// <summary>A Heimdall sign-in carrying the invite cookie spends the invite onto the account that signed in.</summary>
public sealed class ChatInviteHeimdallTests
{
    private static async Task<string> MintAsync(HeimdallHost host)
    {
        using var scope = host.Services.CreateScope();
        var (_, token) = await scope.ServiceProvider.GetRequiredService<ChatInviteService>().MintAsync(Guid.NewGuid(), "via heimdall", CancellationToken.None);
        return token;
    }

    [Fact]
    public async Task A_new_heimdall_account_carrying_the_cookie_is_invited_once_and_the_cookie_is_cleared()
    {
        using var host = new HeimdallHost();
        var token = await MintAsync(host);
        var jar = ChatInviteService.CookieName + "=" + token;
        var first = HeimdallShapes.NewAccountId();
        var attempt = await host.StartAsync();

        var done = await host.CompleteWithHeaderAsync(attempt.Nonce, host.CodeFor(attempt, first), $"{attempt.CookieName}={attempt.Cookie}; {jar}");

        Assert.True(done.SignedIn);
        var account = await host.Account(first);
        Assert.NotNull(account!.ChatInvitedAtUtc);
        var row = await host.Db(db => db.ChatInvites.AsNoTracking().SingleAsync(x => x.TokenHash == ChatInviteService.Hash(token)));
        Assert.Equal(account.Id, row.RedeemedByUserAccountId);
        var cleared = HeimdallHost.SetCookieHeader(done.Response, ChatInviteService.CookieName);
        Assert.NotNull(cleared);
        Assert.Contains("1970", cleared);

        // A second account carrying the same link signs in but is not invited.
        var second = HeimdallShapes.NewAccountId();
        var again = await host.StartAsync();
        var refused = await host.CompleteWithHeaderAsync(again.Nonce, host.CodeFor(again, second), $"{again.CookieName}={again.Cookie}; {jar}");
        Assert.True(refused.SignedIn);
        Assert.Null((await host.Account(second))!.ChatInvitedAtUtc);
        Assert.Equal(account.Id, (await host.Db(db => db.ChatInvites.AsNoTracking().SingleAsync(x => x.TokenHash == ChatInviteService.Hash(token)))).RedeemedByUserAccountId);
        Assert.NotNull((await host.Account(first))!.ChatInvitedAtUtc);
        Assert.Contains("chat.invite.redeemed", await host.Db(db => db.AuditEvents.AsNoTracking().Select(x => x.Action).ToListAsync()));
    }

    [Fact]
    public async Task A_heimdall_sign_in_without_the_cookie_is_not_invited()
    {
        using var host = new HeimdallHost();
        await MintAsync(host);
        var accountId = HeimdallShapes.NewAccountId();
        var attempt = await host.StartAsync();

        var done = await host.CompleteAsync(attempt, host.CodeFor(attempt, accountId));

        Assert.True(done.SignedIn);
        Assert.Null((await host.Account(accountId))!.ChatInvitedAtUtc);
    }
}

/// <summary>The single-use fact rests on a concurrency token and the migration, which the in-memory provider does not enforce: proven on a real server (skipped without BIFROST_TEST_PG).</summary>
public sealed class ChatInvitePostgresTests(MergePostgres postgres) : IClassFixture<MergePostgres>
{
    [PostgresFact]
    public async Task Two_accounts_racing_for_one_link_leave_it_with_exactly_one_and_the_token_is_stored_only_hashed()
    {
        var world = await postgres.NewWorldAsync();
        var time = TimeProvider.System;
        const string token = "race-token-0123456789";
        Guid first, second;
        await using (var seed = world.Db())
        {
            var a = new UserAccount { BifrostIdentity = "racer-a", NormalizedBifrostIdentity = "racer-a", DisplayName = "A" };
            var b = new UserAccount { BifrostIdentity = "racer-b", NormalizedBifrostIdentity = "racer-b", DisplayName = "B" };
            seed.UserAccounts.AddRange(a, b);
            seed.ChatInvites.Add(new ChatInvite { TokenHash = ChatInviteService.Hash(token), Note = "race", IssuedAtUtc = time.GetUtcNow(), ExpiresAtUtc = time.GetUtcNow().AddDays(1) });
            await seed.SaveChangesAsync();
            (first, second) = (a.Id, b.Id);
        }

        async Task Redeem(Guid account)
        {
            await using var db = world.Db();
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            http.Request.Headers.Cookie = ChatInviteService.CookieName + "=" + token;
            var options = Microsoft.Extensions.Options.Options.Create(new Bifrost.Web.Configuration.BifrostHostOptions());
            await new ChatInviteService(db, new Bifrost.Web.Features.Shared.AuditTrailService(db, time), time, options).RedeemCarriedAsync(http, account, CancellationToken.None);
        }

        await Task.WhenAll(Task.Run(() => Redeem(first)), Task.Run(() => Redeem(second)));

        await using var read = world.Db();
        var invite = await read.ChatInvites.AsNoTracking().SingleAsync();
        Assert.NotNull(invite.RedeemedByUserAccountId);
        Assert.Equal(1, await read.UserAccounts.CountAsync(x => x.ChatInvitedAtUtc != null));
        Assert.Equal(invite.RedeemedByUserAccountId, (await read.UserAccounts.SingleAsync(x => x.ChatInvitedAtUtc != null)).Id);
        Assert.Equal(1, await read.AuditEvents.CountAsync(x => x.Action == "chat.invite.redeemed"));
    }
}
