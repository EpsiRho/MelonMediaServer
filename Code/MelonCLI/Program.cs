using System.Text.Json;
using Melon.Interface;
using MelonLib.API;
using MelonUI.Managers;

namespace MelonCLI;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Read before an update renames this exe away (on Linux it would then point at the old copy).
        var exe = Environment.ProcessPath;
        string? data = Environment.GetEnvironmentVariable("MELON_CONTROLLER_DATA_PATH");
        bool statusOnly = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help": case "-h": Console.WriteLine("MelonCLI [--dataPath DIRECTORY] [--status]"); return 0;
                case "--dataPath" when i + 1 < args.Length: data = args[++i]; break;
                case "--status": statusOnly = true; break;
                default: Console.Error.WriteLine("Usage: MelonCLI [--dataPath DIRECTORY] [--status]"); return 2;
            }
        }
        using var lifetime = new CancellationTokenSource();
        Controller? controller = null;
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        try
        {
            if (data != null) data = Path.GetFullPath(data);
            var client = new LocalControllerClient(data);
            if (statusOnly)
            {
                var status = await client.CallAsync(nameof(IMelonAdministration.GetStatus), cancellation: lifetime.Token);
                Console.WriteLine(JsonSerializer.Serialize(status)); return 0;
            }
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
            {
                Console.Error.WriteLine("Open MelonCLI in a terminal, or use --status for JSON."); return 2;
            }
            await using var window = new ConsoleWindowManager { Title = "Melon", TargetFrameRate = 20 };
            controller = new Controller(client, data, window, lifetime.Token, lifetime.Cancel);
            var loop = window.RunAsync(lifetime.Token);
            var app = controller.Run();
            try { await Task.WhenAny(loop, app); }
            finally { lifetime.Cancel(); window.Stop(); }
            try { await Task.WhenAll(loop, app); } catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        return controller?.Relaunch == true ? StartUpdated(exe, args) : 0;
    }

    /// <summary>
    /// Melon was updated while this CLI was open. The exe on disk is the new version now (the old one was renamed out
    /// of the way while it ran), so start it in this same terminal and hand over.
    /// </summary>
    private static int StartUpdated(string? exe, string[] args)
    {
        if (exe == null || !File.Exists(exe)) { Console.WriteLine("Melon was updated. Start MelonCLI again to use the new version."); return 0; }
        var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var next = System.Diagnostics.Process.Start(start);
        if (next == null) return 0;
        Console.CancelKeyPress += (_, e) => e.Cancel = true; // Ctrl+C belongs to the new CLI now
        next.WaitForExit();
        return next.ExitCode;
    }
}
