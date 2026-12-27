using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Playnite.SDK;
using Playnite.SDK.Models;

namespace ReShadeInjector.ReShade
{
    /// <summary>What Playnite knows about the emulator an emulated game starts.</summary>
    public class EmulatorLaunchInfo
    {
        /// <summary>The game's play action is an "Emulator" action.</summary>
        public bool IsEmulatorGame { get; set; }

        public string EmulatorName { get; set; }

        /// <summary>The emulator's install folder (variables expanded).</summary>
        public string InstallDir { get; set; }

        /// <summary>The emulator executable ReShade has to sit next to. Null when it could not be found.</summary>
        public string ExePath { get; set; }

        /// <summary>Why <see cref="ExePath"/> is null, in words the user can act on.</summary>
        public string Error { get; set; }
    }

    /// <summary>
    /// Emulated games do not have an exe of their own: the process that renders is the emulator, so
    /// ReShade has to be injected into the emulator's folder. This works out which exe that is from
    /// Playnite's emulator configuration, and handles the per-game preset swap in the shared ReShade.ini.
    /// </summary>
    public static class ReshadeEmulatorSupport
    {
        /// <summary>Set once by the plugin so static helpers (e.g. exe resolution) can reach Playnite.</summary>
        public static IPlayniteAPI Api;

        public static EmulatorLaunchInfo Resolve(IPlayniteAPI api, Game game, GameAction sourceAction = null)
        {
            var info = new EmulatorLaunchInfo();
            if (api == null || game == null) return info;

            GameAction action = null;
            try
            {
                if (sourceAction != null && sourceAction.Type == GameActionType.Emulator)
                    action = sourceAction;
                else if (game.GameActions != null)
                    action = game.GameActions.FirstOrDefault(a => a != null && a.IsPlayAction && a.Type == GameActionType.Emulator);
            }
            catch
            {
                return info;
            }

            if (action == null) return info;
            info.IsEmulatorGame = true;

            try
            {
                Emulator emulator = null;
                try { emulator = api.Database.Emulators.Get(action.EmulatorId); }
                catch { }

                // The id on the action can be stale (emulator re-added, Steam RetroArch, imported library):
                // fall back to the profile id, the game's platform and finally the emulator's name.
                if (emulator == null)
                    emulator = FindFallbackEmulator(api, game, action);

                if (emulator == null)
                {
                    info.Error = "The emulator this game uses is no longer configured in Playnite.";
                    return info;
                }

                info.EmulatorName = emulator.Name;

                var installDir = MakeAbsolute(Expand(api, game, emulator.InstallDir, null), null);
                if ((string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir)) && IsRetroArch(emulator))
                {
                    var steamDir = FindSteamRetroArchDir();
                    if (steamDir != null) installDir = steamDir;
                }

                info.InstallDir = installDir;
                if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
                {
                    info.Error = "The install folder of emulator \"" + emulator.Name + "\" was not found" +
                                 (string.IsNullOrWhiteSpace(installDir) ? "." : ": " + installDir);
                    return info;
                }

                EmulatorProfile profile = null;
                var profileId = Convert.ToString(action.EmulatorProfileId);
                if (emulator.AllProfiles != null)
                {
                    profile = emulator.AllProfiles.FirstOrDefault(p =>
                        p != null && string.Equals(Convert.ToString(p.Id), profileId, StringComparison.OrdinalIgnoreCase));
                }

                string exe = null;

                var custom = profile as CustomEmulatorProfile;
                if (custom != null && !string.IsNullOrWhiteSpace(custom.Executable))
                {
                    exe = MakeAbsolute(Expand(api, game, custom.Executable, installDir), installDir);
                }
                else
                {
                    var builtIn = profile as BuiltInEmulatorProfile;
                    if (builtIn != null)
                        exe = FindBuiltInExecutable(api, emulator, builtIn, installDir);
                }

                if (string.IsNullOrEmpty(exe) || !File.Exists(exe) ||
                    !string.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    exe = GuessExecutable(installDir, emulator.Name);
                }

                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                {
                    info.Error = "Could not find the executable of emulator \"" + emulator.Name + "\" in " + installDir +
                                 ". Use \"Browse exe\" to pick it.";
                    return info;
                }

                info.ExePath = exe;
            }
            catch (Exception ex)
            {
                info.Error = "Could not resolve the emulator: " + ex.Message;
            }

            return info;
        }

        // ---- Known emulators -----------------------------------------------------------------

        private static readonly string[] KnownEmulatorExePrefixes =
        {
            "pcsx2", "retroarch", "dolphin", "rpcs3", "ppsspp", "duckstation", "cemu", "yuzu", "ryujinx",
            "citra", "xenia", "melonds", "mgba", "snes9x", "flycast", "redream", "mame", "xemu", "vita3k",
            "shadps4", "suyu", "sudachi", "azahar", "lime3ds", "zsnes", "superzsnes", "bsnes", "higan", "mesen", "nestopia", "fceux", "project64", "desmume", "visualboyadvance", "mednafen"
        };

        // Emulators whose renderer is Vulkan (by default, or the only one), whatever their exe imports.
        private static readonly string[] VulkanEmulatorExePrefixes =
        {
            "pcsx2", "shadps4", "rpcs3", "cemu", "ryujinx", "yuzu", "suyu", "sudachi", "vita3k"
        };

        // Emulators that draw through OpenGL (no other renderer, or OpenGL by default).
        private static readonly string[] OpenGlEmulatorExePrefixes =
        {
            "melonds", "mgba", "redream", "xemu", "citra", "lime3ds", "flycast"
        };

        /// <summary>True when the executable is one of the well-known emulators (matched by file name).</summary>
        public static bool IsKnownEmulatorExe(string exePath)
        {
            var name = (Path.GetFileNameWithoutExtension(exePath ?? string.Empty) ?? string.Empty).ToLowerInvariant();
            if (name.Length == 0) return false;
            return KnownEmulatorExePrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal));
        }

        /// <summary>
        /// The graphics API an emulator is normally used with, when that is more useful than what its exe imports
        /// (PCSX2 links Direct3D but is used with Vulkan; RetroArch links OpenGL but is used with Direct3D 11).
        /// Unknown when there is no such preference. Add a line here for any other emulator that is detected wrongly.
        /// </summary>
        public static ReshadeApiVersion PreferredApiForEmulatorExe(string exePath)
        {
            var name = (Path.GetFileNameWithoutExtension(exePath ?? string.Empty) ?? string.Empty).ToLowerInvariant();
            if (VulkanEmulatorExePrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))) return ReshadeApiVersion.Vulkan;
            if (name.StartsWith("retroarch", StringComparison.Ordinal)) return ReshadeApiVersion.D3D11;
            // Emulators that only render with one API (or whose settings could not be read): their usual one.
            if (name.StartsWith("zsnes", StringComparison.Ordinal) || name.StartsWith("superzsnes", StringComparison.Ordinal))
                return ReshadeApiVersion.D3D11;
            if (name.StartsWith("azahar", StringComparison.Ordinal)) return ReshadeApiVersion.Vulkan;
            if (name.StartsWith("xenia", StringComparison.Ordinal)) return ReshadeApiVersion.D3D12;
            if (name.StartsWith("ppsspp", StringComparison.Ordinal) || name.StartsWith("duckstation", StringComparison.Ordinal) ||
                name.StartsWith("dolphin", StringComparison.Ordinal)) return ReshadeApiVersion.D3D11;
            if (OpenGlEmulatorExePrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))) return ReshadeApiVersion.OpenGL;
            return ReshadeApiVersion.Unknown;
        }

        /// <summary>
        /// Reads the renderer the user actually picked in the emulator's own settings file, so two games of the same emulator
        /// can never get different answers. Unknown when the emulator is not supported, the file is missing or the renderer
        /// is not one ReShade can hook. <paramref name="reason"/> says where the answer came from.
        /// </summary>
        public static ReshadeApiVersion ReadConfiguredApi(string exePath, out string reason)
        {
            reason = null;
            try
            {
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return ReshadeApiVersion.Unknown;
                var dir = Path.GetDirectoryName(exePath);
                var name = (Path.GetFileNameWithoutExtension(exePath) ?? string.Empty).ToLowerInvariant();
                var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                bool portable = File.Exists(Path.Combine(dir, "portable.ini")) || File.Exists(Path.Combine(dir, "portable.txt"));

                string file = null, key = null, section = null;
                Func<string, ReshadeApiVersion> map = null;

                if (name.StartsWith("pcsx2", StringComparison.Ordinal))
                {
                    file = FirstExisting(Path.Combine(dir, "inis", "PCSX2.ini"), Path.Combine(docs, "PCSX2", "inis", "PCSX2.ini"), portable);
                    section = "EmuCore/GS"; key = "Renderer";
                    // GSRendererType: -1 Auto, 3 D3D11, 12 OpenGL, 13 Software, 14 Vulkan, 15 D3D12
                    map = v =>
                    {
                        switch ((v ?? "").Trim())
                        {
                            case "14": return ReshadeApiVersion.Vulkan;
                            case "15": return ReshadeApiVersion.D3D12;
                            case "3": return ReshadeApiVersion.D3D11;
                            case "12": return ReshadeApiVersion.OpenGL;
                            case "-1": return ReshadeApiVersion.D3D11; // "Automatic" resolves to Direct3D 11 on Windows
                            default: return ReshadeApiVersion.Unknown; // software / null renderer
                        }
                    };
                }
                else if (name.StartsWith("duckstation", StringComparison.Ordinal))
                {
                    file = FirstExisting(Path.Combine(dir, "settings.ini"), Path.Combine(docs, "DuckStation", "settings.ini"), portable);
                    section = "GPU"; key = "Renderer";
                    map = v =>
                    {
                        var t = (v ?? "").Trim().ToLowerInvariant();
                        if (t.Contains("vulkan")) return ReshadeApiVersion.Vulkan;
                        if (t.Contains("12")) return ReshadeApiVersion.D3D12;
                        if (t.Contains("11")) return ReshadeApiVersion.D3D11;
                        if (t.Contains("opengl")) return ReshadeApiVersion.OpenGL;
                        return ReshadeApiVersion.Unknown;
                    };
                }
                else if (name.StartsWith("dolphin", StringComparison.Ordinal))
                {
                    file = FirstExisting(Path.Combine(dir, "User", "Config", "Dolphin.ini"),
                        FirstExisting(Path.Combine(appData, "Dolphin Emulator", "Config", "Dolphin.ini"),
                                      Path.Combine(docs, "Dolphin Emulator", "Config", "Dolphin.ini"), false), portable);
                    section = "Core"; key = "GFXBackend";
                    map = v =>
                    {
                        switch ((v ?? "").Trim().ToLowerInvariant())
                        {
                            case "vulkan": return ReshadeApiVersion.Vulkan;
                            case "d3d12": return ReshadeApiVersion.D3D12;
                            case "d3d": return ReshadeApiVersion.D3D11;
                            case "ogl": return ReshadeApiVersion.OpenGL;
                            default: return ReshadeApiVersion.Unknown;
                        }
                    };
                }
                else if (name.StartsWith("retroarch", StringComparison.Ordinal))
                {
                    file = Path.Combine(dir, "retroarch.cfg");
                    key = "video_driver";
                    map = v =>
                    {
                        switch ((v ?? "").Trim().Trim('"').ToLowerInvariant())
                        {
                            case "vulkan": return ReshadeApiVersion.Vulkan;
                            case "d3d12": return ReshadeApiVersion.D3D12;
                            case "d3d11": return ReshadeApiVersion.D3D11;
                            case "gl": case "glcore": return ReshadeApiVersion.OpenGL;
                            case "d3d9_hlsl": case "d3d9_cg": return ReshadeApiVersion.D3D9;
                            default: return ReshadeApiVersion.Unknown;
                        }
                    };
                }
                else if (name.StartsWith("rpcs3", StringComparison.Ordinal))
                {
                    var yml = Path.Combine(dir, "config", "config.yml");
                    if (!File.Exists(yml)) return ReshadeApiVersion.Unknown;
                    var m = Regex.Match(File.ReadAllText(yml), @"^Video:\s*\r?\n(?:[ \t]+.*\r?\n)*?[ \t]+Renderer:\s*(.+?)\s*$", RegexOptions.Multiline);
                    if (!m.Success) return ReshadeApiVersion.Unknown;
                    var v = m.Groups[1].Value.Trim().ToLowerInvariant();
                    reason = "renderer set in RPCS3 config.yml";
                    if (v.Contains("vulkan")) return ReshadeApiVersion.Vulkan;
                    if (v.Contains("directx")) return ReshadeApiVersion.D3D12;
                    if (v.Contains("opengl")) return ReshadeApiVersion.OpenGL;
                    reason = null;
                    return ReshadeApiVersion.Unknown;
                }

                if (map == null)
                {
                    var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    return ReadOtherEmulator(name, dir, docs, appData, localApp, out reason);
                }

                if (file == null || !File.Exists(file)) return ReshadeApiVersion.Unknown;

                var value = ReshadeInjectionService.ReadIniValue(File.ReadAllText(file), section, key);
                if (string.IsNullOrWhiteSpace(value)) return ReshadeApiVersion.Unknown;
                var api = map(value);
                if (api != ReshadeApiVersion.Unknown)
                    reason = "renderer set in " + Path.GetFileName(file);
                return api;
            }
            catch
            {
                reason = null;
                return ReshadeApiVersion.Unknown;
            }
        }

        private static string ReadFirstExisting(out string usedFile, params string[] candidates)
        {
            usedFile = null;
            foreach (var c in candidates)
            {
                try
                {
                    if (!string.IsNullOrEmpty(c) && File.Exists(c))
                    {
                        usedFile = c;
                        return File.ReadAllText(c);
                    }
                }
                catch { }
            }
            return null;
        }

        private static string RxGroup(string text, string pattern)
        {
            if (text == null) return null;
            var m = Regex.Match(text, pattern, RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        /// <summary>Renderer readers for the emulators whose settings are not a plain ini key (xml, json, yaml, toml, qt-config, mame.ini).</summary>
        private static ReshadeApiVersion ReadOtherEmulator(string name, string dir, string docs, string appData, string localApp, out string reason)
        {
            reason = null;
            string used;
            string text;
            var api = ReshadeApiVersion.Unknown;

            if (name.StartsWith("ppsspp", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used,
                    Path.Combine(dir, "memstick", "PSP", "SYSTEM", "ppsspp.ini"),
                    Path.Combine(docs, "PPSSPP", "PSP", "SYSTEM", "ppsspp.ini"));
                // GPUBackend: 0 OpenGL, 1 Direct3D 9, 2 Direct3D 11, 3 Vulkan (the value can be followed by a "(NAME)" comment)
                switch (RxGroup(text, @"^\s*GraphicsBackend\s*=\s*(\d+)"))
                {
                    case "0": api = ReshadeApiVersion.OpenGL; break;
                    case "1": api = ReshadeApiVersion.D3D9; break;
                    case "2": api = ReshadeApiVersion.D3D11; break;
                    case "3": api = ReshadeApiVersion.Vulkan; break;
                }
            }
            else if (name.StartsWith("cemu", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used, Path.Combine(dir, "settings.xml"), Path.Combine(appData, "Cemu", "settings.xml"));
                switch (RxGroup(text, @"<Graphic>[\s\S]*?<api>\s*(\d+)\s*</api>"))
                {
                    case "0": api = ReshadeApiVersion.OpenGL; break;
                    case "1": api = ReshadeApiVersion.Vulkan; break;
                }
            }
            else if (name.StartsWith("ryujinx", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used, Path.Combine(dir, "portable", "Config.json"), Path.Combine(appData, "Ryujinx", "Config.json"));
                var v = (RxGroup(text, "\"graphics_backend\"\\s*:\\s*\"(\\w+)\"") ?? "").ToLowerInvariant();
                if (v == "vulkan") api = ReshadeApiVersion.Vulkan;
                else if (v == "opengl") api = ReshadeApiVersion.OpenGL;
            }
            else if (name.StartsWith("yuzu", StringComparison.Ordinal) || name.StartsWith("suyu", StringComparison.Ordinal) ||
                     name.StartsWith("sudachi", StringComparison.Ordinal))
            {
                var folder = name.StartsWith("suyu", StringComparison.Ordinal) ? "suyu" : name.StartsWith("sudachi", StringComparison.Ordinal) ? "sudachi" : "yuzu";
                text = ReadFirstExisting(out used,
                    Path.Combine(dir, "user", "config", "qt-config.ini"),
                    Path.Combine(appData, folder, "config", "qt-config.ini"));
                if (text != null)
                {
                    var isDefault = ReshadeInjectionService.ReadIniValue(text, "Renderer", "backend\\default");
                    var backend = ReshadeInjectionService.ReadIniValue(text, "Renderer", "backend");
                    if (string.Equals(isDefault, "true", StringComparison.OrdinalIgnoreCase)) api = ReshadeApiVersion.Vulkan; // yuzu's default
                    else if (backend == "1") api = ReshadeApiVersion.Vulkan;
                    else if (backend == "0") api = ReshadeApiVersion.OpenGL;
                }
            }
            else if (name.StartsWith("azahar", StringComparison.Ordinal) || name.StartsWith("lime3ds", StringComparison.Ordinal) ||
                     name.StartsWith("citra", StringComparison.Ordinal))
            {
                var folder = name.StartsWith("azahar", StringComparison.Ordinal) ? "Azahar" : name.StartsWith("lime3ds", StringComparison.Ordinal) ? "Lime3DS" : "Citra";
                text = ReadFirstExisting(out used,
                    Path.Combine(dir, "user", "config", "qt-config.ini"),
                    Path.Combine(appData, folder, "config", "qt-config.ini"));
                if (text != null)
                {
                    var isDefault = ReshadeInjectionService.ReadIniValue(text, "Renderer", "graphics_api\\default");
                    var g = ReshadeInjectionService.ReadIniValue(text, "Renderer", "graphics_api");
                    // 1 OpenGL, 2 Vulkan (0 = software). When it is left on default the usual-API table below answers.
                    if (!string.Equals(isDefault, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        if (g == "1") api = ReshadeApiVersion.OpenGL;
                        else if (g == "2") api = ReshadeApiVersion.Vulkan;
                    }
                }
            }
            else if (name.StartsWith("xenia", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used, Path.Combine(dir, "xenia.config.toml"), Path.Combine(docs, "Xenia", "xenia.config.toml"));
                var v = (RxGroup(text, "^\\s*gpu\\s*=\\s*\\\"(\\w+)\\\"") ?? "").ToLowerInvariant();
                if (v == "vulkan") api = ReshadeApiVersion.Vulkan;
                else if (v == "d3d12" || v == "any") api = ReshadeApiVersion.D3D12; // "any" picks Direct3D 12 on Windows
            }
            else if (name.StartsWith("vita3k", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used, Path.Combine(dir, "config.yml"), Path.Combine(appData, "Vita3K", "Vita3K", "config.yml"));
                var v = (RxGroup(text, @"^backend-renderer:\s*(\w+)") ?? "").ToLowerInvariant();
                if (v == "vulkan") api = ReshadeApiVersion.Vulkan;
                else if (v == "opengl") api = ReshadeApiVersion.OpenGL;
            }
            else if (name.StartsWith("flycast", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used, Path.Combine(dir, "emu.cfg"), Path.Combine(dir, "data", "emu.cfg"), Path.Combine(localApp, "flycast", "emu.cfg"));
                // pvr.rend: 0 / 3 OpenGL (+OIT), 4 / 5 Vulkan (+OIT). Other values fall through to the usual-API table.
                switch (RxGroup(text, @"^\s*pvr\.rend\s*=\s*(\d+)"))
                {
                    case "0": case "3": api = ReshadeApiVersion.OpenGL; break;
                    case "4": case "5": api = ReshadeApiVersion.Vulkan; break;
                }
            }
            else if (name.StartsWith("mame", StringComparison.Ordinal))
            {
                text = ReadFirstExisting(out used, Path.Combine(dir, "mame.ini"));
                var video = (RxGroup(text, @"^video\s+(\w+)") ?? "").ToLowerInvariant();
                if (video == "d3d") api = ReshadeApiVersion.D3D9;
                else if (video == "opengl") api = ReshadeApiVersion.OpenGL;
                else if (video == "bgfx")
                {
                    switch ((RxGroup(text, @"^bgfx_backend\s+(\w+)") ?? "").ToLowerInvariant())
                    {
                        case "d3d11": case "auto": api = ReshadeApiVersion.D3D11; break;
                        case "d3d12": api = ReshadeApiVersion.D3D12; break;
                        case "vulkan": api = ReshadeApiVersion.Vulkan; break;
                        case "opengl": api = ReshadeApiVersion.OpenGL; break;
                    }
                }
            }
            else
            {
                return ReshadeApiVersion.Unknown; // no settings reader: the usual-API table / exe analysis decides
            }

            if (api != ReshadeApiVersion.Unknown && used != null)
                reason = "renderer set in " + Path.GetFileName(used);
            return api;
        }

        private static string FirstExisting(string a, string b, bool preferFirst)
        {
            if (preferFirst && File.Exists(a)) return a;
            if (File.Exists(b)) return b;
            return File.Exists(a) ? a : (preferFirst ? a : b);
        }

        /// <summary>
        /// True when what a config says was injected is really on disk: the folder, and the proxy DLL
        /// (or ReShade64.dll with OptiScaler) / the ReShade.ini the Vulkan layer needs.
        /// </summary>
        public static bool IsInjectionPresent(ReshadeGameConfig cfg)
        {
            if (cfg == null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.InjectedDirectory)) return false;
            try
            {
                var dir = cfg.InjectedDirectory;
                if (!Directory.Exists(dir)) return false;
                if (cfg.VulkanLayerInstalled) return File.Exists(Path.Combine(dir, "ReShade.ini"));
                var name = cfg.HostedByOptiScaler ? OptiScalerHost.HostedDllName : cfg.ProxyDllName;
                return !string.IsNullOrEmpty(name) && File.Exists(Path.Combine(dir, name));
            }
            catch
            {
                return false;
            }
        }

        // ---- Emulator fallbacks ----------------------------------------------------------------

        private static bool IsRetroArch(Emulator emulator)
        {
            if (emulator == null) return false;
            return (emulator.Name ?? string.Empty).IndexOf("retroarch", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   string.Equals(emulator.BuiltInConfigId, "retroarch", StringComparison.OrdinalIgnoreCase);
        }

        private static Emulator FindFallbackEmulator(IPlayniteAPI api, Game game, GameAction action)
        {
            List<Emulator> all;
            try { all = api.Database.Emulators.ToList(); }
            catch { return null; }
            if (all.Count == 0) return null;

            // 1) The emulator that owns the profile the action points at.
            var profileId = Convert.ToString(action.EmulatorProfileId);
            if (!string.IsNullOrWhiteSpace(profileId) && profileId != Guid.Empty.ToString())
            {
                var byProfile = all.FirstOrDefault(e => e.AllProfiles != null && e.AllProfiles.Any(p =>
                    p != null && string.Equals(Convert.ToString(p.Id), profileId, StringComparison.OrdinalIgnoreCase)));
                if (byProfile != null) return byProfile;
            }

            // 2) The only emulator with a profile for one of the game's platforms.
            try
            {
                if (game.PlatformIds != null && game.PlatformIds.Count > 0)
                {
                    var byPlatform = all.Where(e => e.AllProfiles != null && e.AllProfiles.Any(p =>
                    {
                        var custom = p as CustomEmulatorProfile;
                        return custom != null && custom.Platforms != null && custom.Platforms.Any(id => game.PlatformIds.Contains(id));
                    })).ToList();
                    if (byPlatform.Count == 1) return byPlatform[0];
                }
            }
            catch { }

            // 3) A single RetroArch entry (also covers the Steam version).
            var retro = all.Where(IsRetroArch).ToList();
            return retro.Count == 1 ? retro[0] : null;
        }

        /// <summary>Finds steamapps\common\RetroArch in the Steam install and its extra library folders.</summary>
        private static string FindSteamRetroArchDir()
        {
            try
            {
                var roots = new List<string>();
                foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                {
                    foreach (var sub in new[] { @"Software\Valve\Steam", @"Software\WOW6432Node\Valve\Steam" })
                    {
                        using (var key = hive.OpenSubKey(sub))
                        {
                            var path = (key?.GetValue("SteamPath") ?? key?.GetValue("InstallPath")) as string;
                            if (!string.IsNullOrWhiteSpace(path)) roots.Add(path.Replace('/', '\\'));
                        }
                    }
                }

                foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                {
                    var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                    if (!File.Exists(vdf)) continue;
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        roots.Add(m.Groups[1].Value.Replace("\\\\", "\\"));
                }

                foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var dir = Path.Combine(root, "steamapps", "common", "RetroArch");
                    if (File.Exists(Path.Combine(dir, "retroarch.exe"))) return dir;
                }
            }
            catch { }
            return null;
        }

        // ---- Executable lookup ---------------------------------------------------------------

        private static string Expand(IPlayniteAPI api, Game game, string input, string emulatorDir)
        {
            if (string.IsNullOrWhiteSpace(input)) return input;
            try
            {
                return emulatorDir == null
                    ? api.ExpandGameVariables(game, input)
                    : api.ExpandGameVariables(game, input, emulatorDir);
            }
            catch
            {
                return input;
            }
        }

        private static string MakeAbsolute(string path, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            if (Path.IsPathRooted(path)) return path;
            var root = string.IsNullOrWhiteSpace(baseDir) ? AppDomain.CurrentDomain.BaseDirectory : baseDir;
            return Path.Combine(root, path);
        }

        private static List<string> EnumerateExecutables(string dir, SearchOption option)
        {
            try
            {
                return Directory.EnumerateFiles(dir, "*.exe", option).ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        /// <summary>
        /// Playnite's built-in emulator definitions name the startup executable as a regex matched against
        /// the path relative to the install folder (e.g. "^Dolphin\.exe$"). Apply the same rule.
        /// </summary>
        private static string FindBuiltInExecutable(IPlayniteAPI api, Emulator emulator, BuiltInEmulatorProfile profile, string installDir)
        {
            EmulatorDefinition definition = null;
            try { definition = api.Emulation != null ? api.Emulation.GetEmulator(emulator.BuiltInConfigId) : null; }
            catch { }

            if (definition == null || definition.Profiles == null) return null;

            var defProfile = definition.Profiles.FirstOrDefault(p =>
                p != null && string.Equals(p.Name, profile.BuiltInProfileName, StringComparison.OrdinalIgnoreCase));
            if (defProfile == null || string.IsNullOrWhiteSpace(defProfile.StartupExecutable)) return null;

            Regex rx;
            try { rx = new Regex(defProfile.StartupExecutable, RegexOptions.IgnoreCase); }
            catch { return null; }

            var root = installDir.TrimEnd('\\', '/');
            return EnumerateExecutables(installDir, SearchOption.AllDirectories)
                .Select(f => new
                {
                    File = f,
                    Rel = f.Length > root.Length ? f.Substring(root.Length).TrimStart('\\', '/') : f
                })
                .Where(x => rx.IsMatch(x.Rel))
                .OrderBy(x => x.Rel.Count(c => c == '\\'))
                .ThenBy(x => x.Rel.Length)
                .Select(x => x.File)
                .FirstOrDefault();
        }

        /// <summary>Last resort: the .exe in the emulator folder whose name best matches the emulator's name.</summary>
        private static string GuessExecutable(string installDir, string emulatorName)
        {
            var tokens = new List<string>();
            if (!string.IsNullOrWhiteSpace(emulatorName))
            {
                foreach (var part in Regex.Split(emulatorName.ToLowerInvariant(), @"[^a-z0-9]+"))
                    if (part.Length >= 3) tokens.Add(part);
            }

            var files = EnumerateExecutables(installDir, SearchOption.TopDirectoryOnly);
            if (files.Count == 0) files = EnumerateExecutables(installDir, SearchOption.AllDirectories);
            if (files.Count == 0) return null;

            var candidates = files.Where(f => !GameSettingsViewModel.IsNonGameExecutable(f)).ToList();
            if (candidates.Count == 0) candidates = files;

            return candidates
                .Select(f => new { File = f, Score = ScoreEmulatorExe(f, tokens), Size = SafeLength(f) })
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Size)
                .Select(x => x.File)
                .FirstOrDefault();
        }

        private static int ScoreEmulatorExe(string path, List<string> tokens)
        {
            var name = (Path.GetFileNameWithoutExtension(path) ?? string.Empty).ToLowerInvariant();
            var score = 10;
            foreach (var t in tokens)
                if (name.Contains(t)) score += 40;
            if (name.Contains("cli") || name.Contains("console") || name.Contains("nogui") || name.Contains("batch"))
                score -= 20;
            return score;
        }

        private static long SafeLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        // ---- ReShade.ini preset handling ------------------------------------------------------

        public static string ReadPresetPath(string dir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) return null;
                var ini = Path.Combine(dir, "ReShade.ini");
                if (!File.Exists(ini)) return null;
                return ReshadeInjectionService.ReadIniValue(File.ReadAllText(ini), "GENERAL", "PresetPath");
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Points the ReShade.ini in <paramref name="dir"/> at <paramref name="presetPath"/> (an absolute path).</summary>
        public static bool SetPresetPath(string dir, string presetPath, out string error)
        {
            error = null;
            try
            {
                var ini = Path.Combine(dir, "ReShade.ini");
                var text = File.Exists(ini) ? File.ReadAllText(ini) : "[GENERAL]\r\n";
                var updated = ReshadeInjectionService.SetIniValue(text, "GENERAL", "PresetPath", presetPath);
                if (!string.Equals(text.Replace("\r\n", "\n"), updated.Replace("\r\n", "\n"), StringComparison.Ordinal))
                    File.WriteAllText(ini, updated);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // ---- Path helpers ---------------------------------------------------------------------

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var trimmed = path.Trim().Trim('"');
            try { return Path.GetFullPath(trimmed).TrimEnd('\\', '/'); }
            catch { return trimmed.TrimEnd('\\', '/'); }
        }

        public static bool PathsEqual(string a, string b)
        {
            var na = NormalizePath(a);
            var nb = NormalizePath(b);
            if (na == null || nb == null) return false;
            return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
        }
    }
}
