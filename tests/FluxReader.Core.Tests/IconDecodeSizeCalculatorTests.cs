using FluxReader.Core.Services;

namespace FluxReader.Core.Tests;

[TestClass]
public sealed class IconDecodeSizeCalculatorTests
{
    [TestMethod]
    [DataRow(16u, 16u)]
    [DataRow(32u, 32u)]
    [DataRow(128u, 128u)]
    [DataRow(128u, 64u)]
    [DataRow(64u, 128u)]
    public void CalculateDecodePixelSize_DoesNotUpscaleSmallIcons(uint width, uint height)
    {
        var decodeSize = IconDecodeSizeCalculator.CalculateDecodePixelSize(width, height, 128);

        Assert.AreEqual(new IconDecodeSize(0, 0), decodeSize);
    }

    [TestMethod]
    [DataRow(3024u, 3024u, 128, 0)]
    [DataRow(2048u, 513u, 128, 0)]
    [DataRow(513u, 2048u, 0, 128)]
    [DataRow(0u, 100u, 128, 0)]
    [DataRow(100u, 0u, 128, 0)]
    public void CalculateDecodePixelSize_CapsLongestEdgeWhilePreservingAspectRatio(
        uint width,
        uint height,
        int expectedWidth,
        int expectedHeight)
    {
        var decodeSize = IconDecodeSizeCalculator.CalculateDecodePixelSize(width, height, 128);

        Assert.AreEqual(new IconDecodeSize(expectedWidth, expectedHeight), decodeSize);
    }

    [TestMethod]
    [DataRow(16u, 16u)]
    [DataRow(256u, 256u)]
    [DataRow(256u, 128u)]
    [DataRow(0u, 300u)]
    public void CalculateBoundedDimensions_ReturnsNullWhenAlreadyWithinLimit(uint width, uint height)
    {
        var bounded = IconDecodeSizeCalculator.CalculateBoundedDimensions(width, height, 256);

        Assert.IsNull(bounded);
    }

    [TestMethod]
    [DataRow(3024u, 3024u, 256u, 256u)]
    [DataRow(2048u, 513u, 256u, 64u)]
    [DataRow(513u, 2048u, 64u, 256u)]
    [DataRow(10000u, 10u, 256u, 1u)]
    [DataRow(10u, 10000u, 1u, 256u)]
    public void CalculateBoundedDimensions_PreservesAspectRatioWithMinimumOnePixel(
        uint width,
        uint height,
        uint expectedWidth,
        uint expectedHeight)
    {
        var bounded = IconDecodeSizeCalculator.CalculateBoundedDimensions(width, height, 256);

        Assert.AreEqual(new BoundedIconDimensions(expectedWidth, expectedHeight), bounded);
    }
}
