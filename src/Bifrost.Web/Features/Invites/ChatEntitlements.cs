using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bifrost.Web.Features.Invites;

public sealed record ChatEntitlementSnapshot(
    Guid AccountId,
    string Localpart,
    string Status,
    IReadOnlyList<string> Estates,
    bool UnscopedChatInvite,
    IReadOnlyList<string> Rooms,
    bool CanChat,
    bool ScopedOnly);

/// <summary>
/// Single shared authority for who may hold a chat session and what standing they have.
/// Consumed by the OIDC endpoints, the back-channel logout reconciler, invite redemption,
/// and the internal loopback entitlement endpoint.
/// </summary>
public static class ChatEntitlements
{
    public static async Task<ChatEntitlementSnapshot?> ResolveByAccountIdAsync(
        BifrostDbContext db,
        Guid accountId,
        CancellationToken ct)
    {
        var account = await db.UserAccounts
            .AsNoTracking()
            .Include(x => x.Membership!)
                .ThenInclude(x => x.TierSnapshots)
            .SingleOrDefaultAsync(x => x.Id == accountId, ct);

        return account is null ? null : await ResolveAsync(db, account, ct);
    }

    public static async Task<ChatEntitlementSnapshot?> ResolveByLocalpartAsync(
        BifrostDbContext db,
        string localpart,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(localpart))
        {
            return null;
        }

        var normalized = localpart.Trim().ToLowerInvariant();
        var account = await db.UserAccounts
            .AsNoTracking()
            .Include(x => x.Membership!)
                .ThenInclude(x => x.TierSnapshots)
            .SingleOrDefaultAsync(x => x.NormalizedBifrostIdentity == normalized, ct);

        return account is null ? null : await ResolveAsync(db, account, ct);
    }

    public static async Task<ChatEntitlementSnapshot> ResolveAsync(
        BifrostDbContext db,
        UserAccount account,
        CancellationToken ct)
    {
        if (account.Membership?.Status == MembershipStatus.Suspended)
        {
            return new ChatEntitlementSnapshot(
                account.Id,
                account.NormalizedBifrostIdentity,
                "suspended",
                [],
                false,
                [],
                false,
                false);
        }

        var estates = new List<string>(3);
        if (account.Membership?.Status == MembershipStatus.Active)
        {
            estates.Add("member");
        }

        if (account.Membership?.TierSnapshots.Any(x => x.Kind == TierSnapshotKind.Patron && x.IsCurrent) == true)
        {
            estates.Add("patron");
        }

        if (account.Membership?.TierSnapshots.Any(x => x.Kind == TierSnapshotKind.User && x.IsCurrent) == true)
        {
            estates.Add("user");
        }

        var rawRooms = await db.ChatRoomGrants
            .AsNoTracking()
            .Where(x => x.UserAccountId == account.Id && x.RevokedAtUtc == null)
            .OrderBy(x => x.RoomAlias)
            .Select(x => x.RoomAlias)
            .ToListAsync(ct);
        var rooms = rawRooms
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        var unscopedChatInvite = account.ChatInvitedAtUtc is not null;
        var canChat = estates.Count > 0 || unscopedChatInvite || rooms.Length > 0;
        var scopedOnly = canChat && estates.Count == 0 && !unscopedChatInvite;

        return new ChatEntitlementSnapshot(
            account.Id,
            account.NormalizedBifrostIdentity,
            "active",
            estates,
            unscopedChatInvite,
            rooms,
            canChat,
            scopedOnly);
    }
}
