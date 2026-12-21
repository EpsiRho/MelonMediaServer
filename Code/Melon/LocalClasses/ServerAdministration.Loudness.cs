using Melon.Interface;

namespace Melon.LocalClasses;

public sealed partial class ServerAdministration
{
    public LoudnessStatus GetLoudness() => LoudnessService.Instance.GetStatus();

    public LoudnessStatus SetLoudness(bool? enabled = null, bool? background = null, int? workers = null)
    {
        LoudnessService.Instance.Configure(enabled, background, workers);
        return LoudnessService.Instance.GetStatus();
    }

    public LoudnessStatus ResetLoudness()
    {
        LoudnessService.Instance.Reset();
        return LoudnessService.Instance.GetStatus();
    }
}
