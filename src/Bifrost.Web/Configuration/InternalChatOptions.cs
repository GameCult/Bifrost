namespace Bifrost.Web.Configuration;

public sealed class InternalChatOptions
{
    public const string SectionName = "Bifrost:InternalChat";

    public string TokenPath { get; set; } = string.Empty;

    public string ChatBaseUrl { get; set; } = "https://chat.gamecult.org";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(TokenPath);

    private string? _resolvedToken;

    /// <summary>
    /// Reads and trims <see cref="TokenPath"/> when configured. Throws <see cref="InvalidOperationException"/>
    /// naming the option and path (never the token value) if <see cref="TokenPath"/> is set but missing,
    /// unreadable, a directory, or empty.
    /// </summary>
    public string? ResolveToken()
    {
        if (!IsConfigured)
        {
            return null;
        }

        if (_resolvedToken is not null)
        {
            return _resolvedToken;
        }

        string token;
        try
        {
            token = File.ReadAllText(TokenPath).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"{SectionName}:TokenPath must name a readable file; '{TokenPath}' could not be read ({error.GetType().Name}).");
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException($"{SectionName}:TokenPath '{TokenPath}' is empty.");
        }

        _resolvedToken = token;
        return _resolvedToken;
    }
}
