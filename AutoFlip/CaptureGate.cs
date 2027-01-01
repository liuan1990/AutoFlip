namespace AutoFlip;

// State transitions are serialized by the service handler. Workers may only
// read IsCurrent. A delayed result can never release another frame's slot.
internal sealed class CaptureGate
{
    public const long MaxSwipeAgeMs = 2_000;
    private long _sequence;
    private long _active;
    public long Active => Volatile.Read(ref _active);
    public long StartedAt { get; private set; }
    public bool CheckingWindow { get; private set; }
    public bool ReadingText { get; private set; }
    public long TextDeadline { get; private set; }

    public long TryStart(long now)
    {
        if (Active != 0) return 0;
        StartedAt = now;
        Volatile.Write(ref _active, ++_sequence);
        return _sequence;
    }

    public bool IsCurrent(long id) => id != 0 && Active == id;
    public bool Fresh(long id, long now) => IsCurrent(id) && now - StartedAt <= MaxSwipeAgeMs;

    public bool BeginCheck(long id, long now)
    {
        if (CheckingWindow || ReadingText || !Fresh(id, now)) return false;
        CheckingWindow = true;
        return true;
    }

    public bool BeginText(long id, long now)
    {
        if (!Fresh(id, now) || CheckingWindow || ReadingText) return false;
        TextDeadline = Math.Min(StartedAt + MaxSwipeAgeMs, now + 350);
        ReadingText = true;
        return true;
    }

    public bool EndText(long id, long now)
    {
        if (!IsCurrent(id) || !ReadingText) return false;
        ReadingText = false;
        return now <= TextDeadline;
    }

    public bool FinishRecognition(long id) => !CheckingWindow && !ReadingText && Complete(id);

    public bool Complete(long id)
    {
        if (!IsCurrent(id)) return false;
        Cancel();
        return true;
    }

    public void Cancel()
    {
        Volatile.Write(ref _active, 0);
        CheckingWindow = false;
        ReadingText = false;
    }
}
