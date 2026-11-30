using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Melon.Models;

namespace MelonInstaller.Classes;

/// <summary>
/// Updating an installed release bundle in place: download, check, unpack next to the install, then swap the files.
/// </summary>
/// <remarks>
/// The bundle is <c>&lt;root&gt;/Server</c>, <c>Controller</c> (Windows), <c>CLI</c> and <c>Installer</c>. Files are swapped by
/// renaming: the old file moves into the stage's <c>previous</c> folder and the new one takes its place, so a failure
/// part way puts every file back. Renaming works on files that are still running (Windows lets a running exe be renamed,
/// just not deleted or overwritten), so open controllers don't have to close: they keep running the old code and start
/// the new exe once the update is done. Windows can't swap the server's own files while it runs, so a script does the
/// swap after the server exits; Linux and macOS replace files under a running process, so the server swaps in place.
/// </remarks>
public static class BundleUpdate
{
    public const string StagePrefix = ".melon-update-";
    private static readonly string[] Components = ["Server", "Controller", "CLI", "Installer"];

    public static string Rid => OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-x64";
    public static string ServerExe => OperatingSystem.IsWindows() ? "MelonWebApi.exe" : "MelonWebApi";

    /// <summary>True for this platform's bundle zip, with or without the version in its name.</summary>
    public static bool IsBundleAsset(string name) => ReleaseTag.IsBundle(name, Rid);

    /// <summary>
    /// Downloads and unpacks the bundle into a new <c>.melon-update-*</c> folder inside <paramref name="rootPath"/> (same
    /// volume, so the swap is renames only). Returns the stage folder; its <c>payload</c> holds the new files.
    /// </summary>
    /// <param name="progress">Called with download progress (0–100), or -1 when the size isn't known.</param>
    public static async Task<string> Stage(HttpClient http, string rootPath, string? url, string? digest, string? localArchive = null,
        Action<double>? progress = null, Action? verifying = null, CancellationToken cancel = default)
    {
        var root = new DirectoryInfo(rootPath);
        if (!File.Exists(Path.Combine(root.FullName, "Server", ServerExe)))
            throw new InvalidOperationException("Melon isn't installed from a release bundle here, so it can't update itself. Run MelonInstaller instead.");
        if (localArchive == null && url == null)
            throw new InvalidOperationException($"This release has no {Rid} bundle yet. Try again once its build has finished.");
        if (localArchive == null && digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) != true)
            throw new InvalidOperationException("This release's bundle has no checksum, so it can't be checked. Try again in a few minutes.");

        CleanStale(root.FullName);
        var stage = root.CreateSubdirectory(StagePrefix + Guid.NewGuid().ToString("N"));
        try
        {
            var zip = localArchive ?? Path.Combine(stage.FullName, "release.zip");
            if (localArchive == null)
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
                response.EnsureSuccessStatusCode();
                long? length = response.Content.Headers.ContentLength;
                await using (var input = await response.Content.ReadAsStreamAsync(cancel))
                await using (var output = File.Create(zip))
                {
                    var buffer = new byte[1 << 20];
                    long total = 0; int read; double reported = -2;
                    while ((read = await input.ReadAsync(buffer, cancel)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                        total += read;
                        double percent = length > 0 ? Math.Floor(100.0 * total / length.Value) : -1;
                        if (percent != reported) { reported = percent; progress?.Invoke(percent); }
                    }
                }
                verifying?.Invoke();
                await using var check = File.OpenRead(zip);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(check, cancel));
                if (!hash.Equals(digest![7..], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download's checksum didn't match the release. Nothing was changed.");
            }
            else verifying?.Invoke();

            var payload = Path.Combine(stage.FullName, "payload");
            ZipFile.ExtractToDirectory(zip, payload);
            if (localArchive == null) File.Delete(zip);
            Validate(root.FullName, payload);
            if (!OperatingSystem.IsWindows())
                foreach (var file in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories).Where(f => Path.GetExtension(f) == ""))
                    File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            return stage.FullName;
        }
        catch { TryDelete(stage.FullName); throw; }
    }

    /// <summary>Every part installed now must be in the new bundle too, so an update never leaves one behind.</summary>
    private static void Validate(string root, string payload)
    {
        if (!File.Exists(Path.Combine(payload, "Server", ServerExe))) throw new InvalidDataException("The release bundle is missing the server.");
        foreach (var component in Components)
            if (Directory.Exists(Path.Combine(root, component)) && !Directory.Exists(Path.Combine(payload, component)))
                throw new InvalidDataException($"The release bundle is missing {component}.");
    }

    /// <summary>
    /// Linux and macOS: swaps the staged files in while the server runs. On any failure every file goes back and the
    /// exception is rethrown. Afterwards the old files stay in the stage's <c>previous</c> folder until the next update.
    /// </summary>
    public static void SwapInPlace(string stage)
    {
        var root = Directory.GetParent(stage)!.FullName;
        var payload = Path.Combine(stage, "payload");
        var backup = Path.Combine(stage, "previous");
        var moved = new List<string>();     // old files moved into backup
        var installed = new List<string>(); // new files moved into root
        try
        {
            foreach (var component in Components)
            {
                var source = Path.Combine(payload, component);
                if (!Directory.Exists(source)) continue;
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList())
                {
                    var relative = Path.GetRelativePath(payload, file);
                    var destination = Path.Combine(root, relative);
                    var old = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (File.Exists(destination))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
                        File.Move(destination, old);
                        moved.Add(relative);
                    }
                    File.Move(file, destination);
                    installed.Add(relative);
                }
            }
        }
        catch (Exception e)
        {
            foreach (var relative in installed) TryDeleteFile(Path.Combine(root, relative));
            var stuck = new List<string>();
            foreach (var relative in moved)
                try { File.Move(Path.Combine(backup, relative), Path.Combine(root, relative), overwrite: true); }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException) { stuck.Add(relative); }
            // A file that couldn't go back is only in previous now, so keep the folder (CleanStale skips it) and say why.
            if (stuck.Count == 0) TryDelete(stage);
            else File.WriteAllText(Path.Combine(stage, "error.log"), $"{e}\n\nStill in previous: {string.Join(", ", stuck)}\n");
            throw;
        }
        File.WriteAllText(Path.Combine(stage, "swapped"), "");
    }

    /// <summary>
    /// Windows: starts the script that waits for the server to exit, swaps the files and starts it again. It writes its
    /// steps to the status file in <paramref name="dataDirectory"/>.
    /// </summary>
    public static void LaunchWindowsSwap(string stage, int serverProcess, string dataDirectory, bool service, bool restart = true)
    {
        var script = Path.Combine(stage, "Update.ps1");
        using (var source = typeof(BundleUpdate).Assembly.GetManifestResourceStream("MelonInstaller.UpdateWindows.ps1")!)
        using (var output = File.Create(script)) source.CopyTo(output);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Directory.GetParent(stage)!.FullName };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
            "-ServerProcess", serverProcess.ToString(), "-DataDirectory", dataDirectory })
            start.ArgumentList.Add(arg);
        if (!restart) start.ArgumentList.Add("-LeaveStopped");
        if (service) start.ArgumentList.Add("-Service");
        using var updater = Process.Start(start) ?? throw new IOException("Could not start the updater.");
    }

    /// <summary>
    /// Removes stage folders from earlier updates. One can't go while an old controller is still running from its
    /// <c>previous</c> folder (Windows), so this is best effort and runs again next time. A folder with an
    /// <c>error.log</c> and no <c>swapped</c> marker is kept: a failed rollback left files in it.
    /// </summary>
    public static void CleanStale(string rootPath)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(rootPath, StagePrefix + "*"))
            {
                bool swapped = File.Exists(Path.Combine(dir, "swapped"));
                if (!swapped && File.Exists(Path.Combine(dir, "error.log"))) continue;
                if (swapped || Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddMinutes(-10)) TryDelete(dir);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Kept for MelonInstaller's own -update mode on Windows.</summary>
public static class WindowsBundleUpdate
{
    public static bool IsBundleAsset(string name) => ReleaseTag.IsBundle(name, "win-x64");

    public static async Task Prepare(HttpClient http, string rootPath, string? url, string? digest, string dataDirectory,
        int serverProcess, bool service, bool restart = true, string? localArchive = null)
    {
        var stage = await BundleUpdate.Stage(http, rootPath, url, digest, localArchive);
        BundleUpdate.LaunchWindowsSwap(stage, serverProcess, dataDirectory, service, restart);
    }
}
