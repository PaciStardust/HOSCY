using System.Collections.Concurrent;
using System.Diagnostics;
using HoscyCore.Configuration.Modern;
using HoscyCore.Services.Core;
using HoscyCore.Services.Dependency;
using HoscyCore.Services.Interfacing;
using HoscyCore.Services.Translation.Core;
using HoscyCore.Utility;
using Serilog;

namespace HoscyCore.Services.Output.Core;

[LoadIntoDiContainer(typeof(IOutputManagerService), Lifetime.Singleton)]
public class OutputManagerService
(
    ILogger logger,
    IBackToFrontNotifyService notify,
    ConfigModel config,

    IContainerBulkLoader<IOutputPreprocessor> loadPreprocessors,
    IContainerBulkLoader<IOutputHandlerStartInfo> loadHandlerStartInfo,
    IContainerBulkLoader<IOutputHandler> loadOutputHandler,

    ITranslationManagerService translator
)
    : StartStopServiceBase(logger.ForContext<OutputManagerService>()), IOutputManagerService
{
    #region Constants
    #endregion

    #region Main Variables
    private readonly IContainerBulkLoader<IOutputPreprocessor> _m_loadPreprocessors = loadPreprocessors;
    private readonly IContainerBulkLoader<IOutputHandlerStartInfo> _m_loadHandlerStartInfo = loadHandlerStartInfo;
    private readonly IContainerBulkLoader<IOutputHandler> _m_loadOutputHandler = loadOutputHandler;

    private Task? _m_workerTask = null;
    #endregion

    #region Shared Variables
    private readonly ConfigModel _s_config = config;
    private readonly IBackToFrontNotifyService _s_notify = notify;

    private readonly List<IOutputPreprocessor> _s_preprocessors = [];
    private readonly List<IOutputHandlerStartInfo> _s_handlerInfos = [];
    private readonly List<IOutputHandler> _s_activeHandlers = [];

    private readonly ConcurrentQueue<IOutputManagerTask> _s_events = new();
    private readonly ConcurrentDictionary<string,byte> _s_handlerRemovalPending = new();
    private readonly ConcurrentDictionary<string,DateTimeOffset> _s_indicatorSources = [];
    private volatile bool _s_workerTaskKeepalive = false;
    private volatile bool _s_stateHandlerChangeOngoing = false;
    private volatile bool _s_stateWorkOngoing = false;

    private readonly List<ResMsg> _s_refreshExceptions = [];
    private ResMsg? _s_loopException = null;
    #endregion

    #region Loop Variables
    private readonly ITranslationManagerService _l_translator = translator;
    #endregion

    #region Events
    public event EventHandler<OutputMessageEventArgs> OnMessage = delegate { };
    public event EventHandler<OutputNotificationEventArgs> OnNotification = delegate { };
    public event EventHandler OnClear = delegate { };
    public event EventHandler<bool> OnProcessingIndicatorSet = delegate { };
    #endregion

    #region Loop Data Struct
    private interface IOutputManagerTask;
    private record OutputManagerMessageTask(string Contents, string? Source, OutputSettingsFlags Settings) : IOutputManagerTask;
    private record OutputManagerNotificationTask(string Contents, string? Source, OutputSettingsFlags Settings, OutputNotificationPriority Priority) : IOutputManagerTask;
    #endregion

    #region State
    protected override bool IsStarted()
        => _s_handlerInfos.Count > 0 && _m_workerTask is not null;
    protected override bool IsProcessing()
        => IsStarted() && !_m_workerTask!.IsCompleted && GetActiveAndWorkingHandlers().Length > 0;
    #endregion

    #region Start / Stop
    protected override Res StartForService()
    {
        DisposeCleanup();

        _logger.Debug("Loading available OutputHandlerInfos");

        var handlerStartInfoResult = _m_loadHandlerStartInfo.GetInstances();
        if (!handlerStartInfoResult.IsOk) return ResC.Fail(handlerStartInfoResult.Msg);

        if (handlerStartInfoResult.Value.Count == 0)
        {
            var msg = ResMsg.Wrn("No OutputHandlersInfos could be located, service will have no functionality and will be NOT be marked as running");
            SetFaultLogNotify(msg, title: "Failed to load Handlers", null, _logger);
            return ResC.Ok();
        }
        _s_handlerInfos.AddRange(handlerStartInfoResult.Value);

        _logger.Debug("Loading Preprocessors");
        var preprocessorResult = _m_loadPreprocessors.GetInstances();
        if (!preprocessorResult.IsOk) return ResC.Fail(preprocessorResult.Msg);
        _s_preprocessors.AddRange(preprocessorResult.Value.OrderBy(x => x.GetHandlingStage()));

        var refreshResult = RefreshHandlers();
        if (!refreshResult.IsOk)
        {
            _logger.Warning("Failed to refresh handlers correctly on launch ({result})", refreshResult);
        }

        _logger.Debug("Loaded {handlerCount} OutputHandlerInfos ({activeCount} active) and {preprocessorCount} OutputPreprocessors",
            _s_handlerInfos.Count, _s_activeHandlers.Count, _s_preprocessors.Count);

        _s_workerTaskKeepalive = true;
        _m_workerTask = Task.Run(ProcessingLoop);
        return ResC.Ok();
    }
    protected override bool UseAlreadyStartedProtection => true;

    protected override Res StopForService()
    {
        List<ResMsg> errors = [];

        _logger.Debug("Stopping processing loop");
        _s_workerTaskKeepalive = false;
        LaunchUtils.SafelyWaitForTaskWithTimeoutAndReturnException(_m_workerTask, 5_000, //todo: based on max wait config
            new StartStopServiceException("Processing loop failed to stop within time limit"), _logger)
            .IfFail(x => errors.Add(x.WithContext("Loop Stop")));

        var activeHandlerCount = _s_activeHandlers.Count;
        _logger.Debug("Shutting down {activeHandlers} Handlers", activeHandlerCount);

        for (var i = _s_activeHandlers.Count - 1; i >= 0; i--)
        {
            var handler = _s_activeHandlers[i];
            ShutdownHandler(handler)
                .IfFail(x => errors.Add(x.WithContext(handler.Name)));
        }

        var stillActiveHandlers = _s_activeHandlers.Where(x => x.GetCurrentStatus() != ServiceStatus.Stopped).ToArray();
        if (stillActiveHandlers.Length > 0)
        {
            var notStoppedHandlers = string.Join(", ", stillActiveHandlers.Select(x => x.GetType().FullName));
            var message = $"Following Handlers failed to comply with a shutdown call: {notStoppedHandlers}";
            _logger.Error(message);
            errors.Add(new(ResMsgLvl.Error, message));
        }
        
        _logger.Debug("Shut down {activeHandlers} Handlers", activeHandlerCount);
        return ResC.Ok();
    }

    protected override void DisposeCleanup() //todo: not clean, maybe general "clean slate" method should be implemented
    {
        _s_preprocessors.Clear();
        _s_activeHandlers.Clear();
        _s_handlerRemovalPending.Clear();
        _s_handlerInfos.Clear();
        _s_events.Clear();
        _s_indicatorSources.Clear();
        _m_workerTask?.Dispose();
        _m_workerTask = null;
        _s_workerTaskKeepalive = false;
        _s_stateWorkOngoing = false;
        _s_stateHandlerChangeOngoing = false;
        _s_refreshExceptions.Clear();
        _s_loopException = null;
    }
    #endregion

    #region Handlers => Info
    // Methods in this region should not worry about concurrency
    // as these can only run while a refresh is not in effect

    public IReadOnlyList<IOutputHandlerStartInfo> GetHandlerInfos(bool activeOnly)
    {
        if (!activeOnly)
            return _s_handlerInfos;

        var returnInfos = new List<IOutputHandlerStartInfo>();
        foreach(var activeHandler in GetActiveAndWorkingHandlers())
        {
            var handlerType = activeHandler.GetType();
            var infoMatch = _s_handlerInfos.FirstOrDefault(x => x.ModuleType == handlerType);
            if (infoMatch is not null)
            {
                returnInfos.Add(infoMatch);
            }
            else
            {
                _logger.Warning("Could not find a matching info for active Handler of type \"{handlerType}\"",
                    handlerType.FullName);
            }
        }
        return returnInfos;
    }

    public ServiceStatus GetHandlerStatus(IOutputHandlerStartInfo handlerInfo)
    {
        var activeHandler = RetrieveActiveHandlerByType(handlerInfo.ModuleType);
        if (activeHandler is null)
        {
            return ServiceStatus.Stopped;
        } 

        var activeStatus = activeHandler.GetCurrentStatus();
        if (activeStatus == ServiceStatus.Stopped)
        {
            _logger.Warning("GetHandlerStatus: Retrieved stopped Handler with type \"{handlerType}\" from active list",
                handlerInfo.ModuleType.FullName);
        }
        return activeStatus;
    }

    private static bool IsHandlerCompatible(IOutputHandler handler, OutputSettingsFlags settings)
    {
        var id = handler.OutputTypeFlags;
        return (settings.HasFlag(OutputSettingsFlags.AllowTextOutput) && id.HasFlag(OutputsAsMediaFlags.OutputsAsText))
            || (settings.HasFlag(OutputSettingsFlags.AllowOtherOutput) && id.HasFlag(OutputsAsMediaFlags.OutputsAsOther))
            || (settings.HasFlag(OutputSettingsFlags.AllowAudioOutput) && id.HasFlag(OutputsAsMediaFlags.OutputsAsAudio));
    }

    public bool IsHandlerRefreshNeeded()
    {
        var allHandlers = GetHandlerInfos(false);
        var activeHandlers = GetHandlerInfos(true).Select(x => x.ModuleType).ToArray();

        foreach (var handler in allHandlers)
        {
            if (handler.ShouldBeEnabled())
            {
                if (!activeHandlers.Any(x => handler.ModuleType == x))
                {
                    return true;
                }
            }
            else
            {
                if (activeHandlers.Any(x => handler.ModuleType == x))
                {
                    return true;
                }
            }
        }

        return false;
    }
    #endregion

    #region Handlers => Internal Start / Stop Unsafe
    private Res ActivateHandler(IOutputHandlerStartInfo handlerInfo)
    {
        _logger.Information("Activating Handler with type \"{handlerType}\"", handlerInfo.ModuleType.FullName);
        var activeMatch = RetrieveActiveHandlerByType(handlerInfo.ModuleType);
        if (activeMatch is not null)
        {
            _logger.Debug("Terminating old Handler with type \"{handlerType}\"", handlerInfo.ModuleType.FullName);
            var shutdownRes = ShutdownHandler(activeMatch);
            if (!shutdownRes.IsOk)
            {
                _logger.Error("Failed to terminate old Handler with type \"{handlerType}\" ({result})",
                    handlerInfo.ModuleType.FullName, shutdownRes);
                return shutdownRes;
            }

            activeMatch = RetrieveActiveHandlerByType(handlerInfo.ModuleType);
            if (activeMatch is null)
            {
                _logger.Debug("Terminated old Handler with type \"{handlerType}\"", handlerInfo.ModuleType.FullName);
            }
            else
            {
                _logger.Error("Failed to terminate old Handler with type \"{handlerType}\"", handlerInfo.ModuleType.FullName);
                return ResC.Fail(ResMsg.Err($"Failed to terminate old Handler with type \"{handlerInfo.ModuleType.Name}\""));
            }
        }

        var newHandlerResult = RetrieveHandlerInstanceForType(handlerInfo.ModuleType);
        if (!newHandlerResult.IsOk) 
            return ResC.Fail(newHandlerResult.Msg);
        var newHandler = newHandlerResult.Value;

        newHandler.OnRuntimeError += HandleOnRuntimeError;
        newHandler.OnModuleStopped += HandleOnModuleStopped;

        var startRes = ResC.Wrap(newHandler.Start, "Handler start failed", _logger);
        if (!startRes.IsOk)
        {
            _logger.Error("Failed to activate Handler with type \"{handlerType}\" ({result})",
                handlerInfo.ModuleType.FullName, startRes);
            return startRes;
        }

        _s_handlerRemovalPending.TryRemove(newHandler.Name, out _);
        _s_activeHandlers.Add(newHandler);
        _logger.Information("Activated Handler with type \"{handlerType}\"", handlerInfo.ModuleType.FullName);
        return ResC.Ok();
    }

    private Res ShutdownHandler(IOutputHandler handler)
    {
        _logger.Information("Shutting down Handler with type \"{handlerType}\"", handler.GetType().FullName);
        ResC.WrapR(handler.Clear, "Clear on handler shutdown failed", _logger); // Result is not relevant here
        handler.OnModuleStopped -= HandleOnModuleStopped; //This is not needed when manually shutting down

        var res = ResC.Wrap(handler.Stop, "Handler shutdown failed", _logger);
        CleanupAfterHandlerShutdown(handler);
        
        if (res.IsOk)
            _logger.Information("Shut down Handler with type \"{handlerType}\"", handler.GetType().FullName);
        else
            _logger.Warning("Shut down Handler with type \"{handlerType}\" with error ({res})",
                handler.GetType().FullName, res);

        return res;
    }

    private Res RestartHandler(IOutputHandler handler)
    {
        _logger.Information("Restarting Handler with type \"{handlerType}\"", handler.GetType().FullName);
        handler.OnModuleStopped -= HandleOnModuleStopped;
        
        var res = handler.Stop();
        res = res.IsOk ? handler.Start() : res;

        if (!res.IsOk)
        {
            _logger.Error("Failed restarting Handler with type \"{handlerType}\" ({result})",
                handler.GetType().FullName, res);
            return res;
        }
        
        handler.OnModuleStopped += HandleOnModuleStopped;
        _logger.Information("Restarted Handler with type \"{handlerType}\"", handler.GetType().FullName);
        
        return ResC.Ok();
    }
    #endregion


    #region Handlers => Internal Cleanup
    private void HandleOnModuleStopped(object? sender, EventArgs e)
    {
        if (sender is null) return;
        _logger.Warning("HandleOnModuleStopped called for type \"{senderType}\", this should only happen when a shutdown was called unexpectedly",
            sender.GetType().FullName);
        if (sender is not IOutputHandler handler) return;
        _s_handlerRemovalPending.AddOrUpdate(handler.Name, 0, (_, __) => 0);
    }

    private void CleanupAfterHandlerShutdown(IOutputHandler handler)
    {
        handler.OnRuntimeError -= HandleOnRuntimeError;
        handler.OnModuleStopped -= HandleOnModuleStopped;
        _s_handlerRemovalPending.TryRemove(handler.Name, out _); //todo: incorrect use in other places
        _s_activeHandlers.Remove(handler);
    }
    #endregion

    #region Handlers => Public Control
    public Res RefreshHandlers()
    {
        return WrapHandlerChange(RefreshHandlersInternal);
    }
    private Res RefreshHandlersInternal()
    {
        _s_refreshExceptions.Clear();

        var diagnosticSw = Stopwatch.StartNew();
        _logger.Debug("Refreshing Output Handlers...");
        List<Type> permittedTypes = [];

        //Disabling and enabling all handlers
        foreach(var handlerInfo in _s_handlerInfos)
        {
            var match = RetrieveActiveHandlerByType(handlerInfo.ModuleType);
            if (handlerInfo.ShouldBeEnabled())
            {
                if (match is null)
                {
                    _logger.Debug("Handler of type \"{handlerType}\" is enabled but not active, starting...",
                        handlerInfo.ModuleType);
                    var res = ActivateHandler(handlerInfo);
                    AddRefreshExceptionIfMessage(res, handlerInfo.ModuleType.Name);
                }
                permittedTypes.Add(handlerInfo.ModuleType);
            } else
            {
                if (match is not null)
                {
                    _logger.Debug("Handler of type \"{handlerType}\" is disabled but active, stopping...",
                        handlerInfo.ModuleType);
                    var res = ShutdownHandler(match);
                    AddRefreshExceptionIfMessage(res, match.Name);
                }
            }
        }

        //Find stragglers
        for (var i = _s_activeHandlers.Count - 1; i >= 0; i--) // Has to be a for loop to avoid enumeration issues
        {
            var handler = _s_activeHandlers[i];
            var handlerType  = handler.GetType();
            if (permittedTypes.Contains(handlerType))
            {
                permittedTypes.Remove(handlerType);
                continue;
            }

            _logger.Warning("Handler of type \"{handlerType}\" is active but not on enabled list, stopping...",
                handlerType);
            var res = ShutdownHandler(handler);
            if (!res.IsOk)
            {
                _logger.Warning("Handler of type \"{handlerType}\" failed shutting down, removing from list forcefully - This should not be ignored!",
                    handlerType);
                AddRefreshExceptionIfMessage(res, handler.Name);
                CleanupAfterHandlerShutdown(handler);
            }
        }

        diagnosticSw.Stop();
        _logger.Debug("Finished refreshing Output Handlers in {timeMs}ms", diagnosticSw.ElapsedMilliseconds);

        return GetRefreshResult();
    }

    public Res RestartHandlers()
    {
        return WrapHandlerChange(RestartHandlersInternal);
    }
    private Res RestartHandlersInternal() 
    {
        _s_refreshExceptions.Clear();

        _logger.Debug("Restarting all {handlerCount} active Handlers...", _s_activeHandlers.Count);
        
        for(var i = _s_activeHandlers.Count - 1; i > -1; i--)
        {
            var handler = _s_activeHandlers[i];
            if (_s_handlerRemovalPending.ContainsKey(handler.Name))
                continue;

            var res = RestartHandler(handler);
            AddRefreshExceptionIfMessage(res, handler.Name);
            if (handler.GetCurrentStatus() == ServiceStatus.Stopped)
            {
                CleanupAfterHandlerShutdown(handler);
            }
        }
        _logger.Debug("Finished restarting all {handlerCount} active Handlers", _s_activeHandlers.Count);

        return GetRefreshResult();
    }

    private Res WrapHandlerChange(Func<Res> changeAction)
    {
        _s_stateHandlerChangeOngoing = true;
        
        var wait = OtherUtils.WaitWhile(() => _s_stateWorkOngoing, 5_000, 10); //todo: set limit
        if (!wait)
        {
            _s_stateHandlerChangeOngoing = false;
            return ResC.FailLog("Handler change request failed to wait for work to be completed", _logger);
        }

        if (!_s_handlerRemovalPending.IsEmpty)
        {
            foreach(var h in _s_handlerRemovalPending.Keys)
            {
                if (!_s_handlerRemovalPending.TryRemove(h, out _)) 
                    continue;

                _logger.Verbose("Early Post-Shutdown cleanup for handler {h}", h);
                var handler = _s_activeHandlers.FirstOrDefault(x => x.Name == h);
                if (handler is not null)
                {
                    CleanupAfterHandlerShutdown(handler);
                }
            } 
        } 

        var ret =  changeAction();

        _s_stateHandlerChangeOngoing = false;
        return ret;
    }
    #endregion

    #region Handlers => Exception Handling
    private void HandleOnRuntimeError(object? sender, ResMsg msg)
    {
        var handlerType = sender?.GetType();
        _logger.Error("Encountered an error in Handler \"{handlerType}\": {msg}", handlerType?.FullName, msg);
        _s_notify.SendResult("Handler error", msg.WithContext($"Error in Handler \"{handlerType?.Name ?? "???"}\""));
    }
    #endregion

    #region Handlers => Utils
    private IOutputHandler? RetrieveActiveHandlerByType(Type handlerType)
    {
        var activeMatches = _s_activeHandlers.Where(x => x.GetType() == handlerType).ToArray();
        switch (activeMatches.Length)
        {
            case 0:
                return null;
            case 1:
                if (activeMatches[0].GetCurrentStatus() == ServiceStatus.Stopped)
                {
                    _logger.Warning("Handler with type \"{handlerType}\" was retrieved from active list despite being marked as stopped",
                        activeMatches[0].Name, handlerType.FullName);
                }
                return activeMatches[0];
            default:
                if (activeMatches.Any(x => x.GetCurrentStatus() == ServiceStatus.Stopped))
                {
                    _logger.Warning("One or multiple handlers retrieved from active list are marked as stopped");
                }
                _logger.Warning("Found multiple active {handlerCount} Handlers for type \"{type}\"", 
                    activeMatches.Length, handlerType.FullName);
                return activeMatches[0];
        }
    }

    private Res<IOutputHandler> RetrieveHandlerInstanceForType(Type type)
    {
        var searchMatch = _m_loadOutputHandler.GetInstance(type);
        if (!searchMatch.IsOk)
        {
            _logger.Error("Unable to retrieve Handler for type \"{handlerType}\"", type.FullName);
        }
        return searchMatch;
    }

    private IOutputHandler[] GetActiveAndWorkingHandlers()
        => [.. _s_activeHandlers.Where(x => !_s_handlerRemovalPending.ContainsKey(x.Name))];
    #endregion

    #region Handlers => Output
    private bool IsLoopAvailable(string contents)
    {
        if (!_m_workerTask!.IsCompleted)
        {
            _s_loopException = null;
            return true;
        }

        var msg = ResC.FailLog($"Failed to send contents \"{contents}\", loop is not running", _logger, lvl: ResMsgLvl.Warning);
        var notify = _s_loopException is null;
        _s_loopException = msg.Msg;
        if (notify)
        {
            _s_notify.SendResult("Failed to send contents", msg.Msg!);
        }
        return false;
    }
    
    public void SendMessage(string contents, string? source, OutputSettingsFlags settings)
    {
        if (string.IsNullOrWhiteSpace(contents) || !IsLoopAvailable(contents)) return;
        _s_events.Enqueue(new OutputManagerMessageTask(contents, source, settings));
    }

    public void SendNotification(string contents, string? source, OutputNotificationPriority priority, OutputSettingsFlags settings)
    {
        if (string.IsNullOrWhiteSpace(contents) || !IsLoopAvailable(contents)) return;
        _s_events.Enqueue(new OutputManagerNotificationTask(contents, source, settings, priority));
    }

    public void Clear()
    {
        var handlers = GetActiveAndWorkingHandlers();

        _logger.Verbose("Sending {handlerCount} handlers a clear command", handlers.Length);
        _s_events?.Clear();

        var res = DoBulkSafe(handlers, x => x.Clear(), "Failed to clear");
        OnClear(this, EventArgs.Empty);
        if (!res.IsOk)
        {
            _logger.Warning("Failed to clear ({res})", res);
            _s_notify.SendResult("Failed to clear handler", res.Msg);
        }

        _s_indicatorSources.Clear();
        _s_indicatorSources.AddOrUpdate("CLEAR", DateTimeOffset.MinValue, (_,__) => DateTimeOffset.MinValue); //forces a false send

        _logger.Verbose("Sent {handlerCount} handlers a clear command", handlers.Length);
    }
    #endregion

    #region Loop Logic
    private async Task ProcessingLoop()
    {
        var indicator_nextUpdate = DateTimeOffset.MinValue;
        var indicator_disabled = true;

        while (_s_workerTaskKeepalive)
        {
            await Task.Delay(10);

            if (_s_stateHandlerChangeOngoing)
                continue;

            var now = DateTimeOffset.UtcNow;
            if (now >= indicator_nextUpdate)
            {
                if (!_s_indicatorSources.IsEmpty && !_s_indicatorSources.Any(x => x.Value > now))
                {
                    _logger.Verbose("No active indicator sources, performing clear");
                    _s_indicatorSources.Clear();
                }
                
                if (!_s_indicatorSources.IsEmpty)
                {
                    SendProcessingIndicator(true);
                    indicator_disabled = false;
                }
                else if (!indicator_disabled)
                {
                    SendProcessingIndicator(false);
                    indicator_disabled = true;
                }
                indicator_nextUpdate = now.AddMilliseconds(100);
            }

            if (_s_events.IsEmpty) 
                continue;

            var consecutive_fails = 0;

            while(!_s_events.IsEmpty)
            {
                if (_s_stateHandlerChangeOngoing)
                    break;
                
                if (!_s_events.TryDequeue(out var pendingEvent))
                {
                    consecutive_fails++;
                    continue;
                }
                consecutive_fails = 0;

                await ProcessLoopEvent(pendingEvent);
            }
        }
    }
    #endregion

    #region Handlers => Send Post-Queue
    private async Task ProcessLoopEvent(IOutputManagerTask task)
    {
        _s_stateWorkOngoing = true;
        if (task is OutputManagerMessageTask msgTask) 
        {
            await HandleMessagePostQueue(msgTask.Contents, msgTask.Source ?? string.Empty, msgTask.Settings);
        } 
        else if (task is OutputManagerNotificationTask notTask) 
        {
            await HandleNotificationPostQueue(notTask.Contents, notTask.Source ?? string.Empty, notTask.Priority, notTask.Settings);
        } 
        else
        {
            _s_notify.SendError("Output Manager Task Failed", "Unknown task type received");
        }
        _s_stateWorkOngoing = false;
    }

    public async Task HandleMessagePostQueue(string contents, string source, OutputSettingsFlags settings)
    {
        var compatiblePreprocessors = _s_preprocessors.Where(x => IsPreprocessorCompatible(x, settings)).ToArray();
        var preProcessResult = Preprocess(ref contents, compatiblePreprocessors);

        if (!preProcessResult.IsOk || string.IsNullOrWhiteSpace(contents) || preProcessResult.Value == OutputPreprocessorResult.ProcessedStop) return;

        var compatibleHandlers = GetActiveAndWorkingHandlers()
            .Where(x => IsHandlerCompatible(x, settings))
            .ToArray();
        if (compatibleHandlers.Length == 0)
        {
            OnMessage.Invoke(this, new(contents, source, [], null));
            _logger.Warning("Message with contents \"{message}\" and source \"{source}\" was not handled as no handlers fit the criteria", contents, source);
            return;
        }

        if (settings.HasFlag(OutputSettingsFlags.DoTranslate) 
            && TryTranslateContentsIfNeeded(contents, compatibleHandlers, out var translatedText))
        {
            if (translatedText is null) return;
            await ForwardMessageTranslated(contents, source, translatedText, compatibleHandlers);
        } 
        else
        {
            await ForwardMessage(contents, source, compatibleHandlers);
        }
    }

    private async Task ForwardMessage(string contents, string source, IOutputHandler[] handlers)
    {
        _logger.Verbose("Sending {handlerCount} handlers a message with contents \"{contentsMessage}\" and source \"{source}\"",
            handlers.Length, contents, source);
        
        await WaitForHandlers(handlers, x => x.HandleMessage(contents, source), contents);

        var handlerNames = handlers.Select(x => x.Name).ToArray();
        OnMessage.Invoke(this, new(contents, source, handlerNames, null));
        _logger.Verbose("Sent {handlerCount} handlers a message with contents \"{contentsMessage}\" and source \"{source}\"",
                handlers.Length, contents, source);
    }

    private async Task ForwardMessageTranslated(string contents, string source, string translation, IOutputHandler[] handlers)
    {
        _logger.Verbose("Sending {handlerCount} handlers a message with contents \"{contentsMessage}\", source \"{source}\" and translation \"{translation}\"",
            handlers.Length, contents, source, translation);

        await WaitForHandlers(handlers, handler =>
        {
            var newContents = handler.GetTranslationOutputMode() switch
            {
                OutputTranslationFormat.Translation => translation,
                OutputTranslationFormat.Untranslated => contents,
                OutputTranslationFormat.Both => $"{translation} / {contents}",
                _ => throw new ArgumentException("Unsupported TranslationOutputMode")
            };
            return handler.HandleMessage(newContents, source);
        }, contents);

        var handlerNames = handlers.Select(x => x.Name).ToArray();
        OnMessage.Invoke(this, new(contents, source, handlerNames, translation));
        _logger.Verbose("Sent {handlerCount} handlers a message with contents \"{contentsMessage}\", source \"{source}\" and translation \"{translation}\"",
            handlers.Length, contents, source, translation);
    }

    public async Task HandleNotificationPostQueue(string contents, string source, OutputNotificationPriority priority, OutputSettingsFlags settings)
    {
        var compatiblePreprocessors = _s_preprocessors.Where(x => IsPreprocessorCompatible(x, settings)).ToArray();
        var preProcessResult = Preprocess(ref contents, compatiblePreprocessors);

        if (!preProcessResult.IsOk || string.IsNullOrWhiteSpace(contents) || preProcessResult.Value == OutputPreprocessorResult.ProcessedStop) return;

        var compatibleHandlers = GetActiveAndWorkingHandlers()
            .Where(x => IsHandlerCompatible(x, settings))
            .ToArray();
        if (compatibleHandlers.Length == 0)
        {
            OnNotification.Invoke(this, new(contents, source, [], priority));
            _logger.Warning("Notification with contents \"{message}\" and source \"{source}\" was not handled as no handlers fit the criteria", contents, source);
            return;
        }

        _logger.Verbose("Sending {handlerCount} handlers a notification of priority {priority} with contents \"{contentsNotification}\" and source \"{source}\"", 
            compatibleHandlers.Length, priority.ToString(), contents, source);

        await WaitForHandlers(compatibleHandlers, x => x.HandleNotification(contents, source, priority), contents);

        var handlerNames = compatibleHandlers.Select(x => x.Name).ToArray();
        OnNotification.Invoke(this, new(contents, source, handlerNames, priority));
        _logger.Verbose("Sent {handlerCount} handlers a notification of priority {priority} with contents \"{contentsNotification}\" and source \"{source}\"",
            compatibleHandlers.Length, priority.ToString(), contents, source);
    }
    private async Task WaitForHandlers(IEnumerable<IOutputHandler> handlers, Func<IOutputHandler, Task> handlerTask, string contents)
    {
        try
        {
            await Task.WhenAll(handlers.Select(handlerTask));
        }
        catch (Exception ex)
        {
            var res =  ResC.FailLog($"Failed handling contents \"{contents}\"", _logger, ex, ResMsgLvl.Warning);
            _s_notify.SendResult("Handler error", res.Msg!);
        }
    }
    #endregion

    #region Preprocessors
    /// <summary>
    /// Tries using preprocessors on text
    /// </summary>
    /// <param name="input">String to preprocess</param>
    /// <param name="output">Preprocessed string if success and not handled entirely by a processor</param>
    /// <returns>Success</returns>
    private Res<OutputPreprocessorResult> Preprocess(ref string contents, IOutputPreprocessor[] preprocessors)
    {
        _logger.Verbose("Preprocessing \"{preProcessorInput}\" ...", contents);

        try
        {
            foreach (var preprocessor in preprocessors)
            {
                var original = contents;
                var result = preprocessor.Process(ref contents);

                if (result == OutputPreprocessorResult.NotProcessed) continue;

                if (result == OutputPreprocessorResult.ProcessedContinue)
                {
                    _logger.Verbose("Preprocessor \"{preprocessorName}\" converted \"{currentInput}\" to \"{currentOutput}\"",
                        preprocessor.GetType().Name, original, contents);
                    continue;
                }

                _logger.Verbose("Preprocessor \"{preprocessorName}\" has done final handling on \"{preProcessorInput}\" with message \"{preProcessorOutput}\"",
                    preprocessor.GetType().Name, original, contents);
                return ResC.TOk(result);
            }
        }
        catch (Exception ex)
        {
            var msg = ResC.TFailLog<OutputPreprocessorResult>($"Failed to process contents \"{contents}\"", _logger, ex);
            _s_notify.SendResult("Preprocessing error", msg.Msg!);
            return msg;
        }

        return ResC.TOk(OutputPreprocessorResult.ProcessedContinue);
    }

    private static bool IsPreprocessorCompatible(IOutputPreprocessor preprocessor, OutputSettingsFlags settings)
    {
        if (!preprocessor.IsEnabled())
            return false;

        return preprocessor.IsFullReplace()
            ? settings.HasFlag(OutputSettingsFlags.DoPreprocessFull)
            : settings.HasFlag(OutputSettingsFlags.DoPreprocessPartial);
    }
    #endregion

    #region Translation
    /// <summary>
    /// Tries to translate if needed
    /// </summary>
    /// <param name="contents">Text to translate</param>
    /// <param name="translatedText">Translated text if sucessfully translated, null if returning false or an error occured</param>
    /// <returns>Attempted translation?</returns>
    private bool TryTranslateContentsIfNeeded(string contents, IOutputHandler[] handlers, out string? translatedText)
    {
        if (!handlers.Any(x => x.GetTranslationOutputMode() != OutputTranslationFormat.Untranslated))
        {
            _logger.Warning("Attempted translation of message with contents \"{contents}\", but could not find a suitable output or translator", contents);
            translatedText = null;
            return !_s_config.Translation_SendUntranslatedIfUnavailable;
        }

        var result = _l_translator.TryTranslate(contents, out var translation);
        switch (result)
        {
            case TranslationResult.Succeeded:
                translatedText = translation;
                return true;
            case TranslationResult.UseOriginal:
                translatedText = null;
                return false;
            default:
            case TranslationResult.Failed:
                translatedText = null;
                return true;
        }
    }
    #endregion

    #region Processing Indicator
    public void SetProcessingIndicator(bool isProcessing, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        if(isProcessing)
        {
            if (string.IsNullOrWhiteSpace(id))
                id = "unknown";
            else 
                id = id.ToLower();
            
            var newTime = DateTimeOffset.UtcNow.AddSeconds(5);
            _s_indicatorSources.AddOrUpdate(id, newTime, (_, __) => newTime);
            _logger.Verbose("Refreshed indicator source {id}", id);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                id = "unknown";
            } 
            else
            {
                id = id.ToLower();
                _s_indicatorSources.TryRemove(id, out _);
                _logger.Verbose("Removed indicator source {id}", id);
            }
        }
    }

    private void SendProcessingIndicator(bool isProcessing)
    {
        _s_stateWorkOngoing = true;
        var handlers = GetActiveAndWorkingHandlers();

        _logger.Verbose("Sending {handlerCount} handlers command to set processing indicator to {indicatorState}",
            handlers.Length, isProcessing);

        var res = DoBulkSafe(handlers, x => x.SetProcessingIndicator(isProcessing),
            $"Failed to set processing indicator to {isProcessing}");
        OnProcessingIndicatorSet(this, isProcessing);
        if (!res.IsOk)
        {
            _logger.Warning("Failed to set processing indicator to {isProcessing} ({res})",
                isProcessing, res);
            _s_notify.SendResult("Failed to set processing indicator", res.Msg);
        }

        _logger.Verbose("Sent {handlerCount} handlers command to set processing indicator to {indicatorState}",
            handlers.Length, isProcessing);
            
        _s_stateWorkOngoing = false;
    }
    #endregion

    #region Errors
    public override ResMsg? GetErrorMessageIfExists()
    {
        var msgList = new List<ResMsg>();

        var baseException = base.GetErrorMessageIfExists();
        if (baseException is not null)
        {
            msgList.Add(baseException);
        }
        if (_s_loopException is not null)
        {
            msgList.Add(_s_loopException);
        }
        msgList.AddRange(_s_refreshExceptions);
        msgList.AddRange(GetHandlerExceptions());

        return msgList.Count == 0
            ? null
            : msgList.Count > 1
                ? ResMsg.Combine(msgList)
                : msgList[0];
    }

    private void AddRefreshExceptionIfMessage(ResBase res, string context)
    {
        res.IfFail(x => _s_refreshExceptions.Add(x.WithContext(context)));
    }

    private Res GetRefreshResult()
    {
        if (_s_refreshExceptions.Count == 0) return ResC.Ok();

        var result = ResC.FailM(_s_refreshExceptions);
        _logger.Warning("Following exceptions popped up during refresh: {result}", result);
        return result;
    }

    private List<ResMsg> GetHandlerExceptions()
    {
        var resMsgList = new List<ResMsg>();
        if (_s_stateHandlerChangeOngoing) return resMsgList;

        foreach (var handler in _s_activeHandlers)
        {
            var ex = handler.GetErrorMessageIfExists();
            if (ex is not null)
                resMsgList.Add(ex);
        }
        return resMsgList;
    }

    private Res DoBulkSafe(IEnumerable<IOutputHandler> handlers, Action<IOutputHandler> handlerAction, string message)
    {
        List<ResMsg> errors = [];
        foreach(var handler in handlers)
        {
            ResC.WrapR(() => handlerAction(handler), message, _logger)
                .IfFail(x => errors.Add(x.WithContext(handler.GetType().Name)));
        }

        return errors.Count == 0
            ? ResC.Ok()
            : ResC.FailM(errors);
    }
    #endregion
}