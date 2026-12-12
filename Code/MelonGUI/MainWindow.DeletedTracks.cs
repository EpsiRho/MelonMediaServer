using Melon.Interface;
using Melon.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MelonGUI;

public sealed partial class MainWindow
{
    private async Task ShowDeletedTracks()
    {
        TrashView[] tracks;
        try
        {
            tracks = await Read<TrashView[]>(nameof(IMelonAdministration.ListDeletedTracks));
        }
        catch (InvalidOperationException ex) when (ex.Message == "Unknown method.")
        {
            throw new InvalidOperationException(T("Update the Melon server to manage deleted tracks here."), ex);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Root.ActualTheme,
            Title = T("Recently deleted"),
            CloseButtonText = T("Close"),
            DefaultButton = ContentDialogButton.Close
        };
        if (tracks.Length == 0)
        {
            dialog.Content = Text(T("No tracks waiting for deletion."));
            await dialog.ShowAsync();
            return;
        }

        const int pageSize = 25;
        int currentPage = 0;
        int pageCount = (tracks.Length - 1) / pageSize + 1;
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Multiple,
            Height = 280,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(list, T("Deleted tracks"));
        var previous = new Button { Content = T("Previous") };
        var next = new Button { Content = T("Next") };
        var pageLabel = Text("");
        var paging = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        paging.Children.Add(previous);
        paging.Children.Add(next);
        dialog.PrimaryButtonText = T("Restore selected");
        dialog.IsPrimaryButtonEnabled = false;
        dialog.Content = pageCount == 1 ? list : Stack(list, Row(pageLabel, paging));
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItems.Count > 0;

        void ShowPage()
        {
            list.SelectedItems.Clear();
            list.Items.Clear();
            var offset = currentPage * pageSize;
            foreach (var track in tracks.Skip(offset).Take(pageSize))
            {
                var artists = string.Join(", ", track.TrackArtists.Select(artist => artist.Name));
                var details = string.Join(" · ", new[] { artists, track.Album?.Name }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                var deadline = !string.IsNullOrWhiteSpace(track.PurgeError)
                    ? T("File removal failed; still waiting for deletion.")
                    : track.PurgeAtUtc <= DateTime.UtcNow
                        ? T("File removal due.")
                        : string.Format(T("Scheduled removal: {0:g}"), track.PurgeAtUtc.ToLocalTime());
                var title = string.IsNullOrWhiteSpace(track.Name) ? T("Untitled track") : track.Name;
                var content = Stack(Text(title, "BodyStrongTextBlockStyle"));
                if (details.Length > 0) content.Children.Add(Text(details, "CaptionTextBlockStyle"));
                content.Children.Add(Text(deadline, "CaptionTextBlockStyle"));
                var row = new ListViewItem { Tag = track._id, Content = content };
                AutomationProperties.SetName(row, string.Join(". ",
                    new[] { title, details, deadline }.Where(value => value.Length > 0)));
                list.Items.Add(row);
            }
            previous.IsEnabled = currentPage > 0;
            next.IsEnabled = currentPage + 1 < pageCount;
            pageLabel.Text = string.Format(T("{0}–{1} of {2}"), offset + 1,
                Math.Min(offset + pageSize, tracks.Length), tracks.Length);
            dialog.IsPrimaryButtonEnabled = false;
        }

        previous.Click += (_, _) => { if (currentPage > 0) { currentPage--; ShowPage(); } };
        next.Click += (_, _) => { if (currentPage + 1 < pageCount) { currentPage++; ShowPage(); } };
        ShowPage();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var ids = list.SelectedItems.OfType<ListViewItem>().Select(item => item.Tag)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return;
        var result = await Read<EditResult>(nameof(IMelonAdministration.RestoreDeletedTracks), new { ids });
        Notice(result.Message);
    }
}