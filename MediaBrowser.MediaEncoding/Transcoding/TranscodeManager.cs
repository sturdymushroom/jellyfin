using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.MediaEncoding.Transcoding;

/// <inheritdoc cref="ITranscodeManager"/>
public sealed class TranscodeManager : ITranscodeManager, IDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<TranscodeManager> _logger;
    private readonly IFileSystem _fileSystem;
    private readonly IApplicationPaths _appPaths;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly IUserManager _userManager;
    private readonly ISessionManager _sessionManager;
    private readonly EncodingHelper _encodingHelper;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IAttachmentExtractor _attachmentExtractor;

    private readonly List<TranscodingJob> _activeTranscodingJobs = new();
    private readonly AsyncKeyedLocker<string> _transcodingLocks = new(o =>
    {
        o.PoolSize = 20;
        o.PoolInitialFill = 1;
    });

    private readonly Version _maxFFmpegCkeyPauseSupported = new Version(6, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeManager"/> class.
    /// </summary>
    /// <param name="loggerFactory">The <see cref="ILoggerFactory"/>.</param>
    /// <param name="fileSystem">The <see cref="IFileSystem"/>.</param>
    /// <param name="appPaths">The <see cref="IApplicationPaths"/>.</param>
    /// <param name="serverConfigurationManager">The <see cref="IServerConfigurationManager"/>.</param>
    /// <param name="userManager">The <see cref="IUserManager"/>.</param>
    /// <param name="sessionManager">The <see cref="ISessionManager"/>.</param>
    /// <param name="encodingHelper">The <see cref="EncodingHelper"/>.</param>
    /// <param name="mediaEncoder">The <see cref="IMediaEncoder"/>.</param>
    /// <param name="mediaSourceManager">The <see cref="IMediaSourceManager"/>.</param>
    /// <param name="attachmentExtractor">The <see cref="IAttachmentExtractor"/>.</param>
    public TranscodeManager(
        ILoggerFactory loggerFactory,
        IFileSystem fileSystem,
        IApplicationPaths appPaths,
        IServerConfigurationManager serverConfigurationManager,
        IUserManager userManager,
        ISessionManager sessionManager,
        EncodingHelper encodingHelper,
        IMediaEncoder mediaEncoder,
        IMediaSourceManager mediaSourceManager,
        IAttachmentExtractor attachmentExtractor)
    {
        _loggerFactory = loggerFactory;
        _fileSystem = fileSystem;
        _appPaths = appPaths;
        _serverConfigurationManager = serverConfigurationManager;
        _userManager = userManager;
        _sessionManager = sessionManager;
        _encodingHelper = encodingHelper;
        _mediaEncoder = mediaEncoder;
        _mediaSourceManager = mediaSourceManager;
        _attachmentExtractor = attachmentExtractor;

        _logger = loggerFactory.CreateLogger<TranscodeManager>();
        DeleteEncodedMediaCache();
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStart += OnPlaybackProgress;
    }

    /// <inheritdoc />
    public TranscodingJob? GetTranscodingJob(string playSessionId)
    {
        lock (_activeTranscodingJobs)
        {
            return _activeTranscodingJobs.FirstOrDefault(j => string.Equals(j.PlaySessionId, playSessionId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <inheritdoc />
    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type)
    {
        lock (_activeTranscodingJobs)
        {
            return _activeTranscodingJobs.FirstOrDefault(j => j.Type == type && string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <inheritdoc />
    public void PingTranscodingJob(string playSessionId, bool? isUserPaused)
    {
        ArgumentException.ThrowIfNullOrEmpty(playSessionId);

        _logger.LogDebug("PingTranscodingJob PlaySessionId={0} isUsedPaused: {1}", playSessionId, isUserPaused);

        List<TranscodingJob> jobs;

        lock (_activeTranscodingJobs)
        {
            // This is really only needed for HLS.
            // Progressive streams can stop on their own reliably.
            jobs = _activeTranscodingJobs.Where(j => string.Equals(playSessionId, j.PlaySessionId, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        foreach (var job in jobs)
        {
            if (isUserPaused.HasValue)
            {
                _logger.LogDebug("Setting job.IsUserPaused to {0}. jobId: {1}", isUserPaused, job.Id);
                job.IsUserPaused = isUserPaused.Value;
            }

            PingTimer(job, true);
        }
    }

    private void PingTimer(TranscodingJob job, bool isProgressCheckIn)
    {
        if (job.HasExited)
        {
            job.StopKillTimer();
            return;
        }

        var timerDuration = 10000;

        if (job.Type != TranscodingJobType.Progressive)
        {
            timerDuration = 60000;
        }

        job.PingTimeout = timerDuration;
        job.LastPingDate = DateTime.UtcNow;

        // Don't start the timer for playback checkins with progressive streaming
        if (job.Type != TranscodingJobType.Progressive || !isProgressCheckIn)
        {
            job.StartKillTimer(OnTranscodeKillTimerStopped);
        }
        else
        {
            job.ChangeKillTimerIfStarted();
        }
    }

    private async void OnTranscodeKillTimerStopped(object? state)
    {
        var job = state as TranscodingJob ?? throw new ArgumentException($"{nameof(state)} is not of type {nameof(TranscodingJob)}", nameof(state));
        if (!job.HasExited && job.Type != TranscodingJobType.Progressive)
        {
            var timeSinceLastPing = (DateTime.UtcNow - job.LastPingDate).TotalMilliseconds;

            if (timeSinceLastPing < job.PingTimeout)
            {
                job.StartKillTimer(OnTranscodeKillTimerStopped, job.PingTimeout);
                return;
            }
        }

        _logger.LogInformation("Transcoding kill timer stopped for JobId {0} PlaySessionId {1}. Killing transcoding", job.Id, job.PlaySessionId);

        await KillTranscodingJob(job, true, path => true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
    {
        var jobs = new List<TranscodingJob>();

        lock (_activeTranscodingJobs)
        {
            // This is really only needed for HLS.
            // Progressive streams can stop on their own reliably.
            jobs.AddRange(_activeTranscodingJobs.Where(j => string.IsNullOrWhiteSpace(playSessionId)
                ? string.Equals(deviceId, j.DeviceId, StringComparison.OrdinalIgnoreCase)
                : string.Equals(playSessionId, j.PlaySessionId, StringComparison.OrdinalIgnoreCase)));
        }

        return Task.WhenAll(GetKillJobs());

        IEnumerable<Task> GetKillJobs()
        {
            foreach (var job in jobs)
            {
                yield return KillTranscodingJob(job, false, deleteFiles);
            }
        }
    }

    private async Task KillTranscodingJob(TranscodingJob job, bool closeLiveStream, Func<string, bool> delete)
    {
        job.DisposeKillTimer();

        _logger.LogDebug("KillTranscodingJob - JobId {0} PlaySessionId {1}. Killing transcoding", job.Id, job.PlaySessionId);

        lock (_activeTranscodingJobs)
        {
            _activeTranscodingJobs.Remove(job);

            if (job.CancellationTokenSource?.IsCancellationRequested == false)
            {
#pragma warning disable CA1849 // Can't await in lock block
                job.CancellationTokenSource.Cancel();
#pragma warning restore CA1849
            }
        }

        job.Stop();

        if (delete(job.Path!))
        {
            await DeletePartialStreamFiles(job.Path!, job.Type, 0, 1500).ConfigureAwait(false);
        }

        if (closeLiveStream && !string.IsNullOrWhiteSpace(job.LiveStreamId))
        {
            await _sessionManager.CloseLiveStreamIfNeededAsync(job.LiveStreamId, job.PlaySessionId).ConfigureAwait(false);
        }
    }

    private async Task DeletePartialStreamFiles(string path, TranscodingJobType jobType, int retryCount, int delayMs)
    {
        if (retryCount >= 10)
        {
            return;
        }

        _logger.LogInformation("Deleting partial stream file(s) {Path}", path);

        await Task.Delay(delayMs).ConfigureAwait(false);

        try
        {
            if (jobType == TranscodingJobType.Progressive)
            {
                DeleteProgressivePartialStreamFiles(path);
            }
            else
            {
                DeleteHlsPartialStreamFiles(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "Error deleting partial stream file(s) {Path}", path);

            await DeletePartialStreamFiles(path, jobType, retryCount + 1, 500).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting partial stream file(s) {Path}", path);
        }
    }

    private void DeleteProgressivePartialStreamFiles(string outputFilePath)
    {
        if (File.Exists(outputFilePath))
        {
            _fileSystem.DeleteFile(outputFilePath);
        }
    }

    private void DeleteHlsPartialStreamFiles(string outputFilePath)
    {
        // PXcache: a completed short-item VOD is preserved for instant replay.
        // The sidecar is only removed by an explicit cache purge or a seek rewrite.
        if (PxIsCompleteHlsVod(outputFilePath) && File.Exists(outputFilePath + ".pxvod"))
        {
            _logger.LogInformation("PXcache: preserving completed VOD {Path}", outputFilePath);
            return;
        }

        var directory = Path.GetDirectoryName(outputFilePath)
                        ?? throw new ArgumentException("Path can't be a root directory.", nameof(outputFilePath));

        var name = Path.GetFileNameWithoutExtension(outputFilePath);

        var filesToDelete = _fileSystem.GetFilePaths(directory)
            .Where(f => f.Contains(name, StringComparison.OrdinalIgnoreCase));

        List<Exception>? exs = null;
        foreach (var file in filesToDelete)
        {
            try
            {
                _logger.LogDebug("Deleting HLS file {0}", file);
                _fileSystem.DeleteFile(file);
            }
            catch (IOException ex)
            {
                (exs ??= new List<Exception>()).Add(ex);
                _logger.LogError(ex, "Error deleting HLS file {Path}", file);
            }
        }

        if (exs is not null)
        {
            throw new AggregateException("Error deleting HLS files", exs);
        }
    }

    /// <inheritdoc />
    public void ReportTranscodingProgress(
        TranscodingJob job,
        StreamState state,
        TimeSpan? transcodingPosition,
        float? framerate,
        double? percentComplete,
        long? bytesTranscoded,
        int? bitRate)
    {
        var ticks = transcodingPosition?.Ticks;

        if (job is not null)
        {
            job.Framerate = framerate;
            job.CompletionPercentage = percentComplete;
            job.TranscodingPositionTicks = ticks;
            job.BytesTranscoded = bytesTranscoded;
            job.BitRate = bitRate;
        }

        var deviceId = state.Request.DeviceId;

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var audioCodec = state.ActualOutputAudioCodec;
            var videoCodec = state.ActualOutputVideoCodec;
            var hardwareAccelerationType = _serverConfigurationManager.GetEncodingOptions().HardwareAccelerationType;

            _sessionManager.ReportTranscodingInfo(deviceId, new TranscodingInfo
            {
                Bitrate = bitRate ?? state.TotalOutputBitrate,
                AudioCodec = audioCodec,
                VideoCodec = videoCodec,
                Container = state.OutputContainer,
                Framerate = framerate,
                CompletionPercentage = percentComplete,
                Width = state.OutputWidth,
                Height = state.OutputHeight,
                AudioChannels = state.OutputAudioChannels,
                IsAudioDirect = EncodingHelper.IsCopyCodec(state.OutputAudioCodec),
                IsVideoDirect = EncodingHelper.IsCopyCodec(state.OutputVideoCodec),
                HardwareAccelerationType = hardwareAccelerationType,
                TranscodeReasons = state.TranscodeReasons
            });
        }
    }

    /// <inheritdoc />
    public async Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null)
    {
        var directory = Path.GetDirectoryName(outputPath) ?? throw new ArgumentException($"Provided path ({outputPath}) is not valid.", nameof(outputPath));
        Directory.CreateDirectory(directory);

        await AcquireResources(state, cancellationTokenSource).ConfigureAwait(false);

        if (state.VideoRequest is not null && !EncodingHelper.IsCopyCodec(state.OutputVideoCodec))
        {
            var user = userId.IsEmpty() ? null : _userManager.GetUserById(userId);
            if (user is not null && !user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding))
            {
                OnTranscodeFailedToStart(outputPath, transcodingJobType, state);

                throw new ArgumentException("User does not have access to video transcoding.");
            }
        }

        ArgumentException.ThrowIfNullOrEmpty(_mediaEncoder.EncoderPath);

        // If subtitles get burned in fonts may need to be extracted from the media file
        if (state.SubtitleStream is not null && (state.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode || state.BaseRequest.AlwaysBurnInSubtitleWhenTranscoding))
        {
            if (state.MediaSource.VideoType == VideoType.Dvd || state.MediaSource.VideoType == VideoType.BluRay)
            {
                var concatPath = Path.Join(_appPaths.CachePath, "concat", state.MediaSource.Id + ".concat");
                await _attachmentExtractor.ExtractAllAttachments(concatPath, state.MediaSource, cancellationTokenSource.Token).ConfigureAwait(false);
            }
            else
            {
                await _attachmentExtractor.ExtractAllAttachments(state.MediaPath, state.MediaSource, cancellationTokenSource.Token).ConfigureAwait(false);
            }

            if (state.SubtitleStream.IsExternal && Path.GetExtension(state.SubtitleStream.Path.AsSpan()).Equals(".mks", StringComparison.OrdinalIgnoreCase))
            {
                await _attachmentExtractor.ExtractAllAttachments(state.SubtitleStream.Path, state.MediaSource, cancellationTokenSource.Token).ConfigureAwait(false);
            }
        }

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false,

                // Must consume both stdout and stderr or deadlocks may occur
                // RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                FileName = _mediaEncoder.EncoderPath,
                Arguments = commandLineArguments,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? string.Empty : workingDirectory,
                ErrorDialog = false
            },
            EnableRaisingEvents = true
        };

        var transcodingJob = OnTranscodeBeginning(
            outputPath,
            state.Request.PlaySessionId,
            state.MediaSource.LiveStreamId,
            Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            transcodingJobType,
            process,
            state.Request.DeviceId,
            state,
            cancellationTokenSource);

        _logger.LogInformation("{Filename} {Arguments}", process.StartInfo.FileName, process.StartInfo.Arguments);

        var logFilePrefix = "FFmpeg.Transcode-";
        if (state.VideoRequest is not null
            && EncodingHelper.IsCopyCodec(state.OutputVideoCodec))
        {
            logFilePrefix = EncodingHelper.IsCopyCodec(state.OutputAudioCodec)
                ? "FFmpeg.Remux-"
                : "FFmpeg.DirectStream-";
        }

        if (state.VideoRequest is null && EncodingHelper.IsCopyCodec(state.OutputAudioCodec))
        {
            logFilePrefix = "FFmpeg.Remux-";
        }

        var logFilePath = Path.Combine(
            _serverConfigurationManager.ApplicationPaths.LogDirectoryPath,
            $"{logFilePrefix}{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{state.Request.MediaSourceId}_{Guid.NewGuid().ToString()[..8]}.log");

        // FFmpeg writes debug/error info to stderr. This is useful when debugging so let's put it in the log directory.
        Stream logStream = new FileStream(
            logFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            IODefaults.FileStreamBufferSize,
            FileOptions.Asynchronous);

        // Debug detail (full MediaSource JSON) only at Debug level; the command
        // line is always recorded.
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            await JsonSerializer.SerializeAsync(logStream, state.MediaSource, cancellationToken: cancellationTokenSource.Token).ConfigureAwait(false);
        }

        var commandLineLogMessageBytes = Encoding.UTF8.GetBytes(
            Environment.NewLine
            + Environment.NewLine
            + process.StartInfo.FileName + " " + process.StartInfo.Arguments
            + Environment.NewLine
            + Environment.NewLine);

        await logStream.WriteAsync(commandLineLogMessageBytes, cancellationTokenSource.Token).ConfigureAwait(false);

        process.Exited += (_, _) => OnFfMpegProcessExited(process, transcodingJob, state);

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error starting FFmpeg");
            OnTranscodeFailedToStart(outputPath, transcodingJobType, state);

            throw;
        }

        _logger.LogDebug("Launched FFmpeg process");
        state.TranscodingJob = transcodingJob;

        // Important - don't await the log task or we won't be able to kill FFmpeg when the user stops playback
        _ = new JobLogger(_logger).StartStreamingLog(state, process.StandardError, logStream);

        // Wait for the file to exist before proceeding
        var ffmpegTargetFile = state.WaitForPath ?? outputPath;
        _logger.LogDebug("Waiting for the creation of {0}", ffmpegTargetFile);
        while (!File.Exists(ffmpegTargetFile) && !transcodingJob.HasExited)
        {
            await Task.Delay(100, cancellationTokenSource.Token).ConfigureAwait(false);
        }

        _logger.LogDebug("File {0} created or transcoding has finished", ffmpegTargetFile);

        if (state.IsInputVideo && transcodingJob.Type == TranscodingJobType.Progressive && !transcodingJob.HasExited)
        {
            // Wait until ffmpeg has actually flushed the first chunk instead of
            // a fixed 1-2.5 s sleep; poll file growth, capped, so direct-stream
            // starts aren't taxed with a player-visible hangup.
            var lastLen = TryGetLength(ffmpegTargetFile);
            var stable = 0;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (!transcodingJob.HasExited && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationTokenSource.Token).ConfigureAwait(false);
                var len = TryGetLength(ffmpegTargetFile);
                if (len <= lastLen)
                {
                    stable++;
                    if (stable >= 4 && lastLen > 0)
                    {
                        // Growth finished with real bytes on disk.
                        break;
                    }
                }
                else
                {
                    stable = 0;
                    lastLen = len;
                    if (lastLen >= 1)
                    {
                        break;
                    }
                }
            }

            if (state.ReadInputAtNativeFramerate && !transcodingJob.HasExited)
            {
                await Task.Delay(500, cancellationTokenSource.Token).ConfigureAwait(false);
            }
        }

        if (!transcodingJob.HasExited)
        {
            StartThrottler(state, transcodingJob);
            StartSegmentCleaner(state, transcodingJob);
        }
        else if (transcodingJob.ExitCode != 0)
        {
            throw new FfmpegException(string.Format(CultureInfo.InvariantCulture, "FFmpeg exited with code {0}", transcodingJob.ExitCode));
        }

        _logger.LogDebug("StartFfMpeg() finished successfully");

        return transcodingJob;
    }

    private void StartThrottler(StreamState state, TranscodingJob transcodingJob)
    {
        if (EnableThrottling(state)
            && (_mediaEncoder.IsPkeyPauseSupported
                || _mediaEncoder.EncoderVersion <= _maxFFmpegCkeyPauseSupported))
        {
            transcodingJob.TranscodingThrottler = new TranscodingThrottler(transcodingJob, _loggerFactory.CreateLogger<TranscodingThrottler>(), _serverConfigurationManager, _fileSystem, _mediaEncoder);
            transcodingJob.TranscodingThrottler.Start();
        }
    }

    private static bool EnableThrottling(StreamState state)
        => state.InputProtocol == MediaProtocol.File
           && state.RunTimeTicks.HasValue
           && state.RunTimeTicks.Value >= TimeSpan.FromMinutes(5).Ticks
           && state.IsInputVideo
           && state.VideoType == VideoType.VideoFile;

    private void StartSegmentCleaner(StreamState state, TranscodingJob transcodingJob)
    {
        if (EnableSegmentCleaning(state))
        {
            transcodingJob.TranscodingSegmentCleaner = new TranscodingSegmentCleaner(transcodingJob, _loggerFactory.CreateLogger<TranscodingSegmentCleaner>(), _serverConfigurationManager, _fileSystem, _mediaEncoder, state.SegmentLength);
            transcodingJob.TranscodingSegmentCleaner.Start();
        }
    }

    private static bool EnableSegmentCleaning(StreamState state)
        => state.InputProtocol is MediaProtocol.File or MediaProtocol.Http
           && state.IsInputVideo
           && state.TranscodingType == TranscodingJobType.Hls
           && state.RunTimeTicks.HasValue
           && state.RunTimeTicks.Value >= TimeSpan.FromMinutes(5).Ticks;

    private TranscodingJob OnTranscodeBeginning(
        string path,
        string? playSessionId,
        string? liveStreamId,
        string transcodingJobId,
        TranscodingJobType type,
        Process process,
        string? deviceId,
        StreamState state,
        CancellationTokenSource cancellationTokenSource)
    {
        lock (_activeTranscodingJobs)
        {
            var job = new TranscodingJob(_loggerFactory.CreateLogger<TranscodingJob>())
            {
                Type = type,
                Path = path,
                Process = process,
                ActiveRequestCount = 1,
                DeviceId = deviceId,
                CancellationTokenSource = cancellationTokenSource,
                Id = transcodingJobId,
                PlaySessionId = playSessionId,
                LiveStreamId = liveStreamId,
                MediaSource = state.MediaSource
            };

            _activeTranscodingJobs.Add(job);

            ReportTranscodingProgress(job, state, null, null, null, null, null);

            return job;
        }
    }

    /// <inheritdoc />
    public void OnTranscodeEndRequest(TranscodingJob job)
    {
        var activeRequestCount = job.DecrementActiveRequestCount();
        _logger.LogDebug("OnTranscodeEndRequest job.ActiveRequestCount={ActiveRequestCount}", activeRequestCount);
        if (activeRequestCount <= 0)
        {
            PingTimer(job, false);
        }
    }

    private void OnTranscodeFailedToStart(string path, TranscodingJobType type, StreamState state)
    {
        lock (_activeTranscodingJobs)
        {
            var job = _activeTranscodingJobs.FirstOrDefault(j => j.Type == type && string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase));

            if (job is not null)
            {
                _activeTranscodingJobs.Remove(job);
            }
        }

        if (!string.IsNullOrWhiteSpace(state.Request.DeviceId))
        {
            _sessionManager.ClearTranscodingInfo(state.Request.DeviceId);
        }
    }

    private void OnFfMpegProcessExited(Process process, TranscodingJob job, StreamState state)
    {
        job.HasExited = true;
        job.ExitCode = process.ExitCode;

        ReportTranscodingProgress(job, state, null, null, null, null, null);

        _logger.LogDebug("Disposing stream resources");
        state.Dispose();

        if (process.ExitCode == 0)
        {
            _logger.LogInformation("FFmpeg exited with code 0");
            PxMarkCompletedVod(job, state);
        }
        else
        {
            _logger.LogError("FFmpeg exited with code {0}", process.ExitCode);
        }

        job.Dispose();
    }

    /// <summary>
    /// PXcache: runtime limit under which completed HLS VODs are preserved for
    /// replay. Keep in sync with Jellyfin.Api StreamingHelpers.PxShortItemMaxTicks.
    /// </summary>
    private const long PxShortItemMaxTicks = 20 * 60 * TimeSpan.TicksPerSecond;

    private static long TryGetLength(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static bool PxIsCompleteHlsVod(string playlistPath)
    {
        try
        {
            // A sidecar existing means the VOD was marked complete.
            if (File.Exists(playlistPath + ".pxvod"))
            {
                return true;
            }

            // Cheap tail check — ENDLIST is the last playlist tag; avoid reading
            // entire (potentially large) playlists on teardown paths.
            if (!File.Exists(playlistPath))
            {
                return false;
            }

            using var fs = new FileStream(playlistPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var tailLen = Math.Min(fs.Length, 1024);
            fs.Seek(-tailLen, SeekOrigin.End);
            var buf = new byte[tailLen];
            var read = fs.ReadAtLeast(buf, (int)tailLen, throwOnEndOfStream: false);
            return System.Text.Encoding.Latin1.GetString(buf, 0, read)
                .Contains("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private const double PxDefaultMaxCacheGb = 5;

    /// <summary>
    /// PXcache: byte budget for preserved-vod eviction. Default 5 GiB; override
    /// with the PXCACHE_MAX_GB environment variable (fractional allowed, GiB
    /// units; 0 disables eviction; unreadable or negative values fall back to
    /// the default). Same contract as the nightly r19 unified parser.
    /// </summary>
    private static long PxMaxCacheBytes()
    {
        var env = Environment.GetEnvironmentVariable("PXCACHE_MAX_GB");
        double gb = PxDefaultMaxCacheGb;
        if (!string.IsNullOrWhiteSpace(env))
        {
            if (!double.TryParse(env, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                parsed = PxDefaultMaxCacheGb;
            }

            gb = parsed;
        }

        return (long)(gb * 1024L * 1024 * 1024);
    }

    private static long PxVodContentSize(string playlistPath)
    {
        var size = File.Exists(playlistPath) ? new FileInfo(playlistPath).Length : 0;
        foreach (var f in PxSegmentFilesFor(playlistPath))
        {
            try
            {
                size += new FileInfo(f).Length;
            }
            catch
            {
                // best-effort accounting
            }
        }

        return size;
    }

    /// <summary>
    /// PXcache: segment files belonging to a preserved-vod playlist. Flat upstream
    /// layout stores segments as "&lt;key&gt;&lt;digits&gt;.ts" beside
    /// "&lt;key&gt;.m3u8" (no directory), so the old directory walk matched
    /// nothing and the byte cap missed multi-GB vods. Ownership of a digit-suffixed
    /// sibling is resolved exactly like the boot wipe: progressive digit-stripped
    /// suffix walk, first existing sidecar wins, so a sibling rendition
    /// ("&lt;key&gt;5") never loses its segments to another key's eviction.
    /// Legacy subdirectory layout ("&lt;key&gt;/") is honored for old trees.
    /// </summary>
    private static IEnumerable<string> PxSegmentFilesFor(string playlistPath)
    {
        var dir = Path.GetDirectoryName(playlistPath);
        var key = playlistPath is null ? string.Empty : Path.GetFileNameWithoutExtension(playlistPath);
        var segments = new List<string>();
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(key) || !Directory.Exists(dir))
        {
            return segments;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, key + "*", SearchOption.TopDirectoryOnly))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (stem.Length == key.Length
                    || file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                    || stem.EndsWith(".pxvod", StringComparison.OrdinalIgnoreCase)
                    || stem.Contains(".pxvod", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var tail = stem[key.Length..];
                if (tail.Length == 0 || tail.Any(c => c < '0' || c > '9'))
                {
                    continue;
                }

                if (PxSegmentOwnedBy(stem, dir, key))
                {
                    segments.Add(file);
                }
            }

            var segDir = Path.Combine(dir, key);
            if (Directory.Exists(segDir))
            {
                segments.AddRange(Directory.EnumerateFiles(segDir, "*", SearchOption.AllDirectories));
            }
        }
        catch
        {
            // best-effort accounting
        }

        return segments;
    }

    /// <summary>
    /// PXcache: flat-sibling ownership — a segment stem's trailing digit run can
    /// include rendition-key digits (hash keys end in hex), so resolve like the
    /// boot wipe: progressive digit-stripped suffix walk, first existing sidecar
    /// wins. No cut cap: a hash key can end in up to 32 decimal digits plus the
    /// segment sequence.
    /// </summary>
    private static bool PxSegmentOwnedBy(string stem, string dir, string key)
    {
        var len = stem.Length;
        for (var cut = 1; cut <= len; cut++)
        {
            if (stem[len - cut] < '0' || stem[len - cut] > '9')
            {
                break;
            }

            var ownerStem = stem[..(len - cut)];
            if (string.Equals(ownerStem, key, StringComparison.Ordinal))
            {
                return true;
            }

            if (File.Exists(Path.Combine(dir, ownerStem + ".m3u8.pxvod")))
            {
                return false; // a longer sibling rendition claims it first
            }
        }

        return false; // unresolved digits: no sidecar claim, not provably ours
    }

    private static long PxVodSize(string side)
    {
        // New sidecars store "ticks|size" — reuse the recorded size when present
        // so cap enforcement never walks the tree. Legacy sidecars (ticks only)
        // fall back to a filesystem walk.
        var content = File.ReadAllText(side).TrimEnd('\r', '\n');
        var sep = content.LastIndexOf('|');
        if (sep >= 0
            && long.TryParse(content[(sep + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var recorded)
            && recorded > 0)
        {
            return recorded;
        }

        var playlistPath = side[..^".pxvod".Length]; // "<name>.m3u8"
        var size = File.Exists(playlistPath) ? new FileInfo(playlistPath).Length : 0;
        foreach (var f in PxSegmentFilesFor(playlistPath))
        {
            try
            {
                size += new FileInfo(f).Length;
            }
            catch
            {
                // best-effort accounting
            }
        }

        return size;
    }

    private void PxEnforceCacheCap(string justSidecar)
    {
        try
        {
            var budget = PxMaxCacheBytes();
            if (budget <= 0)
            {
                return;
            }

            var justSize = PxVodSize(justSidecar);
            // Sidecars are FILES named "<playlist>.pxvod" — enumerate files, not
            // directories; segment dirs are plain "<playlist-minus-m3u8>".
            var sides = Directory.GetFiles(Path.GetDirectoryName(justSidecar)!, "*.pxvod", SearchOption.AllDirectories);
            var items = new List<(string Sidecar, long Size, DateTime Time)>();
            foreach (var side in sides)
            {
                if (string.Equals(side, justSidecar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    items.Add((side, PxVodSize(side), File.GetLastWriteTimeUtc(side)));
                }
                catch
                {
                    // unreadable sidecars are skipped this round
                }
            }

            var total = items.Sum(i => i.Size);
            foreach (var i in items.OrderBy(i => i.Time))
            {
                if (total + justSize <= budget)
                {
                    break;
                }

                try
                {
                    var playlistPath = i.Sidecar[..^".pxvod".Length]; // "<name>.m3u8"
                    File.Delete(i.Sidecar);
                    File.Delete(playlistPath);
                    var segDir = playlistPath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? playlistPath[..^5] : playlistPath;
                    if (Directory.Exists(segDir))
                    {
                        Directory.Delete(segDir, true);
                    }

                    // PXcache: flat upstream layout — segments are siblings of the
                    // playlist ("<key><digits>.ts"), not a subdirectory. Without this
                    // sweep eviction would orphan multi-GB segments until the boot wipe.
                    var flatSegments = PxSegmentFilesFor(playlistPath).ToList();
                    foreach (var flatSegment in flatSegments)
                    {
                        try
                        {
                            File.Delete(flatSegment);
                        }
                        catch
                        {
                            // best-effort accounting
                        }
                    }

                    if (flatSegments.Count > 0)
                    {
                        _logger.LogInformation("PXcache: evicted {Segments} flat segment file(s) for {Playlist}", flatSegments.Count, Path.GetFileName(playlistPath));
                    }

                    total -= i.Size;
                    _logger.LogInformation("PXcache: evicted oldest preserved VOD {Key} ({Bytes} bytes)", Path.GetFileName(playlistPath), i.Size);
                }
                catch
                {
                    // best-effort eviction
                }
            }
        }
        catch
        {
            // cache cap enforcement is best-effort by design
        }
    }

    private void PxMarkCompletedVod(TranscodingJob job, StreamState state)
    {
        try
        {
            var path = job.Path;
            var runTimeTicks = state.RunTimeTicks ?? 0;
            if (string.IsNullOrEmpty(path)
                || !path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || runTimeTicks <= 0
                || runTimeTicks > PxShortItemMaxTicks
                || !PxIsCompleteHlsVod(path))
            {
                return;
            }

            // New sidecar format: "ticks|size" so cap enforcement reads sizes
            // without walking the filesystem.
            File.WriteAllText(
                path + ".pxvod",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{runTimeTicks}|{PxVodContentSize(path)}"));
            _logger.LogInformation("PXcache: marked completed HLS VOD for reuse: {Path}", path);
            _ = Task.Run(() => PxEnforceCacheCap(path + ".pxvod"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PXcache: failed to mark completed VOD");
        }
    }

    private async Task AcquireResources(StreamState state, CancellationTokenSource cancellationTokenSource)
    {
        if (state.MediaSource.RequiresOpening && string.IsNullOrWhiteSpace(state.Request.LiveStreamId))
        {
            var liveStreamResponse = await _mediaSourceManager.OpenLiveStream(
                    new LiveStreamRequest { OpenToken = state.MediaSource.OpenToken },
                    cancellationTokenSource.Token)
                .ConfigureAwait(false);
            var encodingOptions = _serverConfigurationManager.GetEncodingOptions();

            _encodingHelper.AttachMediaSourceInfo(state, encodingOptions, liveStreamResponse.MediaSource, state.RequestedUrl);

            if (state.VideoRequest is not null)
            {
                _encodingHelper.TryStreamCopy(state, encodingOptions);
            }
        }

        if (state.MediaSource.BufferMs.HasValue)
        {
            await Task.Delay(state.MediaSource.BufferMs.Value, cancellationTokenSource.Token).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type)
    {
        lock (_activeTranscodingJobs)
        {
            var job = _activeTranscodingJobs
                .FirstOrDefault(j => j.Type == type && string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase));

            if (job is null)
            {
                return null;
            }

            job.IncrementActiveRequestCount();
            if (string.IsNullOrWhiteSpace(job.PlaySessionId) || job.Type == TranscodingJobType.Progressive)
            {
                job.StopKillTimer();
            }

            return job;
        }
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(e.PlaySessionId))
        {
            PingTranscodingJob(e.PlaySessionId, e.IsPaused);
        }
    }

    private void DeleteEncodedMediaCache()
    {
        var path = _serverConfigurationManager.GetTranscodePath();
        var logPath = _serverConfigurationManager.ApplicationPaths.LogDirectoryPath;
        if (!Directory.Exists(path))
        {
            _logger.LogInformation("PXcache: no transcode dir at boot ({Path}), wipe skipped", path);
            return;
        }

        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(7);
        var scanned = 0;
        var preserved = 0;
        foreach (var file in _fileSystem.GetFilePaths(path, true))
        {
            scanned++;
            // PXcache: preserved VODs survive restarts — skip sidecars, their
            // playlists, and any file inside a preserved segment directory.
            if (file.EndsWith(".pxvod", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var skip = false;

                // Flat upstream layout: segments "<key>[main?]<digits>.ts" sit beside
                // the playlist "<key>.m3u8" + sidecar "<key>.m3u8.pxvod". Resolve the
                // key by validating progressively shorter digit-stripped suffixes
                // (rendition keys may themselves end in digits).
                var dir = Path.GetDirectoryName(file)!;
                var stem = Path.GetFileNameWithoutExtension(file);
                var len = stem.Length;
                for (var cut = 1; cut <= 6 && cut <= len; cut++)
                {
                    if (!char.IsDigit(stem[len - cut]))
                    {
                        break;
                    }

                    var candidate = Path.Combine(dir, stem[..(len - cut)] + ".m3u8.pxvod");
                    if (File.Exists(candidate))
                    {
                        skip = true;
                        break;
                    }
                }

                // Subdirectory layout: segment tree protected by a sibling sidecar
                // ("<key>/" dir with "<key>.m3u8.pxvod": both spellings honored).
                if (!skip)
                {
                    var relative = file[path.Length..].TrimStart(Path.DirectorySeparatorChar);
                    for (var d = Path.GetDirectoryName(Path.Combine(path, relative))!; d!.Length > path.Length && d.StartsWith(path, StringComparison.Ordinal); d = Path.GetDirectoryName(d))
                    {
                        if (File.Exists(d + ".pxvod") || File.Exists(d + ".m3u8.pxvod"))
                        {
                            skip = true;
                            break;
                        }
                    }
                }

                if (!skip && File.Exists(file + ".pxvod"))
                {
                    skip = true; // the protected playlist itself
                }

                if (skip)
                {
                    preserved++;
                    continue;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PXcache: skipping preserved file check for {Path}", file);
                continue;
            }

            try
            {
                _fileSystem.DeleteFile(file);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deleting encoded media cache file {Path}", path);
            }
        }

        _logger.LogInformation("PXcache: boot wipe scanned {Scanned} files, preserved {Preserved}", scanned, preserved);

        // Retain at most 7 days of ffmpeg per-run logs, but never while they sit
        // inside the transcode path (the wipe above owns that tree).
        if (string.Equals(Path.GetFullPath(logPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            foreach (var log in Directory.EnumerateFiles(logPath, "FFmpeg.*.log"))
            {
                if (File.GetLastWriteTimeUtc(log) < cutoff)
                {
                    try
                    {
                        File.Delete(log);
                    }
                    catch
                    {
                        // best-effort retention
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ffmpeg log retention skipped");
        }
    }

    /// <summary>
    /// Transcoding lock.
    /// </summary>
    /// <param name="outputPath">The output path of the transcoded file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An <see cref="IDisposable"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken)
    {
        return _transcodingLocks.LockAsync(outputPath, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStart -= OnPlaybackProgress;
        _transcodingLocks.Dispose();
    }
}
