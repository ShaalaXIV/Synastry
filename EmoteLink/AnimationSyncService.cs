using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.Http.Connections;
using System.Security.Cryptography;

namespace EmoteLink;

public sealed class AnimationSyncService : IAsyncDisposable
{
    private const string TransferCapabilityHeader = "X-Synastry-Transfer-Token";
    private static readonly IReadOnlyDictionary<string, int> EmptyMatchCounts =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private HubConnection? connection;
    private RoomStateDto? room;
    private IReadOnlyList<string> catalog = [];
    // Match-count snapshots are replaced as a unit and never mutated. Returning the
    // current snapshot avoids copying the entire catalog once per visible mod, per frame.
    private IReadOnlyDictionary<string, int> matchCounts = EmptyMatchCounts;
    private int onlineUserCount = -1;
    private string? desiredRoomCode;
    private bool desiredFreeUse;
    private bool desiredController;
    private string desiredDisplayName = "Player";
    private string desiredLocalScope = "";
    private uint desiredHomeWorldId;
    private string relayBaseUrl = "";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    public event Action? StateChanged;
    public event Action<PlaySignalDto>? PlayReceived;
    public event Action<LocalAnimationSignalDto>? LocalAnimationReceived;
    public event Action<string, Exception?>? Diagnostic;
    public event Action<ModTransferOfferDto>? ModTransferOffered;
    public event Action<OptionSelectionDto>? OptionSelectionChanged;
    public event Action<RoleLabelDto>? RoleLabelChanged;
    public event Action<BodyProfileDto>? BodyProfileChanged;
    public event Action<BypassStateDto>? BypassStateChanged;
    public event Action<CommunityRoleLabelDto>? CommunityRoleLabelChanged;
    public event Action<AnimationSuggestionDeclinedDto>? AnimationSuggestionDeclined;
    public event Action<FreeUseDirectiveDto>? FreeUseDirected;
    /// <summary>The Synastry Wizard controller's pick for you (animation and role); you ready it.</summary>
    public event Action<FreeUseDirectiveDto>? WizardPlanReceived;
    /// <summary>A Synastry Wizard request from another member ("swap" or "lineup").</summary>
    public event Action<WizardRequestDto>? WizardRequestReceived;
    public string Status { get; private set; } = "Disconnected";
    public bool IsConnected => connection?.State == HubConnectionState.Connected;
    public int? OnlineUserCount => Volatile.Read(ref onlineUserCount) is var count && count >= 0 ? count : null;
    public string RelayConnectionStatus => OnlineUserCount is { } count
        ? $"Connected to animation relay. {count:N0} users online"
        : "Connected to animation relay.";
    public bool IsRoomLeader => Room?.Members.Any(member =>
        member.ConnectionId == connection?.ConnectionId && member.IsLeader) == true;
    public bool IsCurrentMember(string connectionId) => connection?.ConnectionId == connectionId;
    public string? ConnectionId => connection?.ConnectionId;
    public RoomStateDto? Room => Volatile.Read(ref room);
    public IReadOnlyDictionary<string, int> MatchCounts => Volatile.Read(ref matchCounts);
    public bool IsInRoom => Volatile.Read(ref room) is not null;
    public bool IsFreeUse => Room?.Members.Any(member =>
        member.ConnectionId == connection?.ConnectionId && member.FreeUse) == true;

    public async Task ConnectAsync(string baseUrl)
    {
        await DisconnectAsync();
        RelaySupportsWizard = true;
        Status = "Connecting...";
        relayBaseUrl = baseUrl.Trim().TrimEnd('/');
        Notify();
        var hub = new HubConnectionBuilder()
            // Keep one quiet WebSocket open for real-time room/play events. Long polling
            // continuously replaces HTTP requests even when a room is idle.
            .WithUrl(baseUrl.Trim().TrimEnd('/') + "/animation", options =>
                options.Transports = HttpTransportType.WebSockets)
            .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)])
            .Build();
        hub.KeepAliveInterval = TimeSpan.FromSeconds(30);
        hub.ServerTimeout = TimeSpan.FromSeconds(90);
        hub.On<RoomStateDto>("RoomStateChanged", UpdateRoom);
        hub.On<PlaySignalDto>("AnimationPlay", signal => PlayReceived?.Invoke(signal));
        hub.On<LocalAnimationSignalDto>("LocalAnimation", signal => LocalAnimationReceived?.Invoke(signal));
        hub.On("CatalogChanged", () => _ = RefreshMatchCountsAsync());
        hub.On<string>("CatalogFingerprintChanged", fingerprint => _ = RefreshMatchCountAsync(fingerprint));
        hub.On<ModTransferOfferDto>("ModTransferOffered", offer => ModTransferOffered?.Invoke(offer));
        hub.On<OptionSelectionDto>("OptionSelectionChanged", selection => OptionSelectionChanged?.Invoke(selection));
        hub.On<RoleLabelDto>("RoleLabelChanged", label => RoleLabelChanged?.Invoke(label));
        hub.On<BodyProfileDto>("BodyProfileChanged", profile => BodyProfileChanged?.Invoke(profile));
        hub.On<BypassStateDto>("BypassStateChanged", state => BypassStateChanged?.Invoke(state));
        hub.On<CommunityRoleLabelDto>("CommunityRoleLabelChanged", label => CommunityRoleLabelChanged?.Invoke(label));
        hub.On<CommunityRoleLabelDto>("CommunityRoleLabelModerated", label => CommunityRoleLabelChanged?.Invoke(label));
        hub.On<int>("OnlineUserCountChanged", UpdateOnlineUserCount);
        hub.On<AnimationSuggestionDeclinedDto>("AnimationSuggestionDeclined",
            decline => AnimationSuggestionDeclined?.Invoke(decline));
        hub.On<FreeUseDirectiveDto>("FreeUseDirected", directive => FreeUseDirected?.Invoke(directive));
        hub.On<FreeUseDirectiveDto>("WizardPlan", plan => WizardPlanReceived?.Invoke(plan));
        hub.On<WizardRequestDto>("WizardRequest", request => WizardRequestReceived?.Invoke(request));
        hub.On<string>("RemovedFromRoom", reason =>
        {
            lock (gate)
            {
                Volatile.Write(ref room, null);
                desiredRoomCode = null;
                desiredFreeUse = false;
                desiredController = false;
                Volatile.Write(ref matchCounts, EmptyMatchCounts);
            }
            Status = reason;
            Notify();
        });
        hub.Reconnecting += exception =>
        {
            if (!ReferenceEquals(connection, hub)) return Task.CompletedTask;
            Status = ConnectionStatus("Reconnecting", exception);
            Interlocked.Exchange(ref onlineUserCount, -1);
            Diagnostic?.Invoke("Relay connection interrupted; attempting to reconnect.", exception);
            Notify();
            return Task.CompletedTask;
        };
        hub.Reconnected += async connectionId =>
        {
            if (!ReferenceEquals(connection, hub)) return;
            RelaySupportsWizard = true;   // a reconnect may reach an upgraded relay; check again
            Diagnostic?.Invoke($"Relay reconnected with connection ID {connectionId ?? "unknown"}.", null);
            await RefreshOnlineUserCountAsync(hub);
            await RecoverRoomAsync(hub);
            await RecoverLocalPresenceAsync(hub);
        };
        hub.Closed += exception =>
        {
            if (!ReferenceEquals(connection, hub)) return Task.CompletedTask;
            Status = ConnectionStatus("Disconnected", exception);
            Interlocked.Exchange(ref onlineUserCount, -1);
            Volatile.Write(ref room, null);
            Volatile.Write(ref matchCounts, EmptyMatchCounts);
            Diagnostic?.Invoke("Relay connection closed after reconnect attempts were exhausted.", exception);
            Notify();
            return Task.CompletedTask;
        };
        connection = hub;
        try
        {
            await hub.StartAsync();
            await RefreshOnlineUserCountAsync(hub);
            Status = RelayConnectionStatus;
        }
        catch (Exception exception)
        {
            await hub.DisposeAsync();
            if (ReferenceEquals(connection, hub)) connection = null;
            Interlocked.Exchange(ref onlineUserCount, -1);
            Status = ConnectionStatus("Connection failed", exception);
            Diagnostic?.Invoke("Could not connect to the animation relay.", exception);
            Notify();
            throw;
        }
        Notify();
    }

    public async Task<RoomStateDto> CreateRoomAsync(string displayName, IReadOnlyList<string> fingerprints)
    {
        var state = await RequireConnection().InvokeAsync<RoomStateDto>("CreateRoom", displayName);
        lock (gate)
        {
            desiredRoomCode = state.RoomCode;
            desiredDisplayName = CleanDisplayName(displayName);
            // A new room starts you as neither controller nor in FREE USE.
            desiredController = false;
            desiredFreeUse = false;
        }
        UpdateRoom(state);
        await AnnounceWizardAsync(RequireConnection());
        await SetCatalogAsync(fingerprints);
        return state;
    }

    public async Task<RoomStateDto> JoinRoomAsync(string code, string displayName, IReadOnlyList<string> fingerprints)
    {
        var state = await RequireConnection().InvokeAsync<RoomStateDto>("JoinRoom", code, displayName);
        lock (gate)
        {
            desiredRoomCode = state.RoomCode;
            desiredDisplayName = CleanDisplayName(displayName);
            // Joining another room starts you as neither controller nor in FREE USE there.
            desiredController = false;
            desiredFreeUse = false;
        }
        UpdateRoom(state);
        await AnnounceWizardAsync(RequireConnection());
        await SetCatalogAsync(fingerprints);
        return state;
    }

    public async Task SetCatalogAsync(IReadOnlyList<string> fingerprints)
    {
        lock (gate) catalog = fingerprints.Distinct(StringComparer.OrdinalIgnoreCase).Take(1000).ToList();
        if (!IsInRoom) return;
        try
        {
            await RequireConnection().InvokeAsync("SetCatalog", catalog);
            await RefreshMatchCountsAsync();
        }
        catch
        {
            // Catalog matching is optional when connected to an older relay.
        }
    }

    public async Task AddCatalogFingerprintAsync(string fingerprint)
    {
        var clean = CleanFingerprint(fingerprint);
        if (clean.Length != 64) return;

        IReadOnlyList<string> snapshot;
        lock (gate)
        {
            catalog = catalog
                .Append(clean)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(1000)
                .ToList();
            snapshot = catalog;
        }
        if (!IsInRoom) return;

        try
        {
            var count = await RequireConnection().InvokeAsync<int>("AddCatalogFingerprint", clean);
            UpdateMatchCount(clean, count);
        }
        catch
        {
            // Fall back to replacing the catalog when connected to an older relay.
            await SetCatalogAsync(snapshot);
        }
    }

    public async Task<ModTransferSendResult> SendModAsync(
        string modName,
        string packagePath,
        long size,
        string sha256,
        string catalogFingerprint)
    {
        var upload = await RequireConnection().InvokeAsync<TransferUploadDto>(
            "BeginModTransferV2", modName, size, sha256, catalogFingerprint);
        if (string.IsNullOrWhiteSpace(upload.TransferId) || string.IsNullOrWhiteSpace(upload.UploadToken))
            return new ModTransferSendResult(upload.PendingRecipients, upload.AlreadyReceived);
        await using var input = File.OpenRead(packagePath);
        using var content = new StreamContent(input);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"{relayBaseUrl}/transfers/{Uri.EscapeDataString(upload.TransferId)}")
        {
            Content = content
        };
        request.Headers.TryAddWithoutValidation(TransferCapabilityHeader, upload.UploadToken);
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
        {
            NoCache = true,
            NoStore = true
        };
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        return new ModTransferSendResult(upload.PendingRecipients, upload.AlreadyReceived);
    }

    public async Task DownloadModAsync(ModTransferOfferDto offer, string destination)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{relayBaseUrl}/transfers/{Uri.EscapeDataString(offer.TransferId)}");
        request.Headers.TryAddWithoutValidation(TransferCapabilityHeader, offer.DownloadToken);
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
        {
            NoCache = true,
            NoStore = true
        };
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 75L * 1024 * 1024)
            throw new InvalidDataException("The mod exceeds the 75 MB transfer limit.");

        await using var input = await response.Content.ReadAsStreamAsync();
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer);
            if (read == 0) break;
            total += read;
            if (total > 75L * 1024 * 1024) throw new InvalidDataException("The mod exceeds the 75 MB transfer limit.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read));
        }
        await output.FlushAsync();
        if (total != offer.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The downloaded mod failed checksum verification.");
    }

    public Task CompleteModTransferAsync(string transferId) =>
        RequireConnection().InvokeAsync("CompleteModTransfer", transferId);

    public Task DeclineModTransferAsync(string transferId) =>
        RequireConnection().InvokeAsync("DeclineModTransfer", transferId);

    public Task SetOptionSelectionAsync(string modKey, string group, string option) =>
        RequireConnection().InvokeAsync("SetOptionSelection", modKey, group, option);

    public async Task<IReadOnlyList<OptionSelectionDto>> GetOptionSelectionsAsync() =>
        await RequireConnection().InvokeAsync<IReadOnlyList<OptionSelectionDto>>("GetOptionSelections");

    public async Task SetRoleLabelAsync(string modKey, string group, string option, string label)
    {
        try { await RequireConnection().InvokeAsync("SetRoleLabel", modKey, group, option, label); }
        catch { /* Role labels are optional when connected to an older relay. */ }
    }

    /// <summary>Whether the relay passes BypassEmote states on; false once an older relay said no.</summary>
    public bool RelaySupportsBypassState { get; private set; } = true;

    public async Task ShareBypassStateAsync(string liveData)
    {
        try { await RequireConnection().InvokeAsync("ShareBypassState", liveData); }
        catch (HubException exception) when (IsMissingHubMethod(exception)) { RelaySupportsBypassState = false; }
    }

    public async Task SetBodyProfileAsync(string profileJson)
    {
        try { await RequireConnection().InvokeAsync("SetBodyProfile", profileJson); }
        catch { /* Body profiles are optional when connected to an older relay. */ }
    }

    public async Task<IReadOnlyList<BodyProfileDto>> GetBodyProfilesAsync()
    {
        try { return await RequireConnection().InvokeAsync<IReadOnlyList<BodyProfileDto>>("GetBodyProfiles"); }
        catch { return []; }
    }

    public async Task<IReadOnlyList<(string Hash, string Json)>> GetContactMapsAsync(IReadOnlyList<string> hashes)
    {
        try
        {
            var maps = await RequireConnection().InvokeAsync<IReadOnlyList<ContactMapDto>>("GetContactMaps", hashes);
            return maps.Select(map => (map.Hash, map.MapJson)).ToList();
        }
        catch (HubException)
        {
            return [];   // an older relay without contact maps
        }
    }

    public async Task<IReadOnlyList<RoleLabelDto>> GetRoleLabelsAsync()
    {
        try { return await RequireConnection().InvokeAsync<IReadOnlyList<RoleLabelDto>>("GetRoleLabels"); }
        catch { return []; }
    }

    public async Task<IReadOnlyList<CommunityRoleLabelDto>> GetCommunityRoleLabelsAsync(
        IReadOnlyList<string> fingerprints)
    {
        // V2 also returns tags a moderator removed, as empty labels. Relays before 1.0.78 only
        // know the original call.
        try
        {
            return await RequireConnection().InvokeAsync<IReadOnlyList<CommunityRoleLabelDto>>(
                "GetCommunityRoleLabelsV2", fingerprints);
        }
        catch (HubException) { }
        catch { return []; }
        try
        {
            return await RequireConnection().InvokeAsync<IReadOnlyList<CommunityRoleLabelDto>>(
                "GetCommunityRoleLabels", fingerprints);
        }
        catch { return []; }
    }

    public async Task SubmitCommunityRoleLabelAsync(
        string fingerprint, string group, string option, string label, string reporterId,
        string modName, string animationName)
    {
        try
        {
            await RequireConnection().InvokeAsync<CommunityRoleLabelDto?>(
                "SubmitCommunityRoleLabelV2", fingerprint, group, option, label, reporterId,
                modName, animationName);
        }
        catch
        {
            try
            {
                await RequireConnection().InvokeAsync<CommunityRoleLabelDto?>(
                    "SubmitCommunityRoleLabel", fingerprint, group, option, label, reporterId);
            }
            catch { /* Community labels are optional when connected to an older relay. */ }
        }
    }

    public async Task RegisterCommunityRoleMetadataAsync(
        string fingerprint, string group, string option, string modName, string animationName)
    {
        try
        {
            await RequireConnection().InvokeAsync(
                "RegisterCommunityRoleMetadata", fingerprint, group, option, modName, animationName);
        }
        catch { /* Display metadata is optional when connected to an older relay. */ }
    }

    public Task DeclineAnimationSuggestionAsync(string modKey, string suggestedBy) =>
        RequireConnection().InvokeAsync("DeclineAnimationSuggestion", modKey, suggestedBy);

    private async Task RefreshMatchCountsAsync()
    {
        try
        {
            IReadOnlyList<string> requested;
            lock (gate) requested = catalog;
            if (!IsInRoom || connection?.State != HubConnectionState.Connected) return;
            var counts = await connection.InvokeAsync<Dictionary<string, int>>("GetMatchCounts", requested);
            Volatile.Write(ref matchCounts,
                new Dictionary<string, int>(counts, StringComparer.OrdinalIgnoreCase));
            Notify();
        }
        catch
        {
            // Older relays do not expose private catalog matching; synchronization still works.
        }
    }

    private async Task RefreshMatchCountAsync(string fingerprint)
    {
        try
        {
            var clean = CleanFingerprint(fingerprint);
            IReadOnlyList<string> requested;
            lock (gate)
                requested = catalog.Contains(clean, StringComparer.OrdinalIgnoreCase) ? [clean] : [];
            if (requested.Count == 0 || !IsInRoom || connection?.State != HubConnectionState.Connected) return;
            var counts = await connection.InvokeAsync<Dictionary<string, int>>("GetMatchCounts", requested);
            if (counts.TryGetValue(clean, out var count)) UpdateMatchCount(clean, count);
        }
        catch
        {
            // Incremental catalog updates are optional when connected to an older relay.
        }
    }

    private void UpdateMatchCount(string fingerprint, int count)
    {
        lock (gate)
        {
            var updated = new Dictionary<string, int>(matchCounts, StringComparer.OrdinalIgnoreCase)
            {
                [fingerprint] = count
            };
            Volatile.Write(ref matchCounts, updated);
        }
        Notify();
    }

    public async Task LeaveRoomAsync()
    {
        lock (gate)
        {
            desiredRoomCode = null;
            desiredFreeUse = false;
            desiredController = false;
        }
        if (connection?.State == HubConnectionState.Connected) await connection.InvokeAsync("LeaveRoom");
        Volatile.Write(ref room, null);
        Volatile.Write(ref matchCounts, EmptyMatchCounts);
        Notify();
    }

    public async Task SetReadyAsync(string modKey)
    {
        var state = await RequireConnection().InvokeAsync<RoomStateDto>("SetReady", modKey);
        UpdateRoom(state);
    }

    /// <summary>False once the relay turns out to predate preloading; the room then starts as soon
    /// as everyone is ready, as before.</summary>
    public bool RelaySupportsPreload { get; private set; } = true;

    /// <summary>Tell the room which animation file this player will play, then ready up.</summary>
    public async Task ReadyWithAssetAsync(string modKey, string assetPath)
    {
        await SetAnimationAssetAsync(assetPath);
        await SetReadyAsync(modKey);
    }

    /// <summary>Announce the animation file this player is about to play, before SetReady.</summary>
    public async Task SetAnimationAssetAsync(string gamePath)
    {
        if (!RelaySupportsPreload) return;
        try
        {
            UpdateRoom(await RequireConnection().InvokeAsync<RoomStateDto>("SetAnimationAsset", gamePath));
        }
        catch (HubException exception) when (exception.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            RelaySupportsPreload = false;
        }
    }

    /// <summary>Tell the room this player has everyone else's animation files.</summary>
    public async Task SetAssetsReadyAsync(bool ready)
    {
        if (!RelaySupportsPreload) return;
        try
        {
            UpdateRoom(await RequireConnection().InvokeAsync<RoomStateDto>("SetAssetsReady", ready));
        }
        catch (HubException exception) when (exception.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            RelaySupportsPreload = false;
        }
    }

    public async Task SetLocalPresenceAsync(string scope, string displayName, uint homeWorldId)
    {
        var cleanScope = CleanLocalScope(scope);
        var cleanName = CleanDisplayName(displayName);
        lock (gate)
        {
            desiredLocalScope = cleanScope;
            desiredDisplayName = cleanName;
            desiredHomeWorldId = homeWorldId;
        }
        if (cleanScope.Length == 0 || !IsConnected) return;
        await RequireConnection().InvokeAsync("SetLocalPresence", cleanScope, cleanName, homeWorldId);
    }

    public async Task<LocalAnimationSignalDto> BroadcastLocalAnimationAsync(
        string fingerprint,
        uint emoteId,
        int delayMilliseconds = 350)
    {
        var clean = CleanFingerprint(fingerprint);
        if (clean.Length != 64)
            throw new InvalidOperationException("A valid local animation fingerprint is required.");
        return await RequireConnection().InvokeAsync<LocalAnimationSignalDto>(
            "BroadcastLocalAnimation", clean, emoteId, Math.Clamp(delayMilliseconds, 100, 3000));
    }

    public async Task SetFreeUseAsync(bool enabled)
    {
        RoomStateDto state;
        try
        {
            state = await RequireConnection().InvokeAsync<RoomStateDto>("SetFreeUse", enabled);
        }
        catch (HubException exception) when (IsMissingHubMethod(exception))
        {
            throw new InvalidOperationException("The connected relay does not support FREE USE yet.", exception);
        }
        lock (gate) desiredFreeUse = enabled;
        UpdateRoom(state);
    }

    public async Task DirectFreeUseAsync(string targetConnectionId, FreeUseDirectionRequest request)
    {
        try
        {
            await RequireConnection().InvokeAsync("DirectFreeUse", targetConnectionId, request);
        }
        catch (HubException exception)
        {
            throw new InvalidOperationException(RelayMessage(exception), exception);
        }
    }

    // ---- Synastry Wizard ---------------------------------------------------------------------

    /// <summary>False once the relay turns out to predate the Synastry Wizard (controller, picks,
    /// requests and naming who's missing an animation). Checked again on the next connection.</summary>
    public bool RelaySupportsWizard { get; private set; } = true;

    /// <summary>Whether this connection tells rooms it has the Synastry Wizard. Off for the test
    /// partner's connection, which can't act on picks or requests.</summary>
    public bool AnnouncesWizard { get; init; } = true;

    /// <summary>Tells the room this client has the Synastry Wizard, so picks and requests reach it.</summary>
    private async Task AnnounceWizardAsync(HubConnection hub)
    {
        if (!AnnouncesWizard || !RelaySupportsWizard) return;
        try
        {
            UpdateRoom(await hub.InvokeAsync<RoomStateDto>("SetWizardSupport"));
        }
        catch (HubException exception) when (IsMissingHubMethod(exception))
        {
            RelaySupportsWizard = false;
        }
        catch (Exception exception)
        {
            Diagnostic?.Invoke("Could not tell the room this client has the Synastry Wizard.", exception);
        }
    }

    public async Task SetControllerAsync(bool enabled)
    {
        RoomStateDto state;
        try
        {
            state = await RequireConnection().InvokeAsync<RoomStateDto>("SetController", enabled);
        }
        catch (HubException exception) when (IsMissingHubMethod(exception))
        {
            RelaySupportsWizard = false;
            throw new InvalidOperationException("The relay doesn't support choosing for the room yet.", exception);
        }
        catch (HubException exception)
        {
            throw new InvalidOperationException(RelayMessage(exception), exception);
        }
        lock (gate) desiredController = enabled;
        UpdateRoom(state);
    }

    public async Task SendWizardPlanAsync(string targetConnectionId, FreeUseDirectionRequest request)
    {
        try
        {
            await RequireConnection().InvokeAsync("SendWizardPlan", targetConnectionId, request);
        }
        catch (HubException exception) when (IsMissingHubMethod(exception))
        {
            RelaySupportsWizard = false;
            throw new InvalidOperationException("The relay doesn't support choosing for the room yet.", exception);
        }
        catch (HubException exception)
        {
            throw new InvalidOperationException(RelayMessage(exception), exception);
        }
    }

    public async Task SendWizardRequestAsync(string targetConnectionId, string kind)
    {
        try
        {
            await RequireConnection().InvokeAsync("SendWizardRequest", targetConnectionId, kind);
        }
        catch (HubException exception) when (IsMissingHubMethod(exception))
        {
            RelaySupportsWizard = false;
            throw new InvalidOperationException("The relay doesn't support wizard requests yet.", exception);
        }
        catch (HubException exception)
        {
            throw new InvalidOperationException(RelayMessage(exception), exception);
        }
    }

    /// <summary>Connection ids of the other members missing an animation you have, or null when the
    /// relay can't say (an older relay, or not connected).</summary>
    public async Task<IReadOnlyList<string>?> GetMissingMembersAsync(string fingerprint)
    {
        if (!RelaySupportsWizard || !IsInRoom || connection?.State != HubConnectionState.Connected) return null;
        try
        {
            return await connection.InvokeAsync<List<string>>("GetMissingMembers", CleanFingerprint(fingerprint));
        }
        catch (HubException exception) when (IsMissingHubMethod(exception))
        {
            RelaySupportsWizard = false;
            return null;
        }
        catch
        {
            return null;
        }
    }

    // SignalR wraps a relay refusal as "An unexpected error occurred invoking ... HubException: reason".
    private static string RelayMessage(HubException exception)
    {
        const string marker = "HubException: ";
        var index = exception.Message.LastIndexOf(marker, StringComparison.Ordinal);
        return index >= 0 ? exception.Message[(index + marker.Length)..] : exception.Message;
    }

    public async Task CancelReadyAsync()
    {
        var state = await RequireConnection().InvokeAsync<RoomStateDto>("CancelReady");
        UpdateRoom(state);
    }

    public async Task ForceStartAsync()
    {
        var state = await RequireConnection().InvokeAsync<RoomStateDto>("ForceStart");
        UpdateRoom(state);
    }

    public async Task RemoveMemberAsync(string connectionId)
    {
        var state = await RequireConnection().InvokeAsync<RoomStateDto>("RemoveMember", connectionId);
        UpdateRoom(state);
    }

    public async Task DisconnectAsync()
    {
        var hub = connection;
        connection = null;
        lock (gate)
        {
            desiredRoomCode = null;
            desiredFreeUse = false;
            desiredController = false;
        }
        Volatile.Write(ref room, null);
        Volatile.Write(ref matchCounts, EmptyMatchCounts);
        Interlocked.Exchange(ref onlineUserCount, -1);
        if (hub is not null)
        {
            try { await hub.StopAsync(); } catch { }
            await hub.DisposeAsync();
        }
        Status = "Disconnected";
        Notify();
    }

    private HubConnection RequireConnection() => connection?.State == HubConnectionState.Connected
        ? connection
        : throw new InvalidOperationException("The relay is not connected.");

    private void UpdateRoom(RoomStateDto state)
    {
        Volatile.Write(ref room, state);
        // Follow changes others make to your role (a host taking over), so a reconnect only resumes
        // choosing for the room if you still were when the link dropped.
        if (connection?.ConnectionId is { } me && state.Members.FirstOrDefault(member => member.ConnectionId == me) is { } self)
            lock (gate) desiredController = self.Controller;
        Status = $"Room {state.RoomCode}";
        Notify();
    }

    private async Task RecoverRoomAsync(HubConnection hub)
    {
        string? code;
        string displayName;
        IReadOnlyList<string> fingerprints;
        bool freeUse;
        bool controller;
        lock (gate)
        {
            Volatile.Write(ref room, null);
            Volatile.Write(ref matchCounts, EmptyMatchCounts);
            code = desiredRoomCode;
            displayName = desiredDisplayName;
            fingerprints = catalog;
            freeUse = desiredFreeUse;
            controller = desiredController;
        }

        if (code is null)
        {
            Status = RelayConnectionStatus;
            Notify();
            return;
        }

        Status = $"Reconnected; rejoining room {code}...";
        Notify();
        try
        {
            var state = await hub.InvokeAsync<RoomStateDto>("JoinRoom", code, displayName);
            if (!ReferenceEquals(connection, hub)) return;
            UpdateRoom(state);
            await AnnounceWizardAsync(hub);
            await hub.InvokeAsync("SetCatalog", fingerprints);
            // The relay only tells the others; fetch this side's counts again too.
            await RefreshMatchCountsAsync();
            if (freeUse) UpdateRoom(await hub.InvokeAsync<RoomStateDto>("SetFreeUse", true));
            if (controller)
            {
                // Choosing for the room again; someone may have taken over meanwhile, which is fine.
                try { UpdateRoom(await hub.InvokeAsync<RoomStateDto>("SetController", true)); }
                catch (Exception exception)
                {
                    lock (gate) desiredController = false;
                    Diagnostic?.Invoke("Could not choose for the room again after reconnecting.", exception);
                }
            }
            Diagnostic?.Invoke($"Automatically rejoined room {code} after reconnecting.", null);
        }
        catch (Exception exception)
        {
            if (!ReferenceEquals(connection, hub)) return;
            lock (gate)
            {
                desiredRoomCode = null;
                desiredFreeUse = false;
                desiredController = false;
            }
            Status = $"Reconnected, but room {code} could not be rejoined: {exception.GetBaseException().Message}";
            Diagnostic?.Invoke($"Could not automatically rejoin room {code}.", exception);
            Notify();
        }
    }

    private async Task RecoverLocalPresenceAsync(HubConnection hub)
    {
        string scope;
        string displayName;
        uint homeWorldId;
        lock (gate)
        {
            scope = desiredLocalScope;
            displayName = desiredDisplayName;
            homeWorldId = desiredHomeWorldId;
        }
        if (scope.Length == 0) return;
        try
        {
            await hub.InvokeAsync("SetLocalPresence", scope, displayName, homeWorldId);
        }
        catch (Exception exception)
        {
            Diagnostic?.Invoke("The connected relay does not support local animation presence.", exception);
        }
    }

    private static bool IsMissingHubMethod(HubException exception) =>
        exception.Message.Contains("Unknown hub method", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase);

    private static string ConnectionStatus(string prefix, Exception? exception) => exception is null
        ? prefix
        : $"{prefix}: {exception.GetBaseException().Message}";

    private static string CleanDisplayName(string value) =>
        string.IsNullOrWhiteSpace(value) ? "Player" : value.Trim();

    private static string CleanFingerprint(string value) =>
        new(value.Where(Uri.IsHexDigit).Take(64).Select(char.ToUpperInvariant).ToArray());

    private static string CleanLocalScope(string value) =>
        new(value.Where(character => char.IsLetterOrDigit(character) || character is ':' or '-' or '_')
            .Take(80).ToArray());

    private async Task RefreshOnlineUserCountAsync(HubConnection hub)
    {
        try
        {
            UpdateOnlineUserCount(await hub.InvokeAsync<int>("GetOnlineUserCount"));
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref onlineUserCount, -1);
            Diagnostic?.Invoke("The connected relay does not expose an online-user count.", exception);
        }
    }

    private void UpdateOnlineUserCount(int count)
    {
        Interlocked.Exchange(ref onlineUserCount, Math.Max(0, count));
        if (IsConnected && !IsInRoom) Status = RelayConnectionStatus;
        Notify();
    }

    private void Notify() => StateChanged?.Invoke();
    public async ValueTask DisposeAsync() => await DisconnectAsync();
}

public sealed record RoomStateDto(string RoomCode, IReadOnlyList<RoomMemberDto> Members);
public sealed record RoomMemberDto(
    string ConnectionId,
    string DisplayName,
    bool IsLeader,
    bool Ready,
    string ModKey,
    bool FreeUse = false,
    string AssetPath = "",
    bool AssetsReady = false,
    bool WaitsForAssets = false,
    bool Controller = false,
    bool Wizard = false);
/// <summary>A Synastry Wizard request between members: Kind is "swap" or "lineup".</summary>
public sealed record WizardRequestDto(string Kind, string FromConnectionId, string FromName);
public sealed record FreeUseDirectionRequest(
    string Fingerprint,
    string ModKey,
    string ModName,
    string Trigger,
    Dictionary<string, List<string>> Options);
public sealed record FreeUseDirectiveDto(
    string DirectedBy,
    string Fingerprint,
    string ModKey,
    string ModName,
    string Trigger,
    Dictionary<string, List<string>> Options);
public sealed record TransferUploadDto(
    string TransferId,
    string UploadToken,
    int PendingRecipients = 0,
    int AlreadyReceived = 0);
public sealed record ModTransferOfferDto(string TransferId, string ModName, string SenderName, long Size,
    string Sha256, string DownloadToken, DateTimeOffset ExpiresAt, string CatalogFingerprint = "");
public sealed record ModTransferSendResult(int PendingRecipients, int AlreadyReceived);
public sealed record OptionSelectionDto(string MemberName, string ModKey, string Group, string Option);
public sealed record ContactMapDto(string Hash, string MapJson);
public sealed record BodyProfileDto(string ConnectionId, string DisplayName, string ProfileJson);
public sealed record BypassStateDto(string ConnectionId, string DisplayName, string LiveData);
public sealed record RoleLabelDto(string MemberName, string ModKey, string Group, string Option, string Label);
/// <summary>A community tag. Revision counts moderator actions on it; 0 means players chose it.</summary>
public sealed record CommunityRoleLabelDto(string Fingerprint, string Group, string Option, string Label, int Revision = 0);
public sealed record AnimationSuggestionDeclinedDto(string DeclinedBy, string SuggestedBy, string ModKey);
public sealed record PlaySignalDto(
    string ModKey,
    long StartUnixMilliseconds,
    string SequenceId,
    int DelayMilliseconds = 0);
public sealed record LocalAnimationSignalDto(
    string SenderName,
    uint SenderHomeWorldId,
    string Fingerprint,
    uint EmoteId,
    long StartUnixMilliseconds,
    string SequenceId,
    int DelayMilliseconds);
