using System;

namespace RPS.IdleTv
{
    /// <summary>User-selectable fill behaviour for Idle TV mode (config key <c>idleTvFillMode</c>).</summary>
    public enum IdleTvFillMode
    {
        /// <summary>Cover the screen when little would be cropped, otherwise contain over a blurred copy of the photo.</summary>
        Smart,
        /// <summary>Always show the whole photo over a blurred, darkened copy of itself.</summary>
        Blur,
        /// <summary>Always fill the screen (crop), biased toward the top of the photo so faces stay in frame.</summary>
        Cover,
        /// <summary>Show the whole photo with plain black bars.</summary>
        Contain
    }

    /// <summary>The concrete presentation chosen for one specific photo/video on one specific monitor.</summary>
    public enum IdleTvLayout
    {
        /// <summary>mpv panscan=1 (fill + crop) with a top-biased vertical alignment.</summary>
        Cover,
        /// <summary>Pre-composited image: blurred copy fills the screen, sharp photo contained on top.</summary>
        ContainWithBackdrop,
        /// <summary>Plain contain with black bars.</summary>
        Contain
    }

    public static class IdleTvLayoutPlanner
    {
        /// <summary>
        /// In Smart mode a photo is cropped to fill the screen only if at most this fraction of it would be lost.
        /// 0.20 keeps 3:2 camera photos on 16:9 TVs (~16% crop) full-screen but sends 4:3 (~25%) and portrait photos to the blurred backdrop.
        /// </summary>
        public const double SmartMaxCropLoss = 0.20;

        /// <summary>
        /// Vertical alignment applied by mpv when cropping (-1 = top, 0 = centre). A mild top bias keeps heads in frame.
        /// </summary>
        public const double CoverAlignY = -0.35;

        public static IdleTvFillMode ParseMode(string value)
        {
            return value?.Trim().ToLowerInvariant() switch
            {
                "blur" => IdleTvFillMode.Blur,
                "cover" => IdleTvFillMode.Cover,
                "contain" => IdleTvFillMode.Contain,
                _ => IdleTvFillMode.Smart
            };
        }

        /// <summary>Fraction (0..1) of the photo that is cut off when it is scaled to cover the screen.</summary>
        public static double CropLoss(int mediaWidth, int mediaHeight, int screenWidth, int screenHeight)
        {
            if (mediaWidth <= 0 || mediaHeight <= 0 || screenWidth <= 0 || screenHeight <= 0)
                return 1.0;

            double mediaAspect = (double)mediaWidth / mediaHeight;
            double screenAspect = (double)screenWidth / screenHeight;
            double ratio = Math.Min(mediaAspect, screenAspect) / Math.Max(mediaAspect, screenAspect);
            return 1.0 - ratio;
        }

        public static IdleTvLayout Plan(
            IdleTvFillMode mode,
            int mediaWidth,
            int mediaHeight,
            int screenWidth,
            int screenHeight,
            bool isVideo)
        {
            // Videos are never pre-composited (they would need a per-frame filter graph); they fall back to plain contain.
            IdleTvLayout fallback = isVideo ? IdleTvLayout.Contain : IdleTvLayout.ContainWithBackdrop;

            switch (mode)
            {
                case IdleTvFillMode.Contain:
                    return IdleTvLayout.Contain;
                case IdleTvFillMode.Cover:
                    return IdleTvLayout.Cover;
                case IdleTvFillMode.Blur:
                    return fallback;
                default:
                    if (mediaWidth <= 0 || mediaHeight <= 0)
                        return fallback;
                    return CropLoss(mediaWidth, mediaHeight, screenWidth, screenHeight) <= SmartMaxCropLoss
                        ? IdleTvLayout.Cover
                        : fallback;
            }
        }
    }
}
