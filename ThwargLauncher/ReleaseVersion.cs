using System.Reflection;

[assembly: AssemblyVersion(ThwargRelease.Version)]
[assembly: AssemblyFileVersion(ThwargRelease.Version)]

// MSI compares the first three fields. Keep the fourth at zero.
internal static class ThwargRelease
{
    internal const string Version = "7.5.0.0";
}
