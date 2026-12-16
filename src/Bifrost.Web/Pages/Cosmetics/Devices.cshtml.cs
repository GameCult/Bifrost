using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Cosmetics;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Bifrost.Web.Pages.Cosmetics;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DevicesModel(
    ICurrentBifrostActorAccessor actorAccessor,
    BifrostDbContext db,
    CosmeticTokenService tokenService,
    CosmeticKeyMaterial keyMaterial) : PageModel
{
    [BindProperty]
    public string DevicePublicKeyBase64 { get; set; } = string.Empty;

    [BindProperty]
    public string Label { get; set; } = string.Empty;

    [TempData]
    public string? Notice { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public CurrentBifrostActor Actor { get; private set; } = CurrentBifrostActor.Anonymous;

    public bool IsSuspended => Actor.Membership?.Status == MembershipStatus.Suspended;

    public bool IsIssuerConfigured => keyMaterial.IsConfigured;

    public IReadOnlyList<CosmeticDeviceBinding> Bindings { get; private set; } = [];

    /// <summary>
    /// Shown once directly in the POST response body (with <c>Cache-Control: no-store</c>),
    /// never persisted in TempData or cookies.
    /// </summary>
    public string? MintedTokenBase64 { get; private set; }

    public long? MintedExpiresAtUnix { get; private set; }

    public Guid? MintedBindingId { get; private set; }

    public string? InlineError { get; private set; }

    public string Fingerprint(string devicePublicKeyBase64) =>
        CosmeticTokenService.ComputePublicKeyFingerprint(devicePublicKeyBase64);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        await LoadBindingsAsync(Actor.UserAccount.Id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostBindManualAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            InlineError = "Suspended accounts cannot bind devices.";
            await LoadBindingsAsync(Actor.UserAccount.Id, ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        var result = await tokenService.BindDeviceAndMintDirectAsync(
            Actor.UserAccount.Id,
            DevicePublicKeyBase64,
            Label,
            ct);

        await LoadBindingsAsync(Actor.UserAccount.Id, ct);

        if (result.Status == CosmeticTokenIssueStatus.Issued)
        {
            MintedTokenBase64 = result.TokenBase64;
            MintedExpiresAtUnix = result.ExpiresAtUnix;
            MintedBindingId = result.BindingId;
            DevicePublicKeyBase64 = string.Empty;
            Label = string.Empty;
            return Page();
        }

        InlineError = result.Message;
        if (result.Status == CosmeticTokenIssueStatus.AccountSuspended)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
        }
        else if (result.Status == CosmeticTokenIssueStatus.InvalidRequest)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid bindingId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        var result = await tokenService.RevokeDeviceBindingAsync(Actor.UserAccount.Id, bindingId, ct);
        if (result.Status == DeviceBindingRevokeStatus.Revoked)
        {
            Notice = "Device binding revoked. Future silent refreshes from that device will be rejected.";
        }
        else if (result.Status == DeviceBindingRevokeStatus.AlreadyRevoked)
        {
            Notice = result.Message;
        }
        else
        {
            ErrorMessage = result.Message;
        }

        return RedirectToPage();
    }

    private async Task LoadBindingsAsync(Guid userAccountId, CancellationToken ct)
    {
        Bindings = await db.CosmeticDeviceBindings
            .AsNoTracking()
            .Where(x => x.UserAccountId == userAccountId)
            .OrderBy(x => x.RevokedAtUtc != null)
            .ThenByDescending(x => x.CreatedAtUtc)
            .ToListAsync(ct);
    }
}
