namespace AutoFlip;

// Sparse masks on the 480-wide grid. Compare the icon fill to its own
// outline and cutouts; video pixels, labels and counters are not templates.
internal static class PlaybackIcons
{
    private static readonly (int X, int Y)[] Star =
        [(0,-14), (-3,-9), (3,-9), (-14,-5), (14,-5), (-10,-2), (10,-2),
         (-7,4), (7,4), (-9,11), (9,11), (0,10)];
    private static readonly (int X, int Y)[] StarOutside =
        [(-8,-15), (8,-15), (-13,-11), (13,-11), (-20,1), (20,1),
         (-15,7), (15,7), (-16,14), (16,14), (0,18)];
    private static readonly (int X, int Y)[] Bubble =
        [(0,-15), (-9,-12), (9,-12), (-15,-8), (15,-8), (-15,-2), (15,-2),
         (-6,2), (6,2), (-10,6), (10,6), (0,9)];
    private static readonly (int X, int Y)[] BubbleOutside =
        [(-15,-17), (15,-17), (-23,-7), (23,-7), (-21,5), (21,5),
         (-16,12), (16,12), (-9,17), (12,16)];

    public static PixelBox Region(int height) =>
        new(GrayBand.GridWidth - 80, height * 46 / 100, 80, height * 79 / 100 - height * 46 / 100);

    public static bool Match(GrayBand band)
    {
        var area = band.Bounds;
        for (var x = area.Right - 48; x <= area.Right - 35; x++)
        for (var y = area.Y + 15; y + 117 < area.Bottom; y++)
        {
            var tone = band.At(x, y);
            if (tone < 145 || !Fits(Star, x, y, tone, 1, false) ||
                !Fits(StarOutside, x, y, tone, 2, true))
                continue;
            for (var cy = y + 94; cy <= y + 100; cy++)
            {
                var fill = band.At(x, cy + 4);
                if (Math.Abs(fill - tone) > 16 || !Fits(Bubble, x, cy, fill, 1, false) ||
                    !Fits(BubbleOutside, x, cy, fill, 3, true))
                    continue;
                var dots = 0;
                for (var dx = -9; dx <= 9; dx += 9)
                    if (Math.Abs(band.At(x + dx, cy - 3) - fill) >= 13) dots++;
                if (dots >= 2) return true;
            }
        }
        return false;

        bool Fits((int X, int Y)[] points, int x, int y, int fill, int misses, bool outside)
        {
            foreach (var (dx, dy) in points)
            {
                var delta = Math.Abs(band.At(x + dx, y + dy) - fill);
                if ((outside ? delta < 16 : delta > 10) && --misses < 0)
                    return false;
            }
            return true;
        }
    }
}
