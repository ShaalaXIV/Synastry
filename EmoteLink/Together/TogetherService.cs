using System.Collections.Concurrent;

namespace EmoteLink.Together;

/// <summary>Where a shared Finish is.</summary>
public enum FinishPhase
{
    None,
    /// <summary>The pace climbs evenly to the fastest pace.</summary>
    Building,
    /// <summary>Slowing into the loop's deepest frame, then stopped there while the pulses play.</summary>
    Holding,
    /// <summary>Playing slowly until someone presses Again.</summary>
    After
}

/// <summary>Whether your animation keeps time with the room host's.</summary>
public enum StepState { Off, InStep, Catching, Cant }

/// <summary>The pace and Finish a player last chose, sent to the room inside their body profile. Ids are
/// the sender's clock in milliseconds and only say that something changed.</summary>
public sealed class SharedTogether
{
    public long PaceId { get; set; }
    public int Pace { get; set; } = 2;
    public long FinishId { get; set; }
    /// <summary>"build" (pressed Finish), "again" or "off" (Slower called it off).</summary>
    public string Finish { get; set; } = "";
    public float Build { get; set; } = 15f;
    public float Top { get; set; } = 1.5f;
    public int Pulses { get; set; } = 6;
}

/// <summary>What the player switched on under Playing together.</summary>
internal sealed record TogetherSettings(bool KeepInStep, bool SharePace, bool Toes, bool Haptics,
    float BuildSeconds, float TopPace, int Pulses)
{
    public bool Any => KeepInStep || SharePace || Toes || Haptics;
}

/// <summary>A character in the room this frame: you or a room member near you.</summary>
internal sealed record TogetherActor(nint Address, string Name, bool IsLocal, bool IsHost, bool Looping);

/// <summary>The stroke in your couple animation, measured by the bone bender: how deep the tip is now
/// (yalms past the opening), how deep that is between the loop's shallowest and deepest (0-1), and when
/// in the giver's loop the deepest frame comes, once most of the loop has been seen.</summary>
internal sealed record StrokeReport(nint GiverAddress, string Giver, string Receiver, float Depth, float Depth01,
    float Deepest, float Duration, float DeepestTime, bool DeepestKnown);

/// <summary>
/// Playing together, on the framework thread: every screen eases the room toward the host's loop
/// position, so nobody restarts; one pace for the whole room, shared through body profiles; and Finish,
/// which builds the pace up, slows into the deepest frame, pulses there, then plays slowly until Again.
/// Every screen runs the same steps for everyone it shows, so they all see the same thing. It only ever
/// changes animation speed; nobody is moved.
/// </summary>
internal sealed class TogetherService
{
    public static readonly float[] Paces = [0.7f, 0.85f, 1f, 1.15f, 1.3f, 1.5f];
    private const int NormalPace = 2;
    private const float InStepSeconds = 1.5f / 30f;
    private const float CatchUpSeconds = 2f;
    private const float MaxCorrection = 0.3f;
    private const float SameLoopTolerance = 0.03f;
    private const float PulseSeconds = 0.8f;
    private const float PulseSpeed = 0.5f;
    private const float AfterSpeed = 0.6f;
    private const float ApproachTimeout = 6f;

    private readonly ConcurrentQueue<(string Name, SharedTogether? Shared)> incoming = new();
    private readonly Dictionary<string, (long Pace, long Finish)> seen = new(StringComparer.Ordinal);
    private Dictionary<nint, float> corrections = [];
    private HashSet<nint> present = [];
    private TogetherSettings settings = new(false, false, false, false, 15f, 1.5f, 6);
    private float finishSeconds;
    private float buildSeconds = 15f, topPace = 1.5f;
    private int pulses = 6;
    private int beforePace = NormalPace;
    private bool approaching;
    private float approachSeconds;
    private float lastRemaining = float.MaxValue;
    private float holdSeconds;
    private float? finishSpeed;

    /// <summary>What you share with the room; changes whenever you press something.</summary>
    public SharedTogether Own { get; } = new();

    /// <summary>Raised when <see cref="Own"/> changed and should go to the room.</summary>
    public event Action? OwnChanged;

    public int PaceIndex { get; private set; } = NormalPace;
    /// <summary>Who set the pace last ("You" or a name), and when (Environment.TickCount64).</summary>
    public string PaceBy { get; private set; } = "";
    public long PaceAt { get; private set; }
    public FinishPhase Phase { get; private set; }
    public bool Approaching => Phase == FinishPhase.Holding && approaching;
    public float BuildSecondsLeft => Phase == FinishPhase.Building ? MathF.Max(0f, buildSeconds - finishSeconds) : 0f;
    public int Pulse => Phase == FinishPhase.Holding && !approaching ? Math.Min(pulses, (int)(holdSeconds / PulseSeconds) + 1) : 0;
    public int PulseCount => pulses;
    /// <summary>The pace everyone plays at right now: the shared pace, or what Finish holds it at.</summary>
    public float CurrentPace => finishSpeed ?? Paces[PaceIndex];

    public StepState Step { get; private set; }
    public float FramesApart { get; private set; }
    public string StepWith { get; private set; } = "";
    public float LoopSeconds { get; private set; }
    public float OtherLoopSeconds { get; private set; }

    /// <summary>The latest stroke, for the panel, the toes and HapticSync.</summary>
    public StrokeReport? Stroke { get; private set; }

    /// <summary>0-1 for HapticSync: strongest at the deepest frame, a beat with every pulse, nothing
    /// when no couple animation is playing.</summary>
    public float HapticLevel { get; private set; }

    public bool Active { get; private set; }

    // ---- Your buttons -------------------------------------------------------------------------

    public void Slower()
    {
        if (Phase == FinishPhase.Building)
        {
            EndFinish(beforePace);
            ShareFinish("off");
            return;
        }
        if (Phase == FinishPhase.Holding) return;
        if (Phase == FinishPhase.After) EndFinish(PaceIndex);
        SetPace(PaceIndex - 1, "You", share: true);
    }

    public void Faster()
    {
        if (Phase is FinishPhase.Building or FinishPhase.Holding) return;
        if (Phase == FinishPhase.After) EndFinish(PaceIndex);
        SetPace(PaceIndex + 1, "You", share: true);
    }

    public void PressFinish()
    {
        if (Phase != FinishPhase.None) return;
        Own.Build = settings.BuildSeconds;
        Own.Top = settings.TopPace;
        Own.Pulses = settings.Pulses;
        StartFinish(settings.BuildSeconds, settings.TopPace, settings.Pulses);
        ShareFinish("build");
    }

    public void PressAgain()
    {
        if (Phase == FinishPhase.None) return;
        EndFinish(beforePace);
        ShareFinish("again");
    }

    /// <summary>A room member's shared pace and Finish, from any thread.</summary>
    public void TakeShared(string name, SharedTogether? shared) => incoming.Enqueue((name, shared));

    /// <summary>The room is gone: back to normal pace.</summary>
    public void Reset()
    {
        while (incoming.TryDequeue(out _)) { }
        seen.Clear();
        corrections = [];
        present = [];
        EndFinish(NormalPace);
        PaceIndex = NormalPace;
        PaceBy = "";
        Own.PaceId = 0;
        Own.Pace = NormalPace;
        Own.FinishId = 0;
        Own.Finish = "";
        Step = StepState.Off;
        Stroke = null;
        HapticLevel = 0f;
        Active = false;
    }

    // ---- Each frame ---------------------------------------------------------------------------

    /// <summary>Takes in the room's choices, runs Finish and works out each character's speed.
    /// <paramref name="actors"/> is empty outside a couple animation in a room.</summary>
    public void Update(float deltaSeconds, TogetherSettings current, IReadOnlyList<TogetherActor> actors, StrokeReport? stroke)
    {
        settings = current;
        Stroke = stroke;
        while (incoming.TryDequeue(out var update)) Adopt(update.Name, update.Shared);
        Active = current.Any && actors.Count >= 2;
        present = Active ? actors.Select(actor => actor.Address).ToHashSet() : [];
        if (!Active)
        {
            corrections = [];
            Step = StepState.Off;
            HapticLevel = 0f;
            if (Phase != FinishPhase.None && actors.Count == 0) EndFinish(beforePace);
            return;
        }

        RunFinish(deltaSeconds, actors, stroke);
        KeepInStep(actors);
        HapticLevel = HapticFor(stroke);
    }

    /// <summary>The speed to hold a character at: <paramref name="own"/> (what Synastry would use
    /// anyway) unless the room's pace or Finish says otherwise, times the catch-up nudge.</summary>
    public float? SpeedFor(nint address, float? own)
    {
        if (!Active || !present.Contains(address)) return own;
        float? pace = Phase != FinishPhase.None ? finishSpeed : settings.SharePace && PaceIndex != NormalPace ? Paces[PaceIndex] : null;
        var correction = corrections.GetValueOrDefault(address, 1f);
        if (pace is null && correction == 1f) return own;
        return (pace ?? own ?? 1f) * correction;
    }

    /// <summary>The characters whose speed this frame comes from playing together.</summary>
    public IEnumerable<nint> Affected => Active && (Phase != FinishPhase.None || (settings.SharePace && PaceIndex != NormalPace))
        ? present
        : corrections.Keys;

    // ---- Pace and Finish ----------------------------------------------------------------------

    private void SetPace(int index, string by, bool share)
    {
        PaceIndex = Math.Clamp(index, 0, Paces.Length - 1);
        PaceBy = by;
        PaceAt = Environment.TickCount64;
        if (!share) return;
        Own.Pace = PaceIndex;
        Own.PaceId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        OwnChanged?.Invoke();
    }

    private void ShareFinish(string state)
    {
        Own.Finish = state;
        Own.FinishId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        OwnChanged?.Invoke();
    }

    private void StartFinish(float build, float top, int pulseCount)
    {
        beforePace = PaceIndex;
        buildSeconds = Math.Clamp(build, 3f, 60f);
        topPace = Math.Clamp(top, 1f, 2f);
        pulses = Math.Clamp(pulseCount, 0, 20);
        finishSeconds = 0f;
        approaching = false;
        holdSeconds = 0f;
        Phase = FinishPhase.Building;
        finishSpeed = Paces[beforePace];
    }

    private void EndFinish(int pace)
    {
        Phase = FinishPhase.None;
        finishSpeed = null;
        approaching = false;
        PaceIndex = Math.Clamp(pace, 0, Paces.Length - 1);
    }

    /// <summary>A room member pressed something. Their first profile only tells us where they are;
    /// a newer pace than ours is taken, a Finish only once it changes after that.</summary>
    private void Adopt(string name, SharedTogether? shared)
    {
        if (shared is null) return;
        var first = !seen.TryGetValue(name, out var last);
        seen[name] = (shared.PaceId, shared.FinishId);
        if (shared.PaceId != 0 && (first ? shared.PaceId > Own.PaceId : shared.PaceId != last.Pace) &&
            Phase is FinishPhase.None or FinishPhase.After)
        {
            if (Phase == FinishPhase.After) EndFinish(PaceIndex);
            SetPace(shared.Pace, name, share: false);
        }
        if (first || shared.FinishId == 0 || shared.FinishId == last.Finish) return;
        switch (shared.Finish)
        {
            case "build" when Phase == FinishPhase.None:
                StartFinish(shared.Build, shared.Top, shared.Pulses);
                break;
            case "again" or "off" when Phase != FinishPhase.None:
                EndFinish(beforePace);
                break;
        }
    }

    private void RunFinish(float deltaSeconds, IReadOnlyList<TogetherActor> actors, StrokeReport? stroke)
    {
        switch (Phase)
        {
            case FinishPhase.Building:
                finishSeconds += deltaSeconds;
                var start = Paces[beforePace];
                finishSpeed = start + (topPace - start) * Math.Clamp(finishSeconds / buildSeconds, 0f, 1f);
                if (finishSeconds < buildSeconds) break;
                if (stroke is not { DeepestKnown: true })
                {
                    // Without a measured stroke there's no deepest frame to stop on.
                    Phase = FinishPhase.After;
                    finishSpeed = AfterSpeed;
                    break;
                }
                Phase = FinishPhase.Holding;
                approaching = true;
                approachSeconds = 0f;
                lastRemaining = float.MaxValue;
                break;
            case FinishPhase.Holding when approaching:
                approachSeconds += deltaSeconds;
                var clock = stroke is { DeepestKnown: true } ? AnimationClock.Read(stroke.GiverAddress) : null;
                if (clock is not { } now)
                {
                    StopOnDeepest();
                    break;
                }
                var remaining = AnimationClock.Forward(now.Time, stroke!.DeepestTime, now.Duration);
                // Passed it (it wrapped round to almost a whole loop), arrived, or took too long.
                var passed = lastRemaining < 0.2f && remaining > now.Duration - 0.3f;
                if (remaining < 0.04f || passed || approachSeconds > ApproachTimeout)
                {
                    StopOnDeepest();
                    break;
                }
                lastRemaining = remaining;
                finishSpeed = Math.Clamp(remaining * 2.5f, 0.2f, topPace);
                break;
            case FinishPhase.Holding:
                holdSeconds += deltaSeconds;
                if (holdSeconds >= pulses * PulseSeconds)
                {
                    Phase = FinishPhase.After;
                    finishSpeed = AfterSpeed;
                    break;
                }
                // Each pulse: a few frames forward, the same back, then still.
                var within = holdSeconds % PulseSeconds;
                finishSpeed = within < 0.2f ? PulseSpeed : within < 0.4f ? -PulseSpeed : 0f;
                break;
            case FinishPhase.After:
                finishSpeed = AfterSpeed;
                break;
        }
    }

    private void StopOnDeepest()
    {
        approaching = false;
        holdSeconds = 0f;
        finishSpeed = 0f;
    }

    /// <summary>Eases everyone toward the host's place in the loop, as this screen shows it. A screen
    /// only ever changes speeds, so nobody restarts and nobody moves.</summary>
    private void KeepInStep(IReadOnlyList<TogetherActor> actors)
    {
        var next = new Dictionary<nint, float>();
        Step = StepState.Off;
        var host = actors.FirstOrDefault(actor => actor.IsHost && actor.Looping);
        if (!settings.KeepInStep || host is null || Phase == FinishPhase.Holding)
        {
            corrections = next;
            return;
        }
        var hostClock = AnimationClock.Read(host.Address);
        if (hostClock is not { } reference)
        {
            corrections = next;
            return;
        }
        var worst = -1f;
        foreach (var actor in actors)
        {
            if (actor.Address == host.Address || !actor.Looping) continue;
            if (AnimationClock.Read(actor.Address) is not { } clock) continue;
            var reports = actor.IsLocal || host.IsLocal;
            // Roles made together loop together; loops of different lengths never line up.
            if (MathF.Abs(clock.Duration - reference.Duration) > reference.Duration * SameLoopTolerance)
            {
                if (reports)
                {
                    Step = StepState.Cant;
                    StepWith = actor.IsLocal ? host.Name : actor.Name;
                    LoopSeconds = actor.IsLocal ? clock.Duration : reference.Duration;
                    OtherLoopSeconds = actor.IsLocal ? reference.Duration : clock.Duration;
                    worst = float.MaxValue;
                }
                continue;
            }
            var behind = AnimationClock.Ahead(clock.Time, reference.Time, reference.Duration);
            var apart = MathF.Abs(behind);
            if (apart > InStepSeconds)
                next[actor.Address] = 1f + Math.Clamp(behind / CatchUpSeconds, -MaxCorrection, MaxCorrection);
            if (!reports || apart <= worst) continue;
            worst = apart;
            Step = apart > InStepSeconds ? StepState.Catching : StepState.InStep;
            StepWith = actor.IsLocal ? host.Name : actor.Name;
            FramesApart = apart * 30f;
        }
        corrections = next;
    }

    private float HapticFor(StrokeReport? stroke)
    {
        if (Phase == FinishPhase.Holding && !approaching)
        {
            var within = holdSeconds % PulseSeconds;
            return within < 0.4f ? 1f : 0.35f;
        }
        return stroke is null ? 0f : Math.Clamp(stroke.Depth01, 0f, 1f);
    }
}
