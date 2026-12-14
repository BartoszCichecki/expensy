using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace Expensy.Services;

/// <summary>
/// Optional reverse geocoding (coordinates → "Tesco, London") using OpenStreetMap Nominatim, and named places
/// nearby (shops, cafés…) using Photon (komoot's search over OpenStreetMap data), offered as quick picks in the note field.
/// Off unless EXPENSY_GEOCODING=true, because it sends coordinates to third-party services.
/// Their usage policies are fine with the few requests one household makes.
/// </summary>
public sealed partial class Geocoder(HttpClient http, IConfiguration config, IMemoryCache cache, ILogger<Geocoder> logger)
{
    public bool Enabled => config.GetFlag("GEOCODING", logger);

    public const string DefaultNominatimUrl = "https://nominatim.openstreetmap.org";
    public const string DefaultPhotonUrl = "https://photon.komoot.io";
    public const string DefaultTilesUrl = "https://tile.openstreetmap.org/{z}/{x}/{y}.png";

    public string NominatimUrl => config.GetUrl("NOMINATIM_URL", DefaultNominatimUrl, logger);

    public string PhotonUrl => config.GetUrl("PHOTON_URL", DefaultPhotonUrl, logger);

    public static string TilesUrl(IConfiguration config, ILogger logger) =>
        config.GetUrl("TILES_URL", DefaultTilesUrl, logger, requirePlaceholders: true);

    public async Task<string?> ReverseAsync(double lat, double lon, string? lang, CancellationToken ct)
    {
        if (!Enabled) return null;

        var language = lang is { Length: 2 } && lang.All(char.IsAsciiLetterLower) ? lang : "en";
        var url = string.Create(CultureInfo.InvariantCulture,
            $"{NominatimUrl}/reverse?format=jsonv2&zoom=18&accept-language={language}&lat={lat}&lon={lon}");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url, timeout.Token));
            return Describe(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning("Reverse geocoding failed: {Message}", ex.Message);
            return null;
        }
    }

    public sealed record NearbyPlace(string Name, int DistanceMeters);

    private const int MaxNearbyPlaces = 30;

    private static readonly HashSet<string> SkippedAmenities =
    [
        "parking", "parking_space", "parking_entrance", "bench", "waste_basket", "waste_disposal", "recycling",
        "bicycle_parking", "motorcycle_parking", "toilets", "post_box", "vending_machine", "telephone", "drinking_water",
        "shelter", "charging_station", "atm", "bicycle_rental", "clock", "grit_bin", "letter_box", "loading_dock",
        "place_of_worship", "grave_yard", "fountain", "hunting_stand", "parcel_locker", "kitchen", "car_sharing",
        "bus_station", "taxi", "kindergarten", "school", "social_facility", "public_bookcase", "bbq", "lounger",
    ];

    private static readonly HashSet<string> KeptTourismAndLeisure =
    [
        "hotel", "hostel", "guest_house", "motel", "museum", "attraction", "zoo", "theme_park", "gallery", "aquarium",
        "fitness_centre", "sports_centre", "bowling_alley", "water_park", "escape_game", "amusement_arcade", "ice_rink",
        "swimming_pool",
    ];

    public async Task<IReadOnlyList<NearbyPlace>> NearbyAsync(double lat, double lon, double? accuracy, string? lang, CancellationToken ct)
    {
        if (!Enabled) return [];

        // Photon supports only these languages.
        var language = lang is "en" or "de" or "fr" ? lang : "default";
        var radiusKm = Math.Clamp((accuracy ?? 50) * 2, 250, 500) / 1000;
        var cacheKey = string.Create(CultureInfo.InvariantCulture, $"nearby:{lat:F4}:{lon:F4}:{radiusKm}:{language}");
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<NearbyPlace>? cached)) return cached!;

        var url = string.Create(CultureInfo.InvariantCulture,
            $"{PhotonUrl}/reverse?lat={lat}&lon={lon}&radius={radiusKm}&limit=40&lang={language}&osm_tag=shop&osm_tag=amenity&osm_tag=tourism&osm_tag=leisure");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url, timeout.Token));
            var places = ParseNearby(doc.RootElement, lat, lon);
            cache.Set(cacheKey, places, TimeSpan.FromHours(1));
            return places;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogWarning("Nearby places lookup failed: {Message}", ex.Message);
            return [];
        }
    }

    private static IReadOnlyList<NearbyPlace> ParseNearby(JsonElement root, double lat, double lon)
    {
        var places = new List<NearbyPlace>();
        foreach (var feature in root.GetProperty("features").EnumerateArray())
        {
            var props = feature.GetProperty("properties");
            var (key, value, name) = (Text(props, "osm_key"), Text(props, "osm_value"), Text(props, "name"));
            if (name is null || key is null || value is null) continue;
            var wanted = key switch
            {
                "shop" => true,
                "amenity" => !SkippedAmenities.Contains(value),
                "tourism" or "leisure" => KeptTourismAndLeisure.Contains(value),
                _ => false,
            };
            if (!wanted) continue;
            var point = feature.GetProperty("geometry").GetProperty("coordinates"); // [lon, lat]
            places.Add(new NearbyPlace(name, (int)Math.Round(DistanceMeters(lat, lon, point[1].GetDouble(), point[0].GetDouble()))));
        }
        return places
            .OrderBy(p => p.DistanceMeters)
            .DistinctBy(p => p.Name.ToLowerInvariant())
            .Take(MaxNearbyPlaces)
            .ToList();
    }

    private static string? Text(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s.Trim() : null;

    private static double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double earthRadius = 6_371_000;
        static double Rad(double deg) => deg * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Pow(Math.Sin(dLat / 2), 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * earthRadius * Math.Asin(Math.Sqrt(a));
    }

    private static string? Describe(JsonElement root)
    {
        string? Get(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

        var name = Get(root, "name");
        if (!root.TryGetProperty("address", out var addr)) return name;

        var city = Get(addr, "city") ?? Get(addr, "town") ?? Get(addr, "village") ?? Get(addr, "municipality");
        var road = Get(addr, "road");
        var house = Get(addr, "house_number");
        var street = road is null ? null : house is null ? road : $"{road} {house}";
        // For plain buildings OSM's "name" is just the house number ("40") — not useful, show the street instead.
        if (name is not null && (name == house || HouseNumber().IsMatch(name))) name = null;

        var parts = new[] { name ?? street, city }.Where(p => p is not null).Distinct();
        var result = string.Join(", ", parts);
        return result.Length > 0 ? result : null;
    }

    /// <summary>Looks like a house number: "40", "12a", "7/9".</summary>
    [GeneratedRegex(@"^\d+[a-zA-Z]?(/\d+[a-zA-Z]?)?$")]
    private static partial Regex HouseNumber();
}
