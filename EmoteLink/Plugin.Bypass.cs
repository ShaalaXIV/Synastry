using System.Collections.Concurrent;

namespace EmoteLink;

/// <summary>
/// Locked emotes through the optional BypassEmote plugin: whether it's there and how it plays, which
/// library animations need it, and passing its Direct Play states to and from the room.
/// </summary>
public sealed partial class Plugin
{
    // The redirect mod older Synastry versions made for typed locked emotes. It stays out of the
    // library; Synastry no longer builds or uses it.
    private const string OldRedirectModDirectory = "Synastry Redirect";

    private readonly ConcurrentQueue<BypassStateDto> bypassStates = new();

    /// <summary>Whether BypassEmote is loaded, and whether it swaps emotes or plays them directly.</summary>
    public BypassMode BypassEmoteMode => bypassEmote.Mode;

    /// <summary>Pass what BypassEmote plays in Direct Play to your room.</summary>
    public bool ShareBypassEmotesToRoom => configuration.ShareBypassEmotesToRoom;

    /// <summary>False once the relay has said it doesn't pass BypassEmote states on yet.</summary>
    public bool RelaySupportsBypassState => sync.RelaySupportsBypassState;

    public void SetShareBypassEmotesToRoom(bool share)
    {
        configuration.ShareBypassEmotesToRoom = share;
        configuration.Save(PluginInterface);
    }

    /// <summary>The emote's name when a library trigger (<c>emote:&lt;id&gt;</c>) needs an emote this
    /// character hasn't unlocked; null when it's unlocked or isn't an emote.</summary>
    internal string? LockedEmoteOf(string trigger)
    {
        if (!trigger.StartsWith("emote:", StringComparison.Ordinal) ||
            !uint.TryParse(trigger["emote:".Length..], out var emoteId) ||
            !emotePlaybackById.TryGetValue(emoteId, out var info))
            return null;
        return IsEmoteUnlocked(emoteId) ? null : EmoteDisplayName(emoteId, info.Command);
    }

    // BypassEmote's Emote Swap writes its own mod per character ("_BypassEmote_<name>_<hash>") and
    // changes it on every swap. It isn't an animation of yours, so the library leaves it out.
    private const string BypassSwapModPrefix = "_BypassEmote_";

    /// <summary>Mods other tools make for themselves: Synastry's old redirect mod and BypassEmote's
    /// swap mod. Never listed, indexed or previewed.</summary>
    private static bool IsHelperMod(string directory) =>
        directory.Equals(OldRedirectModDirectory, StringComparison.OrdinalIgnoreCase) ||
        directory.StartsWith(BypassSwapModPrefix, StringComparison.OrdinalIgnoreCase);

    private static string EmoteDisplayName(uint emoteId, string command)
    {
        var row = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>()?.GetRowOrDefault(emoteId);
        var name = row?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(name) ? command : name;
    }

    /// <summary>BypassEmote reported a change on your own character. In Direct Play only you would see
    /// it, so it goes to your room, whose BypassEmote draws it. Emote Swap needs nothing: it's a mod.</summary>
    private void OnBypassStateChanged(string liveData)
    {
        if (!configuration.ShareBypassEmotesToRoom || !sync.IsInRoom || !sync.RelaySupportsBypassState) return;
        if (bypassEmote.Mode != BypassMode.DirectPlay) return;
        _ = sync.ShareBypassStateAsync(liveData);
    }

    /// <summary>Draws room members' BypassEmote states here, on the framework thread.</summary>
    private void ProcessBypassStates()
    {
        var applied = 0;
        while (applied++ < 8 && bypassStates.TryDequeue(out var state))
            if (IsRoomMemberNamed(state.DisplayName)) bypassEmote.Apply(state.LiveData);
    }
}
