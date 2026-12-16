using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bifrost.Web.Features.Cosmetics;

/// <summary>
/// Shared internal persistence and account-state helpers for the cosmetics &amp; CultCoin services.
/// </summary>
internal static class CosmeticPersistenceHelpers
{
    public static async Task<IDbContextTransaction?> BeginRelationalTransactionAsync(BifrostDbContext db, CancellationToken ct) =>
        db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

    public static async Task<(UserAccount? Account, bool IsSuspended)> LoadAccountAsync(
        BifrostDbContext db,
        Guid userAccountId,
        CancellationToken ct)
    {
        var account = await db.UserAccounts
            .AsNoTracking()
            .Include(x => x.Membership)
            .SingleOrDefaultAsync(x => x.Id == userAccountId, ct);
        return (account, account?.Membership?.Status == MembershipStatus.Suspended);
    }

    public static bool IsUniqueViolation(Exception error, string? constraintName = null)
    {
        for (var e = (Exception?)error; e is not null; e = e.InnerException)
        {
            if (e is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } pg &&
                (constraintName is null || string.Equals(pg.ConstraintName, constraintName, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    public static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
