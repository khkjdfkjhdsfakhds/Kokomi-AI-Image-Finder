using System;
using System.IO;

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
#if MACOS
        private const StringComparison PathComparison = StringComparison.Ordinal;
        private static StringComparer PathComparer => StringComparer.Ordinal;
        private static string PathKey(string path) => path ?? "";
#else
        private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
        private static StringComparer PathComparer => StringComparer.OrdinalIgnoreCase;
        private static string PathKey(string path) => (path ?? "").ToLowerInvariant();
#endif

        private static string TrimDirectoryEnd(string path)
            => (path ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private static string DirectoryPrefix(string path)
            => TrimDirectoryEnd(path) + Path.DirectorySeparatorChar;
    }
}
