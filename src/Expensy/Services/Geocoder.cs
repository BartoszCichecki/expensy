using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Expensy.Services;

/// <summary>
/// Optional reverse geocoding (coordinates → "Tesco, London") using OpenStreetMap Nominatim, and named places
/// nearby (shops, cafés…) using Photon (komoot's search over OpenStreetMap data), offered as quick picks in the note field.
/// Off unless EXPENSY_GEOCODING=true, because it sends coordinates to third-party services.
/// Their usage policies are fine with the few requests one household makes.
/// </summary>
public sealed class Geocoder(HttpClient http, IConfiguration config, IMemoryCache cache, ILogger<Geocoder> logger)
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
            $"{NominatimUrl}/reverse?format=jsonv2&zoom=18&addressdetails=1&accept-language={language}&lat={lat}&lon={lon}");
        Address? address = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            address = await FetchAddressAsync($"{url}&layer=address", timeout.Token);
            if (address?.Street is null)
            {
                var nearest = await FetchAddressAsync(url, timeout.Token);
                if (nearest?.Street is not null) address = nearest;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning("Reverse geocoding failed: {Message}", ex.Message);
        }
        return address?.ToString();
    }

    private sealed record Address(string? Street, string? City)
    {
        public override string? ToString()
        {
            var parts = new[] { Street, City }.Where(p => p is not null).Distinct().ToList();
            return parts.Count > 0 ? string.Join(", ", parts) : null;
        }
    }

    private async Task<Address?> FetchAddressAsync(string url, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
        return ParseAddress(doc.RootElement);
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

    private static Address? ParseAddress(JsonElement root)
    {
        if (!root.TryGetProperty("address", out var addr)) return null;

        var road = Text(addr, "road") ?? Text(addr, "pedestrian") ?? Text(addr, "square") ?? Text(addr, "place")
            ?? Text(addr, "footway") ?? Text(addr, "path") ?? Text(addr, "cycleway");
        var house = Text(addr, "house_number");
        var street = road is null ? null : house is null ? road : $"{road} {house}";
        var city = Text(addr, "city") ?? Text(addr, "town") ?? Text(addr, "village") ?? Text(addr, "municipality")
            ?? Text(addr, "hamlet") ?? Text(addr, "suburb");

        return new Address(street, city);
    }
}
