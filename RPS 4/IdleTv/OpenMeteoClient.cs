using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RPS.IdleTv
{
    public enum WeatherIconKind
    {
        Clear,
        PartlyCloudy,
        Cloudy,
        Fog,
        Drizzle,
        Rain,
        Snow,
        Thunder
    }

    public sealed record WeatherSnapshot(double TemperatureC, int WeatherCode, bool IsDay, DateTime FetchedUtc);

    public sealed record GeoLocation(double Latitude, double Longitude, string Label);

    /// <summary>
    /// Minimal, key-less weather + location client built on Open-Meteo (weather, geocoding) and ipwho.is (optional IP geolocation).
    /// Parsing is exposed as pure static functions so it can be unit tested without network access.
    /// </summary>
    public static class OpenMeteoClient
    {
        public const string ForecastUrl = "https://api.open-meteo.com/v1/forecast";
        public const string GeocodeUrl = "https://geocoding-api.open-meteo.com/v1/search";
        public const string IpLocateUrl = "https://ipwho.is/";

        // ---------- Parsing ----------

        public static WeatherSnapshot ParseCurrent(string json, DateTime nowUtc)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("current", out var cur))
                throw new FormatException("Weather response has no 'current' block.");

            double temp = cur.GetProperty("temperature_2m").GetDouble();
            int code = cur.TryGetProperty("weather_code", out var c) ? c.GetInt32() : 0;
            bool isDay = !cur.TryGetProperty("is_day", out var d) || d.GetInt32() != 0;
            return new WeatherSnapshot(temp, code, isDay, nowUtc);
        }

        public static GeoLocation ParseGeocode(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
                return null;

            var r = results[0];
            string name = r.TryGetProperty("name", out var n) ? n.GetString() : null;
            string admin = r.TryGetProperty("admin1", out var a) ? a.GetString() : null;
            string country = r.TryGetProperty("country_code", out var cc) ? cc.GetString() : null;
            return new GeoLocation(
                r.GetProperty("latitude").GetDouble(),
                r.GetProperty("longitude").GetDouble(),
                BuildLabel(name, admin, country));
        }

        public static GeoLocation ParseIpLocation(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
                return null;
            if (!root.TryGetProperty("latitude", out var lat) || !root.TryGetProperty("longitude", out var lon))
                return null;

            string city = root.TryGetProperty("city", out var c) ? c.GetString() : null;
            string region = root.TryGetProperty("region", out var r) ? r.GetString() : null;
            string country = root.TryGetProperty("country_code", out var cc) ? cc.GetString() : null;
            return new GeoLocation(lat.GetDouble(), lon.GetDouble(), BuildLabel(city, region, country));
        }

        /// <summary>Accepts "lat,lon" style input (e.g. "42.36, -71.06") so users can skip geocoding entirely.</summary>
        public static bool TryParseCoordinates(string text, out GeoLocation location)
        {
            location = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 2) return false;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)) return false;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon)) return false;
            if (lat < -90 || lat > 90 || lon < -180 || lon > 180) return false;
            location = new GeoLocation(lat, lon, FormattableString.Invariant($"{lat:0.###}, {lon:0.###}"));
            return true;
        }

        private static string BuildLabel(string name, string admin, string country)
        {
            var parts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(name)) parts.Add(name.Trim());
            if (!string.IsNullOrWhiteSpace(admin) && !string.Equals(admin, name, StringComparison.OrdinalIgnoreCase)) parts.Add(admin.Trim());
            if (!string.IsNullOrWhiteSpace(country)) parts.Add(country.Trim());
            return parts.Count == 0 ? "Unknown location" : string.Join(", ", parts);
        }

        // ---------- Presentation helpers ----------

        /// <summary>Maps a WMO weather interpretation code (as used by Open-Meteo) to an icon and short description.</summary>
        public static (WeatherIconKind Icon, string Description) Describe(int code)
        {
            return code switch
            {
                0 => (WeatherIconKind.Clear, "Clear"),
                1 => (WeatherIconKind.Clear, "Mostly clear"),
                2 => (WeatherIconKind.PartlyCloudy, "Partly cloudy"),
                3 => (WeatherIconKind.Cloudy, "Overcast"),
                45 or 48 => (WeatherIconKind.Fog, "Fog"),
                51 or 53 or 55 => (WeatherIconKind.Drizzle, "Drizzle"),
                56 or 57 => (WeatherIconKind.Drizzle, "Freezing drizzle"),
                61 => (WeatherIconKind.Rain, "Light rain"),
                63 => (WeatherIconKind.Rain, "Rain"),
                65 => (WeatherIconKind.Rain, "Heavy rain"),
                66 or 67 => (WeatherIconKind.Rain, "Freezing rain"),
                71 => (WeatherIconKind.Snow, "Light snow"),
                73 => (WeatherIconKind.Snow, "Snow"),
                75 => (WeatherIconKind.Snow, "Heavy snow"),
                77 => (WeatherIconKind.Snow, "Snow grains"),
                80 or 81 => (WeatherIconKind.Rain, "Rain showers"),
                82 => (WeatherIconKind.Rain, "Heavy showers"),
                85 or 86 => (WeatherIconKind.Snow, "Snow showers"),
                95 => (WeatherIconKind.Thunder, "Thunderstorm"),
                96 or 99 => (WeatherIconKind.Thunder, "Thunderstorm with hail"),
                _ => (WeatherIconKind.Cloudy, "Cloudy")
            };
        }

        /// <param name="unit">"c", "f" or "auto" (Fahrenheit unless the OS region is metric).</param>
        public static string FormatTemperature(double celsius, string unit)
        {
            string u = unit?.Trim().ToLowerInvariant();
            if (u != "c" && u != "f")
            {
                bool metric;
                try { metric = RegionInfo.CurrentRegion.IsMetric; }
                catch { metric = true; }
                u = metric ? "c" : "f";
            }

            return u == "f"
                ? string.Format(CultureInfo.InvariantCulture, "{0:0}\u00B0F", Math.Round(celsius * 9.0 / 5.0 + 32.0, MidpointRounding.AwayFromZero))
                : string.Format(CultureInfo.InvariantCulture, "{0:0}\u00B0C", Math.Round(celsius, MidpointRounding.AwayFromZero));
        }

        // ---------- Network ----------

        public static async Task<WeatherSnapshot> FetchCurrentAsync(HttpClient http, double latitude, double longitude, CancellationToken ct = default)
        {
            string url = string.Format(
                CultureInfo.InvariantCulture,
                "{0}?latitude={1:0.####}&longitude={2:0.####}&current=temperature_2m,weather_code,is_day&timezone=auto",
                ForecastUrl, latitude, longitude);
            string json = await http.GetStringAsync(url, ct);
            return ParseCurrent(json, DateTime.UtcNow);
        }

        public static async Task<GeoLocation> GeocodeAsync(HttpClient http, string query, CancellationToken ct = default)
        {
            string url = $"{GeocodeUrl}?name={Uri.EscapeDataString(query)}&count=1&language=en&format=json";
            string json = await http.GetStringAsync(url, ct);
            return ParseGeocode(json);
        }

        public static async Task<GeoLocation> LocateByIpAsync(HttpClient http, CancellationToken ct = default)
        {
            string json = await http.GetStringAsync(IpLocateUrl, ct);
            return ParseIpLocation(json);
        }
    }
}
