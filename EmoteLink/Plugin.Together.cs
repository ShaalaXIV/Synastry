using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Ipc;
using EmoteLink.Together;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace EmoteLink;

/// <summary>
/// Playing together: keeping the room in step, one shared pace with Finish, toes that curl on deep
/// strokes, and the stroke sent to HapticSync. The work is in <see cref="TogetherService"/>; this wires
/// it to the room, the bone bender and the speed hook.
/// </summary>
public sealed partial class Plugin
{
    // Other plugins (HapticSync) can listen to the stroke: a level from 0 to 1, the pace, and where
    // Finish is ("play", "build", "hold", "after", or "stop" once nothing plays). About 30 a second.
    private const string StrokeIpc = "Synastry.Stroke.V1";

    private readonly TogetherService together = new();
    private ICallGateProvider<float, float, string, object?>? strokeProvider;
    private HashSet<nint> togetherApplied = [];
    private long lastTogetherTick;
    private long nextStrokeSend;
    private bool strokeSending;

    internal TogetherService Together => together;
    public string LocalName => Objects.LocalPlayer?.Name.TextValue ?? "";
    internal TogetherSettings TogetherOptions => new(configuration.TogetherKeepInStep, configuration.TogetherSharePace,
        configuration.TogetherToes, configuration.TogetherHaptics, configuration.FinishBuildSeconds,
        configuration.FinishTopPace, configuration.FinishPulses);

    public void SetTogetherOptions(bool keepInStep, bool sharePace, bool toes, bool haptics, float build, float top,
        int pulses, bool save = true)
    {
        configuration.TogetherKeepInStep = keepInStep;
        configuration.TogetherSharePace = sharePace;
        configuration.TogetherToes = toes;
        configuration.TogetherHaptics = haptics;
        configuration.FinishBuildSeconds = Math.Clamp(build, 5f, 45f);
        configuration.FinishTopPace = Math.Clamp(top, 1.1f, 2f);
        configuration.FinishPulses = Math.Clamp(pulses, 0, 12);
        if (save) configuration.Save(PluginInterface);
    }

    public void SaveTogetherOptions() => configuration.Save(PluginInterface);

    /// <summary>Whether HapticSync is installed and loaded.</summary>
    public bool HapticSyncLoaded =>
        PluginInterface.InstalledPlugins.Any(plugin => plugin.InternalName == "HapticSync" && plugin.IsLoaded);

    private void InitializeTogether()
    {
        together.OwnChanged += () => ShareOwnProfile(true);
        try
        {
            strokeProvider = PluginInterface.GetIpcProvider<float, float, string, object?>(StrokeIpc);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "The stroke couldn't be offered to other plugins.");
        }
    }

    /// <summary>Each frame, after the speeds: runs playing together for you and the room near you.</summary>
    private unsafe void UpdateTogether()
    {
        var now = Environment.TickCount64;
        var deltaSeconds = lastTogetherTick == 0 ? 0f : Math.Clamp((now - lastTogetherTick) / 1000f, 0f, 0.1f);
        lastTogetherTick = now;
        var options = TogetherOptions;
        if (!sync.IsInRoom)
        {
            if (together.Active || together.Phase != FinishPhase.None || together.PaceIndex != 2) together.Reset();
            ApplyTogetherSpeeds();
            SendStroke(options);
            return;
        }

        var actors = new List<TogetherActor>();
        if (options.Any && Objects.LocalPlayer is { } local && IsSynastryAnimationPlaying())
        {
            var room = sync.Room;
            bool IsHost(string name) => room?.Members.Any(member => member.IsLeader &&
                member.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)) == true;
            actors.Add(new TogetherActor(local.Address, local.Name.TextValue, true, IsHost(local.Name.TextValue), IsLooping(local.Address)));
            foreach (var player in Objects.OfType<IPlayerCharacter>())
            {
                if (player.Address == local.Address || System.Numerics.Vector3.Distance(player.Position, local.Position) > 3f) continue;
                var name = player.Name.TextValue;
                if (!IsRoomMemberNamed(name)) continue;
                actors.Add(new TogetherActor(player.Address, name, false, IsHost(name), IsLooping(player.Address)));
            }
        }
        together.Update(deltaSeconds, options, actors, contactIk?.Stroke);
        ApplyTogetherSpeeds();
        SendStroke(options);

        static bool IsLooping(nint address)
        {
            var character = (Character*)address;
            return character is not null && character->Mode is CharacterModes.EmoteLoop or CharacterModes.InPositionLoop;
        }
    }

    /// <summary>Holds everyone playing together at their speed right away, every frame, and lets go of
    /// whoever no longer is.</summary>
    private unsafe void ApplyTogetherSpeeds()
    {
        var affected = together.Affected.ToHashSet();
        foreach (var address in affected.Concat(togetherApplied).Distinct().ToList())
        {
            var character = (Character*)address;
            if (character is null || character->Mode is not (CharacterModes.EmoteLoop or CharacterModes.InPositionLoop)) continue;
            var own = OwnSpeedFor(address);
            var speed = affected.Contains(address) ? together.SpeedFor(address, own) ?? own ?? 1f : own ?? 1f;
            ApplyAnimationSpeed(address, speed);
        }
        togetherApplied = affected;
    }

    /// <summary>Tells HapticSync (or any listener) the stroke, while it's switched on.</summary>
    private void SendStroke(TogetherSettings options)
    {
        if (strokeProvider is null) return;
        var playing = options.Haptics && together.Active;
        if (!playing)
        {
            if (!strokeSending) return;
            strokeSending = false;
            TrySendStroke(0f, 1f, "stop");
            return;
        }
        var now = Environment.TickCount64;
        if (now < nextStrokeSend) return;
        nextStrokeSend = now + 33;
        strokeSending = true;
        var phase = together.Phase switch
        {
            FinishPhase.Building => "build",
            FinishPhase.Holding => "hold",
            FinishPhase.After => "after",
            _ => "play"
        };
        TrySendStroke(together.HapticLevel, together.CurrentPace, phase);
    }

    private void TrySendStroke(float level, float pace, string phase)
    {
        try
        {
            strokeProvider?.SendMessage(level, pace, phase);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Sending the stroke failed.");
        }
    }

    private void DisposeTogether()
    {
        TrySendStroke(0f, 1f, "stop");
        strokeProvider = null;
    }
}
