using Base;
using Roon.Audio;
using RoonOpenHome.Config;
using RoonOpenHome.Discovery;
using RoonOpenHome.Endpoint;
using RoonOpenHome.Logging;
using RoonOpenHome.Playback;
using RoonOpenHome.Reflection;
using Roon.Broker;
using Roon.Broker.Transport;
using RoonEndpoint = Roon.Broker.Transport.Endpoint;
using RoonModule = Roon.Broker.Transport.Module;

namespace RoonOpenHome.Hooks;

/// <summary>
/// Stable public entry points invoked by the IL hooks woven into Roon.Broker.Core.dll.
/// All methods are exception-guarded so RoonServer continues operating normally if disabled or on error.
/// </summary>
public static class HookBridge
{
    public static void OnSongcastDirectReInit(object songcastDirect)
    {
        try
        {
            if (!OpenHomeConfig.Current.Enabled || songcastDirect is not SongcastDirect scd)
            {
                return;
            }
            OpenHomeDiscoveryManager.OnSongcastDirectReInit(scd);
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.OnSongcastDirectReInit failed", ex);
        }
    }

    public static void OnSongcastDirectRefresh(object songcastDirect)
    {
        try
        {
            if (songcastDirect is SongcastDirect scd)
            {
                OpenHomeDiscoveryManager.OnSongcastDirectRefresh(scd);
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.OnSongcastDirectRefresh failed", ex);
        }
    }

    public static void OnSongcastDirectDispose(object songcastDirect)
    {
        try
        {
            if (songcastDirect is SongcastDirect scd)
            {
                OpenHomeDiscoveryManager.OnSongcastDirectDispose(scd);
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.OnSongcastDirectDispose failed", ex);
        }
    }

    public static bool TryInitializeOpenHomeDevice(object deviceObj, object cbResultObj)
    {
        try
        {
            if (!OpenHomeConfig.Current.Enabled)
            {
                return false;
            }
            if (deviceObj is SongcastDirectDevice dev && cbResultObj is ResultCallback cb)
            {
                return OpenHomeDiscoveryManager.TryInitializeOpenHomeDevice(dev, cb);
            }
            return false;
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.TryInitializeOpenHomeDevice failed", ex);
            return false;
        }
    }

    public static object? TryGetOpenHomeSupportedFormats(object deviceObj)
    {
        try
        {
            if (deviceObj is SongcastDirectDevice dev)
            {
                return OpenHomeDiscoveryManager.TryGetSupportedFormats(dev);
            }
            return null;
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.TryGetOpenHomeSupportedFormats failed", ex);
            return null;
        }
    }

    public static void OnSongcastDirectDeviceDispose(object deviceObj)
    {
        try
        {
            if (deviceObj is SongcastDirectDevice dev)
            {
                OpenHomeDiscoveryManager.OnDeviceDisposed(dev);
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.OnSongcastDirectDeviceDispose failed", ex);
        }
    }

    public static bool TryAddOpenHomeEndpoint(object moduleObj, object deviceObj)
    {
        try
        {
            if (!OpenHomeConfig.Current.Enabled)
            {
                return false;
            }
            if (moduleObj is RoonModule module && deviceObj is SongcastDirectDevice dev)
            {
                return OpenHomeDiscoveryManager.TryAddOpenHomeEndpoint(module, dev);
            }
            return false;
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.TryAddOpenHomeEndpoint failed", ex);
            return false;
        }
    }

    public static object? TryCreateOpenHomeZonePlayer(object stateObj, object endpointsObj)
    {
        try
        {
            if (!OpenHomeConfig.Current.Enabled)
            {
                return null;
            }
            if (stateObj is not State state || endpointsObj is not IEnumerable<RoonEndpoint> endpoints)
            {
                return null;
            }

            List<RoonEndpoint> epList = endpoints.ToList();
            if (epList.Count == 0)
            {
                return null;
            }

            OpenHomeEndpointIntegration? ohIntegration = epList
                .Select(RoonInternals.GetEndpointIntegration)
                .OfType<OpenHomeEndpointIntegration>()
                .FirstOrDefault();

            if (ohIntegration == null)
            {
                return null;
            }

            return new OpenHomePlaylistZonePlayer(state, epList, ohIntegration);
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error("HookBridge.TryCreateOpenHomeZonePlayer failed", ex);
            return null;
        }
    }

    public static bool IsOpenHomeLinkingBlocked(object endpointAObj, object endpointBObj)
    {
        try
        {
            if (endpointAObj is RoonEndpoint a && RoonInternals.GetEndpointIntegration(a) is OpenHomeEndpointIntegration)
            {
                return true;
            }
            if (endpointBObj is RoonEndpoint b && RoonInternals.GetEndpointIntegration(b) is OpenHomeEndpointIntegration)
            {
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
