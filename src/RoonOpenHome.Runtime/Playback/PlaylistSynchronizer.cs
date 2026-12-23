using OpenHome.Net.ControlPoint.Proxies;
using RoonOpenHome.Config;
using RoonOpenHome.Discovery;
using RoonOpenHome.Logging;
using RoonOpenHome.Media;
using RoonOpenHome.Reflection;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonEndpoint = Roon.Broker.Transport.Endpoint;
using RoonPlayFeedback = Roon.Audio.PlayFeedback;
using RoonPlayParameters = Roon.Broker.PlayParameters;
using RoonQueue = Roon.Broker.Transport.Queue;
using RoonTransportItem = Roon.Broker.Transport.TransportItem;
using RoonTransportTrack = Roon.Broker.Transport.TransportTrack;
using RoonZone = Roon.Broker.Transport.Zone;

namespace RoonOpenHome.Playback;

/// <summary>
/// Synchronizes Roon's Zone.Queue (up to configurable openhome_queue_depth, default 50)
/// into the renderer's OpenHome Playlist:1 service so full albums live on-device and
/// renderers like Auralic Aries G2.2 can pre-cache multiple upcoming tracks in RAM.
/// </summary>
internal sealed class PlaylistSynchronizer
{
    private const int KeepPlayedHistoryCount = 2;

    private readonly State _state;
    private readonly RoonEndpoint _endpoint;
    private readonly OpenHomeDeviceContext _deviceContext;
    private readonly AudioMediaHttpServer _httpServer;
    private readonly MediaSourceResolver _resolver;
    private readonly string _zonePrefix;

    private readonly object _slotsLock = new();
    private readonly List<PlaylistQueueSlot> _slots = new();
    private long _tokenSeq;

    public PlaylistSynchronizer(
        State state,
        RoonEndpoint endpoint,
        OpenHomeDeviceContext deviceContext,
        AudioMediaHttpServer httpServer,
        MediaSourceResolver resolver)
    {
        _state = state;
        _endpoint = endpoint;
        _deviceContext = deviceContext;
        _httpServer = httpServer;
        _resolver = resolver;
        _zonePrefix = $"oh_{Guid.NewGuid().ToString("N")[..8]}";
    }

    public int EffectiveQueueDepth
    {
        get
        {
            int configured = OpenHomeConfig.Current.QueueDepth;
            int max = (int)Math.Min(_deviceContext.TracksMax, OpenHomeConfig.MaxQueueDepth);
            return Math.Clamp(configured, OpenHomeConfig.MinQueueDepth, Math.Max(OpenHomeConfig.MinQueueDepth, max));
        }
    }

    public List<PlaylistQueueSlot> SnapshotSlots()
    {
        lock (_slotsLock)
        {
            return new List<PlaylistQueueSlot>(_slots);
        }
    }

    public PlaylistQueueSlot? FindByOhId(uint ohId)
    {
        if (ohId == 0) return null;
        lock (_slotsLock)
        {
            return _slots.FirstOrDefault(s => s.OhId == ohId);
        }
    }

    public PlaylistQueueSlot? FindByKey(QueueTrackKey key)
    {
        lock (_slotsLock)
        {
            return _slots.FirstOrDefault(s => s.Key.MatchesSameTrack(key));
        }
    }

    public PlaylistQueueSlot? GetNextAfter(uint currentOhId)
    {
        lock (_slotsLock)
        {
            int idx = _slots.FindIndex(s => s.OhId == currentOhId);
            if (idx >= 0 && idx + 1 < _slots.Count)
            {
                return _slots[idx + 1];
            }
            return null;
        }
    }

    /// <summary>
    /// Captures the current and upcoming tracks (and immutable TrackSnapshots) from Roon's Zone.Queue.
    /// Must be called on Roon's TransportThread.
    /// </summary>
    public List<(QueueTrackKey Key, RoonTransportTrack Track, TrackSnapshot Snapshot)> CaptureUpcomingFromRoonQueue(
        IPlayable? anchorMedia,
        int maxCount,
        string? localIpAddress,
        int roonHttpPort)
    {
        var result = new List<(QueueTrackKey, RoonTransportTrack, TrackSnapshot)>(Math.Min(maxCount, 64));
        RoonZone? zone = RoonInternals.GetZone(_endpoint);
        if (zone?.Queue == null)
        {
            return result;
        }

        RoonQueue queue = zone.Queue;
        List<RoonTransportItem> items = RoonInternals.GetQueueItems(queue);
        int? cursor = RoonInternals.GetQueueCursor(queue);
        if (items.Count == 0)
        {
            return result;
        }

        int startItemIdx = cursor ?? 0;
        int startTrackIdx = 0;

        // If anchorMedia is a specific TransportTrack in the queue, anchor exactly on it.
        if (anchorMedia is RoonTransportTrack anchorTrack)
        {
            RoonTransportItem? anchorItem = RoonInternals.GetTransportItem(anchorTrack);
            if (anchorItem != null)
            {
                int foundItemIdx = items.IndexOf(anchorItem);
                if (foundItemIdx >= 0)
                {
                    startItemIdx = foundItemIdx;
                    int foundTrackIdx = anchorItem.Tracks.IndexOf(anchorTrack);
                    startTrackIdx = foundTrackIdx >= 0 ? foundTrackIdx : anchorItem.TrackIndex;
                }
            }
        }
        else if (startItemIdx >= 0 && startItemIdx < items.Count)
        {
            startTrackIdx = items[startItemIdx].TrackIndex;
        }

        for (int i = startItemIdx; i < items.Count && result.Count < maxCount; i++)
        {
            RoonTransportItem item = items[i];
            int tStart = (i == startItemIdx) ? Math.Max(0, startTrackIdx) : 0;
            for (int t = tStart; t < item.Tracks.Count && result.Count < maxCount; t++)
            {
                RoonTransportTrack track = item.Tracks[t];
                var key = new QueueTrackKey(item.ItemId, t, track.Track.TrackId);
                TrackSnapshot snap = TrackSnapshot.CaptureOnTransportThread(track, $"q_{item.ItemId}_{t}", localIpAddress, roonHttpPort);
                result.Add((key, track, snap));
            }
        }

        return result;
    }

    public static QueueTrackKey BuildKey(IPlayable? media)
    {
        if (media is RoonTransportTrack tt)
        {
            RoonTransportItem? item = RoonInternals.GetTransportItem(tt);
            int trackIdx = item != null ? Math.Max(0, item.Tracks.IndexOf(tt)) : 0;
            return new QueueTrackKey(item?.ItemId ?? 0, trackIdx, tt.Track.TrackId);
        }
        return new QueueTrackKey(0, 0, media?.MediaId ?? 0);
    }

    /// <summary>
    /// Creates and registers a PlaylistQueueSlot in the shared AudioMediaHttpServer.
    /// Uses only the immutable TrackSnapshot (safe to call from background worker threads).
    /// </summary>
    public PlaylistQueueSlot CreateAndRegisterSlot(
        QueueTrackKey key,
        IPlayable? media,
        TrackSnapshot snapshot,
        Sooid zoneId,
        string? knownDirectUrl,
        bool isLiveChannel,
        string? localIpAddress)
    {
        string? roonFileFormat = snapshot.FileFormat;
        string ext = ProtocolInfoMatcher.NormalizeExtension(
            knownDirectUrl != null && !MediaSourceResolver.IsHttpUrl(knownDirectUrl) ? knownDirectUrl : null,
            roonFileFormat);
        var (_, protocolInfo, normExt) = _deviceContext.ProtocolInfo.ResolveFormat(ext, roonFileFormat);

        long? knownLength = null;
        if (!string.IsNullOrWhiteSpace(knownDirectUrl) && !MediaSourceResolver.IsHttpUrl(knownDirectUrl))
        {
            try
            {
                string localPath = knownDirectUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                                   Uri.TryCreate(knownDirectUrl, UriKind.Absolute, out Uri? u)
                    ? u.LocalPath
                    : knownDirectUrl;
                if (File.Exists(localPath))
                {
                    knownLength = new FileInfo(localPath).Length;
                }
            }
            catch
            {
            }
        }

        string token = $"{_zonePrefix}_{Interlocked.Increment(ref _tokenSeq)}";
        var slot = new PlaylistQueueSlot
        {
            Token = token,
            Key = key,
            Media = media,
            Snapshot = snapshot,
            ZoneId = zoneId,
            IsLiveChannel = isLiveChannel,
            DirectUrl = knownDirectUrl,
            Extension = normExt,
            ProtocolInfo = protocolInfo,
            KnownByteLength = knownLength
        };

        bool useDirectCloudUrl = !isLiveChannel &&
                                 !string.IsNullOrWhiteSpace(knownDirectUrl) &&
                                 MediaSourceResolver.IsHttpUrl(knownDirectUrl) &&
                                 OpenHomeConfig.Current.CloudDeliveryMode == "direct_url";

        if (useDirectCloudUrl)
        {
            slot.UsesDirectCloudUrl = true;
            slot.HttpUrl = knownDirectUrl!;
        }
        else
        {
            var entry = new RegisteredMediaEntry
            {
                Token = token,
                Extension = normExt,
                CacheKey = slot.CacheKey,
                ResolveAsync = ct => _resolver.ResolveAsync(zoneId, slot.Media, slot.Snapshot.FileFormat, slot.GetFreshDirectUrl(), _deviceContext.ProtocolInfo, slot.IsLiveChannel, ct),
                OnAccessed = () => TriggerCloudPrefetchAhead(slot.Token)
            };

            slot.HttpUrl = _httpServer.RegisterEntry(entry, localIpAddress);
        }

        DidlTrackMetadata meta = snapshot.DidlMeta with { ItemId = token, ByteSize = knownLength ?? snapshot.DidlMeta.ByteSize };
        slot.DidlXml = DidlLiteBuilder.BuildXml(meta, slot.HttpUrl, protocolInfo);
        return slot;
    }

    /// <summary>
    /// Replaces the entire renderer Playlist:1 queue: inserts the active track first, starts it
    /// immediately (so playback begins without waiting), then uploads the remaining album/playlist
    /// tracks right behind it.
    /// </summary>
    public void ReplaceAndStart(
        CpProxyAvOpenhomeOrgPlaylist1 playlist,
        PlaylistQueueSlot activeSlot,
        List<PlaylistQueueSlot> upcomingSlots,
        int initialSeekMs,
        bool startPaused)
    {
        ClearAllRegisteredSlots();

        try { playlist.SyncStop(); } catch { }
        try { playlist.SyncSetRepeat(false); } catch { }
        try { playlist.SyncSetShuffle(false); } catch { }
        playlist.SyncDeleteAll();

        // Step 1: Insert active track first & start immediately!
        playlist.SyncInsert(0u, activeSlot.HttpUrl, activeSlot.DidlXml, out uint firstOhId);
        activeSlot.OhId = firstOhId;

        lock (_slotsLock)
        {
            _slots.Add(activeSlot);
        }

        // Per OpenHome Playlist:1 spec, SyncSeekId(id) starts playback of that track automatically.
        // Calling SyncPlay() right after SyncSeekId() on Auralic Aries G2.2 can stall into Paused or jump back to slot 0.
        playlist.SyncSeekId(firstOhId);
        if (initialSeekMs >= 1000)
        {
            try { playlist.SyncSeekSecondAbsolute((uint)(initialSeekMs / 1000)); } catch { }
        }

        if (startPaused)
        {
            try { playlist.SyncPause(); } catch { }
        }

        OpenHomeLog.Info($"Started OpenHome track ohId={firstOhId} ('{activeSlot.Snapshot.DidlMeta.Title}'); uploading {upcomingSlots.Count} upcoming album/playlist track(s)...");

        // Step 2: Append remaining album/playlist tracks directly into Playlist:1 for onboard RAM pre-caching.
        uint afterId = firstOhId;
        foreach (PlaylistQueueSlot next in upcomingSlots)
        {
            try
            {
                playlist.SyncInsert(afterId, next.HttpUrl, next.DidlXml, out uint newId);
                next.OhId = newId;
                afterId = newId;
                lock (_slotsLock)
                {
                    _slots.Add(next);
                }
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"Playlist:1.SyncInsert stopped at queue size {_slots.Count}: {ex.Message}");
                _httpServer.UnregisterToken(next.Token);
                break;
            }
        }

        TriggerCloudPrefetchAhead(activeSlot.Token);
    }

    /// <summary>
    /// Surgically reconciles all tracks AFTER activeOhId against Roon's current upcoming queue
    /// without interrupting or touching the currently playing RAM-cached track.
    /// </summary>
    public void ReconcileTail(
        CpProxyAvOpenhomeOrgPlaylist1 playlist,
        uint activeOhId,
        List<(QueueTrackKey Key, RoonTransportTrack Track, TrackSnapshot Snapshot)> desiredFromActive,
        Sooid zoneId,
        string? localIpAddress)
    {
        if (activeOhId == 0 || desiredFromActive.Count == 0)
        {
            return;
        }

        // desiredFromActive[0] corresponds to activeOhId; desiredTail is [1..depth-1].
        var desiredTail = desiredFromActive.Skip(1).Take(Math.Max(0, EffectiveQueueDepth - 1)).ToList();

        List<PlaylistQueueSlot> existingTail;
        List<PlaylistQueueSlot> playedHeadToTrim;
        lock (_slotsLock)
        {
            int activeIdx = _slots.FindIndex(s => s.OhId == activeOhId);
            if (activeIdx < 0)
            {
                return;
            }

            existingTail = _slots.Skip(activeIdx + 1).ToList();
            int trimCount = Math.Max(0, activeIdx - KeepPlayedHistoryCount);
            playedHeadToTrim = trimCount > 0 ? _slots.Take(trimCount).ToList() : new List<PlaylistQueueSlot>();
        }

        // 1. Trim old played head beyond KeepPlayedHistoryCount to stay well within TracksMax on huge playlists.
        foreach (PlaylistQueueSlot old in playedHeadToTrim)
        {
            try
            {
                if (old.OhId != 0)
                {
                    playlist.SyncDeleteId(old.OhId);
                }
            }
            catch
            {
            }
            _httpServer.UnregisterToken(old.Token);
            lock (_slotsLock)
            {
                _slots.Remove(old);
            }
        }

        // 2. Preserve Roon Radio / Swim tracks queued via PlayMode.Queue when Zone.Queue has no upcoming items.
        if (desiredTail.Count == 0 && existingTail.Any(s => s.FeedbackCallback != null && !s.TerminalFeedbackSent))
        {
            OpenHomeLog.Debug($"ReconcileTail: preserving {existingTail.Count} Roon-queued Radio/Swim tail slot(s) after ohId={activeOhId}.");
            return;
        }

        // Find longest matching prefix between existingTail and desiredTail.
        int common = 0;
        int limit = Math.Min(existingTail.Count, desiredTail.Count);
        while (common < limit && existingTail[common].Key.MatchesSameTrack(desiredTail[common].Key))
        {
            common++;
        }

        if (common == existingTail.Count && common == desiredTail.Count)
        {
            return; // Already 100% in sync!
        }

        OpenHomeLog.Debug($"Reconciling OpenHome tail after ohId={activeOhId}: common={common}, remove={existingTail.Count - common}, insert={desiredTail.Count - common}");

        // 3. Delete diverged suffix from renderer Playlist:1 (skip active Roon-bound slots past desiredTail).
        for (int i = existingTail.Count - 1; i >= common; i--)
        {
            PlaylistQueueSlot toRemove = existingTail[i];
            if (i >= desiredTail.Count && toRemove.FeedbackCallback != null && !toRemove.TerminalFeedbackSent)
            {
                continue;
            }
            try
            {
                if (toRemove.OhId != 0)
                {
                    playlist.SyncDeleteId(toRemove.OhId);
                }
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"DeleteId({toRemove.OhId}) warning: {ex.Message}");
            }
            _httpServer.UnregisterToken(toRemove.Token);
            lock (_slotsLock)
            {
                _slots.Remove(toRemove);
            }
        }

        // 4. Insert new/reordered tracks after the last matching slot.
        uint afterId = common > 0 ? existingTail[common - 1].OhId : activeOhId;
        for (int i = common; i < desiredTail.Count; i++)
        {
            var (key, track, snap) = desiredTail[i];
            PlaylistQueueSlot newSlot = CreateAndRegisterSlot(
                key,
                track,
                snap,
                zoneId,
                knownDirectUrl: null,
                isLiveChannel: false,
                localIpAddress);

            try
            {
                playlist.SyncInsert(afterId, newSlot.HttpUrl, newSlot.DidlXml, out uint newId);
                newSlot.OhId = newId;
                afterId = newId;
                lock (_slotsLock)
                {
                    _slots.Add(newSlot);
                }
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"Reconcile SyncInsert failed at index {i}: {ex.Message}");
                _httpServer.UnregisterToken(newSlot.Token);
                break;
            }
        }
    }

    /// <summary>
    /// Ensures the exact next track given by Roon's Play(PlayMode.Queue) is bound (or inserted if missing).
    /// </summary>
    public PlaylistQueueSlot BindOrAppendNext(
        CpProxyAvOpenhomeOrgPlaylist1 playlist,
        uint activeOhId,
        QueueTrackKey key,
        IPlayable media,
        TrackSnapshot snapshot,
        Sooid zoneId,
        string roonTrackId,
        string? directUrl,
        RoonPlayParameters playParams,
        Action<RoonPlayFeedback> cbFeedback,
        string? localIpAddress)
    {
        PlaylistQueueSlot? existingNext = GetNextAfter(activeOhId);
        if (existingNext != null && existingNext.Key.MatchesSameTrack(key))
        {
            existingNext.BindRoonPlayback(roonTrackId, directUrl, playParams, cbFeedback);
            TriggerCloudPrefetchAhead(existingNext.Token);
            return existingNext;
        }

        // Next track differs from current tail (e.g., LoopOne or instant Play Next): insert right after activeOhId.
        PlaylistQueueSlot nextSlot = CreateAndRegisterSlot(key, media, snapshot, zoneId, directUrl, isLiveChannel: false, localIpAddress);
        nextSlot.BindRoonPlayback(roonTrackId, directUrl, playParams, cbFeedback);

        playlist.SyncInsert(activeOhId, nextSlot.HttpUrl, nextSlot.DidlXml, out uint newId);
        nextSlot.OhId = newId;

        lock (_slotsLock)
        {
            int activeIdx = _slots.FindIndex(s => s.OhId == activeOhId);
            if (activeIdx >= 0)
            {
                _slots.Insert(activeIdx + 1, nextSlot);
            }
            else
            {
                _slots.Add(nextSlot);
            }
        }

        TriggerCloudPrefetchAhead(nextSlot.Token);
        return nextSlot;
    }

    public void ClearTailAfter(CpProxyAvOpenhomeOrgPlaylist1 playlist, uint activeOhId)
    {
        List<PlaylistQueueSlot> toDelete;
        lock (_slotsLock)
        {
            int activeIdx = _slots.FindIndex(s => s.OhId == activeOhId);
            if (activeIdx < 0 || activeIdx + 1 >= _slots.Count)
            {
                return;
            }
            toDelete = _slots.Skip(activeIdx + 1).ToList();
            _slots.RemoveRange(activeIdx + 1, toDelete.Count);
        }

        foreach (PlaylistQueueSlot slot in toDelete)
        {
            try
            {
                if (slot.OhId != 0)
                {
                    playlist.SyncDeleteId(slot.OhId);
                }
            }
            catch
            {
            }
            _httpServer.UnregisterToken(slot.Token);
        }
    }

    public void ClearAllRegisteredSlots()
    {
        List<string> tokens;
        lock (_slotsLock)
        {
            tokens = _slots.Select(s => s.Token).ToList();
            _slots.Clear();
        }
        _httpServer.UnregisterTokens(tokens);
    }

    public void TriggerCloudPrefetchAhead(string currentToken)
    {
        if (OpenHomeConfig.Current.CloudDeliveryMode != "cache_proxy")
        {
            return;
        }

        int prefetchCount = OpenHomeConfig.Current.CloudPrefetchAhead;
        if (prefetchCount <= 0)
        {
            return;
        }

        List<PlaylistQueueSlot> targets;
        lock (_slotsLock)
        {
            int idx = _slots.FindIndex(s => s.Token == currentToken);
            if (idx < 0) return;
            targets = _slots.Skip(idx).Take(prefetchCount + 1).ToList();
        }

        foreach (PlaylistQueueSlot slot in targets)
        {
            if (slot.IsLiveChannel)
            {
                continue;
            }
            // Only prefetch streaming (non-local) tracks into /dev/shm; local files stream directly zero-copy.
            bool isLikelyCloud = (slot.DirectUrl != null && MediaSourceResolver.IsHttpUrl(slot.DirectUrl)) ||
                                 (slot.Snapshot.ContentSource.HasValue && slot.Snapshot.ContentSource.Value != MediaSource.Local);
            if (!isLikelyCloud)
            {
                continue;
            }

            _httpServer.CloudCache.PrefetchInBackground(
                slot.CacheKey,
                async ct =>
                {
                    ResolvedMediaSource? resolved = await _resolver
                        .ResolveAsync(slot.ZoneId, slot.Media, slot.Snapshot.FileFormat, slot.GetFreshDirectUrl(), _deviceContext.ProtocolInfo, false, ct)
                        .ConfigureAwait(false);
                    return resolved?.Kind == ResolvedMediaKind.CloudFiniteHttp ? resolved.Location : null;
                },
                slot.Extension);
        }
    }
}
