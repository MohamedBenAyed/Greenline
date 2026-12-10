using System;
using System.Reflection;

/// <summary>
/// .NET startup hook (DOTNET_STARTUP_HOOKS). Runs before the test host's Main.
/// Instrumented assemblies reference "Greenline.Runtime" by name, but it is not in the
/// test project's deps.json, so we resolve it to this already-loaded assembly.
/// Must be in the global namespace and named StartupHook.
/// </summary>
internal class StartupHook
{
    public static void Initialize()
    {
        var self = typeof(StartupHook).Assembly;
        var selfName = self.GetName().Name;
        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
        {
            var requested = new AssemblyName(args.Name);
            return string.Equals(requested.Name, selfName, StringComparison.OrdinalIgnoreCase) ? self : null;
        };
    }
}
