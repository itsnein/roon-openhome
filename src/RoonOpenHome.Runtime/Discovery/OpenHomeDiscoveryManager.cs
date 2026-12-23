using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Base;
using Roon;
using OpenHome.Net.ControlPoint;
using OpenHome.Net.ControlPoint.Proxies;
using OpenHome.Net.Core;
using Roon.Audio;
using RoonOpenHome.Config;
using RoonOpenHome.Endpoint;
using RoonOpenHome.Logging;
using RoonOpenHome.Reflection;
using Sooloos;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonModule = Roon.Broker.Transport.Module;
using RoonEndpoint = Roon.Broker.Transport.Endpoint;

namespace RoonOpenHome.Discovery;

/// <summary>
/// Manages parallel ohNet discovery of OpenHome Playlist:1 renderers (including Product:1 devices
/// such as Auralic Aries G2.2 that stock Roon SongcastDirect skips) and coordinates their lifecycle.
/// </summary>
internal static class OpenHomeDiscoveryManager
{
    private sealed class SongcastDiscoveryState : IDisposable
    {
        public ICpDeviceList? PlaylistDeviceList;
        public readonly HashSet<string> OwnedUdns = new(StringComparer.Ordinal);

        public void Dispose()
        {
            if (PlaylistDeviceList is IDisposable d)
            {
                try { d.Dispose(); } catch { }
            }
            PlaylistDeviceList = null;
            OwnedUdns.Clear();
        }
    }

    private static readonly ConditionalWeakTable<SongcastDirect, SongcastDiscoveryState> DiscoveryStates = new();
    private static readonly ConditionalWeakTable<SongcastDirectDevice, OpenHomeDeviceContext> DeviceContexts = new();

    public static bool TryGetContext(SongcastDirectDevice device, out OpenHomeDeviceContext? ctx)
    {
        return DeviceContexts.TryGetValue(device, out ctx);
    }

    public static void OnSongcastDirectReInit(SongcastDirect scd)
    {
        OpenHomeConfig cfg = OpenHomeConfig.Current;
        if (!cfg.Enabled)
        {
            return;
        }

        ControlPointStack? stack = RoonInternals.GetStack(scd);
        if (stack == null || RoonInternals.IsDisposed(scd))
        {
            return;
        }

        SongcastDiscoveryState state = DiscoveryStates.GetOrCreateValue(scd);
        if (state.PlaylistDeviceList == null)
        {
            var factory = new CpUpnpDeviceListFactory(stack);
            state.PlaylistDeviceList = factory.CreateListServiceType(
                "av.openhome.org",
                "Playlist",
                1u,
                (list, dev) => OnPlaylistDeviceAdded(scd, state, dev),
                (list, dev) => OnPlaylistDeviceRemoved(scd, state, dev));

            OpenHomeLog.Info($"OpenHome Playlist:1 discovery active on subnet {scd.Subnet} (local IP {RoonInternals.GetLocalIpAddress(scd)}, queue_depth={cfg.QueueDepth})");
        }

        try
        {
            state.PlaylistDeviceList.Refresh();
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"OpenHome Playlist:1 Refresh failed: {ex.Message}");
        }

        TriggerUnicastFallbackDiscovery(scd, state);
    }

    public static void OnSongcastDirectRefresh(SongcastDirect scd)
    {
        if (DiscoveryStates.TryGetValue(scd, out SongcastDiscoveryState? state) && state.PlaylistDeviceList != null)
        {
            try
            {
                state.PlaylistDeviceList.Refresh();
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"PlaylistDeviceList.Refresh failed: {ex.Message}");
            }

            TriggerUnicastFallbackDiscovery(scd, state);
        }
    }

    public static void OnSongcastDirectDispose(SongcastDirect scd)
    {
        if (DiscoveryStates.TryGetValue(scd, out SongcastDiscoveryState? state))
        {
            state.Dispose();
            DiscoveryStates.Remove(scd);
        }
    }

    private static void OnPlaylistDeviceAdded(SongcastDirect scd, SongcastDiscoveryState state, ICpDevice cpDevice)
    {
        string udn = cpDevice.Udn();
        OpenHomeConfig cfg = OpenHomeConfig.Current;
        if (!cfg.Enabled || !cfg.IsDeviceAllowed(udn))
        {
            return;
        }

        CallingThread cx = RoonInternals.GetCallingThread(scd);
        cx.Post(() =>
        {
            if (RoonInternals.IsDisposed(scd))
            {
                return;
            }

            Dictionary<string, SongcastDirectDevice> devices = RoonInternals.GetDevicesDict(scd);
            if (devices.ContainsKey(udn))
            {
                OpenHomeLog.Debug($"Playlist:1 device {udn} already registered in SongcastDirect; skipping duplicate.");
                return;
            }

            var ohDevice = new SongcastDirectDevice(scd, cpDevice);
            var ctx = new OpenHomeDeviceContext(ohDevice, cpDevice);
            DeviceContexts.AddOrUpdate(ohDevice, ctx);
            state.OwnedUdns.Add(udn);

            ohDevice.Initialize(result =>
            {
                if (result.IsSuccess)
                {
                    if (RoonInternals.IsDisposed(scd) || devices.ContainsKey(udn))
                    {
                        ohDevice.Dispose();
                        return;
                    }

                    RoonInternals.MarkDirty(scd);
                    devices[udn] = ohDevice;
                    RoonInternals.NotifyAnalyticsDiscovered(ohDevice);
                    OpenHomeLog.Info($"Registered OpenHome Playlist renderer: '{ohDevice.DescriptiveName}' (UDN={udn}, IP={ohDevice.IPAddress}, DSD={ctx.ProtocolInfo.SupportsDsd}, TracksMax={ctx.TracksMax})");
                }
                else
                {
                    state.OwnedUdns.Remove(udn);
                    DeviceContexts.Remove(ohDevice);
                    ohDevice.Dispose();
                    if (result.Status == Status.NotSupported)
                    {
                        OpenHomeLog.Debug($"Skipped device {udn} (delegated to native SongcastDirect or unsupported).");
                    }
                    else
                    {
                        OpenHomeLog.Warn($"Failed to initialize OpenHome device {udn}: {result.Status}");
                    }
                }
            });
        });
    }

    private static void OnPlaylistDeviceRemoved(SongcastDirect scd, SongcastDiscoveryState state, ICpDevice cpDevice)
    {
        string udn = cpDevice.Udn();
        CallingThread cx = RoonInternals.GetCallingThread(scd);
        cx.Post(() =>
        {
            if (RoonInternals.IsDisposed(scd) || !state.OwnedUdns.Remove(udn))
            {
                return;
            }

            Dictionary<string, SongcastDirectDevice> devices = RoonInternals.GetDevicesDict(scd);
            if (devices.TryGetValue(udn, out SongcastDirectDevice? dev))
            {
                OpenHomeLog.Info($"OpenHome renderer removed: '{dev.DescriptiveName}' (UDN={udn})");
                RoonInternals.MarkDirty(scd);
                devices.Remove(udn);
                RoonInternals.NotifyAnalyticsLost(dev);
                dev.Dispose();
            }
        });
    }

    /// <summary>
    /// Handles SongcastDirectDevice.Initialize() for OpenHome Playlist:1 renderers
    /// using Product:1 (compatible with both Product:1 and Product:2/3 devices) and Playlist:1.
    /// </summary>
    public static bool TryInitializeOpenHomeDevice(SongcastDirectDevice device, ResultCallback cbResult)
    {
        if (!OpenHomeConfig.Current.Enabled)
        {
            return false;
        }

        if (!DeviceContexts.TryGetValue(device, out OpenHomeDeviceContext? ctx))
        {
            return false;
        }

        CallingThread cx = CallingThread.Current;
        int completed = 0;

        void CompleteOnce(Result result)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0)
            {
                return;
            }
            cx.Post(() => cbResult(result));
        }

        ctx.ProductProxy.SetPropertyInitialEvent(() =>
        {
            if (Volatile.Read(ref completed) != 0)
            {
                return;
            }
            try
            {
                ctx.UpdateFromProductProperties();

                // If device supports Linn native Songcast Direct ("SCD") and user didn't force OpenHome,
                // yield to stock Roon SongcastDirect so Linn DSM users retain native SCD grouping.
                if (ctx.SupportsTransport && !OpenHomeConfig.Current.PreferOpenHomeOverScd && DeviceSupportsNativeScd(ctx.CpDevice))
                {
                    OpenHomeLog.Info($"Device '{ctx.ManufacturerName} {ctx.ModelName}' ({ctx.Udn}) advertises native SCD; deferring to stock SongcastDirect.");
                    CompleteOnce(Status.NotSupported);
                    return;
                }

                // Some renderers (e.g. Auralic Aries G2.2 in Fixed Volume mode) advertise "Volume"
                // in Product:1.Attributes even when Volume:1 is omitted from device.xml. Verify Volume:1 live.
                if (ctx.SupportsVolume && !DeviceHasCallableVolume(ctx.CpDevice))
                {
                    OpenHomeLog.Info($"Device '{ctx.ManufacturerName} {ctx.ModelName}' ({ctx.Udn}) lists Volume in Attributes but Volume:1 is absent/fixed; reporting fixed volume.");
                    ctx.ClearVolumeSupport();
                }

                // Query Playlist:1 capabilities (ProtocolInfo + TracksMax)
                string protocolInfo = string.Empty;
                uint tracksMax = 1000;
                using (var playlist = new CpProxyAvOpenhomeOrgPlaylist1(ctx.CpDevice))
                {
                    try { playlist.SyncProtocolInfo(out protocolInfo); } catch (Exception ex) { OpenHomeLog.Warn($"SyncProtocolInfo failed for {ctx.Udn}: {ex.Message}"); }
                    try { playlist.SyncTracksMax(out tracksMax); } catch (Exception ex) { OpenHomeLog.Debug($"SyncTracksMax failed for {ctx.Udn}: {ex.Message}"); }
                }

                ctx.UpdateCapabilities(protocolInfo, tracksMax);

                string baseName = BuildDescriptiveName(ctx);
                string suffix = OpenHomeConfig.Current.DeviceNameSuffix ?? string.Empty;
                string fullName = !string.IsNullOrEmpty(suffix) && !baseName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    ? baseName + suffix
                    : baseName;

                cx.Post(() =>
                {
                    if (RoonInternals.IsDisposed(device))
                    {
                        CompleteOnce(Status.Canceled);
                        return;
                    }

                    RoonInternals.SetDeviceMetadata(
                        device,
                        vendor: ctx.ManufacturerName ?? "OpenHome",
                        model: ctx.ModelName ?? ctx.ProductName ?? "Renderer",
                        descriptiveName: fullName,
                        roomName: ctx.RoomName,
                        configUrl: ctx.ConfigUrl,
                        serial: null,
                        version: "OpenHome Playlist:1",
                        supportsVolume: ctx.SupportsVolume,
                        supportsDsd: ctx.ProtocolInfo.SupportsDsd,
                        masterSourceIndex: ctx.PlaylistSourceIndex);

                    if (RoonInternals.IsEnabled(device))
                    {
                        SongcastDirect scd = RoonInternals.GetSongcastDirect(device);
                        RoonInternals.AddSongcastDirectEndpoint(RoonInternals.GetModule(scd), device);
                    }

                    CompleteOnce(Status.Success);
                });
            }
            catch (Exception ex)
            {
                OpenHomeLog.Error($"OpenHome device initialization failed for {ctx.Udn}", ex);
                CompleteOnce(Status.UnexpectedError);
            }
        });

        ctx.ProductProxy.SetPropertyStandbyChanged(ctx.UpdateControlState);
        ctx.ProductProxy.SetPropertySourceIndexChanged(ctx.UpdateControlState);
        ctx.ProductProxy.SetPropertySourceXmlChanged(ctx.UpdateSourceXml);

        try
        {
            ctx.ProductProxy.Subscribe();
        }
        catch (Exception ex)
        {
            OpenHomeLog.Error($"Product:1 Subscribe failed for {ctx.Udn}", ex);
            CompleteOnce(Status.UnexpectedError);
        }

        // Guard against hung UPnP devices that never deliver initial GENA event.
        cx.AddOneShotTimer(15000L, () =>
        {
            if (Volatile.Read(ref completed) == 0)
            {
                OpenHomeLog.Warn($"Timed out waiting for Product:1 initial event from {ctx.Udn}");
                CompleteOnce(Status.UnexpectedError);
            }
        });

        return true;
    }

    public static IList<StreamFormat>? TryGetSupportedFormats(SongcastDirectDevice device)
    {
        if (!DeviceContexts.TryGetValue(device, out OpenHomeDeviceContext? ctx))
        {
            return null;
        }
        return ctx.ProtocolInfo.BuildSupportedRoonFormats();
    }

    public static void OnDeviceDisposed(SongcastDirectDevice device)
    {
        if (DeviceContexts.TryGetValue(device, out OpenHomeDeviceContext? ctx))
        {
            DeviceContexts.Remove(device);
            ctx.Dispose();
        }
    }

    public static bool TryAddOpenHomeEndpoint(RoonModule module, SongcastDirectDevice dev)
    {
        if (!DeviceContexts.TryGetValue(dev, out OpenHomeDeviceContext? ctx))
        {
            return false;
        }

        if (!RoonInternals.IsEnabled(module))
        {
            return true;
        }

        RoonInternals.MarkDirty(module);
        OpenHomeLog.Info($"Creating Roon endpoint for OpenHome device '{dev.DescriptiveName}' (EndpointId={dev.EndpointId})");

        State state = RoonInternals.GetState(module);
        var integration = new OpenHomeEndpointIntegration(state, module, dev, ctx);
        RoonEndpoint endpoint = RoonInternals.GetOrCreateEndpoint(
            module,
            dev.EndpointId,
            EndpointType.Linn,
            dev.DescriptiveName,
            dev,
            integration);

        RoonInternals.SetEndpoint(dev, endpoint);
        RoonInternals.NotifyAnalyticsEnabled(dev);
        return true;
    }

    private static void TriggerUnicastFallbackDiscovery(SongcastDirect scd, SongcastDiscoveryState state)
    {
        OpenHomeConfig cfg = OpenHomeConfig.Current;
        if (!cfg.Enabled || state.PlaylistDeviceList is not CpDeviceListUpnp upnpList)
        {
            return;
        }

        string? localIp = RoonInternals.GetLocalIpAddress(scd);
        _ = Task.Run(() => RunUnicastDiscoveryPass(scd, upnpList, localIp, cfg));
    }

    private static void RunUnicastDiscoveryPass(
        SongcastDirect scd,
        CpDeviceListUpnp upnpList,
        string? localIp,
        OpenHomeConfig cfg)
    {
        try
        {
            var directUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targetIps = new HashSet<IPAddress>();

            foreach (string entry in cfg.UnicastDiscoveryHosts)
            {
                string trimmed = (entry ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }
                if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    directUrls.Add(trimmed);
                }
                else if (IPAddress.TryParse(trimmed, out IPAddress? parsed) &&
                         parsed.AddressFamily == AddressFamily.InterNetwork)
                {
                    targetIps.Add(parsed);
                }
            }

            if (cfg.UnicastArpDiscovery)
            {
                foreach (IPAddress arpIp in ReadLinuxArpNeighbors(localIp))
                {
                    targetIps.Add(arpIp);
                }
            }

            if (targetIps.Count > 0)
            {
                byte[] probe = Encoding.ASCII.GetBytes(
                    "M-SEARCH * HTTP/1.1\r\n" +
                    "HOST: 239.255.255.250:1900\r\n" +
                    "MAN: \"ssdp:discover\"\r\n" +
                    "MX: 1\r\n" +
                    "ST: urn:av-openhome-org:service:Playlist:1\r\n" +
                    "\r\n");

                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.ReceiveTimeout = 300;
                udp.Bind(new IPEndPoint(IPAddress.Any, 0));

                foreach (IPAddress ip in targetIps)
                {
                    try
                    {
                        udp.SendTo(probe, new IPEndPoint(ip, 1900));
                    }
                    catch
                    {
                        // Ignore unreachable neighbor entries.
                    }
                }

                byte[] buf = new byte[4096];
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                long deadline = Environment.TickCount64 + 1800;

                while (Environment.TickCount64 < deadline && !RoonInternals.IsDisposed(scd))
                {
                    try
                    {
                        int n = udp.ReceiveFrom(buf, ref remote);
                        if (n <= 0)
                        {
                            continue;
                        }
                        string reply = Encoding.UTF8.GetString(buf, 0, n);
                        string? loc = ParseSsdpLocation(reply);
                        if (!string.IsNullOrEmpty(loc))
                        {
                            directUrls.Add(loc);
                        }
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        // Keep polling until deadline.
                    }
                    catch
                    {
                        break;
                    }
                }
            }

            foreach (string loc in directUrls)
            {
                if (RoonInternals.IsDisposed(scd))
                {
                    break;
                }
                try
                {
                    OpenHomeLog.Debug($"Unicast SSDP fallback calling CpDeviceListUpnp.TryAdd('{loc}')");
                    upnpList.TryAdd(loc);
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Debug($"CpDeviceListUpnp.TryAdd('{loc}') failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            OpenHomeLog.Debug($"Unicast SSDP fallback failed: {ex.Message}");
        }
    }

    private static IEnumerable<IPAddress> ReadLinuxArpNeighbors(string? localIp)
    {
        var results = new List<IPAddress>();
        const string arpPath = "/proc/net/arp";
        if (!File.Exists(arpPath))
        {
            return results;
        }

        string? localPrefix = null;
        if (!string.IsNullOrWhiteSpace(localIp))
        {
            int lastDot = localIp.LastIndexOf('.');
            if (lastDot > 0)
            {
                localPrefix = localIp[..(lastDot + 1)];
            }
        }

        try
        {
            foreach (string line in File.ReadLines(arpPath).Skip(1))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                {
                    continue;
                }
                string ipStr = parts[0];
                string flags = parts[2];
                if (flags == "0x0" || string.Equals(ipStr, localIp, StringComparison.Ordinal))
                {
                    continue;
                }
                if (localPrefix != null && !ipStr.StartsWith(localPrefix, StringComparison.Ordinal))
                {
                    continue;
                }
                if (IPAddress.TryParse(ipStr, out IPAddress? ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    results.Add(ip);
                }
            }
        }
        catch
        {
            // Ignore ARP read errors on non-Linux or restricted environments.
        }

        return results;
    }

    private static string? ParseSsdpLocation(string reply)
    {
        using var reader = new StringReader(reply);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase))
            {
                string val = line["LOCATION:".Length..].Trim();
                if (val.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    val.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return val;
                }
            }
        }
        return null;
    }

    private static bool DeviceHasCallableVolume(ICpDevice cpDevice)
    {
        try
        {
            using var volume = new CpProxyAvOpenhomeOrgVolume1(cpDevice);
            volume.SyncCharacteristics(out uint _, out uint _, out uint _, out uint _, out uint _, out uint _);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool DeviceSupportsNativeScd(ICpDevice cpDevice)
    {
        try
        {
            using var transport = new CpProxyAvOpenhomeOrgTransport1(cpDevice);
            transport.SyncModes(out string modes);
            return !string.IsNullOrWhiteSpace(modes) &&
                   modes.Contains("\"SCD\"", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string BuildDescriptiveName(OpenHomeDeviceContext ctx)
    {
        string? vendor = ctx.ManufacturerName?.Trim();
        string? model = ctx.ModelName?.Trim();
        string? product = ctx.ProductName?.Trim();

        if (!string.IsNullOrEmpty(vendor) && !string.IsNullOrEmpty(model))
        {
            return model.StartsWith(vendor, StringComparison.OrdinalIgnoreCase)
                ? model
                : $"{vendor} {model}";
        }
        if (!string.IsNullOrEmpty(product))
        {
            return product;
        }
        if (!string.IsNullOrEmpty(model))
        {
            return model;
        }
        return $"OpenHome ({ctx.Udn})";
    }
}
