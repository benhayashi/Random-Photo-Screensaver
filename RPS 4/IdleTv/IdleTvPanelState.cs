using System;
using System.Globalization;
using RPS.Configuration;

namespace RPS.IdleTv
{
    /// <summary>Everything the HUD needs to draw the Idle TV corner panel. Value equality lets the overlay skip redundant repaints.</summary>
    public sealed record IdleTvPanelState
    {
        public static readonly IdleTvPanelState Hidden = new() { Visible = false };

        public bool Visible { get; init; }
        public string TimeText { get; init; }
        public string DateText { get; init; }
        public string WeatherText { get; init; }
        public WeatherIconKind? WeatherIcon { get; init; }
        public bool IsDay { get; init; } = true;
        public bool AlignRight { get; init; } = true;
        public bool Scrim { get; init; } = true;
        /// <summary>Slow burn-in protection: the panel drifts a few pixels every 10 minutes (in units of 1/1000 of screen height).</summary>
        public int ShiftX { get; init; }
        public int ShiftY { get; init; }
    }

    public static class IdleTvPanelBuilder
    {
        public static IdleTvPanelState Build(AppConfig config, WeatherSnapshot weather, DateTime now)
        {
            if (config == null || !config.GetBool("idleTvMode"))
                return IdleTvPanelState.Hidden;

            string timeText = config.GetBool("idleTvShowClock", true)
                ? FormatTime(now, config.GetString("idleTvClockFormat", "auto"))
                : null;
            string dateText = config.GetBool("idleTvShowDate", true)
                ? now.ToString("dddd, MMMM d", CultureInfo.CurrentCulture)
                : null;

            string weatherText = null;
            WeatherIconKind? icon = null;
            if (config.GetBool("idleTvShowWeather", true) && weather != null)
            {
                var (kind, description) = OpenMeteoClient.Describe(weather.WeatherCode);
                icon = kind;
                weatherText = OpenMeteoClient.FormatTemperature(weather.TemperatureC, config.GetString("idleTvTempUnit", "auto")) + "  \u00B7  " + description;
            }

            if (timeText == null && dateText == null && weatherText == null)
                return IdleTvPanelState.Hidden;

            // 9 positions on a 3x3 grid (-1,0,1), advancing every 10 minutes.
            int step = ((now.Hour * 60 + now.Minute) / 10) % 9;
            return new IdleTvPanelState
            {
                Visible = true,
                TimeText = timeText,
                DateText = dateText,
                WeatherText = weatherText,
                WeatherIcon = icon,
                IsDay = weather?.IsDay ?? true,
                AlignRight = !string.Equals(config.GetString("idleTvCorner", "bottom_right"), "bottom_left", StringComparison.OrdinalIgnoreCase),
                Scrim = config.GetBool("idleTvScrim", true),
                ShiftX = (step % 3 - 1) * 6,
                ShiftY = (step / 3 - 1) * 6
            };
        }

        public static string FormatTime(DateTime now, string format)
        {
            bool use24h = format?.Trim().ToLowerInvariant() switch
            {
                "24" => true,
                "12" => false,
                _ => CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains('H')
            };
            return use24h
                ? now.ToString("HH:mm", CultureInfo.InvariantCulture)
                : now.ToString("h:mm tt", CultureInfo.InvariantCulture);
        }
    }
}
