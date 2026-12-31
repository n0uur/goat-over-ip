using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class EdgePointerTests
    {
        // An area of 100 to 900 by 50 to 450, seen from its middle.
        [Theory]
        [InlineData(0f, -1f, 500f, 50f)]
        [InlineData(0f, 1f, 500f, 450f)]
        [InlineData(1f, 0f, 900f, 250f)]
        [InlineData(-3f, 0f, 100f, 250f)]
        [InlineData(1f, 1f, 700f, 450f)]
        [InlineData(4f, -1f, 900f, 150f)]
        [InlineData(0f, 0f, 500f, 250f)]
        public void Marker_StandsWhereTheDirectionLeavesTheArea(float x, float y, float atX, float atY)
        {
            (float foundX, float foundY) = EdgePointer.Reach(500f, 250f, x, y, 100f, 50f, 900f, 450f);
            Assert.Equal(atX, foundX, 2);
            Assert.Equal(atY, foundY, 2);
        }

        [Fact]
        public void Marker_NeverLeavesTheArea_EvenFromOutside()
        {
            (float x, float y) = EdgePointer.Reach(950f, 480f, 1f, 1f, 100f, 50f, 900f, 450f);
            Assert.Equal((900f, 450f), (x, y));
        }
    }
}
