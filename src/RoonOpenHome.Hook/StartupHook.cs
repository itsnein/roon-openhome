using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using RoonOpenHome.Patcher;

/// <summary>
/// .NET Startup Hook loaded via DOTNET_STARTUP_HOOKS=/opt/roon-openhome/RoonOpenHome.Hook.dll.
/// Executes before RoonAppliance.Main() and before Roon.Broker.Core.dll is loaded by CoreCLR:
///   1. Registers an AssemblyLoadContext.Default resolver for RoonOpenHome.Runtime.dll and companions.
///   2. Automatically re-applies the IL hooks if a Roon Server auto-update replaced Roon.Broker.Core.dll.
/// </summary>
internal sealed class StartupHook
{
    private static string _installDir = string.Empty;

    public static void Initialize()
    {
        try
        {
            string? entryName = Assembly.GetEntryAssembly()?.GetName().Name;
            if (!string.Equals(entryName, "RoonAppliance", StringComparison.OrdinalIgnoreCase))
            {
                // Ignore RoonServer watchdog, RAATServer, or other auxiliary dotnet processes.
                return;
            }

            if (IsEnvDisabled("ROON_OPENHOME_ENABLED"))
            {
                return;
            }

            _installDir = ResolveInstallDir();
            if (string.IsNullOrEmpty(_installDir) || !Directory.Exists(_installDir))
            {
                Console.Error.WriteLine("[roon-openhome] StartupHook: install directory not found; skipping.");
                return;
            }

            // Register assembly resolver BEFORE touching any type from RoonOpenHome.Patcher or Mono.Cecil.
            AssemblyLoadContext.Default.Resolving += ResolveOpenHomeAssembly;

            if (!IsEnvDisabled("ROON_OPENHOME_AUTO_PATCH"))
            {
                RunAutoHeal(AppContext.BaseDirectory, _installDir);
            }
        }
        catch (Exception ex)
        {
            // Never prevent RoonAppliance from booting.
            Console.Error.WriteLine($"[roon-openhome] StartupHook warning: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunAutoHeal(string applianceDir, string installDir)
    {
        PatchStatus status = BrokerCorePatcher.GetStatus(applianceDir);
        if (status.Exists && (!status.IsPatched || status.PatchVersion != BrokerCorePatcher.CurrentPatchVersion))
        {
            PatchResult result = BrokerCorePatcher.EnsurePatched(applianceDir, installDir, forceRepatch: false);
            Console.Error.WriteLine($"[roon-openhome] StartupHook auto-heal: {result.Message}");
        }
    }

    private static Assembly? ResolveOpenHomeAssembly(AssemblyLoadContext alc, AssemblyName name)
    {
        if (string.IsNullOrWhiteSpace(name.Name))
        {
            return null;
        }

        string candidate = Path.Combine(_installDir, name.Name + ".dll");
        if (File.Exists(candidate))
        {
            return alc.LoadFromAssemblyPath(candidate);
        }

        return null;
    }

    private static string ResolveInstallDir()
    {
        string? envDir = Environment.GetEnvironmentVariable("ROON_OPENHOME_DIR");
        if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
        {
            return envDir;
        }

        string? hookDir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(hookDir) && Directory.Exists(hookDir))
        {
            return hookDir;
        }

        return "/opt/roon-openhome";
    }

    private static bool IsEnvDisabled(string varName)
    {
        string? val = Environment.GetEnvironmentVariable(varName);
        if (string.IsNullOrWhiteSpace(val))
        {
            return false;
        }
        val = val.Trim().ToLowerInvariant();
        return val is "0" or "false" or "no" or "off";
    }
}
