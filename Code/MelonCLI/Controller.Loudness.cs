using Melon.Interface;
using Melon.Models;
using Admin = Melon.Interface.IMelonAdministration;

namespace MelonCLI;

internal sealed partial class Controller
{
    private async Task LoudnessSettings()
    {
        while (true)
        {
            var l = await Read<LoudnessStatus>(nameof(Admin.GetLoudness));
            var page = new Screen(T("Volume leveling"));
            page.Body.Add(new Cards([
                new Card(T("Status"), T(l.Enabled ? "On" : "Off"), Dot: l.Enabled ? Tone.Good : Tone.Faint),
                new Card(T("Measured"), $"{l.Measured:N0} / {l.Tracks:N0}", T("songs measured")),
                new Card(T("Waiting"), $"{l.Queued:N0}", l.Running > 0 ? $"{T("Measuring")} {l.Running:N0}" : null, Dot: l.Running > 0 ? Tone.Info : null)], 22));
            page.Body.Add(new Panel(T("About"), new Para(T("Melon measures how loud each song is so apps can play them at an even volume. The audio itself is never changed."), Tone.Muted)));

            page.Items.Add(Setting("Volume leveling", T(l.Enabled ? "On" : "Off"),
                () => Write(nameof(Admin.SetLoudness), new { enabled = !l.Enabled })));
            page.Items.Add(Setting("Measure the whole library", T(l.Background ? "On" : "Off"),
                () => Write(nameof(Admin.SetLoudness), new { background = !l.Background })));
            page.Items.Add(Setting("Songs measured at once", l.Workers.ToString(), async () =>
                await Write(nameof(Admin.SetLoudness), new { workers = await AskInt("Songs measured at once", l.Workers, 1, 8) })));
            if (l.Measured > 0)
                page.Items.Add(Action("Measure again", async () =>
                {
                    await Confirm("Measure again", T("Every song's loudness is forgotten and measured again."));
                    await Write(nameof(Admin.ResetLoudness));
                    Say(T("Measurements cleared."));
                }, Tone.Warn));

            page.Notice = notice; page.NoticeTone = noticeTone;
            var row = await ui.Menu(page);
            if (row == null) return;
            notice = "";
            try { await row.Run!(); } catch (Back) { }
        }
    }

    private async Task DeletedTracks()
    {
        while (true)
        {
            TrashView[] tracks;
            try { tracks = await Read<TrashView[]>(nameof(Admin.ListDeletedTracks)); }
            catch (InvalidOperationException ex) when (ex.Message == "Unknown method.")
            { throw new InvalidOperationException(T("Update the Melon server to manage deleted tracks here."), ex); }

            var page = new Screen(T("Recently deleted"));
            page.Body.Add(new Para(T("Restore tracks before Melon removes their files."), Tone.Muted));
            if (tracks.Length == 0) page.Body.Add(new Callout(T("No tracks waiting for deletion."), Tone.Info));
            else
                page.Items.Add(Action("Restore all", async () =>
                {
                    await Confirm("Restore all", $"{tracks.Length:N0} {T("tracks")}");
                    await Restore(tracks.Select(t => t._id).ToArray());
                }));
            foreach (var track in tracks.OrderBy(t => t.PurgeAtUtc))
            {
                var title = string.IsNullOrWhiteSpace(track.Name) ? T("Untitled track") : track.Name;
                var artists = string.Join(", ", track.TrackArtists.Select(a => a.Name));
                var details = string.Join(" · ", new[] { artists, track.Album?.Name }.Where(v => !string.IsNullOrWhiteSpace(v)));
                string when = !string.IsNullOrWhiteSpace(track.PurgeError) ? T("File removal failed")
                    : track.PurgeAtUtc <= DateTime.UtcNow ? T("File removal due.") : track.PurgeAtUtc.ToLocalTime().ToString("g");
                page.Items.Add(new Entry(title, async () =>
                {
                    await Confirm("Restore", details.Length > 0 ? $"{title}\n{details}" : title);
                    await Restore([track._id]);
                }) { Value = when, ValueTone = string.IsNullOrWhiteSpace(track.PurgeError) ? Tone.Muted : Tone.Warn });
            }

            page.Notice = notice; page.NoticeTone = noticeTone;
            var row = await ui.Menu(page);
            if (row == null) return;
            notice = "";
            try { await row.Run!(); } catch (Back) { }
        }
    }

    private async Task Restore(string[] ids)
    {
        var result = await Read<EditResult>(nameof(Admin.RestoreDeletedTracks), new { ids });
        Say(result.Message);
    }
}
