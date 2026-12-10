using System.Numerics;

namespace EmoteLink.Ik;

/// <summary>Who closes the height gap when two bodies meet.</summary>
public enum MeetMover
{
    /// <summary>Whoever has room: split by how far each can still go.</summary>
    Auto,
    /// <summary>You move first; your partner only takes what you can't.</summary>
    Me,
    /// <summary>Your partner moves first.</summary>
    Partner,
    /// <summary>Half each.</summary>
    Shared
}

/// <summary>The experimental fitting switched on in settings: lengths from the body playing a role,
/// and meeting a partner by bending knees and rising on toes, within these limits.</summary>
internal sealed record FitSettings(bool Roles, bool Meet, float ToeCm, float KneeCm, MeetMover Mover, bool Lean)
{
    public static readonly FitSettings Off = new(false, false, 6f, 18f, MeetMover.Auto, true);
    public bool Any => Roles || Meet;
}

/// <summary>
/// Fitting a couple animation to the two bodies playing it, before anything else bends. A role keeps
/// the bone lengths of the body it was made on, so it can give this body its own lengths back. And
/// when a penis and the opening it was made for sit at different heights (bodies of different sizes),
/// the pair closes the gap the way people do: knees bend, or heels lift onto the toes, with feet
/// planted. The pelvis moves and the legs turn at their joints; nothing stretches. Penis aim then
/// takes whatever is left.
/// </summary>
internal sealed unsafe partial class ContactIkService
{
    // A penis this close to the opening it was made for (model units) starts meeting. Wider than the
    // aim, since the height gap is what keeps it from getting closer.
    private const float MeetEngageDistance = 0.3f;
    // The gap is averaged over strokes, and each body eases to its height.
    private const float MeetGapSeconds = 0.6f;
    private const float MeetEaseSeconds = 0.35f;
    private const float MeetMaxReach = 0.985f;
    // How far the upper body leans forward for each centimetre of crouch, to stay over the feet.
    private const float LeanDegreesPerCm = 0.4f;

    /// <summary>The bones whose lengths a role fit replaces, parents before children. Read through a
    /// nested class so it exists before <c>Wanted</c> (in the other file) is built from it.</summary>
    private static string[] FitBones => FitBoneList.Names;

    private static class FitBoneList
    {
        public static readonly string[] Names =
    [
        "j_asi_a_l", "j_asi_b_l", "j_asi_c_l", "j_asi_d_l", "j_asi_e_l",
        "j_asi_a_r", "j_asi_b_r", "j_asi_c_r", "j_asi_d_r", "j_asi_e_r",
        "j_sebo_a", "j_sebo_b", "j_sebo_c",
        "j_sako_l", "j_ude_a_l", "j_ude_b_l", "j_te_l",
        "j_sako_r", "j_ude_a_r", "j_ude_b_r", "j_te_r",
        "j_kubi", "j_kao",
    ];
    }

    private readonly Dictionary<string, float> meetGaps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> heights = new(StringComparer.Ordinal);

    /// <summary>One leg as the animation left it: hip, knee, ankle and ball of the foot.</summary>
    private sealed record Leg(string Hip, string Knee, string Ankle, string Toe,
        Vector3 HipAt, Vector3 KneeAt, Vector3 AnkleAt, Vector3? ToeAt, float Upper, float Lower);

    /// <summary>Gives each looping body its own bone lengths. True when any bone changed.</summary>
    private static bool FitRoles(List<(IkActor Actor, SkeletonView View)> views)
    {
        var moved = false;
        foreach (var (actor, view) in views)
            if (actor.Looping && view.FitLengths(FitBones) > 0)
                moved = true;
        return moved;
    }

    /// <summary>Raises or lowers the pair so they meet, easing each body to its height and back when
    /// it stops. True when bones moved.</summary>
    private bool Meet(List<(IkActor Actor, SkeletonView View)> views, IkSettings current, FitSettings fit, float deltaSeconds)
    {
        var targets = new Dictionary<string, float>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (fit.Meet)
            foreach (var (giver, view) in views)
            {
                if (!giver.Looping || targets.ContainsKey(giver.Name)) continue;
                if (FindMeet(giver, view, views, current) is not { } found || targets.ContainsKey(found.Actor.Name)) continue;
                var key = giver.Name + "|" + found.Actor.Name;
                seen.Add(key);
                var gap = meetGaps.TryGetValue(key, out var last)
                    ? last + (found.Gap - last) * (1f - MathF.Exp(-deltaSeconds / MeetGapSeconds))
                    : found.Gap;
                meetGaps[key] = gap;
                var (giverMove, receiverMove) = Share(gap, giver, view, found.Actor, found.View, fit);
                targets[giver.Name] = giverMove;
                targets[found.Actor.Name] = receiverMove;
            }
        foreach (var key in meetGaps.Keys.Where(key => !seen.Contains(key)).ToList()) meetGaps.Remove(key);

        var moved = false;
        var follow = 1f - MathF.Exp(-deltaSeconds / MeetEaseSeconds);
        foreach (var (actor, view) in views)
        {
            var target = targets.GetValueOrDefault(actor.Name);
            var height = heights.GetValueOrDefault(actor.Name);
            height += (target - height) * follow;
            if (target == 0f && MathF.Abs(height) < 0.001f)
            {
                heights.Remove(actor.Name);
                continue;
            }
            heights[actor.Name] = height;
            if (Raise(view, height, fit)) moved = true;
        }
        foreach (var name in heights.Keys.Where(name => views.All(entry => entry.Actor.Name != name)).ToList())
            heights.Remove(name);
        return moved;
    }

    /// <summary>The partner whose opening this giver's penis was made for, and how far above the penis's
    /// line that opening sits (world yalms; negative when below). Mouths are left to the aim.</summary>
    private (IkActor Actor, SkeletonView View, float Gap)? FindMeet(IkActor giver, SkeletonView view,
        List<(IkActor Actor, SkeletonView View)> all, IkSettings current)
    {
        if (TargetOf(giver, view, all, current, mouths: false) is not { } target) return null;
        var along = target.Tip - target.Base;
        if (along.LengthSquared() < 1e-8f) return null;
        along = Vector3.Normalize(along);
        var onLine = target.Base + along * Vector3.Dot(target.Opening - target.Base, along);
        return (target.Actor, target.View, target.Opening.Y - onLine.Y);
    }

    /// <summary>How much of the gap each body takes (world yalms, up positive), by Who moves and by
    /// how far each one can still go.</summary>
    private static (float Giver, float Receiver) Share(float gap, IkActor giver, SkeletonView giverView,
        IkActor receiver, SkeletonView receiverView, FitSettings fit)
    {
        if (MathF.Abs(gap) < 0.005f) return (0f, 0f);
        var up = gap > 0f;
        var giverRoom = Room(giverView, up, fit);
        var receiverRoom = Room(receiverView, !up, fit);
        if (giverRoom + receiverRoom <= 0f) return (0f, 0f);
        var share = fit.Mover switch
        {
            MeetMover.Me when giver.IsLocal => 1f,
            MeetMover.Me when receiver.IsLocal => 0f,
            MeetMover.Partner when giver.IsLocal => 0f,
            MeetMover.Partner when receiver.IsLocal => 1f,
            MeetMover.Shared => 0.5f,
            _ => giverRoom / (giverRoom + receiverRoom)
        };
        var need = MathF.Abs(gap);
        var giverPart = MathF.Min(need * share, giverRoom);
        var receiverPart = MathF.Min(need - giverPart, receiverRoom);
        // What one couldn't take goes back to the other, within their room.
        giverPart = MathF.Min(need - receiverPart, giverRoom);
        var sign = up ? 1f : -1f;
        return (sign * giverPart, -sign * receiverPart);
    }

    /// <summary>How far a standing body can go (world yalms): down by bending its knees, or up by
    /// straightening them and then rising on its toes. Nothing for a body kneeling, sitting or lying.</summary>
    private static float Room(SkeletonView view, bool up, FitSettings fit)
    {
        if (StandingLegs(view) is not { } legs) return 0f;
        if (!up) return fit.KneeCm / 100f;
        var straighten = MathF.Min(StraightenRoom(legs.Left), StraightenRoom(legs.Right)) * view.Scale;
        var toes = legs.Left.ToeAt is not null && legs.Right.ToeAt is not null ? fit.ToeCm / 100f : 0f;
        return straighten + toes;
    }

    /// <summary>Moves the pelvis up (positive) or down by <paramref name="height"/> world yalms and turns
    /// the legs so the feet stay planted: knees bend to go down; to go up they straighten, then the heels
    /// lift with the balls of the feet on the floor.</summary>
    private static bool Raise(SkeletonView view, float height, FitSettings fit)
    {
        if (MathF.Abs(height) < 1e-4f || StandingLegs(view) is not { } legs) return false;
        var lift = height / view.Scale;
        var up = Vector3.UnitY * lift;
        view.MoveBy("j_kosi", up);
        var toeLimit = fit.ToeCm / 100f / view.Scale;
        foreach (var leg in new[] { legs.Left, legs.Right })
        {
            var target = leg.AnkleAt;
            var footTurn = Quaternion.Identity;
            if (lift > 0f && leg.ToeAt is { } toe)
            {
                var heel = MathF.Min(MathF.Max(0f, lift - StraightenRoom(leg)), toeLimit);
                if (heel > 1e-4f) (target, footTurn) = HeelLift(leg.AnkleAt, toe, heel);
            }
            // Knees fold the way they already bend, or forward from a straight leg.
            var bend = leg.KneeAt - (leg.HipAt + leg.AnkleAt) / 2f;
            bend = bend.LengthSquared() > 1e-6f ? Vector3.Normalize(bend) : Vector3.UnitZ;
            var knee = leg.KneeAt + up;
            if (IkSolver.TwoBone(leg.HipAt + up, knee, leg.AnkleAt + up, target, knee + bend * 0.5f,
                    MeetMaxReach, 15f) is not { } turns) continue;
            view.Rotate(leg.Hip, turns.Root);
            view.Rotate(leg.Knee, turns.Middle);
            // The foot keeps the turn it had, so it stays planted, or tips forward onto its toes, which
            // stay flat on the floor.
            view.Rotate(leg.Ankle, footTurn * Quaternion.Inverse(turns.Middle * turns.Root));
            if (leg.ToeAt is not null && footTurn != Quaternion.Identity)
                view.Rotate(leg.Toe, Quaternion.Inverse(footTurn));
        }
        if (fit.Lean && height < 0f)
            view.Rotate("j_sebo_a", Quaternion.CreateFromAxisAngle(Vector3.UnitX,
                IkSolver.DegreesToRadians(LeanDegreesPerCm * -height * 100f)));
        return true;
    }

    /// <summary>Where the ankle goes when the heel lifts by <paramref name="heel"/> about the ball of the
    /// foot, and the foot's turn.</summary>
    private static (Vector3 Ankle, Quaternion Turn) HeelLift(Vector3 ankle, Vector3 toe, float heel)
    {
        var back = ankle - toe;
        var axis = Vector3.Cross(Vector3.UnitY, toe - ankle);
        if (axis.LengthSquared() < 1e-8f) return (ankle, Quaternion.Identity);
        axis = Vector3.Normalize(axis);
        float low = 0f, high = IkSolver.DegreesToRadians(70f);
        for (var i = 0; i < 20; i++)
        {
            var middle = (low + high) / 2f;
            var raised = toe + Vector3.Transform(back, Quaternion.CreateFromAxisAngle(axis, middle));
            if (raised.Y - ankle.Y < heel) low = middle;
            else high = middle;
        }
        var turn = Quaternion.CreateFromAxisAngle(axis, low);
        return (toe + Vector3.Transform(back, turn), turn);
    }

    /// <summary>Both legs, when the body stands on them: feet on the floor and the hips well above them.</summary>
    private static (Leg Left, Leg Right)? StandingLegs(SkeletonView view)
    {
        if (LegOf(view, "l") is not { } left || LegOf(view, "r") is not { } right) return null;
        foreach (var leg in new[] { left, right })
        {
            if (leg.AnkleAt.Y > 0.3f) return null;
            if (leg.HipAt.Y - leg.AnkleAt.Y < 0.55f * (leg.Upper + leg.Lower)) return null;
        }
        return (left, right);
    }

    private static Leg? LegOf(SkeletonView view, string side)
    {
        string hip = $"j_asi_a_{side}", knee = $"j_asi_c_{side}", ankle = $"j_asi_d_{side}", toe = $"j_asi_e_{side}";
        if (!view.TryModel(hip, out var hipAt) || !view.TryModel(knee, out var kneeAt) || !view.TryModel(ankle, out var ankleAt))
            return null;
        Vector3? toeAt = view.TryModel(toe, out var found) ? found : null;
        var upper = Vector3.Distance(hipAt, kneeAt);
        var lower = Vector3.Distance(kneeAt, ankleAt);
        return upper < 0.05f || lower < 0.05f ? null : new Leg(hip, knee, ankle, toe, hipAt, kneeAt, ankleAt, toeAt, upper, lower);
    }

    /// <summary>How far (model units) a leg can straighten upward before it locks.</summary>
    private static float StraightenRoom(Leg leg)
    {
        var offset = leg.HipAt - leg.AnkleAt;
        var reach = MeetMaxReach * (leg.Upper + leg.Lower);
        var flat = offset.X * offset.X + offset.Z * offset.Z;
        if (flat >= reach * reach) return 0f;
        return MathF.Max(0f, MathF.Sqrt(reach * reach - flat) - offset.Y);
    }
}
