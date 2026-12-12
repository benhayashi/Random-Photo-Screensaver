using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using RPS.IdleTv;

namespace RPS.UI
{
    /// <summary>
    /// Draws the Idle TV corner panel (large time, date, weather icon + temperature) onto the HUD bitmap.
    /// Sizes are derived from the surface height so the layout is identical on 1080p, 4K and 4K @ 300% scaling.
    /// </summary>
    public static class IdleTvPanelRenderer
    {
        public static void Draw(Graphics g, Size surface, IdleTvPanelState state, double uiScale)
        {
            if (state == null || !state.Visible) return;

            float w = surface.Width;
            float h = surface.Height;
            float unit = Math.Max(13f, h / 54f * (float)(uiScale > 0 ? uiScale : 1.0));
            float margin = unit * 1.9f;
            float shiftX = state.ShiftX / 1000f * h;
            float shiftY = state.ShiftY / 1000f * h;

            if (state.Scrim)
            {
                DrawScrim(g, w, h, state.AlignRight);
            }

            using var timeFont = new Font("Segoe UI Light", unit * 3.7f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var lineFont = new Font("Segoe UI", unit * 1.2f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces };
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float timeH = state.TimeText != null ? timeFont.GetHeight(g) : 0f;
            float lineH = lineFont.GetHeight(g);
            float gap = unit * 0.25f;
            float total = timeH + (state.DateText != null ? lineH + gap : 0f) + (state.WeatherText != null ? lineH * 1.25f + gap : 0f);

            float y = h - margin - total + shiftY;
            float edgeX = (state.AlignRight ? w - margin : margin) + shiftX;

            if (state.TimeText != null)
            {
                DrawLine(g, state.TimeText, timeFont, fmt, edgeX, y, state.AlignRight, unit);
                y += timeH;
            }

            if (state.DateText != null)
            {
                y += gap;
                DrawLine(g, state.DateText, lineFont, fmt, edgeX, y, state.AlignRight, unit);
                y += lineH;
            }

            if (state.WeatherText != null)
            {
                y += gap;
                float rowH = lineH * 1.25f;
                float iconSize = rowH * 0.95f;
                float textW = g.MeasureString(state.WeatherText, lineFont, PointF.Empty, fmt).Width;
                float rowW = (state.WeatherIcon.HasValue ? iconSize + unit * 0.5f : 0f) + textW;
                float x = state.AlignRight ? edgeX - rowW : edgeX;

                if (state.WeatherIcon.HasValue)
                {
                    DrawIcon(g, state.WeatherIcon.Value, state.IsDay, x, y + (rowH - iconSize) / 2f, iconSize);
                    x += iconSize + unit * 0.5f;
                }

                DrawText(g, state.WeatherText, lineFont, fmt, x, y + (rowH - lineH) / 2f, unit);
            }
        }

        private static void DrawScrim(Graphics g, float w, float h, bool alignRight)
        {
            // Localized radial corner vignette (like Google TV Ambient Mode / Immich Kiosk):
            // keeps the center photo bright and completely avoids GDI+ LinearGradientBrush tile-wrap seam lines.
            float rx = w * 0.62f;
            float ry = h * 0.52f;
            float cx = alignRight ? w : 0f;
            float cy = h;

            using var path = new GraphicsPath();
            path.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);

            using var pgb = new PathGradientBrush(path)
            {
                CenterPoint = new PointF(cx, cy),
                CenterColor = Color.FromArgb(175, 0, 0, 0),
                SurroundColors = new[] { Color.FromArgb(0, 0, 0, 0) }
            };
            pgb.SetSigmaBellShape(1.0f, 1.0f);
            g.FillPath(pgb, path);
        }

        private static void DrawLine(Graphics g, string text, Font font, StringFormat fmt, float edgeX, float y, bool alignRight, float unit)
        {
            float tw = g.MeasureString(text, font, PointF.Empty, fmt).Width;
            DrawText(g, text, font, fmt, alignRight ? edgeX - tw : edgeX, y, unit);
        }

        private static void DrawText(Graphics g, string text, Font font, StringFormat fmt, float x, float y, float unit)
        {
            float d = Math.Max(1f, unit * 0.07f);
            using var shadow = new SolidBrush(Color.FromArgb(150, 0, 0, 0));
            using var fg = new SolidBrush(Color.FromArgb(255, 255, 255, 255));
            g.DrawString(text, font, shadow, x + d, y + d, fmt);
            g.DrawString(text, font, fg, x, y, fmt);
        }

        // ---------- Vector weather icons (drawn in a square of side `s` at (x, y)) ----------

        public static void DrawIcon(Graphics g, WeatherIconKind kind, bool isDay, float x, float y, float s)
        {
            var state = g.Save();
            g.TranslateTransform(x, y);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            using var white = new SolidBrush(Color.White);
            using var sunBrush = new SolidBrush(Color.FromArgb(255, 255, 214, 74));
            using var boltBrush = new SolidBrush(Color.FromArgb(255, 255, 224, 102));
            using var whitePen = new Pen(Color.White, Math.Max(1.5f, s * 0.055f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var rainPen = new Pen(Color.FromArgb(255, 150, 205, 255), Math.Max(1.5f, s * 0.06f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };

            switch (kind)
            {
                case WeatherIconKind.Clear:
                    if (isDay) DrawSun(g, sunBrush, s, 0.5f, 0.5f, 0.2f);
                    else DrawMoon(g, s);
                    break;
                case WeatherIconKind.PartlyCloudy:
                    if (isDay) DrawSun(g, sunBrush, s, 0.36f, 0.36f, 0.15f);
                    else DrawMoon(g, s, 0.72f, 0.1f, -0.12f);
                    DrawCloud(g, white, s, 0.12f, 0.12f, 0.8f);
                    break;
                case WeatherIconKind.Cloudy:
                    DrawCloud(g, white, s, 0.0f, 0.0f, 1.0f);
                    break;
                case WeatherIconKind.Fog:
                    DrawCloud(g, white, s, 0.0f, -0.12f, 0.9f);
                    g.DrawLine(whitePen, s * 0.2f, s * 0.72f, s * 0.8f, s * 0.72f);
                    g.DrawLine(whitePen, s * 0.28f, s * 0.86f, s * 0.72f, s * 0.86f);
                    break;
                case WeatherIconKind.Drizzle:
                    DrawCloud(g, white, s, 0.0f, -0.1f, 0.95f);
                    g.DrawLine(rainPen, s * 0.34f, s * 0.7f, s * 0.31f, s * 0.78f);
                    g.DrawLine(rainPen, s * 0.52f, s * 0.7f, s * 0.49f, s * 0.78f);
                    g.DrawLine(rainPen, s * 0.70f, s * 0.7f, s * 0.67f, s * 0.78f);
                    break;
                case WeatherIconKind.Rain:
                    DrawCloud(g, white, s, 0.0f, -0.12f, 0.95f);
                    g.DrawLine(rainPen, s * 0.34f, s * 0.68f, s * 0.28f, s * 0.86f);
                    g.DrawLine(rainPen, s * 0.52f, s * 0.68f, s * 0.46f, s * 0.86f);
                    g.DrawLine(rainPen, s * 0.70f, s * 0.68f, s * 0.64f, s * 0.86f);
                    break;
                case WeatherIconKind.Snow:
                    DrawCloud(g, white, s, 0.0f, -0.12f, 0.95f);
                    foreach (float fx in new[] { 0.32f, 0.5f, 0.68f })
                        g.FillEllipse(white, s * fx - s * 0.04f, s * 0.78f - s * 0.04f, s * 0.08f, s * 0.08f);
                    break;
                case WeatherIconKind.Thunder:
                    DrawCloud(g, white, s, 0.0f, -0.14f, 0.95f);
                    g.FillPolygon(boltBrush, new[]
                    {
                        new PointF(s * 0.54f, s * 0.58f), new PointF(s * 0.38f, s * 0.82f), new PointF(s * 0.5f, s * 0.82f),
                        new PointF(s * 0.44f, s * 0.98f), new PointF(s * 0.66f, s * 0.72f), new PointF(s * 0.54f, s * 0.72f)
                    });
                    break;
            }

            g.Restore(state);
        }

        private static void DrawSun(Graphics g, Brush brush, float s, float cx, float cy, float r)
        {
            g.FillEllipse(brush, s * (cx - r), s * (cy - r), s * r * 2, s * r * 2);
            using var pen = new Pen(((SolidBrush)brush).Color, Math.Max(1.5f, s * 0.05f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                float x1 = s * (cx + (float)Math.Cos(a) * (r + 0.07f));
                float y1 = s * (cy + (float)Math.Sin(a) * (r + 0.07f));
                float x2 = s * (cx + (float)Math.Cos(a) * (r + 0.17f));
                float y2 = s * (cy + (float)Math.Sin(a) * (r + 0.17f));
                g.DrawLine(pen, x1, y1, x2, y2);
            }
        }

        private static void DrawMoon(Graphics g, float s, float cx = 0.5f, float cy = 0.5f, float cutOffset = 0f)
        {
            float r = 0.3f;
            using var outer = new GraphicsPath();
            outer.AddEllipse(s * (cx - r), s * (cy - r), s * r * 2, s * r * 2);
            using var region = new Region(outer);
            using var cut = new GraphicsPath();
            cut.AddEllipse(s * (cx - r + 0.2f), s * (cy - r - 0.08f), s * r * 2, s * r * 2);
            region.Exclude(cut);
            using var brush = new SolidBrush(Color.FromArgb(255, 236, 240, 255));
            g.FillRegion(brush, region);
        }

        private static void DrawCloud(Graphics g, Brush brush, float s, float ox, float oy, float scale)
        {
            var state = g.Save();
            g.TranslateTransform(s * ox, s * (oy + 0.1f));
            g.ScaleTransform(scale, scale);
            g.FillEllipse(brush, s * 0.08f, s * 0.42f, s * 0.36f, s * 0.34f);
            g.FillEllipse(brush, s * 0.26f, s * 0.22f, s * 0.42f, s * 0.46f);
            g.FillEllipse(brush, s * 0.50f, s * 0.38f, s * 0.38f, s * 0.38f);
            g.FillRectangle(brush, s * 0.26f, s * 0.46f, s * 0.38f, s * 0.3f);
            g.Restore(state);
        }
    }
}
