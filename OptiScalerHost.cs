using System;
using System.Diagnostics;
using System.IO;

namespace ReShadeInjector.ReShade
{
    /// <summary>What was found about OptiScaler in a game's exe folder.</summary>
    public class OptiScalerInfo
    {
        public bool Present { get; set; }

        /// <summary>Full path of OptiScaler.ini next to the exe, or null.</summary>
        public string IniPath { get; set; }

        /// <summary>File name OptiScaler is installed under (dxgi.dll, winmm.dll, ...), when it could be identified.</summary>
        public string ProxyName { get; set; }
    }

    /// <summary>
    /// Cooperation with OptiScaler (installed by the OptiScaler Injector extension or by hand).
    ///
    /// OptiScaler is itself a proxy DLL (dxgi.dll by default), so ReShade cannot also be installed under that
    /// name. OptiScaler documents the supported way: put ReShade next to it as ReShade64.dll and set
    /// [Plugins] LoadReshade=true in OptiScaler.ini. ReShade's config (ReShade.ini, presets, add-ons) then sits
    /// next to the exe exactly as with a normal proxy install.
    /// </summary>
    internal static class OptiScalerHost
    {
        public const string IniFileName = "OptiScaler.ini";

        /// <summary>The file name OptiScaler loads ReShade from.</summary>
        public const string HostedDllName = "ReShade64.dll";

        /// <summary>Copy of a ReShade64.dll that was already there (an OptiScaler build brings its own), restored on Remove.</summary>
        public const string BackupSuffix = ".reshademanager-orig";

        /// <summary>Suffix the OptiScaler Injector's ReShade toggle uses for a switched-off ReShade.</summary>
        public const string DisabledSuffix = ".disabled";

        // The proxy names OptiScaler can be installed as.
        private static readonly string[] KnownProxyNames =
        {
            "dxgi.dll", "winmm.dll", "version.dll", "wininet.dll", "winhttp.dll",
            "dbghelp.dll", "d3d12.dll", "d3d11.dll", "d3d9.dll", "dinput8.dll"
        };

        public static OptiScalerInfo Detect(string gameDir)
        {
            var info = new OptiScalerInfo();
            if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return info;

            try
            {
                var ini = Path.Combine(gameDir, IniFileName);
                info.IniPath = File.Exists(ini) ? ini : null;

                foreach (var name in KnownProxyNames)
                {
                    var path = Path.Combine(gameDir, name);
                    if (File.Exists(path) && VersionInfoMatches(path, "optiscaler"))
                    {
                        info.ProxyName = name;
                        break;
                    }
                }

                info.Present = info.IniPath != null ||
                               info.ProxyName != null ||
                               File.Exists(Path.Combine(gameDir, "OptiScaler.dll")) ||
                               File.Exists(Path.Combine(gameDir, "OptiScaler", "OptiScaler.dll"));
            }
            catch
            {
                // Detection is best effort; "not found" just means ReShade uses the normal proxy path.
            }

            return info;
        }

        /// <summary>True when the file is a ReShade build, judged by its version resource (not by its name).</summary>
        public static bool IsReShadeBinary(string path)
        {
            return VersionInfoMatches(path, "reshade", "crosire");
        }

        private static bool VersionInfoMatches(string path, params string[] needles)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
                var v = FileVersionInfo.GetVersionInfo(path);
                var fields = new[] { v.ProductName, v.FileDescription, v.InternalName, v.OriginalFilename, v.CompanyName };
                foreach (var field in fields)
                {
                    if (string.IsNullOrEmpty(field)) continue;
                    foreach (var needle in needles)
                        if (field.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>Current [Plugins] LoadReshade value ("auto" / "true" / "false"), or null when not present.</summary>
        public static string ReadLoadReshade(string iniPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath)) return null;
                var section = (string)null;
                foreach (var raw in File.ReadAllLines(iniPath))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        section = line.Substring(1, line.Length - 2);
                        continue;
                    }
                    if (!string.Equals(section, "Plugins", StringComparison.OrdinalIgnoreCase)) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (string.Equals(line.Substring(0, eq).Trim(), "LoadReshade", StringComparison.OrdinalIgnoreCase))
                        return line.Substring(eq + 1).Trim();
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>Writes [Plugins] LoadReshade=&lt;value&gt; into OptiScaler.ini, leaving everything else as it is.</summary>
        public static void SetLoadReshade(string iniPath, string value)
        {
            if (string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath)) return;
            var text = File.ReadAllText(iniPath);
            File.WriteAllText(iniPath, ReshadeInjectionService.SetIniValue(text, "Plugins", "LoadReshade", value));
        }
    }
}
