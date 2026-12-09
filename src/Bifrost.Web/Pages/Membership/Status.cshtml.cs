using Bifrost.Web.Domain;
using System.Security.Claims;
using Bifrost.Web.Features.Membership;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Bifrost.Web.Pages.Membership;

[Authorize]
public sealed class StatusModel(
    ICurrentBifrostActorAccessor actorAccessor,
    DisplayNameService displayNameService) : PageModel
{
    [BindProperty]
    public string DisplayNameInput { get; set; } = string.Empty;

    [TempData]
    public string? Notice { get; set; }

    /// <summary>Whether this session belongs to a Heimdall account whose logins the Linked accounts page can manage.</summary>
    public bool CanManageLogins => User.FindFirstValue(BifrostClaimTypes.HeimdallAccountId) is { Length: > 0 };

    public CurrentBifrostActor Actor { get; private set; } = CurrentBifrostActor.Anonymous;

    public string StatusLabel => Actor.Membership?.Status switch
    {
        MembershipStatus.Active => "Active member",
        MembershipStatus.PendingApproval => "Pending approval",
        MembershipStatus.Suspended => "Suspended",
        MembershipStatus.Authenticated => "Authenticated only",
        _ => "Unknown"
    };

    public string StatusTone => Actor.Membership?.Status switch
    {
        MembershipStatus.Active => "success",
        MembershipStatus.PendingApproval => "warning",
        MembershipStatus.Suspended => "danger",
        _ => string.Empty
    };

    public string StatusMessage => Actor.Membership?.Status switch
    {
        MembershipStatus.Active => "You can participate in projects, claim work, vote on motions, and view the ledger console.",
        MembershipStatus.PendingApproval => "An admin still needs to approve active participation.",
        MembershipStatus.Suspended => "Your account is currently suspended from active participation pending an admin review.",
        MembershipStatus.Authenticated => "You are signed in, but there is no approval on your account yet.",
        _ => "No membership record was found."
    };

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Actor = await actorAccessor.GetAsync(cancellationToken);
        DisplayNameInput = Actor.DisplayName;
    }

    public async Task<IActionResult> OnPostDisplayNameAsync(CancellationToken cancellationToken)
    {
        Actor = await actorAccessor.GetAsync(cancellationToken);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        var result = await displayNameService.UpdateAsync(Actor.UserAccount.Id, DisplayNameInput, cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddModelError(nameof(DisplayNameInput), result.Error!);
            return Page();
        }

        Notice = "Display name updated.";
        return RedirectToPage();
    }
}
