using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace OasisManager.Bridge;

/// <summary>
/// Registers a dependency resolver as early as possible. OasisBot loads plugins with
/// <see cref="Assembly.LoadFrom(string)"/> from Data/Plugins; the resolver makes sure the
/// sibling OasisManager.Shared.dll is found even if host probing does not look there first.
/// </summary>
internal static class ModuleInit
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        AssemblyLoadContext.Default.Resolving += Resolve;
    }

    private static Assembly Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        if (!string.Equals(name.Name, "OasisManager.Shared", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var location = typeof(ModuleInit).Assembly.Location;
            var directory = string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
            if (string.IsNullOrEmpty(directory))
                return null;

            var candidate = Path.Combine(directory, "OasisManager.Shared.dll");
            if (!File.Exists(candidate))
                return null;

            return context.LoadFromAssemblyPath(candidate);
        }
        catch
        {
            return null;
        }
    }
}
