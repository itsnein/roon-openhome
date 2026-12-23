using System.Collections;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using Base;
using Roon;
using OpenHome.Net.ControlPoint;
using OpenHome.Net.Core;
using Roon.Audio;
using Sooloos;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonModule = Roon.Broker.Transport.Module;
using RoonQueue = Roon.Broker.Transport.Queue;
using RoonZone = Roon.Broker.Transport.Zone;
using RoonEndpoint = Roon.Broker.Transport.Endpoint;
using RoonSignalPath = Roon.Broker.Transport.SignalPath;
using RoonSignalPathElement = Roon.Broker.Transport.SignalPathElement;
using RoonTransportItem = Roon.Broker.Transport.TransportItem;
using RoonTransportTrack = Roon.Broker.Transport.TransportTrack;
using RoonAudioDevice = Roon.Broker.Transport.IAudioDevice;

namespace RoonOpenHome.Reflection;

/// <summary>
/// Cached reflection accessors for Roon.Broker.Core internal/private members.
/// Keeps all Roon version coupling isolated in one verifiable place.
/// </summary>
internal static class RoonInternals
{
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // SongcastDirect fields & methods
    private static readonly FieldInfo ScdCxField = RequireField(typeof(SongcastDirect), "_cx");
    private static readonly FieldInfo ScdStateField = RequireField(typeof(SongcastDirect), "_state");
    private static readonly FieldInfo ScdModuleField = RequireField(typeof(SongcastDirect), "_module");
    private static readonly FieldInfo ScdIsDisposedField = RequireField(typeof(SongcastDirect), "_isdisposed");
    private static readonly FieldInfo ScdDevicesField = RequireField(typeof(SongcastDirect), "_devices");
    private static readonly FieldInfo ScdStackField = RequireField(typeof(SongcastDirect), "_stack");
    private static readonly FieldInfo ScdLocalIpField = RequireField(typeof(SongcastDirect), "_ipaddress");
    private static readonly MethodInfo ScdDirtyMethod = RequireMethod(typeof(SongcastDirect), "Dirty", Type.EmptyTypes);

    // SongcastDirectDevice fields & methods
    private static readonly FieldInfo DevSongcastField = RequireField(typeof(SongcastDirectDevice), "_songcast");
    private static readonly FieldInfo DevCpDeviceField = RequireField(typeof(SongcastDirectDevice), "_device");
    private static readonly FieldInfo DevIsDisposedField = RequireField(typeof(SongcastDirectDevice), "_isdisposed");
    private static readonly FieldInfo DevIsEnabledField = RequireField(typeof(SongcastDirectDevice), "_isenabled");
    private static readonly FieldInfo DevDisableVolumeField = RequireField(typeof(SongcastDirectDevice), "_isdisablevolume");
    private static readonly FieldInfo DevSupportsVolumeField = RequireField(typeof(SongcastDirectDevice), "_supports_volume");
    private static readonly FieldInfo DevSupportsDsdField = RequireField(typeof(SongcastDirectDevice), "_supports_dsd");
    private static readonly FieldInfo DevDescriptiveNameField = RequireField(typeof(SongcastDirectDevice), "_descriptive_name");
    private static readonly FieldInfo DevDisplayNameField = RequireField(typeof(SongcastDirectDevice), "_display_name");
    private static readonly FieldInfo DevModelNameField = RequireField(typeof(SongcastDirectDevice), "_model_name");
    private static readonly FieldInfo DevVendorNameField = RequireField(typeof(SongcastDirectDevice), "_vendor_name");
    private static readonly FieldInfo DevRoomNameField = RequireField(typeof(SongcastDirectDevice), "_room_name");
    private static readonly FieldInfo DevConfigUrlField = RequireField(typeof(SongcastDirectDevice), "_config_url");
    private static readonly FieldInfo DevSerialField = RequireField(typeof(SongcastDirectDevice), "_serial");
    private static readonly FieldInfo DevVersionField = RequireField(typeof(SongcastDirectDevice), "_version");
    private static readonly FieldInfo DevMasterSourceIndexField = RequireField(typeof(SongcastDirectDevice), "_master_sourceindex");
    private static readonly FieldInfo DevHasControlMasterField = RequireField(typeof(SongcastDirectDevice), "_has_control_master");
    private static readonly FieldInfo DevLostControlField =
        typeof(SongcastDirectDevice).GetField("LostControl", AnyInstance)
        ?? typeof(SongcastDirectDevice).GetField("m_LostControl", AnyInstance)
        ?? throw new MissingFieldException(typeof(SongcastDirectDevice).FullName, "LostControl");
    private static readonly MethodInfo DevWriteBarrierMethod =
        FindMethod(typeof(SongcastDirectDevice), "WriteBarrier", new[] { typeof(bool) })
        ?? RequireMethod(typeof(SongcastDirectDevice), "WriteBarrier", Type.EmptyTypes);
    private static readonly MethodInfo DevOnChangedMethod = RequireMethod(typeof(SongcastDirectDevice), "OnChanged", Type.EmptyTypes);
    private static readonly MethodInfo DevUpdatePushNeighborhoodMethod = RequireMethod(typeof(SongcastDirectDevice), "_UpdatePushNeighborhood", Type.EmptyTypes);
    private static readonly MethodInfo DevSetEndpointMethod = RequireMethod(typeof(SongcastDirectDevice), "SetEndpoint", new[] { typeof(RoonEndpoint) });

    // Module fields & methods
    private static readonly FieldInfo ModStateField = RequireField(typeof(RoonModule), "_state");
    private static readonly FieldInfo ModIsEnabledField = RequireField(typeof(RoonModule), "_isenabled");
    private static readonly MethodInfo ModDirtyMethod = RequireMethod(typeof(RoonModule), "Dirty", Type.EmptyTypes);
    private static readonly MethodInfo ModAddScdEndpointMethod = RequireMethod(typeof(RoonModule), "_AddSongcastDirectEndpoint", new[] { typeof(SongcastDirectDevice) });
    private static readonly MethodInfo ModGetOrCreateEndpointMethod = RequireMethod(
        typeof(RoonModule),
        "GetOrCreateEndpoint",
        new[] { typeof(Sooid), typeof(EndpointType), typeof(string), typeof(RoonAudioDevice), typeof(EndpointIntegration), typeof(bool) });
    private static readonly PropertyInfo ModConfigProp = RequireProperty(typeof(RoonModule), "Config");

    // Endpoint fields & methods
    private static readonly PropertyInfo EpIntegrationProp = RequireProperty(typeof(RoonEndpoint), "EndpointIntegration");
    private static readonly PropertyInfo EpZoneProp = RequireProperty(typeof(RoonEndpoint), "Zone");
    private static readonly PropertyInfo EpSignalPathProp = RequireProperty(typeof(RoonEndpoint), "SignalPath");
    private static readonly MethodInfo EpUpdateSignalPathMethod = RequireMethod(
        typeof(RoonEndpoint),
        "UpdateSignalPath",
        new[]
        {
            typeof(IEnumerable<RoonSignalPathElement>),
            typeof(IEnumerable<RoonSignalPathElement>),
            typeof(IEnumerable<RoonSignalPathElement>),
            typeof(IEnumerable<RoonSignalPathElement>)
        });
    private static readonly MethodInfo EpClearSignalPathMethod = RequireMethod(typeof(RoonEndpoint), "ClearSignalPath", Type.EmptyTypes);

    // SignalPath methods
    private static readonly MethodInfo SpUpdateMethod = RequireMethod(typeof(RoonSignalPath), "Update", new[] { typeof(IEnumerable<RoonSignalPathElement>) });
    private static readonly MethodInfo SpClearMethod = RequireMethod(typeof(RoonSignalPath), "Clear", Type.EmptyTypes);

    // Queue fields/properties
    private static readonly PropertyInfo QueueItemsProp = RequireProperty(typeof(RoonQueue), "Items");
    private static readonly PropertyInfo QueueCursorProp = RequireProperty(typeof(RoonQueue), "Cursor");

    // TransportItem / TransportTrack helpers
    private static readonly PropertyInfo TrackItemProp = RequireProperty(typeof(RoonTransportTrack), "Item");

    // AnalyticsHelper (optional — never fail if Roon renames analytics)
    private static readonly Type? AnalyticsHelperType =
        typeof(SongcastDirect).Assembly.GetType("Roon.Broker.Transport.AnalyticsHelper")
        ?? typeof(SongcastDirect).Assembly.GetType("Sooloos.Broker.Transport.AnalyticsHelper");
    private static readonly MethodInfo? AnalyticsNotifyDiscovered = AnalyticsHelperType?.GetMethod("NotifyDiscovered", AnyStatic);
    private static readonly MethodInfo? AnalyticsNotifyLost = AnalyticsHelperType?.GetMethod("NotifyLost", AnyStatic);
    private static readonly MethodInfo? AnalyticsNotifyEnabled = AnalyticsHelperType?.GetMethod("NotifyEnabled", AnyStatic);

    // Distributed Server active client tracking (optional — fail-safe to -1 if renamed)
    private static readonly FieldInfo? ServerClientsField = FindField(typeof(Roon.Broker.Distributed.Server), "_clients");
    private static readonly ConcurrentDictionary<Type, Func<object, Socket?>?> ConnectionSocketGetters = new();

    // SongcastDirect helpers
    public static CallingThread GetCallingThread(SongcastDirect scd) => (CallingThread)ScdCxField.GetValue(scd)!;
    public static State GetState(SongcastDirect scd) => (State)ScdStateField.GetValue(scd)!;
    public static RoonModule GetModule(SongcastDirect scd) => (RoonModule)ScdModuleField.GetValue(scd)!;
    public static bool IsDisposed(SongcastDirect scd) => (bool)ScdIsDisposedField.GetValue(scd)!;
    public static Dictionary<string, SongcastDirectDevice> GetDevicesDict(SongcastDirect scd) =>
        (Dictionary<string, SongcastDirectDevice>)ScdDevicesField.GetValue(scd)!;
    public static ControlPointStack? GetStack(SongcastDirect scd) => (ControlPointStack?)ScdStackField.GetValue(scd);
    public static string? GetLocalIpAddress(SongcastDirect scd) => (string?)ScdLocalIpField.GetValue(scd);
    public static void MarkDirty(SongcastDirect scd) => ScdDirtyMethod.Invoke(scd, null);

    // SongcastDirectDevice helpers
    public static SongcastDirect GetSongcastDirect(SongcastDirectDevice dev) => (SongcastDirect)DevSongcastField.GetValue(dev)!;
    public static ICpDevice GetCpDevice(SongcastDirectDevice dev) => (ICpDevice)DevCpDeviceField.GetValue(dev)!;
    public static bool IsDisposed(SongcastDirectDevice dev) => (bool)DevIsDisposedField.GetValue(dev)!;
    public static bool IsEnabled(SongcastDirectDevice dev) => (bool)DevIsEnabledField.GetValue(dev)!;
    public static bool IsDisableVolume(SongcastDirectDevice dev) => (bool)DevDisableVolumeField.GetValue(dev)!;
    public static bool IsVolumeSupported(SongcastDirectDevice dev) => (bool)DevSupportsVolumeField.GetValue(dev)!;

    public static void SetDeviceMetadata(
        SongcastDirectDevice dev,
        string? vendor,
        string? model,
        string descriptiveName,
        string? roomName,
        string? configUrl,
        string? serial,
        string? version,
        bool supportsVolume,
        bool supportsDsd,
        int? masterSourceIndex)
    {
        DevWriteBarrierMethod.Invoke(dev, DevWriteBarrierMethod.GetParameters().Length == 1 ? new object[] { false } : null);
        DevVendorNameField.SetValue(dev, vendor);
        DevModelNameField.SetValue(dev, model);
        DevDescriptiveNameField.SetValue(dev, descriptiveName);
        DevDisplayNameField.SetValue(dev, descriptiveName);
        DevRoomNameField.SetValue(dev, roomName);
        if (configUrl != null)
        {
            DevConfigUrlField.SetValue(dev, configUrl);
        }
        if (serial != null)
        {
            DevSerialField.SetValue(dev, serial);
        }
        if (version != null)
        {
            DevVersionField.SetValue(dev, version);
        }
        DevSupportsVolumeField.SetValue(dev, supportsVolume);
        DevSupportsDsdField.SetValue(dev, supportsDsd);
        DevMasterSourceIndexField.SetValue(dev, masterSourceIndex);
        DevOnChangedMethod.Invoke(dev, null);
        try
        {
            DevUpdatePushNeighborhoodMethod.Invoke(dev, null);
        }
        catch
        {
            // Non-critical telemetry update.
        }
    }

    public static void SetMasterSourceIndex(SongcastDirectDevice dev, int? sourceIndex)
    {
        DevMasterSourceIndexField.SetValue(dev, sourceIndex);
    }

    public static bool GetHasControlMaster(SongcastDirectDevice dev) => (bool)DevHasControlMasterField.GetValue(dev)!;
    public static void SetHasControlMaster(SongcastDirectDevice dev, bool value) => DevHasControlMasterField.SetValue(dev, value);

    public static void RaiseLostControl(SongcastDirectDevice dev, bool isMaster, string reason)
    {
        if (DevLostControlField.GetValue(dev) is Action<SongcastDirectDevice, bool, string> handler)
        {
            handler.Invoke(dev, isMaster, reason);
        }
    }

    public static void SetEndpoint(SongcastDirectDevice dev, RoonEndpoint? ep) =>
        DevSetEndpointMethod.Invoke(dev, new object?[] { ep });

    // Module helpers
    public static State GetState(RoonModule module) => (State)ModStateField.GetValue(module)!;
    public static bool IsEnabled(RoonModule module) => (bool)ModIsEnabledField.GetValue(module)!;
    public static void MarkDirty(RoonModule module) => ModDirtyMethod.Invoke(module, null);
    public static void AddSongcastDirectEndpoint(RoonModule module, SongcastDirectDevice dev) =>
        ModAddScdEndpointMethod.Invoke(module, new object[] { dev });

    public static RoonEndpoint GetOrCreateEndpoint(
        RoonModule module,
        Sooid endpointId,
        EndpointType type,
        string descriptiveName,
        RoonAudioDevice device,
        EndpointIntegration integration)
    {
        return (RoonEndpoint)ModGetOrCreateEndpointMethod.Invoke(
            module,
            new object[] { endpointId, type, descriptiveName, device, integration, true })!;
    }

    public static void SaveEndpointVolume(RoonModule module, Sooid endpointId, int volume)
    {
        try
        {
            object? config = ModConfigProp.GetValue(module);
            config?.GetType().GetMethod("SaveEndpointVolume", AnyInstance)?.Invoke(config, new object[] { endpointId, volume });
        }
        catch
        {
        }
    }

    public static void SaveEndpointIsMuted(RoonModule module, Sooid endpointId, bool isMuted)
    {
        try
        {
            object? config = ModConfigProp.GetValue(module);
            config?.GetType().GetMethod("SaveEndpointIsMuted", AnyInstance)?.Invoke(config, new object[] { endpointId, isMuted });
        }
        catch
        {
        }
    }

    // Endpoint / Zone / Queue / SignalPath helpers
    public static EndpointIntegration? GetEndpointIntegration(RoonEndpoint ep) => (EndpointIntegration?)EpIntegrationProp.GetValue(ep);
    public static RoonZone? GetZone(RoonEndpoint ep) => (RoonZone?)EpZoneProp.GetValue(ep);
    public static RoonSignalPath GetEndpointSignalPath(RoonEndpoint ep) => (RoonSignalPath)EpSignalPathProp.GetValue(ep)!;

    public static void UpdateEndpointSignalPath(
        RoonEndpoint ep,
        IEnumerable<RoonSignalPathElement>? source,
        IEnumerable<RoonSignalPathElement>? output)
    {
        EpUpdateSignalPathMethod.Invoke(ep, new object?[] { source, null, output, null });
    }

    public static void ClearEndpointSignalPath(RoonEndpoint ep) => EpClearSignalPathMethod.Invoke(ep, null);

    public static void UpdateSignalPath(RoonSignalPath sp, IEnumerable<RoonSignalPathElement> elements) =>
        SpUpdateMethod.Invoke(sp, new object[] { elements });

    public static void ClearSignalPath(RoonSignalPath sp) => SpClearMethod.Invoke(sp, null);

    public static List<RoonTransportItem> GetQueueItems(RoonQueue queue) =>
        (List<RoonTransportItem>)QueueItemsProp.GetValue(queue)!;

    public static int? GetQueueCursor(RoonQueue queue) =>
        (int?)QueueCursorProp.GetValue(queue);

    public static RoonTransportItem? GetTransportItem(RoonTransportTrack track) =>
        (RoonTransportItem?)TrackItemProp.GetValue(track);

    // Optional analytics notifications (matching stock SongcastDirect)
    public static void NotifyAnalyticsDiscovered(SongcastDirectDevice dev)
    {
        try { AnalyticsNotifyDiscovered?.Invoke(null, new object[] { dev }); } catch { }
    }

    public static void NotifyAnalyticsLost(SongcastDirectDevice dev)
    {
        try { AnalyticsNotifyLost?.Invoke(null, new object[] { dev }); } catch { }
    }

    public static void NotifyAnalyticsEnabled(SongcastDirectDevice dev)
    {
        try { AnalyticsNotifyEnabled?.Invoke(null, new object[] { dev }); } catch { }
    }

    /// <summary>
    /// Counts actively connected Roon Remote clients (live TCP socket in State.Server._clients)
    /// purely in-process on State.MiscThread (zero network traffic).
    /// Returns -1 if client tracking reflection is unavailable (callers should treat -1 as active).
    /// </summary>
    public static Task<int> CountActiveRoonClientsAsync(State state, CancellationToken ct)
    {
        if (ServerClientsField == null || state.Server == null)
        {
            return Task.FromResult(-1);
        }

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));

        try
        {
            state.MiscThread.Post(() =>
            {
                try
                {
                    if (ServerClientsField.GetValue(state.Server) is not IList clients)
                    {
                        tcs.TrySetResult(0);
                        return;
                    }

                    int active = 0;
                    for (int i = 0; i < clients.Count; i++)
                    {
                        object? conn = clients[i];
                        if (conn == null)
                        {
                            continue;
                        }

                        Socket? sock = GetConnectionSocket(conn);
                        if (sock != null)
                        {
                            try
                            {
                                if (sock.Connected)
                                {
                                    active++;
                                }
                            }
                            catch
                            {
                                // Disposed socket -> disconnected client.
                            }
                        }
                    }

                    tcs.TrySetResult(active);
                }
                catch
                {
                    tcs.TrySetResult(-1);
                }
            });
        }
        catch
        {
            tcs.TrySetResult(-1);
        }

        return tcs.Task;
    }

    private static Socket? GetConnectionSocket(object conn)
    {
        Func<object, Socket?>? getter = ConnectionSocketGetters.GetOrAdd(conn.GetType(), static type =>
        {
            FieldInfo? field = FindField(type, "_socket");
            if (field != null && typeof(Socket).IsAssignableFrom(field.FieldType))
            {
                return obj => field.GetValue(obj) as Socket;
            }
            PropertyInfo? prop = FindProperty(type, "Socket");
            if (prop != null && typeof(Socket).IsAssignableFrom(prop.PropertyType))
            {
                return obj => prop.GetValue(obj) as Socket;
            }
            return null;
        });

        try
        {
            return getter?.Invoke(conn);
        }
        catch
        {
            return null;
        }
    }

    private static FieldInfo? FindField(Type type, string name)
    {
        for (Type? t = type; t != null; t = t.BaseType)
        {
            FieldInfo? f = t.GetField(name, AnyInstance | BindingFlags.DeclaredOnly);
            if (f != null) return f;
        }
        return null;
    }

    private static PropertyInfo? FindProperty(Type type, string name)
    {
        for (Type? t = type; t != null; t = t.BaseType)
        {
            PropertyInfo? p = t.GetProperty(name, AnyInstance | BindingFlags.DeclaredOnly);
            if (p != null) return p;
        }
        return null;
    }

    private static FieldInfo RequireField(Type type, string name)
    {
        return FindField(type, name)
               ?? throw new MissingFieldException(type.FullName, name);
    }

    private static PropertyInfo RequireProperty(Type type, string name)
    {
        return FindProperty(type, name)
               ?? throw new MissingMemberException(type.FullName, name);
    }

    private static MethodInfo? FindMethod(Type type, string name, Type[] parameterTypes)
    {
        for (Type? t = type; t != null; t = t.BaseType)
        {
            MethodInfo? m = t.GetMethod(name, AnyInstance | BindingFlags.DeclaredOnly, null, parameterTypes, null);
            if (m != null) return m;
        }
        return null;
    }

    private static MethodInfo RequireMethod(Type type, string name, Type[] parameterTypes)
    {
        return FindMethod(type, name, parameterTypes)
               ?? throw new MissingMethodException(type.FullName, name);
    }
}
