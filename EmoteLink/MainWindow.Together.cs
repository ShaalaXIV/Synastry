using System.Numerics;
using Dalamud.Bindings.ImGui;
using EmoteLink.Together;


namespace EmoteLink;

/// <summary>The Together part of the room column: whether you're in step, the shared pace, Finish, and
/// the switches for HapticSync and curling toes.</summary>
public sealed partial class MainWindow
{
    private void DrawTogether(float width)
    {
        var options = plugin.TogetherOptions;
        if (!options.Any) return;
        var together = plugin.Together;
        var s = Theme.Scale;
        var draw = ImGui.GetWindowDrawList();
        ImGui.Dummy(new Vector2(0, 6f * s));
        Theme.Label("Together");

        if (options.KeepInStep)
        {
            var (dot, head, apart, detail) = together.Step switch
            {
                StepState.InStep => (Theme.Everyone, $"In step with {together.StepWith}",
                    Frames(together.FramesApart), "Both screens follow the host's loop all session, so nobody restarts."),
                StepState.Catching => (Theme.Some, "Catching up", Frames(together.FramesApart),
                    "Easing back over 2 seconds, without restarting."),
                StepState.Cant => (Theme.Faint, "Can't keep in step",
                    $"{together.LoopSeconds:0.0} s vs {together.OtherLoopSeconds:0.0} s",
                    "Your loops aren't the same length, so these roles weren't made together. Emote sync restarts " +
                    "you both instead."),
                _ => (Theme.Faint, "Not playing together yet", "",
                    "Once you and the host play a couple animation, everyone keeps to the host's loop.")
            };
            var start = ImGui.GetCursorScreenPos();
            var line = ImGui.GetTextLineHeight();
            Theme.Dot(draw, new Vector2(start.X + 4f * s, start.Y + line / 2f), dot, true);
            draw.AddText(new Vector2(start.X + 16f * s, start.Y), ImGui.GetColorU32(Theme.Bone), head);
            if (apart.Length > 0)
                draw.AddText(new Vector2(start.X + width - ImGui.CalcTextSize(apart).X, start.Y), ImGui.GetColorU32(Theme.Faint), apart);
            ImGui.Dummy(new Vector2(width, line));
            Theme.Wrapped(detail, Theme.Faint);
        }

        if (options.SharePace) DrawPace(together, options, width);
        if (options.Haptics)
        {
            ImGui.Dummy(new Vector2(0, 4f * s));
            var loaded = plugin.HapticSyncLoaded;
            var start = ImGui.GetCursorScreenPos();
            var line = ImGui.GetTextLineHeight();
            Theme.Dot(draw, new Vector2(start.X + 4f * s, start.Y + line / 2f), loaded ? Theme.Everyone : Theme.Faint, true);
            draw.AddText(new Vector2(start.X + 16f * s, start.Y), ImGui.GetColorU32(Theme.Soft),
                loaded ? "Sending the stroke to HapticSync" : "HapticSync isn't running");
            ImGui.Dummy(new Vector2(width, line));
            Theme.Wrapped("Depth, pace and the finish, taken from this animation. Nothing leaves your computer.", Theme.Faint);
        }
        if (options.Toes)
        {
            ImGui.Dummy(new Vector2(0, 4f * s));
            Theme.Wrapped("Toes curl and feet point on deep strokes. Most for whoever is receiving.", Theme.Faint);
        }
    }

    private void DrawPace(TogetherService together, TogetherSettings options, float width)
    {
        var s = Theme.Scale;
        ImGui.Dummy(new Vector2(0, 6f * s));
        Theme.Label("Pace");
        var phase = together.Phase;
        var canPace = phase is FinishPhase.None or FinishPhase.After;
        var button = 74f * s;
        var height = 30f * s;

        if (!canPace && phase != FinishPhase.Building) ImGui.BeginDisabled();
        if (Theme.Outline("Slower", button, height)) together.Slower();
        if (!canPace && phase != FinishPhase.Building) ImGui.EndDisabled();
        ImGui.SameLine(0, 6f * s);

        var middle = width - button * 2f - 12f * s;
        var start = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(middle, height));
        var draw = ImGui.GetWindowDrawList();
        var value = phase switch
        {
            FinishPhase.Holding => "Held",
            FinishPhase.None => PaceText(TogetherService.Paces[together.PaceIndex]),
            _ => PaceText(together.CurrentPace)
        };
        var lit = phase switch
        {
            FinishPhase.Holding => -1,
            FinishPhase.After => 0,
            FinishPhase.Building => NearestPace(together.CurrentPace),
            _ => together.PaceIndex
        };
        var textSize = ImGui.CalcTextSize(value);
        var dots = TogetherService.Paces.Length;
        var dotsWidth = dots * 9f * s;
        var left = start.X + (middle - textSize.X - 10f * s - dotsWidth) / 2f;
        draw.AddText(new Vector2(left, start.Y + (height - textSize.Y) / 2f), ImGui.GetColorU32(Theme.Bone), value);
        for (var i = 0; i < dots; i++)
            draw.AddCircleFilled(new Vector2(left + textSize.X + 10f * s + i * 9f * s + 3f * s, start.Y + height / 2f), 3f * s,
                ImGui.GetColorU32(i <= lit ? Theme.Bone : Theme.HairlineStrong));

        ImGui.SameLine(0, 6f * s);
        if (!canPace) ImGui.BeginDisabled();
        if (Theme.Outline("Faster", button, height)) together.Faster();
        if (!canPace) ImGui.EndDisabled();

        var partner = together.StepWith.Length > 0 ? together.StepWith : "your room";
        var ago = (Environment.TickCount64 - together.PaceAt) / 1000;
        Theme.Wrapped(phase switch
        {
            FinishPhase.Building => $"Rising evenly to {PaceText(options.TopPace)}. Slower calls the finish off.",
            FinishPhase.Holding when together.Approaching => "Slowing into the deepest frame.",
            FinishPhase.Holding => "Stopped on the deepest frame while the pulses play.",
            FinishPhase.After => "Slow until one of you presses Again.",
            _ => together.PaceBy.Length == 0 ? $"Shared with {partner}."
                : together.PaceBy == "You" ? $"Shared with {partner}. You set it {Ago(ago)}."
                : $"Shared with {partner}. {together.PaceBy} set it {Ago(ago)}."
        }, Theme.Faint);

        ImGui.Dummy(new Vector2(0, 6f * s));
        Theme.Label("Finish");
        var stroke = together.Stroke;
        switch (phase)
        {
            case FinishPhase.None:
                if (Theme.Primary("Finish", width, 32f * s)) together.PressFinish();
                Theme.Wrapped($"Either of you can press it. Builds up for {options.BuildSeconds:0} seconds, then holds " +
                              "at the animation's deepest frame." +
                              (stroke is { DeepestKnown: true } ? "" : " Synastry is still measuring the stroke."), Theme.Faint);
                break;
            case FinishPhase.Building:
                Theme.Number($"Building up, {together.BuildSecondsLeft:0} s left", Theme.Rose);
                Theme.Wrapped("Both screens build up together.", Theme.Faint);
                break;
            case FinishPhase.Holding:
                Theme.Number("Holding deep", Theme.Rose);
                if (!together.Approaching && together.PulseCount > 0)
                {
                    ImGui.SameLine(0, 8f * s);
                    Theme.Label($"pulse {together.Pulse} of {together.PulseCount}");
                }
                var whose = stroke is null ? "The tip" : stroke.Giver == plugin.LocalName ? "Your tip" : $"{stroke.Giver}'s tip";
                Theme.Wrapped((stroke is null ? "" : $"{whose} stays {stroke.Deepest * 100f:0.0} cm in, as the animation made it. ") +
                              "Each pulse nudges a few frames back and forth.", Theme.Faint);
                break;
            case FinishPhase.After:
                if (Theme.Primary("Again", width, 32f * s)) together.PressAgain();
                Theme.Wrapped("Again goes back to the pace you had before the finish.", Theme.Faint);
                break;
        }
    }

    private static string Frames(float frames)
    {
        var count = Math.Max(0, (int)MathF.Round(frames));
        return count == 1 ? "1 frame apart" : $"{count} frames apart";
    }

    // 0.7x, 0.85x, 1.0x, 1.15x, 1.3x, 1.5x, as the mockup writes them.
    private static string PaceText(float pace)
    {
        var text = pace.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        if (text.EndsWith('0')) text = text[..^1];
        return text + "x";
    }

    private static int NearestPace(float pace)
    {
        var best = 0;
        for (var i = 1; i < TogetherService.Paces.Length; i++)
            if (MathF.Abs(TogetherService.Paces[i] - pace) < MathF.Abs(TogetherService.Paces[best] - pace)) best = i;
        return best;
    }

    private static string Ago(long seconds) => seconds < 3 ? "just now" : $"{seconds} seconds ago";
}
