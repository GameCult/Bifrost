namespace Bifrost.Web.Configuration;

/// <summary>
/// Configuration for the Bifrost cosmetic entitlement Ed25519 issuer and currency display/conversion rates
/// (section <c>CosmeticIssuer</c>). When unconfigured, startup succeeds and issuer endpoints answer 503.
/// </summary>
public sealed class CosmeticIssuerOptions
{
    public const string SectionName = "CosmeticIssuer";
    public const int MinTokenLifetimeSeconds = 3600;
    public const int MaxTokenLifetimeSeconds = 604800;

    /// <summary>KeyId of the active signing key; must match a loaded entry in <see cref="KeyFiles"/> or <see cref="InlineSeeds"/>.</summary>
    public string ActiveKeyId { get; set; } = string.Empty;

    /// <summary>Maps KeyId -> file path holding the base64-encoded 32-byte raw Ed25519 private seed (production path).</summary>
    public Dictionary<string, string> KeyFiles { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Maps KeyId -> base64-encoded 32-byte raw Ed25519 private seed (Development/Testing only; rejected in production).</summary>
    public Dictionary<string, string> InlineSeeds { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Issued entitlement token lifetime in seconds (default 86400 = 24 hours; allowed range 3600..604800).</summary>
    public int TokenLifetimeSeconds { get; set; } = 86400;

    /// <summary>Path to a file holding the HMAC-SHA256 secret used for stateless 30-second PoP refresh challenges.</summary>
    public string ChallengeSecretFile { get; set; } = string.Empty;

    /// <summary>Inline challenge secret (Development/Testing convenience; <see cref="ChallengeSecretFile"/> wins when both are set).</summary>
    public string ChallengeSecret { get; set; } = string.Empty;

    /// <summary>Informative EUR -> USD display conversion rate (EU CPC 2025). Default 1.08.</summary>
    public decimal EurToUsdDisplayRate { get; set; } = 1.08m;

    /// <summary>Conversion rate for USD external receipts (e.g. Itch USD purchases) into EUR-settled CultCoin. Default 0.92.</summary>
    public decimal UsdToEurConversionRate { get; set; } = 0.92m;

    /// <summary>Per-address rate-limit budget shared across anonymous device-claim and PoP refresh endpoints.</summary>
    public CosmeticRateLimitOptions Limits { get; set; } = new();

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ActiveKeyId) ||
        KeyFiles.Count > 0 ||
        InlineSeeds.Count > 0 ||
        !string.IsNullOrWhiteSpace(ChallengeSecretFile) ||
        !string.IsNullOrWhiteSpace(ChallengeSecret);
}

public sealed class CosmeticRateLimitOptions
{
    public int PerAddressPermits { get; set; } = 30;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);

    public int MaxTrackedKeys { get; set; } = 10_000;
}
