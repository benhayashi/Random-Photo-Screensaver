using System;
using System.Collections.Generic;
using System.Globalization;
using RPS.Configuration;

namespace RPS.Database
{
    public static class FilterSqlBuilder
    {
        /// <summary>
        /// The single source of truth for which media is eligible right now: orientation filter, custom SQL filter and,
        /// in Idle TV mode, an images-only restriction. Returns null when everything is eligible.
        /// </summary>
        public static string BuildEffectiveFilter(AppConfig config, int monitorWidth, int monitorHeight)
        {
            string orientationClause = BuildOrientationClause(
                config.GetString("orientationFilter", "all"),
                config.GetDouble("minAspectRatio", 0),
                config.GetDouble("maxAspectRatio", 0),
                monitorWidth,
                monitorHeight);

            string mediaTypeClause = config.GetBool("idleTvMode") && !config.GetBool("idleTvIncludeVideos")
                ? BuildImagesOnlyClause()
                : null;

            string baseClause = string.IsNullOrWhiteSpace(orientationClause)
                ? mediaTypeClause
                : (string.IsNullOrWhiteSpace(mediaTypeClause) ? orientationClause : $"({orientationClause}) AND {mediaTypeClause}");

            return CombineWhereClauses(baseClause, config.GetBool("useFilter"), config.GetString("filter"));
        }

        /// <summary>Excludes videos. Files whose metadata has not been indexed yet (NULL media_type) are treated as images.</summary>
        public static string BuildImagesOnlyClause() => "(COALESCE(media_type, 'image') <> 'video')";

        public static string BuildOrientationClause(
            string orientationFilter,
            double minAspectRatio = 0,
            double maxAspectRatio = 0,
            int monitorWidth = 0,
            int monitorHeight = 0)
        {
            if (string.IsNullOrWhiteSpace(orientationFilter))
                return null;

            string mode = orientationFilter.Trim().ToLowerInvariant();
            if (mode == "match_monitor" && monitorWidth > 0 && monitorHeight > 0)
            {
                mode = monitorWidth >= monitorHeight ? "landscape" : "portrait";
            }

            const string wExpr = "COALESCE(NULLIF(display_width, 0), width, 0)";
            const string hExpr = "COALESCE(NULLIF(display_height, 0), height, 0)";
            const string arExpr = "COALESCE(NULLIF(aspect_ratio, 0), CASE WHEN COALESCE(height, 0) > 0 THEN CAST(width AS REAL) / height ELSE 0 END, 0)";

            switch (mode)
            {
                case "landscape":
                    return $"({wExpr} > {hExpr} AND {hExpr} > 0)";
                case "portrait":
                    return $"({hExpr} > {wExpr} AND {wExpr} > 0)";
                case "square":
                    return $"({wExpr} > 0 AND {wExpr} = {hExpr})";
                case "custom_ratio":
                    var parts = new List<string> { $"({arExpr} > 0)" };
                    if (minAspectRatio > 0)
                        parts.Add($"({arExpr} >= {minAspectRatio.ToString(CultureInfo.InvariantCulture)})");
                    if (maxAspectRatio > 0)
                        parts.Add($"({arExpr} <= {maxAspectRatio.ToString(CultureInfo.InvariantCulture)})");
                    return string.Join(" AND ", parts);
                default:
                    return null;
            }
        }

        public static string CombineWhereClauses(string orientationClause, bool useCustomFilter, string customSql)
        {
            var clauses = new List<string>();
            if (!string.IsNullOrWhiteSpace(orientationClause))
                clauses.Add($"({orientationClause})");

            if (useCustomFilter && !string.IsNullOrWhiteSpace(customSql))
                clauses.Add($"({customSql.Replace("\\t", "\t").Replace("\\n", "\n")})");

            return clauses.Count == 0 ? null : string.Join(" AND ", clauses);
        }
    }
}
