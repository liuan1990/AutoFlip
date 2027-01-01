using System.Globalization;

namespace AutoFlip;

internal enum SwipeMethod { SmartOcr, SmartTemplate, ManualOcr, Accessibility }

internal readonly record struct SwipeTotals(long SmartOcr, long SmartTemplate, long ManualOcr,
    long Accessibility, long Legacy)
{
    public long Verified => SmartOcr + SmartTemplate;
    public long CompletedGestures => ManualOcr + Accessibility;
    public long Total => Verified + CompletedGestures + Legacy;

    public SwipeTotals Add(SwipeMethod method) => method switch
    {
        SwipeMethod.SmartOcr => this with { SmartOcr = SmartOcr + 1 },
        SwipeMethod.SmartTemplate => this with { SmartTemplate = SmartTemplate + 1 },
        SwipeMethod.ManualOcr => this with { ManualOcr = ManualOcr + 1 },
        SwipeMethod.Accessibility => this with { Accessibility = Accessibility + 1 },
        _ => throw new ArgumentOutOfRangeException(nameof(method))
    };

    public string Encode() => FormattableString.Invariant($"{SmartOcr},{SmartTemplate},{ManualOcr},{Accessibility},{Legacy}");

    public static SwipeTotals Decode(string value, int legacy)
    {
        var parts = value.Split(',');
        if (parts.Length != 5)
            return new(0, 0, 0, 0, Math.Max(0, legacy));

        Span<long> counts = stackalloc long[5];
        for (var i = 0; i < counts.Length; i++)
            if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out counts[i]) ||
                counts[i] > long.MaxValue / counts.Length)
                return new(0, 0, 0, 0, Math.Max(0, legacy));
        return new(counts[0], counts[1], counts[2], counts[3], counts[4]);
    }
}
