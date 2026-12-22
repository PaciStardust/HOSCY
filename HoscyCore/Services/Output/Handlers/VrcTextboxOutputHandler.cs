using System.Collections.Concurrent;
using HoscyCore.Configuration.Modern;
using HoscyCore.Services.Core;
using HoscyCore.Services.Dependency;
using HoscyCore.Services.Osc.SendReceive;
using HoscyCore.Services.Output.Core;
using HoscyCore.Utility;
using Serilog;

namespace HoscyCore.Services.Output.Handlers;

//todo: volatile removal
[LoadIntoDiContainer(typeof(VrcTextboxOutputHandlerStartInfo))]
public class VrcTextboxOutputHandlerStartInfo(ConfigModel config) : IOutputHandlerStartInfo
{
    private readonly ConfigModel _config = config;

    public Type ModuleType 
        => typeof(VrcTextboxOutputHandler);

    public bool ShouldBeEnabled()
        => _config.Output_VrcTxt_Enabled;
}

[LoadIntoDiContainer(typeof(VrcTextboxOutputHandler), Lifetime.Transient)]
public class VrcTextboxOutputHandler(ILogger logger, ConfigModel config, IOscSendService sender)
    : OutputHandlerBase(logger.ForContext<VrcTextboxOutputHandler>())
{
    #region Constants
    public const int BOX_TIMEOUT_MINIMUM_MS = 1250;
    public const int BOX_LOOP_TICK_RATE_MS = 10;
    public const int BOX_CHARACTER_LIMIT = 140;
    private const string BOX_SPLIT_LONG_WORD_CUTOFF = "-";
    private const string BOX_SPLIT_HAS_PREVIOUS_INDICATOR = "... ";
    private const string BOX_SPLIT_HAS_AFTER_INDICATOR = " ...";
    public const int PROCESSING_INDICATOR_COOLDOWN_S = 3;
    #endregion

    #region Main Variables
    private Task? _m_workerTask = null;
    private bool _m_processingLastSetState = false;
    private DateTimeOffset _m_processingLastSent = DateTimeOffset.MinValue;
    #endregion

    #region Shared Variables
    private readonly ConfigModel _s_config = config;
    private readonly ConcurrentQueue<ITextboxLoopEvent> _s_events = new();
    private CancellationTokenSource? _s_cts = null;
    private readonly IOscSendService _s_sender = sender;
    #endregion

    #region Loop Variables
    private readonly Queue<string> _l_pendingMessages = new();
    private TextboxNotificationLoopEvent? _l_pendingNotification = null;
    private OutputNotificationPriority? _l_previousNotificationPriority = null;
    private bool _l_pendingClear = false;
    private DateTimeOffset _l_timeoutUntilMin = DateTimeOffset.MinValue;
    private DateTimeOffset _l_timeoutUntilIntended = DateTimeOffset.MinValue;
    #endregion

    #region Events For Loop
    private interface ITextboxLoopEvent;
    private record TextboxClearLoopEvent : ITextboxLoopEvent;
    private record TextboxMessageLoopEvent(string Message) : ITextboxLoopEvent;
    private record TextboxNotificationLoopEvent(string Message, OutputNotificationPriority Priority) : ITextboxLoopEvent;
    #endregion

    #region Handler Module Infos
    public override string Name 
        => "VRC Textbox";

    public override OutputsAsMediaFlags OutputTypeFlags 
        => OutputsAsMediaFlags.OutputsAsText;

    public override OutputTranslationFormat GetTranslationOutputMode()
    {
        return _s_config.Output_VrcTxt_Send_ShowTranslation
            ? _s_config.Output_VrcTxt_Send_AddOriginalToTranslation
                ? OutputTranslationFormat.Both
                : OutputTranslationFormat.Translation
            : OutputTranslationFormat.Untranslated; 
    }
    #endregion

    #region Handler Start / Stop
    protected override Res StartForService()
    {
        _s_cts = new CancellationTokenSource();
        _m_workerTask = Task.Run(ProcessingLoop);
        return ResC.Ok();
    }
    protected override bool UseAlreadyStartedProtection => true;

    protected override Res StopForModule()
    {
        _logger.Debug("Stopping processing loop...");
        _s_cts?.Cancel();

        return LaunchUtils.SafelyWaitForTaskWithTimeoutAndReturnException(_m_workerTask, BOX_LOOP_TICK_RATE_MS * 10,
            new StartStopServiceException("Message handling loop failed to stop within time limit"), _logger);
    }
    protected override void DisposeCleanup()
    {
        _s_cts?.Dispose();
        _s_cts = null;
        _m_workerTask = null;
    }

    protected override bool IsStarted()
        => _s_cts is not null || _m_workerTask is not null;
    protected override bool IsProcessing()
        => _s_cts is not null && _m_workerTask is not null;
    #endregion

    #region Processing Indicator
    /// <summary>
    /// Enables typing indicator for textbox
    /// Note: This only stays on for 5 seconds ingame
    /// </summary>
    public override void SetProcessingIndicator(bool isProcessing)
    {
        if (!isProcessing && !_m_processingLastSetState) return;
        if (isProcessing && !CanSetProcessingIndicator()) return;

        if (isProcessing)
        {
            _m_processingLastSent = isProcessing ? DateTimeOffset.UtcNow : DateTimeOffset.MinValue;
        }
        _m_processingLastSetState = isProcessing;

        _s_sender.SendToDefaultSyncFireAndForget(_s_config.Osc_Address_Game_Typing, isProcessing ? 1 : 0);
    }

    private bool CanSetProcessingIndicator()
    {
        return _s_config.Output_VrcTxt_Do_Indicator &&
            _m_processingLastSent.AddSeconds(PROCESSING_INDICATOR_COOLDOWN_S) < DateTimeOffset.UtcNow;
    }
    #endregion

    #region External Queueing
    public override Task HandleMessage(string contents, string _)
    {
        if (!_s_config.Output_VrcTxt_Do_Send) return Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(contents)) return Task.CompletedTask;

        _s_events.Enqueue(new TextboxMessageLoopEvent(contents));
        _logger.Verbose("Added Message to Loop Processing Queue (Position:{queuePosition}) Message:\"{messageContents}\"", _s_events.Count, contents);

        return Task.CompletedTask;
    }

    public override Task HandleNotification(string contents, string _, OutputNotificationPriority priority)
    {
        if (!_s_config.Output_VrcTxt_Do_Send) return Task.CompletedTask;

        _s_events.Enqueue(new TextboxNotificationLoopEvent(contents, priority));
        _logger.Verbose("Added Notification to Loop Processing Queue (Position:{queuePosition}) Message:\"{messageContents}\", Prio:{prio}", _s_events.Count, contents, priority);

        return Task.CompletedTask;
    }

    public override void Clear()
    {
        _s_events.Enqueue(new TextboxClearLoopEvent());
        _logger.Verbose("Added Clear to Loop Processing Queue (Position:{queuePosition})", _s_events.Count);
    }
    #endregion

    #region Loop Start
    private async Task ProcessingLoop()
    {
        _logger.Debug("Started textbox message processing loop");
        while (_s_cts is not null && !_s_cts.IsCancellationRequested)
        {
            LoopDequeuePendingEvents();
            LoopRunStep();
            await Task.Delay(BOX_LOOP_TICK_RATE_MS);
        }
        _logger.Debug("Stopped textbox message processing loop");
    }
    #endregion

    #region Loop Dequeue
    public void LoopDequeuePendingEvents()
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

            switch (pendingEvent)
            {
                case TextboxMessageLoopEvent msgEvent:
                    LoopDequeueMessage(msgEvent);
                    break;

                case TextboxNotificationLoopEvent notifEvent:
                    LoopDequeueNotification(notifEvent);
                    break;

                case TextboxClearLoopEvent:
                    LoopDequeueClear();
                    break;
            }
        }
    }

    private void LoopDequeueMessage(TextboxMessageLoopEvent msgEvent)
    {
        foreach (var message in SplitMessageIntoSegments(msgEvent.Message))
        {
            _logger.Verbose("Added to MessageQueue (Position:{queuePosition}, Length:{messageLength}) Message:\"{messageContents}\"", _l_pendingMessages.Count, message.Length, message);
            _l_pendingMessages.Enqueue(message);
        }
    }
    
    private void LoopDequeueNotification(TextboxNotificationLoopEvent notifEvent)
    {
        var (contents, priority) = notifEvent;

        if (string.IsNullOrWhiteSpace(notifEvent.Message))
        {
            if (_l_pendingNotification is not null && _l_pendingNotification.Priority == priority)
                ClearNotification();
            return;
        }

        if (_s_config.Output_VrcTxt_Notification_UsePrioritySystem && _l_pendingNotification is not null && priority < _l_pendingNotification.Priority)
        {
            _logger.Verbose("Did not override notification with contents \"{notificationContents}\" and priority {notificationPriority} => priority lower than current {currentPriority}",
                contents, priority, _l_pendingNotification.Priority);
            return;
        }

        if (contents.Length > _s_config.Output_VrcTxt_Send_MaxDisplayedCharacters)
        {
            contents = contents[..(_s_config.Output_VrcTxt_Send_MaxDisplayedCharacters - 1)] + "-";
        }
        contents = $"{_s_config.Output_VrcTxt_Notification_IndicatorTextStart}{contents}{_s_config.Output_VrcTxt_Notification_IndicatorTextEnd}";

        _logger.Debug("Setting notification to \"{contents}\" with priority {priority}", contents, priority);
        _l_pendingNotification = new(contents, priority);
    }

    private void LoopDequeueClear()
    {
        _logger.Debug("Clearing message queue");
        _l_pendingMessages.Clear();
        ClearNotification();
        _l_pendingClear = true;
        _l_timeoutUntilIntended = DateTimeOffset.MinValue; //Min timeout never gets cleared because of VRC rate limits
    }
    #endregion

    #region Loop Step
    private void LoopRunStep()
    {
        //If we have not reached the minimum timeout yet, wait a bit and exit
        var now = DateTimeOffset.UtcNow;
        if (_l_timeoutUntilMin > now) return;

        string? textToSend = null;
        var playTextboxSound = false;

        //Messages have priority
        //Only sends once timeout has passed OR the last sent was a notification and skip is enabled
        if (_l_pendingMessages.Count > 0)
        {
            var timeoutBypass = _l_previousNotificationPriority is not null && _s_config.Output_VrcTxt_Notification_SkipWhenMessageAvailable;
            
            if (now >= _l_timeoutUntilIntended || timeoutBypass)
            {
                if (timeoutBypass)
                {
                    _logger.Verbose("Notification timeout was shortened due to incoming message");
                }

                var success = _l_pendingMessages.TryDequeue(out textToSend);
                if (!success) return;

                playTextboxSound = _s_config.Output_VrcTxt_Sound_OnMessage;
                _l_previousNotificationPriority = null;
                _l_pendingClear = _s_config.Output_VrcTxt_Timeout_AutomaticallyClearMessage;
            }
        }

        //Notifications only get handled when we do not have messages
        //Only sends once timeout has passed OR the last sent message was a notification and of the same type or higher priority
        else if (_l_pendingNotification is not null)
        {
            var timeoutBypass = _l_previousNotificationPriority is not null
                && _s_config.Output_VrcTxt_Notification_UsePrioritySystem
                && _l_pendingNotification.Priority >= _l_previousNotificationPriority;

            if (now >= _l_timeoutUntilIntended || timeoutBypass)
            {
                if (timeoutBypass)
                {
                    _logger.Verbose("Notification timeout was shortened due to last priority {lastPriority} being lower or equal to current {currentPriority}",
                        _l_previousNotificationPriority, _l_pendingNotification.Priority);
                }

                textToSend = _l_pendingNotification.Message;
                var prio = _l_pendingNotification.Priority;
                ClearNotification();
                playTextboxSound = _s_config.Output_VrcTxt_Sound_OnNotification;
                _l_previousNotificationPriority = prio;
                _l_pendingClear = _s_config.Output_VrcTxt_Timeout_AutomaticallyClearNotification;
            }
        }

        //Handles clearing if nothing else is there to be displayed
        else if (_l_pendingClear && now >= _l_timeoutUntilIntended)
        {
            //Early timeout
            SendMessage(string.Empty, false);
            _l_pendingClear = false;
            _l_timeoutUntilMin = now.AddMilliseconds(BOX_TIMEOUT_MINIMUM_MS);
            _l_timeoutUntilIntended = DateTimeOffset.MinValue;
        }

        //Send if we have anything
        if (!string.IsNullOrWhiteSpace(textToSend))
        {
            SendMessage(textToSend, playTextboxSound);
            var msgTimeout = GetMessageTimeout(textToSend);

            if (_l_previousNotificationPriority is not null)
                _logger.Debug("Sent notification with timeout {threadSleep}-{msgTimeout}: {textToSend}", BOX_TIMEOUT_MINIMUM_MS, msgTimeout, textToSend);
            else
                _logger.Debug("Sent message with timeout {threadSleep}-{msgTimeout}: {textToSend}", BOX_TIMEOUT_MINIMUM_MS, msgTimeout, textToSend);

            _l_timeoutUntilMin = now.AddMilliseconds(BOX_TIMEOUT_MINIMUM_MS);
            _l_timeoutUntilIntended = now.AddMilliseconds(msgTimeout);
        }
    }
    #endregion

    #region Loop Helpers
    /// <summary>
    /// Splitting message into displayable segments
    /// </summary>
    /// <returns>Split message</returns>
    private List<string> SplitMessageIntoSegments(string message)
    {
        var segments = new List<(int Index, int Length)>(); //Should be pairs of values => 1st is start index, 2nd is length
        var currentSegmentStart = -1;
        var currentWordStart = -1;
        var currentSegmentPotentialEnd = -1;
        var maxLength = _s_config.Output_VrcTxt_Send_MaxDisplayedCharacters;
        for (var charIndex = 0; charIndex <= message.Length; charIndex++)
        {
            var isWordSeparator = charIndex == message.Length || message[charIndex] == ' ' || message[charIndex] == '\r' || message[charIndex] == '\n' || message[charIndex] == '\t';
            if (currentWordStart == -1) // We were not in a word
            {
                if (!isWordSeparator) //We are now in a word
                {
                    if (currentSegmentStart == -1)
                    {
                        currentSegmentStart = charIndex;
                    }
                    currentWordStart = charIndex;
                }
                continue;
            }

            if (!isWordSeparator) continue; //Do not do any logic if we are still in a word

            var expectedLength = charIndex - currentSegmentStart;
            if (expectedLength <= maxLength) //Completed word is within limits
            {
                currentWordStart = -1;
                currentSegmentPotentialEnd = charIndex;
                continue;
            }

            if (currentSegmentPotentialEnd != -1) //Not the first word in segment => At least 1 word already fit in
            {
                segments.Add((currentSegmentStart, currentSegmentPotentialEnd - currentSegmentStart));
                currentSegmentPotentialEnd = -1;
                currentSegmentStart = currentWordStart;
            }
            else //This word is the first word and too long for bounds
            {
                segments.Add((currentSegmentStart, charIndex - currentSegmentStart));
                currentSegmentStart = -1;
            }
            currentWordStart = -1;
        }
        if (currentSegmentStart != -1) //Handles loop ending on a valid character
        {
            segments.Add((currentSegmentStart, message.Length - currentSegmentStart));
        }

        var messageSegments = new List<string>();
        if (segments.Count == 0) return messageSegments;

        for (var i = 0; i < segments.Count; i++)
        {
            var length = segments[i].Length;
            var aboveLimits = false;
            if (length > maxLength)
            {
                length = maxLength - 1;
                aboveLimits = true;
            }

            var text = $"{(i > 0 ? BOX_SPLIT_HAS_PREVIOUS_INDICATOR : string.Empty)}{message.Substring(segments[i].Index, length)}{(aboveLimits ? BOX_SPLIT_LONG_WORD_CUTOFF : string.Empty)}{(segments.Count > 1 && i + 1 < segments.Count ? BOX_SPLIT_HAS_AFTER_INDICATOR : string.Empty)}";
            messageSegments.Add(text);
        }
        return messageSegments;
    }

    private void SendMessage(string message, bool playSound)
    {
        if (!_s_config.Output_VrcTxt_Do_Send) return;

        if (message.Length > BOX_CHARACTER_LIMIT) //Clamp for VRC
            message = message[..BOX_CHARACTER_LIMIT];

        _s_sender.SendToDefaultSyncFireAndForget(_s_config.Osc_Address_Game_Textbox, message, true, playSound);
    }

    private double GetMessageTimeout(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return BOX_TIMEOUT_MINIMUM_MS; //to avoid hitting ratelimit

        if (!_s_config.Output_VrcTxt_Timeout_UseDynamic)
            return _s_config.Output_VrcTxt_Timeout_StaticMs;

        var timeout = (int)(Math.Ceiling(message.Length / 20f) * _s_config.Output_VrcTxt_Timeout_DynamicPer20CharactersDisplayedMs);
        return Math.Max(timeout, _s_config.Output_VrcTxt_Timeout_DynamicMinimumMs);
    }

    private void ClearNotification()
    {
        _l_previousNotificationPriority = null;
        _l_pendingNotification = null;
    }
    #endregion
}

/*
- Queue of Messages
- One notification

Clear: Wipes Queue, Notificatios (and history), marks clear needed, resets intended timeout

LOOP:

If minimum timeout has not passed, pass

If a clear has been requested, apply internal variables needed for clear

else if messages:
    check for timeout bypass or passed intended timeout
    log bypass
    dequeue text
    set variables for text

else if notification:
    do bypass checks, special clear?
    if bypass or intended timeout, perform similar logic to sending

if we have a clear and no send:
    send clear
    reset pending
    clear timeouts`

if send needed:
    send message, 
    set timeout, 
    log
    set timeouts


what needs to be sent:
    full clear request
    message requests
    notification requests


Outer Layer Simply Queues Events:
- Queue is concurrent and gets emptied every 10ms tick:
- Contains Clear, Message, Notification
- Gets Handled At Loop Start
*/