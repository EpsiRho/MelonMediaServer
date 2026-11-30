namespace Melon.LocalClasses;

internal static class FfmpegTools
{
    public const string InstallHint = "Run MelonInstaller -installFfmpeg or install FFmpeg from https://ffmpeg.org/download.html.";

    public static string? Find(string executable, string? serverDirectory = null)
    {
        var configured = serverDirectory != null ? Environment.GetEnvironmentVariable("MELON_FFMPEG_DIR") : null;
        var path = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        string[] standard = OperatingSystem.IsMacOS()
            ? ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/opt/local/bin"]
            : ["/usr/local/bin", "/usr/bin", "/bin", "/home/linuxbrew/.linuxbrew/bin", "/snap/bin"];

        foreach (var directory in new[] { configured, serverDirectory }.Concat(path).Concat(standard))
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) continue;
            var candidate = Path.Combine(directory, executable);
            if (IsExecutable(candidate)) return candidate;
            // Windows binaries carry .exe; "ffprobe" alone was never found there.
            if (OperatingSystem.IsWindows() && !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && IsExecutable(candidate + ".exe"))
                return candidate + ".exe";
        }

        return null;
    }

    public static bool IsExecutable(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        try { return (File.GetUnixFileMode(path) & execute) != 0; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
