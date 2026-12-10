using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace EmoteLink;

public sealed class SettingsWindow : Window
{
    private readonly Plugin plugin;
    private string newReceiveFolder = "";
    private string receiveFolderStatus = "";
    private List<string> receiveFolders = [];
    private string renameMesh = "";
    private readonly Dalamud.Interface.ImGuiFileDialog.FileDialogManager fileDialog = new();

    public SettingsWindow(Plugin plugin) : base("Settings###SynastrySettings")
    {
        this.plugin = plugin;
        Size = new Vector2(560, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 380),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
    }

    public void Open()
    {
        IsOpen = true;
        RefreshReceiveFolders(true);
    }

    public override void PreDraw()
    {
        Theme.Push();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(24f, 18f) * Theme.Scale);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar();
        Theme.Pop();
    }

    public override void Draw()
    {
        fileDialog.Draw();
        var s = Theme.Scale;
        Theme.Heading("Playing");
        ImGui.Dummy(new Vector2(0, 2f * s));

        var automaticSync = plugin.AutomaticEmoteSyncEnabled;
        if (Theme.Toggle("##auto-sync", "Sync emotes six seconds after a room starts", ref automaticSync))
            plugin.SetAutomaticEmoteSync(automaticSync);

        var lockMovement = plugin.LockMovementEnabled;
        if (!plugin.LockMovementAvailable) ImGui.BeginDisabled();
        if (Theme.Toggle("##lock-movement", "Stay still while an animation plays", ref lockMovement))
            plugin.SetLockMovement(lockMovement);
        if (!plugin.LockMovementAvailable) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(plugin.LockMovementAvailable
                ? "Off by default. Movement keys do nothing until the animation ends, so a stray key can't stop it.\n" +
                  "Double-tap any movement key to break free, or use the lock button or /syn unlock."
                : "Unavailable: its game hooks couldn't be set up.");

        var hoverPreview = plugin.HoverPreviewSetting;
        if (Theme.Toggle("##hover-preview", "Preview animations when I hover them", ref hoverPreview))
            plugin.SetHoverPreview(hoverPreview);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Plays the hovered animation on a snapshot of you, in the game's own preview view.\n" +
                             "Your character, your mods and your sync plugin are never touched. Needs Penumbra.");

        var lineUp = plugin.LineUpBeforeStartEnabled;
        if (Theme.Toggle("##line-up-before-start", "Line up with the room host before an animation starts", ref lineUp))
            plugin.SetLineUpBeforeStart(lineUp);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("During a room start's countdown, you walk onto the host's spot and turn to their facing,\n" +
                             "like Align to target, so the animation starts lined up. The host stays put.\n" +
                             "Skipped when everyone plays the same animation (like a group dance) or the host is\n" +
                             "more than 3 yalms away.");

        var anywhere = plugin.SitDozeAnywhereEnabled;
        if (!plugin.SitDozeAnywhereAvailable) ImGui.BeginDisabled();
        if (Theme.Toggle("##anywhere", "Sit and doze anywhere, without furniture", ref anywhere))
            plugin.SetSitDozeAnywhere(anywhere);
        if (!plugin.SitDozeAnywhereAvailable) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !plugin.SitDozeAnywhereAvailable)
            ImGui.SetTooltip("Unavailable: its game hooks couldn't be set up.");

        // Indented under its parent and only usable while the parent is on.
        var dozeOnly = plugin.DozeAnywhereOnlyEnabled;
        var parentOn = anywhere && plugin.SitDozeAnywhereAvailable;
        ImGui.Indent(28f * s);
        if (!parentOn) ImGui.BeginDisabled();
        if (Theme.Toggle("##doze-only", "Doze only", ref dozeOnly))
            plugin.SetDozeAnywhereOnly(dozeOnly);
        if (!parentOn) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(parentOn
                ? "Doze plays in place anywhere; sitting still needs a real chair."
                : "Turn on sit and doze anywhere first.");
        ImGui.Unindent(28f * s);

        Divider();
        DrawLockedEmotes();

        Divider();
        Theme.Heading("Animations people send you");
        Theme.Wrapped("The Penumbra folder they're filed under when you install them.", Theme.Soft);
        ImGui.Dummy(new Vector2(0, 2f * s));

        var selectedFolder = plugin.ReceivedModFolder;
        var preview = selectedFolder.Length == 0 ? "Top level" : selectedFolder;
        ImGui.SetNextItemWidth(320f * s);
        if (ImGui.BeginCombo("##receive-folder", preview))
        {
            if (ImGui.Selectable("Top level", selectedFolder.Length == 0))
                SelectReceiveFolder("");
            foreach (var folder in receiveFolders)
            {
                var selected = folder.Equals(selectedFolder, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(folder, selected)) SelectReceiveFolder(folder);
                if (selected) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (Theme.Text("Reload list")) RefreshReceiveFolders(true);
        if (Theme.Text("Use a “Synastry” folder")) SelectReceiveFolder("Synastry");

        ImGui.SetNextItemWidth(320f * s);
        ImGui.InputTextWithHint("##newReceiveFolder", "Or type a new folder name", ref newReceiveFolder, 160);
        ImGui.SameLine();
        if (Theme.Outline("Use it") && SelectReceiveFolder(newReceiveFolder))
        {
            newReceiveFolder = "";
            RefreshReceiveFolders();
        }
        Theme.Quiet("A new folder shows in Penumbra once something is filed in it.");
        if (receiveFolderStatus.Length > 0) Theme.Wrapped(receiveFolderStatus, Theme.Ash);

        Divider();
        Theme.Heading("Community");
        if (Theme.Outline("Download shared role names")) plugin.DownloadCommunityTags();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Fetch role names other players agreed on. Names you typed yourself are kept.");
        ImGui.SameLine();
        if (Theme.Text("How it works")) plugin.OpenHowTo();

        Divider();
        DrawAdvanced();
    }

    /// <summary>Emotes you haven't unlocked, played through the optional BypassEmote plugin, and the
    /// one-time box for animations an older Synastry moved onto carrier emotes.</summary>
    private void DrawLockedEmotes()
    {
        var s = Theme.Scale;
        Theme.Heading("Locked emotes");
        ImGui.SameLine();
        Theme.Quiet("Optional");
        var mode = plugin.BypassEmoteMode;
        var (color, title) = mode switch
        {
            BypassMode.EmoteSwap => (Theme.Everyone, "BypassEmote found, using Emote Swap"),
            BypassMode.DirectPlay => (Theme.Some, "BypassEmote found, using Direct Play"),
            _ => (Theme.Faint, "BypassEmote isn't installed")
        };
        var height = ImGui.GetTextLineHeight();
        var dot = ImGui.GetCursorScreenPos() + new Vector2(5f * s, height / 2f);
        ImGui.GetWindowDrawList().AddCircleFilled(dot, 4f * s, ImGui.GetColorU32(color));
        ImGui.Dummy(new Vector2(14f * s, height));
        ImGui.SameLine(0, 0);
        ImGui.TextColored(mode == BypassMode.Missing ? Theme.Ash : Theme.Bone, title);
        if (mode == BypassMode.Missing)
        {
            Theme.Wrapped("Animations that need an emote you haven't unlocked stay locked. Everything else works " +
                          "as usual.", Theme.Soft);
            Theme.Wrapped("BypassEmote by Aspher0 plays emotes you haven't unlocked. Install it from its own " +
                          "plugin repository and Synastry picks it up by itself.", Theme.Faint);
        }
        else
        {
            Theme.Wrapped("When an animation needs an emote you haven't unlocked, Synastry plays it through " +
                          "BypassEmote. It uses your mod's animation, so it looks just the same.", Theme.Soft);
            Theme.Wrapped(mode == BypassMode.EmoteSwap
                ? "Emote Swap shows it to anyone your sync plugin pairs you with, like any other mod."
                : "Direct Play only draws it on your own screen. Your room can still see it with the switch below.",
                Theme.Ash);
            ImGui.Dummy(new Vector2(0, 4f * s));
            var share = plugin.ShareBypassEmotesToRoom;
            if (Theme.Toggle("##share-bypass", "Show my BypassEmote emotes to my room", ref share))
                plugin.SetShareBypassEmotesToRoom(share);
            Theme.Wrapped(mode == BypassMode.DirectPlay
                ? "Synastry passes what BypassEmote plays to your room, and their BypassEmote draws it. They need " +
                  "BypassEmote too."
                : "Only matters in Direct Play. Synastry passes what BypassEmote plays to your room, and their " +
                  "BypassEmote draws it.", Theme.Faint);
            if (mode == BypassMode.DirectPlay && share && !plugin.RelaySupportsBypassState)
                Theme.Wrapped("The room server doesn't pass these on yet, so your room can't see them for now.",
                    Theme.Some);
        }

        var converted = plugin.ConvertedAnimationCount;
        if (converted == 0) return;
        ImGui.Dummy(new Vector2(0, 8f * s));
        // An orange box: drawn behind its contents once their size is known.
        var draw = ImGui.GetWindowDrawList();
        var pad = new Vector2(12f, 10f) * s;
        var width = ImGui.GetContentRegionAvail().X;
        var top = ImGui.GetCursorScreenPos();
        draw.ChannelsSplit(2);
        draw.ChannelsSetCurrent(1);
        ImGui.SetCursorScreenPos(top + pad);
        ImGui.BeginGroup();
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width - pad.X * 2f);
        ImGui.TextColored(Theme.Some, $"{converted:N0} animation{(converted == 1 ? "" : "s")} still on carrier emotes");
        Theme.Wrapped("An older Synastry moved them onto emotes you own. That conversion is gone, so put the " +
                      "creator's files back. This box goes away once they're restored.", Theme.Soft);
        ImGui.PopTextWrapPos();
        ImGui.Dummy(new Vector2(0, 2f * s));
        if (Theme.Primary("Restore the originals")) plugin.RestoreAllConvertedAnimations();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Puts back the creator's files from the backup Synastry kept, or from the mod's\n" +
                             "download if it sits beside the mod in Penumbra's folder. Folders, options, role\n" +
                             "names and commands stay as they are.");
        if (plugin.RestoreProblems.Count > 0)
        {
            ImGui.Dummy(new Vector2(0, 4f * s));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width - pad.X * 2f);
            foreach (var problem in plugin.RestoreProblems) Theme.Wrapped(problem, Theme.Some);
            ImGui.PopTextWrapPos();
        }
        ImGui.EndGroup();
        var bottom = ImGui.GetItemRectMax().Y + pad.Y;
        draw.ChannelsSetCurrent(0);
        var rounding = 4f * s;
        draw.AddRectFilled(top, new Vector2(top.X + width, bottom), ImGui.GetColorU32(Theme.WithAlpha(Theme.Some, 0.08f)), rounding);
        draw.AddRect(top, new Vector2(top.X + width, bottom), ImGui.GetColorU32(Theme.WithAlpha(Theme.Some, 0.6f)), rounding);
        draw.ChannelsMerge();
        ImGui.SetCursorScreenPos(new Vector2(top.X, bottom));
        ImGui.Dummy(new Vector2(width, 0));
    }

    /// <summary>Lining up from memory, bending bones so couple animations meet, and the body setup that
    /// tells it where skin is.</summary>
    private void DrawAdvanced()
    {
        var s = Theme.Scale;
        Theme.Heading("Bone align");
        var fromMemory = plugin.AutoAlignFromMemory;
        if (Theme.Toggle("##auto-align-memory", "Line up from memory automatically", ref fromMemory))
            plugin.SetAutoAlignFromMemory(fromMemory);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Each bone align is remembered for the animation you're playing. The next time you play it\n" +
                             "with someone in your room, Synastry turns and moves you the same way through Simple Heels.");
        if (!plugin.SimpleHeelsAvailable)
        {
            ImGui.SameLine();
            Theme.Quiet("needs Simple Heels");
        }

        Divider();
        Theme.Heading("Experimental");
        Theme.Wrapped("Still being tested, so everything here starts switched off. During a couple animation you " +
                      "started with Synastry, these can bend bones so you and your partner actually meet. Bones only " +
                      "turn at their joints, nothing stretches, and only someone in your room or your target is " +
                      "affected.", Theme.Ash);
        ImGui.Dummy(new Vector2(0, 4f * s));

        if (!plugin.ContactIkAvailable)
        {
            Theme.Wrapped(plugin.ContactIkStatus, Theme.AzureText);
            ImGui.BeginDisabled();
        }
        var shaft = plugin.BendShaftEnabled;
        var openings = plugin.BendOpeningsEnabled;
        var hands = plugin.BendHandsEnabled;
        var changed = Theme.Toggle("##bend-shaft", "Aim the penis at your partner", ref shaft);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("For animations that have a contact map: the penis pivots at its base to point through\n" +
                             "the opening the animation was made for, keeping its depth. To choose the opening\n" +
                             "yourself, or for any other animation, use bone align with Penis only.");
        changed |= Theme.Toggle("##bend-openings", "Open the mouth, vagina or anus to fit", ref openings);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("When the tip arrives, the opening widens a little for its thickness, within what the\n" +
                             "body's own bones allow. Very large sizes will still clip.");
        changed |= Theme.Toggle("##bend-hands", "Rest hands on your partner and grip", ref hands);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("A hand hovering near your partner's thigh, hip, waist, chest or arm settles onto the skin,\n" +
                             "turns its palm to it and closes its fingers.");
        if (changed) plugin.SetBendOptions(shaft, openings, hands);

        var roles = plugin.FitRolesEnabled;
        var meet = plugin.MeetPartnerEnabled;
        var toe = plugin.MeetToeCm;
        var knee = plugin.MeetKneeCm;
        var mover = plugin.MeetMover;
        var lean = plugin.MeetLean;
        var fitChanged = Theme.Toggle("##fit-roles", "Fit each role to the body playing it", ref roles);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("A role carries the bone lengths of the body it was made on, so a role made on a\n" +
                             "Highlander gives you his limbs. This swaps in your own lengths and keeps every\n" +
                             "joint's angle, so you move like yourself. Only your room sees it.");
        fitChanged |= Theme.Toggle("##meet-partner", "Meet your partner by bending knees and rising on toes", ref meet);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("When bodies of different sizes leave the penis above or below the opening it was\n" +
                             "made for, one of you bends their knees or lifts their heels, feet planted, until\n" +
                             "it lines up. Penis aim takes whatever is left. Standing animations only.");

        ImGui.Dummy(new Vector2(0, 6f * s));
        Theme.Label("Limits for meeting");
        if (!meet) ImGui.BeginDisabled();
        ImGui.SetNextItemWidth(300f * s);
        fitChanged |= ImGui.SliderFloat("##meet-toe", ref toe, 0f, 10f, "Rise on toes up to %.0f cm");
        var fitReleased = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SetNextItemWidth(300f * s);
        fitChanged |= ImGui.SliderFloat("##meet-knee", ref knee, 0f, 30f, "Bend knees down to %.0f cm");
        fitReleased |= ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SetNextItemWidth(300f * s);
        string MoverName(Ik.MeetMover value) => value switch
        {
            Ik.MeetMover.Me => "Me",
            Ik.MeetMover.Partner => "My partner",
            Ik.MeetMover.Shared => "Half each",
            _ => "Auto: whoever has room"
        };
        if (ImGui.BeginCombo("Who moves by default", MoverName(mover)))
        {
            foreach (var option in Enum.GetValues<Ik.MeetMover>())
                if (ImGui.Selectable(MoverName(option), option == mover))
                {
                    mover = option;
                    fitChanged = true;
                    fitReleased = true;
                }
            ImGui.EndCombo();
        }
        fitChanged |= Theme.Toggle("##meet-lean", "Lean to stay balanced", ref lean);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Whoever bends their knees leans forward a little, so they stay over their feet.");
        if (!meet) ImGui.EndDisabled();
        // Sliders save once they're let go; toggles and the list save at once.
        if (fitChanged) plugin.SetFitOptions(roles, meet, toe, knee, mover, lean, save: !ImGui.IsAnyItemActive());
        if (fitReleased) plugin.SaveFitOptions();
        if (!plugin.ContactIkAvailable) ImGui.EndDisabled();

        DrawPlayingTogether();

        ImGui.Dummy(new Vector2(0, 8f * s));
        Theme.Label("Your body");
        var profile = plugin.OwnBodyProfile;
        var mesh = plugin.ActiveBodyMeshName;
        Theme.Wrapped(profile is null
            ? "Not measured yet. In a room it happens by itself in about a second: it reads your skeleton and the " +
              "body models Penumbra has loaded for you, measures where your skin is, and shares it with your room " +
              "so hands land on you and openings are found. Partners who haven't shared theirs are measured too."
            : $"{mesh} mesh: {Plugin.DescribeBody(profile)}. In a room you're measured again by itself (into the " +
              "Auto mesh) when what you wear matches no saved mesh. Save other bodies (Male, Female, Futa…) from " +
              "the Current mesh list in the room.", Theme.Soft);
        if (plugin.BodySetupRunning) ImGui.BeginDisabled();
        if (Theme.Primary(plugin.BodySetupRunning ? "Measuring..." : profile is null ? "Set up my body" : $"Measure {mesh} again"))
            plugin.SetUpBody();
        if (plugin.BodySetupRunning) ImGui.EndDisabled();
        if (profile is not null)
        {
            ImGui.SameLine();
            if (Theme.Text("Rename", Theme.Ash))
            {
                renameMesh = mesh;
                ImGui.OpenPopup("Rename mesh###SettingsRenameMesh");
            }
        }
        if (profile is not null && plugin.BodyMeshNames.Count > 1)
        {
            ImGui.SameLine();
            if (Theme.Text($"Delete {mesh}", Theme.Ash)) plugin.DeleteBodyMesh(mesh);
        }
        if (ImGui.BeginPopup("Rename mesh###SettingsRenameMesh"))
        {
            Theme.Label($"Rename {mesh}");
            ImGui.SetNextItemWidth(220f * s);
            if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
            var submit = ImGui.InputTextWithHint("##settings-rename-mesh", "Male, Female, Futa…", ref renameMesh, 24,
                ImGuiInputTextFlags.EnterReturnsTrue);
            if ((Theme.Primary("Rename") || submit) && renameMesh.Trim().Length > 0 && plugin.RenameBodyMesh(mesh, renameMesh))
                ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
        }

        DrawTestPartner();

        if (profile is null) return;
        ImGui.Dummy(new Vector2(0, 6f * s));
        Theme.Label("Fine-tune your body");
        var gap = profile.Tuning.ContactGap * 100f;
        var grip = profile.Tuning.GripStrength * 100f;
        var opening = profile.Tuning.OpeningAmount * 100f;
        ImGui.SetNextItemWidth(260f * s);
        var tuned = ImGui.SliderFloat("Contact gap (cm-ish)", ref gap, -5f, 5f, "%.1f");
        var released = ImGui.IsItemDeactivatedAfterEdit();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Space left between touching skin. Negative presses in a little.");
        ImGui.SetNextItemWidth(260f * s);
        tuned |= ImGui.SliderFloat("Grip", ref grip, 0f, 150f, "%.0f%%");
        released |= ImGui.IsItemDeactivatedAfterEdit();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("How far your fingers close when your hand rests on someone.");
        ImGui.SetNextItemWidth(260f * s);
        tuned |= ImGui.SliderFloat("Opening", ref opening, 0f, 150f, "%.0f%%");
        released |= ImGui.IsItemDeactivatedAfterEdit();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("How much your openings may widen, compared with what was measured.");
        if (tuned) plugin.SetBodyTuning(gap / 100f, grip / 100f, opening / 100f);
        if (released) plugin.ShareBodyProfile();
    }

    /// <summary>Keeping in step, one shared pace with Finish, toes and HapticSync, under Experimental.</summary>
    private void DrawPlayingTogether()
    {
        var s = Theme.Scale;
        ImGui.Dummy(new Vector2(0, 6f * s));
        Theme.Label("Playing together");
        Theme.Wrapped("Needs your partner's Synastry in the same room. These change timing and a few small bones, " +
                      "never where anyone stands.", Theme.Faint);
        var options = plugin.TogetherOptions;
        var keep = options.KeepInStep;
        var pace = options.SharePace;
        var toes = options.Toes;
        var haptics = options.Haptics;
        var build = options.BuildSeconds;
        var top = options.TopPace;
        var pulses = options.Pulses;
        var changed = Theme.Toggle("##keep-in-step", "Keep us in step without restarting", ref keep);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Your screen eases everyone in the room toward the host's place in the loop by playing\n" +
                             "them a little faster or slower, so nobody has to restart. Only for roles whose loops\n" +
                             "are the same length.");
        changed |= Theme.Toggle("##share-pace", "Share one pace, with Finish", ref pace);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Slower and Faster in the room set the pace for everyone, and Finish builds it up\n" +
                             "together, then holds at the animation's deepest frame.");
        changed |= Theme.Toggle("##toe-curl", "Toes curl and feet point on deep strokes", ref toes);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Most for whoever is receiving. Feet standing on the floor are left alone.");
        changed |= Theme.Toggle("##haptics", "Send the stroke to HapticSync", ref haptics);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Depth, pace and the finish, taken from this animation. Nothing leaves your computer.");
        if (!pace) ImGui.BeginDisabled();
        ImGui.SetNextItemWidth(260f * s);
        changed |= ImGui.SliderFloat("Build up for##finish-build", ref build, 5f, 45f, "%.0f seconds");
        var released = ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SetNextItemWidth(260f * s);
        changed |= ImGui.SliderFloat("Fastest pace##finish-top", ref top, 1.1f, 2f, "%.1fx");
        released |= ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SetNextItemWidth(260f * s);
        changed |= ImGui.SliderInt("Pulses while holding##finish-pulses", ref pulses, 0, 12);
        released |= ImGui.IsItemDeactivatedAfterEdit();
        if (!pace) ImGui.EndDisabled();
        if (changed) plugin.SetTogetherOptions(keep, pace, toes, haptics, build, top, pulses, save: !ImGui.IsAnyItemActive());
        if (released) plugin.SaveTogetherOptions();
    }

    /// <summary>Your summoned minion as a stand-in partner, dressed from a Mare character file.</summary>
    private void DrawTestPartner()
    {
        var s = Theme.Scale;
        ImGui.Dummy(new Vector2(0, 10f * s));
        Theme.Label("Test partner");
        Theme.Wrapped("Summon any minion, then load a Mare character file (.mcdf): the minion becomes that character, on " +
                      "your screen only, stands on your spot and can play the other role of the animation you're " +
                      "playing. Bone align, contact maps and bending treat it as your partner. Its files and measurements " +
                      "are deleted when you release it or the minion leaves.", Theme.Ash);

        if (!plugin.HasTestPartnerCollection)
        {
            Theme.Wrapped("To use it, make a collection named \"Synastry\" in Penumbra: Collections tab, then New, name it " +
                          "Synastry. Leave it empty; Synastry fills it for your minion only and saves nothing in it.",
                Theme.AzureText);
            return;
        }
        if (plugin.TestPartnerLoading) ImGui.BeginDisabled();
        if (Theme.Primary(plugin.TestPartnerLoading ? "Loading..." : plugin.TestPartnerActive ? "Load a different .mcdf" : "Load .mcdf onto my minion"))
            fileDialog.OpenFileDialog("Choose a Mare character file", "Mare character file{.mcdf}",
                (chosen, path) => { if (chosen) plugin.LoadTestPartner(path); });
        if (plugin.TestPartnerLoading) ImGui.EndDisabled();
        if (plugin.TestPartnerActive)
        {
            ImGui.SameLine();
            if (Theme.Text("Release", Theme.Ash)) plugin.ReleaseTestPartner();
        }
        if (plugin.TestPartnerStatus.Length > 0) Theme.Wrapped(plugin.TestPartnerStatus, Theme.Soft);
        if (!plugin.TestPartnerActive) return;
        Theme.Wrapped(plugin.TestPartnerRoomStatus, Theme.AzureText);
        Theme.Quiet(plugin.TestPartnerMeasured ? "Body measured (temporary; deleted when it leaves)." : "Measuring its body...");

        var roles = plugin.TestPartnerRoles();
        if (roles.Count == 0)
        {
            Theme.Quiet("Start your own role of an animation, then pick the role your test partner plays here.");
            return;
        }
        Theme.Quiet("Play as your partner:");
        foreach (var (label, play) in roles)
            if (Theme.Text(label)) play();
        if (plugin.TestPartnerPlaying && Theme.Text("Stop its animation", Theme.Ash)) plugin.StopTestPartner();
    }

    private static void Divider()
    {
        var s = Theme.Scale;
        ImGui.Dummy(new Vector2(0, 10f * s));
        Theme.HorizontalLine(ImGui.GetWindowDrawList(), ImGui.GetCursorScreenPos(), ImGui.GetContentRegionAvail().X);
        ImGui.Dummy(new Vector2(0, 10f * s));
    }

    private bool SelectReceiveFolder(string folder)
    {
        if (!plugin.SetReceivedModFolder(folder))
        {
            receiveFolderStatus = plugin.Status;
            return false;
        }

        var selected = plugin.ReceivedModFolder.Length == 0
            ? "the top level"
            : $"“{plugin.ReceivedModFolder}”";
        receiveFolderStatus = $"Filing new animations under {selected}.";
        RefreshReceiveFolders();
        return true;
    }

    private void RefreshReceiveFolders(bool announce = false)
    {
        IReadOnlyList<string> penumbraFolders;
        try
        {
            penumbraFolders = plugin.GetPenumbraModFolders();
        }
        catch (Exception ex)
        {
            // Settings must stay usable even when Penumbra can't list its folders right now.
            penumbraFolders = [];
            receiveFolderStatus = "Couldn't read Penumbra's folders: " + ex.GetBaseException().Message;
            announce = false;
        }
        receiveFolders = penumbraFolders
            .Append(plugin.ReceivedModFolder)
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (announce)
            receiveFolderStatus = $"Found {penumbraFolders.Count:N0} folder(s) in Penumbra.";
    }
}
