using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Invites;

/// <summary>
/// The one owner of chat invites. An operator mints an unscoped or channel-scoped, single-use or multi-use link
/// (<see cref="MintAsync"/>; the payment ledger will mint the same record), a visitor who opens it carries the token
/// in a short cookie through sign-in, and every sign-in path ends in <see cref="RedeemCarriedAsync"/>, which spends
/// the invite onto the signed-in account. Only the SHA-256 of the token is stored.
/// </summary>
public sealed partial class ChatInviteService(BifrostDbContext db, AuditTrailService audit, TimeProvider time, IOptions<BifrostHostOptions> host)
{
    public const string CookieName = BifrostCookies.HostPrefix + "bifrost_chat_invite";
    public const string EntityType = "ChatInvite";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromHours(1);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex RoomAliasPattern();

    /// <summary>The link an operator sends: the public base URL plus the invite path.</summary>
    public string LinkFor(string token) => host.Value.PublicBaseUrl.TrimEnd('/') + "/invite#" + token;

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>
    /// Normalizes an optional channel alias (e.g. "#RTD" -> "rtd"). Returns null for null/whitespace;
    /// throws <see cref="ArgumentException"/> if non-empty and not a valid 1-64 character lowercase slug.
    /// </summary>
    public static string? NormalizeRoomAlias(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        var normalized = trimmed.ToLowerInvariant();
        if (!RoomAliasPattern().IsMatch(normalized))
        {
            throw new ArgumentException("Room alias must be 1-64 characters matching ^[a-z0-9][a-z0-9._-]{0,63}$.", nameof(raw));
        }

        return normalized;
    }

    /// <summary>Mints a single-use unscoped chat invite with the default 14-day lifetime.</summary>
    public Task<(ChatInvite Invite, string Token)> MintAsync(Guid issuedBy, string note, CancellationToken cancellationToken) =>
        MintAsync(issuedBy, note, roomAlias: null, maxUses: 1, lifetime: Lifetime, cancellationToken);

    /// <summary>Mints an invite with optional room scope, use cap, and lifetime, returning the token once.</summary>
    public async Task<(ChatInvite Invite, string Token)> MintAsync(
        Guid issuedBy,
        string note,
        string? roomAlias,
        int? maxUses,
        TimeSpan? lifetime,
        CancellationToken cancellationToken)
    {
        var normalizedRoom = NormalizeRoomAlias(roomAlias);
        if (maxUses is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUses), "MaxUses must be greater than zero when specified.");
        }

        if (lifetime is { } span && span <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Lifetime must be positive when specified.");
        }

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var invite = new ChatInvite
        {
            TokenHash = Hash(token),
            Note = note.Trim(),
            RoomAlias = normalizedRoom,
            MaxUses = maxUses,
            UseCount = 0,
            IssuedByUserAccountId = issuedBy,
            IssuedAtUtc = now,
            ExpiresAtUtc = lifetime is { } duration ? now + duration : null
        };
        db.ChatInvites.Add(invite);
        var scopeLabel = normalizedRoom is null ? "chat invite" : $"#{normalizedRoom} chat invite";
        var limitLabel = maxUses is { } cap ? $" (max {cap} {(cap == 1 ? "use" : "uses")})" : " (unlimited uses)";
        await audit.RecordAsync(issuedBy, EntityType, invite.Id, "chat.invite.minted", $"Minted a {scopeLabel}{limitLabel}: {invite.Note}", cancellationToken);
        return (invite, token);
    }

    /// <summary>
    /// Revokes any unrevoked invite that is not an already-spent single-use invite.
    /// Multi-use invites can be revoked at any time even after <see cref="ChatInvite.UseCount"/> &gt; 0.
    /// </summary>
    public async Task<bool> RevokeAsync(Guid inviteId, Guid revokedBy, CancellationToken cancellationToken)
    {
        var invite = await db.ChatInvites.SingleOrDefaultAsync(x => x.Id == inviteId, cancellationToken);
        if (invite is null
            || invite.RevokedAtUtc is not null
            || (invite.MaxUses == 1 && (invite.RedeemedAtUtc is not null || invite.UseCount >= 1)))
        {
            return false;
        }

        invite.RevokedAtUtc = time.GetUtcNow();
        try
        {
            await audit.RecordAsync(revokedBy, EntityType, invite.Id, "chat.invite.revoked", $"Revoked a chat invite: {invite.Note}", cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return false;
        }

        return true;
    }

    /// <summary>Unrevoked, unexhausted invites, newest first (expired ones included, so they can be seen and revoked).</summary>
    public Task<List<ChatInvite>> PendingAsync(CancellationToken cancellationToken) =>
        db.ChatInvites.AsNoTracking()
            .Where(x => x.RevokedAtUtc == null
                && (x.MaxUses == null || x.UseCount < x.MaxUses)
                && !(x.MaxUses == 1 && x.RedeemedAtUtc != null))
            .OrderByDescending(x => x.IssuedAtUtc)
            .ToListAsync(cancellationToken);

    public static bool IsLive(ChatInvite invite, DateTimeOffset now) =>
        invite.RevokedAtUtc is null
        && (invite.ExpiresAtUtc is null || invite.ExpiresAtUtc > now)
        && (invite.MaxUses is null || invite.UseCount < invite.MaxUses)
        && !(invite.MaxUses == 1 && invite.RedeemedAtUtc is not null);

    /// <summary>Returns the invite when the token names an unrevoked, unexpired, unexhausted invite; otherwise null.</summary>
    public async Task<ChatInvite?> FindLiveAsync(string token, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var hash = Hash(token);
        var invite = await db.ChatInvites.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);
        return invite is not null && IsLive(invite, now) ? invite : null;
    }

    /// <summary>True when the token names an invite that is live now.</summary>
    public async Task<bool> IsLiveAsync(string token, CancellationToken cancellationToken) =>
        await FindLiveAsync(token, cancellationToken) is not null;

    public void Carry(HttpContext http, string token) =>
        http.Response.Cookies.Append(CookieName, token, CookieOptions(CookieLifetime));

    /// <summary>
    /// The one redemption, called after every sign-in. A request carrying the cookie spends the invite onto this account in one save and
    /// clears the cookie. Accounts that already hold the offered standing keep the invite unspent. Concurrent multi-use redemptions
    /// retry on <see cref="DbUpdateConcurrencyException"/>; single-use races have one winner.
    /// </summary>
    public async Task RedeemCarriedAsync(HttpContext http, Guid accountId, CancellationToken cancellationToken)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var token) || string.IsNullOrEmpty(token))
        {
            return;
        }

        http.Response.Cookies.Delete(CookieName, CookieOptions(null));
        var hash = Hash(token);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = time.GetUtcNow();
            var invite = await db.ChatInvites.SingleOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);
            var account = await db.UserAccounts
                .Include(x => x.Membership!)
                    .ThenInclude(x => x.TierSnapshots)
                .SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
            if (invite is null || account is null || !IsLive(invite, now))
            {
                return;
            }

            var entitlements = await ChatEntitlements.ResolveAsync(db, account, cancellationToken);
            if (entitlements.Status == "suspended")
            {
                return;
            }

            if (invite.RoomAlias is null)
            {
                if (entitlements.UnscopedChatInvite || entitlements.Estates.Count > 0)
                {
                    return;
                }

                invite.UseCount++;
                if (invite.MaxUses == 1)
                {
                    invite.RedeemedByUserAccountId = account.Id;
                    invite.RedeemedAtUtc = now;
                }

                account.ChatInvitedAtUtc = now;
                try
                {
                    await audit.RecordAsync(account.Id, EntityType, invite.Id, "chat.invite.redeemed", $"Redeemed a chat invite: {invite.Note}", cancellationToken);
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    var singleUse = invite.MaxUses == 1;
                    db.ChangeTracker.Clear();
                    if (singleUse)
                    {
                        return;
                    }
                }
            }
            else
            {
                if (entitlements.Estates.Count > 0 || entitlements.Rooms.Contains(invite.RoomAlias, StringComparer.Ordinal))
                {
                    return;
                }

                invite.UseCount++;
                if (invite.MaxUses == 1)
                {
                    invite.RedeemedByUserAccountId = account.Id;
                    invite.RedeemedAtUtc = now;
                }

                db.ChatRoomGrants.Add(new ChatRoomGrant
                {
                    UserAccountId = account.Id,
                    RoomAlias = invite.RoomAlias,
                    SourceInviteId = invite.Id,
                    GrantedAtUtc = now
                });

                try
                {
                    await audit.RecordAsync(account.Id, EntityType, invite.Id, "chat.room_grant.granted", $"Granted #{invite.RoomAlias} via invite: {invite.Note}", cancellationToken);
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    var singleUse = invite.MaxUses == 1;
                    db.ChangeTracker.Clear();
                    if (singleUse)
                    {
                        return;
                    }
                }
            }
        }
    }

    private static CookieOptions CookieOptions(TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = BifrostCookies.Path,
        MaxAge = maxAge
    };
}
