using Microsoft.Maui.Storage;

namespace AutoFlip;

internal static class SwipeHistory
{
    private const string Key = "autoflip.swipeHistory.v1";
    private const string LegacyKey = "autoflip.swipeCount";
    private static readonly object Gate = new();
    private static SwipeTotals? _totals;
    private static long _sessionCount;

    public static SwipeTotals Read()
    {
        lock (Gate)
            return Current();
    }

    public static long SessionCount
    {
        get
        {
            lock (Gate)
                return _sessionCount;
        }
    }

    public static void Record(SwipeMethod method)
    {
        lock (Gate)
        {
            Save(Current().Add(method));
            _sessionCount++;
        }
    }

    public static void Clear()
    {
        lock (Gate)
            Save(default);
    }

    private static SwipeTotals Current() => _totals ??=
        SwipeTotals.Decode(Preferences.Get(Key, ""), Preferences.Get(LegacyKey, 0));

    private static void Save(SwipeTotals totals)
    {
        // Store a single snapshot so the total and detail remain consistent.
        // An encoded all-zero snapshot also records that the old total was cleared.
        Preferences.Set(Key, totals.Encode());
        _totals = totals;
    }
}
