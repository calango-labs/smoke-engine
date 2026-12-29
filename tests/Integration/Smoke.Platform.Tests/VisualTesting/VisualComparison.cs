using Smoke.Graphics.Abstractions;

namespace Smoke.Platform.Tests.VisualTesting;

/// <summary>Defines whether the alpha channel contributes to per-pixel max absolute channel error.</summary>
public enum VisualAlphaComparisonMode : byte
{
    Compare = 0,
    Ignore = 1
}

/// <summary>Explicit rectangular exclusion zone requiring a human-readable justification.</summary>
public readonly record struct VisualMaskRectangle(int X, int Y, int Width, int Height, string Reason);

/// <summary>Explicit tolerance, alpha policy, and rectangular masks for pure RGBA visual comparison.</summary>
public sealed record VisualComparisonOptions
{
    public int ChannelTolerance { get; init; }
    public double MaxDivergentFraction { get; init; }
    public VisualAlphaComparisonMode AlphaMode { get; init; } = VisualAlphaComparisonMode.Compare;
    public IReadOnlyList<VisualMaskRectangle> Masks { get; init; } = [];

    public void ValidateBoundsOnly()
    {
        if (ChannelTolerance is < 0 or > 255)
            throw new ArgumentOutOfRangeException(nameof(ChannelTolerance), ChannelTolerance, "ChannelTolerance must be in [0, 255].");
        if (!double.IsFinite(MaxDivergentFraction) || MaxDivergentFraction is < 0.0 or > 1.0)
            throw new ArgumentOutOfRangeException(nameof(MaxDivergentFraction), MaxDivergentFraction, "MaxDivergentFraction must be finite and in [0, 1].");
        if (!Enum.IsDefined(AlphaMode))
            throw new ArgumentOutOfRangeException(nameof(AlphaMode), AlphaMode, "Invalid alpha comparison mode.");
        if (Masks is null)
            throw new ArgumentException("Masks list cannot be null.", nameof(Masks));
    }

    public void Validate(int imageWidth, int imageHeight)
    {
        ValidateBoundsOnly();
        if (imageWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageWidth), imageWidth, "Image width must be positive.");
        if (imageHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(imageHeight), imageHeight, "Image height must be positive.");

        for (var i = 0; i < Masks.Count; i++)
        {
            var mask = Masks[i];
            if (string.IsNullOrWhiteSpace(mask.Reason))
                throw new ArgumentException($"Mask at index {i} must include a non-empty justification reason.", nameof(Masks));
            if (mask.X < 0 || mask.Y < 0 || mask.Width <= 0 || mask.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(Masks), $"Mask at index {i} has invalid coordinates or non-positive size ({mask.X},{mask.Y},{mask.Width}x{mask.Height}).");
            if ((long)mask.X + mask.Width > imageWidth || (long)mask.Y + mask.Height > imageHeight)
                throw new ArgumentOutOfRangeException(nameof(Masks), $"Mask at index {i} ({mask.X},{mask.Y},{mask.Width}x{mask.Height}) exceeds image bounds {imageWidth}x{imageHeight}.");
        }
    }
}

/// <summary>Tight axis-aligned pixel rectangle enclosing all divergent unmasked pixels.</summary>
public readonly record struct VisualDiffBounds(int X, int Y, int Width, int Height);

/// <summary>Transparent summary metrics from comparing two compatible RGBA8 buffers.</summary>
public readonly record struct VisualComparisonMetrics(
    long TotalPixels,
    long MaskedPixels,
    long ValidPixels,
    long DivergentPixels,
    double DivergentFraction,
    int MaxChannelError,
    double MeanChannelError,
    VisualDiffBounds? DiffBounds);

/// <summary>Outcome of a pure RGBA8 visual comparison, including an optional highlighted diff image.</summary>
public sealed record VisualComparisonResult(
    bool Passed,
    string? FailureCode,
    string? FailureMessage,
    VisualComparisonMetrics? Metrics,
    VisualImageBuffer? DiffImage);

/// <summary>
/// Pure, GPU-free RGBA8 image comparator using max absolute per-channel error in 0..255
/// with explicit alpha handling, non-overlapping union masks, and highlighted diff output.
/// </summary>
public static class VisualImageComparer
{
    public const string FormatMismatchCode = "VISUAL_FORMAT_MISMATCH";
    public const string ColorSpaceMismatchCode = "VISUAL_COLOR_SPACE_MISMATCH";
    public const string OrientationMismatchCode = "VISUAL_ORIENTATION_MISMATCH";
    public const string DimensionMismatchCode = "VISUAL_DIMENSION_MISMATCH";
    public const string RegressionCode = "VISUAL_REGRESSION";

    public static VisualComparisonResult Compare(
        VisualImageBuffer actual,
        VisualImageBuffer reference,
        VisualComparisonOptions options)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(options);
        options.ValidateBoundsOnly();

        if (actual.PixelFormat != reference.PixelFormat)
        {
            return new VisualComparisonResult(
                Passed: false,
                FailureCode: FormatMismatchCode,
                FailureMessage: $"Pixel format mismatch: actual is {actual.PixelFormat}, reference is {reference.PixelFormat}.",
                Metrics: null,
                DiffImage: null);
        }

        if (actual.ColorSpace != reference.ColorSpace)
        {
            return new VisualComparisonResult(
                Passed: false,
                FailureCode: ColorSpaceMismatchCode,
                FailureMessage: $"Color space mismatch: actual is {actual.ColorSpace}, reference is {reference.ColorSpace}.",
                Metrics: null,
                DiffImage: null);
        }

        if (actual.Orientation != reference.Orientation)
        {
            return new VisualComparisonResult(
                Passed: false,
                FailureCode: OrientationMismatchCode,
                FailureMessage: $"Orientation mismatch: actual is {actual.Orientation}, reference is {reference.Orientation}.",
                Metrics: null,
                DiffImage: null);
        }

        if (actual.Width != reference.Width || actual.Height != reference.Height)
        {
            return new VisualComparisonResult(
                Passed: false,
                FailureCode: DimensionMismatchCode,
                FailureMessage: $"Dimension mismatch (auto-resize is disabled): actual is {actual.Width}x{actual.Height}, reference is {reference.Width}x{reference.Height}.",
                Metrics: null,
                DiffImage: null);
        }

        var width = actual.Width;
        var height = actual.Height;
        options.Validate(width, height);

        var totalPixels = (long)width * height;
        var masked = new bool[totalPixels];
        for (var i = 0; i < options.Masks.Count; i++)
        {
            var rect = options.Masks[i];
            for (var y = rect.Y; y < rect.Y + rect.Height; y++)
            {
                var rowStart = y * width;
                for (var x = rect.X; x < rect.X + rect.Width; x++)
                    masked[rowStart + x] = true;
            }
        }

        long maskedPixels = 0;
        for (var i = 0; i < masked.Length; i++)
        {
            if (masked[i])
                maskedPixels++;
        }

        var validPixels = totalPixels - maskedPixels;
        if (validPixels <= 0)
            throw new ArgumentException("Visual comparison masks cannot cover the entire image.", nameof(options));

        var actualBytes = actual.Pixels.Span;
        var referenceBytes = reference.Pixels.Span;
        var diffBytes = new byte[actualBytes.Length];
        var compareAlpha = options.AlphaMode == VisualAlphaComparisonMode.Compare;
        var channelTolerance = options.ChannelTolerance;

        long divergentPixels = 0;
        long errorSum = 0;
        var globalMaxError = 0;
        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = -1;
        var maxY = -1;

        for (var y = 0; y < height; y++)
        {
            var rowPixelBase = y * width;
            for (var x = 0; x < width; x++)
            {
                var pixelIndex = rowPixelBase + x;
                var byteOffset = pixelIndex * 4;

                var aR = actualBytes[byteOffset];
                var aG = actualBytes[byteOffset + 1];
                var aB = actualBytes[byteOffset + 2];
                var aA = actualBytes[byteOffset + 3];

                var rR = referenceBytes[byteOffset];
                var rG = referenceBytes[byteOffset + 1];
                var rB = referenceBytes[byteOffset + 2];
                var rA = referenceBytes[byteOffset + 3];

                var luma = (byte)((rR * 77 + rG * 150 + rB * 29) >> 8);
                if (masked[pixelIndex])
                {
                    diffBytes[byteOffset] = (byte)(24 + luma / 5);
                    diffBytes[byteOffset + 1] = (byte)(40 + luma / 5);
                    diffBytes[byteOffset + 2] = (byte)(72 + luma / 4);
                    diffBytes[byteOffset + 3] = 255;
                    continue;
                }

                var maxDiff = Math.Max(Math.Abs(aR - rR), Math.Max(Math.Abs(aG - rG), Math.Abs(aB - rB)));
                if (compareAlpha)
                    maxDiff = Math.Max(maxDiff, Math.Abs(aA - rA));

                if (maxDiff > globalMaxError)
                    globalMaxError = maxDiff;
                errorSum += maxDiff;

                if (maxDiff > channelTolerance)
                {
                    divergentPixels++;
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;

                    diffBytes[byteOffset] = 255;
                    diffBytes[byteOffset + 1] = (byte)Math.Clamp(128 - (maxDiff / 2), 0, 128);
                    diffBytes[byteOffset + 2] = (byte)(maxDiff >= 250 ? 32 : 210);
                    diffBytes[byteOffset + 3] = 255;
                }
                else
                {
                    var dimmed = (byte)(luma / 3);
                    diffBytes[byteOffset] = dimmed;
                    diffBytes[byteOffset + 1] = dimmed;
                    diffBytes[byteOffset + 2] = dimmed;
                    diffBytes[byteOffset + 3] = 255;
                }
            }
        }

        var divergentFraction = (double)divergentPixels / validPixels;
        var meanChannelError = (double)errorSum / validPixels;
        VisualDiffBounds? diffBounds = divergentPixels > 0
            ? new VisualDiffBounds(minX, minY, maxX - minX + 1, maxY - minY + 1)
            : null;
        var metrics = new VisualComparisonMetrics(
            totalPixels,
            maskedPixels,
            validPixels,
            divergentPixels,
            divergentFraction,
            globalMaxError,
            meanChannelError,
            diffBounds);
        var diffImage = new VisualImageBuffer(width, height, diffBytes, actual.ColorSpace, actual.Orientation, actual.PixelFormat);
        var passed = divergentFraction <= options.MaxDivergentFraction;

        return new VisualComparisonResult(
            passed,
            passed ? null : RegressionCode,
            passed
                ? null
                : $"Visual regression: {divergentPixels}/{validPixels} valid pixels ({divergentFraction:P4}) exceeded channelTolerance={channelTolerance} (maxAllowedFraction={options.MaxDivergentFraction:P4}, maxError={globalMaxError}, meanError={meanChannelError:F4}).",
            metrics,
            diffImage);
    }
}
