using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;

namespace EmoteLink;

/// <summary>How BypassEmote plays an emote you haven't unlocked on your own character.</summary>
public enum BypassMode
{
    /// <summary>BypassEmote isn't installed, or isn't loaded.</summary>
    Missing,
    /// <summary>It swaps the animation onto an emote you own through a Penumbra mod, so anyone your
    /// sync plugin pairs you with sees it.</summary>
    EmoteSwap,
    /// <summary>It draws the animation on your own screen only, unless someone relays it.</summary>
    DirectPlay
}

/// <summary>
/// The optional BypassEmote plugin by Aspher0, which plays emotes the character hasn't unlocked.
/// Synastry hands it a locked emote with <c>/bypassemote &lt;command&gt;</c> (BypassEmote resolves the emote's
/// files through Penumbra, so the mod's animation is the one that plays), and in Direct Play passes
/// what it plays to the room so their BypassEmote can draw it. Framework thread only, except
/// <see cref="Mode"/>.
/// </summary>
internal sealed class BypassEmoteService : IDisposable
{
    // BypassEmote's IPC (IPC/IpcProvider.cs in its repository, API 4.x).
    private readonly ICallGateSubscriber<bool> isReady;
    private readonly ICallGateSubscriber<string, bool, object?> setState;
    private readonly ICallGateSubscriber<string, string?, object?> localStateChanged;
    private readonly IPluginLog log;
    private readonly string configPath;
    private BypassMode cachedMode = BypassMode.Missing;
    private long nextModeCheck;

    public BypassEmoteService(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.log = log;
        isReady = pluginInterface.GetIpcSubscriber<bool>("BypassEmote.IsReady");
        setState = pluginInterface.GetIpcSubscriber<string, bool, object?>("BypassEmote.SetStateV1");
        localStateChanged = pluginInterface.GetIpcSubscriber<string, string?, object?>("BypassEmote.OnLocalPlayerStateChangeV1");
        localStateChanged.Subscribe(OnLocalStateChanged);
        // BypassEmote keeps its settings next to ours; its IPC doesn't say which mode it uses.
        var configRoot = pluginInterface.ConfigDirectory.Parent?.FullName ?? pluginInterface.ConfigDirectory.FullName;
        configPath = Path.Combine(configRoot, "BypassEmote", "Configuration.json");
    }

    /// <summary>Raised with the live state BypassEmote reports for your own character (an emote
    /// starting or stopping). Only Direct Play needs it passed on.</summary>
    public event Action<string>? LocalStateChanged;

    /// <summary>Whether BypassEmote is loaded and ready to play emotes.</summary>
    public bool Ready
    {
        get
        {
            try
            {
                return isReady.InvokeFunc();
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Which way BypassEmote plays your own locked emotes, read from its settings every few
    /// seconds; <see cref="BypassMode.Missing"/> when it isn't loaded.</summary>
    public BypassMode Mode
    {
        get
        {
            if (!Ready) return BypassMode.Missing;
            var now = Environment.TickCount64;
            if (now < nextModeCheck && cachedMode != BypassMode.Missing) return cachedMode;
            nextModeCheck = now + 5000;
            cachedMode = ReadMode();
            return cachedMode;
        }
    }

    /// <summary>The command that has BypassEmote play <paramref name="command"/> (for example
    /// <c>/cgroove</c>) on your own character. Its main name, which Dalamud always knows; <c>/be</c> is
    /// an alias.</summary>
    public static string CommandFor(string command) => "/bypassemote " + command.Trim();

    public static bool IsBypassCommand(string command) =>
        command.StartsWith("/bypassemote ", StringComparison.OrdinalIgnoreCase) ||
        command.StartsWith("/be ", StringComparison.OrdinalIgnoreCase);

    /// <summary>Draws a room member's BypassEmote state on their character here. Their state names
    /// them by content id, so BypassEmote finds them itself.</summary>
    public void Apply(string liveData)
    {
        if (!Ready) return;
        try
        {
            setState.InvokeAction(liveData, false);
        }
        catch (Exception ex)
        {
            log.Debug(ex, "BypassEmote would not take a room member's state.");
        }
    }

    private BypassMode ReadMode()
    {
        try
        {
            if (!File.Exists(configPath)) return BypassMode.EmoteSwap;
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            // SelfBypassMode: DirectPlay = 0, EmoteSwap = 1 (EmoteSwap is its default).
            if (document.RootElement.TryGetProperty("SelfBypassMode", out var mode) && mode.ValueKind == JsonValueKind.Number)
                return mode.GetInt32() == 0 ? BypassMode.DirectPlay : BypassMode.EmoteSwap;
            return BypassMode.EmoteSwap;
        }
        catch (Exception ex)
        {
            log.Debug(ex, "Couldn't read BypassEmote's settings; assuming Emote Swap.");
            return BypassMode.EmoteSwap;
        }
    }

    private void OnLocalStateChanged(string liveData, string? cacheData)
    {
        try
        {
            LocalStateChanged?.Invoke(liveData);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Passing on a BypassEmote state failed.");
        }
    }

    public void Dispose()
    {
        try
        {
            localStateChanged.Unsubscribe(OnLocalStateChanged);
        }
        catch
        {
            // BypassEmote may already be gone.
        }
    }
}
