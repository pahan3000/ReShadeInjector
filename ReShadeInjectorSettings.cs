using System;
using System.Collections.Generic;
using System.IO;
using System.Collections.ObjectModel;
using System.Linq;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class ReShadeInjectorSettings : ObservableObject
    {
        private string reshadeFolderPath;
        /// <summary>Folder containing the standard ReShade32.dll / ReShade64.dll build.</summary>
        public string ReshadeFolderPath
        {
            get => reshadeFolderPath;
            set => SetValue(ref reshadeFolderPath, value);
        }

        private string reshadeAddonFolderPath;
        /// <summary>Folder containing the add-on enabled ReShade32.dll / ReShade64.dll build.</summary>
        public string ReshadeAddonFolderPath
        {
            get => reshadeAddonFolderPath;
            set => SetValue(ref reshadeAddonFolderPath, value);
        }

        private string addonsFolderPath;
        /// <summary>Folder to scan for .addon32 / .addon64 / .addon files.</summary>
        public string AddonsFolderPath
        {
            get => addonsFolderPath;
            set => SetValue(ref addonsFolderPath, value);
        }

        private string shadersFolderPath;
        /// <summary>Global reshade-shaders/Shaders (or equivalent) folder.</summary>
        public string ShadersFolderPath
        {
            get => shadersFolderPath;
            set => SetValue(ref shadersFolderPath, value);
        }

        private string texturesFolderPath;
        /// <summary>Global reshade-shaders/Textures (or equivalent) folder.</summary>
        public string TexturesFolderPath
        {
            get => texturesFolderPath;
            set => SetValue(ref texturesFolderPath, value);
        }

        private bool useAddonBuild = true;
        /// <summary>
        /// Global default build: true = add-on build, false = standard.
        /// Per-game settings can override this. Auto-updates follow this preference.
        /// </summary>
        public bool UseAddonBuild
        {
            get => useAddonBuild;
            set => SetValue(ref useAddonBuild, value);
        }

        /// <summary>Human-readable label for the global default build choice.</summary>
        public string PreferredBuildLabel => UseAddonBuild ? "ReShade Addon" : "ReShade";

        private string globalPreset;
        /// <summary>
        /// Name of the imported preset (Presets tab) every game uses unless a platform rule or the game's own settings say otherwise.
        /// Null / empty = no global preset.
        /// </summary>
        public string GlobalPreset { get => globalPreset; set => SetValue(ref globalPreset, value); }

        private ObservableCollection<PlatformPresetRule> platformPresets = new ObservableCollection<PlatformPresetRule>();
        /// <summary>"Games on these platforms use this preset" rules. Beat the global preset; the game's own choice beats both.</summary>
        public ObservableCollection<PlatformPresetRule> PlatformPresets
        {
            get => platformPresets;
            set => SetValue(ref platformPresets, value ?? new ObservableCollection<PlatformPresetRule>());
        }

        private ObservableCollection<string> globalAddons = new ObservableCollection<string>();
        /// <summary>
        /// File names of the add-ons (Add-ons tab) that every game gets next to its ReShade, in addition to the ones ticked in the game's own panel.
        /// A game can opt out in its panel.
        /// </summary>
        public ObservableCollection<string> GlobalAddons
        {
            get => globalAddons;
            set => SetValue(ref globalAddons, value ?? new ObservableCollection<string>());
        }

        private bool autoInjectOnInstall;
        public bool AutoInjectOnInstall { get => autoInjectOnInstall; set => SetValue(ref autoInjectOnInstall, value); }

        private bool autoRenoDx;
        /// <summary>Off by default: RenoDX is for HDR displays. Install the matching RenoDX HDR mod (and the ReShade add-on build it needs) whenever ReShade is added to a game.</summary>
        public bool AutoRenoDx { get => autoRenoDx; set => SetValue(ref autoRenoDx, value); }

        private bool renoDxKeepUpdated = true;
        /// <summary>Check for a newer RenoDX build each time a game with RenoDX starts.</summary>
        public bool RenoDxKeepUpdated { get => renoDxKeepUpdated; set => SetValue(ref renoDxKeepUpdated, value); }

        private bool renoDxIncludeInProgress;
        /// <summary>Also install mods the RenoDX list marks as in progress.</summary>
        public bool RenoDxIncludeInProgress { get => renoDxIncludeInProgress; set => SetValue(ref renoDxIncludeInProgress, value); }

        private string dlss5RuntimeFolderPath;
        /// <summary>Folder with the NVIDIA runtime files (nvngx_dlssnr.dll, nvngx_dlss.dll, optionally nvngx_dlssg.dll). Empty = the default folder inside the plugin data.</summary>
        public string Dlss5RuntimeFolderPath { get => dlss5RuntimeFolderPath; set => SetValue(ref dlss5RuntimeFolderPath, value); }

        private string playniteMenuHotkey = "None";
        /// <summary>Global hotkey that opens the per-game ReShade panel for the selected library game.</summary>
        public string PlayniteMenuHotkey { get => playniteMenuHotkey; set => SetValue(ref playniteMenuHotkey, value); }

        private string globalSettingsHotkey = "None";
        /// <summary>Global hotkey that opens this plugin's global settings window.</summary>
        public string GlobalSettingsHotkey { get => globalSettingsHotkey; set => SetValue(ref globalSettingsHotkey, value); }

        private bool installUpdatesOnLaunch;
        /// <summary>Update already-installed components at Playnite startup.</summary>
        public bool InstallUpdatesOnLaunch { get => installUpdatesOnLaunch; set => SetValue(ref installUpdatesOnLaunch, value); }

        private bool silentUpdates;
        /// <summary>
        /// Install an update as soon as a scheduled check (see <see cref="UpdateCheck"/>) finds one, without a notification.
        /// Adds no checks of its own.
        /// </summary>
        public bool SilentUpdates { get => silentUpdates; set => SetValue(ref silentUpdates, value); }

        private bool autoUpdateInjectedGames = true;
        /// <summary>When the ReShade build is updated, replace the DLL in every game ReShade was injected into.</summary>
        public bool AutoUpdateInjectedGames
        {
            get => autoUpdateInjectedGames;
            set => SetValue(ref autoUpdateInjectedGames, value);
        }

        /// <summary>How often to check reshade.me for a newer ReShade build.</summary>
        public enum UpdateCheckFrequency
        {
            Never,
            OnLaunch,
            Weekly,
            Monthly
        }

        private UpdateCheckFrequency updateCheckFrequency = UpdateCheckFrequency.Never;
        /// <summary>When to check for a newer ReShade (and install it if one is found).</summary>
        public UpdateCheckFrequency UpdateCheck
        {
            get => updateCheckFrequency;
            set => SetValue(ref updateCheckFrequency, value);
        }

        /// <summary>
        /// Legacy bool kept so older settings files still deserialize. Mapped onto <see cref="UpdateCheck"/>.
        /// </summary>
        public bool AutoUpdateOnLaunch
        {
            get => UpdateCheck == UpdateCheckFrequency.OnLaunch;
            set
            {
                if (value && UpdateCheck == UpdateCheckFrequency.Never)
                    UpdateCheck = UpdateCheckFrequency.OnLaunch;
                else if (!value && UpdateCheck == UpdateCheckFrequency.OnLaunch)
                    UpdateCheck = UpdateCheckFrequency.Never;
            }
        }

        private DateTime? lastUpdateCheckUtc;
        /// <summary>UTC timestamp of the last successful (or attempted) update check.</summary>
        public DateTime? LastUpdateCheckUtc
        {
            get => lastUpdateCheckUtc;
            set => SetValue(ref lastUpdateCheckUtc, value);
        }

        private bool notifyOnInject = true;
        /// <summary>Show a Playnite notification when ReShade was injected and checked to be in place.</summary>
        public bool NotifyOnInject
        {
            get => notifyOnInject;
            set => SetValue(ref notifyOnInject, value);
        }

        private bool notifyOnUpdateAvailable = true;
        /// <summary>Show a Playnite notification when a newer ReShade build is available (or was just installed).</summary>
        public bool NotifyOnUpdateAvailable
        {
            get => notifyOnUpdateAvailable;
            set => SetValue(ref notifyOnUpdateAvailable, value);
        }

        private bool showTopPanelIcon = true;
        /// <summary>Show the ReShade top-bar icon in Playnite.</summary>
        public bool ShowTopPanelIcon
        {
            get => showTopPanelIcon;
            set => SetValue(ref showTopPanelIcon, value);
        }

        private string topPanelIcon = "Modern";
        /// <summary>Icon used by the ReShade top-bar button.</summary>
        public string TopPanelIcon
        {
            get => topPanelIcon;
            set => SetValue(ref topPanelIcon,
                string.Equals(value, "Legacy", StringComparison.OrdinalIgnoreCase) ? "Legacy" : "Modern");
        }

        private string themePreset = "Follow Playnite";
        /// <summary>Appearance preset for the extension's settings and panels.</summary>
        public string ThemePreset
        {
            get => themePreset;
            set => SetValue(ref themePreset,
                string.Equals(value, "Steam Dark", StringComparison.OrdinalIgnoreCase) ? "Steam Dark" :
                string.Equals(value, "Windows 11", StringComparison.OrdinalIgnoreCase) ? "Windows 11" :
                string.Equals(value, "Steam", StringComparison.OrdinalIgnoreCase) ? "Steam" : "Follow Playnite");
        }

        private bool glassEffect;
        /// <summary>Use the translucent glass treatment in the extension's settings and panels.</summary>
        public bool GlassEffect
        {
            get => glassEffect;
            set => SetValue(ref glassEffect, value);
        }

        private string hotkeyOverlay = ReshadeHotkeys.Auto;
        /// <summary>Global ReShade menu key ("auto" keeps ReShade's default, otherwise a virtual-key code).</summary>
        public string HotkeyOverlay
        {
            get => hotkeyOverlay;
            set => SetValue(ref hotkeyOverlay, value);
        }

        private string hotkeyEffects = ReshadeHotkeys.Auto;
        public string HotkeyEffects
        {
            get => hotkeyEffects;
            set => SetValue(ref hotkeyEffects, value);
        }

        private string hotkeyScreenshot = ReshadeHotkeys.Auto;
        public string HotkeyScreenshot
        {
            get => hotkeyScreenshot;
            set => SetValue(ref hotkeyScreenshot, value);
        }

        /// <summary>The global hotkeys as a set, ready for the ini writer.</summary>
        public ReshadeHotkeySet GlobalHotkeys()
        {
            return new ReshadeHotkeySet
            {
                Overlay = ReshadeHotkeys.Normalize(HotkeyOverlay),
                Effects = ReshadeHotkeys.Normalize(HotkeyEffects),
                Screenshot = ReshadeHotkeys.Normalize(HotkeyScreenshot)
            };
        }

        /// <summary>
        /// Shader folder to use. Only folders that actually contain .fx effects count as installed;
        /// this prevents an empty/stale folder from producing a valid-looking INI with no shaders.
        /// Existing absolute paths in the user's ReShade.ini are honored when they still exist, followed
        /// by the conventional per-user Special K folder and the extension-managed standard pack.
        /// </summary>
        public string EffectiveShadersFolder()
        {
            var selected = ResolvePopulatedShaderFolder(ShadersFolderPath);
            if (selected != null) return selected;

            var fromIni = ResolveExistingAbsoluteSearchPath("EffectSearchPaths", "Shaders", HasShaderEffects);
            if (fromIni != null) return fromIni;

            var specialK = FindSpecialKFolder("Shaders", HasShaderEffects);
            if (specialK != null) return specialK;

            var fallback = ReshadeInstaller.DefaultShadersFolder(ReshadeFolderPath);
            return ResolvePopulatedShaderFolder(fallback);
        }

        public string EffectiveTexturesFolder()
        {
            var selected = ResolveExistingTextureFolder(TexturesFolderPath);
            if (selected != null) return selected;

            var fromIni = ResolveExistingAbsoluteSearchPath("TextureSearchPaths", "Textures", HasAnyFiles);
            if (fromIni != null) return fromIni;

            var specialK = FindSpecialKFolder("Textures", HasAnyFiles);
            if (specialK != null) return specialK;

            var fallback = ReshadeInstaller.DefaultTexturesFolder(ReshadeFolderPath);
            return ResolveExistingTextureFolder(fallback);
        }

        private string ResolveExistingAbsoluteSearchPath(string key, string expectedLeaf, Func<string, bool> isUsable)
        {
            if (string.IsNullOrWhiteSpace(ReshadeFolderPath) || isUsable == null) return null;

            var iniPath = Path.Combine(ReshadeFolderPath, "ReShade.ini");
            if (!File.Exists(iniPath)) return null;

            string configured;
            try
            {
                configured = ReshadeInjectionService.ReadIniValue(File.ReadAllText(iniPath), "GENERAL", key);
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(configured)) return null;
            foreach (var entry in configured.Split(','))
            {
                var candidate = entry.Trim().Trim('"');
                if (candidate.EndsWith("\\**", StringComparison.Ordinal) ||
                    candidate.EndsWith("/**", StringComparison.Ordinal))
                {
                    candidate = candidate.Substring(0, candidate.Length - 3);
                }

                if (!Path.IsPathRooted(candidate)) continue;
                var folder = NormalizeShaderFolder(candidate, expectedLeaf);
                if (isUsable(folder)) return folder;
            }
            return null;
        }

        private static string FindSpecialKFolder(string expectedLeaf, Func<string, bool> isUsable)
        {
            var candidates = new List<string>();
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
            {
                candidates.Add(Path.Combine(local, "Programs", "Special K", "Global", "ReShade", expectedLeaf));
                candidates.Add(Path.Combine(local, "Special K", "Global", "ReShade", expectedLeaf));
            }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
                candidates.Add(Path.Combine(programFiles, "Special K", "Global", "ReShade", expectedLeaf));

            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!string.IsNullOrWhiteSpace(programFilesX86))
                candidates.Add(Path.Combine(programFilesX86, "Special K", "Global", "ReShade", expectedLeaf));

            return candidates.FirstOrDefault(path => Directory.Exists(path) && isUsable(path));
        }

        private string ResolvePopulatedShaderFolder(string path)
        {
            var folder = NormalizeShaderFolder(path, "Shaders");
            return HasShaderEffects(folder) ? folder : null;
        }

        private string ResolveExistingTextureFolder(string path)
        {
            var folder = NormalizeShaderFolder(path, "Textures");
            return Directory.Exists(folder) ? folder : null;
        }

        private static bool HasShaderEffects(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
            try
            {
                return Directory.EnumerateFiles(folder, "*.fx", SearchOption.AllDirectories).Take(1).Any();
            }
            catch
            {
                return false;
            }
        }

        private static bool HasAnyFiles(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
            try
            {
                return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Take(1).Any();
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeShaderFolder(string path, string expectedLeaf)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
            var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(Path.GetFileName(trimmed), expectedLeaf, System.StringComparison.OrdinalIgnoreCase)) return trimmed;
            var child = Path.Combine(trimmed, expectedLeaf);
            return Directory.Exists(child) ? child : trimmed;
        }

        public ReShadeInjectorSettings Clone()
        {
            var copy = new ReShadeInjectorSettings();
            copy.CopyFrom(this);
            return copy;
        }

        public void CopyFrom(ReShadeInjectorSettings other)
        {
            if (other == null) return;
            ReshadeFolderPath = other.ReshadeFolderPath;
            ReshadeAddonFolderPath = other.ReshadeAddonFolderPath;
            AddonsFolderPath = other.AddonsFolderPath;
            ShadersFolderPath = other.ShadersFolderPath;
            TexturesFolderPath = other.TexturesFolderPath;
            UseAddonBuild = other.UseAddonBuild;
            GlobalPreset = other.GlobalPreset;
            PlatformPresets = new ObservableCollection<PlatformPresetRule>(
                (other.PlatformPresets ?? new ObservableCollection<PlatformPresetRule>()).Where(r => r != null).Select(r => r.Clone()));
            GlobalAddons = new ObservableCollection<string>(other.GlobalAddons ?? new ObservableCollection<string>());
            AutoInjectOnInstall = other.AutoInjectOnInstall;
            AutoRenoDx = other.AutoRenoDx;
            RenoDxKeepUpdated = other.RenoDxKeepUpdated;
            RenoDxIncludeInProgress = other.RenoDxIncludeInProgress;
            Dlss5RuntimeFolderPath = other.Dlss5RuntimeFolderPath;
            PlayniteMenuHotkey = other.PlayniteMenuHotkey;
            GlobalSettingsHotkey = other.GlobalSettingsHotkey;
            AutoUpdateInjectedGames = other.AutoUpdateInjectedGames;
            InstallUpdatesOnLaunch = other.InstallUpdatesOnLaunch;
            SilentUpdates = other.SilentUpdates;
            UpdateCheck = other.UpdateCheck;
            LastUpdateCheckUtc = other.LastUpdateCheckUtc;
            NotifyOnInject = other.NotifyOnInject;
            NotifyOnUpdateAvailable = other.NotifyOnUpdateAvailable;
            ShowTopPanelIcon = other.ShowTopPanelIcon;
            TopPanelIcon = other.TopPanelIcon;
            ThemePreset = other.ThemePreset;
            GlassEffect = other.GlassEffect;
            HotkeyOverlay = other.HotkeyOverlay;
            HotkeyEffects = other.HotkeyEffects;
            HotkeyScreenshot = other.HotkeyScreenshot;
        }
    }
}
