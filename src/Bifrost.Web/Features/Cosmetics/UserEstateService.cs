using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Shared;
using Microsoft.EntityFrameworkCore;

namespace Bifrost.Web.Features.Cosmetics;

public sealed record UserEstateState(
    long NetConfirmedCoins,
    long ThresholdCoins,
    bool HasUserEstate);

/// <summary>
/// Owns the <see cref="TierSnapshotKind.User"/> standing ("user" estate in <see cref="Invites.ChatEntitlements"/>).
/// Grants User Estate (<c>Weight = 0m</c>, excluded from governance voting weight) once cumulative net confirmed
/// fiat spend across <see cref="ExternalPaymentReceipts"/> reaches €10.00 (<c>1000</c> EUR cents), and revokes it
/// if refunds or disputes drop net spend below the threshold (or if the account is suspended).
/// </summary>
public sealed class UserEstateService(
    BifrostDbContext db,
    AuditTrailService audit,
    TimeProvider time)
{
    public const long UserEstateThresholdCoins = 1000L;

    public async Task<UserEstateState> GetStateAsync(Guid userAccountId, CancellationToken ct)
    {
        long netCoins = await ComputeNetConfirmedCoinsAsync(userAccountId, ct);

        bool hasUserEstate = await db.Memberships
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId && x.Status != MembershipStatus.Suspended)
            .AnyAsync(
                x => x.TierSnapshots.Any(s => s.Kind == TierSnapshotKind.User && s.IsCurrent),
                ct);

        return new UserEstateState(netCoins, UserEstateThresholdCoins, hasUserEstate);
    }

    public async Task<bool> RefreshUserEstateAsync(Guid userAccountId, CancellationToken ct)
    {
        var account = await db.UserAccounts
            .Include(x => x.Membership!)
                .ThenInclude(x => x.TierSnapshots)
            .SingleOrDefaultAsync(x => x.Id == userAccountId, ct);

        if (account is null)
        {
            return false;
        }

        long netCoins = await ComputeNetConfirmedCoinsAsync(userAccountId, ct);
        var now = time.GetUtcNow();
        bool membershipCreated = false;

        if (account.Membership is null)
        {
            var membership = new Domain.Membership
            {
                UserAccountId = account.Id,
                Status = MembershipStatus.Authenticated,
                CreatedAtUtc = now
            };
            db.Memberships.Add(membership);
            account.Membership = membership;
            membershipCreated = true;
        }

        bool eligible =
            netCoins >= UserEstateThresholdCoins &&
            account.Membership.Status != MembershipStatus.Suspended;

        var currentUserSnapshots = account.Membership.TierSnapshots
            .Where(x => x.Kind == TierSnapshotKind.User && x.IsCurrent)
            .ToList();

        if (eligible)
        {
            if (currentUserSnapshots.Count != 1)
            {
                foreach (var stale in currentUserSnapshots)
                {
                    stale.IsCurrent = false;
                }

                db.TierSnapshots.Add(new TierSnapshot
                {
                    MembershipId = account.Membership.Id,
                    Kind = TierSnapshotKind.User,
                    Label = "User Estate",
                    Weight = 0m,
                    IsCurrent = true,
                    EffectiveFromUtc = now,
                    CapturedAtUtc = now,
                    Notes = $"Net confirmed CultCoin spend reached {netCoins} EUR cents."
                });

                await audit.RecordAsync(
                    null,
                    nameof(TierSnapshot),
                    account.Membership.Id,
                    "estate.user.granted",
                    $"Granted User Estate for account {account.Id:D}; net confirmed spend {netCoins} EUR cents.",
                    ct);
            }
            else if (membershipCreated)
            {
                await db.SaveChangesAsync(ct);
            }
        }
        else
        {
            if (currentUserSnapshots.Count > 0)
            {
                foreach (var snapshot in currentUserSnapshots)
                {
                    snapshot.IsCurrent = false;
                }

                await audit.RecordAsync(
                    null,
                    nameof(TierSnapshot),
                    account.Membership.Id,
                    "estate.user.revoked",
                    $"Revoked User Estate for account {account.Id:D}; net confirmed spend {netCoins} EUR cents.",
                    ct);
            }
            else if (membershipCreated)
            {
                await db.SaveChangesAsync(ct);
            }
        }

        return eligible;
    }

    private async Task<long> ComputeNetConfirmedCoinsAsync(Guid userAccountId, CancellationToken ct)
    {
        long rawSum = await db.ExternalPaymentReceipts
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId)
            .SumAsync(x => (long?)(x.GrossCoins - x.RefundedCoins), ct) ?? 0L;

        return Math.Max(0L, rawSum);
    }
}
