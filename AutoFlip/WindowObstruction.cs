namespace AutoFlip;

internal static class WindowObstruction
{
    // Swipe paths stay inside the content, far from either side. A small
    // handle anchored to one screen edge cannot receive those gestures.
    public static bool IsPassiveEdgeHandle(PixelBox window, PixelBox target, int maxWidthPx)
    {
        if (target.Width <= 0 || target.Height <= 0 || window.Width <= 0 || window.Height <= 0)
            return false;
        var maxWidth = Math.Min(maxWidthPx, target.Width / 25);
        if (window.Width > maxWidth || window.Height > target.Height / 4 ||
            window.Y < target.Y || window.Bottom > target.Bottom)
            return false;

        const int edgeTolerance = 2;
        return Math.Abs((long)window.X - target.X) <= edgeTolerance ||
               Math.Abs((long)window.Right - target.Right) <= edgeTolerance;
    }
}
