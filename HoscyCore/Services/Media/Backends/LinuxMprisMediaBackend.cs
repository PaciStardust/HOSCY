#if LINUX

using System.Collections.Concurrent;
using HoscyCore.Configuration.Modern;
using HoscyCore.Services.Core;
using HoscyCore.Services.Dependency;
using HoscyCore.Services.Interfacing;
using HoscyCore.Services.Media.Core;
using HoscyCore.Utility;
using Serilog;
using Tmds.DBus;

namespace HoscyCore.Services.Media.Backends;

[PrototypeLoadIntoDiContainer(typeof(LinuxMprisMediaBackendStartInfo), Lifetime.Singleton)]
public class LinuxMprisMediaBackendStartInfo : IMediaBackendStartInfo
{
    public MediaBackendConfigFlags ConfigFlags => MediaBackendConfigFlags.LinuxMpris;
    public string Name => "Linux MPRIS";
    public string Description => "Linux Backend using the MPRIS D-Bus specification";
    public Type ModuleType => typeof(LinuxMprisMediaBackend);
    public ModulePriority Priority => ModulePriority.High;
}

[PrototypeLoadIntoDiContainer(typeof(LinuxMprisMediaBackend), Lifetime.Transient)]
public class LinuxMprisMediaBackend(ILogger logger, ConfigModel config, IBackToFrontNotifyService notify) 
    : MediaBackendBase(logger.ForContext<LinuxMprisMediaBackend>())
{
    #region Constants
    private const string MPRIS_ID = "org.mpris.MediaPlayer2.";
    #endregion

    #region Main Variables
    private Task? _m_workerTask = null;
    #endregion

    #region Shared Variables
    private readonly ConfigModel _s_config = config;
    private readonly ConcurrentQueue<MediaCommand> _s_events = new();
    private volatile bool _s_workerAlive = false;
    private volatile bool _s_hasDbusEndpoint = false;
    private (ResMsg?, string[])? _s_dbusEndpointInfos = null;
    private readonly Lock _s_lockDbusEndpointInfos = new();
    #endregion

    #region Loop Variables
    private Connection? _l_dbusConnection = null; // Init during start / stop
    private EndpointCache? _l_dbusEndpoint = null; // Clear during start / stop
    private readonly IBackToFrontNotifyService _notify = notify;
    #endregion

    #region Events / Classes For Loop
    private enum MediaCommand
    {
        Play,
        Pause,
        PlayPause,
        Previous,
        Next
    }

    private class EndpointCache(string name, IMprisPlayer player, MprisPlayerProperties properties, IDisposable onChanged)
    {
        public string Name { get; init; } = name;
        public IMprisPlayer Player { get; init; } = player;
        public MprisPlayerProperties Properties { get; set; } = properties;
        public IDisposable OnChanged = onChanged;
    }
    #endregion

    #region Module Info
    protected override bool IsStarted() => _s_workerAlive && !_m_workerTask!.IsCompleted;
    protected override bool IsProcessing() => IsStarted() && _s_hasDbusEndpoint;
    protected override bool UseAlreadyStartedProtection => true;
    public override bool CanGetEndpoints => true;
    #endregion

    #region Start / Stop
    protected override Res StartForService()
    {
        lock(_s_lockDbusEndpointInfos) _s_dbusEndpointInfos = null;
        _l_dbusConnection = null;
        SetEndpoint(null);

        var connection = Connection.Session;
        var connectRes = ConnectDbus(connection);
        if (!connectRes.IsOk) return connectRes;
        _l_dbusConnection = connection;
        _l_dbusConnection.StateChanged += OnStateChanged;

        _s_events.Clear();
        _s_workerAlive = true;
        _m_workerTask = Task.Run(RunWorkerLoop);

        return ResC.Ok();
    }

    protected override Res StopForModule()
    {
        _s_workerAlive = false;
        var taskRes = LaunchUtils.SafelyWaitForTaskWithTimeoutAndReturnException(_m_workerTask, 250,
            new StartStopServiceException("Unable to stop worker loop"), _logger);

        lock(_s_lockDbusEndpointInfos) _s_dbusEndpointInfos = null;
        _l_dbusConnection?.StateChanged -= OnStateChanged;
        _s_events.Clear();

        return taskRes;
    }

    protected override void DisposeCleanup()
    {
        _m_workerTask?.Dispose();
        _m_workerTask = null;

        SetEndpoint(null);

        _l_dbusConnection?.Dispose();
        _l_dbusConnection = null;

        _s_dbusEndpointInfos = null;
        _s_events.Clear();
    }

    private Res ConnectDbus(Connection? con)
    {
        if (con is null)
            return ResC.Fail("Unable to establish D-Bus connection, the connection has been disposed");
        return ResC.WrapR(() => con.ConnectAsync().AsSync(),
            "Failed to connect to D-Bus", _logger);
    }

    private void OnStateChanged(object? sender, ConnectionStateChangedEventArgs e)
    {
        _logger.Debug("Connection state has changed to {state}", e.State);
        if (e.DisconnectReason is not null)
        {
            _logger.Warning(e.DisconnectReason, "Disconnected with reason");
        }
    }
    #endregion

    #region Loop
    private async Task RunWorkerLoop()
    {
        _logger.Debug("Starting refresh loop");
        var lastRefresh = DateTimeOffset.MinValue;

        while (_s_workerAlive)
        {
            _logger.Fatal("Awa 1");
            var taskCount = _s_events.Count;

            if (DateTimeOffset.UtcNow > lastRefresh.AddMilliseconds(_s_config.Media_Mpris_EndpointUpdateIntervalMs)
                || taskCount > 0)
            {
                _logger.Fatal("Awa A");
                lastRefresh = DateTimeOffset.UtcNow;
                (await UpdateCurrentEndpoint())
                    .IfFail(x => _notify.SendResult("Failed Refreshing MPRIS Endpoint", x));
                _logger.Fatal("Awa Ac");
            }

            _logger.Fatal("Awa 2");
            if (taskCount > 0)
            {
                _logger.Fatal("Awa B");
                await ProcessQueuedEvents();
                _logger.Fatal("Awa Bc");
            }

            await Task.Delay(10);
        }
        
        _logger.Debug("Stopping refresh loop");
    }

    private async Task ProcessQueuedEvents()
    {
        var consecutive_fails = 0;
        while (!_s_events.IsEmpty)
        {
            if (consecutive_fails >= 5) break;
            if (!_s_events.TryDequeue(out var pendingEvent))
            {
                consecutive_fails++;
                continue;
            }
            consecutive_fails = 0;

            (await (pendingEvent switch
            {
                MediaCommand.Play => DoActionAsync(x => x.CanPlay, x => x.PlayAsync(), "play"),
                MediaCommand.Pause => DoActionAsync(x => x.CanPause, x => x.PauseAsync(), "pause"),
                MediaCommand.PlayPause => DoActionAsync(x => x.CanControl, x => x.PlayPauseAsync(), "playpause"),
                MediaCommand.Previous => DoActionAsync(x => x.CanGoPrevious, x => x.PreviousAsync(), "previous"),
                MediaCommand.Next => DoActionAsync(x => x.CanGoNext, x => x.NextAsync(), "next"),
                _ => Task.FromResult(ResC.FailLog("Unknown media event received", _logger))
            }))
                .IfFail(x => _notify.SendResult("Media Command Failed", x)); 
        }
    }
    #endregion

    #region Endpoints
    public override Res<string[]> GetEndpointNames()
    {
        lock (_s_lockDbusEndpointInfos)
        {
            var infos = _s_dbusEndpointInfos ?? (ResMsg.Err("MRPIS endpoints unitialized"), []);
            return infos.Item1 is not null ? ResC.TFail<string[]>(infos.Item1) : ResC.TOk(infos.Item2);
        }
    }

    private async Task<Res<string[]>> UpdateEndpointInfosAsync()
    {
        if (_l_dbusConnection is null)
        {
            var msg = ResMsg.Err("Failed to grab MPRIS endpoints, not connected");
            lock(_s_lockDbusEndpointInfos) _s_dbusEndpointInfos = (msg, []);
            return ResC.TFailLog<string[]>(msg.Message, _logger, lvl: msg.Level);
        }

        var services = await ResC.TWrapRAsync(_l_dbusConnection.ListServicesAsync(), 
            "Failed to grab MPRIS endpoints", _logger);
        if (!services.IsOk) {
            lock(_s_lockDbusEndpointInfos) _s_dbusEndpointInfos = (services.Msg, []);
            return services;
        }

        var endpoints = services.Value.Where(x => x.StartsWith(MPRIS_ID, StringComparison.OrdinalIgnoreCase)).ToArray();
        lock(_s_lockDbusEndpointInfos) _s_dbusEndpointInfos = (null, endpoints);

        return ResC.TOk(endpoints);
    }

    private async Task<Res<string>> GetBestEndpointName()
    {
        var allEndpoints = await UpdateEndpointInfosAsync();
        if (!allEndpoints.IsOk) return ResC.TFail<string>(allEndpoints.Msg);

        var filteredEndpoints = allEndpoints.Value.Where(
            x => !_s_config.Media_Mpris_IgnoredEndpoints.Any(y => y.Contains(x, StringComparison.OrdinalIgnoreCase))
        ).ToArray();

        if (filteredEndpoints.Length == 0)
            return ResC.TOk(string.Empty);

        var bestOption = filteredEndpoints.FirstOrDefault(
            x => _s_config.Media_Mpris_PreferredEndpoints.Any(y => x.Contains(y, StringComparison.OrdinalIgnoreCase))
        );

        return ResC.TOk(string.IsNullOrWhiteSpace(bestOption) ? filteredEndpoints[0] : bestOption);
    }

    private async Task<Res> UpdateCurrentEndpoint()
    {
        var newEndpoint = await GetBestEndpointName();
        if (!newEndpoint.IsOk)
        {
            SetEndpoint(null);
            return ResC.Fail(newEndpoint.Msg);
        }

        var currentEndpointName = _l_dbusEndpoint?.Name ?? string.Empty;
        if (currentEndpointName == newEndpoint.Value)
            return ResC.Ok();

        if (string.IsNullOrWhiteSpace(newEndpoint.Value))
        {
            _logger.Debug("No valid endpoints found, clearing");
            SetEndpoint(null);
            return ResC.Ok();
        }

        _logger.Debug("Identified new Endpoint ({nameOld}) => ({name}), initializing...",
            currentEndpointName, newEndpoint.Value);

        var newEndpointCache = await CreateNewEndpoint(newEndpoint.Value);
        if (!newEndpointCache.IsOk)
        {
            SetEndpoint(null);
            return ResC.Fail(newEndpointCache.Msg);
        }

        SetEndpoint(null);
        SetEndpoint(newEndpointCache.Value);
        _logger.Debug("Initialized new Endpoint ({oldEndpoint}) => ({name})", currentEndpointName, _l_dbusEndpoint!.Name);

        InvokeMediaUpdate(new MediaUpdateInfo()
        {
            Playing = HandlePropertyChangePlaying(_l_dbusEndpoint.Properties.PlaybackStatus),
            Track = HandlePropertyChangeMetadata(_l_dbusEndpoint.Properties.Metadata)
        });

        return ResC.Ok();
    }

    private async Task<Res<EndpointCache>> CreateNewEndpoint(string newEndpoint)
    {
        var playerRes = ResC.TWrapR(() => _l_dbusConnection!.CreateProxy<IMprisPlayer>(newEndpoint, "/org/mpris/MediaPlayer2"),
            $"Failed to create Player Proxy for Endpoint \"{newEndpoint}\"", _logger);
        if (!playerRes.IsOk) return ResC.TFail<EndpointCache>(playerRes.Msg);

        var propRes = await ResC.TWrapRAsync(playerRes.Value.GetAllAsync(), //todo: We get a timeout here?
            $"Failed to get properties for Endpoint \"{newEndpoint}\"", _logger);
        if (!propRes.IsOk) return ResC.TFail<EndpointCache>(propRes.Msg);

        var onChangeRes = await ResC.TWrapRAsync(playerRes.Value.WatchPropertiesAsync(OnPropertyChange),
            $"Failed to subscribe to changes for Endpoint \"{newEndpoint}\"", _logger);
        if (!onChangeRes.IsOk) return ResC.TFail<EndpointCache>(onChangeRes.Msg);

        return ResC.TOk<EndpointCache>(new(newEndpoint, playerRes.Value, propRes.Value, onChangeRes.Value));
    }

    private void SetEndpoint(EndpointCache? endpoint)
    {
        if (endpoint is null)
        {
            _l_dbusEndpoint?.OnChanged.Dispose();
            _l_dbusEndpoint = null;
            _s_hasDbusEndpoint = false;
        } 
        else
        {
            _l_dbusEndpoint = endpoint;
            _s_hasDbusEndpoint = true;
        }
    }
    #endregion

    #region Actions
    private async Task<Res> DoActionAsync(Func<MprisPlayerProperties, bool> check, Func<IMprisPlayer, Task> action, string logAction)
    {
        _logger.Debug("Performing media action {action}", logAction);
        if (_l_dbusEndpoint is null)
        {
            _logger.Debug("Media action {action} skipped, no endpoint found", logAction);
            return ResC.Ok();
        }

        var res = await ResC.WrapRAsync(DoActionInternalAsync(_l_dbusEndpoint, check, action, logAction),
            $"Media action {logAction} failed", _logger, ResMsgLvl.Warning);

        if (res.IsOk)
        {
            _logger.Debug("Performed media action {action}", logAction);
        }

        return res;
    }
    private async Task DoActionInternalAsync(EndpointCache cache, Func<MprisPlayerProperties, bool> check, Func<IMprisPlayer, Task> action, string logAction)
    {
        if (check(cache.Properties))
        {
            await action(cache.Player);
        }
        else
        {
            _logger.Warning("Media action {action} skipped, endpoint does not permit it", logAction);
        }
    }

    private Task<Res> QueueMediaCommand(MediaCommand command)
    {
        _logger.Debug("Queueing Media Event {event}", command);
        _s_events.Enqueue(command);
        return Task.FromResult(Res.Ok());
    }

    public override Task<Res> PlayAsync()
        => QueueMediaCommand(MediaCommand.Play);
    public override Task<Res> PauseAsync()
        => QueueMediaCommand(MediaCommand.Pause);
    public override Task<Res> NextAsync()
        => QueueMediaCommand(MediaCommand.Next);
    public override Task<Res> PreviousAsync()
        => QueueMediaCommand(MediaCommand.Previous);
    public override Task<Res> PlayPauseAsync()
        => QueueMediaCommand(MediaCommand.PlayPause);
    #endregion

    #region Event Handling
    private void OnPropertyChange(PropertyChanges changes)
    {
        MediaUpdateInfo? info = null;
        foreach(var change in changes.Changed)
        {
            HandlePropertyChange(change.Key, change.Value, ref info);
        }

        if (info is not null)
        {
            InvokeMediaUpdate(info);
        }
    }

    private void HandlePropertyChange(string key, object value, ref MediaUpdateInfo? info)
    {
        switch(key)
        {
            case "PlaybackStatus":
                if (value is string playback)
                {
                    info ??= new();
                    info.Playing = HandlePropertyChangePlaying(playback);
                }
                break;

            case "Metadata":
                if (value is Dictionary<string, object> meta)
                {
                    var track = HandlePropertyChangeMetadata(meta);
                    if (track is not null)
                    {
                        info ??= new();
                        info.Track = track;
                    }
                }
                break;

            case "CanGoNext":
                if (value is bool canNext)
                    _l_dbusEndpoint?.Properties.CanGoNext = canNext;
                break;
            case "CanGoPrevious":
                if (value is bool canPrev)
                    _l_dbusEndpoint?.Properties.CanGoPrevious = canPrev;
                break;
            case "CanPlay":
                if (value is bool canPlay)
                    _l_dbusEndpoint?.Properties.CanPlay = canPlay;
                break;
            case "CanPause":
                if (value is bool canPause)
                    _l_dbusEndpoint?.Properties.CanPause = canPause;
                break;
            case "CanControl":
                if (value is bool canCtl)
                    _l_dbusEndpoint?.Properties.CanControl = canCtl;
                break;

            default:
                return;
        }
    }

    private static bool HandlePropertyChangePlaying(string playing)
        => playing.Equals("Playing", StringComparison.OrdinalIgnoreCase);

    private static MediaUpdateInfoTrack? HandlePropertyChangeMetadata(IDictionary<string, object> metadata)
    {
        MediaUpdateInfoTrack? track = null;
        foreach(var (key, value) in metadata)
        {
            switch (key.ToLower())
            {
                case "xesam:album":
                    if (value is string album && !string.IsNullOrWhiteSpace(album))
                    {
                        track ??= new();
                        track.Album = album;
                    }
                    break;

                case "xesam:artist":
                    if (value is string[] artistArr && artistArr.Length != 0)
                    {
                        track ??= new();
                        track.Artists = artistArr;
                    }
                    else if (value is string artistStr && !string.IsNullOrWhiteSpace(artistStr))
                    {
                        track ??= new();
                        track.Artists = [artistStr];
                    }
                    break;

                case "xesam:title":
                    if (value is string title && !string.IsNullOrWhiteSpace(title))
                    {
                        track ??= new();
                        track.Title = title;
                    }
                    break;
            }
        }

        return track;
    }
    #endregion
}

#endif