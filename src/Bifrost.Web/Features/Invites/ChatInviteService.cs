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

public enum InviteRedemptionOutcome
{
    InvalidOrExpired,
    Suspended,
    AlreadyEntitled,
    Redeemed
}

/// <summary>
/// The one owner of chat invites. An operator mints an unscoped or channel-scoped, single-use or multi-use link
/// (<see cref="MintAsync"/>; the payment ledger will mint the same record). An anonymous visitor carries the token
/// in a short cookie through sign-in and spends it via <see cref="RedeemCarriedAsync"/>; an already-signed-in visitor
/// redeems directly via <see cref="RedeemDirectAsync"/>. Only the SHA-256 of the token is stored.
/// </summary>
public sealed partial class ChatInviteService(BifrostDbContext db, AuditTrailService audit, TimeProvider time, IOptions<BifrostHostOptions> host)
{
    public const string CookieName = BifrostCookies.HostPrefix + "bifrost_chat_invite";
    public const string EntityType = "ChatInvite";
    private const string LiveRoomGrantIndex = "UX_ChatRoomGrants_UserAccountId_RoomAlias_Live";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);
    public static readonly TimeSpan CookieLifetime = TimeSpan.FromHours(1);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex RoomAliasPattern();

    /// <summary>The link an operator sends: the public base URL plus the invite path.</summary>
    public string LinkFor(string token) => host.Value.PublicBaseUrl.TrimEnd('/') + "/invite#" + token;

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    /// <summary>
    /// Normalizes an optional channel alias (e.g. "#RTD" -> "rtd"), returning null for null/whitespace or invalid aliases.
    /// </summary>
    public static string? TryNormalizeRoomAlias(string? raw)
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
        return RoomAliasPattern().IsMatch(normalized) ? normalized : null;
    }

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

        return TryNormalizeRoomAlias(raw)
            ?? throw new ArgumentException("Room alias must be 1-64 characters matching ^[a-z0-9][a-z0-9._-]{0,63}$.", nameof(raw));
    }

    /// <summary>
    /// Single authority for building the Matrix chat target URL for an optional room alias.
    /// </summary>
    public static string ChatTargetUrl(string? chatBaseUrl, string? roomAlias)
    {
        var baseUrl = string.IsNullOrWhiteSpace(chatBaseUrl)
            ? "https://chat.gamecult.org"
            : chatBaseUrl.Trim();
        var normalizedRoom = TryNormalizeRoomAlias(roomAlias);
        return normalizedRoom is null
            ? baseUrl
            : $"{baseUrl.TrimEnd('/')}/#/home/%23{Uri.EscapeDataString(normalizedRoom)}%3Agamecult.org/";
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

    public void ClearCarry(HttpContext http)
    {
        if (http.Request.Cookies.ContainsKey(CookieName))
        {
            http.Response.Cookies.Delete(CookieName, CookieOptions(null));
        }
    }

    /// <summary>
    /// Called after every sign-in. A request carrying the cookie clears it and delegates to <see cref="RedeemDirectAsync"/>.
    /// </summary>
    public async Task RedeemCarriedAsync(HttpContext http, Guid accountId, CancellationToken cancellationToken)
    {
        if (!http.Request.Cookies.TryGetValue(CookieName, out var token) || string.IsNullOrEmpty(token))
        {
            return;
        }

        http.Response.Cookies.Delete(CookieName, CookieOptions(null));
        await RedeemDirectAsync(accountId, token, cancellationToken);
    }

    /// <summary>
    /// The one redemption engine. Spends the invite onto <paramref name="accountId"/> when the invite is live and
    /// the account does not already hold the offered standing. Accounts that already hold the offered standing (or
    /// unscoped/Estate standing) keep the invite unspent. On relational Postgres, multi-use increments execute
    /// atomically in SQL inside a transaction; single-use and non-relational paths use optimistic concurrency with
    /// retry, and duplicate live room grants are absorbed idempotently.
    /// </summary>
    public async Task<InviteRedemptionOutcome> RedeemDirectAsync(Guid accountId, string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token))
        {
            return InviteRedemptionOutcome.InvalidOrExpired;
        }

        var hash = Hash(token);
        const int maxAttempts = 8;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var now = time.GetUtcNow();
            var invite = await db.ChatInvites.SingleOrDefaultAsync(x => x.TokenHash == hash, cancellationToken);
            var account = await db.UserAccounts
                .Include(x => x.Membership!)
                    .ThenInclude(x => x.TierSnapshots)
                .SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
            if (invite is null || account is null || !IsLive(invite, now))
            {
                return InviteRedemptionOutcome.InvalidOrExpired;
            }

            var entitlements = await ChatEntitlements.ResolveAsync(db, account, cancellationToken);
            if (entitlements.Status == "suspended")
            {
                return InviteRedemptionOutcome.Suspended;
            }

            var alreadyEntitled = invite.RoomAlias is null
                ? entitlements.UnscopedChatInvite || entitlements.Estates.Count > 0
                : entitlements.UnscopedChatInvite
                    || entitlements.Estates.Count > 0
                    || entitlements.Rooms.Contains(invite.RoomAlias, StringComparer.Ordinal);
            if (alreadyEntitled)
            {
                return InviteRedemptionOutcome.AlreadyEntitled;
            }

            if (db.Database.IsRelational() && invite.MaxUses != 1)
            {
                db.Entry(invite).State = EntityState.Detached;
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ChatInvites"
                    SET "UseCount" = "UseCount" + 1
                    WHERE "Id" = {invite.Id}
                      AND "RevokedAtUtc" IS NULL
                      AND ("ExpiresAtUtc" IS NULL OR "ExpiresAtUtc" > {now})
                      AND ("MaxUses" IS NULL OR "UseCount" < "MaxUses")
                    """, cancellationToken);
                if (affected == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return InviteRedemptionOutcome.InvalidOrExpired;
                }

                var (action, detail) = StageRedemption(invite, account, now, updateInviteRow: false);
                try
                {
                    await audit.RecordAsync(account.Id, EntityType, invite.Id, action, detail, cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return InviteRedemptionOutcome.Redeemed;
                }
                catch (DbUpdateException error) when (IsLiveGrantUniqueViolation(error))
                {
                    await tx.RollbackAsync(cancellationToken);
                    db.ChangeTracker.Clear();
                    return InviteRedemptionOutcome.AlreadyEntitled;
                }
            }

            var (auditAction, auditDetail) = StageRedemption(invite, account, now, updateInviteRow: true);
            try
            {
                await audit.RecordAsync(account.Id, EntityType, invite.Id, auditAction, auditDetail, cancellationToken);
                return InviteRedemptionOutcome.Redeemed;
            }
            catch (DbUpdateConcurrencyException)
            {
                var singleUse = invite.MaxUses == 1;
                db.ChangeTracker.Clear();
                if (singleUse)
                {
                    return InviteRedemptionOutcome.InvalidOrExpired;
                }
            }
            catch (DbUpdateException error) when (IsLiveGrantUniqueViolation(error))
            {
                db.ChangeTracker.Clear();
                return InviteRedemptionOutcome.AlreadyEntitled;
            }
        }

        return InviteRedemptionOutcome.InvalidOrExpired;
    }

    private (string Action, string Detail) StageRedemption(
        ChatInvite invite,
        UserAccount account,
        DateTimeOffset now,
        bool updateInviteRow)
    {
        if (updateInviteRow)
        {
            invite.UseCount++;
            if (invite.MaxUses == 1)
            {
                invite.RedeemedByUserAccountId = account.Id;
                invite.RedeemedAtUtc = now;
            }
        }

        if (invite.RoomAlias is null)
        {
            account.ChatInvitedAtUtc = now;
            return ("chat.invite.redeemed", $"Redeemed a chat invite: {invite.Note}");
        }

        db.ChatRoomGrants.Add(new ChatRoomGrant
        {
            UserAccountId = account.Id,
            RoomAlias = invite.RoomAlias,
            SourceInviteId = invite.Id,
            GrantedAtUtc = now
        });
        return ("chat.room_grant.granted", $"Granted #{invite.RoomAlias} via invite: {invite.Note}");
    }

    private static bool IsLiveGrantUniqueViolation(DbUpdateException error) =>
        error.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation,
            ConstraintName: LiveRoomGrantIndex
        };

    private static CookieOptions CookieOptions(TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = BifrostCookies.Path,
        MaxAge = maxAge
    };
}
