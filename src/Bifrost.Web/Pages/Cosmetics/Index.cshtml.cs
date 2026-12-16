using System.Globalization;
using System.Text.RegularExpressions;
using Bifrost.Web.Configuration;
using Bifrost.Web.Data;
using Bifrost.Web.Domain;
using Bifrost.Web.Features.Cosmetics;
using Bifrost.Web.Features.Patronage;
using Bifrost.Web.Features.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Pages.Cosmetics;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class IndexModel(
    ICurrentBifrostActorAccessor actorAccessor,
    BifrostDbContext db,
    CultCoinLedgerService ledger,
    UserEstateService userEstate,
    StripeCheckoutService stripeCheckout,
    ItchPurchaseClaimService itchClaims,
    IOptions<CosmeticIssuerOptions> cosmeticOptions,
    IOptions<StripeOptions> stripeOptions,
    IOptions<ItchOptions> itchOptions) : PageModel
{
    [GeneratedRegex(@"^\d+(?:\.\d{1,2})?$", RegexOptions.CultureInvariant)]
    private static partial Regex EurAmountPattern();

    public sealed record CatalogGroupView(string Title, string Description, IReadOnlyList<CosmeticSkuDefinition> Items);

    [BindProperty]
    public string TopUpEurInput { get; set; } = string.Empty;

    [BindProperty]
    public string ItchDownloadKey { get; set; } = string.Empty;

    [TempData]
    public string? Notice { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public string? CheckoutBanner { get; private set; }

    public CurrentBifrostActor Actor { get; private set; } = CurrentBifrostActor.Anonymous;

    public bool IsSuspended => Actor.Membership?.Status == MembershipStatus.Suspended;

    public long BalanceCoins { get; private set; }

    public UserEstateState EstateState { get; private set; } =
        new(0L, UserEstateService.UserEstateThresholdCoins, false);

    public decimal EurToUsdDisplayRate => cosmeticOptions.Value.EurToUsdDisplayRate;

    public bool IsStripeCheckoutConfigured =>
        stripeOptions.Value.EnableCheckout && !string.IsNullOrWhiteSpace(stripeOptions.Value.SecretKey);

    public bool IsItchConfigured => itchOptions.Value.IsConfigured;

    public HashSet<ushort> OwnedSkuIds { get; private set; } = [];

    public IReadOnlyList<CosmeticUnlock> OwnedUnlocks { get; private set; } = [];

    public IReadOnlyList<CultCoinLedgerEntry> RecentLedger { get; private set; } = [];

    public IReadOnlyList<CatalogGroupView> CatalogGroups { get; } =
    [
        new(
            "Paint Liveries",
            "Hull paint finishes for RustToDust rigs.",
            CosmeticSkuCatalog.All.Where(x => x.Category == "PaintLivery").ToArray()),
        new(
            "Hull Bolt-Ons",
            "Dorsal and shoulder cosmetic attachments.",
            CosmeticSkuCatalog.All.Where(x => x.Category == "HullBoltOn").ToArray()),
        new(
            "Drop-Pod Accents",
            "Drop-pod finish accents.",
            CosmeticSkuCatalog.All.Where(x => x.Category == "DropPodAccent").ToArray())
    ];

    public int EstateProgressPercent =>
        EstateState.ThresholdCoins <= 0
            ? 100
            : (int)Math.Clamp(EstateState.NetConfirmedCoins * 100L / EstateState.ThresholdCoins, 0L, 100L);

    public string FormatEur(long eurCents) =>
        string.Create(CultureInfo.InvariantCulture, $"€{eurCents / 100m:0.00}");

    public string FormatCoins(long coins) =>
        coins.ToString("N0", CultureInfo.InvariantCulture);

    public string FormatSignedEur(long signedEurCents) =>
        signedEurCents >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"+€{signedEurCents / 100m:0.00}")
            : string.Create(CultureInfo.InvariantCulture, $"-€{Math.Abs(signedEurCents) / 100m:0.00}");

    public string FormatUsdApprox(long eurCents)
    {
        long usdCents = CosmeticSkuCatalog.ComputeUsdCentsApprox(eurCents, EurToUsdDisplayRate);
        return string.Create(CultureInfo.InvariantCulture, $"${usdCents / 100m:0.00}");
    }

    public async Task<IActionResult> OnGetAsync(string? checkout, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        CheckoutBanner = checkout?.Trim().ToLowerInvariant() switch
        {
            "success" => "Stripe checkout returned. Your CultCoin balance and unlocks update automatically once Stripe confirms payment.",
            "cancelled" => "Stripe checkout was cancelled. No charge was made.",
            _ => null
        };

        await LoadPageDataAsync(Actor.UserAccount.Id, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostUnlockAsync(ushort skuShortId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            ErrorMessage = "Suspended accounts cannot unlock cosmetics.";
            await LoadPageDataAsync(Actor.UserAccount.Id, ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        var result = await ledger.PurchaseSkusAsync(Actor.UserAccount.Id, [skuShortId], ct);
        if (result.Status == CosmeticPurchaseStatus.Purchased &&
            CosmeticSkuCatalog.TryGetByShortId(skuShortId, out var def))
        {
            Notice = $"Unlocked {def.DisplayName} for {FormatEur(def.PriceCoins)} ({def.PriceCoins} CC).";
        }
        else
        {
            ErrorMessage = result.Message;
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostBuyShortfallAsync(ushort skuShortId, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            ErrorMessage = "Suspended accounts cannot purchase CultCoin or unlock cosmetics.";
            await LoadPageDataAsync(Actor.UserAccount.Id, ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        if (!CosmeticSkuCatalog.TryGetByShortId(skuShortId, out var def))
        {
            ErrorMessage = $"Unknown cosmetic SKU {skuShortId}.";
            return RedirectToPage();
        }

        var snapshot = await ledger.GetWalletAndUnlocksAsync(Actor.UserAccount.Id, ct);
        if (snapshot.LiveUnlocks.Any(x => x.SkuShortId == skuShortId))
        {
            Notice = $"You already own {def.DisplayName}.";
            return RedirectToPage();
        }

        long shortfall = def.PriceCoins - snapshot.BalanceCoins;
        if (shortfall <= 0)
        {
            var direct = await ledger.PurchaseSkusAsync(Actor.UserAccount.Id, [skuShortId], ct);
            if (direct.Status == CosmeticPurchaseStatus.Purchased)
            {
                Notice = $"Unlocked {def.DisplayName} from your existing balance ({FormatEur(def.PriceCoins)} / {def.PriceCoins} CC).";
            }
            else
            {
                ErrorMessage = direct.Message;
            }

            return RedirectToPage();
        }

        long chargeCoins = Math.Max(StripeCheckoutService.MinCultCoinCheckoutCoins, shortfall);
        var checkout = await stripeCheckout.CreateCultCoinCheckoutAsync(
            Actor.UserAccount.Id,
            chargeCoins,
            [skuShortId],
            ct);

        if (checkout.Status == StripeCheckoutStatus.Created && checkout.CheckoutUrl is not null)
        {
            return Redirect(checkout.CheckoutUrl.ToString());
        }

        ErrorMessage = checkout.Message;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTopUpAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            ErrorMessage = "Suspended accounts cannot top up CultCoin.";
            await LoadPageDataAsync(Actor.UserAccount.Id, ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        if (!TryParseEurCents(TopUpEurInput, out long chargeCoins) ||
            chargeCoins < StripeCheckoutService.MinCultCoinCheckoutCoins ||
            chargeCoins > StripeCheckoutService.MaxCultCoinCheckoutCoins)
        {
            ErrorMessage = "Enter a valid EUR amount between 0.50 and 500.00 (up to 2 decimal places, dot decimal).";
            return RedirectToPage();
        }

        var checkout = await stripeCheckout.CreateCultCoinCheckoutAsync(
            Actor.UserAccount.Id,
            chargeCoins,
            autoFulfillSkus: null,
            ct);

        if (checkout.Status == StripeCheckoutStatus.Created && checkout.CheckoutUrl is not null)
        {
            return Redirect(checkout.CheckoutUrl.ToString());
        }

        ErrorMessage = checkout.Message;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostClaimItchAsync(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Actor = await actorAccessor.GetAsync(ct);
        if (!Actor.IsAuthenticated || Actor.UserAccount is null)
        {
            return Challenge();
        }

        if (IsSuspended)
        {
            ErrorMessage = "Suspended accounts cannot claim Itch purchases.";
            await LoadPageDataAsync(Actor.UserAccount.Id, ct);
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Page();
        }

        var result = await itchClaims.ClaimDownloadKeyAsync(Actor.UserAccount.Id, ItchDownloadKey, ct);
        if (result.Status == ItchClaimStatus.Claimed)
        {
            Notice = $"Claimed {FormatEur(result.CreditedCultCoin)} ({result.CreditedCultCoin} CC) from Itch purchase {result.PurchaseId}.";
        }
        else
        {
            ErrorMessage = result.Message;
        }

        return RedirectToPage();
    }

    private async Task LoadPageDataAsync(Guid userAccountId, CancellationToken ct)
    {
        var walletSnapshot = await ledger.GetWalletAndUnlocksAsync(userAccountId, ct);
        BalanceCoins = walletSnapshot.BalanceCoins;
        OwnedUnlocks = walletSnapshot.LiveUnlocks;
        OwnedSkuIds = walletSnapshot.LiveUnlocks.Select(x => (ushort)x.SkuShortId).ToHashSet();

        EstateState = await userEstate.GetStateAsync(userAccountId, ct);

        string accountKey = CultCoinLedgerService.UserAccountKey(userAccountId);
        RecentLedger = await db.CultCoinLedgerEntries
            .AsNoTracking()
            .Where(x => x.AccountKey == accountKey)
            .OrderByDescending(x => x.OccurredAtUtc)
            .ThenByDescending(x => x.Sequence)
            .Take(25)
            .ToListAsync(ct);
    }

    private static bool TryParseEurCents(string? raw, out long eurCents)
    {
        eurCents = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("€", StringComparison.Ordinal))
        {
            trimmed = trimmed[1..].Trim();
        }

        if (!EurAmountPattern().IsMatch(trimmed) ||
            !decimal.TryParse(trimmed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal euros))
        {
            return false;
        }

        decimal centsDecimal = euros * 100m;
        if (centsDecimal <= 0m || centsDecimal > StripeCheckoutService.MaxCultCoinCheckoutCoins)
        {
            return false;
        }

        eurCents = (long)Math.Round(centsDecimal, MidpointRounding.AwayFromZero);
        return true;
    }
}
