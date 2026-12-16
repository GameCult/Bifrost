namespace Bifrost.Web.Features.Cosmetics;

/// <summary>
/// Single authoritative Bifrost SKU definition for launch cosmetics.
/// Settled strictly in EUR: €1.00 = 100 CultCoin (<c>1 CultCoin == 1 EUR cent</c>).
/// Short IDs, string SKU IDs, display names, categories, and slots match <c>RustToDust.Core.CosmeticCatalog</c>.
/// </summary>
public sealed record CosmeticSkuDefinition(
    ushort ShortId,
    string SkuId,
    string DisplayName,
    string Category,
    string Slot,
    long PriceCoins)
{
    public long EurCents => PriceCoins;
}

/// <summary>
/// Single authoritative catalog of the 20 launch cosmetic SKUs and their EUR / CultCoin pricing.
/// </summary>
public static class CosmeticSkuCatalog
{
    public const string SettlementCurrency = "EUR";
    public const int CoinsPerEur = 100;

    public static readonly IReadOnlyList<CosmeticSkuDefinition> All;
    public static readonly IReadOnlyDictionary<ushort, CosmeticSkuDefinition> ByShortId;
    public static readonly IReadOnlyDictionary<string, CosmeticSkuDefinition> BySkuId;

    static CosmeticSkuCatalog()
    {
        CosmeticSkuDefinition[] items =
        [
            // 8 Paint Liveries (ShortId 101..108) — 200 CC (€2.00)
            new(101, "livery.alpine_whiteout", "Alpine Whiteout", "PaintLivery", "Livery", 200),
            new(102, "livery.valere_brass", "Valere Brass", "PaintLivery", "Livery", 200),
            new(103, "livery.obsidian_crimson", "Imperial Nightguard", "PaintLivery", "Livery", 200),
            new(104, "livery.korrathi_hazard", "Korrathi Demolition", "PaintLivery", "Livery", 200),
            new(105, "livery.copperhead_desert", "Sion Canyon Copper", "PaintLivery", "Livery", 200),
            new(106, "livery.thalassan_cobalt", "Thalassan Cobalt", "PaintLivery", "Livery", 200),
            new(107, "livery.vexnine_orchid", "Vex-Nine Prototype", "PaintLivery", "Livery", 200),
            new(108, "livery.auralian_ivory", "Auralian Parade", "PaintLivery", "Livery", 200),

            // 4 Dorsal Hull Bolt-Ons (ShortId 201..204) — 300 CC (€3.00)
            new(201, "bolton.imperial_halo", "Imperial Laurel Beacon", "HullBoltOn", "DorsalBoltOn", 300),
            new(202, "bolton.trophy_skull", "Brokkr Brass Trophy Crest", "HullBoltOn", "DorsalBoltOn", 300),
            new(203, "bolton.salvage_pennant", "Welded Salvage Pennant", "HullBoltOn", "DorsalBoltOn", 300),
            new(204, "bolton.twin_stacks", "Twin-Stack Turbo Rig", "HullBoltOn", "DorsalBoltOn", 300),

            // 3 Shoulder / Flank Hull Bolt-Ons (ShortId 205..207) — 300 CC (€3.00)
            new(205, "bolton.pauldron_vanes", "Reactive Aero Vanes", "HullBoltOn", "ShoulderBoltOn", 300),
            new(206, "bolton.flank_trophy_plates", "Siege Tally Plaques", "HullBoltOn", "ShoulderBoltOn", 300),
            new(207, "bolton.side_antennas", "Command Whip & Nav Pods", "HullBoltOn", "ShoulderBoltOn", 300),

            // 5 Drop-Pod Accents (ShortId 301 = 100 CC / €1.00; 302..305 = 150 CC / €1.50)
            new(301, "pod.match_livery", "Match Hull Livery", "DropPodAccent", "PodAccent", 100),
            new(302, "pod.imperial_gold", "Imperial Gold Pod", "DropPodAccent", "PodAccent", 150),
            new(303, "pod.hellfire_ember", "Hellfire Ember Pod", "DropPodAccent", "PodAccent", 150),
            new(304, "pod.glacier_cyan", "Glacier Cyan Pod", "DropPodAccent", "PodAccent", 150),
            new(305, "pod.rust_salvage", "Foundry Rust Pod", "DropPodAccent", "PodAccent", 150),
        ];

        var byShortId = new Dictionary<ushort, CosmeticSkuDefinition>(items.Length);
        var bySkuId = new Dictionary<string, CosmeticSkuDefinition>(items.Length, StringComparer.Ordinal);
        foreach (var item in items)
        {
            byShortId.Add(item.ShortId, item);
            bySkuId.Add(item.SkuId, item);
        }

        All = Array.AsReadOnly(items);
        ByShortId = byShortId;
        BySkuId = bySkuId;
    }

    public static bool TryGetByShortId(ushort shortId, out CosmeticSkuDefinition definition) =>
        ByShortId.TryGetValue(shortId, out definition!);

    public static bool TryGetBySkuId(string? skuId, out CosmeticSkuDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(skuId))
        {
            definition = null!;
            return false;
        }

        return BySkuId.TryGetValue(skuId.Trim(), out definition!);
    }

    /// <summary>
    /// Computes the approximate USD display price in cents (EU CPC 2025 informative conversion) from exact EUR cents.
    /// </summary>
    public static long ComputeUsdCentsApprox(long eurCents, decimal eurToUsdDisplayRate) =>
        (long)Math.Round(eurCents * eurToUsdDisplayRate, MidpointRounding.AwayFromZero);
}
