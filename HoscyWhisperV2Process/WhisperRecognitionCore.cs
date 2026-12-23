// #define DBG_AUDIO

using HoscyCore.Services.Audio;
using HoscyCore.Services.Recognition.Extra;
using Serilog;
using SoundFlow.Enums;
using Whisper.net;

namespace HoscyWhisperV2Process;

public class WhisperRecognitionCore
(
    WhisperProcessor whisperProcessor, 
    AudioProcessor audioProcessor, 
    IAudioCaptureDeviceProxy audioCapture, 
    ILogger logger,
    ConsoleDataWriter writer
)
    : IDisposable
{
    #region Inject
    private readonly WhisperProcessor _whisperProcessor = whisperProcessor;
    private readonly AudioProcessor _audioProcessor = audioProcessor;
    private readonly IAudioCaptureDeviceProxy _audioCapture = audioCapture;
    private readonly ConsoleDataWriter _writer = writer;
    private readonly ILogger _logger = logger;    
    #endregion

    #region Main Task
    public bool IsRunning { get; private set; } = false;
    public async Task RecognizeAsync(CancellationToken ct, Action<WhisperIpcRecognition> callback)
    {
        IsRunning = false;
        _logger.Information("Starting recognition");

        Task recTask = Task.Run(() => RunRecognitionAsync(ct, callback));

        _audioCapture.OnAudioProcessed += ProcessAudioFrames;
        var res = _audioCapture.Start();
        if (!res.IsOk) return;

        IsRunning = true;
        await recTask;

        if (recTask.Exception is not null)
        {
            _writer.SendNotification("Recognition Error", recTask.Exception.Message);
            _logger.Error(recTask.Exception, "Recognition stopping with Exception");
        }

        _audioCapture.Stop(); //Result does not matter
        _audioCapture.OnAudioProcessed -= ProcessAudioFrames;

        IsRunning = false;
        _logger.Information("Stopped recognition");
    }
    #endregion

    #region Audio Processing
    private const int BYTES_PER_SECOND = 16_000 * 2;
    private const int BYTES_PER_10_MS = BYTES_PER_SECOND / 100;
    private DateTimeOffset? _frameAverageStart;
    private int _frameAverageCount = 0;
    private bool _frameAverageWarned = false;
    private const int FRAME_AVERAGE_SECONDS = 10;
    private const int FRAME_AVERAGE_FRAMES_MAX = 100 * FRAME_AVERAGE_SECONDS;
    private const int FRAME_AVERAGE_FRAMES_TOLERATED = FRAME_AVERAGE_FRAMES_MAX / 3 * 2;
    private void ProcessAudioFrames(Span<byte> audioFrames, Capability _)
    {
        var frameCount = audioFrames.Length / BYTES_PER_10_MS;

        var now = DateTimeOffset.Now;
        _frameAverageStart ??= now;
        if (_frameAverageStart.Value.AddSeconds(FRAME_AVERAGE_SECONDS) < now)
        {
            #if !DBG_AUDIO 
            if (_frameAverageCount < FRAME_AVERAGE_FRAMES_TOLERATED)
            {
                if (!_frameAverageWarned)
                {
                    //todo: Test this?
                    _writer.SendNotification("Unstable Device", "Device is sending too little data and may not be working correctly, recognition may not work");
                    _frameAverageWarned = true;
                }
                _logger.Warning("Received audio frames over {secs}s lower than tolerated value {tolerated} ({counted})",
                    FRAME_AVERAGE_SECONDS, FRAME_AVERAGE_FRAMES_TOLERATED, _frameAverageCount);
            }
            #endif
            _frameAverageCount = 0;
            _frameAverageStart = now;
        }
        _frameAverageCount += frameCount;

        for (var i = 0; i < frameCount; i++)
        {
            var frame = audioFrames.Slice(i * BYTES_PER_10_MS, BYTES_PER_10_MS);
            ProcessSingleAudioFrame(frame);
        }
    }

    private readonly MemoryStream _audioStream = new();
    private uint _activelyRecordingSegmentId = 1;
    private uint _activelyRecordingSegmentSubId = 0;
    private void ProcessSingleAudioFrame(Span<byte> audioFrame)
    {
        var result = _audioProcessor.Process10msFrame(audioFrame);

        if (result == FrameProcessingResult.Empty)
        {
            #if DBG_AUDIO
                Console.Write(" ");
            #endif
            return;
        }

        _audioStream.Write(audioFrame);

        switch (result)
        {
            case FrameProcessingResult.ContinueAndProcess:
                #if DBG_AUDIO 
                    Console.Write("!");
                #else
                    SetNewRecognitionData(false);
                #endif
                return;

            case FrameProcessingResult.Continue:
                #if DBG_AUDIO 
                    Console.Write(".");
                #endif
                return;

            case FrameProcessingResult.CancelAndProcess:
                #if DBG_AUDIO 
                    Console.Write("&");
                #else
                    SetNewRecognitionData(true);
                #endif
                goto case FrameProcessingResult.Cancel;

            default:
            case FrameProcessingResult.Cancel:
                #if DBG_AUDIO 
                    Console.Write("_");
                #endif
                _audioStream.SetLength(0);
                _activelyRecordingSegmentId++;
                _activelyRecordingSegmentSubId = 0;
                return;
        }
    }

    private void SetNewRecognitionData(bool isFinal)
    {
        _activelyRecordingSegmentSubId++;
        _logger.Verbose("Setting new recognition data (ID {id}-{subId})",
            _activelyRecordingSegmentId, _activelyRecordingSegmentSubId);

        if (_processingQueueItem is not null)
        {
            var processingQueueItemId = _processingQueueItem.Id;
            if (_activelyRecordingSegmentId < processingQueueItemId)
            {
                _writer.SendNotification("Queue Order Wrong", "New ID SOMEHOW lower than queue ID");
                _logger.Error("Queue not empty, new entry has ID {newId}, which is SOMEHOW lower than queue ID {queueId} => No override",
                    _activelyRecordingSegmentId, processingQueueItemId);
                return;
            } 
            else if (_activelyRecordingSegmentId == processingQueueItemId)
            {
                _logger.Debug("Queue not empty, new entry has ID {newId}, which is the same as queue ID {queueId} => Overriding data as it is fresher",
                    _activelyRecordingSegmentId, processingQueueItemId);
            }
            else
            {
                _writer.SendNotification("Queue Can Not Keep Up", "Processing likely unable to keep up and model should maybe be swapped with a smaller one");
                _logger.Warning("Queue not empty, new entry has ID {newId}, which is higher than queue ID {queueId} => Processing likely unable to keep up and model should maybe be swapped with a smaller one",
                    _activelyRecordingSegmentId, processingQueueItemId);
            }
        }

        try
        {
            var streamPos = Convert.ToInt32(_audioStream.Position);
            var recognitionData = new byte[streamPos + 44]; //Wave header

            Buffer.BlockCopy(_audioStream.GetBuffer(), 0, recognitionData, 44, streamPos);
            Buffer.BlockCopy(AudioUtils.BaseWavHeader, 0, recognitionData, 0, AudioUtils.BaseWavHeader.Length);
            AudioUtils.WriteRestOfWavHeader(recognitionData.AsSpan());

            _processingQueueItem = new()
            { 
                Id = _activelyRecordingSegmentId,
                SubId = _activelyRecordingSegmentSubId,
                IsFinal = isFinal,
                AudioData = recognitionData
            };
            _currentCts.Cancel();
            _logger.Verbose("Set new recognition data with ID {id}-{subId} and length {len}",
                _activelyRecordingSegmentId, _activelyRecordingSegmentSubId, recognitionData.Length);
        } 
        catch (Exception ex)
        {
            _writer.SendNotification("Failed Recognition Data Creation", ex.Message);
            _logger.Error(ex, "Creation of recognition data failed (ID {id}-{subId})",
                _activelyRecordingSegmentId, _activelyRecordingSegmentSubId);
            return;
        }
    }
    #endregion

    #region Actual Recognition
    //todo: this needs cleanup for concurrency, might be better to fix alongside the final id fix?
    private RecognitionQueueItem? _processingQueueItem = null;
    private CancellationTokenSource _currentCts = new();
    private async Task RunRecognitionAsync(CancellationToken ct, Action<WhisperIpcRecognition> callback)
    {
        _logger.Debug("Entering recognition data handling loop");
        while(!ct.IsCancellationRequested)
        {
            await RunRecognitionAsyncTick(ct, callback);
        }        
        _logger.Debug("Leaving recognition data handling loop");
    }

    private WhisperIpcRecognition? _lastRecognitionResult;
    private async Task RunRecognitionAsyncTick(CancellationToken ct, Action<WhisperIpcRecognition> callback)
    {
        if (_processingQueueItem is null)
        {
            await Task.Delay(20);
            return;
        }

        var current = _processingQueueItem;
        _logger.Verbose("Now handling recognition data with ID {id}-{subId} and length {len}",
            current.Id, current.SubId, current.AudioData.Length);

        _processingQueueItem = null;
        if (!_currentCts.TryReset())
        {
            _currentCts.Dispose();
            _currentCts = new();
        }

        using var ms = new MemoryStream(current.AudioData);
        ms.Position = 0;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _currentCts.Token);
        try
        {
            _logger.Verbose("Sending data with ID {id}-{subId} to recognition",
                current.Id, current.SubId);

            var strings = new List<string>();
            await foreach (var segment in _whisperProcessor.ProcessAsync(ms, linkedCts.Token))
            {
                strings.Add(segment.Text);
            }

            if (strings.Count == 0)
            {
                _logger.Debug("Recognition ID {id}-{subId} yielded no result", current.Id, current.SubId);
                return;
            }

            var fullResult = string.Join(" ", strings);
            _logger.Debug("Recognition ID {id}-{subId} result: {result}",
                current.Id, current.SubId, fullResult);

            var args = new WhisperIpcRecognition(fullResult, current.Id, current.SubId, current.IsFinal);
            _lastRecognitionResult = args;

            callback(args);
            return;
        }
        catch (TaskCanceledException)
        {
            if (_processingQueueItem is not null)
            {
                var newId = _processingQueueItem.Id;
                if (newId == current.Id)
                {
                    _logger.Debug("Cancelled current process for ID {id}-{subId}, new data with same ID", newId, current.SubId);
                }
                else if (newId > current.Id)
                {
                    _logger.Warning("Cancelled current process for ID {id}-{subId}, new data with higher ID {newId} - This might be a sign of not being able to keep up, consider picking a weaker model",
                        current.Id, current.SubId, newId);
                }
                else
                {
                    _logger.Warning("Cancelled current process for ID {id}-{subId}, new data with lower ID {newId} - This should never happen",
                        current.Id, current.SubId, newId);
                }
            }
            else
            {
                if (ct.IsCancellationRequested)
                    _logger.Debug("Main CT was cancelled, stopping recognition (ID {id}-{subId})", 
                        current.Id, current.SubId);
                else 
                    _logger.Warning("CT triggered but no new data found? (ID {id}-{subId})", 
                        current.Id, current.SubId);
            }
        }
        catch (WhisperProcessingException ex)
        {
            _writer.SendNotification($"Whisper Error", ex.Message);
            _logger.Warning("Whisper Error (ID {id}-{subId}): {message}",
                current.Id, current.SubId, ex.Message);
        }
        catch (Exception ex)
        {
            _writer.SendNotification($"Whisper Error (Generic)", ex.Message);
            _logger.Error(ex, "Recognition encountered an exception of type {exType} (ID {id}-{subId})",
                ex.GetType().Name, current.SubId, current.Id);
        }        

        // Only reachable on exceptions
        if (current.IsFinal 
            && _lastRecognitionResult is not null 
            && _lastRecognitionResult.Id == current.Id 
            && _lastRecognitionResult.SubId < current.SubId)
        {
            var args = new WhisperIpcRecognition(_lastRecognitionResult.Text, current.Id, current.SubId, true);
            _logger.Debug("Final send was cancelled and last sent was of same ID, resending as final (ID {id}-{subId}): {message}",
                args.Id, args.SubId, args.Text);
            callback(args);
        }
    }
    #endregion

    #region Cleanup
    public void Dispose()
    {
        _audioStream.Dispose();
        _currentCts.Dispose();
    }
    #endregion
}