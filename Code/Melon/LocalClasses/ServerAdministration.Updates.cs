using System.Diagnostics;
using System.Net.Http.Json;
using Melon.Interface;
using Melon.Models;

namespace Melon.LocalClasses;

/// <summary>What the server needs from MelonInstaller to update a release bundle (set by MelonWebApi, which references it).</summary>
/// <param name="Stage">Downloads, checks and unpacks a bundle (url, sha256 digest, download percent, "verifying now"); returns the stage folder.</param>
/// <param name="SwapInPlace">Linux and macOS: swaps the staged files in while the server runs, putting everything back on failure.</param>
/// <param name="LaunchWindowsSwap">Windows: starts the script that swaps the files once this process exits, then starts the server.</param>
/// <param name="IsBundleAsset">True for this platform's bundle zip.</param>
/// <param name="CleanStale">Removes stage folders left by earlier updates.</param>
public sealed record UpdateHooks(
    Func<string?, string?, Action<double>, Action, Task<string>> Stage,
    Action<string> SwapInPlace,
    Action<string> LaunchWindowsSwap,
    Func<string, bool> IsBundleAsset,
    Action CleanStale);

public sealed partial class ServerAdministration
{
    public UpdateHooks? Updates { private get; set; }
    private readonly SemaphoreSlim updateLock = new(1);
    private UpdateProgress? update;
    private static string Installed => $"{StateManager.Branch}-{StateManager.Version}";

    public UpdateProgress GetUpdateStatus() => update ?? UpdateProgress.Idle(Installed);

    /// <summary>
    /// Called once at startup. A status file that says the server was going down for an update is settled here: the
    /// update is done when this is the version it was installing, and failed otherwise (the swap was rolled back).
    /// </summary>
    public void FinishUpdate()
    {
        var saved = UpdateProgress.Read(StateManager.melonPath);
        if (saved != null && saved.Active)
        {
            bool installed = saved.ToVersion.Equals(Installed, StringComparison.OrdinalIgnoreCase);
            saved = installed
                ? saved.At(UpdateProgress.Steps.Done, $"Updated to {Installed}", 100)
                : saved.Fail($"The update didn't finish. Melon is still on {Installed}.");
            Report(saved);
        }
        else update = saved;
        try { Updates?.CleanStale(); }
        catch (Exception e) { Serilog.Log.Warning(e, "Could not clean up an earlier update"); }
    }

    private void Report(UpdateProgress next, bool publish = true)
    {
        update = next;
        try { next.Write(StateManager.melonPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Serilog.Log.Warning(e, "Could not write the update status"); }
        if (publish) Messages.Publish("update", next.Message);
    }

    private static async Task<GithubResponse[]> FetchReleases()
    {
        // MELON_RELEASES_URL points at a mirror of GitHub's release list (same JSON), for testing updates or offline installs.
        var feed = Environment.GetEnvironmentVariable("MELON_RELEASES_URL") is { Length: > 0 } custom ? custom
            : "https://api.github.com/repos/EpsiRho/MelonMediaServer/releases?per_page=100";
        using var request = new HttpRequestMessage(HttpMethod.Get, feed);
        request.Headers.UserAgent.ParseAdd("MelonUpdater");
        using var response = await Releases.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var releases = await response.Content.ReadFromJsonAsync<GithubResponse[]>() ?? throw new IOException("Empty release list.");
        // A release counts by its tag, or by its title when the tag isn't "Branch-version" (see ReleaseTag.TagOf).
        return releases.Where(r => !r.draft && ReleaseTag.TagOf(r.tag_name, r.name) != null).ToArray();
    }

    /// <summary>The newest release on <paramref name="branch"/> (this server's branch when null), and the branches there are.</summary>
    private static async Task<(GithubResponse Release, ReleaseTag Tag, string[] Branches)> FetchRelease(string? branch)
    {
        var releases = await FetchReleases();
        var tags = releases.Select(r => ReleaseTag.TagOf(r.tag_name, r.name)!).ToArray();
        var branches = ReleaseTag.Branches(tags);
        var wanted = string.IsNullOrWhiteSpace(branch) ? StateManager.Branch : branch.Trim();
        var name = branches.FirstOrDefault(b => b.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There are no releases on the {wanted} branch. Branches: {string.Join(", ", branches)}.");
        var latest = ReleaseTag.Latest(tags, name)!;
        return (releases.First(r => ReleaseTag.TagOf(r.tag_name, r.name) == latest.Tag), latest, branches);
    }

    private static bool Switching(ReleaseTag target) => !target.Branch.Equals(StateManager.Branch, StringComparison.OrdinalIgnoreCase);

    /// <summary>On this branch: a newer version. On another branch: any version (a switch may go to a lower number).</summary>
    private static bool Worth(ReleaseTag target) => Switching(target) || target.Version > Version.Parse(StateManager.Version);

    public async Task<ReleaseInfo> CheckForUpdates(string? branch = null)
    {
        var (release, tag, branches) = await FetchRelease(branch);
        return new(Worth(tag), StateManager.Version, tag.Tag, release.body ?? "", tag.Branch, StateManager.Branch, branches,
            Switching(tag) && tag.Version < Version.Parse(StateManager.Version));
    }

    /// <summary>
    /// Starts updating to the newest release on <paramref name="branch"/> (this server's branch when null). Returns once
    /// the release is chosen; the download, checks, stop and swap carry on in the background. Follow them with
    /// <see cref="GetUpdateStatus"/> and the "update" controller messages. False when already up to date.
    /// </summary>
    public async Task<bool> ApplyUpdate(string? branch = null)
    {
        var hooks = Updates ?? throw new InvalidOperationException("This server can't update itself.");
        if (!await updateLock.WaitAsync(0)) throw new InvalidOperationException("An update is already running.");
        bool started = false;
        try
        {
            Report(UpdateProgress.Idle(Installed).At(UpdateProgress.Steps.Checking, "Checking for the newest release"));
            var (release, tag, _) = await FetchRelease(branch);
            if (!Worth(tag))
            {
                Report(UpdateProgress.Idle(Installed));
                return false;
            }
            var asset = release.assets?.FirstOrDefault(a => hooks.IsBundleAsset(a.name));
            update = update! with { ToVersion = tag.Tag };
            started = true;
            _ = Task.Run(() => RunUpdate(hooks, asset?.browser_download_url, asset?.digest, tag));
            return true;
        }
        catch (Exception e)
        {
            Report(GetUpdateStatus().Fail("Couldn't check for the update.", e.Message));
            throw;
        }
        finally { if (!started) updateLock.Release(); }
    }

    private async Task RunUpdate(UpdateHooks hooks, string? url, string? digest, ReleaseTag tag)
    {
        try
        {
            double lastPublished = -10;
            var stage = await hooks.Stage(url, digest,
                percent =>
                {
                    // Every percent goes to the status; controllers are told every 5.
                    bool publish = percent < 0 ? lastPublished == -10 : percent >= lastPublished + 5 || percent >= 100;
                    if (publish) lastPublished = percent;
                    Report(update!.At(UpdateProgress.Steps.Downloading, $"Downloading {tag.Title}", percent), publish);
                },
                () => Report(update!.At(UpdateProgress.Steps.Verifying, "Checking the download")));

            Report(update!.At(UpdateProgress.Steps.Stopping, "Stopping the library scan"));
            if (!MelonScanner.StopAndWait(TimeSpan.FromMinutes(2)))
                throw new TimeoutException("The library scan didn't stop within 2 minutes.");
            ArtworkService.Instance.CancelAndWait();
            Report(update!.At(UpdateProgress.Steps.Stopping, "Stopping Melon"));

            if (OperatingSystem.IsWindows())
            {
                // The script takes over from here: it waits for this process to exit, then writes "installing".
                hooks.LaunchWindowsSwap(stage);
            }
            else
            {
                // Read before the swap: afterwards Linux reports the old exe's new place in the stage folder.
                var exe = Environment.ProcessPath ?? throw new FileNotFoundException("Can't find the server to restart.");
                Report(update!.At(UpdateProgress.Steps.Installing, "Replacing Melon's files"));
                hooks.SwapInPlace(stage);
                Report(update!.At(UpdateProgress.Steps.Restarting, "Starting the new version"));
                StartNewServer(exe);
            }
            Stop();
        }
        catch (Exception e)
        {
            Serilog.Log.Error(e, "Update to {Version} failed", tag.Tag);
            Report(update!.Fail($"The update didn't install. Melon is still on {Installed}.", e.Message));
        }
        finally { updateLock.Release(); }
    }

    /// <summary>
    /// Linux and macOS, after the swap: has the new version started once this process exits. Under systemd or launchd
    /// the service manager restarts the unit; otherwise a detached shell starts the new exe with the same arguments.
    /// </summary>
    private static void StartNewServer(string exe)
    {
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("INVOCATION_ID") != null && SystemdUnit() is var (unit, user))
        {
            // --no-block: the restart stops this process, so don't wait for it.
            var start = new ProcessStartInfo("systemctl") { UseShellExecute = false };
            foreach (var arg in (user ? new[] { "--user" } : []).Concat(["--no-block", "restart", unit])) start.ArgumentList.Add(arg);
            Process.Start(start)?.WaitForExit(10000);
            return;
        }
        if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("XPC_SERVICE_NAME") is { Length: > 0 } label && label != "0")
        {
            var start = new ProcessStartInfo("/bin/launchctl") { UseShellExecute = false };
            foreach (var arg in new[] { "kickstart", "-k", $"system/{label}" }) start.ArgumentList.Add(arg);
            Process.Start(start);
            return;
        }
        // The new server waits for this one to let go of the data folder (see Program's --updated).
        var shell = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in new[] { "-c", "nohup \"$@\" </dev/null >/dev/null 2>&1 &", "melon", exe, "--updated", "--dataPath", StateManager.melonPath })
            shell.ArgumentList.Add(arg);
        Process.Start(shell)?.WaitForExit(10000);
    }

    /// <summary>The systemd service this process runs in, from /proc/self/cgroup, and whether it's a user unit.</summary>
    private static (string Unit, bool User)? SystemdUnit()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                var path = line[(line.LastIndexOf(':') + 1)..];
                var unit = path.Split('/').LastOrDefault(p => p.EndsWith(".service"));
                if (unit != null) return (unit, path.Contains("/user@"));
            }
        }
        catch (IOException) { }
        return null;
    }
}
