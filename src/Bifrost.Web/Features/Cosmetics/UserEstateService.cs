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
/// if refunds or disputes drop net spend below the threshold. Suspension gating remains owned solely by
/// <see cref="Invites.ChatEntitlements"/>.
/// </summary>
public sealed class UserEstateService(
    BifrostDbContext db,
    AuditTrailService audit,
    TimeProvider time)
{
    public const long UserEstateThresholdCoins = 1000L;
    private const string CurrentUserIndex = "UX_TierSnapshots_MembershipId_CurrentUser";
    private const string MembershipUserAccountIndex = "IX_Memberships_UserAccountId";
    private const int MaxRefreshAttempts = 3;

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
        for (int attempt = 0; ; attempt++)
        {
            await using var tx = await CosmeticPersistenceHelpers.BeginRelationalTransactionAsync(db, ct);

            Domain.Membership? membership;
            if (db.Database.IsRelational())
            {
                membership = await db.Memberships
                    .FromSqlInterpolated($"SELECT * FROM \"Memberships\" WHERE \"UserAccountId\" = {userAccountId} FOR UPDATE")
                    .SingleOrDefaultAsync(ct);
            }
            else
            {
                membership = await db.Memberships
                    .SingleOrDefaultAsync(x => x.UserAccountId == userAccountId, ct);
            }

            var now = time.GetUtcNow();
            bool membershipCreated = false;

            if (membership is null)
            {
                bool accountExists = await db.UserAccounts
                    .AsNoTracking()
                    .AnyAsync(x => x.Id == userAccountId, ct);
                if (!accountExists)
                {
                    if (tx is not null)
                    {
                        await tx.RollbackAsync(ct);
                    }

                    return false;
                }

                membership = new Domain.Membership
                {
                    UserAccountId = userAccountId,
                    Status = MembershipStatus.Authenticated,
                    CreatedAtUtc = now
                };
                db.Memberships.Add(membership);
                membershipCreated = true;
            }

            long netCoins = await ComputeNetConfirmedCoinsAsync(userAccountId, ct);
            bool eligible = netCoins >= UserEstateThresholdCoins;

            var currentUserSnapshots = membershipCreated
                ? new List<TierSnapshot>()
                : await db.TierSnapshots
                    .Where(x => x.MembershipId == membership.Id && x.Kind == TierSnapshotKind.User && x.IsCurrent)
                    .ToListAsync(ct);

            try
            {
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
                            MembershipId = membership.Id,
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
                            membership.Id,
                            "estate.user.granted",
                            $"Granted User Estate for account {userAccountId:D}; net confirmed spend {netCoins} EUR cents.",
                            ct);
                        if (tx is not null)
                        {
                            await tx.CommitAsync(ct);
                        }
                    }
                    else if (membershipCreated)
                    {
                        await db.SaveChangesAsync(ct);
                        if (tx is not null)
                        {
                            await tx.CommitAsync(ct);
                        }
                    }
                    else if (tx is not null)
                    {
                        await tx.RollbackAsync(ct);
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
                            membership.Id,
                            "estate.user.revoked",
                            $"Revoked User Estate for account {userAccountId:D}; net confirmed spend {netCoins} EUR cents.",
                            ct);
                        if (tx is not null)
                        {
                            await tx.CommitAsync(ct);
                        }
                    }
                    else if (membershipCreated)
                    {
                        await db.SaveChangesAsync(ct);
                        if (tx is not null)
                        {
                            await tx.CommitAsync(ct);
                        }
                    }
                    else if (tx is not null)
                    {
                        await tx.RollbackAsync(ct);
                    }
                }

                return eligible;
            }
            catch (DbUpdateException error) when (
                attempt < MaxRefreshAttempts - 1 &&
                (CosmeticPersistenceHelpers.IsUniqueViolation(error, CurrentUserIndex) ||
                 CosmeticPersistenceHelpers.IsUniqueViolation(error, MembershipUserAccountIndex)))
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(ct);
                }

                db.ChangeTracker.Clear();
            }
        }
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
