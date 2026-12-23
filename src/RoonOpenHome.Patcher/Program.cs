namespace RoonOpenHome.Patcher;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            PrintUsage();
            return 2;
        }

        string command = args[0].Trim().ToLowerInvariant();
        string applianceDir = Path.GetFullPath(args[1]);
        string runtimeDir = AppContext.BaseDirectory;
        bool force = false;

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--runtime-dir" && i + 1 < args.Length)
            {
                runtimeDir = Path.GetFullPath(args[++i]);
            }
            else if (args[i] == "--force")
            {
                force = true;
            }
        }

        try
        {
            switch (command)
            {
                case "status":
                {
                    PatchStatus status = BrokerCorePatcher.GetStatus(applianceDir);
                    Console.WriteLine($"BrokerCore: {status.BrokerCorePath}");
                    Console.WriteLine($"Exists:     {status.Exists}");
                    Console.WriteLine($"Patched:    {status.IsPatched}");
                    Console.WriteLine($"Version:    {status.PatchVersion ?? "(none)"}");
                    Console.WriteLine($"Backup:     {(status.HasBackup ? status.BackupPath : "(none)")}");
                    return status.Exists ? 0 : 1;
                }

                case "apply":
                case "ensure":
                {
                    PatchResult res = BrokerCorePatcher.EnsurePatched(applianceDir, runtimeDir, forceRepatch: force || command == "apply");
                    Console.WriteLine(res.Message);
                    return 0;
                }

                case "restore":
                {
                    PatchResult res = BrokerCorePatcher.Restore(applianceDir);
                    Console.WriteLine(res.Message);
                    return 0;
                }

                default:
                    Console.Error.WriteLine($"Unknown command: '{command}'");
                    PrintUsage();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[roon-openhome-patcher] ERROR: {ex.Message}");
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  RoonOpenHome.Patcher status  <RoonServer/Appliance>");
        Console.WriteLine("  RoonOpenHome.Patcher ensure  <RoonServer/Appliance> [--runtime-dir <dir>]");
        Console.WriteLine("  RoonOpenHome.Patcher apply   <RoonServer/Appliance> [--runtime-dir <dir>] [--force]");
        Console.WriteLine("  RoonOpenHome.Patcher restore <RoonServer/Appliance>");
    }
}
