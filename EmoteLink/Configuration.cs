using Dalamud.Configuration;
using Dalamud.Plugin;

namespace EmoteLink;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 10;
    public bool HasSeenHowTo { get; set; }
    public List<TemporaryAssignment> ActiveAssignments { get; set; } = [];
    public List<ModCategory> Categories { get; set; } = [];
    public List<string> UncategorizedOrder { get; set; } = [];
    public Dictionary<string, Dictionary<string, List<string>>> ModOptionSelections { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ManualPoseAssignment> ManualPoseAssignments { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> OptionNotes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PrivateMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Starred and recently played animations, each "mod folder, group, option" on lines of their own.
    public HashSet<string> FavoriteOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> RecentOptions { get; set; } = [];
    public HashSet<string> CommunityRoleKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // The last moderator revision applied to each tag. A moderator's tag replaces the player's
    // own once; after that it's theirs to change, until a moderator acts on it again.
    public Dictionary<string, int> AppliedTagModerations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string CommunityReporterId { get; set; } = Guid.NewGuid().ToString("N");
    // Catalog evidence deliberately uses a separate pseudonymous identifier. The relay
    // derives a per-signature hash from it, so reports cannot be joined into a mod inventory.
    // Was the identity used to report every installed mod to the relay (before 1.0.78). Nothing
    // reads it any more; it stays so older settings files still load and can be cleared.
    public string CatalogReporterId { get; set; } = "";
    // Localhost-only override for testing a relay build before public deployment.
    public string LocalRelayUrl { get; set; } = "";
    // Penumbra mod-list organization path. Empty keeps received mods at the top level.
    public string ReceivedModFolder { get; set; } = "";
    public bool AutomaticEmoteSync { get; set; } = true;
    /// <summary>Hovering a row in the library plays it on a snapshot of you in a preview card.</summary>
    public bool HoverPreview { get; set; } = true;
    public bool SitDozeAnywhere { get; set; }
    // With SitDozeAnywhere on: only doze plays in place; sitting still needs real furniture.
    public bool DozeAnywhereOnly { get; set; }
    // Open Synastry as the small mini player instead of the full window.
    public bool UseMiniPlayer { get; set; }
    // Movement keys do nothing while a Synastry animation plays, until you unlock or double-tap a
    // movement key. Off unless the player turns it on.
    public bool LockMovementWhilePlaying { get; set; }
    // Set once 1.0.99 has switched the animation lock off for everyone (it was on by default in
    // 1.0.97-1.0.98), so a player's own choice afterwards is kept.
    public bool AnimationLockReset { get; set; }
    // Before a room animation starts, walk onto the room host's spot and facing, like Align to target.
    public bool LineUpBeforeStart { get; set; } = true;
    // How fast Synastry's free cam flies, where 1 is normal. Set with the mouse wheel while flying.
    public float FreeCamSpeed { get; set; } = 1f;
    // Was the automatic line-up before bone align. Nothing reads it any more; it stays so older
    // settings files still load.
    public bool AutomaticLineUp { get; set; }
    // Bone align: the parts to bring together, the room left between them, and whether to turn first.
    public Align.BodyPart BoneAlignSelf { get; set; } = Align.BodyPart.Penis;
    public Align.BodyPart BoneAlignPartner { get; set; } = Align.BodyPart.Vagina;
    public float BoneAlignGap { get; set; } = 0.02f;
    public bool BoneAlignFaceSameWay { get; set; } = true;
    // Bone align between a penis and an opening bends the penis and opens the partner instead of
    // moving your whole body.
    public bool BoneAlignShaftOnly { get; set; } = true;
    // Repeat a remembered bone align by itself when the animation starts again.
    public bool AutoAlignFromMemory { get; set; } = true;
    // Was the room's "Aim at" choice before bone align picked the opening. Nothing reads it any more;
    // it stays so older settings files still load.
    public ContactPreference LineUpPreference { get; set; } = ContactPreference.Closest;
    // Bending bones to make couple animations meet.
    public bool BendShaft { get; set; }
    public bool BendOpenings { get; set; }
    public bool BendHands { get; set; }
    // Experimental fitting: give a role this body's own bone lengths, and meet a partner by bending
    // knees and rising on toes, within these limits.
    public bool FitRoles { get; set; }
    public bool MeetPartner { get; set; }
    public float MeetToeCm { get; set; } = 6f;
    public float MeetKneeCm { get; set; } = 18f;
    public Ik.MeetMover MeetMover { get; set; } = Ik.MeetMover.Auto;
    public bool MeetLean { get; set; } = true;
    // Playing together (experimental): keep in step with the host, one shared pace with Finish, toes
    // that curl on deep strokes, the stroke sent to HapticSync, and how Finish plays out.
    public bool TogetherKeepInStep { get; set; }
    public bool TogetherSharePace { get; set; }
    public bool TogetherToes { get; set; }
    public bool TogetherHaptics { get; set; }
    public float FinishBuildSeconds { get; set; } = 15f;
    public float FinishTopPace { get; set; } = 1.5f;
    public int FinishPulses { get; set; } = 6;
    // Pass what BypassEmote plays in Direct Play to your room, whose BypassEmote draws it.
    public bool ShareBypassEmotesToRoom { get; set; } = true;
    // Set once 1.0.86 has switched the experimental features off for everyone, so a player's own
    // choice afterwards is kept.
    public bool ExperimentalFeaturesReset { get; set; }
    // Body setup results from 1.0.80-1.0.81, one per character; moved into BodyMeshes as "My body".
    public Dictionary<string, string> BodyProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Saved meshes per character (for example Male, Female, Futa), each a body profile as JSON.
    public Dictionary<string, Dictionary<string, string>> BodyMeshes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Which saved mesh each character is using.
    public Dictionary<string, string> ActiveBodyMesh { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CustomAnimationCommand> CustomAnimationCommands { get; set; } = [];
    public Dictionary<uint, string> TypedEmoteDefaults { get; set; } = [];
    // Saved places per character, keyed "Name@HomeWorldId".
    public Dictionary<string, List<Places.SavedPlace>> SavedPlaces { get; set; } = [];

    public void Save(IDalamudPluginInterface pluginInterface) => pluginInterface.SavePluginConfig(this);
}

public sealed record TemporaryAssignment(Guid CollectionId, string ModDirectory, string ModName);

public sealed class ModCategory
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Folder";
    // Null is a root Animation Library folder. Existing configurations deserialize as roots.
    public string? ParentId { get; set; }
    public List<string> ModDirectories { get; set; } = [];
}

public sealed class ManualPoseAssignment
{
    public PoseKind Kind { get; set; }
    public byte Index { get; set; }
}

public enum CustomAnimationTriggerKind
{
    Pose,
    Emote
}

public sealed class CustomAnimationCommand
{
    public string Command { get; set; } = "";
    public string ModDirectory { get; set; } = "";
    public string ModName { get; set; } = "";
    public CustomAnimationTriggerKind TriggerKind { get; set; }
    public string TriggerValue { get; set; } = "";
    public string AnimationName { get; set; } = "";
}
