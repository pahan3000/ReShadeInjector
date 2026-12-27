using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReShadeInjector.ReShade;

namespace ReShadeInjector.ReShade
{
    /// <summary>
    /// Validates a user-picked folder that contains an extracted ReShade build
    /// (ReShade32.dll and/or ReShade64.dll at the top level — the files you get
    /// by opening the official ReShade Setup.exe with 7-Zip / WinRAR).
    /// </summary>
    public static class ReshadeLocalSource
    {
        public const string Dll32 = "ReShade32.dll";
        public const string Dll64 = "ReShade64.dll";

        /// <summary>
        /// Optional config/preset files copied into the game folder on inject when present
        /// in the ReShade source folder (same names as in a typical manual install).
        /// </summary>
        public static readonly string[] OptionalIniFiles =
        {
            "ReShade.ini",
            "ReShadePreset.ini",
        };

        public static bool TryValidate(string folderPath, out string error)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                error = "No ReShade folder is set. Open ReShade Manager settings and pick the folder that contains ReShade32.dll / ReShade64.dll.";
                return false;
            }

            if (!Directory.Exists(folderPath))
            {
                error = $"ReShade folder does not exist: {folderPath}";
                return false;
            }

            var has32 = File.Exists(Path.Combine(folderPath, Dll32));
            var has64 = File.Exists(Path.Combine(folderPath, Dll64));

            if (!has32 && !has64)
            {
                error = "That folder doesn't look like an extracted ReShade build — expected ReShade32.dll and/or ReShade64.dll at the top level. " +
                        "Open the official ReShade Setup.exe with an archive tool and extract those DLLs into a folder, then point settings at it.";
                return false;
            }

            error = null;
            return true;
        }

        public static string GetDllPath(string reshadeFolderPath, GameArchitecture arch)
        {
            var name = arch == GameArchitecture.X64 ? Dll64 : Dll32;
            return Path.Combine(reshadeFolderPath, name);
        }

        public static string GetDisplayLabel(string reshadeFolderPath)
        {
            if (string.IsNullOrEmpty(reshadeFolderPath)) return null;
            var trimmed = reshadeFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.GetFileName(trimmed);
        }

        /// <summary>Which optional INI files exist in the configured ReShade folder (for status text).</summary>
        public static IEnumerable<string> PresentIniFiles(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                yield break;

            foreach (var name in OptionalIniFiles)
            {
                if (File.Exists(Path.Combine(folderPath, name)))
                    yield return name;
            }
        }
    }

    /// <summary>
    /// Scans a user-picked addons folder and managed package subfolders for ReShade add-on binaries
    /// (.addon32 / .addon64 / .addon).
    /// </summary>
    public static class ReshadeAddonScanner
    {
        private static readonly string[] Extensions = { ".addon32", ".addon64", ".addon" };

        public static List<ReshadeAddonInfo> Scan(string folderPath)
        {
            var result = new List<ReshadeAddonInfo>();
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return result;

            try
            {
                foreach (var path in Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(path);
                    if (string.IsNullOrEmpty(ext)) continue;
                    if (!Extensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    int bits = 0;
                    if (string.Equals(ext, ".addon32", StringComparison.OrdinalIgnoreCase)) bits = 32;
                    else if (string.Equals(ext, ".addon64", StringComparison.OrdinalIgnoreCase)) bits = 64;

                    result.Add(new ReshadeAddonInfo
                    {
                        FileName = Path.GetFileName(path),
                        FullPath = path,
                        ArchitectureBits = bits
                    });
                }
            }
            catch
            {
                // Permission / IO errors — return whatever we collected.
            }

            return result.OrderBy(a => a.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static bool TryValidate(string folderPath, out string error)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                error = "No addons folder is set (optional). Leave empty if you don't use ReShade add-ons.";
                return true; // empty is OK
            }

            if (!Directory.Exists(folderPath))
            {
                error = $"Addons folder does not exist: {folderPath}";
                return false;
            }

            error = null;
            return true;
        }
    }
}
