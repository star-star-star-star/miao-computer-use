using MiaoCua.Runtime;

namespace MiaoCua.Windows;

public sealed record PageVisualAnalysis(
    bool SkeletonLikely,
    double NeutralLightRatio,
    double OffWhiteRatio,
    double ColorfulRatio,
    double DarkContentRatio,
    int QuantizedColorBins,
    int SampledPixels);

public static class FrameUtils
{
    public const int ThumbnailColumns = 48;
    public const int ThumbnailRows = 27;

    public static byte[] CreateThumbnail(byte[] bgra, int width, int height)
    {
        var columns = Math.Min(ThumbnailColumns, Math.Max(1, width));
        var rows = Math.Min(ThumbnailRows, Math.Max(1, height));
        var thumbnail = new byte[columns * rows * 3];
        var offset = 0;
        for (var row = 0; row < rows; row++)
        {
            var sourceY = Math.Min(height - 1, (int)((row + 0.5) * height / rows));
            for (var column = 0; column < columns; column++)
            {
                var sourceX = Math.Min(width - 1, (int)((column + 0.5) * width / columns));
                var sourceIndex = (sourceY * width + sourceX) * 4;
                thumbnail[offset++] = bgra[sourceIndex];     // B
                thumbnail[offset++] = bgra[sourceIndex + 1]; // G
                thumbnail[offset++] = bgra[sourceIndex + 2]; // R
            }
        }

        return thumbnail;
    }

    public static bool IsMeaningfulChange(byte[] previous, byte[] current)
    {
        if (previous.Length != current.Length)
        {
            return true;
        }

        var changedPixels = 0;
        var totalPixels = current.Length / 3;
        for (var index = 0; index < current.Length; index += 3)
        {
            var delta = Math.Max(
                Math.Abs(previous[index] - current[index]),
                Math.Max(
                    Math.Abs(previous[index + 1] - current[index + 1]),
                    Math.Abs(previous[index + 2] - current[index + 2])));
            if (delta >= 10)
            {
                changedPixels++;
            }
        }

        return changedPixels >= Math.Max(1, (int)Math.Round(totalPixels * 0.0015));
    }

    public static void ForceOpaqueAlpha(byte[] bgra, int width, int height)
    {
        var pixelCount = width * height;
        if (bgra.Length < pixelCount * 4)
        {
            return;
        }

        for (var index = 3; index < pixelCount * 4; index += 4)
        {
            bgra[index] = 255;
        }
    }

    public static bool IsEffectivelyBlack(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            return true;
        }

        var nonBlack = 0;
        var samples = 0;
        var stepX = Math.Max(1, width / 64);
        var stepY = Math.Max(1, height / 36);
        for (var y = 0; y < height; y += stepY)
        {
            for (var x = 0; x < width; x += stepX)
            {
                var index = (y * width + x) * 4;
                samples++;
                if (bgra[index] > 2 || bgra[index + 1] > 2 || bgra[index + 2] > 2)
                {
                    nonBlack++;
                }
            }
        }

        return samples == 0 || nonBlack == 0;
    }

    public static PageVisualAnalysis AnalyzePageVisual(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            return new PageVisualAnalysis(
                false,
                0,
                0,
                0,
                0,
                0,
                0);
        }

        // Ignore window chrome and the outermost edge; sample the page body sparsely so this
        // stays well below the capture/encode budget even on a 4K window.
        var left = Math.Clamp((int)Math.Round(width * 0.04), 0, width - 1);
        var right = Math.Clamp((int)Math.Round(width * 0.97), left + 1, width);
        var top = Math.Clamp((int)Math.Round(height * 0.12), 0, height - 1);
        var bottom = Math.Clamp((int)Math.Round(height * 0.97), top + 1, height);
        var stepX = Math.Max(1, (right - left) / 120);
        var stepY = Math.Max(1, (bottom - top) / 68);

        var samples = 0;
        var neutralLight = 0;
        var offWhite = 0;
        var colorful = 0;
        var dark = 0;
        var colorBins = new HashSet<int>();

        for (var y = top; y < bottom; y += stepY)
        {
            for (var x = left; x < right; x += stepX)
            {
                var index = (y * width + x) * 4;
                var blue = bgra[index];
                var green = bgra[index + 1];
                var red = bgra[index + 2];
                var max = Math.Max(red, Math.Max(green, blue));
                var min = Math.Min(red, Math.Min(green, blue));
                var average = (red + green + blue) / 3.0;
                var neutral = max - min <= 14;

                samples++;
                if (neutral && average >= 215)
                {
                    neutralLight++;
                }

                if (neutral && average >= 220 && average < 250)
                {
                    offWhite++;
                }

                if (max - min >= 35 && max >= 80)
                {
                    colorful++;
                }

                if (average <= 100)
                {
                    dark++;
                }

                colorBins.Add(((red >> 4) << 8) | ((green >> 4) << 4) | (blue >> 4));
            }
        }

        if (samples == 0)
        {
            return new PageVisualAnalysis(
                false,
                0,
                0,
                0,
                0,
                0,
                0);
        }

        var neutralLightRatio = neutralLight / (double)samples;
        var offWhiteRatio = offWhite / (double)samples;
        var colorfulRatio = colorful / (double)samples;
        var darkRatio = dark / (double)samples;

        // Deliberately conservative: a normal light-themed form still has dark text/controls
        // or enough visual complexity, while a static loading skeleton is dominated by
        // near-neutral gray blocks and very low color/edge diversity.
        var skeletonLikely =
            samples >= 1000 &&
            neutralLightRatio >= 0.90 &&
            offWhiteRatio >= 0.25 &&
            colorfulRatio <= 0.04 &&
            darkRatio <= 0.015 &&
            colorBins.Count <= 24;

        return new PageVisualAnalysis(
            skeletonLikely,
            Math.Round(neutralLightRatio, 4),
            Math.Round(offWhiteRatio, 4),
            Math.Round(colorfulRatio, 4),
            Math.Round(darkRatio, 4),
            colorBins.Count,
            samples);
    }
}
