using Melon.Interface;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MelonGUI;

public sealed partial class MainWindow
{
    private async Task SystemPage(StackPanel page)
    {
        page.Children.Add(Card(Row(Stack(Text("Melon Media Server", "SubtitleTextBlockStyle"),
            Text(status == null ? T(serviceRunning ? "Running" : "Offline") : string.Join(" · ", new[] { status.Version, status.Branch }.Where(s => !string.IsNullOrWhiteSpace(s))))),
            status == null && !serviceRunning ? ButtonFor("Start Melon", StartHost) : ButtonFor("Stop Melon", async () =>
            {
                if (status == null) await DesktopHost.StopService(lifetime.Token);
                else await Command(nameof(IMelonAdministration.Stop));
                stopRequested = true; serviceRunning = false;
                status = null; UpdateWarning(); await Render();
            }, refresh: false))));
        if (status != null)
        {
            page.Children.Add(Card(Row(Text(T("Melon folder")), ButtonFor("Open folder", () => DesktopHost.OpenFolder(status.DataDirectory)))));
            var codes = await Read<string[]>(nameof(IMelonAdministration.GetLanguages));
            var langs = new ComboBox();
            foreach (var code in codes)
            {
                var culture = System.Globalization.CultureInfo.GetCultureInfo(code);
                langs.Items.Add(new ComboBoxItem { Tag = code, Content = culture.NativeName });
            }
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(langs, T("Server language"));
            langs.SelectedIndex = Array.FindIndex(codes, c => c.Equals(language, StringComparison.OrdinalIgnoreCase));
            langs.SelectionChanged += async (_, _) =>
            {
                if (langs.SelectedItem is ComboBoxItem { Tag: string code })
                    await Act(() => Command(nameof(IMelonAdministration.SetDefaultLanguage), new { language = code }));
            };
            page.Children.Add(Card(Row(Text(T("Server language")), langs)));
        }
        var theme = Choices("", "Windows default", "Light", "Dark");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(theme, T("Controller theme"));
        theme.SelectedIndex = Root.RequestedTheme == ElementTheme.Light ? 1 : Root.RequestedTheme == ElementTheme.Dark ? 2 : 0;
        theme.SelectionChanged += (_, _) =>
        {
            try
            {
                Root.RequestedTheme = theme.SelectedIndex == 1 ? ElementTheme.Light : theme.SelectedIndex == 2 ? ElementTheme.Dark : ElementTheme.Default;
                DesktopHost.SaveTheme(Root.RequestedTheme);
            }
            catch (Exception ex) { Error(ex); }
        };
        page.Children.Add(Card(Row(Text(T("Controller theme")), theme)));
        if (status == null) return;
        Section(page, "Updates");
        page.Children.Add(Card(Row(Text(release == null ? T("Melon updates") : release.UpdateAvailable ? T("Update available") + " · " + release.LatestVersion : T("Up to date")),
            ButtonFor("Check for updates", async () => release = await Read<ReleaseInfo>(nameof(IMelonAdministration.CheckForUpdates),
                new { branch = release?.Branch is { Length: > 0 } b ? b : status.Branch })))));
        // Branches come from the release tags; switching is only offered once there is more than one.
        if (release?.Branches is { Length: > 1 } branches)
        {
            var picker = new ComboBox();
            foreach (var name in branches) picker.Items.Add(new ComboBoxItem { Tag = name, Content = name });
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(picker, T("Branch"));
            picker.SelectedIndex = Array.FindIndex(branches, b => b.Equals(release.Branch, StringComparison.OrdinalIgnoreCase));
            picker.SelectionChanged += async (_, _) =>
            {
                if (picker.SelectedItem is ComboBoxItem { Tag: string name })
                    await Act(async () => release = await Read<ReleaseInfo>(nameof(IMelonAdministration.CheckForUpdates), new { branch = name }));
            };
            page.Children.Add(Card(Row(Text(T("Branch")), picker)));
        }
        else page.Children.Add(Card(Row(Text(T("Branch")), Text(status.Branch))));
        if (release?.UpdateAvailable == true && updating?.Active != true)
        {
            bool switching = !release.Branch.Equals(status.Branch, StringComparison.OrdinalIgnoreCase);
            if (release.Downgrade)
                page.Children.Add(Text(T("This goes to a lower version number. Settings and data are kept, but a newer database may not open on the older version.")));
            page.Children.Add(ButtonFor(switching ? "Switch branch" : "Install update", async () =>
            {
                // The update runs in the background; the banner follows it, and this window restarts into the new version.
                if (await Read<bool>(nameof(IMelonAdministration.ApplyUpdate), new { branch = release.Branch })) followingUpdate = true;
                else release = null;
            }, true, false));
        }
        if (release != null)
        {
            Section(page, "Latest changelog");
            var notes = Text(release.ReleaseNotes.Length == 0 ? T("No release notes.") : release.ReleaseNotes);
            notes.IsTextSelectionEnabled = true;
            page.Children.Add(Card(Stack(Text(release.LatestVersion, "BodyStrongTextBlockStyle"), notes)));
        }
        else page.Children.Add(ButtonFor("Latest changelog", async () => release = await Read<ReleaseInfo>(nameof(IMelonAdministration.CheckForUpdates))));
    }
}
