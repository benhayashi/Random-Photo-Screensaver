using System;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RPS.Configuration;

namespace RPS.IdleTv
{
    public sealed record IdleTvWeatherResult(bool Ok, string Error, string LocationLabel, WeatherSnapshot Snapshot);

    /// <summary>
    /// Resolves the configured location (manual city / "lat,lon" / optional IP lookup), caches it in settings,
    /// and keeps the latest weather snapshot. Failures are never fatal: the Idle TV panel simply omits weather.
    /// Call <see cref="RefreshAsync"/> from the UI thread so config writes stay on one thread.
    /// </summary>
    public sealed class IdleTvWeatherService
    {
        /// <summary>Weather older than this is hidden rather than shown stale.</summary>
        public static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromHours(3);
        /// <summary>An IP-derived location is re-resolved after this long (e.g. the machine moved).</summary>
        public static readonly TimeSpan IpLocationLifetime = TimeSpan.FromDays(7);
        public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

        private static readonly Lazy<HttpClient> SharedHttp = new(() =>
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("RandomPhotoScreensaver/5 (+https://github.com/benhayashi/Random-Photo-Screensaver)");
            return c;
        });

        private readonly AppConfig _config;
        private readonly HttpClient _http;
        private readonly Func<DateTime> _utcNow;
        private int _refreshing;
        private volatile WeatherSnapshot _latest;

        public IdleTvWeatherService(AppConfig config, HttpClient http = null, Func<DateTime> utcNow = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _http = http ?? SharedHttp.Value;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>Latest snapshot, or null when none has been fetched yet or it is too old to trust.</summary>
        public WeatherSnapshot Latest
        {
            get
            {
                var snap = _latest;
                return snap != null && _utcNow() - snap.FetchedUtc <= MaxSnapshotAge ? snap : null;
            }
        }

        public async Task<IdleTvWeatherResult> RefreshAsync(CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _refreshing, 1) == 1)
                return new IdleTvWeatherResult(false, "A refresh is already in progress.", null, _latest);

            try
            {
                GeoLocation location = await EnsureLocationAsync(ct);
                if (location == null)
                    return new IdleTvWeatherResult(false, "Could not determine a location. Enter a city or \"lat,lon\".", null, null);

                var snapshot = await OpenMeteoClient.FetchCurrentAsync(_http, location.Latitude, location.Longitude, ct);
                snapshot = snapshot with { FetchedUtc = _utcNow() };
                _latest = snapshot;
                return new IdleTvWeatherResult(true, null, location.Label, snapshot);
            }
            catch (OperationCanceledException)
            {
                return new IdleTvWeatherResult(false, "Cancelled.", null, _latest);
            }
            catch (Exception ex)
            {
                return new IdleTvWeatherResult(false, ex.Message, null, _latest);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        }

        /// <summary>Returns the configured location, geocoding / IP-locating (and caching the result in settings) only when needed.</summary>
        public async Task<GeoLocation> EnsureLocationAsync(CancellationToken ct = default)
        {
            string query = _config.GetString("idleTvLocationQuery").Trim();

            // 1) "lat,lon" typed directly: no network needed.
            if (OpenMeteoClient.TryParseCoordinates(query, out var direct))
            {
                StoreLocation(direct, query);
                return direct;
            }

            // 2) Reuse the cached resolution if it was made for the same query (and, for IP lookups, is still fresh).
            if (TryReadCachedLocation(out var cached, out string resolvedFor, out DateTime resolvedAtUtc) &&
                string.Equals(resolvedFor, query, StringComparison.Ordinal) &&
                (query.Length > 0 || _utcNow() - resolvedAtUtc <= IpLocationLifetime))
            {
                return cached;
            }

            // 3) Resolve: city name via geocoding, or fall back to IP geolocation when no query is set.
            GeoLocation resolved = query.Length > 0
                ? await OpenMeteoClient.GeocodeAsync(_http, query, ct)
                : await OpenMeteoClient.LocateByIpAsync(_http, ct);

            if (resolved != null)
            {
                StoreLocation(resolved, query);
            }
            return resolved;
        }

        private bool TryReadCachedLocation(out GeoLocation location, out string resolvedFor, out DateTime resolvedAtUtc)
        {
            location = null;
            resolvedFor = _config.GetString("idleTvResolvedFor");
            resolvedAtUtc = DateTime.MinValue;

            string latText = _config.GetString("idleTvLat");
            string lonText = _config.GetString("idleTvLon");
            if (!double.TryParse(latText, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                !double.TryParse(lonText, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
                return false;

            long ticks = _config.GetInt("idleTvResolvedAtUnix", 0);
            if (ticks > 0) resolvedAtUtc = DateTimeOffset.FromUnixTimeSeconds(ticks).UtcDateTime;

            location = new GeoLocation(lat, lon, _config.GetString("idleTvLocationLabel"));
            return true;
        }

        private void StoreLocation(GeoLocation location, string query)
        {
            _config.Set("idleTvLat", location.Latitude.ToString("0.####", CultureInfo.InvariantCulture));
            _config.Set("idleTvLon", location.Longitude.ToString("0.####", CultureInfo.InvariantCulture));
            _config.Set("idleTvLocationLabel", location.Label ?? string.Empty);
            _config.Set("idleTvResolvedFor", query);
            _config.Set("idleTvResolvedAtUnix", new DateTimeOffset(_utcNow(), TimeSpan.Zero).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        }
    }
}
