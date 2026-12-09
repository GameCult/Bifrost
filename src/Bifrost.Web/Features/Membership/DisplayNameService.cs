using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Shared;
using Microsoft.EntityFrameworkCore;

namespace Bifrost.Web.Features.Membership;

public sealed record DisplayNameValidationResult(bool IsValid, string CleanedName, string? Error)
{
    public static DisplayNameValidationResult Valid(string cleanedName) => new(true, cleanedName, null);

    public static DisplayNameValidationResult Invalid(string error) => new(false, string.Empty, error);
}

public sealed record DisplayNameUpdateResult(bool Succeeded, string DisplayName, string? Error)
{
    public static DisplayNameUpdateResult Success(string displayName) => new(true, displayName, null);

    public static DisplayNameUpdateResult Failure(string error) => new(false, string.Empty, error);
}

public sealed class DisplayNameService(
    BifrostDbContext dbContext,
    AuditTrailService auditTrailService,
    TimeProvider timeProvider)
{
    public const int MaxLength = 80;

    public static DisplayNameValidationResult Validate(string? raw)
    {
        if (raw is not null)
        {
            foreach (var ch in raw)
            {
                if (char.IsControl(ch) || IsBidiControl(ch))
                {
                    return DisplayNameValidationResult.Invalid("Display name contains unsupported control characters.");
                }
            }
        }

        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return DisplayNameValidationResult.Invalid("Display name is required.");
        }

        if (trimmed.Length > MaxLength)
        {
            return DisplayNameValidationResult.Invalid($"Display name must be at most {MaxLength} characters.");
        }

        return DisplayNameValidationResult.Valid(trimmed);
    }

    public async Task<DisplayNameUpdateResult> UpdateAsync(
        Guid accountId,
        string? rawDisplayName,
        CancellationToken cancellationToken)
    {
        var validation = Validate(rawDisplayName);
        if (!validation.IsValid)
        {
            return DisplayNameUpdateResult.Failure(validation.Error!);
        }

        var account = await dbContext.UserAccounts
            .Include(x => x.Membership)
            .Include(x => x.MemberProfile)
            .SingleOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (account is null)
        {
            return DisplayNameUpdateResult.Failure("Account not found.");
        }

        if (account.Membership?.Status == MembershipStatus.Suspended)
        {
            return DisplayNameUpdateResult.Failure("Suspended accounts cannot change their display name.");
        }

        var cleaned = validation.CleanedName;
        var now = timeProvider.GetUtcNow();
        account.DisplayName = cleaned;
        if (account.MemberProfile is not null)
        {
            account.MemberProfile.Nickname = cleaned;
            account.MemberProfile.UpdatedAtUtc = now;
        }

        await auditTrailService.RecordAsync(
            account.Id,
            nameof(UserAccount),
            account.Id,
            "account.display_name.updated",
            $"Updated display name to {cleaned}.",
            cancellationToken);

        return DisplayNameUpdateResult.Success(cleaned);
    }

    private static bool IsBidiControl(char ch) =>
        ch == '\u061C'
        || ch == '\u200E'
        || ch == '\u200F'
        || (ch >= '\u202A' && ch <= '\u202E')
        || (ch >= '\u2066' && ch <= '\u2069');
}
