using System.Threading.Channels;
using Base;
using Roon;
using OpenHome.Net.ControlPoint.Proxies;
using Roon.Audio;
using RoonOpenHome.Config;
using RoonOpenHome.Discovery;
using RoonOpenHome.Endpoint;
using RoonOpenHome.Logging;
using RoonOpenHome.Media;
using RoonOpenHome.Reflection;
using Sooloos;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonEndpoint = Roon.Broker.Transport.Endpoint;
using RoonPlayFeedback = Roon.Audio.PlayFeedback;
using RoonPlayParameters = Roon.Broker.PlayParameters;
using RoonQueueApi = Roon.Broker.Api.Queue;
using RoonSignalPath = Roon.Broker.Transport.SignalPath;
using RoonSignalPathElement = Roon.Broker.Transport.SignalPathElement;
using RoonTransportTrack = Roon.Broker.Transport.TransportTrack;
using RoonZone = Roon.Broker.Transport.Zone;

namespace RoonOpenHome.Playback;

/// <summary>
/// Full Roon ZonePlayer implementation driving OpenHome Playlist:1 renderers directly
/// (completely bypassing RAAT and Songcast Direct).
/// </summary>
internal sealed class OpenHomePlaylistZonePlayer : ZonePlayer, IDisposable
{
    private readonly CallingThread _transportCx = CallingThread.Current;
    private readonly State _state;
    private readonly RoonEndpoint _endpoint;
    private readonly OpenHomeEndpointIntegration _integration;
    private readonly OpenHomeDeviceContext _deviceContext;
    private readonly RoonSignalPath _signalPath;

    private readonly CpProxyAvOpenhomeOrgPlaylist1 _playlist;
    private readonly CpProxyAvOpenhomeOrgTime1? _time;
    private readonly CpProxyAvOpenhomeOrgInfo1? _info;

    private readonly AudioMediaHttpServer _httpServer;
    private readonly MediaSourceResolver _resolver;
    private readonly PlaylistSynchronizer _synchronizer;

    private readonly Channel<Func<Task>> _commandQueue = System.Threading.Channels.Channel.CreateUnbounded<Func<Task>>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _stateLock = new();

    private PlaylistQueueSlot? _activeSlot;
    private uint _lastRendererId;
    private string _lastTransportState = "Stopped";
    private uint _lastReportedSecond = uint.MaxValue;
    private bool _isPlayingOrBuffering;
    private bool _isPausedByRoon;
    private bool _isStoppedByRoon = true;
    private bool _disposed;
    private bool _monitoringSuspended;
    private bool _playlistSubscribed;
    private bool _timeSubscribed;
    private bool _infoSubscribed;

    private RoonQueueApi? _subscribedQueue;
    private long _reconcileVersion;
    private long _playSessionSeq;
    private long _lastTimeEventTick;
    private long _lastTimeResubscribeTick;
    private long _suppressExternalEventsUntilTick;
    private long _noClientsSinceTick;
    private uint _localClockAnchorSec;
    private long _localClockAnchorTick;

    // Silent resync attach state (used when reopening a Roon client after Aries advanced tracks autonomously)
    private uint _resyncAttachOhId;
    private uint _resyncAttachSec;
    private string _resyncAttachState = string.Empty;
    private long _resyncAttachExpiresTick;

    public RoonSignalPath SignalPath => _signalPath;

    public event Action<ZonePlayer, PlaybackFailure>? PlaybackStartError;
    public event Action<string>? TransportControl;

    public OpenHomePlaylistZonePlayer(
        State state,
        IEnumerable<RoonEndpoint> endpoints,
        OpenHomeEndpointIntegration integration)
    {
        _state = state;
        _endpoint = endpoints.First();
        _integration = integration;
        _deviceContext = integration.Context;
        _signalPath = new RoonSignalPath(_endpoint.EndpointId);

        _httpServer = AudioMediaHttpServer.GetShared();
        _resolver = new MediaSourceResolver(state);
        _synchronizer = new PlaylistSynchronizer(state, _endpoint, _deviceContext, _httpServer, _resolver);

        string monitoringMode = OpenHomeConfig.Current.MonitoringMode;

        _playlist = new CpProxyAvOpenhomeOrgPlaylist1(_deviceContext.CpDevice);
        _playlist.SetPropertyInitialEvent(OnPlaylistEvent);
        _playlist.SetPropertyTransportStateChanged(OnPlaylistTransportStateChanged);
        _playlist.SetPropertyIdChanged(OnPlaylistIdChanged);
        _playlist.Subscribe();
        _playlistSubscribed = true;

        if (_deviceContext.SupportsTime)
        {
            try
            {
                _time = new CpProxyAvOpenhomeOrgTime1(_deviceContext.CpDevice);
                _time.SetPropertySecondsChanged(OnTimeSecondsChanged);
                if (monitoringMode != "quiet")
                {
                    _time.Subscribe();
                    _timeSubscribed = true;
                }
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"Time:1 Subscribe failed for '{_deviceContext.Device.DescriptiveName}': {ex.Message}");
                _time?.Dispose();
                _time = null;
            }
        }

        if (_deviceContext.SupportsInfo)
        {
            try
            {
                _info = new CpProxyAvOpenhomeOrgInfo1(_deviceContext.CpDevice);
                _info.SetPropertyMetatextChanged(OnInfoMetatextChanged);
                _info.SetPropertyDetailsCountChanged(OnInfoDetailsChanged);
                _info.Subscribe();
                _infoSubscribed = true;
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"Info:1 Subscribe skipped for '{_deviceContext.Device.DescriptiveName}': {ex.Message}");
                _info?.Dispose();
                _info = null;
            }
        }

        _deviceContext.Device.LostControl += OnDeviceLostControl;
        AttachZoneQueueSubscription();

        _ = Task.Run(CommandWorkerLoopAsync);
        _ = Task.Run(TimeWatchdogLoopAsync);
        OpenHomeLog.Info($"OpenHomePlaylistZonePlayer created for '{_deviceContext.Device.DescriptiveName}' (depth={_synchronizer.EffectiveQueueDepth}, monitoring_mode={monitoringMode})");
    }

    public void Play(
        PlayMode how,
        RoonPlayParameters playparams,
        IPlayable media,
        string trackid,
        string url,
        Action<RoonPlayFeedback> cb_playfeedback)
    {
        if (_disposed)
        {
            return;
        }

        AttachZoneQueueSubscription();

        bool isLiveChannel = media is not RoonTransportTrack;
        QueueTrackKey key = PlaylistSynchronizer.BuildKey(media);
        string? localIp = RoonInternals.GetLocalIpAddress(RoonInternals.GetSongcastDirect(_deviceContext.Device));
        int roonHttpPort = _state.Server.HttpPort;
        Sooid zoneId = RoonInternals.GetZone(_endpoint)?.ZoneId ?? Sooid.Empty;
        TrackSnapshot activeSnapshot = TrackSnapshot.CaptureOnTransportThread(media, trackid, localIp, roonHttpPort);

        if (how == PlayMode.Play)
        {
            long session = Interlocked.Increment(ref _playSessionSeq);
            List<(QueueTrackKey Key, RoonTransportTrack Track, TrackSnapshot Snapshot)> queueSnapshot = isLiveChannel
                ? new List<(QueueTrackKey, RoonTransportTrack, TrackSnapshot)>()
                : _synchronizer.CaptureUpcomingFromRoonQueue(media, _synchronizer.EffectiveQueueDepth, localIp, roonHttpPort);

            FireFeedbackOnTransportThread(cb_playfeedback, new RoonPlayFeedback(PlayFeedbackType.Loading));

            EnqueueCommand(() =>
            {
                if (_disposed || session != Volatile.Read(ref _playSessionSeq))
                {
                    return Task.CompletedTask;
                }
                ExecutePlayCommand(session, key, media, activeSnapshot, zoneId, trackid, url, playparams, cb_playfeedback, isLiveChannel, queueSnapshot, localIp);
                return Task.CompletedTask;
            });
        }
        else // PlayMode.Queue
        {
            long session = Volatile.Read(ref _playSessionSeq);
            EnqueueCommand(() =>
            {
                if (_disposed || session != Volatile.Read(ref _playSessionSeq))
                {
                    return Task.CompletedTask;
                }
                ExecuteQueueCommand(key, media, activeSnapshot, zoneId, trackid, url, playparams, cb_playfeedback, localIp);
                return Task.CompletedTask;
            });
        }
    }

    public void Pause(PauseMode how, Action<PauseStatus> pausestatus)
    {
        if (_disposed)
        {
            return;
        }

        EnqueueCommand(() =>
        {
            bool targetPause;
            bool rendererAlreadyMatches;
            lock (_stateLock)
            {
                targetPause = how switch
                {
                    PauseMode.Pause => true,
                    PauseMode.Unpause => false,
                    PauseMode.TogglePause => !_isPausedByRoon,
                    _ => true
                };
                _isPausedByRoon = targetPause;
                if (!targetPause)
                {
                    _localClockAnchorSec = _lastReportedSecond == uint.MaxValue ? _localClockAnchorSec : _lastReportedSecond;
                    _localClockAnchorTick = Environment.TickCount64;
                }
                rendererAlreadyMatches = targetPause
                    ? _lastTransportState.Equals("Paused", StringComparison.OrdinalIgnoreCase)
                    : _lastTransportState.Equals("Playing", StringComparison.OrdinalIgnoreCase);
            }

            if (!rendererAlreadyMatches)
            {
                // Suppress GENA bounce-back echo while our SOAP Pause/Play is in flight.
                SuppressExternalEventsFor(2000);
                try
                {
                    if (targetPause)
                    {
                        _playlist.SyncPause();
                    }
                    else
                    {
                        _playlist.SyncPlay();
                    }
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Warn($"OpenHome Pause({targetPause}) failed: {ex.Message}");
                }
            }
            else
            {
                OpenHomeLog.Debug($"Skipping redundant SOAP {(targetPause ? "SyncPause" : "SyncPlay")} (renderer already in state '{_lastTransportState}')");
            }

            PauseStatus status = targetPause ? PauseStatus.Pause : PauseStatus.Unpause;
            _transportCx.Post(() => pausestatus(status));
            return Task.CompletedTask;
        });
    }

    public void Stop(bool hard = false)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Increment(ref _playSessionSeq);
        PlaylistQueueSlot? previousActive;
        bool skipRendererStop;
        lock (_stateLock)
        {
            skipRendererStop = _resyncAttachOhId != 0 && Environment.TickCount64 < _resyncAttachExpiresTick;
            _isStoppedByRoon = true;
            _isPausedByRoon = false;
            _isPlayingOrBuffering = false;
            previousActive = _activeSlot;
            _activeSlot = null;
        }

        if (!skipRendererStop)
        {
            ClearSignalPathOnTransportThread();
        }

        if (previousActive != null && !previousActive.TerminalFeedbackSent)
        {
            previousActive.TerminalFeedbackSent = true;
            FireFeedbackOnTransportThread(previousActive.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.StoppedUser));
        }

        if (skipRendererStop)
        {
            OpenHomeLog.Debug("Skipping renderer SyncStop during silent client-reconnect resync.");
            return;
        }

        EnqueueCommand(() =>
        {
            try
            {
                _playlist.SyncStop();
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"OpenHome Stop warning: {ex.Message}");
            }
            return Task.CompletedTask;
        });
    }

    public void Seek(string trackid, int seek_ms, Action<bool> cb_didseek)
    {
        if (_disposed)
        {
            cb_didseek(false);
            return;
        }

        uint targetSec = (uint)Math.Max(0, seek_ms / 1000);
        EnqueueCommand(() =>
        {
            bool ok = false;
            PlaylistQueueSlot? slot;
            lock (_stateLock)
            {
                slot = _activeSlot;
            }

            if (slot != null && (string.IsNullOrEmpty(slot.RoonTrackId) || slot.RoonTrackId == trackid))
            {
                try
                {
                    _playlist.SyncSeekSecondAbsolute(targetSec);
                    lock (_stateLock)
                    {
                        _lastReportedSecond = targetSec;
                        _localClockAnchorSec = targetSec;
                        _localClockAnchorTick = Environment.TickCount64;
                    }
                    FireFeedbackOnTransportThread(slot.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.Time, seekms: (int)(targetSec * 1000)));
                    ok = true;
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Warn($"OpenHome Seek({targetSec}s) failed: {ex.Message}");
                }
            }

            _transportCx.Post(() => cb_didseek(ok));
            return Task.CompletedTask;
        });
    }

    public void ClearQueuedMedia()
    {
        if (_disposed)
        {
            return;
        }

        EnqueueCommand(() =>
        {
            uint activeOhId;
            lock (_stateLock)
            {
                activeOhId = _activeSlot?.OhId ?? 0;
            }
            if (activeOhId != 0)
            {
                _synchronizer.ClearTailAfter(_playlist, activeOhId);
            }
            return Task.CompletedTask;
        });
    }

    public void FadeOut(double duration_seconds, bool waitforend, Action cb)
    {
        _ = duration_seconds;
        _ = waitforend;
        Stop(hard: false);
        _transportCx.Post(cb);
    }

    // Phase 1 is bit-perfect container pass-through (DSP / crossfade / volume leveling handled by renderer).
    public void UpdateAnalysisData(string trackid, double gain_db, double? peak_db, int basems, int noisestartms, int noiseendms, int lengthms) { }
    public void SetCrossFade(int fade_ms) { }
    public void SetVolumeLeveling(bool enabled) { }

    private void ExecutePlayCommand(
        long session,
        QueueTrackKey key,
        IPlayable media,
        TrackSnapshot activeSnapshot,
        Sooid zoneId,
        string trackid,
        string url,
        RoonPlayParameters playparams,
        Action<RoonPlayFeedback> cbFeedback,
        bool isLiveChannel,
        List<(QueueTrackKey Key, RoonTransportTrack Track, TrackSnapshot Snapshot)> queueSnapshot,
        string? localIp)
    {
        try
        {
            // Fast path: if this track is already uploaded in Aries's Playlist:1 (and possibly already RAM-cached!),
            // seek directly to its oh_id without flushing Playlist:1 — unless it holds an expired direct cloud URL.
            PlaylistQueueSlot? existing = !isLiveChannel ? _synchronizer.FindByKey(key) : null;

            bool isSilentResyncAttach = false;
            uint resyncSec = 0;
            string resyncState = string.Empty;
            lock (_stateLock)
            {
                if (existing != null &&
                    existing.OhId != 0 &&
                    _resyncAttachOhId == existing.OhId &&
                    Environment.TickCount64 < _resyncAttachExpiresTick)
                {
                    isSilentResyncAttach = true;
                    resyncSec = _resyncAttachSec;
                    resyncState = _resyncAttachState;
                    _resyncAttachOhId = 0;
                    _resyncAttachExpiresTick = 0;
                }
            }

            if (isSilentResyncAttach && existing != null)
            {
                bool isPausedLive = resyncState.Equals("Paused", StringComparison.OrdinalIgnoreCase);
                existing.BindRoonPlayback(trackid, url, playparams, cbFeedback);
                existing.TerminalFeedbackSent = false;
                existing.PlayingReported = false;
                existing.LengthReported = false;

                lock (_stateLock)
                {
                    _activeSlot = existing;
                    _lastRendererId = existing.OhId;
                    _lastTransportState = string.IsNullOrEmpty(resyncState) ? "Playing" : resyncState;
                    _isStoppedByRoon = false;
                    _isPausedByRoon = isPausedLive;
                    _isPlayingOrBuffering = true;
                    _lastReportedSecond = resyncSec;
                    _localClockAnchorSec = resyncSec;
                    _localClockAnchorTick = Environment.TickCount64;
                }

                SuppressExternalEventsFor(2000);
                ReportSlotPlayingIfNeeded(existing, startPaused: false);
                FireFeedbackOnTransportThread(cbFeedback, new RoonPlayFeedback(PlayFeedbackType.Time, seekms: (int)(resyncSec * 1000)));
                if (isPausedLive)
                {
                    _transportCx.Post(() => TransportControl?.Invoke("pause"));
                }

                if (queueSnapshot.Count > 0)
                {
                    _synchronizer.ReconcileTail(_playlist, existing.OhId, queueSnapshot, zoneId, localIp);
                }

                OpenHomeLog.Info($"Silently re-attached Roon UI to live OpenHome track ohId={existing.OhId} ('{existing.Snapshot.DidlMeta.Title}') at {resyncSec}s (state={_lastTransportState})");
                return;
            }

            // Suppress transient Paused / stale old-ohId GENA events while starting/seeking a track.
            SuppressExternalEventsFor(3500);
            ResumeSubscriptionsIfSuspended();
            EnsurePlaylistSourceSelected();

            if (existing != null && existing.OhId != 0 && existing.IsDirectCloudUrlExpired)
            {
                OpenHomeLog.Info($"Cached direct cloud URL for ohId={existing.OhId} ('{existing.Snapshot.DidlMeta.Title}') expired (>25m old); refreshing queue with fresh CDN URL.");
                existing = null;
            }

            if (existing != null && existing.OhId != 0)
            {
                existing.BindRoonPlayback(trackid, url, playparams, cbFeedback);
                existing.TerminalFeedbackSent = false;
                existing.PlayingReported = false;
                existing.LengthReported = false;

                bool alreadyOnThisId;
                lock (_stateLock)
                {
                    alreadyOnThisId = _lastRendererId == existing.OhId && _lastTransportState == "Playing";
                    _activeSlot = existing;
                    _lastRendererId = existing.OhId;
                    _isStoppedByRoon = false;
                    _isPausedByRoon = playparams.StartPaused;
                    _isPlayingOrBuffering = true;
                    _lastReportedSecond = uint.MaxValue;
                    _localClockAnchorSec = (uint)Math.Max(0, playparams.InitialSeekMs / 1000);
                    _localClockAnchorTick = Environment.TickCount64;
                }

                if (!alreadyOnThisId)
                {
                    SuppressExternalEventsFor(3000);
                    // Per OpenHome Playlist:1 spec, SyncSeekId(id) starts playback automatically;
                    // do not call SyncPlay() immediately after (Auralic Aries G2.2 can stall into Paused).
                    _playlist.SyncSeekId(existing.OhId);
                    if (playparams.InitialSeekMs >= 1000)
                    {
                        try { _playlist.SyncSeekSecondAbsolute((uint)(playparams.InitialSeekMs / 1000)); } catch { }
                    }
                    if (playparams.StartPaused)
                    {
                        try { _playlist.SyncPause(); } catch { }
                    }
                    else
                    {
                        SchedulePlayingFallbackCheck(session, existing);
                    }
                }

                ReportSlotPlayingIfNeeded(existing, playparams.StartPaused);
                if (queueSnapshot.Count > 0)
                {
                    _synchronizer.ReconcileTail(_playlist, existing.OhId, queueSnapshot, zoneId, localIp);
                }
                _synchronizer.TriggerCloudPrefetchAhead(existing.Token);
                OpenHomeLog.Info($"Instant RAM-cache jump to existing ohId={existing.OhId} ('{existing.Snapshot.DidlMeta.Title}')");
                return;
            }

            // Fresh album/playlist upload path
            PlaylistQueueSlot activeSlot = _synchronizer.CreateAndRegisterSlot(key, media, activeSnapshot, zoneId, url, isLiveChannel, localIp);
            activeSlot.BindRoonPlayback(trackid, url, playparams, cbFeedback);

            var upcomingSlots = new List<PlaylistQueueSlot>();
            if (!isLiveChannel && queueSnapshot.Count > 1)
            {
                int skipStart = queueSnapshot[0].Key.MatchesSameTrack(key) ? 1 : 0;
                for (int i = skipStart; i < queueSnapshot.Count && upcomingSlots.Count < _synchronizer.EffectiveQueueDepth - 1; i++)
                {
                    var (upKey, upTrack, upSnap) = queueSnapshot[i];
                    if (upKey.MatchesSameTrack(key) && i == 0) continue;
                    upcomingSlots.Add(_synchronizer.CreateAndRegisterSlot(upKey, upTrack, upSnap, zoneId, null, false, localIp));
                }
            }

            lock (_stateLock)
            {
                _activeSlot = activeSlot;
                _lastTransportState = "Stopped";
                _isStoppedByRoon = false;
                _isPausedByRoon = playparams.StartPaused;
                _isPlayingOrBuffering = true;
                _lastReportedSecond = uint.MaxValue;
                _localClockAnchorSec = (uint)Math.Max(0, playparams.InitialSeekMs / 1000);
                _localClockAnchorTick = Environment.TickCount64;
            }

            SuppressExternalEventsFor(3500);
            _synchronizer.ReplaceAndStart(_playlist, activeSlot, upcomingSlots, playparams.InitialSeekMs, playparams.StartPaused);
            lock (_stateLock)
            {
                if (_activeSlot == activeSlot && activeSlot.OhId != 0)
                {
                    _lastRendererId = activeSlot.OhId;
                }
            }
            SuppressExternalEventsFor(2500);

            if (playparams.StartPaused)
            {
                FireFeedbackOnTransportThread(cbFeedback, new RoonPlayFeedback(PlayFeedbackType.StartPaused));
            }
            else if (OpenHomeConfig.Current.StartupBufferAllowanceMs > 0)
            {
                // Startup allowance window so Tesla G3 / OpenHome renderers can burst-fill RAM before GENA Playing arrives.
                SchedulePlayingFallbackCheck(session, activeSlot);
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error($"OpenHome Play failed for track '{trackid}'", ex);
            lock (_stateLock)
            {
                if (_activeSlot?.RoonTrackId == trackid)
                {
                    _activeSlot = null;
                    _isPlayingOrBuffering = false;
                }
            }
            _transportCx.Post(() =>
            {
                PlaybackStartError?.Invoke(this, new PlaybackFailure { Message = ex.Message, Exception = ex });
                cbFeedback(new RoonPlayFeedback(PlayFeedbackType.StoppedOpenFailed));
            });
        }
    }

    private void ExecuteQueueCommand(
        QueueTrackKey key,
        IPlayable media,
        TrackSnapshot snapshot,
        Sooid zoneId,
        string trackid,
        string url,
        RoonPlayParameters playparams,
        Action<RoonPlayFeedback> cbFeedback,
        string? localIp)
    {
        uint activeOhId;
        lock (_stateLock)
        {
            activeOhId = _activeSlot?.OhId ?? 0;
        }
        if (activeOhId == 0)
        {
            return;
        }

        try
        {
            PlaylistQueueSlot nextSlot = _synchronizer.BindOrAppendNext(
                _playlist,
                activeOhId,
                key,
                media,
                snapshot,
                zoneId,
                trackid,
                url,
                playparams,
                cbFeedback,
                localIp);

            int? lenMs = ResolveLengthMs(nextSlot);
            if (lenMs.HasValue && lenMs.Value > 0)
            {
                FireFeedbackOnTransportThread(cbFeedback, new RoonPlayFeedback(PlayFeedbackType.Length, lengthms: lenMs.Value));
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"OpenHome Queue bind failed for '{trackid}': {ex.Message}");
        }
    }

    private void EnsurePlaylistSourceSelected()
    {
        try
        {
            bool standby = false;
            try { standby = _deviceContext.ProductProxy.PropertyStandby(); }
            catch
            {
                try { _deviceContext.ProductProxy.SyncStandby(out standby); } catch { }
            }
            if (standby)
            {
                _deviceContext.ProductProxy.SyncSetStandby(false);
            }

            if (_deviceContext.PlaylistSourceIndex.HasValue)
            {
                uint currentIdx = uint.MaxValue;
                try { currentIdx = _deviceContext.ProductProxy.PropertySourceIndex(); }
                catch
                {
                    try { _deviceContext.ProductProxy.SyncSourceIndex(out currentIdx); } catch { }
                }
                uint target = (uint)_deviceContext.PlaylistSourceIndex.Value;
                if (currentIdx != target)
                {
                    _deviceContext.ProductProxy.SyncSetSourceIndex(target);
                }
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Debug($"EnsurePlaylistSourceSelected warning: {ex.Message}");
        }
    }

    private void SchedulePlayingFallbackCheck(long session, PlaylistQueueSlot slot)
    {
        int delayMs = Math.Max(1500, OpenHomeConfig.Current.StartupBufferAllowanceMs + 1000);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_disposed || session != Volatile.Read(ref _playSessionSeq))
            {
                return;
            }

            bool needsPoll;
            lock (_stateLock)
            {
                needsPoll = !_monitoringSuspended &&
                            _activeSlot == slot &&
                            !_isStoppedByRoon &&
                            !_isPausedByRoon &&
                            (!slot.PlayingReported || !_lastTransportState.Equals("Playing", StringComparison.OrdinalIgnoreCase));
            }

            if (needsPoll)
            {
                try
                {
                    _playlist.SyncTransportState(out string state);
                    if (state.Equals("Playing", StringComparison.OrdinalIgnoreCase))
                    {
                        lock (_stateLock) { _lastTransportState = "Playing"; }
                        ReportSlotPlayingIfNeeded(slot, startPaused: false);
                    }
                    else if (state.Equals("Paused", StringComparison.OrdinalIgnoreCase) ||
                             state.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
                    {
                        OpenHomeLog.Info($"Renderer still in '{state}' after SeekId for ohId={slot.OhId}; issuing recovery SyncPlay().");
                        SuppressExternalEventsFor(2000);
                        _playlist.SyncPlay();
                    }
                }
                catch
                {
                }
            }
        });
    }

    // ---- OpenHome GENA Event Handlers ----

    private void OnPlaylistEvent()
    {
        OnPlaylistIdChanged();
        OnPlaylistTransportStateChanged();
    }

    private void OnPlaylistTransportStateChanged()
    {
        if (_disposed) return;

        string state;
        try { state = _playlist.PropertyTransportState(); }
        catch { return; }

        ApplyPlaylistTransportState(state, fromGena: true);
    }

    private void ApplyPlaylistTransportState(string state, bool fromGena)
    {
        if (_disposed || string.IsNullOrWhiteSpace(state)) return;

        PlaylistQueueSlot? active;
        bool stoppedByRoon;
        bool pausedByRoon;
        string prevState;

        lock (_stateLock)
        {
            if (_monitoringSuspended)
            {
                return;
            }
            prevState = _lastTransportState;
            if (!fromGena && state.Equals(prevState, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _lastTransportState = state;
            active = _activeSlot;
            stoppedByRoon = _isStoppedByRoon;
            pausedByRoon = _isPausedByRoon;
        }

        OpenHomeLog.Debug($"{(fromGena ? "GENA" : "Poll")} Playlist:1 TransportState: {prevState} -> {state}");

        if (active == null || stoppedByRoon)
        {
            return;
        }

        if (state.Equals("Playing", StringComparison.OrdinalIgnoreCase))
        {
            if (pausedByRoon && !IsExternalEventSuppressed())
            {
                lock (_stateLock) { _isPausedByRoon = false; }
                _transportCx.Post(() => TransportControl?.Invoke("play"));
            }
            ReportSlotPlayingIfNeeded(active, startPaused: false);
        }
        else if (state.Equals("Paused", StringComparison.OrdinalIgnoreCase))
        {
            if (IsExternalEventSuppressed())
            {
                OpenHomeLog.Debug("Ignoring transient Paused state during Roon-initiated play/seek/pause transition.");
                return;
            }
            if (!pausedByRoon)
            {
                lock (_stateLock) { _isPausedByRoon = true; }
                _transportCx.Post(() => TransportControl?.Invoke("pause"));
            }
        }
        else if (state.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
        {
            // Ignore Stopped echoes from our own ReplaceAndStart/SyncStop or before the track actually started playing.
            if (IsExternalEventSuppressed() || !active.PlayingReported || active.OhId == 0)
            {
                OpenHomeLog.Debug($"Ignoring transient Stopped state (suppressed={IsExternalEventSuppressed()}, playingReported={active.PlayingReported}, ohId={active.OhId}).");
                return;
            }

            // Natural end of final track in queue!
            bool wasActive = prevState.Equals("Playing", StringComparison.OrdinalIgnoreCase) ||
                             prevState.Equals("Buffering", StringComparison.OrdinalIgnoreCase);

            if (wasActive && !active.TerminalFeedbackSent)
            {
                // Double-check whether renderer already advanced to a next slot.
                uint currentId = 0;
                try { currentId = _playlist.PropertyId(); } catch { }
                if (currentId != 0 && currentId != active.OhId)
                {
                    HandleRendererTrackAdvance(currentId);
                    return;
                }

                active.TerminalFeedbackSent = true;
                lock (_stateLock)
                {
                    _activeSlot = null;
                    _isPlayingOrBuffering = false;
                }
                ClearSignalPathOnTransportThread();
                FireFeedbackOnTransportThread(active.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.StoppedNaturally));
            }
        }
    }

    private void OnPlaylistIdChanged()
    {
        if (_disposed) return;

        uint newId;
        try { newId = _playlist.PropertyId(); }
        catch { return; }

        if (newId == 0) return;
        HandleRendererTrackAdvance(newId);
    }

    private void HandleRendererTrackAdvance(uint newOhId)
    {
        PlaylistQueueSlot? oldActive;
        bool stoppedByRoon;
        lock (_stateLock)
        {
            if (_monitoringSuspended || newOhId == _lastRendererId)
            {
                return;
            }
            _lastRendererId = newOhId;
            oldActive = _activeSlot;
            stoppedByRoon = _isStoppedByRoon;
        }

        if (oldActive == null || stoppedByRoon || oldActive.OhId == 0 || newOhId == oldActive.OhId)
        {
            return;
        }

        PlaylistQueueSlot? expectedNext = _synchronizer.GetNextAfter(oldActive.OhId);
        if (expectedNext != null && expectedNext.OhId == newOhId)
        {
            OpenHomeLog.Info($"Gapless OpenHome advance: ohId {oldActive.OhId} -> {newOhId} ('{expectedNext.Snapshot.DidlMeta.Title}')");

            if (expectedNext.FeedbackCallback != null)
            {
                // Standard gapless advance: notify Roon OnToNext -> Zone swaps _ll_current = _ll_next!
                lock (_stateLock)
                {
                    _activeSlot = expectedNext;
                    _lastReportedSecond = uint.MaxValue;
                    _localClockAnchorSec = 0;
                    _localClockAnchorTick = Environment.TickCount64;
                }
                oldActive.TerminalFeedbackSent = true;
                FireFeedbackOnTransportThread(oldActive.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.OnToNext));
                ReportSlotPlayingIfNeeded(expectedNext, startPaused: false);
                ScheduleQueueReconciliation();
                _synchronizer.TriggerCloudPrefetchAhead(expectedNext.Token);
            }
            else
            {
                // Very short track transitioned before Roon sent Play(PlayMode.Queue):
                // send StoppedNaturally so Roon calls _Advance() -> Play(PlayMode.Play) which attaches instantly!
                oldActive.TerminalFeedbackSent = true;
                FireFeedbackOnTransportThread(oldActive.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.StoppedNaturally));
            }
            return;
        }

        // User skipped from Aries front panel / IR remote / Lightning app
        if (IsExternalEventSuppressed())
        {
            OpenHomeLog.Debug($"Ignoring stale GENA ohId={newOhId} during Roon-initiated transition to ohId={oldActive.OhId}.");
            return;
        }

        PlaylistQueueSlot? jumpedSlot = _synchronizer.FindByOhId(newOhId);
        if (jumpedSlot != null)
        {
            OpenHomeLog.Info($"External OpenHome track jump detected to ohId={newOhId} ('{jumpedSlot.Snapshot.DidlMeta.Title}')");
            List<PlaylistQueueSlot> slots = _synchronizer.SnapshotSlots();
            int oldIdx = slots.FindIndex(s => s.OhId == oldActive.OhId);
            int newIdx = slots.FindIndex(s => s.OhId == newOhId);
            if (oldIdx >= 0 && newIdx == oldIdx - 1)
            {
                _transportCx.Post(() => TransportControl?.Invoke("previous"));
            }
            else if (oldIdx >= 0 && newIdx > oldIdx)
            {
                _transportCx.Post(() => TransportControl?.Invoke("next"));
            }
        }
    }

    private void OnTimeSecondsChanged()
    {
        if (_disposed || _time == null) return;

        uint seconds;
        try { seconds = _time.PropertySeconds(); }
        catch { return; }

        Interlocked.Exchange(ref _lastTimeEventTick, Environment.TickCount64);
        ReportTimeSecond(seconds);
    }

    private void ReportTimeSecond(uint seconds)
    {
        PlaylistQueueSlot? active;
        lock (_stateLock)
        {
            if (_monitoringSuspended || _isStoppedByRoon || _isPausedByRoon || !_isPlayingOrBuffering || _activeSlot == null)
            {
                return;
            }
            if (seconds == _lastReportedSecond)
            {
                return;
            }
            _lastReportedSecond = seconds;
            active = _activeSlot;
        }

        if (!active.PlayingReported && seconds > 0)
        {
            ReportSlotPlayingIfNeeded(active, startPaused: false);
        }

        FireFeedbackOnTransportThread(active.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.Time, seekms: (int)(seconds * 1000)));
    }

    /// <summary>
    /// Manages monitoring mode ("always", "quiet", "client_only"):
    /// - "client_only": suspends ALL OpenHome GENA subscriptions and SOAP polling after all Roon Remote
    ///   clients close (100% network silence), then re-subscribes and resyncs seamlessly on client reconnect.
    /// - "quiet": zero Time:1 GENA/SOAP traffic during tracks; ticks progress locally on S26.
    /// - "always": zero-traffic when GENA is healthy; falls back to SOAP SyncTime/Playlist watchdog if GENA drops.
    /// </summary>
    private async Task TimeWatchdogLoopAsync()
    {
        int fallbackTicks = 0;
        bool suspendQueued = false;
        bool resumeQueued = false;

        while (!_disposed && !_disposeCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_disposed) break;

            long now = Environment.TickCount64;
            string mode = OpenHomeConfig.Current.MonitoringMode;

            if (mode == "client_only")
            {
                int activeClients;
                try
                {
                    activeClients = await RoonInternals.CountActiveRoonClientsAsync(_state, _disposeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                bool isSuspended;
                lock (_stateLock) { isSuspended = _monitoringSuspended; }

                if (activeClients == 0)
                {
                    resumeQueued = false;
                    if (_noClientsSinceTick == 0)
                    {
                        _noClientsSinceTick = now;
                    }

                    if (!isSuspended && !suspendQueued && (now - _noClientsSinceTick) >= OpenHomeConfig.Current.ClientIdleSuspendMs)
                    {
                        suspendQueued = true;
                        EnqueueCommand(() =>
                        {
                            SuspendMonitoringCommand();
                            return Task.CompletedTask;
                        });
                    }

                    if (isSuspended || suspendQueued)
                    {
                        fallbackTicks = 0;
                        continue;
                    }
                }
                else
                {
                    _noClientsSinceTick = 0;
                    suspendQueued = false;
                    if (isSuspended && !resumeQueued)
                    {
                        resumeQueued = true;
                        int clientCount = activeClients;
                        EnqueueCommand(() =>
                        {
                            ResumeMonitoringAndResyncCommand(clientCount);
                            return Task.CompletedTask;
                        });
                        fallbackTicks = 0;
                        continue;
                    }
                    if (!isSuspended)
                    {
                        resumeQueued = false;
                    }
                }
            }

            bool shouldMonitor;
            PlaylistQueueSlot? activeSlot;
            uint anchorSec;
            long anchorTick;
            lock (_stateLock)
            {
                shouldMonitor = !_monitoringSuspended && !_isStoppedByRoon && !_isPausedByRoon && _isPlayingOrBuffering && _activeSlot != null;
                activeSlot = _activeSlot;
                anchorSec = _localClockAnchorSec;
                anchorTick = _localClockAnchorTick;
            }
            if (!shouldMonitor || activeSlot == null)
            {
                fallbackTicks = 0;
                continue;
            }

            if (mode == "quiet")
            {
                if (anchorTick > 0)
                {
                    uint elapsed = (uint)Math.Max(0, (now - anchorTick) / 1000);
                    uint estSec = anchorSec + elapsed;
                    int? lenMs = ResolveLengthMs(activeSlot);
                    if (lenMs.HasValue && lenMs.Value > 0)
                    {
                        estSec = Math.Min(estSec, (uint)(lenMs.Value / 1000));
                    }
                    ReportTimeSecond(estSec);
                }
                continue;
            }

            long lastGena = Volatile.Read(ref _lastTimeEventTick);
            if (lastGena != 0 && (now - lastGena) < 2500)
            {
                fallbackTicks = 0;
                continue;
            }

            fallbackTicks++;
            if (fallbackTicks == 1)
            {
                OpenHomeLog.Debug("Time:1 GENA silent >=2.5s while playing; activating SOAP SyncTime watchdog fallback.");
            }

            if (_time != null)
            {
                try
                {
                    _time.SyncTime(out uint _, out uint _, out uint sec);
                    ReportTimeSecond(sec);
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Debug($"Watchdog Time:1.SyncTime warning: {ex.Message}");
                }
            }

            // Every 3 seconds during fallback, also verify Playlist:1 Id & TransportState in case Playlist GENA dropped too.
            if (fallbackTicks % 3 == 0)
            {
                try
                {
                    _playlist.SyncId(out uint curId);
                    if (curId != 0)
                    {
                        HandleRendererTrackAdvance(curId);
                    }
                    _playlist.SyncTransportState(out string state);
                    ApplyPlaylistTransportState(state, fromGena: false);
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Debug($"Watchdog Playlist:1 poll warning: {ex.Message}");
                }
            }

            // Periodically attempt to self-heal Time:1 GENA subscription (at most once every 60s).
            if (_time != null && fallbackTicks >= 10)
            {
                long lastResub = Volatile.Read(ref _lastTimeResubscribeTick);
                if (lastResub == 0 || (now - lastResub) >= 60_000)
                {
                    Interlocked.Exchange(ref _lastTimeResubscribeTick, now);
                    try
                    {
                        OpenHomeLog.Info("Attempting to re-subscribe OpenHome Time:1 GENA events...");
                        _time.Unsubscribe();
                        _time.Subscribe();
                    }
                    catch (Exception ex)
                    {
                        OpenHomeLog.Debug($"Time:1 GENA re-subscribe failed (SOAP watchdog stays active): {ex.Message}");
                    }
                }
            }
        }
    }

    private void SuspendMonitoringCommand()
    {
        if (_disposed) return;

        lock (_stateLock)
        {
            if (_monitoringSuspended)
            {
                return;
            }
            _monitoringSuspended = true;
        }

        if (_time != null && _timeSubscribed)
        {
            try { _time.Unsubscribe(); } catch { }
            _timeSubscribed = false;
        }
        if (_info != null && _infoSubscribed)
        {
            try { _info.Unsubscribe(); } catch { }
            _infoSubscribed = false;
        }
        if (_playlistSubscribed)
        {
            try { _playlist.Unsubscribe(); } catch { }
            _playlistSubscribed = false;
        }

        _integration.SuspendMonitoring();
        _deviceContext.SuspendProductMonitoring();

        OpenHomeLog.Info($"No active Roon clients for {OpenHomeConfig.Current.ClientIdleSuspendMs}ms; suspended all OpenHome GENA/SOAP monitoring for '{_deviceContext.Device.DescriptiveName}' (network silent).");
    }

    private void ResumeSubscriptionsIfSuspended()
    {
        bool wasSuspended;
        lock (_stateLock)
        {
            wasSuspended = _monitoringSuspended;
            _monitoringSuspended = false;
        }
        if (!wasSuspended || _disposed)
        {
            return;
        }

        SuppressExternalEventsFor(3500);
        _deviceContext.ResumeProductMonitoring();
        _integration.ResumeMonitoring();

        if (!_playlistSubscribed)
        {
            try
            {
                _playlist.Subscribe();
                _playlistSubscribed = true;
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"Playlist:1 re-subscribe failed: {ex.Message}");
            }
        }
        if (_time != null && !_timeSubscribed && OpenHomeConfig.Current.MonitoringMode != "quiet")
        {
            try
            {
                _time.Subscribe();
                _timeSubscribed = true;
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"Time:1 re-subscribe warning: {ex.Message}");
            }
        }
        if (_info != null && !_infoSubscribed)
        {
            try
            {
                _info.Subscribe();
                _infoSubscribed = true;
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"Info:1 re-subscribe warning: {ex.Message}");
            }
        }

        Interlocked.Exchange(ref _lastTimeEventTick, Environment.TickCount64);
    }

    private void ResumeMonitoringAndResyncCommand(int activeClients)
    {
        if (_disposed) return;

        bool wasSuspended;
        lock (_stateLock) { wasSuspended = _monitoringSuspended; }
        if (!wasSuspended) return;

        OpenHomeLog.Info($"Roon client connected (active={activeClients}); resuming OpenHome monitoring for '{_deviceContext.Device.DescriptiveName}'...");
        ResumeSubscriptionsIfSuspended();

        PlaylistQueueSlot? active;
        bool stoppedByRoon;
        bool pausedByRoon;
        lock (_stateLock)
        {
            active = _activeSlot;
            stoppedByRoon = _isStoppedByRoon;
            pausedByRoon = _isPausedByRoon;
        }

        if (active == null || stoppedByRoon)
        {
            return;
        }

        uint liveOhId = 0;
        string liveState = string.Empty;
        uint liveSec = 0;

        try { _playlist.SyncId(out liveOhId); }
        catch (Exception ex) { OpenHomeLog.Debug($"Reconnect SyncId warning: {ex.Message}"); }

        try { _playlist.SyncTransportState(out liveState); }
        catch (Exception ex) { OpenHomeLog.Debug($"Reconnect SyncTransportState warning: {ex.Message}"); }

        if (_time != null)
        {
            try { _time.SyncTime(out uint _, out uint _, out liveSec); }
            catch (Exception ex) { OpenHomeLog.Debug($"Reconnect SyncTime warning: {ex.Message}"); }
        }

        OpenHomeLog.Info($"Reconnect resync from renderer: ohId={liveOhId} (Roon had {active.OhId}), state={liveState}, sec={liveSec}");

        if (liveState.Equals("Stopped", StringComparison.OrdinalIgnoreCase))
        {
            lock (_stateLock)
            {
                _lastTransportState = "Stopped";
                _lastRendererId = liveOhId;
                _activeSlot = null;
                _isPlayingOrBuffering = false;
                _isPausedByRoon = false;
                _isStoppedByRoon = true;
            }
            if (!active.TerminalFeedbackSent)
            {
                active.TerminalFeedbackSent = true;
                ClearSignalPathOnTransportThread();
                // Use StoppedUser (not StoppedNaturally) so Roon stops cleanly instead of advancing and auto-playing the next track.
                FireFeedbackOnTransportThread(active.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.StoppedUser));
            }
            return;
        }

        if (liveOhId == 0 || liveOhId == active.OhId)
        {
            lock (_stateLock)
            {
                _lastTransportState = string.IsNullOrEmpty(liveState) ? _lastTransportState : liveState;
                if (liveOhId != 0) _lastRendererId = liveOhId;
                _lastReportedSecond = uint.MaxValue;
                _localClockAnchorSec = liveSec;
                _localClockAnchorTick = Environment.TickCount64;
            }

            if (liveState.Equals("Paused", StringComparison.OrdinalIgnoreCase) && !pausedByRoon)
            {
                lock (_stateLock) { _isPausedByRoon = true; }
                _transportCx.Post(() => TransportControl?.Invoke("pause"));
            }
            else if (liveState.Equals("Playing", StringComparison.OrdinalIgnoreCase))
            {
                if (pausedByRoon)
                {
                    lock (_stateLock) { _isPausedByRoon = false; }
                    _transportCx.Post(() => TransportControl?.Invoke("play"));
                }
                ReportSlotPlayingIfNeeded(active, startPaused: false);
                ReportTimeSecond(liveSec);
            }
            return;
        }

        // Renderer moved to a later (or different) track while clients were closed!
        PlaylistQueueSlot? liveSlot = _synchronizer.FindByOhId(liveOhId);
        PlaylistQueueSlot? expectedNext = _synchronizer.GetNextAfter(active.OhId);

        if (liveSlot != null && expectedNext != null && liveSlot.OhId == expectedNext.OhId && expectedNext.FeedbackCallback != null)
        {
            bool isPausedLive = liveState.Equals("Paused", StringComparison.OrdinalIgnoreCase);
            lock (_stateLock)
            {
                _activeSlot = expectedNext;
                _lastRendererId = liveOhId;
                _lastTransportState = string.IsNullOrEmpty(liveState) ? "Playing" : liveState;
                _isPausedByRoon = isPausedLive;
                _lastReportedSecond = uint.MaxValue;
                _localClockAnchorSec = liveSec;
                _localClockAnchorTick = Environment.TickCount64;
            }
            active.TerminalFeedbackSent = true;
            FireFeedbackOnTransportThread(active.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.OnToNext));
            ReportSlotPlayingIfNeeded(expectedNext, startPaused: false);
            FireFeedbackOnTransportThread(expectedNext.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.Time, seekms: (int)(liveSec * 1000)));
            if (isPausedLive)
            {
                _transportCx.Post(() => TransportControl?.Invoke("pause"));
            }
            ScheduleQueueReconciliation();
            return;
        }

        if (liveSlot != null && liveSlot.Media is RoonTransportTrack targetTrack)
        {
            lock (_stateLock)
            {
                _lastRendererId = liveOhId;
                _lastTransportState = string.IsNullOrEmpty(liveState) ? "Playing" : liveState;
                _resyncAttachOhId = liveOhId;
                _resyncAttachSec = liveSec;
                _resyncAttachState = _lastTransportState;
                _resyncAttachExpiresTick = Environment.TickCount64 + 8000;
            }
            SuppressExternalEventsFor(4000);

            _transportCx.Post(() =>
            {
                if (_disposed) return;
                try
                {
                    RoonZone? zone = RoonInternals.GetZone(_endpoint);
                    if (zone?.Queue is RoonQueueApi apiQueue)
                    {
                        apiQueue.PlayFromHere(targetTrack);
                    }
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Warn($"Reconnect PlayFromHere failed for ohId={liveOhId}: {ex.Message}");
                }
            });
        }
    }

    private void OnInfoMetatextChanged()
    {
        if (_disposed || _info == null) return;
        string? metatext;
        try { metatext = _info.PropertyMetatext(); }
        catch { return; }

        PlaylistQueueSlot? active;
        lock (_stateLock) { active = _activeSlot; }
        if (active == null || !active.IsLiveChannel || string.IsNullOrWhiteSpace(metatext))
        {
            return;
        }

        FireFeedbackOnTransportThread(active.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.Info, name: "title", value: metatext));
    }

    private void OnInfoDetailsChanged()
    {
        if (_disposed || _info == null) return;
        PlaylistQueueSlot? active;
        lock (_stateLock) { active = _activeSlot; }
        if (active == null) return;
        UpdateSignalPathOnTransportThread(active);
    }

    private void OnDeviceLostControl(SongcastDirectDevice dev, bool isMaster, string reason)
    {
        if (_disposed || !isMaster) return;

        PlaylistQueueSlot? active;
        lock (_stateLock)
        {
            active = _activeSlot;
            _activeSlot = null;
            _isPlayingOrBuffering = false;
            _isStoppedByRoon = true;
        }

        ClearSignalPathOnTransportThread();
        if (active != null && !active.TerminalFeedbackSent)
        {
            active.TerminalFeedbackSent = true;
            FireFeedbackOnTransportThread(active.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.StoppedLostEndpoint, reason: reason));
        }
    }

    // ---- Roon Queue Synchronization Subscription ----

    private void AttachZoneQueueSubscription()
    {
        RoonZone? zone = RoonInternals.GetZone(_endpoint);
        RoonQueueApi? apiQueue = zone?.Queue;
        if (apiQueue == null || ReferenceEquals(apiQueue, _subscribedQueue))
        {
            return;
        }

        if (_subscribedQueue != null)
        {
            _subscribedQueue.Changed -= OnRoonQueueChanged;
        }

        _subscribedQueue = apiQueue;
        _subscribedQueue.Changed += OnRoonQueueChanged;
    }

    private void OnRoonQueueChanged(RoonQueueApi queue)
    {
        _ = queue;
        ScheduleQueueReconciliation();
    }

    private void ScheduleQueueReconciliation()
    {
        if (_disposed) return;

        bool hasActive;
        lock (_stateLock)
        {
            hasActive = _activeSlot != null && !_activeSlot.IsLiveChannel && !_isStoppedByRoon;
        }
        if (!hasActive)
        {
            return;
        }

        long version = Interlocked.Increment(ref _reconcileVersion);
        int debounceMs = OpenHomeConfig.Current.QueueReconcileDebounceMs;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(debounceMs, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (_disposed || version != Volatile.Read(ref _reconcileVersion))
            {
                return;
            }

            _transportCx.Post(() =>
            {
                if (_disposed || version != Volatile.Read(ref _reconcileVersion))
                {
                    return;
                }

                PlaylistQueueSlot? active;
                lock (_stateLock)
                {
                    active = _activeSlot;
                }
                if (active == null || active.OhId == 0 || active.IsLiveChannel)
                {
                    return;
                }

                string? localIp = RoonInternals.GetLocalIpAddress(RoonInternals.GetSongcastDirect(_deviceContext.Device));
                int roonHttpPort = _state.Server.HttpPort;
                Sooid zoneId = RoonInternals.GetZone(_endpoint)?.ZoneId ?? Sooid.Empty;
                List<(QueueTrackKey Key, RoonTransportTrack Track, TrackSnapshot Snapshot)> snapshot =
                    _synchronizer.CaptureUpcomingFromRoonQueue(active.Media, _synchronizer.EffectiveQueueDepth, localIp, roonHttpPort);
                uint activeOhId = active.OhId;

                EnqueueCommand(() =>
                {
                    if (_disposed || version != Volatile.Read(ref _reconcileVersion))
                    {
                        return Task.CompletedTask;
                    }
                    _synchronizer.ReconcileTail(_playlist, activeOhId, snapshot, zoneId, localIp);
                    return Task.CompletedTask;
                });
            });
        });
    }

    // ---- Signal Path & PlayFeedback Helpers ----

    private void ReportSlotPlayingIfNeeded(PlaylistQueueSlot slot, bool startPaused)
    {
        if (!slot.LengthReported)
        {
            int? lenMs = ResolveLengthMs(slot);
            if (lenMs.HasValue && lenMs.Value > 0)
            {
                slot.LengthReported = true;
                FireFeedbackOnTransportThread(slot.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.Length, lengthms: lenMs.Value));
            }
        }

        if (!startPaused && !slot.PlayingReported)
        {
            slot.PlayingReported = true;
            UpdateSignalPathOnTransportThread(slot);
            FireFeedbackOnTransportThread(slot.FeedbackCallback, new RoonPlayFeedback(PlayFeedbackType.Playing));
        }
    }

    private int? ResolveLengthMs(PlaylistQueueSlot slot)
    {
        if (slot.PlayParams?.LengthMs > 0)
        {
            return slot.PlayParams.LengthMs;
        }
        if (slot.Snapshot.DidlMeta.DurationSeconds is > 0)
        {
            return slot.Snapshot.DidlMeta.DurationSeconds.Value * 1000;
        }
        if (_time != null)
        {
            try
            {
                uint dur = _time.PropertyDuration();
                if (dur > 0) return (int)(dur * 1000);
            }
            catch { }
        }
        return null;
    }

    private void UpdateSignalPathOnTransportThread(PlaylistQueueSlot slot)
    {
        int? sr = slot.Snapshot.DidlMeta.SampleRate;
        int? bits = slot.Snapshot.DidlMeta.BitDepth;
        int? ch = slot.Snapshot.DidlMeta.Channels ?? 2;
        string format = ProtocolInfoMatcher.ToRoonSourceFormatName(slot.Snapshot.FileFormat ?? slot.Extension);
        MediaSource? contentSource = slot.Snapshot.ContentSource ?? slot.PlayParams?.ContentSource;

        // Enrich with actual renderer decoder telemetry from OpenHome Info:1 when available.
        if (_info != null)
        {
            try
            {
                uint infoSr = _info.PropertySampleRate();
                uint infoBits = _info.PropertyBitDepth();
                if (infoSr > 0) sr = (int)infoSr;
                if (infoBits > 0) bits = (int)infoBits;
            }
            catch { }
        }

        _transportCx.Post(() =>
        {
            if (_disposed) return;

            var sourceElem = new Roon.Broker.Transport.SourceSignalPathElement(
                format: format,
                sample_rate: sr,
                bits_per_sample: bits,
                channels: ch,
                is_dts: slot.PlayParams?.IsDts ?? false,
                bitrate: slot.PlayParams?.BitRate,
                content_source: contentSource,
                mqa_sample_rate: slot.PlayParams?.MQASampleRate);

            var outputElem = new Roon.Broker.Transport.OutputSignalPathElement(
                type: OutputSignalPathElementType.Songcast,
                quality: SignalPathQuality.Lossless,
                model: _deviceContext.Device.DescriptiveName,
                sub_type: "OpenHome Playlist");

            var all = new RoonSignalPathElement[] { sourceElem, outputElem };
            RoonInternals.UpdateSignalPath(_signalPath, all);
            RoonInternals.UpdateEndpointSignalPath(_endpoint, new RoonSignalPathElement[] { sourceElem }, new RoonSignalPathElement[] { outputElem });
        });
    }

    private void ClearSignalPathOnTransportThread()
    {
        _transportCx.Post(() =>
        {
            if (_disposed) return;
            RoonInternals.ClearSignalPath(_signalPath);
            RoonInternals.ClearEndpointSignalPath(_endpoint);
        });
    }

    private void FireFeedbackOnTransportThread(Action<RoonPlayFeedback>? cb, RoonPlayFeedback fb)
    {
        if (cb == null || _disposed)
        {
            return;
        }
        _transportCx.Post(() =>
        {
            if (!_disposed)
            {
                cb(fb);
            }
        });
    }

    private void SuppressExternalEventsFor(int durationMs)
    {
        long target = Environment.TickCount64 + durationMs;
        while (true)
        {
            long cur = Volatile.Read(ref _suppressExternalEventsUntilTick);
            if (cur >= target) return;
            if (Interlocked.CompareExchange(ref _suppressExternalEventsUntilTick, target, cur) == cur) return;
        }
    }

    private bool IsExternalEventSuppressed()
    {
        return Environment.TickCount64 < Volatile.Read(ref _suppressExternalEventsUntilTick);
    }

    private void EnqueueCommand(Func<Task> action)
    {
        _commandQueue.Writer.TryWrite(action);
    }

    private async Task CommandWorkerLoopAsync()
    {
        try
        {
            await foreach (Func<Task> cmd in _commandQueue.Reader.ReadAllAsync(_disposeCts.Token).ConfigureAwait(false))
            {
                try
                {
                    await cmd().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Error("OpenHome command worker exception", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _disposeCts.Cancel();
        _commandQueue.Writer.TryComplete();

        _deviceContext.Device.LostControl -= OnDeviceLostControl;
        if (_subscribedQueue != null)
        {
            _subscribedQueue.Changed -= OnRoonQueueChanged;
            _subscribedQueue = null;
        }

        try { _playlist.SyncStop(); } catch { }
        try { _playlist.Unsubscribe(); } catch { }
        try { _playlist.Dispose(); } catch { }

        if (_time != null)
        {
            try { _time.Unsubscribe(); } catch { }
            try { _time.Dispose(); } catch { }
        }

        if (_info != null)
        {
            try { _info.Unsubscribe(); } catch { }
            try { _info.Dispose(); } catch { }
        }

        _synchronizer.ClearAllRegisteredSlots();
        _disposeCts.Dispose();
        OpenHomeLog.Info($"OpenHomePlaylistZonePlayer disposed for '{_deviceContext.Device.DescriptiveName}'");
    }
}
