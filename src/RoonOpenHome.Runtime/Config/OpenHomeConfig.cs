using System.Text.Json;
using System.Text.Json.Serialization;

namespace RoonOpenHome.Config;

public sealed class OpenHomeConfig
{
    public const int DefaultQueueDepth = 50;
    public const int MinQueueDepth = 2;
    public const int MaxQueueDepth = 1000;

    private static readonly object SyncLock = new();
    private static OpenHomeConfig? _current;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("queue_depth")]
    public int QueueDepth { get; set; } = DefaultQueueDepth;

    [JsonPropertyName("http_bind_address")]
    public string HttpBindAddress { get; set; } = "0.0.0.0";

    [JsonPropertyName("http_port")]
    public int HttpPort { get; set; } = 0;

    [JsonPropertyName("advertised_host")]
    public string AdvertisedHost { get; set; } = string.Empty;

    [JsonPropertyName("device_name_suffix")]
    public string DeviceNameSuffix { get; set; } = " (OpenHome)";

    [JsonPropertyName("prefer_openhome_over_scd")]
    public bool PreferOpenHomeOverScd { get; set; } = false;

    [JsonPropertyName("startup_buffer_allowance_ms")]
    public int StartupBufferAllowanceMs { get; set; } = 1000;

    [JsonPropertyName("queue_reconcile_debounce_ms")]
    public int QueueReconcileDebounceMs { get; set; } = 250;

    [JsonPropertyName("cloud_delivery_mode")]
    public string CloudDeliveryMode { get; set; } = "cache_proxy";

    [JsonPropertyName("cloud_cache_dir")]
    public string CloudCacheDir { get; set; } = "/dev/shm/roon-openhome-cache";

    [JsonPropertyName("cloud_cache_max_mb")]
    public int CloudCacheMaxMb { get; set; } = 1024;

    [JsonPropertyName("cloud_prefetch_ahead")]
    public int CloudPrefetchAhead { get; set; } = 2;

    [JsonPropertyName("include_artwork_in_didl")]
    public bool IncludeArtworkInDidl { get; set; } = true;

    [JsonPropertyName("artwork_size_px")]
    public int ArtworkSizePx { get; set; } = 512;

    [JsonPropertyName("log_level")]
    public string LogLevel { get; set; } = "info";

    [JsonPropertyName("log_file")]
    public string LogFile { get; set; } = string.Empty;

    [JsonPropertyName("device_udn_allowlist")]
    public List<string> DeviceUdnAllowlist { get; set; } = new();

    [JsonPropertyName("device_udn_denylist")]
    public List<string> DeviceUdnDenylist { get; set; } = new();

    [JsonPropertyName("unicast_discovery_hosts")]
    public List<string> UnicastDiscoveryHosts { get; set; } = new();

    [JsonPropertyName("unicast_arp_discovery")]
    public bool UnicastArpDiscovery { get; set; } = true;

    [JsonPropertyName("monitoring_mode")]
    public string MonitoringMode { get; set; } = "always";

    [JsonPropertyName("client_idle_suspend_ms")]
    public int ClientIdleSuspendMs { get; set; } = 5000;

    [JsonIgnore]
    public string? LoadedFromPath { get; private set; }

    public static OpenHomeConfig Current
    {
        get
        {
            if (_current != null)
            {
                return _current;
            }
            lock (SyncLock)
            {
                return _current ??= Load();
            }
        }
    }

    public static OpenHomeConfig Reload()
    {
        lock (SyncLock)
        {
            _current = Load();
            return _current;
        }
    }

    public bool IsDeviceAllowed(string udn)
    {
        if (string.IsNullOrWhiteSpace(udn))
        {
            return false;
        }

        if (DeviceUdnDenylist.Count > 0 &&
            DeviceUdnDenylist.Any(x => string.Equals(x, udn, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (DeviceUdnAllowlist.Count > 0)
        {
            return DeviceUdnAllowlist.Any(x => string.Equals(x, udn, StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }

    private static OpenHomeConfig Load()
    {
        OpenHomeConfig cfg = new();
        string? configPath = FindConfigPath();
        if (configPath != null)
        {
            try
            {
                string json = File.ReadAllText(configPath);
                OpenHomeConfig? parsed = JsonSerializer.Deserialize<OpenHomeConfig>(
                    json,
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                if (parsed != null)
                {
                    cfg = parsed;
                    cfg.LoadedFromPath = configPath;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[roon-openhome] Failed to parse config '{configPath}': {ex.Message}; using defaults.");
            }
        }

        ApplyEnvironmentOverrides(cfg);
        Normalize(cfg);
        return cfg;
    }

    private static string? FindConfigPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("ROON_OPENHOME_CONFIG");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            return envPath;
        }

        string? installDir = Environment.GetEnvironmentVariable("ROON_OPENHOME_DIR");
        string? assemblyDir = Path.GetDirectoryName(typeof(OpenHomeConfig).Assembly.Location);

        string?[] candidates =
        {
            "/etc/roon-openhome/config.json",
            installDir != null ? Path.Combine(installDir, "config.json") : null,
            assemblyDir != null ? Path.Combine(assemblyDir, "config.json") : null
        };

        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static void ApplyEnvironmentOverrides(OpenHomeConfig cfg)
    {
        if (TryGetEnvBool("ROON_OPENHOME_ENABLED", out bool enabled))
        {
            cfg.Enabled = enabled;
        }
        if (TryGetEnvInt("ROON_OPENHOME_QUEUE_DEPTH", out int queueDepth))
        {
            cfg.QueueDepth = queueDepth;
        }
        if (TryGetEnvInt("ROON_OPENHOME_HTTP_PORT", out int httpPort))
        {
            cfg.HttpPort = httpPort;
        }
        string? host = Environment.GetEnvironmentVariable("ROON_OPENHOME_ADVERTISED_HOST");
        if (!string.IsNullOrWhiteSpace(host))
        {
            cfg.AdvertisedHost = host.Trim();
        }
        string? suffix = Environment.GetEnvironmentVariable("ROON_OPENHOME_NAME_SUFFIX");
        if (suffix != null)
        {
            cfg.DeviceNameSuffix = suffix;
        }
        if (TryGetEnvBool("ROON_OPENHOME_PREFER_OVER_SCD", out bool prefer))
        {
            cfg.PreferOpenHomeOverScd = prefer;
        }
        string? cloudMode = Environment.GetEnvironmentVariable("ROON_OPENHOME_CLOUD_MODE");
        if (!string.IsNullOrWhiteSpace(cloudMode))
        {
            cfg.CloudDeliveryMode = cloudMode.Trim().ToLowerInvariant();
        }
        string? cacheDir = Environment.GetEnvironmentVariable("ROON_OPENHOME_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            cfg.CloudCacheDir = cacheDir.Trim();
        }
        if (TryGetEnvInt("ROON_OPENHOME_CACHE_MAX_MB", out int maxMb))
        {
            cfg.CloudCacheMaxMb = maxMb;
        }
        string? logLevel = Environment.GetEnvironmentVariable("ROON_OPENHOME_LOG_LEVEL");
        if (!string.IsNullOrWhiteSpace(logLevel))
        {
            cfg.LogLevel = logLevel.Trim().ToLowerInvariant();
        }
        string? logFile = Environment.GetEnvironmentVariable("ROON_OPENHOME_LOG_FILE");
        if (!string.IsNullOrWhiteSpace(logFile))
        {
            cfg.LogFile = logFile.Trim();
        }
        string? monitoringMode = Environment.GetEnvironmentVariable("ROON_OPENHOME_MONITORING_MODE");
        if (!string.IsNullOrWhiteSpace(monitoringMode))
        {
            cfg.MonitoringMode = monitoringMode.Trim().ToLowerInvariant();
        }
        if (TryGetEnvInt("ROON_OPENHOME_CLIENT_IDLE_SUSPEND_MS", out int idleSuspendMs))
        {
            cfg.ClientIdleSuspendMs = idleSuspendMs;
        }
    }

    private static void Normalize(OpenHomeConfig cfg)
    {
        cfg.QueueDepth = Math.Clamp(cfg.QueueDepth, MinQueueDepth, MaxQueueDepth);
        cfg.HttpPort = Math.Clamp(cfg.HttpPort, 0, 65535);
        cfg.StartupBufferAllowanceMs = Math.Clamp(cfg.StartupBufferAllowanceMs, 0, 10000);
        cfg.QueueReconcileDebounceMs = Math.Clamp(cfg.QueueReconcileDebounceMs, 50, 5000);
        cfg.CloudCacheMaxMb = Math.Clamp(cfg.CloudCacheMaxMb, 64, 16384);
        cfg.CloudPrefetchAhead = Math.Clamp(cfg.CloudPrefetchAhead, 0, 10);
        cfg.ArtworkSizePx = Math.Clamp(cfg.ArtworkSizePx, 128, 2048);
        if (string.IsNullOrWhiteSpace(cfg.HttpBindAddress))
        {
            cfg.HttpBindAddress = "0.0.0.0";
        }
        cfg.CloudDeliveryMode = (cfg.CloudDeliveryMode ?? "cache_proxy").Trim().ToLowerInvariant() switch
        {
            "direct_redirect" or "redirect" => "direct_redirect",
            "direct_url" or "direct" => "direct_url",
            _ => "cache_proxy"
        };
        if (string.IsNullOrWhiteSpace(cfg.CloudCacheDir))
        {
            cfg.CloudCacheDir = Path.Combine(Path.GetTempPath(), "roon-openhome-cache");
        }
        cfg.LogLevel = (cfg.LogLevel ?? "info").Trim().ToLowerInvariant();
        cfg.MonitoringMode = (cfg.MonitoringMode ?? "always").Trim().ToLowerInvariant() switch
        {
            "client_only" or "clients_only" or "silent" => "client_only",
            "quiet" or "local_clock" => "quiet",
            _ => "always"
        };
        cfg.ClientIdleSuspendMs = Math.Clamp(cfg.ClientIdleSuspendMs, 1000, 300000);
    }

    private static bool TryGetEnvBool(string name, out bool value)
    {
        value = false;
        string? raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        raw = raw.Trim().ToLowerInvariant();
        if (raw is "1" or "true" or "yes" or "on")
        {
            value = true;
            return true;
        }
        if (raw is "0" or "false" or "no" or "off")
        {
            value = false;
            return true;
        }
        return false;
    }

    private static bool TryGetEnvInt(string name, out int value)
    {
        value = 0;
        string? raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) && int.TryParse(raw.Trim(), out value);
    }
}
