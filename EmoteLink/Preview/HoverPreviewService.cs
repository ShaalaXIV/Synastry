using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using System.Numerics;

namespace EmoteLink.Preview;

internal enum PreviewStage { Hidden, Dressing, Loading, Playing, Paused, Unavailable, Failed }

/// <summary>The role a hover shows on you: its label and its trigger ("emote:ID" or "pose:Kind:Index").</summary>
internal sealed record PreviewRole(string Label, string Trigger);

/// <summary>What a hover previews: the mod's options as they would play, and the one role to show.</summary>
internal sealed record PreviewRequest(
    string Key,
    string Directory,
    string Title,
    IReadOnlyDictionary<string, List<string>> Selections,
    PreviewRole Role,
    bool Couple);

/// <summary>How a role plays in the preview, with the mod files it needs, or why it can't.</summary>
internal sealed record PreviewPlan(
    EmotePlayback? Playback,
    Dictionary<string, string> Files,
    string PlayedAs,
    string Note,
    string? Problem);

/// <summary>
/// Hover preview: you, in the game's own preview view, playing the hovered animation. Nothing appears
/// in the world.
///
/// The view's character is the game's dye preview character, so Penumbra gives it your own collection,
/// exactly as it does for the Try On window, whatever the character is called. Your Glamourer state is
/// copied onto it before it is drawn. The hovered animation's files go into your collection as a
/// temporary mod while the preview is up, and come out again when the mouse moves on or the window
/// closes; Penumbra never saves a temporary mod. Everything that touches the game happens in
/// <see cref="Tick"/>, on the framework thread.
/// </summary>
internal sealed unsafe class HoverPreviewService : IDisposable
{
    private const string AnimationTag = "SynastryPreviewAnimation";
    /// <summary>Above any mod you have on, so the hovered animation is the one that plays.</summary>
    private const int AnimationPriority = 1_000_000;
    /// <summary>Glamourer.ApplyState and RevertState flags: equipment and customization.</summary>
    private const ulong GlamourerEquipmentAndCustomize = 2 | 4;
    private const long DwellMs = 300;
    private const long HideAfterMs = 100;
    private const float StillPixels = 2f;
    private const long CloseAfterMs = 6000;
    private const long LookCheckMs = 1000;
    private const long OneShotReplayMs = 5000;
    private const int FramesBeforePlay = 3;
    private const long OpenRetryMs = 5000;

    private readonly PenumbraService penumbra;
    private readonly IObjectTable objects;
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly IPluginLog log;
    private readonly Func<PreviewRequest, PoseKind?, PreviewPlan> planner;
    private readonly Func<PoseKind?> stance;
    private readonly PreviewView view;
    private readonly ICallGateSubscriber<int, uint, (int, string?)> glamourerGetState;
    private readonly ICallGateSubscriber<object, int, uint, ulong, int> glamourerApply;
    private readonly ICallGateSubscriber<int, uint, ulong, int> glamourerRevert;
    private readonly object gate = new();

    // Written by the windows while they draw.
    private string? hoverKey;
    private string? emptyKey;
    private long hoverSince;
    private long hoverAt;
    private Vector2 hoverMouse;
    private PreviewRequest? wanted;
    private Vector2 wantedAt;

    // Framework thread.
    private bool glamourApplied;
    private Guid animationCollection;
    private uint territory;
    private long libraryOpenAt;
    private long openRetryAt;
    private PreviewStage resultStage = PreviewStage.Loading;
    private string resultText = "";
    private bool redrawn;
    private bool disposed;
    private string? appliedKey;
    private Task<PreviewPlan>? planning;
    private string? planningKey;
    private PreviewPlan? pending;
    private int pendingFrames;
    private EmotePlayback? playing;
    private long playedAt;
    private byte[]? lookHash;
    private long lookCheckAt;

    public HoverPreviewService(IDalamudPluginInterface pluginInterface, PenumbraService penumbra, IObjectTable objects,
        IClientState clientState, ICondition condition, ISigScanner scanner, IPluginLog log,
        Func<PreviewRequest, PoseKind?, PreviewPlan> planner, Func<PoseKind?> stance)
    {
        view = new PreviewView(scanner, log);
        this.penumbra = penumbra;
        this.objects = objects;
        this.clientState = clientState;
        this.condition = condition;
        this.log = log;
        this.planner = planner;
        this.stance = stance;
        glamourerGetState = pluginInterface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64");
        glamourerApply = pluginInterface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState");
        glamourerRevert = pluginInterface.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertState");
        penumbra.ObjectRedrawn += OnObjectRedrawn;
    }

    /// <summary>Your character was redrawn, after a mod or collection change for one: the preview
    /// is dressed again from scratch.</summary>
    private void OnObjectRedrawn(int objectIndex)
    {
        if (objectIndex == 0 && view.IsOpen) redrawn = true;
    }

    // ---- Read by the card ---------------------------------------------------------------------

    public bool ShowCard { get; private set; }
    public PreviewStage Stage { get; private set; } = PreviewStage.Hidden;
    public string StageText { get; private set; } = "";
    public PreviewRequest? Current { get; private set; }
    public PreviewPlan? Plan { get; private set; }
    /// <summary>Which collection and whether Glamourer dressed the preview.</summary>
    public string LookText { get; private set; } = "";
    public nint Image { get; private set; }
    public Vector2 ImageSize { get; private set; }
    public Vector2 ImageUvMax { get; private set; } = Vector2.One;
    /// <summary>Where the mouse rested when the card came up.</summary>
    public Vector2 Anchor { get; private set; }

    // ---- Told by the windows ------------------------------------------------------------------

    /// <summary>Something previewable is under the mouse this frame. Once the mouse has rested on it
    /// for a moment it becomes the preview; any movement hides the card again. <paramref name="request"/>
    /// is only called once the mouse has rested.</summary>
    public void Hover(string key, Vector2 mouse, Func<PreviewRequest?> request)
    {
        var now = Environment.TickCount64;
        lock (gate)
        {
            hoverAt = now;
            if (key != hoverKey || Vector2.Distance(mouse, hoverMouse) > StillPixels)
            {
                if (key != hoverKey) emptyKey = null;
                hoverKey = key;
                hoverSince = now;
                hoverMouse = mouse;
                wanted = null;
                return;
            }
            if (now - hoverSince < DwellMs || wanted?.Key == key || emptyKey == key) return;
        }
        var built = request();
        lock (gate)
        {
            if (built is null)
            {
                emptyKey = key;
                return;
            }
            wanted = built;
            wantedAt = mouse;
        }
    }

    // ---- Framework thread ---------------------------------------------------------------------

    /// <param name="enabled">The setting is on.</param>
    /// <param name="libraryOpen">Synastry's window is open: the preview is dressed then, so the first
    /// hover only has to load the animation.</param>
    public void Tick(bool enabled, bool libraryOpen)
    {
        if (disposed) return;
        var now = Environment.TickCount64;
        PreviewRequest? want;
        bool active;
        lock (gate)
        {
            active = now - hoverAt < HideAfterMs;
            if (!enabled || !libraryOpen || !active)
            {
                wanted = null;
                if (!active) hoverKey = null;
            }
            want = wanted;
            Anchor = wantedAt;
        }

        ShowCard = want is not null;
        Current = want;
        if (!enabled)
        {
            Stage = PreviewStage.Hidden;
            CloseView("hover preview turned off");
            return;
        }
        var canRun = CanRun(out var blocked, out var why);
        if (!libraryOpen)
        {
            // Kept a few seconds, so closing and opening the window doesn't dress it again.
            Stage = PreviewStage.Hidden;
            if (!view.IsOpen) return;
            if (!canRun) CloseView(why);
            else if (now - libraryOpenAt > CloseAfterMs) CloseView("Synastry's window closed");
            else
            {
                DropAnimation();
                view.Render();
            }
            return;
        }
        libraryOpenAt = now;

        if (!canRun)
        {
            CloseView(why);
            Stage = want is null ? PreviewStage.Hidden : blocked;
            StageText = why;
            return;
        }
        if (redrawn && view.IsOpen) CloseView("your look changed");
        redrawn = false;
        if (!view.IsOpen)
        {
            if (now < openRetryAt) return;
            if (!OpenView())
            {
                openRetryAt = now + OpenRetryMs;
                return;
            }
        }

        view.Render();
        UpdateImage();
        if (!view.IsReady)
        {
            Stage = PreviewStage.Dressing;
            StageText = "Putting on your look";
            return;
        }
        if (LookChanged(now))
        {
            CloseView("your look changed");
            return;
        }
        if (want is null)
        {
            // The mouse moving on the same row only hides the card; leaving the rows takes the
            // hovered animation's files back out of your collection.
            if (!active) DropAnimation();
            return;
        }

        if (want.Key != appliedKey && planning is null) StartPlanning(want);
        if (planning is { IsCompleted: true }) FinishPlanning();
        if (planning is not null || want.Key != appliedKey)
        {
            Stage = PreviewStage.Loading;
            StageText = "Loading the animation";
        }
        else
        {
            Stage = resultStage;
            StageText = resultText;
        }
        Play(now);
    }

    private bool CanRun(out PreviewStage stage, out string why)
    {
        stage = PreviewStage.Unavailable;
        if (!view.IsSupported)
        {
            why = "This game version moved something the preview needs, so it stays off until Synastry is updated.";
            return false;
        }
        if (!penumbra.IsAvailable)
        {
            why = "The preview needs Penumbra.";
            return false;
        }
        if (objects.LocalPlayer is null)
        {
            why = "Log in to preview animations.";
            return false;
        }
        stage = PreviewStage.Paused;
        if (clientState.IsGPosing || condition[ConditionFlag.OccupiedInCutSceneEvent] ||
            condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78] ||
            condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51])
        {
            why = "The preview pauses in GPose, in cutscenes and while changing zones.";
            return false;
        }
        if (view.TakenOver())
        {
            why = "The game's dye preview is open, and it uses the same preview spot. Close it and the preview comes back.";
            return false;
        }
        if (clientState.TerritoryType != territory)
        {
            territory = clientState.TerritoryType;
            if (view.IsOpen) CloseView("zone changed");
        }
        why = "";
        return true;
    }

    private bool OpenView()
    {
        var local = objects.LocalPlayer!;
        var character = (Character*)local.Address;
        view.Open(character);
        if (!view.IsOpen)
        {
            Fail("The game's preview view couldn't be made.");
            return false;
        }

        // Your Glamourer state, onto the preview's character before it is first drawn.
        glamourApplied = false;
        var glamour = "Glamourer isn't installed";
        try
        {
            var (code, state) = glamourerGetState.InvokeFunc(0, 0);
            if (code == 0 && !string.IsNullOrEmpty(state))
            {
                var applied = glamourerApply.InvokeFunc(state, PreviewView.ObjectIndex, 0, GlamourerEquipmentAndCustomize);
                glamourApplied = applied == 0;
                glamour = glamourApplied ? "" : $"Glamourer wouldn't dress it (code {applied})";
            }
            else
            {
                glamour = code == 2 ? "your Glamourer state is locked by another plugin" : $"Glamourer had no state for you (code {code})";
            }
        }
        catch (Exception exception)
        {
            log.Debug(exception, "Hover preview: Glamourer isn't available.");
        }

        // Penumbra gives the dye preview's character your collection. Checked, in case that's off.
        var yours = penumbra.GetCollectionForObject(0);
        var used = penumbra.GetCollectionForObject(PreviewView.ObjectIndex);
        var collectionText = yours is { } mine ? mine.Name : "your collection";
        if (yours is not null && used is not null && used.Value.Id != yours.Value.Id)
        {
            collectionText = $"{used.Value.Name}, not {yours.Value.Name}";
            log.Warning("Hover preview: Penumbra uses {Used} for the preview, not your {Yours}. " +
                        "Turn on \"use character collection in try-on window\" in Penumbra's settings.", used.Value.Name, yours.Value.Name);
        }
        LookText = glamour.Length == 0 ? $"{collectionText}, with Glamourer" : $"{collectionText} ({glamour})";
        log.Information("Hover preview opened: Penumbra uses {Used} (you use {Yours}); Glamourer {Glamour}.",
            used?.Name ?? "?", yours?.Name ?? "?", glamourApplied ? "applied your state" : glamour);

        lookHash = LookHash(character);
        lookCheckAt = Environment.TickCount64 + LookCheckMs;
        appliedKey = null;
        pending = null;
        playing = null;
        Stage = PreviewStage.Dressing;
        StageText = "Putting on your look";
        return true;
    }

    private static byte[] LookHash(Character* character)
    {
        var data = new CharaViewModelData();
        data.CopyFromCharacter(character);
        return new ReadOnlySpan<byte>(&data, sizeof(CharaViewModelData)).ToArray();
    }

    private bool LookChanged(long now)
    {
        if (now < lookCheckAt || objects.LocalPlayer is not { } local) return false;
        lookCheckAt = now + LookCheckMs;
        var hash = LookHash((Character*)local.Address);
        return lookHash is not null && !hash.AsSpan().SequenceEqual(lookHash);
    }

    /// <summary>How to play it is worked out here; the mod's own files are read on a worker.</summary>
    private void StartPlanning(PreviewRequest request)
    {
        var plan = planner(request, stance());
        var folder = Path.Combine(penumbra.GetModRoot() ?? "", request.Directory);
        planningKey = request.Key;
        Stage = PreviewStage.Loading;
        StageText = "Loading the animation";
        planning = plan.Problem is not null
            ? Task.FromResult(plan)
            : Task.Run(() => plan with { Files = ModFileReader.Read(folder, request.Selections) });
    }

    private void FinishPlanning()
    {
        var task = planning!;
        var key = planningKey;
        planning = null;
        planningKey = null;
        PreviewPlan plan;
        if (task.IsCompletedSuccessfully)
        {
            plan = task.Result;
        }
        else
        {
            log.Warning(task.Exception, "Hover preview: couldn't work out how to play {Key}.", key ?? "");
            plan = new PreviewPlan(null, [], "", "", "Couldn't read this animation's files.");
        }

        appliedKey = key;
        Plan = plan;
        StopPlaying();
        RemoveAnimation();
        pending = null;
        if (plan.Problem is not null || plan.Playback is null)
        {
            SetResult(PreviewStage.Failed, plan.Problem ?? "This animation can't be previewed.");
            return;
        }
        if (TooManyBones(plan, key) is { } tooMany)
        {
            SetResult(PreviewStage.Failed, tooMany);
            return;
        }
        if (plan.Files.Count > 0)
        {
            // Into the collection Penumbra uses for the preview, which is yours.
            if (penumbra.GetCollectionForObject(PreviewView.ObjectIndex) is not { } target)
            {
                SetResult(PreviewStage.Failed, "Penumbra didn't say which collection the preview uses.");
                return;
            }
            var code = penumbra.AddTemporaryMod(AnimationTag, target.Id, plan.Files, "", AnimationPriority);
            if (code != 0)
            {
                log.Warning("Hover preview: Penumbra refused {Count} files for {Key} (code {Code}).", plan.Files.Count, key ?? "", code);
                SetResult(PreviewStage.Failed, $"Penumbra wouldn't take this animation's files (code {code}).");
                return;
            }
            animationCollection = target.Id;
            log.Information("Hover preview: {Count} files of {Title} added to {Collection} for {Role}.", plan.Files.Count,
                Current?.Title ?? "", target.Name, Current?.Role.Label ?? "");
        }
        pending = plan;
        pendingFrames = 0;
        SetResult(PreviewStage.Loading, "Loading the animation");
    }

    /// <summary>
    /// Why the plan's paps can't play on the preview's skeleton, or null. The game writes each track
    /// into the bone it names without checking the skeleton has it, so a pap that reaches past the
    /// skeleton corrupts memory and crashes the game seconds later. Only paths the preview loads
    /// count: its own race's, and c0101's where the mod has no own-race file in its place.
    /// </summary>
    private string? TooManyBones(PreviewPlan plan, string? key)
    {
        if (!BodySkeleton(out var race, out var bones)) return null;
        const string fallback = "chara/human/c0101/";
        var own = $"chara/human/c{race:D4}/";
        var worstPath = "";
        var worst = -1;
        foreach (var (path, target) in plan.Files)
        {
            if (!path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) || !Path.IsPathRooted(target)) continue;
            var loads = path.StartsWith(own, StringComparison.OrdinalIgnoreCase) ||
                        (path.StartsWith(fallback, StringComparison.OrdinalIgnoreCase) &&
                         !plan.Files.ContainsKey(own + path[fallback.Length..]));
            if (!loads || PapBones.Highest(target) is not { } bone || bone < bones || bone <= worst) continue;
            worst = bone;
            worstPath = path;
        }
        if (worst < 0) return null;
        log.Warning("Hover preview: {Key} not played. {Path} animates bone {Bone}, but the preview's skeleton has " +
                    "{Bones} bones; the game would write past it and crash.", key ?? "", worstPath, worst, bones);
        return $"This animation is made for a skeleton with {worst + 1} bones, and yours has {bones}. " +
               "Playing it could crash your game, so it isn't previewed.";
    }

    /// <summary>The race and body bone count of the preview's character, or yours while it isn't drawn.</summary>
    private bool BodySkeleton(out ushort race, out int bones)
    {
        if (BodySkeleton(view.Character, out race, out bones)) return true;
        return objects.LocalPlayer is { } local && BodySkeleton((Character*)local.Address, out race, out bones);
    }

    private static bool BodySkeleton(Character* character, out ushort race, out int bones)
    {
        race = 0;
        bones = 0;
        if (character == null) return false;
        var drawObject = character->GameObject.DrawObject;
        if (drawObject == null ||
            drawObject->GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase) return false;
        var characterBase = (CharacterBase*)drawObject;
        if (characterBase->GetModelType() != CharacterBase.ModelType.Human) return false;
        var skeleton = characterBase->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletonCount < 1) return false;
        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null) return false;
        race = ((Human*)characterBase)->RaceSexId;
        bones = pose->Skeleton->Bones.Length;
        return race != 0 && bones > 0;
    }

    /// <summary>Nothing is hovered: stops the animation and takes its files out of your collection.</summary>
    private void DropAnimation()
    {
        if (appliedKey is null || planning is not null) return;
        StopPlaying();
        RemoveAnimation();
        appliedKey = null;
    }

    /// <summary>Takes the hovered animation's files back out of your collection.</summary>
    private void RemoveAnimation()
    {
        if (animationCollection == Guid.Empty) return;
        penumbra.RemoveTemporaryMod(AnimationTag, animationCollection, AnimationPriority);
        animationCollection = Guid.Empty;
    }

    private void Play(long now)
    {
        var character = view.Character;
        if (character == null || character->GameObject.DrawObject == null) return;
        if (pending is { Playback: { } playback })
        {
            if (++pendingFrames < FramesBeforePlay) return;
            pending = null;
            if (!ActionTimelinePlayback.Start((nint)character, playback, out _))
            {
                SetResult(PreviewStage.Failed, "The preview couldn't start this animation.");
                return;
            }
            playing = playback;
            playedAt = now;
            SetResult(PreviewStage.Playing, "");
            log.Debug("Hover preview playing timeline {Main} (intro {Intro}, loop {Loop}).",
                playback.MainTimeline, playback.IntroTimeline, playback.IsLoop);
            return;
        }
        if (playing is { IsLoop: false } once && now - playedAt > OneShotReplayMs)
        {
            ActionTimelinePlayback.Play((nint)character, once.MainTimeline);
            playedAt = now;
        }
    }

    /// <summary>What the applied row came to; shown again when the mouse comes back to it.</summary>
    private void SetResult(PreviewStage stage, string text)
    {
        resultStage = Stage = stage;
        resultText = StageText = text;
    }

    private void StopPlaying()
    {
        if (playing is null) return;
        playing = null;
        var character = view.Character;
        if (character != null) ActionTimelinePlayback.Stop((nint)character, 0);
    }

    private void UpdateImage()
    {
        var texture = view.Texture;
        if (texture == null || texture->D3D11ShaderResourceView == null)
        {
            Image = 0;
            return;
        }
        Image = (nint)texture->D3D11ShaderResourceView;
        ImageSize = new Vector2(texture->ActualWidth, texture->ActualHeight);
        ImageUvMax = new Vector2(
            texture->AllocatedWidth > 0 ? (float)texture->ActualWidth / texture->AllocatedWidth : 1f,
            texture->AllocatedHeight > 0 ? (float)texture->ActualHeight / texture->AllocatedHeight : 1f);
    }

    private void Fail(string why)
    {
        CloseView(why);
        Stage = PreviewStage.Failed;
        StageText = why;
    }

    private void CloseView(string why)
    {
        RemoveAnimation();
        if (!view.IsOpen) return;
        playing = null;
        // Glamourer keeps a state per preview spot: put it back, so the game's own dye preview
        // shows what the game asks for and not your look.
        if (glamourApplied && !view.TakenOver())
        {
            try { glamourerRevert.InvokeFunc(PreviewView.ObjectIndex, 0, GlamourerEquipmentAndCustomize); }
            catch { /* Glamourer gone */ }
        }
        glamourApplied = false;
        view.Close();
        Image = 0;
        appliedKey = null;
        pending = null;
        lookHash = null;
        log.Information("Hover preview closed ({Why}).", why);
    }

    /// <summary>Framework thread: closes the view and takes the animation out of your collection.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        penumbra.ObjectRedrawn -= OnObjectRedrawn;
        CloseView("Synastry unloading");
    }

    /// <summary>Off the framework thread, when it couldn't be reached: the view is left as it is,
    /// which only costs its memory (the next game window to use the slot replaces its character),
    /// and the hovered animation still leaves your collection.</summary>
    public void Abandon()
    {
        if (disposed) return;
        disposed = true;
        penumbra.ObjectRedrawn -= OnObjectRedrawn;
        RemoveAnimation();
        log.Warning("Hover preview: unloaded off the main thread, so its view was left for the game to replace.");
    }
}
