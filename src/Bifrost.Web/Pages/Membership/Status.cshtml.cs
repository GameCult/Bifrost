using Bifrost.Web.Domain;
using System.Security.Claims;
using Bifrost.Web.Features.Membership;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Bifrost.Web.Pages.Membership;

[Authorize]
public sealed class StatusModel(ICurrentBifrostActorAccessor actorAccessor) : PageModel
{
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
    }
}
