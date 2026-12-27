using System.Data;
using System.Text.RegularExpressions;
using Expensy.Data;
using Expensy.Services;
using Expensy.Web;

namespace Expensy.Endpoints;

public static partial class PreferencesEndpoints
{
    private static readonly HashSet<string> MapsApps = ["apple", "google"];

    public static void MapPreferencesEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/me/preferences", (Database db, HttpContext ctx) =>
        {
            using var c = db.Open();
            return Read(c, Owner(ctx));
        });

        app.MapPut("/api/me/preferences", (PreferencesInput input, Database db, HttpContext ctx) =>
        {
            if (input.Language is { } language && language != "auto" && !LanguageCode().IsMatch(language))
                return ApiErrors.BadRequest("language_invalid", "Unsupported language.");
            if (input.MapsApp is { } mapsApp && mapsApp != "ask" && !MapsApps.Contains(mapsApp))
                return ApiErrors.BadRequest("maps_app_invalid", "Unsupported maps app.");
            if (input.HiddenCurrencies?.Any(code => !SettingsEndpoints.Currencies.Contains(code)) == true)
                return ApiErrors.BadRequest("currency_invalid", "Unsupported currency.");

            var userId = Owner(ctx);
            using var c = db.Open();
            using var tx = c.BeginTransaction();
            if (input.Language is { } lang) c.SetUserSetting(userId, UserSettings.Language, lang);
            if (input.MapsApp is { } maps) c.SetUserSetting(userId, UserSettings.MapsApp, maps == "ask" ? null : maps);
            if (input.HiddenCurrencies is { } hidden)
                c.SetUserSetting(userId, UserSettings.HiddenCurrencies,
                    hidden.Length == 0 ? null : string.Join(',', hidden.Distinct().Order()));
            tx.Commit();
            return Results.Ok(Read(c, userId));
        });
    }

    private static long Owner(HttpContext ctx) => (Auth.RealUser(ctx) ?? ctx.CurrentUser()).Id;

    private static object Read(IDbConnection c, long userId)
    {
        var values = c.GetUserSettings(userId);
        return new
        {
            language = values.GetValueOrDefault(UserSettings.Language),
            mapsApp = values.GetValueOrDefault(UserSettings.MapsApp),
            hiddenCurrencies = values.GetValueOrDefault(UserSettings.HiddenCurrencies)?.Split(',') ?? [],
        };
    }

    [GeneratedRegex("^[a-z]{2}$")]
    private static partial Regex LanguageCode();
}
