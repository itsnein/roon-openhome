using Base;
using Roon;
using OpenHome.Net.ControlPoint.Proxies;
using Roon.Audio;
using RoonOpenHome.Discovery;
using RoonOpenHome.Logging;
using RoonOpenHome.Reflection;
using Sooloos;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonModule = Roon.Broker.Transport.Module;

namespace RoonOpenHome.Endpoint;

/// <summary>
/// Roon EndpointIntegration implementation backed by OpenHome Product:1 and Volume:1.
/// Compatible with both Product:1 renderers (e.g., Auralic Aries G2.2) and Product:2/3 renderers.
/// </summary>
internal sealed class OpenHomeEndpointIntegration : EndpointIntegration, IDisposable
{
    private readonly CallingThread _cx = CallingThread.Current;
    private readonly RoonModule _module;
    private readonly SongcastDirectDevice _device;
    private readonly OpenHomeDeviceContext _context;
    private readonly object _lock = new();

    private readonly CpProxyAvOpenhomeOrgProduct1 _product;
    private readonly CpProxyAvOpenhomeOrgVolume1? _volume;

    private bool _disposed;
    private bool _monitoringSuspended;
    private bool _supportsVolume;
    private bool _isMuted;
    private int _volumeValue;
    private int _volumeMax = 100;
    private int _volumeLimit = 100;
    private bool _isStandby;
    private uint _currentSourceIndex;

    public SongcastDirectDevice Device => _device;
    public OpenHomeDeviceContext Context => _context;

    public Guid? PrivateToMachineId => null;
    public string AutoName => _context.RoomName ?? _device.DescriptiveName;
    public string DescriptiveName => _device.DescriptiveName;

    public VolumeControlType VolumeControlType
    {
        get
        {
            if (RoonInternals.IsDisableVolume(_device))
            {
                return VolumeControlType.Fixed;
            }
            if (!_supportsVolume)
            {
                return VolumeControlType.None;
            }
            return VolumeControlType.Other;
        }
    }

    public int MinVolume => 0;

    public int MaxVolume => _supportsVolume ? Math.Min(_volumeMax, _volumeLimit) : 0;

    public int Volume => _supportsVolume ? _volumeValue : 0;

    public bool IsMuted => _supportsVolume && _isMuted;

    public SourceControlStatus SourceStatus
    {
        get
        {
            if (_isStandby)
            {
                return SourceControlStatus.Standby;
            }
            if (!_context.PlaylistSourceIndex.HasValue)
            {
                return SourceControlStatus.Indeterminate;
            }
            return _currentSourceIndex == (uint)_context.PlaylistSourceIndex.Value
                ? SourceControlStatus.Selected
                : SourceControlStatus.Deselected;
        }
    }

    public bool SupportsStandby => true;
    public bool IsStandby => _isStandby;
    public bool SupportsSourceSelection => true;

    public AudioDeviceBranding BridgeBranding => null!;

    public AudioDeviceBranding Branding =>
        AudioDeviceMunge.GetBranding(
            AudioDeviceMungeType.SongcastDirect,
            _device.Vendor ?? "OpenHome",
            _device.Model ?? "OpenHome",
            DescriptiveName,
            null);

    public event EndpointIntegration_TransportSeekDelegate? TransportSeek;
    public event EndpointIntegration_TransportControlDelegate? TransportControl;
    public event EndpointIntegration_ChangedDelegate? Changed;
    public event EndpointIntegration_UnlinkDelegate? Unlink;

    public OpenHomeEndpointIntegration(State state, RoonModule module, SongcastDirectDevice device, OpenHomeDeviceContext context)
    {
        _ = state;
        _module = module;
        _device = device;
        _context = context;

        _product = new CpProxyAvOpenhomeOrgProduct1(context.CpDevice);
        _product.SetPropertyInitialEvent(OnProductPropsChanged);
        _product.SetPropertyChanged(OnProductPropsChanged);
        try
        {
            _product.Subscribe();
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"EndpointIntegration Product:1 Subscribe failed for '{device.DescriptiveName}': {ex.Message}");
        }

        if (context.SupportsVolume)
        {
            try
            {
                _volume = new CpProxyAvOpenhomeOrgVolume1(context.CpDevice);
                _volume.SetPropertyInitialEvent(OnVolumePropsChanged);
                _volume.SetPropertyChanged(OnVolumePropsChanged);
                _volume.Subscribe();
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"EndpointIntegration Volume:1 Subscribe failed for '{device.DescriptiveName}': {ex.Message}");
                _volume?.Dispose();
                _volume = null;
            }
        }
    }

    private void OnProductPropsChanged()
    {
        _cx.Post(() =>
        {
            if (_disposed)
            {
                return;
            }
            try
            {
                bool standby = _product.PropertyStandby();
                uint sourceIdx = _product.PropertySourceIndex();
                bool changed = standby != _isStandby || sourceIdx != _currentSourceIndex;
                _isStandby = standby;
                _currentSourceIndex = sourceIdx;
                if (changed)
                {
                    OnChanged();
                }
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"OnProductPropsChanged error: {ex.Message}");
            }
        });
    }

    private void OnVolumePropsChanged()
    {
        if (_volume == null)
        {
            return;
        }
        _cx.Post(() =>
        {
            if (_disposed)
            {
                return;
            }
            try
            {
                _supportsVolume = true;
                UpdateInternalMuted(_volume.PropertyMute());
                UpdateInternalVolume((int)_volume.PropertyVolume());
                int limit = (int)_volume.PropertyVolumeLimit();
                int max = (int)_volume.PropertyVolumeMax();
                if (limit > 0) _volumeLimit = limit;
                if (max > 0) _volumeMax = max;
                OnChanged();
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"OnVolumePropsChanged error: {ex.Message}");
            }
        });
    }

    private void UpdateInternalVolume(int value)
    {
        if (_volumeValue != value)
        {
            _volumeValue = value;
            RoonInternals.SaveEndpointVolume(_module, _device.EndpointId, _volumeValue);
            OnChanged();
        }
    }

    private void UpdateInternalMuted(bool muted)
    {
        if (_isMuted != muted)
        {
            _isMuted = muted;
            RoonInternals.SaveEndpointIsMuted(_module, _device.EndpointId, _isMuted);
            OnChanged();
        }
    }

    private void SetStandbyInternal(bool standby, Action? onDone = null)
    {
        if (_isStandby == standby)
        {
            onDone?.Invoke();
            return;
        }

        try
        {
            _product.BeginSetStandby(standby, ar =>
            {
                try { _product.EndSetStandby(ar); }
                catch (Exception ex) { OpenHomeLog.Warn($"SetStandby({standby}) failed: {ex.Message}"); }
                if (onDone != null)
                {
                    _cx.Post(onDone);
                }
            });
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"BeginSetStandby({standby}) failed: {ex.Message}");
            onDone?.Invoke();
        }
    }

    public void Standby()
    {
        if (!_disposed)
        {
            SetStandbyInternal(true);
        }
    }

    public void ToggleStandby()
    {
        if (!_disposed)
        {
            SetStandbyInternal(!_isStandby);
        }
    }

    public void SelectSource(ResultCallback cbResult)
    {
        CallingThread cx = CallingThread.Current;
        if (_disposed)
        {
            cbResult(Status.Canceled);
            return;
        }

        SetStandbyInternal(false, () =>
        {
            if (!_context.PlaylistSourceIndex.HasValue)
            {
                cx.Post(() => cbResult(Status.Success));
                return;
            }

            uint targetIdx = (uint)_context.PlaylistSourceIndex.Value;
            if (_currentSourceIndex == targetIdx && !_isStandby)
            {
                cx.Post(() => cbResult(Status.Success));
                return;
            }

            try
            {
                _product.BeginSetSourceIndex(targetIdx, ar =>
                {
                    try
                    {
                        _product.EndSetSourceIndex(ar);
                        cx.Post(() => cbResult(Status.Success));
                    }
                    catch (Exception ex)
                    {
                        OpenHomeLog.Warn($"SetSourceIndex({targetIdx}) failed: {ex.Message}");
                        // Proceed anyway; some renderers auto-select Playlist on Playlist:1.Play().
                        cx.Post(() => cbResult(Status.Success));
                    }
                });
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"BeginSetSourceIndex({targetIdx}) failed: {ex.Message}");
                cx.Post(() => cbResult(Status.Success));
            }
        });
    }

    public void UpdateStatus(ZoneStatus status)
    {
        _ = status;
    }

    public void SetVolume(int volume)
    {
        if (_disposed || !_supportsVolume || _volume == null)
        {
            return;
        }
        int clamped = Math.Clamp(volume, MinVolume, MaxVolume);
        UpdateInternalVolume(clamped);
        try
        {
            _volume.BeginSetVolume((uint)clamped, ar =>
            {
                try { _volume.EndSetVolume(ar); }
                catch (Exception ex) { OpenHomeLog.Warn($"SetVolume({clamped}) failed: {ex.Message}"); }
            });
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"BeginSetVolume({clamped}) failed: {ex.Message}");
        }
    }

    public void IncrementVolume(int inc)
    {
        if (!_disposed && _supportsVolume)
        {
            SetVolume(_volumeValue + inc);
        }
    }

    public void SetMute(bool mute)
    {
        if (_disposed || !_supportsVolume || _volume == null)
        {
            return;
        }
        UpdateInternalMuted(mute);
        try
        {
            _volume.BeginSetMute(mute, ar =>
            {
                try { _volume.EndSetMute(ar); }
                catch (Exception ex) { OpenHomeLog.Warn($"SetMute({mute}) failed: {ex.Message}"); }
            });
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"BeginSetMute({mute}) failed: {ex.Message}");
        }
    }

    public void ToggleMute()
    {
        if (!_disposed && _supportsVolume)
        {
            SetMute(!_isMuted);
        }
    }

    internal void RaiseTransportControl(string control) => TransportControl?.Invoke(this, control);
    internal void RaiseTransportSeek(int seconds, SeekMode mode) => TransportSeek?.Invoke(this, seconds, mode);
    internal void RaiseUnlink() => Unlink?.Invoke(this);
    private void OnChanged() => Changed?.Invoke(this);

    public void SuspendMonitoring()
    {
        lock (_lock)
        {
            if (_disposed || _monitoringSuspended)
            {
                return;
            }
            _monitoringSuspended = true;
        }

        try { _product.Unsubscribe(); } catch { }
        if (_volume != null)
        {
            try { _volume.Unsubscribe(); } catch { }
        }
    }

    public void ResumeMonitoring()
    {
        lock (_lock)
        {
            if (_disposed || !_monitoringSuspended)
            {
                return;
            }
            _monitoringSuspended = false;
        }

        try { _product.Subscribe(); }
        catch (Exception ex) { OpenHomeLog.Debug($"EndpointIntegration Product:1 re-subscribe warning: {ex.Message}"); }

        if (_volume != null)
        {
            try { _volume.Subscribe(); }
            catch (Exception ex) { OpenHomeLog.Debug($"EndpointIntegration Volume:1 re-subscribe warning: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        try { _product.Unsubscribe(); } catch { }
        try { _product.Dispose(); } catch { }

        if (_volume != null)
        {
            try { _volume.Unsubscribe(); } catch { }
            try { _volume.Dispose(); } catch { }
        }
    }
}
