namespace Expensy.Services;

/// <summary>
/// Reading EXPENSY_* options without crashing on typos: an empty or invalid value means "use the default"
/// (with a warning in the log), instead of the app refusing to start.
/// </summary>
public static class ConfigExtensions
{
    public static bool GetFlag(this IConfiguration config, string key, ILogger logger) =>
        Read(config, key, logger, bool.TryParse, false);

    public static int GetNumber(this IConfiguration config, string key, ILogger logger) =>
        Read(config, key, logger, int.TryParse, 0);

    public static string GetUrl(this IConfiguration config, string key, string fallback, ILogger logger, bool requirePlaceholders = false)
    {
        var text = config[key]?.Trim();
        if (string.IsNullOrEmpty(text)) return fallback;
        var filledIn = text.Replace("{z}", "0").Replace("{x}", "0").Replace("{y}", "0");
        var valid = Uri.TryCreate(filledIn, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                    && (!requirePlaceholders || (text.Contains("{z}") && text.Contains("{x}") && text.Contains("{y}")));
        if (valid) return text.TrimEnd('/');
        logger.LogWarning("Ignoring EXPENSY_{Key}={Value}: not a valid address, using {Fallback}", key, text, fallback);
        return fallback;
    }

    private delegate bool TryParse<T>(string? text, out T value);

    private static T Read<T>(IConfiguration config, string key, ILogger logger, TryParse<T> parse, T fallback)
    {
        var text = config[key];
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (parse(text.Trim(), out var value)) return value;
        logger.LogWarning("Ignoring EXPENSY_{Key}={Value}: not a valid value, using {Fallback}", key, text, fallback);
        return fallback;
    }
}
