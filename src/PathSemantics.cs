using System;
using System.IO;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
#if MACOS
        private const StringComparison PathComparison = StringComparison.Ordinal;
        private static StringComparer PathComparer { get { return StringComparer.Ordinal; } }
        private static string PathKey(string path) { return path ?? ""; }
        private static bool IsAppleDouble(string name) { return name.StartsWith("._", StringComparison.Ordinal); }
#else
        private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
        private static StringComparer PathComparer { get { return StringComparer.OrdinalIgnoreCase; } }
        private static string PathKey(string path) { return (path ?? "").ToLowerInvariant(); }
#endif

        private static string TrimDirectoryEnd(string path)
        {
            return (path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string DirectoryPrefix(string path) { return TrimDirectoryEnd(path) + Path.DirectorySeparatorChar; }
    }
}
