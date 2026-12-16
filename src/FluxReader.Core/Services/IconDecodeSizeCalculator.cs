namespace FluxReader.Core.Services;

public readonly record struct IconDecodeSize(int Width, int Height);

public readonly record struct BoundedIconDimensions(uint Width, uint Height);

public static class IconDecodeSizeCalculator
{
    public const int DefaultMaximumDecodePixelSize = 128;
    public const uint DefaultMaximumCachedPixelSize = 256;

    public static IconDecodeSize CalculateDecodePixelSize(
        uint naturalWidth,
        uint naturalHeight,
        int maximumPixelSize = DefaultMaximumDecodePixelSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPixelSize);

        if (naturalWidth == 0 || naturalHeight == 0)
        {
            return new IconDecodeSize(maximumPixelSize, 0);
        }

        if (naturalWidth <= (uint)maximumPixelSize && naturalHeight <= (uint)maximumPixelSize)
        {
            return default;
        }

        return naturalWidth >= naturalHeight
            ? new IconDecodeSize(maximumPixelSize, 0)
            : new IconDecodeSize(0, maximumPixelSize);
    }

    public static BoundedIconDimensions? CalculateBoundedDimensions(
        uint naturalWidth,
        uint naturalHeight,
        uint maximumPixelSize = DefaultMaximumCachedPixelSize)
    {
        ArgumentOutOfRangeException.ThrowIfZero(maximumPixelSize);

        if (naturalWidth == 0 ||
            naturalHeight == 0 ||
            (naturalWidth <= maximumPixelSize && naturalHeight <= maximumPixelSize))
        {
            return null;
        }

        if (naturalWidth >= naturalHeight)
        {
            var scaledHeight = Math.Max(
                1u,
                (uint)Math.Round(
                    (double)naturalHeight * maximumPixelSize / naturalWidth,
                    MidpointRounding.AwayFromZero));
            return new BoundedIconDimensions(maximumPixelSize, scaledHeight);
        }

        var scaledWidth = Math.Max(
            1u,
            (uint)Math.Round(
                (double)naturalWidth * maximumPixelSize / naturalHeight,
                MidpointRounding.AwayFromZero));
        return new BoundedIconDimensions(scaledWidth, maximumPixelSize);
    }
}
