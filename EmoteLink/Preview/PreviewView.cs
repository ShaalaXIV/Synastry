using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using System.Runtime.InteropServices;

namespace EmoteLink.Preview;

/// <summary>
/// One of the game's own character preview views, the kind behind the Character, Examine and Try On
/// windows, made and run by Synastry. The game draws the character into a texture of its own, which
/// the hover preview card shows.
///
/// How the view runs, as read from the game for this build (Try On does the same with its own):
/// Initialize takes the slot, deletes whatever client character is in it and makes a new one.
/// Render, called every frame, sets the view up a step at a time: the texture, then the camera, then
/// it dresses the character from ModelData (there is no "get character" callback here), then it
/// calls the ready callback with the texture. Release deletes the character again. None of this
/// needs an agent or a game window. Framework thread only.
///
/// The slot is the game's dye preview's, so Penumbra and Glamourer treat its character as one of the
/// game's own preview characters: Penumbra gives it your collection, as it does for Try On. Render
/// stores the view's camera in a table of one camera per slot, and Release deletes the slot's
/// character by id and clears the table entry without asking whose they are. So when the game's own
/// view has taken the slot over, closing ours must skip both: with no id, Release only frees our camera.
/// </summary>
internal sealed unsafe class PreviewView : IDisposable
{
    /// <summary>The dye preview's slot. Its character sits at object index 440 + slot, "Dye Preview"
    /// to Penumbra, which uses your own collection for it unless "use character collection in try-on
    /// window" is turned off in Penumbra.</summary>
    public const uint Slot = 3;
    public const int ObjectIndex = 440 + (int)Slot;
    private const uint ReadyState = 6;

    /// <summary>Found in Release: <c>mov rax,[slot cameras]; mov [rax+rdx*8+0A0h],rdi</c>.</summary>
    private const string SlotCamerasSignature = "48 8B 05 ?? ?? ?? ?? 48 89 BC D0 A0 00 00 00";
    private const int SlotCamerasOffset = 0xA0;

    private static Texture* readyTexture;
    private readonly nint slotCamerasOwner;
    private CharaView* view;
    private uint frame;

    public PreviewView(ISigScanner scanner, IPluginLog log)
    {
        try
        {
            slotCamerasOwner = scanner.GetStaticAddressFromSig(SlotCamerasSignature);
        }
        catch (Exception exception)
        {
            log.Warning(exception, "Hover preview: the slot camera table wasn't found, so the preview stays off.");
        }
    }

    /// <summary>False when this game version moved what the preview needs to stay safe.</summary>
    public bool IsSupported => slotCamerasOwner != 0;

    public bool IsOpen => view != null;
    public bool IsReady => view != null && view->State == ReadyState && readyTexture != null;
    public Texture* Texture => IsReady ? readyTexture : null;
    public Character* Character => view != null ? view->GetCharacter() : null;

    /// <summary>Makes the view and dresses its character as <paramref name="look"/> is now.</summary>
    public void Open(Character* look)
    {
        if (view != null || !IsSupported) return;
        readyTexture = null;
        view = IMemorySpace.GetUISpace()->Create<CharaView>();
        view->Initialize(null, Slot, (nint)(delegate* unmanaged<AgentInterface*, Texture*, void>)&OnReady);
        if (look != null) view->ModelData.CopyFromCharacter(look);
    }

    /// <summary>One step of the view's own work. Every frame while it is open.</summary>
    public void Render()
    {
        if (view != null) view->Render(++frame);
    }

    public void Turn(float yaw, float pitch)
    {
        if (IsReady) view->SetCameraYawAndPitch(yaw, pitch);
    }

    public void Zoom(float delta)
    {
        if (IsReady) view->SetCameraDistance(delta);
    }

    /// <summary>Deletes the character and frees the view.</summary>
    public void Close()
    {
        if (view == null) return;
        var closing = view;
        view = null;
        readyTexture = null;
        if (TakenOver(closing)) closing->ClientObjectId = uint.MaxValue;
        closing->Release();
        closing->Dtor(0);
        IMemorySpace.Free(closing);
    }

    /// <summary>True when the slot's camera is no longer ours: another view has the slot now.</summary>
    public bool TakenOver() => view != null && TakenOver(view);

    private bool TakenOver(CharaView* checking)
    {
        var table = *(nint*)slotCamerasOwner;
        if (table == 0) return checking->Camera != null;
        var entry = *(nint*)(table + SlotCamerasOffset + (nint)checking->ClientObjectIndex * sizeof(nint));
        // Before our first camera, any camera in the slot is someone else's.
        return checking->Camera == null || checking->State < 2 ? entry != 0 : entry != (nint)checking->Camera;
    }

    public void Dispose() => Close();

    [UnmanagedCallersOnly]
    private static void OnReady(AgentInterface* agent, Texture* texture) => readyTexture = texture;
}
