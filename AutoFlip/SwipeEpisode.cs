namespace AutoFlip;

internal enum ObservedPage { Unknown, Playback, Ad, Clear }
internal enum SwipePhase { Monitoring, Candidate, Ready, Swiping, Verifying, Retry, Suspended }
internal enum SwipeDecision { None, Swipe, Verified, Exhausted }

internal sealed record PageObservation(ObservedPage Kind, string Line = "", PixelBox Box = default,
    AdSample? Sample = null, string Source = "", SwipeMethod? Method = null, bool Immediate = false);

internal sealed class SwipeEpisode
{
    public const int MaxAttempts = 3;
    private const long VerificationMs = 9_000;
    private string _line = "";
    private PixelBox _box;
    private long _lastAdAt;
    private long _verifyUntil;
    private long _tryAfter;
    private long _lastPlaybackAt;
    private int _adFrames;
    private int _playbackFrames;
    private int _clearFrames;
    private bool _gestureCompleted;
    private SwipeMethod? _initiatingMethod;
    public int Attempts { get; private set; }
    public SwipePhase Phase { get; private set; }
    public PixelBox PromptBox => _box;
    // A suspended episode still checks whether the prompt has cleared.
    public bool NeedsFreshOcr => Phase is SwipePhase.Candidate or SwipePhase.Ready or
        SwipePhase.Verifying or SwipePhase.Retry or SwipePhase.Suspended;
    public AdSample? Sample { get; private set; }
    public SwipeMethod? VerifiedMethod { get; private set; }

    public SwipeDecision Observe(PageObservation page, long now)
    {
        VerifiedMethod = null;
        if (Phase == SwipePhase.Swiping)
            return SwipeDecision.None;
        if (page.Kind == ObservedPage.Clear && Attempts != 0)
        {
            _playbackFrames = 0;
            _lastPlaybackAt = 0;
            _adFrames = 0;
            // The prompt may simply have been dismissed. Resume monitoring
            // after sustained absence without counting or training this swipe.
            if (++_clearFrames >= 3 && (now >= _tryAfter || Phase == SwipePhase.Suspended))
                ResetEpisode();
            else if (now > _verifyUntil && Phase != SwipePhase.Suspended)
            {
                Phase = SwipePhase.Suspended;
                return SwipeDecision.Exhausted;
            }
            return SwipeDecision.None;
        }
        _clearFrames = 0;
        if (page.Kind == ObservedPage.Playback)
        {
            _adFrames = 0;
            if (Attempts == 0)
            {
                Phase = SwipePhase.Monitoring;
                return SwipeDecision.None;
            }
            _playbackFrames = _lastPlaybackAt != 0 && now - _lastPlaybackAt <= 3_500 ? _playbackFrames + 1 : 1;
            _lastPlaybackAt = now;
            if (_playbackFrames < 2)
                return SwipeDecision.None;
            var verified = Attempts > 0 && _gestureCompleted && now <= _verifyUntil;
            if (verified)
                VerifiedMethod = _initiatingMethod;
            // Leave Sample available to the caller until the next episode starts.
            ResetEpisode();
            return verified ? SwipeDecision.Verified : SwipeDecision.None;
        }

        _playbackFrames = 0;
        _lastPlaybackAt = 0;
        if (page.Kind != ObservedPage.Ad)
        {
            _adFrames = 0;
            if (Attempts == 0)
                Phase = SwipePhase.Monitoring;
            else if (now > _verifyUntil && Phase != SwipePhase.Suspended)
            {
                Phase = SwipePhase.Suspended;
                return SwipeDecision.Exhausted;
            }
            return SwipeDecision.None;
        }

        var same = _line == page.Line && Math.Abs(_box.CenterX - page.Box.CenterX) <= 14 &&
                   Math.Abs(_box.CenterY - page.Box.CenterY) <= 8;
        if (Attempts != 0 && (!same || Phase == SwipePhase.Suspended))
        {
            _adFrames = 0;
            if (now > _verifyUntil && Phase != SwipePhase.Suspended)
            {
                Phase = SwipePhase.Suspended;
                return SwipeDecision.Exhausted;
            }
            return SwipeDecision.None;
        }
        if (!same || now - _lastAdAt > 3_500 || _adFrames == 0)
        {
            _adFrames = 0;
            if (Attempts == 0)
                Sample = null;
        }
        _lastAdAt = now;
        _line = page.Line;
        _box = page.Box;
        _adFrames = Math.Min(_adFrames + 1, 2);
        if (page.Sample is not null && Attempts == 0)
            Sample = page.Sample;
        if (Attempts != 0 && now < _tryAfter)
            return SwipeDecision.None;
        if (Attempts >= MaxAttempts || (Attempts != 0 && now > _verifyUntil))
        {
            Phase = SwipePhase.Suspended;
            return SwipeDecision.Exhausted;
        }
        if (_adFrames < 2 && (Attempts != 0 || !page.Immediate))
        {
            Phase = Attempts == 0 ? SwipePhase.Candidate : SwipePhase.Retry;
            return SwipeDecision.None;
        }
        if (Attempts == 0)
            _initiatingMethod = page.Method;
        Phase = SwipePhase.Ready;
        return SwipeDecision.Swipe;
    }

    public void BeginSwipe()
    {
        Attempts++;
        _clearFrames = 0;
        Phase = SwipePhase.Swiping;
        _adFrames = 0;
        _playbackFrames = 0;
        _lastPlaybackAt = 0;
    }

    public void FinishGesture(long now, bool completed, long cooldown)
    {
        if (Phase != SwipePhase.Swiping)
            return;
        _gestureCompleted |= completed;
        _verifyUntil = now + Math.Max(VerificationMs, cooldown + 3_500);
        _tryAfter = now + (completed ? Math.Max(850, cooldown) : 1_000) + (Attempts - 1) * 700;
        Phase = completed ? SwipePhase.Verifying : SwipePhase.Retry;
    }

    private void ResetEpisode()
    {
        Phase = SwipePhase.Monitoring;
        Attempts = _clearFrames = _playbackFrames = 0;
        _gestureCompleted = false;
        _initiatingMethod = null;
        _line = "";
    }

    // A failed capture interrupts consecutive evidence and can never prove playback.
    public void LoseFrame()
    {
        _clearFrames = 0;
        _adFrames = 0;
        _playbackFrames = 0;
        _lastPlaybackAt = 0;
    }
}
