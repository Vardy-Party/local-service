using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>One server from the provider's public relay list. Everything here is public: no key of ours is in it.</summary>
public sealed record VpnRelay(
    string Hostname,
    string City,
    string Country,
    string CountryCode,
    double Latitude,
    double Longitude,
    string Address,
    string PublicKey)
{
    /// <summary>The port every listed WireGuard server answers on.</summary>
    public const int Port = 51820;

    public string Endpoint => $"{Address}:{Port}";
}

/// <summary>Reads the provider's relay list and picks the servers near the viewer (local-service #94).</summary>
public static class VpnRelayList
{
    public static readonly Uri Source = new("https://api.mullvad.net/app/v1/relays");

    /// <summary>How many servers of one country a short list may hold, so it is not all one country.</summary>
    public const int PerCountry = 2;

    /// <summary>The active servers in the list. Entries that are incomplete are left out; a list that is not one is empty.</summary>
    public static IReadOnlyList<VpnRelay> Parse(string json)
    {
        var relays = new List<VpnRelay>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("locations", out var locations)
                || locations.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("wireguard", out var wireguard)
                || wireguard.ValueKind != JsonValueKind.Object
                || !wireguard.TryGetProperty("relays", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return relays;
            }

            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True
                    || Text(entry, "hostname") is not { } hostname
                    || Text(entry, "location") is not { } code
                    || Text(entry, "ipv4_addr_in") is not { } address
                    || Text(entry, "public_key") is not { } key
                    || !System.Net.IPAddress.TryParse(address, out var parsed)
                    || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
                    || !IsKey(key)
                    || !locations.TryGetProperty(code, out var location) || location.ValueKind != JsonValueKind.Object
                    || !location.TryGetProperty("latitude", out var latitude) || !latitude.TryGetDouble(out var lat)
                    || !location.TryGetProperty("longitude", out var longitude) || !longitude.TryGetDouble(out var lon))
                {
                    continue;
                }

                relays.Add(new VpnRelay(
                    hostname,
                    Text(location, "city") ?? code,
                    Text(location, "country") ?? "",
                    code.Split('-')[0].ToUpperInvariant(),
                    lat,
                    lon,
                    address,
                    key));
            }
        }
        catch (JsonException)
        {
            relays.Clear();
        }

        return relays;
    }

    /// <summary>
    /// Where the viewer is, near enough: the middle of the listed places in their country. A country with no server falls back to
    /// the current server's place.
    /// </summary>
    public static (double Latitude, double Longitude) Anchor(IReadOnlyList<VpnRelay> relays, string? viewerCountryCode, VpnRelay current)
    {
        var places = relays
            .Where(relay => string.Equals(relay.CountryCode, viewerCountryCode, StringComparison.OrdinalIgnoreCase))
            .Select(relay => (relay.Latitude, relay.Longitude))
            .Distinct()
            .ToList();
        return places.Count == 0
            ? (current.Latitude, current.Longitude)
            : (places.Average(place => place.Latitude), places.Average(place => place.Longitude));
    }

    /// <summary>
    /// The nearest servers to try: one per city, at most <see cref="PerCountry"/> per country, never one of
    /// <paramref name="exclude"/> (matched by name or public key).
    /// </summary>
    public static IReadOnlyList<VpnRelay> Nearest(
        IReadOnlyList<VpnRelay> relays,
        (double Latitude, double Longitude) anchor,
        IReadOnlyCollection<VpnRelay> exclude,
        int count)
    {
        var cities = relays
            .Where(relay => !exclude.Any(used =>
                string.Equals(used.Hostname, relay.Hostname, StringComparison.OrdinalIgnoreCase)
                || string.Equals(used.PublicKey, relay.PublicKey, StringComparison.Ordinal)))
            .GroupBy(relay => (relay.CountryCode, relay.City))
            // A city already measured is skipped: a second server there says less than a new city does.
            .Where(city => !exclude.Any(used => used.CountryCode == city.Key.CountryCode && used.City == city.Key.City))
            .Select(city => city.OrderBy(relay => relay.Hostname, StringComparer.Ordinal).First())
            .OrderBy(relay => Distance(anchor, relay))
            .ThenBy(relay => relay.Hostname, StringComparer.Ordinal);

        var picked = new List<VpnRelay>();
        var perCountry = exclude.GroupBy(used => used.CountryCode).ToDictionary(group => group.Key, group => group.Count());
        foreach (var relay in cities)
        {
            if (picked.Count >= count)
            {
                break;
            }

            perCountry.TryGetValue(relay.CountryCode, out var taken);
            if (taken >= PerCountry)
            {
                continue;
            }

            perCountry[relay.CountryCode] = taken + 1;
            picked.Add(relay);
        }

        return picked;
    }

    /// <summary>Great-circle distance in kilometres.</summary>
    internal static double Distance((double Latitude, double Longitude) from, VpnRelay to)
    {
        static double Radians(double degrees) => degrees * Math.PI / 180;
        var latitude = Radians(to.Latitude - from.Latitude);
        var longitude = Radians(to.Longitude - from.Longitude);
        var a = Math.Pow(Math.Sin(latitude / 2), 2)
            + Math.Cos(Radians(from.Latitude)) * Math.Cos(Radians(to.Latitude)) * Math.Pow(Math.Sin(longitude / 2), 2);
        return 2 * 6371 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static bool IsKey(string value)
    {
        Span<byte> bytes = stackalloc byte[48];
        return Convert.TryFromBase64String(value, bytes, out var written) && written == 32;
    }
}
