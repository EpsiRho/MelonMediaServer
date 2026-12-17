# Plugin replacement regression

Run from the repository root with the .NET 10 SDK, preferably on Windows where assemblies
mapped from disk would keep the DLLs locked:

```powershell
dotnet build Code/PluginTests/Fixture -c Release -p:Version=1.0.0 -o Code/PluginTests/bin/fixture-v1
dotnet build Code/PluginTests/Fixture -c Release -p:Version=2.0.0 -o Code/PluginTests/bin/fixture-v2
dotnet run --project Code/PluginTests -c Release -- Code/PluginTests/bin/fixture-v1 Code/PluginTests/bin/fixture-v2
```

The fixture runs against the Controller's administration rescan command using a temporary plugin directory. It doesn't start a live server, use MongoDB, or access existing plugins.
