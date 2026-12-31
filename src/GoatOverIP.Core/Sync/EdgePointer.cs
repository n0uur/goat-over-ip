using System;

namespace GoatOverIP.Core.Sync
{
    // Where to put a marker for something off the screen.
    public static class EdgePointer
    {
        // Follows a direction from a point on the screen to the border of the area markers may use.
        public static (float X, float Y) Reach(float fromX, float fromY, float directionX, float directionY,
            float left, float bottom, float right, float top)
        {
            // Somebody at the very border of the screen is still inside of the area for this.
            fromX = Math.Min(Math.Max(fromX, left), right);
            fromY = Math.Min(Math.Max(fromY, bottom), top);
            float along = float.PositiveInfinity;
            if (directionX > 0f) along = Math.Min(along, (right - fromX) / directionX);
            else if (directionX < 0f) along = Math.Min(along, (left - fromX) / directionX);
            if (directionY > 0f) along = Math.Min(along, (top - fromY) / directionY);
            else if (directionY < 0f) along = Math.Min(along, (bottom - fromY) / directionY);
            if (float.IsInfinity(along) || float.IsNaN(along)) return (fromX, fromY);
            return (Math.Min(Math.Max(fromX + directionX * along, left), right), Math.Min(Math.Max(fromY + directionY * along, bottom), top));
        }
    }
}
