using System.Data;
using Dapper;

namespace Expensy.Data;

/// <summary>
/// App-wide settings, stored as key/value rows in the <c>settings</c> table (shared by all users).
/// Use the constants below instead of typing key strings.
/// </summary>
public static class Settings
{
    /// <summary>Currency code shown everywhere, e.g. "PLN".</summary>
    public const string Currency = "currency";

    /// <summary>Id of the category pre-selected in the "new expense" form (absent = none).</summary>
    public const string DefaultCategory = "default_category";

    public static string? GetSetting(this IDbConnection c, string key) =>
        c.ExecuteScalar<string?>("SELECT value FROM settings WHERE key = @key", new { key });

    public static void SetSetting(this IDbConnection c, string key, string value) =>
        c.Execute("INSERT OR REPLACE INTO settings (key, value) VALUES (@key, @value)", new { key, value });

    public static void RemoveSetting(this IDbConnection c, string key) =>
        c.Execute("DELETE FROM settings WHERE key = @key", new { key });
}

public static class UserSettings
{
    public const string Language = "language";
    public const string MapsApp = "maps_app";
    public const string HiddenCurrencies = "hidden_currencies";

    public static Dictionary<string, string> GetUserSettings(this IDbConnection c, long userId) =>
        c.Query<(string Key, string Value)>("SELECT key, value FROM user_settings WHERE user_id = @userId", new { userId })
            .ToDictionary(r => r.Key, r => r.Value);

    public static void SetUserSetting(this IDbConnection c, long userId, string key, string? value) =>
        c.Execute(value is null
            ? "DELETE FROM user_settings WHERE user_id = @userId AND key = @key"
            : "INSERT OR REPLACE INTO user_settings (user_id, key, value) VALUES (@userId, @key, @value)",
            new { userId, key, value });
}
