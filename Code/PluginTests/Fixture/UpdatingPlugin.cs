using Melon.Interface;
using PluginTestDependency;

public sealed class UpdatingPlugin : IPlugin
{
    public string Name => "Updating plugin";
    public string Version => VersionMarker.Current;
    public string Authors => "Fixture";
    public string Description => "";
    public IHost Host { get; set; } = null!;
    public IWebApi WebApi { get; set; } = null!;
    public void LoadMelonCommands(IHost host) => Host = host;
    public void LoadMelonServerCommands(IWebApi api) => WebApi = api;
    public Dictionary<string, string> GetHelpOptions() => [];
    public int Execute() { File.AppendAllText("plugin-lifecycle.log", $"start {Version}\n"); return 0; }
    public int Destroy() { File.AppendAllText("plugin-lifecycle.log", $"stop {Version}\n"); return 0; }
}
