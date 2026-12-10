using System.Numerics;
using EmoteLink.Together;

namespace EmoteLink.Ik;

/// <summary>
/// The stroke of a couple animation, measured from the animation itself: how far the tip goes past the
/// opening it was made for, frame by frame, laid out over the giver's loop so the deepest frame is known.
/// Playing together reads it for Finish and HapticSync. And on deep strokes the toes curl and lifted
/// feet point, most for whoever is receiving; animations rarely move these bones, so nothing fights.
/// </summary>
internal sealed unsafe partial class ContactIkService
{
    private const int StrokeBins = 48;
    // Most of the loop has to have been seen before its deepest frame counts.
    private const float StrokeCoverage = 0.8f;
    private const float ToeCurlDegrees = 28f;
    private const float FootPointDegrees = 16f;
    private const float GiverToeShare = 0.4f;

    private readonly Dictionary<string, StrokeState> strokes = new(StringComparer.Ordinal);
    private volatile StrokeReport? strokeReport;

    /// <summary>The stroke of the couple you're in, or null when there isn't one.</summary>
    public StrokeReport? Stroke => strokeReport;

    /// <summary>A pair's stroke over the giver's loop.</summary>
    private sealed class StrokeState
    {
        public readonly float[] Depths = new float[StrokeBins];
        public readonly bool[] Seen = new bool[StrokeBins];
        public float Duration;
        public float Depth;
        public float Depth01;
        public string Receiver = "";
        public bool Local;
        public nint GiverAddress;
    }

    /// <summary>The partner's opening this giver's penis was made for (or aimed at with bone align):
    /// the penis's base and tip and the opening, in the world.</summary>
    private (IkActor Actor, SkeletonView View, Vector3 Base, Vector3 Tip, Vector3 Opening)? TargetOf(IkActor giver,
        SkeletonView view, List<(IkActor Actor, SkeletonView View)> all, IkSettings current, bool mouths)
    {
        var aim = current.Aims.FirstOrDefault(candidate => candidate.Giver == giver.Name);
        var mapPartner = giver.Map?.Shaft?.Partner;
        ContactPart part;
        if (aim is not null) part = aim.Opening;
        else if (giver.Map?.Shaft is { } shaftMap)
            part = shaftMap.Opening switch
            {
                "mouth" => ContactPart.Mouth,
                "anus" => ContactPart.Anus,
                _ => ContactPart.Vagina
            };
        else return null;
        if (part == ContactPart.Mouth && !mouths) return null;

        var profile = profileOf(giver.Name);
        var names = ShaftChainOf(view, profile);
        var joints = names.Select(view.Model).ToList();
        if (joints.Count < 2 || Length(joints) < MinShaftLength) return null;
        var lastDirection = Vector3.Normalize(joints[^1] - joints[^2]);
        var tipExtra = profile?.Shaft?.TipBeyondLastBone is > 0 and var extra ? extra : Vector3.Distance(joints[^1], joints[^2]);
        var chain = new List<Vector3>(joints) { joints[^1] + lastDirection * tipExtra };
        var basePoint = chain[0];
        var tip = chain[^1];
        var pointing = tip - basePoint;
        var maxAngle = IkSolver.DegreesToRadians(MaxAimAngleDegrees);

        (IkActor Actor, SkeletonView View, Vector3 World, float Distance)? best = null;
        foreach (var (receiverActor, receiver) in all)
        {
            if (receiverActor.ObjectId == giver.ObjectId) continue;
            if (aim is not null ? receiverActor.Name != aim.Receiver
                : !giver.Map!.IsPartner(mapPartner!, receiverActor.Hash)) continue;
            foreach (var (found, world) in OpeningsOf(receiver, aim is not null))
            {
                if (found != part) continue;
                var point = view.ToModel(world);
                var distance = MathF.Min(Vector3.Distance(point, tip), Vector3.Distance(point, ClosestOnPolyline(chain, point)));
                if (distance > MeetEngageDistance || Angle(pointing, point - basePoint) > maxAngle) continue;
                if (best is null || distance < best.Value.Distance) best = (receiverActor, receiver, world, distance);
            }
        }
        return best is { } goal ? (goal.Actor, goal.View, view.ToWorld(basePoint), view.ToWorld(tip), goal.World) : null;
    }

    /// <summary>Measures every looping giver's stroke this frame, from the untouched animation.</summary>
    private void MeasureStrokes(List<(IkActor Actor, SkeletonView View)> views, IkSettings current)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        StrokeReport? report = null;
        foreach (var (giver, view) in views)
        {
            if (!giver.Looping || TargetOf(giver, view, views, current, mouths: true) is not { } target) continue;
            if (AnimationClock.Read(giver.Address) is not { } clock) continue;
            var key = giver.Name + "|" + target.Actor.Name;
            seen.Add(key);
            if (!strokes.TryGetValue(key, out var state) || MathF.Abs(state.Duration - clock.Duration) > clock.Duration * 0.02f)
                strokes[key] = state = new StrokeState { Duration = clock.Duration };
            var across = target.Opening - target.Base;
            if (across.LengthSquared() < 1e-8f) continue;
            var direction = Vector3.Normalize(across);
            var depth = Vector3.Dot(target.Tip - target.Base, direction) - across.Length();
            var bin = Math.Clamp((int)(clock.Time / clock.Duration * StrokeBins), 0, StrokeBins - 1);
            state.Depths[bin] = state.Seen[bin] ? state.Depths[bin] * 0.7f + depth * 0.3f : depth;
            state.Seen[bin] = true;
            state.Depth = depth;
            state.Receiver = target.Actor.Name;
            state.Local = giver.IsLocal || target.Actor.IsLocal;
            state.GiverAddress = giver.Address;

            var count = 0;
            float low = float.MaxValue, high = float.MinValue;
            var deepestBin = 0;
            for (var i = 0; i < StrokeBins; i++)
            {
                if (!state.Seen[i]) continue;
                count++;
                low = MathF.Min(low, state.Depths[i]);
                if (state.Depths[i] > high)
                {
                    high = state.Depths[i];
                    deepestBin = i;
                }
            }
            state.Depth01 = high - low > 0.005f ? Math.Clamp((depth - low) / (high - low), 0f, 1f) : 0f;
            if (!state.Local && report is not null) continue;
            report = new StrokeReport(giver.Address, giver.Name, target.Actor.Name, depth, state.Depth01, high,
                clock.Duration, (deepestBin + 0.5f) / StrokeBins * clock.Duration,
                count >= StrokeBins * StrokeCoverage && high - low > 0.005f);
        }
        foreach (var key in strokes.Keys.Where(key => !seen.Contains(key)).ToList()) strokes.Remove(key);
        strokeReport = report;
    }

    /// <summary>Curls the toes, and points a foot that isn't on the floor, as strokes go deep.</summary>
    private void CurlToes(List<(IkActor Actor, SkeletonView View)> views, float deltaSeconds)
    {
        var amounts = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var (key, state) in strokes)
        {
            var deep = Math.Clamp((state.Depth01 - 0.55f) / 0.45f, 0f, 1f);
            deep = IkSolver.Ease(deep);
            var giver = key[..key.IndexOf('|')];
            amounts[state.Receiver] = MathF.Max(amounts.GetValueOrDefault(state.Receiver), deep);
            amounts[giver] = MathF.Max(amounts.GetValueOrDefault(giver), deep * GiverToeShare);
        }
        foreach (var (actor, view) in views)
        {
            var weight = Ease("toes|" + actor.Name, amounts.GetValueOrDefault(actor.Name), deltaSeconds, 0.12f);
            if (weight <= 0.001f) continue;
            foreach (var side in new[] { "l", "r" })
            {
                if (LegOf(view, side) is not { ToeAt: { } toe } leg) continue;
                var forward = toe - leg.AnkleAt;
                var lateral = Vector3.Cross(Vector3.UnitY, forward);
                if (lateral.LengthSquared() < 1e-8f) continue;
                lateral = Vector3.Normalize(lateral);
                // A foot standing on the floor would push its toes into it.
                var lifted = leg.AnkleAt.Y > 0.15f && toe.Y > 0.06f;
                if (!lifted) continue;
                view.Rotate(leg.Ankle, Quaternion.CreateFromAxisAngle(lateral, IkSolver.DegreesToRadians(FootPointDegrees * weight)));
                view.Rotate(leg.Toe, Quaternion.CreateFromAxisAngle(lateral, IkSolver.DegreesToRadians(ToeCurlDegrees * weight)));
            }
        }
    }
}
