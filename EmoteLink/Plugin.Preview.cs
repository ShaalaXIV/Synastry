using EmoteLink.Library;
using EmoteLink.Preview;

namespace EmoteLink;

/// <summary>Hover preview: what a hovered row plays on the snapshot of you, and how.</summary>
public sealed unsafe partial class Plugin
{
    /// <summary>The emote's own timeline slot for each stance, as the Emote sheet lists them.</summary>
    private static readonly Dictionary<PoseKind, int> StanceSlots = new()
    {
        [PoseKind.GroundSit] = 2,
        [PoseKind.Sit] = 3,
        [PoseKind.Doze] = 5,
    };

    private HoverPreviewService hoverPreview = null!;
    private readonly Dictionary<string, ushort> previewTimelines = new(StringComparer.OrdinalIgnoreCase);

    internal HoverPreviewService HoverPreview => hoverPreview;
    internal bool HoverPreviewEnabled => configuration.HoverPreview && penumbra.IsAvailable;
    internal bool HoverPreviewSetting => configuration.HoverPreview;

    internal void SetHoverPreview(bool enabled)
    {
        configuration.HoverPreview = enabled;
        configuration.Save(PluginInterface);
    }

    private void InitializeHoverPreview()
    {
        hoverPreview = new HoverPreviewService(PluginInterface, penumbra, Objects, ClientState, Conditions, SigScanner, Log,
            PlanPreview, () => poses.CurrentKind());
        windows.AddWindow(new HoverPreviewWindow(hoverPreview));
    }

    /// <summary>Synastry may unload off the main thread; the game's preview view must only be touched on it.</summary>
    private void DisposeHoverPreview()
    {
        try
        {
            if (Framework.RunOnFrameworkThread(hoverPreview.Dispose).Wait(TimeSpan.FromSeconds(1))) return;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Hover preview could not be closed on the main thread.");
        }
        hoverPreview.Abandon();
    }

    private void TickHoverPreview()
    {
        try
        {
            hoverPreview.Tick(configuration.HoverPreview, mainWindow.IsOpen);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Hover preview failed; it is off until Synastry reloads.");
            configuration.HoverPreview = false;
            hoverPreview.Dispose();
        }
    }

    /// <summary>The mod's options as they would be if this row played: the saved selections, with
    /// what would play instead of it switched off. Nothing is saved.</summary>
    internal IReadOnlyDictionary<string, List<string>> PreviewSelections(LibraryRow row)
    {
        var directory = row.Mod.Directory;
        EnsureDefaultOptionSelections(directory);
        var saved = configuration.ModOptionSelections.GetValueOrDefault(directory);
        var selections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (saved is not null)
            foreach (var (group, options) in saved) selections[group] = [.. options];
        if (row.Group.IsImplicit) return selections;
        foreach (var (group, options) in ExclusivePlay.SelectionChanges(row.Mod.Groups, row.Group, row.Option,
                     group => saved?.GetValueOrDefault(group) ?? []))
            selections[group] = options;
        return selections;
    }

    /// <summary>A mod without option cards, as it would play: its saved selections. Nothing is saved.</summary>
    internal IReadOnlyDictionary<string, List<string>> PreviewSelections(string directory)
    {
        EnsureDefaultOptionSelections(directory);
        var saved = configuration.ModOptionSelections.GetValueOrDefault(directory);
        var selections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (saved is not null)
            foreach (var (group, options) in saved) selections[group] = [.. options];
        return selections;
    }

    /// <summary>How the hovered role plays on the snapshot. Framework thread; the mod's files are read later.</summary>
    private PreviewPlan PlanPreview(PreviewRequest request, PoseKind? stance)
    {
        var role = request.Role;
        if (TryParsePoseTrigger(role.Trigger, out var pose)) return PlanPosePreview(pose);

        if (!role.Trigger.StartsWith("emote:", StringComparison.Ordinal) ||
            !uint.TryParse(role.Trigger["emote:".Length..], out var emoteId) ||
            !emotePlaybackById.TryGetValue(emoteId, out var info) ||
            !TryCreatePlayback(info, out var playback))
            return Problem("This animation has no game animation the preview can play.");

        const string seatedNote = "A sitting stance plays the sitting version, if the mod has one.";
        var seatedSlot = stance is { } kind && StanceSlots.TryGetValue(kind, out var slot) ? slot : -1;
        var seated = info.Timelines.FirstOrDefault(timeline => timeline.Slot == seatedSlot && timeline.RowId <= ushort.MaxValue);
        var hasSeated = info.Timelines.Any(timeline => StanceSlots.ContainsValue(timeline.Slot));
        if (request.Couple)
            return new PreviewPlan(playback, [], "Standing, as it was made",
                "Shows this role on you, alone. Fit to partner applies once you play it together.", null);
        if (seated is not null)
            return new PreviewPlan(
                new EmotePlayback(emoteId, (ushort)seated.RowId, 0, playback.IsLoop || seated.IsPersistentLoop),
                [], $"{StanceName(stance)}, your stance", seatedNote, null);
        return new PreviewPlan(playback, [],
            seatedSlot < 0 ? "Standing, your stance" : "Standing, as it was made",
            hasSeated ? seatedNote : "", null);
    }

    private PreviewPlan PlanPosePreview(PoseTarget pose)
    {
        var prefix = pose.Kind switch
        {
            PoseKind.GroundSit => "j_pose",
            PoseKind.Sit => "s_pose",
            PoseKind.Doze => "l_pose",
            _ => "pose"
        };
        var loop = PreviewTimeline($"emote/{prefix}{pose.Index:D2}_loop");
        if (loop == 0) return Problem($"Couldn't find the game animation for {MainWindow.PoseDisplayName(pose)}.");
        var start = PreviewTimeline($"emote/{prefix}{pose.Index:D2}_start");
        var note = pose.Kind switch
        {
            PoseKind.Sit => "A sit pose shows seated even while you stand. There is no chair in the preview.",
            PoseKind.Doze => "A doze pose shows lying down even while you stand. There is no bed in the preview.",
            _ => ""
        };
        return new PreviewPlan(new EmotePlayback(0, loop, start, true), [],
            $"{MainWindow.PoseDisplayName(pose)}, in any stance", note, null);
    }

    private ushort PreviewTimeline(string key)
    {
        if (!previewTimelines.TryGetValue(key, out var id)) previewTimelines[key] = id = TimelineByKey(key);
        return id;
    }

    private static string StanceName(PoseKind? stance) => stance switch
    {
        PoseKind.Sit => "In a chair",
        PoseKind.GroundSit => "On the ground",
        PoseKind.Doze => "Lying down",
        _ => "Standing"
    };

    private static PreviewPlan Problem(string why) => new(null, [], "", "", why);
}
