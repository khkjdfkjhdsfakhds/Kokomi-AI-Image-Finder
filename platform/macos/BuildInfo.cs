using System.Reflection;
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("macos")]

namespace KokomiBuild;

internal static class BuildInfo
{
    private static readonly Assembly Assembly = typeof(BuildInfo).Assembly;
    internal static readonly string AppVersion = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        .InformationalVersion.Split('+')[0];
    internal static readonly string BuiltAt = Assembly.GetName().Version.ToString();
}
