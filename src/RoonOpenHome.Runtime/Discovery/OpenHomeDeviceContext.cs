using System.Xml;
using OpenHome.Net.ControlPoint;
using OpenHome.Net.ControlPoint.Proxies;
using RoonOpenHome.Logging;
using RoonOpenHome.Media;
using RoonOpenHome.Reflection;
using Roon.Broker.Transport;

namespace RoonOpenHome.Discovery;

/// <summary>
/// Holds OpenHome Product:1 + Playlist:1 metadata, proxies, and negotiated capabilities
/// for a discovered OpenHome renderer (e.g., Auralic Aries G2.2, Lumin, Linn, upmpdcli).
/// </summary>
internal sealed class OpenHomeDeviceContext : IDisposable
{
    private readonly object _lock = new();
    private bool _disposed;
    private bool _productSubscribed = true;

    public SongcastDirectDevice Device { get; }
    public ICpDevice CpDevice { get; }
    public string Udn { get; }
    public CpProxyAvOpenhomeOrgProduct1 ProductProxy { get; }

    public ProtocolInfoMatcher ProtocolInfo { get; private set; } = new(null);
    public uint TracksMax { get; private set; } = 1000;
    public int? PlaylistSourceIndex { get; private set; }
    public bool SupportsVolume { get; private set; }
    public bool SupportsTime { get; private set; } = true;
    public bool SupportsInfo { get; private set; } = true;
    public bool SupportsTransport { get; private set; }
    public string? ManufacturerName { get; private set; }
    public string? ModelName { get; private set; }
    public string? ProductName { get; private set; }
    public string? RoomName { get; private set; }
    public string? ConfigUrl { get; private set; }

    public OpenHomeDeviceContext(SongcastDirectDevice device, ICpDevice cpDevice)
    {
        Device = device;
        CpDevice = cpDevice;
        Udn = cpDevice.Udn();
        ProductProxy = new CpProxyAvOpenhomeOrgProduct1(cpDevice);
    }

    public void UpdateFromProductProperties()
    {
        ManufacturerName = SafeProp(() => ProductProxy.PropertyManufacturerName());
        ModelName = SafeProp(() => ProductProxy.PropertyModelName());
        ProductName = SafeProp(() => ProductProxy.PropertyProductName());
        RoomName = SafeProp(() => ProductProxy.PropertyProductRoom());
        string? attrsRaw = SafeProp(() => ProductProxy.PropertyAttributes()) ?? string.Empty;

        string[] attrs = attrsRaw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        SupportsVolume = attrs.Any(a => a.Equals("Volume", StringComparison.OrdinalIgnoreCase));
        SupportsTime = attrs.Length == 0 || attrs.Any(a => a.Equals("Time", StringComparison.OrdinalIgnoreCase));
        SupportsInfo = attrs.Length == 0 || attrs.Any(a => a.Equals("Info", StringComparison.OrdinalIgnoreCase));
        SupportsTransport = attrs.Any(a => a.Equals("Transport", StringComparison.OrdinalIgnoreCase));

        string? cfgAttr = attrs.FirstOrDefault(a => a.StartsWith("App:Config=", StringComparison.OrdinalIgnoreCase));
        if (cfgAttr != null)
        {
            ConfigUrl = cfgAttr["App:Config=".Length..];
        }

        UpdateSourceXml();
    }

    public void ClearVolumeSupport()
    {
        SupportsVolume = false;
    }

    public void UpdateCapabilities(string? rawProtocolInfo, uint tracksMax)
    {
        ProtocolInfo = new ProtocolInfoMatcher(rawProtocolInfo);
        TracksMax = tracksMax > 0 ? tracksMax : 1000;
    }

    public void UpdateSourceXml()
    {
        string? xml = SafeProp(() => ProductProxy.PropertySourceXml());
        if (string.IsNullOrWhiteSpace(xml))
        {
            return;
        }

        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            XmlNodeList? sources = doc.SelectNodes("/SourceList/Source");
            if (sources == null)
            {
                return;
            }

            int? exactTypeIdx = null;
            int? nameFallbackIdx = null;
            int idx = 0;

            foreach (XmlNode node in sources)
            {
                string type = node.SelectSingleNode("Type")?.InnerText?.Trim() ?? string.Empty;
                string name = node.SelectSingleNode("Name")?.InnerText?.Trim() ?? string.Empty;
                string sysName = node.SelectSingleNode("SystemName")?.InnerText?.Trim() ?? string.Empty;

                OpenHomeLog.Debug($"Device {Udn} source[{idx}]: type='{type}' name='{name}' system='{sysName}'");

                if (exactTypeIdx == null && type.Equals("Playlist", StringComparison.OrdinalIgnoreCase))
                {
                    exactTypeIdx = idx;
                }
                else if (nameFallbackIdx == null &&
                         (name.Contains("Playlist", StringComparison.OrdinalIgnoreCase) ||
                          sysName.Contains("Playlist", StringComparison.OrdinalIgnoreCase)))
                {
                    nameFallbackIdx = idx;
                }

                idx++;
            }

            int? chosen = exactTypeIdx ?? nameFallbackIdx;
            PlaylistSourceIndex = chosen;
            RoonInternals.SetMasterSourceIndex(Device, chosen);
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"Failed to parse Product:1 SourceXml for {Udn}: {ex.Message}");
        }
    }

    public void UpdateControlState()
    {
        if (_disposed)
        {
            return;
        }

        bool standby;
        uint sourceIndex;
        try
        {
            standby = ProductProxy.PropertyStandby();
            sourceIndex = ProductProxy.PropertySourceIndex();
        }
        catch
        {
            return;
        }

        bool isSelected = !standby && (!PlaylistSourceIndex.HasValue || sourceIndex == (uint)PlaylistSourceIndex.Value);

        try
        {
            SongcastDirect scd = RoonInternals.GetSongcastDirect(Device);
            RoonInternals.GetCallingThread(scd).Post(() =>
            {
                if (_disposed || RoonInternals.IsDisposed(Device))
                {
                    return;
                }

                bool hadControl = RoonInternals.GetHasControlMaster(Device);
                if (isSelected == hadControl)
                {
                    return;
                }

                RoonInternals.SetHasControlMaster(Device, isSelected);
                if (!isSelected)
                {
                    string reason = standby ? "standby" : "source_deselected";
                    OpenHomeLog.Info($"Device {Device.DescriptiveName} lost control ({reason}, sourceIndex={sourceIndex}, expected={PlaylistSourceIndex})");
                    RoonInternals.RaiseLostControl(Device, isMaster: true, reason);
                }
            });
        }
        catch (Exception ex)
        {
            OpenHomeLog.Debug($"UpdateControlState failed for {Udn}: {ex.Message}");
        }
    }

    private static string? SafeProp(Func<string> getter)
    {
        try
        {
            return getter();
        }
        catch
        {
            return null;
        }
    }

    public void SuspendProductMonitoring()
    {
        lock (_lock)
        {
            if (_disposed || !_productSubscribed)
            {
                return;
            }
            _productSubscribed = false;
        }

        try { ProductProxy.Unsubscribe(); } catch { }
    }

    public void ResumeProductMonitoring()
    {
        lock (_lock)
        {
            if (_disposed || _productSubscribed)
            {
                return;
            }
            _productSubscribed = true;
        }

        try { ProductProxy.Subscribe(); }
        catch (Exception ex)
        {
            OpenHomeLog.Debug($"ProductProxy re-subscribe warning for {Udn}: {ex.Message}");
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

        try { ProductProxy.Unsubscribe(); } catch { }
        try { ProductProxy.Dispose(); } catch { }
    }
}
