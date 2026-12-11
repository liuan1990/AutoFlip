namespace AutoFlip;

internal static class ProcessingLog
{
    public const int PreviewCount = 3;
    public const int Capacity = 30;
    private static readonly object Gate = new();
    private static readonly List<ProcessingLogEntry> Entries = new(Capacity);
    private static long _revision;

    public static void Add(string title, string detail = "")
    {
        lock (Gate)
        {
            var now = DateTime.Now;
            if (Entries.Count > 0 && Entries[^1].Title == title && Entries[^1].Detail == detail)
            {
                var previous = Entries[^1];
                Entries[^1] = previous with { Time = now, Count = previous.Count + 1 };
            }
            else
            {
                if (Entries.Count == Capacity)
                    Entries.RemoveAt(0);
                Entries.Add(new ProcessingLogEntry(now, title, detail, 1));
            }

            _revision++;
        }
    }

    public static ProcessingLogEntry[]? ReadChanges(ref long revision, int limit)
    {
        lock (Gate)
        {
            if (revision == _revision)
                return null;

            revision = _revision;
            var result = new ProcessingLogEntry[Math.Min(limit, Entries.Count)];
            for (var i = 0; i < result.Length; i++)
                result[i] = Entries[Entries.Count - 1 - i];
            return result;
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            if (Entries.Count == 0)
                return;

            Entries.Clear();
            _revision++;
        }
    }
}

internal sealed record ProcessingLogEntry(DateTime Time, string Title, string Detail, int Count)
{
    public string Timestamp => Time.ToString("HH:mm:ss");
    public string Heading => Count > 1 ? $"{Title} ×{Count}" : Title;
    public bool HasDetail => Detail.Length > 0;
}
