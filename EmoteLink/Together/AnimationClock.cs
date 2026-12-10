using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace EmoteLink.Together;

/// <summary>
/// Where a character is in the animation its body is playing: the main animation's local time and
/// length, read from the Havok controls the game samples (the same ones Brio scrubs). The control that
/// weighs most wins, so a fading previous animation doesn't count. Game thread only.
/// </summary>
internal static unsafe class AnimationClock
{
    public static (float Time, float Duration)? Read(nint gameObjectAddress)
    {
        var gameObject = (GameObject*)gameObjectAddress;
        if (gameObject is null || gameObject->DrawObject is null) return null;
        var drawObject = gameObject->DrawObject;
        if (drawObject->Object.GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase) return null;
        var skeleton = ((CharacterBase*)drawObject)->Skeleton;
        if (skeleton is null || skeleton->PartialSkeletonCount == 0) return null;
        var animated = skeleton->PartialSkeletons[0].GetHavokAnimatedSkeleton(0);
        if (animated is null) return null;

        (float Time, float Duration, float Weight)? best = null;
        for (var index = 0; index < animated->AnimationControls.Length; index++)
        {
            var control = animated->AnimationControls[index].Value;
            if (control is null) continue;
            var binding = control->hkaAnimationControl.Binding.ptr;
            if (binding is null || binding->Animation.ptr is null) continue;
            var duration = binding->Animation.ptr->Duration;
            if (!(duration > 0.05f)) continue;
            var weight = control->hkaAnimationControl.Weight;
            if (best is null || weight > best.Value.Weight)
                best = (control->hkaAnimationControl.LocalTime, duration, weight);
        }
        return best is { } found ? (found.Time, found.Duration) : null;
    }

    /// <summary>How far <paramref name="to"/> is ahead of <paramref name="from"/> around a loop, between
    /// minus and plus half a loop.</summary>
    public static float Ahead(float from, float to, float duration)
    {
        var difference = (to - from) % duration;
        if (difference > duration / 2f) difference -= duration;
        if (difference < -duration / 2f) difference += duration;
        return difference;
    }

    /// <summary>How far ahead <paramref name="to"/> is, going forward only (0 up to a loop).</summary>
    public static float Forward(float from, float to, float duration)
    {
        var difference = (to - from) % duration;
        return difference < 0f ? difference + duration : difference;
    }
}
