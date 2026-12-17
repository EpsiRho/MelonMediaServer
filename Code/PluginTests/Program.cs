using Melon.LocalClasses;

if (args is not [var first, var second])
    throw new ArgumentException("Pass the Release output directories for fixture versions 1 and 2.");
first = Path.GetFullPath(first);
second = Path.GetFullPath(second);
using var scratch = new Scratch();
Environment.CurrentDirectory = scratch.Path;
StateManager.melonPath = scratch.Path;
StateManager.MelonFlags = new();
StateManager.LaunchArgs = [];
StateManager.DisabledPlugins = [];
StateManager.Plugins = [];
StateManager.PluginsContexts = [];
var plugins = Directory.CreateDirectory(Path.Combine(scratch.Path, "Plugins")).FullName;
var admin = ServerAdministration.Instance;

void CopyFixture(string source)
{
    foreach (var name in new[] { "PluginTestFixture.dll", "PluginTestFixture.deps.json", "PluginTestDependency.dll" })
        File.Copy(Path.Combine(source, name), Path.Combine(plugins, name), overwrite: true);
}

void AssertVersion(string version)
{
    var plugin = admin.GetPlugins().Single();
    if (!plugin.IsEnabled || plugin.Version != version)
        throw new Exception($"Expected active fixture version {version}, got {plugin}.");
}

CopyFixture(first);
// Go through the same administration method used by the Controller's Rescan folder action.
admin.ReloadPlugins(rescan: true);
AssertVersion("1");
CopyFixture(second);  // Both active assemblies must be replaceable on Windows before rescan.
AssertVersion("1");    // Replacing the files doesn't restart the running plugin.
admin.ReloadPlugins(rescan: true);
AssertVersion("2");
File.Delete(Path.Combine(plugins, "PluginTestFixture.dll"));
File.Delete(Path.Combine(plugins, "PluginTestDependency.dll"));
AssertVersion("2");
admin.ReloadPlugins(rescan: true);
if (admin.GetPlugins().Length != 0)
    throw new Exception("Deleted plugin is still listed after rescan.");
if (File.ReadAllText("plugin-lifecycle.log") != "start 1\nstop 1\nstart 2\nstop 2\n")
    throw new Exception("Unexpected plugin lifecycle during update/removal.");
Environment.CurrentDirectory = AppContext.BaseDirectory;
Console.WriteLine("Passed: replace/delete loaded plugin and managed dependency; rescan activates replacement and stops removed plugin.");

sealed class Scratch : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("MelonPluginTests-").FullName;
    public void Dispose()
    {
        Environment.CurrentDirectory = AppContext.BaseDirectory;
        Directory.Delete(Path, recursive: true);
    }
}
