namespace PluginTestDependency;

public static class VersionMarker
{
    public static string Current => typeof(VersionMarker).Assembly.GetName().Version!.Major.ToString();
}
