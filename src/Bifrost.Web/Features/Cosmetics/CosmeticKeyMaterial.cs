using System.Security.Cryptography;
using System.Text;
using Bifrost.Web.Configuration;
using Microsoft.Extensions.Options;

namespace Bifrost.Web.Features.Cosmetics;

public sealed record CosmeticWellKnownKeyEntry(
    string KeyId,
    string Algorithm,
    string PublicKeyBase64,
    string CliArg);

public sealed record CosmeticWellKnownKeysResponse(
    string ActiveKeyId,
    IReadOnlyList<CosmeticWellKnownKeyEntry> Keys,
    string EnvValue);

/// <summary>
/// Holds the validated RFC 8032 Ed25519 issuer signing seeds, derived raw 32-byte public keys,
/// and the stateless HMAC-SHA256 challenge key loaded from <see cref="CosmeticIssuerOptions"/>.
/// When <see cref="CosmeticIssuerOptions.IsConfigured"/> is false, exposes <see cref="IsConfigured"/> == false
/// so startup succeeds and endpoints return 503.
/// </summary>
public sealed class CosmeticKeyMaterial
{
    private readonly byte[]? _activePrivateKeySeed;
    private readonly byte[]? _challengeHmacKey;
    private readonly Dictionary<string, byte[]> _publicKeysByKeyId;
    private readonly CosmeticWellKnownKeysResponse? _wellKnown;

    public CosmeticKeyMaterial(IOptions<CosmeticIssuerOptions> options, IHostEnvironment hostEnvironment)
        : this(options.Value, allowInlineSecrets: hostEnvironment.IsDevelopment() || hostEnvironment.IsEnvironment("Testing"))
    {
    }

    internal CosmeticKeyMaterial(CosmeticIssuerOptions options, bool allowInlineSecrets)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        ValidateRatesAndLifetime(options, failures);

        if (!options.IsConfigured)
        {
            ThrowIfFailed(failures);
            IsConfigured = false;
            ActiveKeyId = string.Empty;
            TokenLifetime = TimeSpan.FromSeconds(options.TokenLifetimeSeconds);
            _publicKeysByKeyId = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            return;
        }

        if (string.IsNullOrWhiteSpace(options.ActiveKeyId))
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}:ActiveKeyId is required when {CosmeticIssuerOptions.SectionName} is configured.");
        }
        else if (!CosmeticEntitlementTokenEncoder.IsValidKeyId(options.ActiveKeyId))
        {
            failures.Add(
                $"{CosmeticIssuerOptions.SectionName}:ActiveKeyId '{options.ActiveKeyId}' must be 1..32 printable ASCII characters without ':', '=', ',', ';', or whitespace.");
        }

        if (!allowInlineSecrets && options.InlineSeeds.Count > 0)
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}:InlineSeeds is allowed only in Development or Testing; use KeyFiles in production.");
        }

        var seeds = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var publicKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        foreach (var (keyId, path) in options.KeyFiles)
        {
            if (!CosmeticEntitlementTokenEncoder.IsValidKeyId(keyId))
            {
                failures.Add(
                    $"{CosmeticIssuerOptions.SectionName}:KeyFiles key '{keyId}' must be 1..32 printable ASCII characters without ':', '=', ',', ';', or whitespace.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}:KeyFiles:{keyId} must name a readable file.");
                continue;
            }

            string rawText;
            try
            {
                rawText = File.ReadAllText(path).Trim();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}:KeyFiles:{keyId} must name a readable file ({error.GetType().Name}).");
                continue;
            }

            if (!TryDecodeSeed(rawText, out byte[] seed))
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}:KeyFiles:{keyId} must contain base64 for exactly 32 raw Ed25519 seed bytes.");
                continue;
            }

            seeds[keyId] = seed;
            publicKeys[keyId] = CosmeticEntitlementTokenEncoder.DerivePublicKey(seed);
        }

        foreach (var (keyId, base64) in options.InlineSeeds)
        {
            if (!CosmeticEntitlementTokenEncoder.IsValidKeyId(keyId))
            {
                failures.Add(
                    $"{CosmeticIssuerOptions.SectionName}:InlineSeeds key '{keyId}' must be 1..32 printable ASCII characters without ':', '=', ',', ';', or whitespace.");
                continue;
            }

            if (seeds.ContainsKey(keyId))
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}: KeyId '{keyId}' is declared in both KeyFiles and InlineSeeds.");
                continue;
            }

            if (!TryDecodeSeed(base64?.Trim() ?? string.Empty, out byte[] seed))
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}:InlineSeeds:{keyId} must contain base64 for exactly 32 raw Ed25519 seed bytes.");
                continue;
            }

            seeds[keyId] = seed;
            publicKeys[keyId] = CosmeticEntitlementTokenEncoder.DerivePublicKey(seed);
        }

        if (seeds.Count == 0)
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}: at least one Ed25519 signing key must be configured.");
        }
        else if (!string.IsNullOrWhiteSpace(options.ActiveKeyId) && !seeds.ContainsKey(options.ActiveKeyId))
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}:ActiveKeyId '{options.ActiveKeyId}' does not match any configured key.");
        }

        byte[]? challengeKey = ResolveChallengeHmacKey(options, allowInlineSecrets, failures);

        ThrowIfFailed(failures);

        IsConfigured = true;
        ActiveKeyId = options.ActiveKeyId;
        TokenLifetime = TimeSpan.FromSeconds(options.TokenLifetimeSeconds);
        _activePrivateKeySeed = seeds[ActiveKeyId];
        _publicKeysByKeyId = publicKeys;
        _challengeHmacKey = challengeKey!;

        var orderedKeys = publicKeys
            .OrderByDescending(kv => string.Equals(kv.Key, ActiveKeyId, StringComparison.Ordinal))
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                string b64 = Convert.ToBase64String(kv.Value);
                return new CosmeticWellKnownKeyEntry(kv.Key, "Ed25519", b64, $"{kv.Key}:{b64}");
            })
            .ToArray();

        _wellKnown = new CosmeticWellKnownKeysResponse(
            ActiveKeyId,
            orderedKeys,
            string.Join(",", orderedKeys.Select(x => x.CliArg)));
    }

    public bool IsConfigured { get; }

    public string ActiveKeyId { get; }

    public TimeSpan TokenLifetime { get; }

    public IReadOnlyDictionary<string, byte[]> PublicKeysByKeyId => _publicKeysByKeyId;

    internal ReadOnlySpan<byte> ActivePrivateKeySeed =>
        _activePrivateKeySeed ?? throw new InvalidOperationException("Cosmetic issuer is not configured.");

    internal ReadOnlySpan<byte> ChallengeHmacKey =>
        _challengeHmacKey ?? throw new InvalidOperationException("Cosmetic issuer is not configured.");

    public CosmeticWellKnownKeysResponse GetWellKnownResponse() =>
        _wellKnown ?? throw new InvalidOperationException("Cosmetic issuer is not configured.");

    public static void ValidateRatesAndLifetime(CosmeticIssuerOptions options, List<string> failures)
    {
        if (options.TokenLifetimeSeconds < CosmeticIssuerOptions.MinTokenLifetimeSeconds ||
            options.TokenLifetimeSeconds > CosmeticIssuerOptions.MaxTokenLifetimeSeconds)
        {
            failures.Add(
                $"{CosmeticIssuerOptions.SectionName}:TokenLifetimeSeconds must be between {CosmeticIssuerOptions.MinTokenLifetimeSeconds} and {CosmeticIssuerOptions.MaxTokenLifetimeSeconds}.");
        }

        if (options.EurToUsdDisplayRate <= 0m)
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}:EurToUsdDisplayRate must be greater than zero.");
        }

        if (options.UsdToEurConversionRate <= 0m)
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}:UsdToEurConversionRate must be greater than zero.");
        }

        if (options.Limits.PerAddressPermits < 1 ||
            options.Limits.Window <= TimeSpan.Zero ||
            options.Limits.MaxTrackedKeys < 1)
        {
            failures.Add(
                $"{CosmeticIssuerOptions.SectionName}:Limits:PerAddressPermits and MaxTrackedKeys must be at least 1 and Window must be positive.");
        }
    }

    private static byte[]? ResolveChallengeHmacKey(CosmeticIssuerOptions options, bool allowInlineSecrets, List<string> failures)
    {
        if (!string.IsNullOrWhiteSpace(options.ChallengeSecretFile))
        {
            try
            {
                var secret = File.ReadAllText(options.ChallengeSecretFile).Trim();
                if (string.IsNullOrWhiteSpace(secret))
                {
                    failures.Add($"{CosmeticIssuerOptions.SectionName}:ChallengeSecretFile '{options.ChallengeSecretFile}' is empty.");
                    return null;
                }

                return SHA256.HashData(Encoding.UTF8.GetBytes(secret));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}:ChallengeSecretFile must name a readable file ({error.GetType().Name}).");
                return null;
            }
        }

        if (!string.IsNullOrWhiteSpace(options.ChallengeSecret))
        {
            if (!allowInlineSecrets)
            {
                failures.Add($"{CosmeticIssuerOptions.SectionName}:ChallengeSecret is allowed only in Development or Testing; use ChallengeSecretFile in production.");
                return null;
            }

            return SHA256.HashData(Encoding.UTF8.GetBytes(options.ChallengeSecret.Trim()));
        }

        if (!allowInlineSecrets)
        {
            failures.Add($"{CosmeticIssuerOptions.SectionName}:ChallengeSecretFile is required in production when {CosmeticIssuerOptions.SectionName} is configured.");
            return null;
        }

        // Ephemeral process-local 32-byte key in Development/Testing when ChallengeSecret is omitted.
        return RandomNumberGenerator.GetBytes(32);
    }

    private static bool TryDecodeSeed(string base64, out byte[] seed)
    {
        seed = [];
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(base64);
            if (decoded.Length != CosmeticEntitlementTokenEncoder.PrivateKeySeedLength)
            {
                return false;
            }

            seed = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void ThrowIfFailed(List<string> failures)
    {
        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "Cosmetic issuer configuration is invalid: " + string.Join(" ", failures));
        }
    }
}
