using Bifrost.Web.Configuration;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Invites;
using Bifrost.Web.Features.Membership;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Pages.Invite;

[AllowAnonymous]
public sealed class AcceptedModel(
    ICurrentBifrostActorAccessor actorAccessor,
    DisplayNameService displayNameService,
    IOptions<InternalChatOptions> internalChatOptions) : PageModel
{
    public CurrentBifrostActor Actor { get; private set; } = CurrentBifrostActor.Anonymous;

    public string? RoomAlias { get; private set; }

    public string CtaUrl { get; private set; } = "https://chat.gamecult.org";

    public bool CanEditDisplayName =>
        Actor.IsAuthenticated
        && Actor.UserAccount is not null
        && Actor.Membership?.Status != MembershipStatus.Suspended;

    [BindProperty]
    public string DisplayNameInput { get; set; } = string.Empty;

    [BindProperty]
    public string? Room { get; set; }

    [TempData]
    public string? Notice { get; set; }

    public async Task OnGetAsync(string? room, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        PopulateRoomAndCta(room);
        Room = RoomAlias;
        Actor = await actorAccessor.GetAsync(cancellationToken);
        if (CanEditDisplayName)
        {
            DisplayNameInput = Actor.DisplayName;
        }
    }

    public async Task<IActionResult> OnPostDisplayNameAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var rawRoom = string.IsNullOrWhiteSpace(Room) ? Request.Query["room"].ToString() : Room;
        PopulateRoomAndCta(rawRoom);
        Room = RoomAlias;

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
        var target = RoomAlias is null
            ? "/invite/accepted"
            : $"/invite/accepted?room={Uri.EscapeDataString(RoomAlias)}";
        return LocalRedirect(target);
    }

    private void PopulateRoomAndCta(string? rawRoom)
    {
        RoomAlias = TryNormalizeRoom(rawRoom);
        var chatBaseUrl = string.IsNullOrWhiteSpace(internalChatOptions.Value.ChatBaseUrl)
            ? "https://chat.gamecult.org"
            : internalChatOptions.Value.ChatBaseUrl.Trim();
        CtaUrl = RoomAlias is null
            ? chatBaseUrl
            : $"{chatBaseUrl.TrimEnd('/')}/#/home/%23{Uri.EscapeDataString(RoomAlias)}%3Agamecult.org/";
    }

    private static string? TryNormalizeRoom(string? rawRoom)
    {
        if (string.IsNullOrWhiteSpace(rawRoom))
        {
            return null;
        }

        try
        {
            return ChatInviteService.NormalizeRoomAlias(rawRoom);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
