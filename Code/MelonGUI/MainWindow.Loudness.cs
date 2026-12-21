using Melon.Interface;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace MelonGUI;

public sealed partial class MainWindow
{
    private async Task LoudnessSection(StackPanel page)
    {
        LoudnessStatus l;
        try { l = await Read<LoudnessStatus>(nameof(IMelonAdministration.GetLoudness)); }
        catch (InvalidOperationException ex) when (ex.Message == "Unknown method.") { return; }
        Section(page, "Volume leveling");

        var enabled = new ToggleSwitch { IsOn = l.Enabled, OnContent = T("On"), OffContent = T("Off") };
        enabled.Toggled += async (_, _) => await Act(() => Command(nameof(IMelonAdministration.SetLoudness), new { enabled = enabled.IsOn }));
        AutomationProperties.SetName(enabled, T("Volume leveling"));
        page.Children.Add(Card(Row(Stack(Text(T("Volume leveling")),
            Text(T("Melon measures how loud each song is so apps can play them at an even volume. The audio itself is never changed."), "CaptionTextBlockStyle")),
            enabled)));

        var background = new ToggleSwitch { IsOn = l.Background, OnContent = T("On"), OffContent = T("Off") };
        background.Toggled += async (_, _) => await Act(() => Command(nameof(IMelonAdministration.SetLoudness), new { background = background.IsOn }));
        AutomationProperties.SetName(background, T("Measure the whole library"));
        page.Children.Add(Card(Row(Stack(Text(T("Measure the whole library")),
            Text(T("When off, songs are only measured when an app asks about them."), "CaptionTextBlockStyle")),
            background)));

        string progress = $"{l.Measured:N0} / {l.Tracks:N0} {T("songs measured")} · {T("Songs measured at once")}: {l.Workers}"
            + (l.Queued > 0 ? $" · {l.Queued:N0} {T("waiting")}" : "");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(ButtonFor("Edit", () => EditLoudnessWorkers(l)));
        if (l.Measured > 0) buttons.Children.Add(ButtonFor("Measure again", ResetLoudness));
        page.Children.Add(Card(Row(Stack(Text(T("Measurements")), Text(progress, "CaptionTextBlockStyle")), buttons)));
    }

    private async Task EditLoudnessWorkers(LoudnessStatus l)
    {
        var workers = Number("Songs measured at once", l.Workers, 1, 8);
        var content = Stack(workers, Text(T("Each song being measured is decoded in full. Lower this on small servers."), "CaptionTextBlockStyle"));
        if (!await Dialog("Measurements", content, "Save")) return;
        await Command(nameof(IMelonAdministration.SetLoudness), new { workers = Int(workers) });
    }

    private async Task ResetLoudness()
    {
        if (!await Dialog("Measure again", Text(T("Every song's loudness is forgotten and measured again.")), "Measure again", destructive: true)) return;
        await Command(nameof(IMelonAdministration.ResetLoudness));
        Notice("Measurements cleared.");
    }
}
