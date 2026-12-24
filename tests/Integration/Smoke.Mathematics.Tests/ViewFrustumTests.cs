using Xunit;

namespace Smoke.Mathematics.Tests;

public sealed class ViewFrustumTests
{
    [Fact]
    public void ZeroToOneClipBoundaries() => ViewFrustumCases.ValidateClipBoundaries();

    [Fact]
    public void TransformedBoundsMatchClipSpaceCorners() => ViewFrustumCases.ValidateTransformedBounds();

    [Fact]
    public void LinearColorSrgbKelvinAndOklab() => ViewFrustumCases.ValidateLinearColorAndOklab();
}
