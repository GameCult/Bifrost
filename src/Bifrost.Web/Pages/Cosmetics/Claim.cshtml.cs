using Bifrost.Web.Domain;
using Bifrost.Web.Features.Cosmetics;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Bifrost.Web.Pages.Cosmetics;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ClaimModel(
    ICurrentBifrostActorAccessor actorAccessor,
    CosmeticTokenService tokenService,
    TimeProvider time) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public string? Code { get; set; }

    [TempData]
    public string? Notice { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public CurrentBifrostActor Actor { get; private set; } = CurrentBifrostActor.Anonymous;

    public bool IsSuspended => Actor.Membership?.Status == MembershipStatus.Suspended;

    public CosmeticDeviceClaim? Claim { get; private set; }

    public string? DeviceFingerprint { get; private set; }

    public string ClaimStateLabel { get; private set; } = string.Empty;

    public string ClaimStateTone { get; private set; } = string.Empty;

    public bool CanActOnClaim { get; private set; }

    public bool HasSubmittedCode => !string.IsNullOrWhiteSpace(Code);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        await LoadClaimAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostApproveAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            ErrorMessage = "Suspended accounts cannot approve device claims.";
            await LoadClaimAsync(ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        string normalizedCode = (Code ?? string.Empty).Trim().ToUpperInvariant();
        var result = await tokenService.ApproveDeviceClaimAsync(Actor.UserAccount.Id, normalizedCode, ct);
        if (result.Status == DeviceClaimApproveStatus.AccountSuspended)
        {
            ErrorMessage = result.Message;
            await LoadClaimAsync(ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        if (result.Status == DeviceClaimApproveStatus.Approved)
        {
            Notice = "Device approved. Return to RustToDust — it will pick up your entitlement token automatically.";
        }
        else
        {
            ErrorMessage = result.Message;
        }

        return RedirectToPage(new { code = normalizedCode });
    }

    public async Task<IActionResult> OnPostDenyAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            ErrorMessage = "Suspended accounts cannot act on device claims.";
            await LoadClaimAsync(ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        string normalizedCode = (Code ?? string.Empty).Trim().ToUpperInvariant();
        var result = await tokenService.DenyDeviceClaimAsync(Actor.UserAccount.Id, normalizedCode, ct);
        if (result.Status == DeviceClaimDenyStatus.AccountSuspended)
        {
            ErrorMessage = result.Message;
            await LoadClaimAsync(ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        if (result.Status == DeviceClaimDenyStatus.Denied)
        {
            Notice = "Device claim denied. The game client will not be authorized.";
        }
        else
        {
            ErrorMessage = result.Message;
        }

        return RedirectToPage(new { code = normalizedCode });
    }

    private async Task LoadClaimAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Code))
        {
            return;
        }

        Code = Code.Trim().ToUpperInvariant();
        Claim = await tokenService.FindDeviceClaimByCodeAsync(Code, ct);
        if (Claim is null)
        {
            ClaimStateLabel = "Not found";
            ClaimStateTone = "warning";
            CanActOnClaim = false;
            return;
        }

        DeviceFingerprint = CosmeticTokenService.ComputePublicKeyFingerprint(Claim.DevicePublicKeyBase64);
        var now = time.GetUtcNow();

        if (Claim.DeniedAtUtc is not null)
        {
            ClaimStateLabel = "Denied";
            ClaimStateTone = "danger";
            CanActOnClaim = false;
        }
        else if (Claim.ConsumedAtUtc is not null)
        {
            ClaimStateLabel = "Completed";
            ClaimStateTone = "success";
            CanActOnClaim = false;
        }
        else if (Claim.ApprovedAtUtc is not null)
        {
            bool approvedByCurrentUser = Claim.ApprovedByUserAccountId == Actor.UserAccount?.Id;
            ClaimStateLabel = approvedByCurrentUser ? "Approved (awaiting client)" : "Approved by another account";
            ClaimStateTone = approvedByCurrentUser ? "success" : "warning";
            CanActOnClaim = false;
        }
        else if (Claim.ExpiresAtUtc <= now)
        {
            ClaimStateLabel = "Expired";
            ClaimStateTone = "warning";
            CanActOnClaim = false;
        }
        else
        {
            ClaimStateLabel = "Pending approval";
            ClaimStateTone = string.Empty;
            CanActOnClaim = !IsSuspended;
        }
    }
}
