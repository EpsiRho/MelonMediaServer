using System.ComponentModel;
using System.Diagnostics;
using Melon.LocalClasses;

namespace MelonInstaller.Classes;

internal static class FfmpegSetup
{
    public static async Task OfferIfMissingAsync(string installDirectory, bool interactive)
    {
        if (!SupportedPlatform || IsInstalled(installDirectory)) return;

        Console.WriteLine($"[!] FFmpeg enables visuals for compressed audio. {FfmpegTools.InstallHint}");
        if (!interactive || Console.IsInputRedirected || Console.IsOutputRedirected || InstallCommand() == null) return;

        Console.Write("Install FFmpeg now? (y/N) ");
        if (string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
            await InstallAsync(installDirectory);
    }

    public static async Task<int> InstallAsync(string installDirectory)
    {
        if (!SupportedPlatform)
        {
            Console.WriteLine("Melon uses the Windows audio decoder on Windows.");
            return 0;
        }

        if (IsInstalled(installDirectory))
        {
            Console.WriteLine("FFmpeg and ffprobe are already available.");
            return 0;
        }

        var command = InstallCommand();
        if (command == null)
        {
            Console.Error.WriteLine("Install FFmpeg with your distribution's package manager or use https://ffmpeg.org/download.html.");
            if (OperatingSystem.IsMacOS()) Console.Error.WriteLine("With Homebrew installed, rerun MelonInstaller -installFfmpeg.");
            return 1;
        }

        // Inherit the terminal so sudo and the package manager can request confirmation.
        Console.WriteLine($"Installing FFmpeg with {Path.GetFileName(command.FileName)} {string.Join(' ', command.ArgumentList)}");
        try
        {
            using var process = Process.Start(command)!;
            await process.WaitForExitAsync();
            if (process.ExitCode == 0 && IsInstalled(installDirectory))
            {
                Console.WriteLine("FFmpeg and ffprobe are available.");
                return 0;
            }
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
        }

        Console.Error.WriteLine("FFmpeg setup did not find both tools. Install ffmpeg and ffprobe or point MELON_FFMPEG_DIR to their directory.");
        return 1;
    }

    private static bool SupportedPlatform => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    private static bool IsInstalled(string installDirectory)
    {
        string serverDirectory = Path.GetFullPath(Path.Combine(installDirectory, "Server"));
        return FfmpegTools.Find("ffmpeg", serverDirectory) != null && FfmpegTools.Find("ffprobe", serverDirectory) != null;
    }

    private static ProcessStartInfo? InstallCommand()
    {
        if (OperatingSystem.IsMacOS())
        {
            string? brew = FfmpegTools.Find("brew");
            return brew == null ? null : Command(brew, "install", "ffmpeg");
        }

        if (FfmpegTools.IsExecutable("/usr/bin/apt-get")) return LinuxCommand("/usr/bin/apt-get", "install", "ffmpeg");
        if (FfmpegTools.IsExecutable("/usr/bin/dnf")) return LinuxCommand("/usr/bin/dnf", "install", "ffmpeg-free");
        if (FfmpegTools.IsExecutable("/usr/bin/pacman")) return LinuxCommand("/usr/bin/pacman", "-S", "ffmpeg");
        return null;
    }

    private static ProcessStartInfo LinuxCommand(string executable, params string[] arguments) =>
        FfmpegTools.IsExecutable("/usr/bin/sudo") && Environment.UserName != "root"
            ? Command("/usr/bin/sudo", [executable, .. arguments])
            : Command(executable, arguments);

    private static ProcessStartInfo Command(string executable, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }
}
