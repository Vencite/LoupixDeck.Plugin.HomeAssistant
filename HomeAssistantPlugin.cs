using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using LoupixDeck.Plugin.HomeAssistant.Commands;
using LoupixDeck.Plugin.HomeAssistant.HomeAssistant;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.HomeAssistant;

/// <summary>
/// Entry point of the Home Assistant plugin. Owns the plugin lifecycle, the connection
/// settings page and the single active <see cref="HomeAssistantClient"/> plus its
/// <see cref="EntityStore"/>.
/// </summary>
public sealed class HomeAssistantPlugin : LoupixPlugin, IPluginSettingsPage, IMenuContributor
{
    private const string UrlSettingKey = "url";
    private const string TokenSettingKey = "accessToken";
    private const string DefaultUrl = "http://homeassistant.local:8123";

    private static readonly TimeSpan InitialRetryMinDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InitialRetryMaxDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TestConnectionTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EntityRefreshDebounce = TimeSpan.FromMilliseconds(150);

    private static readonly string[] EntityCommandNames =
    [
        CustomButtonCommand.Name,
        ToggleEntityCommand.Name,
        TurnOnEntityCommand.Name,
        TurnOffEntityCommand.Name,
        ActivateSceneCommand.Name,
        RunScriptCommand.Name,
        PressButtonCommand.Name,
        ShowEntityCommand.Name,
        EntityServiceCommand.Name,
        IncreaseTemperatureCommand.Name,
        DecreaseTemperatureCommand.Name,
        OpenEntityControlsCommand.Name,
        ConnectionStatusCommand.Name
    ];

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateSync = new();
    private readonly CancellationTokenSource _lifetime = new();

    private IPluginHost? _host;
    private HomeAssistantCommandAccess? _commandAccess;
    private HomeAssistantClient? _client;
    private EntityStore? _store;
    private CancellationTokenSource? _session;
    private HomeAssistantConnectionSettings? _desired;
    private Task _lifecycle = Task.CompletedTask;
    private long _generation;
    private readonly HashSet<string> _pendingRefresh = new(StringComparer.Ordinal);
    private bool _refreshScheduled;
    private bool _shuttingDown;

    private IReadOnlyList<PluginSettingAction>? _settingsActions;

    public override PluginMetadata Metadata { get; } = new()
    {
        Id = "homeassistant",
        Name = "Home Assistant",
        Version = new Version(1, 0, 0),
        SdkVersion = SdkInfo.Version,
        Author = "Vencite",
        Description = "Control Home Assistant entities directly from LoupixDeck.",
        Icon = ReadPluginIcon()
    };

    private static byte[]? ReadPluginIcon()
    {
        using Stream? stream = typeof(HomeAssistantPlugin).Assembly.GetManifestResourceStream(
            "LoupixDeck.Plugin.HomeAssistant.icon.png");
        if (stream is null) return null;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    // ───────── IPluginSettingsPage ─────────

    public IReadOnlyList<PluginSettingDescriptor> SettingsSchema =>
    [
        new PluginSettingDescriptor
        {
            Key = "connectionStatus", Kind = PluginSettingKind.Heading,
            Label = GetConnectionStatus() ?? "Connected",
            Status = GetConnectionStatus() is null ? PluginSettingStatus.Ok : PluginSettingStatus.Warning
        },
        new PluginSettingDescriptor
        {
            Key = UrlSettingKey,
            Label = "Home Assistant URL",
            Kind = PluginSettingKind.Text,
            DefaultValue = DefaultUrl,
            Description = "Base URL of your Home Assistant instance, for example http://homeassistant.local:8123"
        },
        new PluginSettingDescriptor
        {
            Key = TokenSettingKey,
            Label = "Long-Lived Access Token",
            Kind = PluginSettingKind.Password,
            DefaultValue = string.Empty,
            Description = "Home Assistant long-lived access token (Profile → Security → Long-lived access tokens)."
        }
    ];

    public IReadOnlyList<PluginSettingAction> SettingsActions => _settingsActions ??=
    [
        new PluginSettingAction { Label = "Test Connection", Invoke = TestConnectionAsync },
        new PluginSettingAction { Label = "Connection Status", Invoke = () => Task.FromResult(GetConnectionStatus() ?? "Connected") }
    ];

    /// <summary>
    /// The host has already written the form values into <see cref="IPluginSettings"/> and saved
    /// them, so this only has to schedule the cancellable async reconfiguration.
    /// </summary>
    public void OnSettingsSaved() =>
        ScheduleSession(ReadConnectionSettings(), "Settings changed; reconnecting.");

    // ───────── lifecycle ─────────

    public override void Initialize(IPluginHost host)
    {
        _host = host;
        ScheduleSession(ReadConnectionSettings(), null);
    }

    /// <summary>
    /// The SDK contract is synchronous. All owned work is cancelled cooperatively and then awaited
    /// by <see cref="ShutdownCoreAsync"/>, so the host never gets an exception out of shutting a
    /// lifecycle down — neither a cancellation nor an <see cref="AggregateException"/>.
    /// </summary>
    public override void Shutdown()
    {
        try
        {
            ShutdownCoreAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            // Last-resort guard: a failing shutdown must not escape into the host.
            _host?.Logger.Warn($"Home Assistant shutdown failed ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Owns the shutdown order: stop accepting sessions, cancel the lifetime and session, await the
    /// owned lifecycle, stop the published runtime and only then dispose the cancellation sources.
    /// The wait is bounded, and nothing is disposed while the lifecycle may still be running.
    /// </summary>
    private async Task ShutdownCoreAsync()
    {
        CancellationTokenSource? session;
        Task lifecycle;
        lock (_stateSync)
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            session = _session;
            lifecycle = _lifecycle;
        }

        // Cancelled outside the lock: cancellation callbacks may run synchronously.
        _lifetime.Cancel();
        session?.Cancel();

        using var budget = new CancellationTokenSource(ShutdownTimeout);
        try
        {
            await lifecycle.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected while shutting down, unless our own budget is what elapsed.
            if (budget.IsCancellationRequested)
            {
                // The lifecycle still owns the cancellation sources and the runtime, so it is left
                // untouched: no concurrent cleanup, no disposal of resources still in use, and a
                // late publish stays rejected because the plugin is already marked as shutting down.
                _host?.Logger.Warn("Home Assistant connection lifecycle did not stop within the shutdown timeout.");
                return;
            }
        }
        catch (Exception ex)
        {
            // An owned lifecycle that faulted while shutting down is still a stopped lifecycle.
            _host?.Logger.Warn($"Home Assistant connection lifecycle ended with an error ({ex.GetType().Name}).");
        }

        await StopRuntimeAsync().ConfigureAwait(false);

        session?.Dispose();
        _lifetime.Dispose();
        _host?.Logger.Info("Home Assistant runtime stopped.");
    }

    public override IEnumerable<IPluginCommand> GetCommands()
    {
        var access = _commandAccess ??= new HomeAssistantCommandAccess(GetClient, FindEntity, GetConnectionStatus, GetLastEntityUpdate);
        return
        [
            new CustomButtonCommand(access, () =>
            {
                EntityStore? store;
                lock (_stateSync) store = _store;
                if (store is null) return [];
                var metadata = store.MenuMetadata;
                return EntityMenu.Visible(store.GetSnapshot(), metadata).Select(state => WithIcons(state, metadata));
            }),
            new ToggleEntityCommand(access),
            new TurnOnEntityCommand(access),
            new TurnOffEntityCommand(access),
            new ActivateSceneCommand(access),
            new RunScriptCommand(access),
            new PressButtonCommand(access),
            new ShowEntityCommand(access),
            new CallServiceCommand(access),
            new EntityServiceCommand(access),
            new BrightnessCommand(access),
            new IncreaseTemperatureCommand(access),
            new DecreaseTemperatureCommand(access),
            new OpenEntityControlsCommand(access, GetCommands),
            new ConnectionStatusCommand(access, RefreshFromHomeAssistantAsync)
        ];
    }

    public override IReadOnlyList<CommandGroupDescriptor> GetCommandGroups() =>
    [
        new CommandGroupDescriptor
        {
            Group = "Home Assistant",
            Description = "Home Assistant control",
            Section = CommandGroupSection.Plugins
        }
    ];

    // ───────── IMenuContributor — dynamic entity submenus ─────────

    /// <summary>
    /// Builds the entity submenus from the current cache. Reads only the in-memory snapshot, so the
    /// host's menu timeout is never at risk; a disconnected plugin shows a placeholder instead.
    /// </summary>
    public Task<IReadOnlyList<MenuNode>> GetMenuNodes(ButtonTargets target)
    {
        EntityStore? store;
        lock (_stateSync) store = _store;

        IReadOnlyList<MenuNode> children = store is null || !store.IsInitialized
            ? [new MenuNode { Name = "Not connected" }]
            : EntityMenu.Build(store.GetSnapshot(), store.MenuMetadata);

        if (target.HasFlag(ButtonTargets.TouchButton))
            children = [new MenuNode { Name = "Custom button", CommandName = CustomButtonCommand.Name }, ..children];

        return Task.FromResult<IReadOnlyList<MenuNode>>(
            [new MenuNode { Name = "Home Assistant", Children =
                [new MenuNode { Name = "Connection status", CommandName = ConnectionStatusCommand.Name }, ..children] }]);
    }

    // ───────── runtime access ─────────

    private HomeAssistantClient? GetClient()
    {
        lock (_stateSync) return _client;
    }

    private DateTimeOffset? GetLastEntityUpdate()
    {
        lock (_stateSync) return _store?.LastUpdatedAt;
    }

    private async Task RefreshFromHomeAssistantAsync()
    {
        try
        {
            // LoupixDeck restores the pressed button's cached bitmap after its 100 ms touch flash.
            // Allow for the device draw as well before a refresh can replace/dispose that bitmap.
            await Task.Delay(500, _lifetime.Token).ConfigureAwait(false);
            EntityStore? store;
            lock (_stateSync) store = _store;
            if (store is null || GetConnectionStatus() is not null) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await store.RefreshAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        { _host?.Logger.Warn("Home Assistant refresh timed out."); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _host?.Logger.Warn($"Home Assistant refresh failed ({ex.GetType().Name})."); }
    }

    private HomeAssistantState? FindEntity(string entityId)
    {
        EntityStore? store;
        lock (_stateSync) store = _store;
        if (store is null || !store.TryGet(entityId, out HomeAssistantState? state) || state is null) return null;
        return WithIcons(state, store.MenuMetadata);
    }

    private static HomeAssistantState WithIcons(HomeAssistantState state, HomeAssistantMenuMetadata metadata)
    {
        metadata.Entities.TryGetValue(state.EntityId, out var info);
        return state with { RegistryIcon = info?.Icon, FrontendIcon = metadata.IconFor(state, info) };
    }

    /// <summary>
    /// Pushes a refresh to the entity commands after an accepted live change. The first event of a
    /// burst starts a fixed coalescing window. Later changes join the same batch without delaying
    /// it, so continuous traffic cannot starve refreshes. Polling remains a safety net.
    /// </summary>
    private void OnEntityChanged(object? sender, HomeAssistantStateChangedEvent change)
    {
        string domain = (change.NewState ?? change.OldState)?.Domain ?? change.EntityId.Split('.')[0];
        lock (_stateSync)
        {
            if (_shuttingDown) return;
            _pendingRefresh.Add(CustomButtonCommand.Name);
            _pendingRefresh.Add(ShowEntityCommand.Name);
            _pendingRefresh.Add(ConnectionStatusCommand.Name);
            _pendingRefresh.Add(EntityServiceCommand.Name);
            _pendingRefresh.Add(OpenEntityControlsCommand.Name);
            if (domain == "climate")
            {
                _pendingRefresh.Add(IncreaseTemperatureCommand.Name);
                _pendingRefresh.Add(DecreaseTemperatureCommand.Name);
            }
            string? dedicated = domain switch
            {
                "scene" => ActivateSceneCommand.Name, "script" => RunScriptCommand.Name,
                "button" => PressButtonCommand.Name, _ => null
            };
            if (dedicated is not null) _pendingRefresh.Add(dedicated);
            else
            {
                _pendingRefresh.Add(ToggleEntityCommand.Name);
                _pendingRefresh.Add(TurnOnEntityCommand.Name);
                _pendingRefresh.Add(TurnOffEntityCommand.Name);
            }
            if (domain == "light") _pendingRefresh.Add(BrightnessCommand.Name);
            if (_refreshScheduled) return;
            _refreshScheduled = true;
        }
        _ = FlushRefreshAsync();
    }

    private async Task FlushRefreshAsync()
    {
        try
        {
            await Task.Delay(EntityRefreshDebounce, _lifetime.Token).ConfigureAwait(false);
            string[] commands;
            lock (_stateSync)
            {
                commands = _pendingRefresh.ToArray();
                _pendingRefresh.Clear();
                _refreshScheduled = false;
                if (_shuttingDown) return;
            }
            _host?.RefreshButtonStates(CustomButtonCommand.Name);
            foreach (string command in commands) _host?.RequestButtonRefresh(command);
            _commandAccess?.NotifyChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _host?.Logger.Warn($"Button refresh failed ({ex.GetType().Name})."); }
    }

    private void OnStoreSynchronized(object? sender, EventArgs args) => RefreshEntityButtons();
    private void OnConnectionStateChanged(object? sender, EventArgs args) => RefreshEntityButtons();

    private string? GetConnectionStatus()
    {
        lock (_stateSync)
        {
            if (_shuttingDown) return "Offline";
            if (_client is null) return _session is null ? "Offline" : "Connecting";
            return _client.State switch
            {
                HomeAssistantConnectionState.Connected => _store?.IsInitialized == true ? null : "No state",
                HomeAssistantConnectionState.Reconnecting => "Reconnecting",
                HomeAssistantConnectionState.Connecting => "Connecting",
                _ => "Offline"
            };
        }
    }

    public override IEnumerable<DialPresetDescriptor> GetDialPresets()
    {
        EntityStore? store;
        lock (_stateSync) store = _store;
        return (store?.GetSnapshot() ?? []).Where(entity => EntityCapabilities.Brightness(entity) &&
            (!store!.MenuMetadata.Entities.TryGetValue(entity.EntityId, out var info) ||
             !(info.Hidden || info.Disabled || info.Auxiliary))).Select(entity =>
            new DialPresetDescriptor
            {
                Id = $"brightness:{entity.EntityId}", Name = $"{entity.FriendlyName} · Brightness",
                Actions = Enum.GetValues<RotaryAction>().ToDictionary(action => action, _ => new MenuCommandRef
                {
                    CommandName = BrightnessCommand.Name,
                    Parameters = new Dictionary<string, string> { ["EntityId"] = entity.EntityId }
                })
            }).ToArray();
    }

    private void RefreshEntityButtons()
    {
        IPluginHost? host = _host;
        if (host is null || _shuttingDown) return;
        host.RequestMenuRefresh();
        host.RequestSettingsRefresh();
        host.RefreshButtonStates(CustomButtonCommand.Name);
        foreach (string commandName in EntityCommandNames)
            host.RequestButtonRefresh(commandName);
        host.RequestButtonRefresh(BrightnessCommand.Name);
        _commandAccess?.NotifyChanged();
    }

    // ───────── settings ─────────

    private HomeAssistantConnectionSettings ReadConnectionSettings()
    {
        IPluginSettings? settings = _host?.Settings;
        string url = (settings?.Get(UrlSettingKey, DefaultUrl) ?? DefaultUrl).Trim();
        string token = (settings?.Get(TokenSettingKey, string.Empty) ?? string.Empty).Trim();
        return new HomeAssistantConnectionSettings(url, token);
    }

    /// <summary>
    /// Replaces the current session: the newest settings win, any pending attempt is cancelled and
    /// an unchanged configuration is left alone. Returns immediately; the work runs on the owned
    /// lifecycle task.
    /// </summary>
    private void ScheduleSession(HomeAssistantConnectionSettings settings, string? reason)
    {
        Task previous;
        lock (_stateSync)
        {
            if (_shuttingDown) return;
            if (_session is not null && settings == _desired) return;

            CancellationTokenSource? replaced = _session;
            replaced?.Cancel();
            CancellationTokenSource session = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            long generation = ++_generation;
            _session = session;
            _desired = settings;
            previous = _lifecycle;
            _lifecycle = RunSessionAsync(previous, replaced, session.Token, generation, settings);
        }

        if (reason is not null) _host?.Logger.Info(reason);
    }

    /// <summary>
    /// One reconfiguration step: stop the previous runtime, then connect and publish the new one.
    /// Steps are serialized, so an older save can never publish a runtime after a newer one.
    /// </summary>
    private async Task RunSessionAsync(Task previous, CancellationTokenSource? replaced, CancellationToken cancellationToken,
        long generation, HomeAssistantConnectionSettings settings)
    {
        bool published = false;
        try
        {
            await previous.ConfigureAwait(false);
            await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await StopRuntimeAsync().ConfigureAwait(false);
                if (IsSuperseded(generation, cancellationToken)) return;

                if (!settings.IsComplete)
                {
                    _host?.Logger.Info("Home Assistant is not configured.");
                    return;
                }

                published = await StartRuntimeAsync(settings, generation, cancellationToken).ConfigureAwait(false);
            }
            finally { _lifecycleGate.Release(); }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer settings or by shutdown; nothing to report.
        }
        catch (Exception ex)
        {
            _host?.Logger.Error("Home Assistant connection lifecycle failed.", ex);
        }
        finally
        {
            lock (_stateSync)
            {
                // An attempt that did not publish a runtime leaves no active session, so saving the
                // same settings again is allowed to retry.
                if (_generation == generation && !published) _session = null;
            }

            // Safe here: the successor task is chained after this one, so nothing uses the
            // replaced token any more.
            replaced?.Dispose();
            RefreshEntityButtons();
        }
    }

    /// <summary>
    /// Connects a client and initializes a store for it. The store is published only after its
    /// initialization succeeded and only while this attempt is still the current one. Returns
    /// whether a runtime was published.
    /// </summary>
    private async Task<bool> StartRuntimeAsync(HomeAssistantConnectionSettings settings, long generation,
        CancellationToken cancellationToken)
    {
        IPluginLogger logger = _host!.Logger;
        var client = new HomeAssistantClient(logger);

        try
        {
            await ConnectInitialAsync(client, settings, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (IsSuperseded(generation, cancellationToken))
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return false;
        }

        var store = new EntityStore(client, logger);
        store.EntityChanged += OnEntityChanged;
        store.Synchronized += OnStoreSynchronized;
        try
        {
            await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            store.EntityChanged -= OnEntityChanged;
            store.Synchronized -= OnStoreSynchronized;
            await store.DisposeAsync().ConfigureAwait(false);
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        // The supersede check and the publish share one lock acquisition, so a shutdown that starts
        // in between cannot leave a runtime behind: either the runtime is published first and the
        // shutdown finds it, or the shutdown wins and the runtime is discarded here.
        bool superseded;
        lock (_stateSync)
        {
            superseded = IsSupersededLocked(generation, cancellationToken);
            if (!superseded)
            {
                _client = client;
                _store = store;
            }
        }

        if (superseded)
        {
            store.EntityChanged -= OnEntityChanged;
            store.Synchronized -= OnStoreSynchronized;
            await store.DisposeAsync().ConfigureAwait(false);
            await client.DisposeAsync().ConfigureAwait(false);
            return false;
        }

        client.ConnectionStateChanged += OnConnectionStateChanged;
        RefreshEntityButtons();
        logger.Info($"Entity store initialized with {store.Count} entities.");
        return true;
    }

    /// <summary>
    /// Establishes the very first connection. <see cref="HomeAssistantClient"/> reconnects only
    /// after a connection was established once, so transient startup failures are retried here with
    /// a bounded backoff. Authorization failures and unusable settings stop the retry instead.
    /// </summary>
    private async Task ConnectInitialAsync(HomeAssistantClient client, HomeAssistantConnectionSettings settings,
        CancellationToken cancellationToken)
    {
        TimeSpan delay = InitialRetryMinDelay;
        while (true)
        {
            try
            {
                await client.ConnectAsync(settings.Url, settings.AccessToken, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HomeAssistantAuthenticationException)
            {
                _host?.Logger.Warn("Home Assistant authentication failed. Check the access token in the plugin settings.");
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _host?.Logger.Warn($"Initial connection to Home Assistant failed ({ex.GetType().Name}); retrying in {delay.TotalSeconds:0}s.");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(InitialRetryMaxDelay.Ticks, delay.Ticks * 2));
            }
        }
    }

    /// <summary>Tears the active runtime down. Safe to call repeatedly and for partial sessions.</summary>
    private async Task StopRuntimeAsync()
    {
        EntityStore? store;
        HomeAssistantClient? client;
        lock (_stateSync)
        {
            store = _store;
            client = _client;
            _store = null;
            _client = null;
        }

        RefreshEntityButtons();

        if (store is not null)
        {
            store.EntityChanged -= OnEntityChanged;
            store.Synchronized -= OnStoreSynchronized;
            try { await store.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _host?.Logger.Warn($"Home Assistant entity store cleanup failed ({ex.GetType().Name})."); }
        }

        if (client is not null)
        {
            client.ConnectionStateChanged -= OnConnectionStateChanged;
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _host?.Logger.Warn($"Home Assistant client cleanup failed ({ex.GetType().Name})."); }
        }
    }

    private bool IsSuperseded(long generation, CancellationToken cancellationToken)
    {
        lock (_stateSync) return IsSupersededLocked(generation, cancellationToken);
    }

    // Caller holds _stateSync.
    private bool IsSupersededLocked(long generation, CancellationToken cancellationToken) =>
        _shuttingDown || generation != _generation || cancellationToken.IsCancellationRequested;

    private static bool IsTransient(Exception exception) =>
        exception is TimeoutException or IOException or SocketException or WebSocketException or HttpRequestException;

    // ───────── Test Connection ─────────

    /// <summary>
    /// A read-only connection check against the saved settings, using a temporary client so the
    /// active runtime is not restarted. Never throws: the host displays the returned string.
    /// </summary>
    private async Task<string> TestConnectionAsync()
    {
        if (_host is null) return "Plugin is not initialized.";

        HomeAssistantConnectionSettings settings = ReadConnectionSettings();
        if (string.IsNullOrWhiteSpace(settings.Url)) return "Home Assistant URL is missing.";
        if (string.IsNullOrWhiteSpace(settings.AccessToken)) return "Access token is missing.";

        IPluginLogger logger = _host.Logger;
        var client = new HomeAssistantClient(logger);
        using var timeout = new CancellationTokenSource(TestConnectionTimeout);
        try
        {
            await client.ConnectAsync(settings.Url, settings.AccessToken, timeout.Token).ConfigureAwait(false);
            IReadOnlyList<HomeAssistantState> states = await client.GetStatesAsync(timeout.Token).ConfigureAwait(false);
            return $"Connected successfully. Home Assistant returned {states.Count} entities.";
        }
        catch (HomeAssistantAuthenticationException) { return "Authentication failed."; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return "Connection timed out."; }
        catch (TimeoutException) { return "Connection timed out."; }
        catch (ArgumentException) { return "Home Assistant URL is invalid."; }
        catch (Exception ex)
        {
            logger.Warn($"Home Assistant connection test failed ({ex.GetType().Name}).");
            return "Could not connect to Home Assistant.";
        }
        finally
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.Warn($"Home Assistant connection test cleanup failed ({ex.GetType().Name})."); }
        }
    }
}
