namespace Bifrost.Web.Configuration;

/// <summary>
/// Configuration for verifying Itch.io download keys via the official Itch.io server-side API v2
/// (section <c>Itch</c>). When unconfigured, startup succeeds and the Itch claim endpoint answers 503.
/// Outside Development/Testing, <see cref="ApiKeyFile"/> is required and inline <see cref="ApiKey"/> is refused.
/// </summary>
public sealed class ItchOptions
{
    public const string SectionName = "Itch";

    /// <summary>Path to a file holding the Itch.io server API key (required in production).</summary>
    public string ApiKeyFile { get; set; } = string.Empty;

    /// <summary>Inline Itch.io API key (Development/Testing only; rejected outside Development/Testing).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Itch.io numeric game ID for RustToDust.</summary>
    public string GameId { get; set; } = string.Empty;

    /// <summary>Base URL for the Itch.io API v2 (default <c>https://api.itch.io</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.itch.io";

    public bool HasAnyKey =>
        !string.IsNullOrWhiteSpace(ApiKeyFile) || !string.IsNullOrWhiteSpace(ApiKey);

    public bool HasPartialConfiguration =>
        HasAnyKey || !string.IsNullOrWhiteSpace(GameId);

    public bool IsConfigured =>
        HasAnyKey && !string.IsNullOrWhiteSpace(GameId);

    private string? _resolvedApiKey;

    /// <summary>
    /// Resolves the Itch API key once. When <see cref="ApiKeyFile"/> is set, it must be readable and non-empty
    /// or an <see cref="InvalidOperationException"/> is thrown naming the setting and path (never the key).
    /// </summary>
    public string? ResolveApiKey()
    {
        if (!HasAnyKey)
        {
            return null;
        }

        if (_resolvedApiKey is not null)
        {
            return _resolvedApiKey;
        }

        if (!string.IsNullOrWhiteSpace(ApiKeyFile))
        {
            string secret;
            try
            {
                secret = File.ReadAllText(ApiKeyFile).Trim();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"{SectionName}:ApiKeyFile must name a readable file; '{ApiKeyFile}' could not be read ({error.GetType().Name}).");
            }

            if (string.IsNullOrWhiteSpace(secret))
            {
                throw new InvalidOperationException($"{SectionName}:ApiKeyFile '{ApiKeyFile}' is empty.");
            }

            _resolvedApiKey = secret;
            return _resolvedApiKey;
        }

        _resolvedApiKey = ApiKey.Trim();
        return _resolvedApiKey;
    }
}
