using System.Reflection;
using System.Runtime.Loader;
using Melon.Interface;

namespace Melon.LocalClasses
{
    public class PluginLoadContext : AssemblyLoadContext
    {
        private readonly string _pluginPath;
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string pluginPath) : base(isCollectible: true)
        {
            _pluginPath = Path.GetFullPath(pluginPath);
            _resolver = new AssemblyDependencyResolver(_pluginPath);
        }

        internal Assembly LoadPlugin() => LoadUnlocked(_pluginPath);

        private Assembly LoadUnlocked(string path)
        {
            // Loading from an assembly path keeps the DLL mapped (and locked) on Windows.
            // LoadFromStream copies the PE image and only needs the file during this scan.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return LoadFromStream(file);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var contract = typeof(IPlugin).Assembly;
            if (assemblyName.Name == contract.GetName().Name) return contract;
            string? assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            return assemblyPath is null ? null : LoadUnlocked(assemblyPath);
        }
    }
}
