using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Playnite.SDK;
using Playnite.SDK.Models;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class ReshadeVersionPreset
    {
        public string Label { get; set; }
        public ReshadeApiVersion Api { get; set; }
        public GameArchitecture Architecture { get; set; }
        public override string ToString() => Label;
    }

    /// <summary>Selectable add-on row in the per-game inject panel.</summary>
    public class AddonSelectionItem : ObservableObject
    {
        public ReshadeAddonInfo Info { get; set; }

        private bool isSelected;
        public bool IsSelected
        {
            get => isSelected;
            set
            {
                if (SetValue(ref isSelected, value)) Changed?.Invoke(this);
            }
        }

        /// <summary>Raised when the user ticks or unticks the row (not while the list is being filled).</summary>
        public Action<AddonSelectionItem> Changed { get; set; }

        public string DisplayName => Info?.DisplayName ?? "";
        public string ArchHint
        {
            get
            {
                if (Info == null) return "";
                if (Info.ArchitectureBits == 32) return "32-bit";
                if (Info.ArchitectureBits == 64) return "64-bit";
                return "any";
            }
        }
    }

    public partial class GameSettingsViewModel : ObservableObject
    {
        private readonly ReShadeInjectorPlugin plugin;
        private readonly ReshadeInjectionService injection = new ReshadeInjectionService();

        public IPlayniteAPI PlayniteApi => plugin.PlayniteApi;
        public Game SelectedGame { get; }

        private ReshadeGameConfig reshadeConfig;
        public ReshadeGameConfig ReshadeConfig
        {
            get => reshadeConfig;
            set
            {
                if (SetValue(ref reshadeConfig, value))
                {
                    OnPropertyChanged(nameof(SelectedPreset));
                    OnPropertyChanged(nameof(SelectedBuildPreference));
                    OnPropertyChanged(nameof(BuildPreferenceNote));
                    OnPropertyChanged(nameof(BuildStatusText));
                    OnPropertyChanged(nameof(UseGlobalAddons));
                    RefreshEmulatorState();
                }
            }
        }

        private bool busy;
        public bool Busy { get => busy; set => SetValue(ref busy, value); }

        private string statusText;
        public string StatusText { get => statusText; set => SetValue(ref statusText, value); }

        private string detectedApiText = "Not detected yet.";
        public string DetectedApiText { get => detectedApiText; set => SetValue(ref detectedApiText, value); }

        private string detectedArchitectureText = "Not detected yet.";
        public string DetectedArchitectureText { get => detectedArchitectureText; set => SetValue(ref detectedArchitectureText, value); }

        private ReshadeApiVersion detectedApiValue = ReshadeApiVersion.Unknown;

        private GameArchitecture lastDetectedArch = GameArchitecture.Unknown;
        public GameArchitecture LastDetectedArch
        {
            get => lastDetectedArch;
            private set
            {
                if (SetValue(ref lastDetectedArch, value))
                {
                    OnPropertyChanged(nameof(HostViaOptiScaler));
                    OnPropertyChanged(nameof(ProxyNameEditable));
                    OnPropertyChanged(nameof(OptiScalerNote));
                }
            }
        }

        private string proxyDllName = "dxgi.dll";
        public string ProxyDllName
        {
            get => proxyDllName;
            set => SetValue(ref proxyDllName, value);
        }

        // ---- OptiScaler cooperation ----------------------------------------------------------
        // OptiScaler is a proxy DLL itself, so when it is in the game ReShade is loaded through it
        // (ReShade64.dll + LoadReshade=true) rather than installed under a proxy name of its own.
        private OptiScalerInfo optiScalerInfo = new OptiScalerInfo();

        private bool optiScalerDetected;
        public bool OptiScalerDetected
        {
            get => optiScalerDetected;
            private set
            {
                if (SetValue(ref optiScalerDetected, value))
                {
                    OnPropertyChanged(nameof(OptiScalerPanelVisibility));
                    OnPropertyChanged(nameof(ProxyNameEditable));
                    OnPropertyChanged(nameof(OptiScalerNote));
                }
            }
        }

        // OptiScaler is always the host for compatible 64-bit games when detected.
        public bool HostViaOptiScaler => LastDetectedArch == GameArchitecture.X64;

        public System.Windows.Visibility OptiScalerPanelVisibility =>
            OptiScalerDetected ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        /// <summary>The proxy name is meaningless while ReShade goes through OptiScaler.</summary>
        public bool ProxyNameEditable => !(OptiScalerDetected && HostViaOptiScaler);

        public string OptiScalerNote
        {
            get
            {
                if (!OptiScalerDetected) return null;
                var name = string.IsNullOrEmpty(optiScalerInfo.ProxyName) ? "a proxy DLL" : optiScalerInfo.ProxyName;
                return HostViaOptiScaler
                    ? $"OptiScaler is installed in this game (as {name}). ReShade is loaded through it: ReShade64.dll next to the exe and LoadReshade=true in OptiScaler.ini, so the two never fight over {name}."
                    : "OptiScaler is installed, but only supports 64-bit ReShade. This game will use a normal ReShade proxy.";
            }
        }

        // ---- Hotkeys (per game; "global" = use the settings page) --------------------------------
        private string hotkeyOverlay = ReshadeHotkeys.Global;
        public string HotkeyOverlay { get => hotkeyOverlay; set => SetValue(ref hotkeyOverlay, value); }

        private string hotkeyEffects = ReshadeHotkeys.Global;
        public string HotkeyEffects { get => hotkeyEffects; set => SetValue(ref hotkeyEffects, value); }

        private string hotkeyScreenshot = ReshadeHotkeys.Global;
        public string HotkeyScreenshot { get => hotkeyScreenshot; set => SetValue(ref hotkeyScreenshot, value); }

        public List<string> HotkeyChoices { get; } = ReshadeHotkeys.PerGameChoices;

        private bool hotkeysLoaded;

        public ICommand ApplyHotkeysCommand => new RelayCommand(ApplyHotkeys);

        /// <summary>Per-game choice if set, otherwise the global one, as the ini writer wants it.</summary>
        private ReshadeHotkeySet ResolveHotkeys(ReShadeInjectorSettings s)
        {
            return new ReshadeHotkeySet
            {
                Overlay = ReshadeHotkeys.Resolve(HotkeyOverlay, s.HotkeyOverlay),
                Effects = ReshadeHotkeys.Resolve(HotkeyEffects, s.HotkeyEffects),
                Screenshot = ReshadeHotkeys.Resolve(HotkeyScreenshot, s.HotkeyScreenshot)
            };
        }

        private void ApplyHotkeys()
        {
            if (SelectedGame == null) return;
            try
            {
                var cfg = ReshadeConfig ?? plugin.ConfigStore.Load(SelectedGame.Id) ?? new ReshadeGameConfig();
                cfg.HotkeyOverlay = HotkeyOverlay;
                cfg.HotkeyEffects = HotkeyEffects;
                cfg.HotkeyScreenshot = HotkeyScreenshot;
                ReshadeConfig = cfg;
                plugin.ConfigStore.Save(SelectedGame.Id, cfg);

                if (cfg.Enabled && !string.IsNullOrEmpty(cfg.InjectedDirectory) &&
                    injection.ApplyHotkeysToGame(cfg.InjectedDirectory, ResolveHotkeys(plugin.Settings.Settings)))
                    StatusText = "ReShade hotkeys saved and written to this game's ReShade.ini. Restart the game to use them.";
                else
                    StatusText = "ReShade hotkeys saved. They are written into ReShade.ini when ReShade is injected.";
            }
            catch (Exception ex)
            {
                StatusText = $"Could not apply the hotkeys: {ex.Message}";
            }
        }

        /// <summary>Checks that what an inject was supposed to write is really there. Null when everything is in place.</summary>
        private static string VerifyInjection(ReshadeGameConfig cfg, string dir)
        {
            if (cfg == null || string.IsNullOrEmpty(dir)) return "no injection record.";
            if (!File.Exists(Path.Combine(dir, "ReShade.ini"))) return "ReShade.ini is missing from the game folder.";
            if (cfg.VulkanLayerInstalled) return null;

            var name = cfg.HostedByOptiScaler ? OptiScalerHost.HostedDllName : cfg.ProxyDllName;
            var dll = Path.Combine(dir, name ?? string.Empty);
            if (string.IsNullOrEmpty(name) || !File.Exists(dll)) return (name ?? "the ReShade DLL") + " is missing from the game folder.";
            if (!OptiScalerHost.IsReShadeBinary(dll)) return name + " is not a ReShade build.";
            if (cfg.HostedByOptiScaler &&
                !string.Equals(OptiScalerHost.ReadLoadReshade(Path.Combine(dir, OptiScalerHost.IniFileName)), "true", StringComparison.OrdinalIgnoreCase))
                return "LoadReshade is not true in OptiScaler.ini.";
            return null;
        }

        private void ReportInjection(ReshadeGameConfig cfg, string dir)
        {
            var gameName = SelectedGame?.Name ?? "the game";
            var problem = VerifyInjection(cfg, dir);
            if (problem != null)
            {
                StatusText = "ReShade was written, but the check failed: " + problem;
                plugin.NotifyError("reshade-manager-inject-" + SelectedGame?.Id, $"ReShade for {gameName}: {problem}");
            }
            else if (plugin.Settings.Settings.NotifyOnInject)
            {
                var how = cfg.HostedByOptiScaler ? "through OptiScaler" : cfg.VulkanLayerInstalled ? "as a Vulkan layer" : "as " + cfg.ProxyDllName;
                plugin.NotifyInfo("reshade-manager-inject-" + SelectedGame?.Id, $"ReShade is injected into {gameName} ({how}).");
            }
        }

        public string ReshadeFolderPath => plugin.ResolveReshadeFolderForGame(ReshadeConfig);

        /// <summary>Instance list so XAML {Binding} works (static fields are not resolved by Binding).</summary>
        public List<string> BuildPreferenceChoices { get; } = new List<string>
        {
            "Use global default",
            "ReShade",
            "ReShade Addon"
        };

        public string SelectedBuildPreference
        {
            get
            {
                var v = ReshadeConfig?.PreferredBuild;
                if (string.Equals(v, "standard", StringComparison.OrdinalIgnoreCase)) return "ReShade";
                if (string.Equals(v, "addon", StringComparison.OrdinalIgnoreCase)) return "ReShade Addon";
                return "Use global default";
            }
            set
            {
                if (value == null || value == SelectedBuildPreference) return;
                if (ReshadeConfig == null)
                    ReshadeConfig = new ReshadeGameConfig();
                if (string.Equals(value, "ReShade", StringComparison.OrdinalIgnoreCase))
                    ReshadeConfig.PreferredBuild = "standard";
                else if (string.Equals(value, "ReShade Addon", StringComparison.OrdinalIgnoreCase))
                    ReshadeConfig.PreferredBuild = "addon";
                else
                    ReshadeConfig.PreferredBuild = "default";
                if (SelectedGame != null)
                {
                    try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); }
                    catch { }
                }
                OnPropertyChanged(nameof(SelectedBuildPreference));
                OnPropertyChanged(nameof(ReshadeFolderPath));
                OnPropertyChanged(nameof(BuildPreferenceNote));
                OnPropertyChanged(nameof(BuildStatusText));
                ApplyBuildNow();
                RefreshAddonWarning();
            }
        }

        /// <summary>The note under the build dropdown.</summary>
        public string BuildStatusText => BuildPreferenceNote;

        /// <summary>Puts the DLL of the chosen build into the game right away (the game must not be running).</summary>
        private void ApplyBuildNow()
        {
            var cfg = ReshadeConfig;
            if (SelectedGame == null || cfg == null) return;
            if (!cfg.Enabled)
            {
                StatusText = "Build saved. It is used when ReShade is injected into this game.";
                return;
            }
            if (cfg.VulkanLayerInstalled)
            {
                StatusText = "Build saved. A ReShade Vulkan layer install has to be injected again (Remove, then Inject) to switch builds.";
                return;
            }

            var folder = ReshadeFolderPath;
            string error;
            if (!ReshadeLocalSource.TryValidate(folder, out error))
            {
                StatusText = "That build is not installed, so nothing was replaced. " + error;
                return;
            }

            try
            {
                var label = ReshadeLocalSource.GetDisplayLabel(folder) ?? "ReShade";
                var changed = injection.RefreshDll(cfg, folder);
                cfg.InstalledVersion = label;
                plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                StatusText = changed
                    ? "ReShade DLL replaced: this game now uses the " + label + " build."
                    : "This game already has the " + label + " build.";
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't replace the ReShade DLL (is the game running?): " + ex.Message;
            }
        }

        public string BuildPreferenceNote
        {
            get
            {
                var pref = ReshadeConfig?.PreferredBuild;
                bool wantAddon = plugin.Settings.Settings.UseAddonBuild;
                if (string.Equals(pref, "standard", StringComparison.OrdinalIgnoreCase)) wantAddon = false;
                else if (string.Equals(pref, "addon", StringComparison.OrdinalIgnoreCase)) wantAddon = true;

                var global = plugin.Settings.Settings.UseAddonBuild ? "ReShade Addon" : "ReShade";
                var wanted = plugin.ResolveReshadeFolder(wantAddon);
                var wantedOk = !string.IsNullOrWhiteSpace(wanted) && ReshadeLocalSource.TryValidate(wanted, out _);
                var folder = ReshadeFolderPath;
                var inUseOk = !string.IsNullOrWhiteSpace(folder) && ReshadeLocalSource.TryValidate(folder, out _);

                if (!inUseOk)
                    return "No ReShade build is installed. Install one under Global settings > Downloads.";
                var label = ReshadeLocalSource.GetDisplayLabel(folder) ?? "ReShade";
                if (!wantedOk)
                    return "The " + (wantAddon ? "ReShade Addon" : "ReShade") + " build is not installed, so the " + label +
                           " build is used instead. Install it under Global settings > Downloads.  ·  global default: " + global;
                return label + "  ·  global default: " + global;
            }
        }

        public ObservableCollection<AddonSelectionItem> AvailableAddons { get; } =
            new ObservableCollection<AddonSelectionItem>();

        public static readonly List<ReshadeVersionPreset> VersionPresets = new List<ReshadeVersionPreset>
        {
            new ReshadeVersionPreset { Label = "Auto-detect", Api = ReshadeApiVersion.Unknown, Architecture = GameArchitecture.Unknown },
            new ReshadeVersionPreset { Label = "Direct3D 9 (32-bit)", Api = ReshadeApiVersion.D3D9, Architecture = GameArchitecture.X86 },
            new ReshadeVersionPreset { Label = "Direct3D 9 (64-bit)", Api = ReshadeApiVersion.D3D9, Architecture = GameArchitecture.X64 },
            new ReshadeVersionPreset { Label = "Direct3D 10 (32-bit)", Api = ReshadeApiVersion.D3D10, Architecture = GameArchitecture.X86 },
            new ReshadeVersionPreset { Label = "Direct3D 10 (64-bit)", Api = ReshadeApiVersion.D3D10, Architecture = GameArchitecture.X64 },
            new ReshadeVersionPreset { Label = "Direct3D 11 (32-bit)", Api = ReshadeApiVersion.D3D11, Architecture = GameArchitecture.X86 },
            new ReshadeVersionPreset { Label = "Direct3D 11 (64-bit)", Api = ReshadeApiVersion.D3D11, Architecture = GameArchitecture.X64 },
            new ReshadeVersionPreset { Label = "Direct3D 12 (32-bit)", Api = ReshadeApiVersion.D3D12, Architecture = GameArchitecture.X86 },
            new ReshadeVersionPreset { Label = "Direct3D 12 (64-bit)", Api = ReshadeApiVersion.D3D12, Architecture = GameArchitecture.X64 },
            new ReshadeVersionPreset { Label = "OpenGL (32-bit)", Api = ReshadeApiVersion.OpenGL, Architecture = GameArchitecture.X86 },
            new ReshadeVersionPreset { Label = "OpenGL (64-bit)", Api = ReshadeApiVersion.OpenGL, Architecture = GameArchitecture.X64 },
            new ReshadeVersionPreset { Label = "Vulkan (32-bit)", Api = ReshadeApiVersion.Vulkan, Architecture = GameArchitecture.X86 },
            new ReshadeVersionPreset { Label = "Vulkan (64-bit)", Api = ReshadeApiVersion.Vulkan, Architecture = GameArchitecture.X64 },
        };

        public List<ReshadeVersionPreset> VersionPresetOptions => VersionPresets;

        /// <summary>
        /// The API / bitness preset in effect for the selected game. ReShade lives in the emulator's folder, so every game of one
        /// emulator shares the preset chosen for that emulator; other games use their own.
        /// </summary>
        private void GetEffectiveManualApi(out ReshadeApiVersion api, out GameArchitecture arch)
        {
            api = ReshadeConfig?.ManualApiVersion ?? ReshadeApiVersion.Unknown;
            arch = ReshadeConfig?.ManualArchitecture ?? GameArchitecture.Unknown;

            if (!IsEmulatorGame) return;

            // The renderer belongs to the emulator, not to the game: a game's own saved choice must never leak in, otherwise
            // two games of one emulator show different APIs. Order: choice stored for this emulator exe > the shared install's
            // choice (older versions) > auto-detect (which reads the emulator's own settings).
            var exePath = SelectedEmulatorExePath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var choice = plugin.ConfigStore.GetEmulatorApi(exePath);
                if (choice != null)
                {
                    api = choice.Api;
                    arch = choice.Architecture;
                    return;
                }
                if (sharedEmulatorConfig != null && sharedEmulatorConfig.ManualApiVersion != ReshadeApiVersion.Unknown)
                {
                    api = sharedEmulatorConfig.ManualApiVersion;
                    arch = sharedEmulatorConfig.ManualArchitecture;
                    return;
                }
                api = ReshadeApiVersion.Unknown;
                arch = GameArchitecture.Unknown;
            }
        }

        private ReshadeApiVersion EffectiveManualApiForSave()
        {
            ReshadeApiVersion a; GameArchitecture r;
            GetEffectiveManualApi(out a, out r);
            return a;
        }

        private GameArchitecture EffectiveManualArchForSave()
        {
            ReshadeApiVersion a; GameArchitecture r;
            GetEffectiveManualApi(out a, out r);
            return r;
        }

        public ReshadeVersionPreset SelectedPreset
        {
            get
            {
                if (ReshadeConfig == null) return VersionPresets[0];
                ReshadeApiVersion effApi; GameArchitecture effArch;
                GetEffectiveManualApi(out effApi, out effArch);
                return VersionPresets.FirstOrDefault(p => p.Api == effApi && p.Architecture == effArch)
                    ?? VersionPresets[0];
            }
            set
            {
                if (value == null) return;

                ReshadeConfig = ReshadeConfig ?? new ReshadeGameConfig();
                ReshadeConfig.ManualApiVersion = value.Api;
                ReshadeConfig.ManualArchitecture = value.Architecture;
                OnPropertyChanged(nameof(SelectedPreset));

                if (value.Api != ReshadeApiVersion.Unknown)
                    ProxyDllName = ReshadeProxyNames.ForApi(value.Api);

                if (SelectedGame != null)
                {
                    try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); }
                    catch (Exception ex) { StatusText = $"Couldn't save preset: {ex.Message}"; }
                }

                // One emulator = one ReShade install: remember the choice for the emulator itself, and give every game of that
                // emulator (injected or not) the same value so nothing reads a stale per-game one.
                if (IsEmulatorGame && !string.IsNullOrWhiteSpace(SelectedEmulatorExePath))
                {
                    try
                    {
                        plugin.ConfigStore.SetEmulatorApi(SelectedEmulatorExePath, value.Api, value.Architecture);
                        var emuDir = Path.GetDirectoryName(SelectedEmulatorExePath);
                        foreach (var pair in plugin.ConfigStore.LoadAll())
                        {
                            var other = pair.Value;
                            if (other == null || (SelectedGame != null && pair.Key == SelectedGame.Id)) continue;
                            var sameExe = !string.IsNullOrWhiteSpace(other.EmulatorExePath) &&
                                          ReshadeEmulatorSupport.PathsEqual(other.EmulatorExePath, SelectedEmulatorExePath);
                            var sameDir = !string.IsNullOrWhiteSpace(other.InjectedDirectory) &&
                                          ReshadeEmulatorSupport.PathsEqual(other.InjectedDirectory, emuDir);
                            if (!sameExe && !sameDir) continue;
                            other.ManualApiVersion = value.Api;
                            other.ManualArchitecture = value.Architecture;
                            plugin.ConfigStore.Save(pair.Key, other);
                        }
                    }
                    catch { /* the effective value still comes from the emulator store in Detect */ }
                }

                // ReShade is already injected: bring the proxy DLL in line with the newly selected API.
                var injectionNote = ApplyPresetToInjection(value);

                Detect();
                if (!string.IsNullOrEmpty(injectionNote))
                    StatusText = injectionNote + " " + StatusText;
            }
        }

        private static readonly HashSet<string> AutomaticProxyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "d3d9.dll", "dxgi.dll", "opengl32.dll"
        };

        /// <summary>
        /// Picking another API preset while ReShade is injected renames the proxy DLL to match (dxgi.dll / d3d9.dll /
        /// opengl32.dll). Vulkan, DXVK and a 32/64-bit change need a different kind of install, so those re-inject.
        /// Returns a short note for the status line, or null when nothing had to change.
        /// </summary>
        private string ApplyPresetToInjection(ReshadeVersionPreset preset)
        {
            var cfg = ReshadeConfig;
            if (preset == null || SelectedGame == null || cfg == null || !cfg.Enabled || cfg.HostedByOptiScaler || Busy)
                return null;

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

            try
            {
                var api = preset.Api;
                var arch = preset.Architecture;
                if (api == ReshadeApiVersion.Unknown)
                {
                    // Auto-detect: follow what the exe says.
                    var exe = !string.IsNullOrEmpty(cfg.ManualExePath) && File.Exists(cfg.ManualExePath)
                        ? cfg.ManualExePath
                        : ResolveExePath(SelectedGame, out _);
                    if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return null;
                    api = injection.DetectGraphicsApi(exe, GetLaunchArguments(SelectedGame), IsEmulatorGame);
                    arch = injection.DetectArchitecture(exe);
                }
                if (api == ReshadeApiVersion.Unknown || arch == GameArchitecture.Unknown) return null;

                var oldName = cfg.ProxyDllName;
                var oldPath = string.IsNullOrEmpty(oldName) ? null : Path.Combine(dir, oldName);
                var injectedArch = oldPath != null && File.Exists(oldPath) ? injection.DetectArchitecture(oldPath) : GameArchitecture.Unknown;

                var d3dApi = api == ReshadeApiVersion.D3D9 || api == ReshadeApiVersion.D3D10 ||
                             api == ReshadeApiVersion.D3D11 || api == ReshadeApiVersion.D3D12;
                var needsReinject = api == ReshadeApiVersion.Vulkan ||
                                    cfg.VulkanLayerInstalled ||
                                    (d3dApi && ReshadeVulkanLayerService.IsDxvkPresent(dir)) ||
                                    (injectedArch != GameArchitecture.Unknown && injectedArch != arch);
                if (needsReinject)
                {
                    var ignored = InjectAsync(); // removes the old install and installs for the new API / architecture
                    return "Preset changed: re-injecting ReShade for it.";
                }

                var newName = ReshadeProxyNames.ForApi(api);
                if (string.IsNullOrEmpty(oldName) || string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase)) return null;
                if (!AutomaticProxyNames.Contains(oldName)) return null; // a custom proxy name was chosen earlier: leave it
                if (oldPath == null || !File.Exists(oldPath)) return null;

                var optiName = OptiScalerHost.Detect(dir).ProxyName;
                if (!string.IsNullOrEmpty(optiName) && string.Equals(optiName, newName, StringComparison.OrdinalIgnoreCase))
                    return $"{newName} is OptiScaler's proxy name in this game, so the ReShade proxy was not renamed.";

                var newPath = Path.Combine(dir, newName);
                if (File.Exists(newPath))
                {
                    if (!OptiScalerHost.IsReShadeBinary(newPath))
                        return $"{newName} already exists in the game folder and is not ReShade, so the proxy was not renamed.";
                    File.Delete(newPath);
                }
                File.Move(oldPath, newPath);

                // Games that share this folder (emulators) record the proxy name too.
                foreach (var pair in plugin.ConfigStore.LoadAll())
                {
                    var other = pair.Value;
                    if (other == null || pair.Key == SelectedGame.Id || !other.Enabled || other.HostedByOptiScaler || other.VulkanLayerInstalled) continue;
                    if (!ReshadeEmulatorSupport.PathsEqual(other.InjectedDirectory, dir)) continue;
                    if (!string.Equals(other.ProxyDllName, oldName, StringComparison.OrdinalIgnoreCase)) continue;
                    other.ProxyDllName = newName;
                    plugin.ConfigStore.Save(pair.Key, other);
                }

                cfg.ProxyDllName = newName;
                ProxyDllName = newName;
                plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                return $"Renamed {oldName} to {newName}.";
            }
            catch (Exception ex)
            {
                return $"Could not rename the ReShade proxy: {ex.Message} (close the game and pick the preset again).";
            }
        }

        public GameSettingsViewModel(ReShadeInjectorPlugin plugin, Game game)
        {
            this.plugin = plugin;
            SelectedGame = game;
            ReloadAvailableAddons();
        }

        public ICommand InjectCommand => new RelayCommand(async () => await InjectAsync());
        public ICommand RemoveCommand => new RelayCommand(async () => await RemoveAsync());
        public ICommand ToggleEmulatorUseCommand => new RelayCommand(ToggleEmulatorUse);
        public ICommand DetectCommand => new RelayCommand(Detect);
        public ICommand BrowseExeCommand => new RelayCommand(BrowseExe);
        public ICommand CloseCommand => new RelayCommand(() => CloseRequested?.Invoke());
        public ICommand OpenGlobalSettingsCommand => new RelayCommand(() =>
        {
            plugin.OpenGlobalSettingsWindow();
            OnPropertyChanged(nameof(HostViaOptiScaler));
            OnPropertyChanged(nameof(ProxyNameEditable));
            OnPropertyChanged(nameof(OptiScalerNote));
        });
        public ICommand SelectAllAddonsCommand => new RelayCommand(() => SetAllAddons(true));
        public ICommand ClearAddonsCommand => new RelayCommand(() => SetAllAddons(false));

        public Action CloseRequested { get; set; }

        // ---- Emulated games: shared emulator folder + per-game preset -------------------------

        private EmulatorLaunchInfo emulatorInfo = new EmulatorLaunchInfo();
        private ReshadeGameConfig sharedEmulatorConfig;

        /// <summary>Playnite starts this game through an emulator (an "Emulator" play action).</summary>
        public bool IsAutoEmulatorGame => emulatorInfo != null && emulatorInfo.IsEmulatorGame;

        /// <summary>Emulated, either because Playnite says so or because the user switched emulator mode on.</summary>
        public bool IsEmulatorGame => IsAutoEmulatorGame || (ReshadeConfig != null && ReshadeConfig.ManualEmulatorMode);

        public bool CanToggleEmulatorMode => !IsAutoEmulatorGame;

        // For emulated games "installed" means ReShade really is in the emulator folder (see RefreshSharedEmulatorConfig),
        // not just that some game's saved record says so.
        public System.Windows.Visibility InjectButtonVisibility =>
            (IsEmulatorGame ? sharedEmulatorConfig != null : ReshadeConfig?.Enabled == true)
                ? System.Windows.Visibility.Collapsed
                : System.Windows.Visibility.Visible;

        // Always offered while ReShade is injected, also for an emulated game that opted out of it.
        public System.Windows.Visibility RemoveButtonVisibility =>
            ReshadeConfig?.Enabled == true || (IsEmulatorGame && sharedEmulatorConfig != null)
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility EmulatorUseButtonVisibility =>
            IsEmulatorGame && sharedEmulatorConfig != null
                ? System.Windows.Visibility.Visible
                : System.Windows.Visibility.Collapsed;

        public int RemoveButtonGridColumn =>
            EmulatorUseButtonVisibility == System.Windows.Visibility.Visible ? 2 : 0;

        public int RemoveButtonGridColumnSpan =>
            EmulatorUseButtonVisibility == System.Windows.Visibility.Visible ? 1 : 3;

        public string EmulatorUseButtonText =>
            ReshadeConfig?.DoNotUseReShadeForThisGame == true
                ? "Use ReShade for this game"
                : "Don't use ReShade for this game";

        private string SelectedEmulatorExePath
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(ReshadeConfig?.ManualExePath) &&
                    File.Exists(ReshadeConfig.ManualExePath))
                    return ReshadeConfig.ManualExePath;
                if (!string.IsNullOrWhiteSpace(emulatorInfo?.ExePath) && File.Exists(emulatorInfo.ExePath))
                    return emulatorInfo.ExePath;
                if (!string.IsNullOrWhiteSpace(ReshadeConfig?.EmulatorExePath) &&
                    File.Exists(ReshadeConfig.EmulatorExePath))
                    return ReshadeConfig.EmulatorExePath;
                return null;
            }
        }

        private string SelectedEmulatorName
        {
            get
            {
                var manualPath = ReshadeConfig?.ManualExePath;
                if (!string.IsNullOrWhiteSpace(manualPath) && File.Exists(manualPath))
                {
                    var fileName = Path.GetFileNameWithoutExtension(manualPath);
                    return string.Equals(fileName, "retroarch", StringComparison.OrdinalIgnoreCase)
                        ? "RetroArch"
                        : fileName;
                }
                var exeName = Path.GetFileNameWithoutExtension(SelectedEmulatorExePath ?? string.Empty);
                if (string.Equals(exeName, "retroarch", StringComparison.OrdinalIgnoreCase))
                    return "RetroArch";
                return emulatorInfo?.EmulatorName ?? ReshadeConfig?.EmulatorName;
            }
        }

        private void RefreshSharedEmulatorConfig()
        {
            sharedEmulatorConfig = null;
            var exePath = SelectedEmulatorExePath;
            var emulatorDir = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetDirectoryName(exePath);
            if (IsEmulatorGame && !string.IsNullOrWhiteSpace(emulatorDir))
            {
                sharedEmulatorConfig = plugin.ConfigStore.LoadAll()
                    .Where(pair => pair.Value != null && pair.Value.Enabled &&
                                   !string.IsNullOrWhiteSpace(pair.Value.InjectedDirectory) &&
                                   ReshadeEmulatorSupport.PathsEqual(pair.Value.InjectedDirectory, emulatorDir) &&
                                   ReshadeEmulatorSupport.IsInjectionPresent(pair.Value)) // a record whose files are gone is not an install
                    .Select(pair => pair.Value)
                    .FirstOrDefault();
            }

            OnPropertyChanged(nameof(InjectButtonVisibility));
            OnPropertyChanged(nameof(RemoveButtonVisibility));
            OnPropertyChanged(nameof(EmulatorUseButtonVisibility));
            OnPropertyChanged(nameof(RemoveButtonGridColumn));
            OnPropertyChanged(nameof(RemoveButtonGridColumnSpan));
            OnPropertyChanged(nameof(EmulatorUseButtonText));
        }

        public bool ManualEmulatorMode
        {
            get => IsEmulatorGame;
            set
            {
                if (IsAutoEmulatorGame) return;
                ReshadeConfig = ReshadeConfig ?? new ReshadeGameConfig();
                ReshadeConfig.ManualEmulatorMode = value;
                // Already injected: the exe folder is the same either way, so just flip the flag.
                if (ReshadeConfig.Enabled) ReshadeConfig.IsEmulatorGame = value;
                SaveGameConfig();
                RefreshEmulatorState();
            }
        }

        /// <summary>Every emulated game keeps its own preset; there is no switch for it.</summary>
        public bool UsePerGamePreset => true;

        /// <summary>The "Emulator &amp; preset" section only makes sense for games that run through an emulator.</summary>
        public System.Windows.Visibility EmulatorSectionVisibility =>
            IsEmulatorGame ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public System.Windows.Visibility PresetControlsVisibility =>
            IsEmulatorGame ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        public string EmulatorInfoText
        {
            get
            {
                if (IsAutoEmulatorGame)
                {
                    var exePath = SelectedEmulatorExePath;
                    var emulatorName = SelectedEmulatorName ?? "the emulator";
                    if (string.IsNullOrEmpty(exePath))
                        return emulatorInfo.Error ?? "The emulator for this game could not be resolved.";
                    return $"This game runs in {emulatorName}. When installed, ReShade sits alongside the emulator ({exePath}), " +
                           "not into the game, so every game using that emulator shares the injection while each one keeps its own preset. " +
                           "In Detection, pick the API that matches the graphics backend you use in the emulator " +
                           "(Direct3D 11/12 → dxgi.dll, OpenGL → opengl32.dll; Vulkan uses the Vulkan layer).";
                }

                if (ReshadeConfig != null && ReshadeConfig.ManualEmulatorMode)
                {
                    var exePath = SelectedEmulatorExePath ?? ReshadeConfig.EmulatorExePath;
                    var emulatorName = SelectedEmulatorName ?? ReshadeConfig.EmulatorName ?? "the emulator";
                    return string.IsNullOrWhiteSpace(exePath)
                        ? "Treated as an emulated game. Choose the emulator executable with Browse exe so ReShade can be shared with its other games."
                        : $"Treated as an emulated game using {emulatorName} ({exePath}): ReShade will be shared with the other games that use it, and this game can keep its own preset.";
                }

                return "Playnite does not mark this game as emulated. If it starts an emulator through a normal file action, turn this on so " +
                       "ReShade is shared with the other games of that emulator and this game gets its own preset.";
            }
        }

        public string PresetPathText => SelectedGame == null ? null : plugin.GetEffectivePresetPath(SelectedGame.Id, ReshadeConfig);

        public string PresetStatusText
        {
            get
            {
                if (SelectedGame == null) return null;
                if (!UsePerGamePreset)
                    return "Per-game preset is off: the emulator-wide preset is used for every game.";
                var path = PresetPathText;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return "Preset saved " + File.GetLastWriteTime(path).ToString("g") + ". Changes you save in ReShade's overlay while this game runs are stored here.";
                return "No preset yet. ReShade creates it the first time you save one in its overlay (a global ReShadePreset.ini is used as the starting point when there is one).";
            }
        }

        private void RefreshEmulatorState()
        {
            RefreshSharedEmulatorConfig();
            OnPropertyChanged(nameof(IsAutoEmulatorGame));
            OnPropertyChanged(nameof(IsEmulatorGame));
            OnPropertyChanged(nameof(EmulatorSectionVisibility));
            OnPropertyChanged(nameof(CanToggleEmulatorMode));
            OnPropertyChanged(nameof(ManualEmulatorMode));
            OnPropertyChanged(nameof(UsePerGamePreset));
            OnPropertyChanged(nameof(PresetControlsVisibility));
            OnPropertyChanged(nameof(EmulatorInfoText));
            OnPropertyChanged(nameof(PresetPathText));
            OnPropertyChanged(nameof(PresetStatusText));
        }

        private void SaveGameConfig()
        {
            if (SelectedGame == null || ReshadeConfig == null) return;
            try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); }
            catch (Exception ex) { StatusText = $"Couldn't save the settings for this game: {ex.Message}"; }
        }

        private void ApplyEmulatorFields(ReshadeGameConfig cfg, string exePath)
        {
            var emulated = IsEmulatorGame;
            cfg.IsEmulatorGame = emulated;
            cfg.ManualEmulatorMode = ReshadeConfig != null && ReshadeConfig.ManualEmulatorMode;
            cfg.EmulatorExePath = emulated ? exePath : null;
            cfg.EmulatorName = emulated ? SelectedEmulatorName : null;
            cfg.DoNotUseReShadeForThisGame = false;
            cfg.UsePerGamePreset = true;
            cfg.PresetFile = ReshadeConfig?.PresetFile;
        }

        private void ToggleEmulatorUse()
        {
            if (SelectedGame == null || !IsEmulatorGame || sharedEmulatorConfig == null)
                return;

            var cfg = ReshadeConfig ?? new ReshadeGameConfig();
            var optOut = !cfg.DoNotUseReShadeForThisGame;
            cfg.DoNotUseReShadeForThisGame = optOut;
            cfg.IsEmulatorGame = true;
            cfg.EmulatorExePath = SelectedEmulatorExePath ?? cfg.EmulatorExePath;
            cfg.EmulatorName = SelectedEmulatorName ?? cfg.EmulatorName;
            cfg.InjectedDirectory = sharedEmulatorConfig.InjectedDirectory;
            cfg.InstalledVersion = sharedEmulatorConfig.InstalledVersion;

            if (!optOut)
            {
                // Reuse the emulator's existing install instead of injecting another copy.
                cfg.Enabled = true;
                cfg.ProxyDllName = sharedEmulatorConfig.ProxyDllName;
                cfg.InjectedAddons = new List<string>(sharedEmulatorConfig.InjectedAddons ?? new List<string>());
                cfg.InjectedIniFiles = new List<string>(sharedEmulatorConfig.InjectedIniFiles ?? new List<string>());
                cfg.VulkanLayerInstalled = sharedEmulatorConfig.VulkanLayerInstalled;
                cfg.VulkanLayerTargetExePath = sharedEmulatorConfig.VulkanLayerTargetExePath;
                cfg.VulkanLayerArchitecture = sharedEmulatorConfig.VulkanLayerArchitecture;
                cfg.HostedByOptiScaler = sharedEmulatorConfig.HostedByOptiScaler;
                cfg.HostedBackupFile = sharedEmulatorConfig.HostedBackupFile;
                cfg.HostedPreviousLoadReshade = sharedEmulatorConfig.HostedPreviousLoadReshade;
            }

            ReshadeConfig = cfg;
            SaveGameConfig();
            if (optOut)
                plugin.ApplyNoEffectsPreset(SelectedGame, cfg);
            else
                ApplyGamePresetNow();
            Detect();
        }

        private static void RestoreSharedIni(string dir, string iniText)
        {
            if (string.IsNullOrEmpty(dir) || iniText == null) return;
            try { File.WriteAllText(Path.Combine(dir, "ReShade.ini"), iniText); }
            catch { /* the fresh ini is still valid; only the shared tweaks are lost */ }
        }

        /// <summary>Points the emulator's ReShade.ini at this game's preset right away (it is also done on every launch).</summary>
        private void ApplyGamePresetNow()
        {
            try
            {
                string presetPath;
                plugin.ApplyPerGamePreset(SelectedGame, ReshadeConfig, out presetPath);
            }
            catch (Exception ex)
            {
                StatusText = $"Couldn't apply this game's preset: {ex.Message}";
            }
        }

        public ICommand OpenPresetFolderCommand => new RelayCommand(OpenPresetFolder);
        public ICommand ImportPresetCommand => new RelayCommand(ImportPreset);
        public ICommand ExportPresetCommand => new RelayCommand(ExportPreset);
        public ICommand ResetPresetCommand => new RelayCommand(ResetPreset);

        private void OpenPresetFolder()
        {
            try
            {
                var path = PresetPathText;
                if (string.IsNullOrEmpty(path)) return;
                var folder = Path.GetDirectoryName(path);
                Directory.CreateDirectory(folder);
                if (File.Exists(path))
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't open the preset folder: " + ex.Message;
            }
        }

        private void ImportPreset()
        {
            if (SelectedGame == null) return;
            try
            {
                var source = PlayniteApi.Dialogs.SelectFile("ReShade preset|*.ini|All files|*.*");
                if (string.IsNullOrEmpty(source) || !File.Exists(source)) return;

                ReshadeConfig = ReshadeConfig ?? new ReshadeGameConfig();
                var target = plugin.GetManagedPresetPath(SelectedGame.Id);
                if (File.Exists(target) && new FileInfo(target).Length > 0)
                {
                    var answer = System.Windows.MessageBox.Show(
                        "Replace this game's current preset with the imported one?",
                        "ReShade Manager",
                        System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Question);
                    if (answer != System.Windows.MessageBoxResult.Yes) return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(source, target, true);
                ReshadeConfig.PresetFile = null; // use the managed file again
                SaveGameConfig();
                ApplyGamePresetNow();
                RefreshEmulatorState();
                StatusText = "Preset imported for this game.";
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't import the preset: " + ex.Message;
            }
        }

        private void ExportPreset()
        {
            if (SelectedGame == null) return;
            try
            {
                var path = PresetPathText;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    StatusText = "There is no preset to export yet. Save one in ReShade's overlay first.";
                    return;
                }

                var destination = PlayniteApi.Dialogs.SaveFile("ReShade preset|*.ini");
                if (string.IsNullOrEmpty(destination)) return;
                File.Copy(path, destination, true);
                StatusText = "Preset exported.";
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't export the preset: " + ex.Message;
            }
        }

        private void ResetPreset()
        {
            if (SelectedGame == null) return;
            try
            {
                var answer = System.Windows.MessageBox.Show(
                    "Reset this game's preset? Its saved ReShade preset will be deleted and replaced by the global one (if any).",
                    "ReShade Manager",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question);
                if (answer != System.Windows.MessageBoxResult.Yes) return;

                ReshadeConfig = ReshadeConfig ?? new ReshadeGameConfig();
                var managed = plugin.GetManagedPresetPath(SelectedGame.Id);
                if (File.Exists(managed)) File.Delete(managed);
                ReshadeConfig.PresetFile = null;
                SaveGameConfig();
                ApplyGamePresetNow();
                RefreshEmulatorState();
                StatusText = "This game's preset was reset.";
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't reset the preset: " + ex.Message;
            }
        }

        private bool loadingAddons;

        /// <summary>
        /// Fills the add-on list from the add-ons folder and ticks what this game picked (saved in its config, so it survives
        /// re-detecting the game and closing the panel).
        /// </summary>
        private void ReloadAvailableAddons()
        {
            loadingAddons = true;
            try
            {
                AvailableAddons.Clear();
                var folder = plugin.ResolveAddonsFolder();
                if (!string.IsNullOrEmpty(folder))
                {
                    var picked = new HashSet<string>(plugin.OwnAddonNames(ReshadeConfig), StringComparer.OrdinalIgnoreCase);

                    // Only show add-ons matching the detected (or manually preset) architecture.
                    int wantBits = 0;
                    if (LastDetectedArch == GameArchitecture.X64) wantBits = 64;
                    else if (LastDetectedArch == GameArchitecture.X86) wantBits = 32;

                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var info in ReshadeAddonScanner.Scan(folder))
                    {
                        if (wantBits != 0 && info.ArchitectureBits != 0 && info.ArchitectureBits != wantBits)
                            continue;
                        if (!seen.Add(info.FileName)) continue; // same file name in two sub-folders: the first one is used

                        AvailableAddons.Add(new AddonSelectionItem
                        {
                            Info = info,
                            IsSelected = picked.Contains(info.FileName),
                            Changed = OnAddonToggled
                        });
                    }
                }
            }
            finally
            {
                loadingAddons = false;
            }
            OnPropertyChanged(nameof(AddonsNote));
            OnPropertyChanged(nameof(GlobalAddonsText));
            RefreshAddonWarning();
        }

        private void OnAddonToggled(AddonSelectionItem item)
        {
            if (loadingAddons || item?.Info == null) return;
            SaveAddonSelection(item.Info.FileName, item.IsSelected);
            ApplyAddonsNow();
        }

        private void SetAllAddons(bool on)
        {
            loadingAddons = true;
            try { foreach (var a in AvailableAddons) a.IsSelected = on; }
            finally { loadingAddons = false; }

            foreach (var a in AvailableAddons)
                SaveAddonSelection(a.Info.FileName, on);
            ApplyAddonsNow();
        }

        /// <summary>Remembers (in the game's config) that an add-on is picked or not. Names hidden by the architecture filter stay as they are.</summary>
        private void SaveAddonSelection(string fileName, bool on)
        {
            if (SelectedGame == null || string.IsNullOrEmpty(fileName)) return;
            try
            {
                if (ReshadeConfig == null) ReshadeConfig = new ReshadeGameConfig();
                var cfg = ReshadeConfig;
                // First choice for a game injected by an older version: start from the add-ons that were copied back then.
                cfg.SelectedAddons = plugin.OwnAddonNames(cfg);
                cfg.AddonSelectionSaved = true;
                cfg.SelectedAddons.RemoveAll(n => string.Equals(n, fileName, StringComparison.OrdinalIgnoreCase));
                if (on) cfg.SelectedAddons.Add(fileName);
                plugin.ConfigStore.Save(SelectedGame.Id, cfg);
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't save the add-on choice: " + ex.Message;
            }
        }

        /// <summary>Copies / removes the add-on files in the game now (when ReShade is injected); otherwise they are copied on the next inject.</summary>
        private void ApplyAddonsNow()
        {
            var cfg = ReshadeConfig;
            if (SelectedGame == null || cfg == null) return;
            OnPropertyChanged(nameof(AddonsNote));
            RefreshAddonWarning();

            if (!cfg.Enabled)
            {
                StatusText = "Add-on choice saved. The add-ons are copied when ReShade is injected into this game.";
                return;
            }
            if (cfg.VulkanLayerInstalled)
            {
                StatusText = "Add-on choice saved. Add-ons are not copied for a ReShade Vulkan layer install.";
                return;
            }

            try
            {
                var problem = plugin.SyncAddonsForGame(SelectedGame.Id, cfg);
                var list = cfg.InjectedAddons != null && cfg.InjectedAddons.Count > 0 ? string.Join(", ", cfg.InjectedAddons) : "none";
                StatusText = "Add-ons in the game now: " + list + "." +
                             (problem != null ? " Problem: " + problem + " (close the game and try again)." : string.Empty) +
                             (AddonWarning.Length > 0 ? " " + AddonWarning : string.Empty);
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't update the add-ons: " + ex.Message;
            }
        }

        /// <summary>Also inject the add-ons ticked in the global settings (default on).</summary>
        public bool UseGlobalAddons
        {
            get => ReshadeConfig == null || ReshadeConfig.UseGlobalAddons;
            set
            {
                if (SelectedGame == null) return;
                if (ReshadeConfig == null) ReshadeConfig = new ReshadeGameConfig();
                if (ReshadeConfig.UseGlobalAddons == value) return;
                ReshadeConfig.UseGlobalAddons = value;
                try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); }
                catch (Exception ex) { StatusText = "Couldn't save the choice: " + ex.Message; }
                OnPropertyChanged(nameof(UseGlobalAddons));
                ApplyAddonsNow();
            }
        }

        public string GlobalAddonsText
        {
            get
            {
                var names = plugin.Settings.Settings.GlobalAddons;
                if (names == null || names.Count == 0)
                    return "No global add-ons are set (Global settings > Add-ons tab).";
                return "Global add-ons (" + names.Count + "): " + string.Join(", ", names);
            }
        }

        public string AddonsNote
        {
            get
            {
                var folder = plugin.ResolveAddonsFolder();
                if (AvailableAddons.Count == 0)
                    return "No add-ons found in " + folder + ". Put .addon32 / .addon64 files there or import a pack in Global settings > Add-ons.";
                return "Ticking an add-on copies it into the game right away (ReShade has to be injected). Only add-ons matching the detected architecture are listed.";
            }
        }

        private string addonWarning = string.Empty;
        /// <summary>Add-ons only load in the add-on build of ReShade; says so when this game uses the standard one.</summary>
        public string AddonWarning { get => addonWarning; private set { if (SetValue(ref addonWarning, value ?? string.Empty)) OnPropertyChanged(nameof(HasAddonWarning)); } }
        public bool HasAddonWarning => !string.IsNullOrEmpty(addonWarning);

        private void RefreshAddonWarning()
        {
            try
            {
                var anyWanted = AvailableAddons.Any(a => a.IsSelected) ||
                                (UseGlobalAddons && (plugin.Settings.Settings.GlobalAddons?.Count ?? 0) > 0);
                var folder = ReshadeFolderPath;
                AddonWarning = anyWanted && !string.IsNullOrWhiteSpace(folder) && !ReshadeAddonBuildCheck(folder)
                    ? "Add-ons do not load in the standard ReShade build. Choose \"ReShade Addon\" under ReShade build (and install it in Global settings > Downloads if it is missing)."
                    : string.Empty;
            }
            catch { AddonWarning = string.Empty; }
        }

        private static bool ReshadeAddonBuildCheck(string folder) => ReShadeInjectorPlugin.IsAddonBuildFolder(folder);

        private void BrowseExe()
        {
            if (SelectedGame == null) return;

            string picked;
            try { picked = PlayniteApi.Dialogs.SelectFile("Executable|*.exe"); }
            catch (Exception ex)
            {
                StatusText = $"Couldn't open the file picker: {ex.Message}";
                return;
            }

            if (string.IsNullOrEmpty(picked)) return;

            ReshadeConfig = ReshadeConfig ?? new ReshadeGameConfig();
            ReshadeConfig.ManualExePath = picked;

            // There is no emulator switch any more: picking a well-known emulator's exe is what marks the game as emulated.
            if (!IsAutoEmulatorGame && ReshadeEmulatorSupport.IsKnownEmulatorExe(picked))
            {
                ReshadeConfig.ManualEmulatorMode = true;
                if (ReshadeConfig.Enabled) ReshadeConfig.IsEmulatorGame = true;
            }

            try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); }
            catch (Exception ex) { StatusText = $"Couldn't save the manual exe choice: {ex.Message}"; }

            Detect();
        }

        public void Detect()
        {
            if (SelectedGame == null) return;

            var gameDir = SelectedGame.InstallDirectory;

            ReshadeGameConfig existingConfig;
            try { existingConfig = plugin.ConfigStore.Load(SelectedGame.Id); }
            catch (Exception ex)
            {
                StatusText = $"Couldn't check ReShade status for this game: {ex.Message}";
                DetectedApiText = "Unknown (couldn't read saved config).";
                DetectedArchitectureText = "Unknown.";
                existingConfig = null;
            }

            ReshadeConfig = existingConfig ?? new ReshadeGameConfig();

            // Emulated games have no exe/install folder of their own: ReShade goes into the emulator's folder.
            emulatorInfo = ReshadeEmulatorSupport.Resolve(PlayniteApi, SelectedGame);
            RefreshEmulatorState();
            RefreshLibraryPresets(); // "(automatic ...)" is only listed until ReShade is injected

            if (!IsEmulatorGame && (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir)))
            {
                StatusText = "Game install directory not found.";
                DetectedApiText = "Unknown (install directory not found).";
                DetectedArchitectureText = "Unknown.";
                return;
            }

            ReloadAvailableAddons();

            if (!string.IsNullOrEmpty(ReshadeConfig.ProxyDllName))
                ProxyDllName = ReshadeConfig.ProxyDllName;

            string exePath = null;
            bool exeFromPlayAction = false;
            bool exeFromManualOverride = !string.IsNullOrEmpty(ReshadeConfig?.ManualExePath) &&
                                         File.Exists(ReshadeConfig.ManualExePath);

            if (exeFromManualOverride)
            {
                exePath = ReshadeConfig.ManualExePath;
            }
            else
            {
                try { exePath = ResolveExePath(SelectedGame, out exeFromPlayAction); }
                catch (Exception ex)
                {
                    DetectedApiText = $"Unknown ({ex.Message})";
                    DetectedArchitectureText = "Unknown.";
                }
            }

            ReshadeApiVersion manualApi; GameArchitecture manualArch;
            GetEffectiveManualApi(out manualApi, out manualArch);

            // Heal a stale per-game value (e.g. "Direct3D 12 (32-bit)" left over on a game of a 64-bit Vulkan emulator).
            if (IsEmulatorGame && ReshadeConfig != null &&
                (ReshadeConfig.ManualApiVersion != manualApi || ReshadeConfig.ManualArchitecture != manualArch))
            {
                ReshadeConfig.ManualApiVersion = manualApi;
                ReshadeConfig.ManualArchitecture = manualArch;
                try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); } catch { }
            }

            if (manualApi != ReshadeApiVersion.Unknown)
            {
                var api = manualApi;
                var arch = manualArch;
                // The emulator exe has one real bitness; do not show a preset that contradicts it.
                if (IsEmulatorGame && !string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    var real = injection.DetectArchitecture(exePath);
                    if (real != GameArchitecture.Unknown) arch = real;
                }

                DetectedApiText = DescribeApi(api) + " [manual preset]";
                DetectedArchitectureText = (arch == GameArchitecture.X64 ? "64-bit" : "32-bit") + " [manual preset]";
                LastDetectedArch = arch;
                detectedApiValue = api;
                ReloadAvailableAddons();
                RefreshRenoDxStatus();
                RefreshDlss5Status();
                RefreshLibraryPresets();
                // Keep the UI proxy name aligned with the selected API even when a
                // previous ReShade install is active. InjectAsync removes the old proxy
                // using the saved config before installing this newly selected name.
                ProxyDllName = ReshadeProxyNames.ForApi(api);
            }
            else if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                try
                {
                    var api = injection.DetectGraphicsApi(exePath, GetLaunchArguments(SelectedGame), IsEmulatorGame);
                    var why = injection.LastDetectionReason;
                    var arch = injection.DetectArchitecture(exePath);
                    var fromImportTable = injection.DetectedFromImportTable(exePath);

                    string guessNote;
                    if (exeFromManualOverride)
                        guessNote = " [manually selected exe]";
                    else if (IsEmulatorGame && why != null && why.StartsWith("renderer set in", StringComparison.Ordinal))
                        guessNote = $" [emulator {SelectedEmulatorName}: {why}]";
                    else if (IsAutoEmulatorGame && ReshadeEmulatorSupport.PreferredApiForEmulatorExe(exePath) != ReshadeApiVersion.Unknown)
                        guessNote = $" [emulator {emulatorInfo.EmulatorName}: {ApiShortName(api)} assumed; pick another API preset below if you use a different renderer]";
                    else if (IsAutoEmulatorGame)
                        guessNote = $" [emulator {emulatorInfo.EmulatorName}: {Path.GetFileName(exePath)} - pick the API preset below to match the backend you use in it]";
                    else if (!exeFromPlayAction)
                        guessNote = $" [guessed exe: {Path.GetFileName(exePath)} — use Browse... if wrong{(why != null ? "; " + why : "")}]";
                    else if (why != null)
                        guessNote = " [" + why + "]";
                    else if (api != ReshadeApiVersion.Unknown && !fromImportTable)
                        guessNote = " [guessed from filename — verify]";
                    else
                        guessNote = "";

                    DetectedApiText = DescribeApi(api) + guessNote;
                    DetectedArchitectureText = arch == GameArchitecture.Unknown
                        ? "Unknown (couldn't read PE header) — use the API preset below."
                        : (arch == GameArchitecture.X64 ? "64-bit" : "32-bit");
                    LastDetectedArch = arch;
                    detectedApiValue = api;
                    ReloadAvailableAddons();
                    RefreshRenoDxStatus();
                    RefreshDlss5Status();
                    RefreshLibraryPresets();

                    if (!ReshadeConfig.Enabled && api != ReshadeApiVersion.Unknown && api != ReshadeApiVersion.Vulkan)
                        ProxyDllName = ReshadeProxyNames.ForApi(api);
                }
                catch (Exception ex)
                {
                    DetectedApiText = $"Detection failed: {ex.Message}";
                    DetectedArchitectureText = "Unknown.";
                }
            }
            else if (string.IsNullOrEmpty(DetectedApiText) || DetectedApiText == "Not detected yet.")
            {
                DetectedApiText = IsAutoEmulatorGame && !string.IsNullOrEmpty(emulatorInfo.Error)
                    ? emulatorInfo.Error
                    : "Executable not found — set a play action, or use the API preset below.";
                DetectedArchitectureText = "Unknown.";
            }

            if (!hotkeysLoaded)
            {
                HotkeyOverlay = string.IsNullOrWhiteSpace(ReshadeConfig.HotkeyOverlay) ? ReshadeHotkeys.Global : ReshadeConfig.HotkeyOverlay;
                HotkeyEffects = string.IsNullOrWhiteSpace(ReshadeConfig.HotkeyEffects) ? ReshadeHotkeys.Global : ReshadeConfig.HotkeyEffects;
                HotkeyScreenshot = string.IsNullOrWhiteSpace(ReshadeConfig.HotkeyScreenshot) ? ReshadeHotkeys.Global : ReshadeConfig.HotkeyScreenshot;
                hotkeysLoaded = true;
            }

            // OptiScaler in the exe folder? Then ReShade is offered through it (default on).
            var hostDir = !string.IsNullOrEmpty(exePath) && File.Exists(exePath) ? Path.GetDirectoryName(exePath) : gameDir;
            var optiScaler = OptiScalerHost.Detect(hostDir);
            optiScalerInfo = optiScaler;
            OptiScalerDetected = optiScaler.Present;
            OnPropertyChanged(nameof(OptiScalerNote));

            if (ReshadeConfig.Enabled && ReshadeConfig.VulkanLayerInstalled)
            {
                StatusText = $"ReShade ({ReshadeConfig.InstalledVersion}) active as a Vulkan implicit layer for " +
                             $"{Path.GetFileName(ReshadeConfig.VulkanLayerTargetExePath)}.";
            }
            else if (ReshadeConfig.Enabled)
            {
                var addonList = (ReshadeConfig.InjectedAddons != null && ReshadeConfig.InjectedAddons.Count > 0)
                    ? string.Join(", ", ReshadeConfig.InjectedAddons)
                    : "none";
                var iniList = (ReshadeConfig.InjectedIniFiles != null && ReshadeConfig.InjectedIniFiles.Count > 0)
                    ? string.Join(", ", ReshadeConfig.InjectedIniFiles)
                    : "none";
                string healedNote = null;
                if (!ReshadeConfig.IsEmulatorGame)
                {
                    healedNote = ReshadeInjectionService.UnhostIfOptiScalerGone(ReshadeConfig.InjectedDirectory, ReshadeConfig,
                        ReshadeConfig.HostedByOptiScaler ? plugin.DefaultProxyNameFor(ReshadeConfig) : ReshadeConfig.ProxyDllName);
                    if (healedNote != null && SelectedGame != null)
                    {
                        plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig);
                        if (!string.IsNullOrEmpty(ReshadeConfig.ProxyDllName)) ProxyDllName = ReshadeConfig.ProxyDllName;
                    }
                }

                var activeWhere = ReshadeConfig.HostedByOptiScaler
                    ? "through OptiScaler (ReShade64.dll, LoadReshade=true)"
                    : "as " + ReshadeConfig.ProxyDllName;
                StatusText = $"ReShade ({ReshadeConfig.InstalledVersion}) active {activeWhere}. Add-ons: {addonList}. INIs: {iniList}." +
                             (healedNote == null ? string.Empty : " " + healedNote);

                // OptiScaler Injector moves an existing ReShade proxy to ReShade64.dll when it installs OptiScaler.
                if (!ReshadeConfig.HostedByOptiScaler && optiScaler.Present && !string.IsNullOrEmpty(ReshadeConfig.ProxyDllName))
                {
                    var oldProxy = Path.Combine(hostDir, ReshadeConfig.ProxyDllName);
                    if (File.Exists(oldProxy) && !OptiScalerHost.IsReShadeBinary(oldProxy) &&
                        File.Exists(Path.Combine(hostDir, OptiScalerHost.HostedDllName)))
                    {
                        StatusText += $" Note: OptiScaler has taken over {ReshadeConfig.ProxyDllName}; ReShade now loads through OptiScaler (ReShade64.dll).";
                    }
                }

                if (ReshadeConfig.HostedByOptiScaler && !optiScaler.Present)
                {
                    StatusText += " Note: OptiScaler is no longer installed in this game, so ReShade is not loading, and ReShade64.dll could not be renamed back to a normal proxy DLL. Remove ReShade and inject it again.";
                }
            }
            else
            {
                if (IsEmulatorGame && sharedEmulatorConfig != null)
                {
                    var emulatorName = SelectedEmulatorName ?? "the emulator";
                    StatusText = $"ReShade ({sharedEmulatorConfig.InstalledVersion}) installed for {emulatorName} " +
                                 $"({sharedEmulatorConfig.InjectedDirectory}); it is shared by games using this emulator.";
                }
                else
                {
                    StatusText = "ReShade not installed for this game.";
                }
            }

            if (ReshadeConfig.Enabled && ReshadeConfig.IsEmulatorGame)
            {
                var which = string.IsNullOrEmpty(ReshadeConfig.EmulatorName) ? "the emulator" : ReshadeConfig.EmulatorName;
                StatusText += ReshadeConfig.DoNotUseReShadeForThisGame
                    ? $" Emulator: {which} is opted out for this game; a blank preset is selected at launch."
                    : ReshadeConfig.UsePerGamePreset
                    ? $" Emulator: {which} (shared by every game that uses it). This game's own preset is applied when it starts."
                    : $" Emulator: {which} (shared by every game that uses it). Per-game preset is off, so the emulator-wide preset is used.";
            }
            else if (IsEmulatorGame && ReshadeConfig.DoNotUseReShadeForThisGame)
            {
                StatusText += " This game is opted out; ReShade's effects will be disabled for it at launch.";
            }

            RefreshEmulatorState();
        }

        private static string ApiShortName(ReshadeApiVersion api)
        {
            return api == ReshadeApiVersion.Vulkan ? "Vulkan" : DescribeApi(api);
        }

        /// <summary>The arguments the game's play action starts its exe with (-vulkan, -dx12, ...), used as a hint for API detection.</summary>
        internal static string GetLaunchArguments(Game game)
        {
            try
            {
                var action = game?.GameActions?.FirstOrDefault(a => a != null && a.IsPlayAction && a.Type != GameActionType.Emulator);
                if (action == null) return null;
                return ((action.Arguments ?? string.Empty) + " " + (action.AdditionalArguments ?? string.Empty)).Trim();
            }
            catch { return null; }
        }

        private static string DescribeApi(ReshadeApiVersion api)
        {
            switch (api)
            {
                case ReshadeApiVersion.D3D9: return "Direct3D 9";
                case ReshadeApiVersion.D3D10: return "Direct3D 10";
                case ReshadeApiVersion.D3D11: return "Direct3D 11";
                case ReshadeApiVersion.D3D12: return "Direct3D 12";
                case ReshadeApiVersion.OpenGL: return "OpenGL";
                case ReshadeApiVersion.Vulkan: return "Vulkan — installs as a system-wide implicit layer, not a proxy DLL.";
                default: return "Unknown";
            }
        }

        internal async Task AutoInjectAsync()
        {
            if (SelectedGame == null || ReshadeConfig?.Enabled == true) return;
            await InjectAsync();
        }

        internal async Task InjectAsync()
        {
            if (SelectedGame == null || Busy) return;
            Busy = true;
            try
            {
                if (!ReshadeLocalSource.TryValidate(ReshadeFolderPath, out var folderError))
                {
                    // Nothing installed yet: with automatic RenoDX on, fetch the add-on build that ReShade and RenoDX need.
                    if ((plugin.Settings.Settings.AutoRenoDx || ForceRenoDx) &&
                        await plugin.RenoDx.EnsureAddonBuildAsync(msg => StatusText = msg))
                        OnPropertyChanged(nameof(ReshadeFolderPath));
                    if (!ReshadeLocalSource.TryValidate(ReshadeFolderPath, out folderError))
                    {
                        StatusText = folderError;
                        return;
                    }
                }

                string exePath = null;
                if (!string.IsNullOrEmpty(ReshadeConfig?.ManualExePath) && File.Exists(ReshadeConfig.ManualExePath))
                    exePath = ReshadeConfig.ManualExePath;
                else
                    exePath = ResolveExePath(SelectedGame, out _);

                // Emulated games render inside the emulator process, so refresh what we know about it.
                emulatorInfo = ReshadeEmulatorSupport.Resolve(PlayniteApi, SelectedGame);
                RefreshEmulatorState();
                string emulatorDir = null;
                if (IsEmulatorGame)
                {
                    // Never fall back to the game's own folder here: for an emulated game that is the ROM folder.
                    if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                    {
                        StatusText = IsAutoEmulatorGame && !string.IsNullOrEmpty(emulatorInfo.Error)
                            ? emulatorInfo.Error
                            : "Could not find the emulator executable. Use \"Browse exe\" to pick it.";
                        return;
                    }
                    emulatorDir = Path.GetDirectoryName(exePath);
                }

                // Other games already use this emulator folder: keep the ReShade.ini they share (re-injecting would reset it).
                string preservedIni = null;
                if (emulatorDir != null && plugin.IsInjectedDirectoryShared(SelectedGame.Id, emulatorDir))
                {
                    try
                    {
                        var sharedIni = Path.Combine(emulatorDir, "ReShade.ini");
                        if (File.Exists(sharedIni)) preservedIni = File.ReadAllText(sharedIni);
                    }
                    catch { preservedIni = null; }
                }

                GameArchitecture arch;
                ReshadeApiVersion api;

                ReshadeApiVersion effApi; GameArchitecture effArch;
                GetEffectiveManualApi(out effApi, out effArch);
                if (effApi != ReshadeApiVersion.Unknown)
                {
                    api = effApi;
                    arch = effArch;
                }
                else if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    arch = injection.DetectArchitecture(exePath);
                    api = injection.DetectGraphicsApi(exePath, GetLaunchArguments(SelectedGame), IsEmulatorGame);
                }
                else
                {
                    StatusText = "Need a resolvable exe or a manual API preset before injecting.";
                    return;
                }

                if (arch == GameArchitecture.Unknown)
                {
                    StatusText = "Architecture unknown — pick a preset that includes 32-bit or 64-bit.";
                    return;
                }

                var apiGameDir = !string.IsNullOrWhiteSpace(exePath) ? Path.GetDirectoryName(exePath) : SelectedGame.InstallDirectory;
                var dxvkPresent = ReshadeVulkanLayerService.IsDxvkPresent(apiGameDir);
                var d3dApi = api == ReshadeApiVersion.D3D9 || api == ReshadeApiVersion.D3D10 ||
                             api == ReshadeApiVersion.D3D11 || api == ReshadeApiVersion.D3D12;
                var optiForPriority = OptiScalerHost.Detect(apiGameDir);
                var useOptiHost = optiForPriority.Present && HostViaOptiScaler && arch == GameArchitecture.X64;
                if (api == ReshadeApiVersion.Vulkan || (d3dApi && dxvkPresent && !useOptiHost))
                {
                    if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                    {
                        StatusText = "Need a resolvable exe to add to the Vulkan layer allowlist.";
                        return;
                    }

                    StatusText = dxvkPresent
                        ? "DXVK detected — installing ReShade as a Vulkan layer (this may prompt for administrator permission)..."
                        : "Native Vulkan game — installing ReShade as a Vulkan layer (this may prompt for administrator permission)...";

                    var vkGameDir = Path.GetDirectoryName(exePath);
                    var pluginDir = System.IO.Path.GetDirectoryName(
                        System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
                    var bundledIni = System.IO.Path.Combine(pluginDir, "Resources", "ReShade.ini");
                    var s = plugin.Settings.Settings;

                    bool ok = false;
                    string layerError = null;
                    List<string> vkIniFiles = null;
                    await Task.Run(() =>
                    {
                        // Remove any previous proxy-DLL inject for this game first — switching
                        // from D3D/OpenGL detection to Vulkan (e.g. after installing DXVK)
                        // should not leave a stale renamed DLL behind.
                        if (ReshadeConfig != null && ReshadeConfig.Enabled && !ReshadeConfig.VulkanLayerInstalled &&
                            !string.IsNullOrEmpty(ReshadeConfig.InjectedDirectory))
                        {
                            injection.Remove(ReshadeConfig.InjectedDirectory, ReshadeConfig);
                        }

                        // Load-bearing: ReShade only initializes for a process when a
                        // ReShade.ini already exists next to that process's own exe (see
                        // WriteGameReshadeIni's remarks) — must happen before/regardless of
                        // the layer-allowlist step, or the game will silently get nothing.
                        vkIniFiles = injection.WriteGameReshadeIni(vkGameDir, ReshadeFolderPath, s.EffectiveShadersFolder(), s.EffectiveTexturesFolder(), bundledIni, ResolveHotkeys(s));

                        ok = ReshadeVulkanLayerService.InstallAndAddApp(ReshadeFolderPath, exePath, arch, out layerError);
                    });
                    RestoreSharedIni(emulatorDir, preservedIni);

                    if (!ok)
                    {
                        StatusText = $"Vulkan layer install failed: {layerError}";
                        return;
                    }

                    var cfg = new ReshadeGameConfig
                    {
                        Enabled = true,
                        InstalledVersion = ReshadeLocalSource.GetDisplayLabel(ReshadeFolderPath) ?? "ReShade",
                        VulkanLayerInstalled = true,
                        VulkanLayerTargetExePath = exePath,
                        VulkanLayerArchitecture = arch,
                        InjectedDirectory = vkGameDir,
                        InjectedIniFiles = vkIniFiles,
                        ManualExePath = ReshadeConfig?.ManualExePath,
                        ManualApiVersion = EffectiveManualApiForSave(),
                        ManualArchitecture = EffectiveManualArchForSave(),
                        HotkeyOverlay = HotkeyOverlay,
                        HotkeyEffects = HotkeyEffects,
                        HotkeyScreenshot = HotkeyScreenshot,
                    };
                    ApplyEmulatorFields(cfg, exePath);
                    ApplyRenoDxToNewConfig(cfg);
                    ReshadeConfig = cfg;
                    plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                    ApplyGamePresetNow();

                    StatusText = dxvkPresent
                        ? "ReShade Vulkan layer installed — will render after DXVK's D3D→Vulkan translation for this game."
                        : "ReShade Vulkan layer installed for this game.";
                    Detect();
                    ReportInjection(cfg, vkGameDir);
                    return;
                }

                var injectDir = !string.IsNullOrEmpty(exePath)
                    ? Path.GetDirectoryName(exePath)
                    : SelectedGame.InstallDirectory;

                if (string.IsNullOrEmpty(injectDir) || !Directory.Exists(injectDir))
                {
                    StatusText = "Could not resolve the folder to inject into.";
                    return;
                }

                // Keep an explicitly customized proxy name, but refresh the standard
                // API proxy automatically at injection time (including re-injections
                // after the detected or manually selected API changes).
                var automaticProxyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "d3d9.dll", "dxgi.dll", "opengl32.dll"
                };
                if (string.IsNullOrWhiteSpace(ProxyDllName) || automaticProxyNames.Contains(ProxyDllName.Trim()))
                    ProxyDllName = ReshadeProxyNames.ForApi(api);
                var proxy = string.IsNullOrWhiteSpace(ProxyDllName)
                    ? ReshadeProxyNames.ForApi(api)
                    : ProxyDllName.Trim();

                // RenoDX: finds, downloads and queues the HDR mod that matches this game (does nothing when there is none).
                await PrepareRenoDxForInjectAsync(arch, api);

                // The add-ons picked for this game plus the global ones (unless the game opted out).
                var selectedAddons = plugin.WantedAddons(ReshadeConfig);
                AddPendingRenoDx(selectedAddons);

                var versionLabel = ReshadeLocalSource.GetDisplayLabel(ReshadeFolderPath) ?? "ReShade";

                // With OptiScaler in the game ReShade goes through it instead of taking a proxy name.
                var optiScaler = OptiScalerHost.Detect(injectDir);
                var hosted = optiScaler.Present && arch == GameArchitecture.X64;
                if (!hosted && optiScaler.Present && !string.IsNullOrEmpty(optiScaler.ProxyName) &&
                    string.Equals(proxy, optiScaler.ProxyName, StringComparison.OrdinalIgnoreCase))
                {
                    StatusText = $"{proxy} is OptiScaler's proxy name in this game. Choose a different ReShade proxy name.";
                    return;
                }

                await Task.Run(() =>
                {
                    // Remove previous inject first if present, so leftover proxy/addons don't linger.
                    if (ReshadeConfig != null && ReshadeConfig.Enabled &&
                        !string.IsNullOrEmpty(ReshadeConfig.InjectedDirectory))
                    {
                        if (ReshadeConfig.VulkanLayerInstalled)
                        {
                            // Switching this game from the Vulkan-layer path back to a proxy-DLL
                            // API (e.g. DXVK was uninstalled) — drop its allowlist entry too.
                            ReshadeVulkanLayerService.RemoveApp(ReshadeConfig.VulkanLayerTargetExePath, ReshadeConfig.VulkanLayerArchitecture, out _);
                        }
                        else
                        {
                            injection.Remove(ReshadeConfig.InjectedDirectory, ReshadeConfig);
                        }
                    }

                    var pluginDir = System.IO.Path.GetDirectoryName(
                        System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
                    var bundledIni = System.IO.Path.Combine(pluginDir, "Resources", "ReShade.ini");
                    var s = plugin.Settings.Settings;
                    var keys = ResolveHotkeys(s);
                    var cfg = hosted
                        ? injection.InjectViaOptiScaler(
                            injectDir, ReshadeFolderPath, arch, api, selectedAddons, versionLabel,
                            s.EffectiveShadersFolder(), s.EffectiveTexturesFolder(), bundledIni, keys)
                        : injection.Inject(
                            injectDir, ReshadeFolderPath, arch, api, proxy, selectedAddons, versionLabel,
                            s.EffectiveShadersFolder(), s.EffectiveTexturesFolder(), bundledIni, keys);

                    // Preserve manual overrides.
                    cfg.ManualExePath = ReshadeConfig?.ManualExePath;
                    cfg.ManualApiVersion = EffectiveManualApiForSave();
                    cfg.ManualArchitecture = EffectiveManualArchForSave();
                    cfg.HotkeyOverlay = HotkeyOverlay;
                    cfg.HotkeyEffects = HotkeyEffects;
                    cfg.HotkeyScreenshot = HotkeyScreenshot;
                    ApplyEmulatorFields(cfg, exePath);
                    ApplyRenoDxToNewConfig(cfg);

                    ReshadeConfig = cfg;
                    plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                });

                RestoreSharedIni(emulatorDir, preservedIni);
                ApplyGamePresetNow();
                Detect();
                ReportInjection(ReshadeConfig, injectDir);
            }
            catch (Exception ex)
            {
                StatusText = $"Inject failed: {ex.Message}";
            }
            finally
            {
                Busy = false;
            }
        }

        private async Task RemoveAsync()
        {
            if (SelectedGame == null || Busy) return;
            Busy = true;
            try
            {
                var cfg = ReshadeConfig ?? plugin.ConfigStore.Load(SelectedGame.Id);

                // Emulated games: ReShade lives in the emulator folder, so Remove takes it out of the emulator
                // (also when this game itself opted out of ReShade and so has no active install of its own).
                if (IsEmulatorGame && (sharedEmulatorConfig != null || cfg?.Enabled == true))
                {
                    await RemoveEmulatorInstallAsync(cfg);
                    return;
                }

                if (cfg == null || !cfg.Enabled)
                {
                    StatusText = "ReShade is not installed for this game.";
                    return;
                }

                if (!string.IsNullOrEmpty(cfg.InjectedDirectory) &&
                    plugin.IsInjectedDirectoryShared(SelectedGame.Id, cfg.InjectedDirectory))
                {
                    // Several games (e.g. everything that runs in one emulator) share this folder. Deleting the
                    // proxy DLL / ReShade.ini / Vulkan allowlist entry would break all the others, so only this
                    // game is detached; the files go when the last game using the folder is removed.
                    cfg.Enabled = false;
                    cfg.VulkanLayerInstalled = false;
                    cfg.InjectedAddons = new List<string>();
                    cfg.InjectedIniFiles = new List<string>();
                    cfg.DoNotUseReShadeForThisGame = cfg.IsEmulatorGame;
                    plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                    ReshadeConfig = cfg;
                    if (cfg.DoNotUseReShadeForThisGame)
                        plugin.ApplyNoEffectsPreset(SelectedGame, cfg);
                    Detect();
                    StatusText = "This game no longer uses ReShade. The files in " + cfg.InjectedDirectory +
                                 " were left in place because other games use the same folder; they are removed " +
                                 "together with the last game that uses it. This game's preset was kept.";
                    return;
                }

                if (cfg.VulkanLayerInstalled)
                {
                    StatusText = "Removing this game from the ReShade Vulkan layer allowlist " +
                                  "(this may prompt for administrator permission)...";

                    bool ok = false;
                    string layerError = null;
                    await Task.Run(() =>
                    {
                        ok = ReshadeVulkanLayerService.RemoveApp(cfg.VulkanLayerTargetExePath, cfg.VulkanLayerArchitecture, out layerError);
                    });

                    if (!ok)
                    {
                        StatusText = $"Vulkan layer removal failed: {layerError}";
                        return;
                    }

                    // Clean up the game-side ReShade.ini/preset too (this also happens to be
                    // the file whose mere presence gates whether ReShade loads for this exe —
                    // see WriteGameReshadeIni — so removing it fully disables it for this game
                    // even before the allowlist edit above would otherwise take effect).
                    if (!string.IsNullOrEmpty(cfg.InjectedDirectory))
                        injection.Remove(cfg.InjectedDirectory, cfg);

                    cfg.Dlss5Enabled = false;
                    cfg.Enabled = false;
                    cfg.VulkanLayerInstalled = false;
                    cfg.VulkanLayerTargetExePath = null;
                    plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                    ReshadeConfig = cfg;
                    Detect();
                    return;
                }

                var dir = !string.IsNullOrEmpty(cfg.InjectedDirectory)
                    ? cfg.InjectedDirectory
                    : SelectedGame.InstallDirectory;

                var removeWarnings = injection.Remove(dir, cfg);
                cfg.Dlss5Enabled = false;
                cfg.Enabled = false;
                plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                ReshadeConfig = cfg;
                Detect();
                if (removeWarnings.Count > 0)
                    StatusText = StatusText + " " + string.Join(" ", removeWarnings);
            }
            catch (Exception ex)
            {
                StatusText = $"Remove failed: {ex.Message}";
            }
            finally
            {
                Busy = false;
            }
        }

        /// <summary>
        /// Takes ReShade out of the emulator folder for every game that uses it. The games' presets are kept.
        /// Asks first when other games would lose it too.
        /// </summary>
        private async Task RemoveEmulatorInstallAsync(ReshadeGameConfig cfg)
        {
            var source = sharedEmulatorConfig ?? cfg;
            var dir = source?.InjectedDirectory;
            if (source == null || string.IsNullOrEmpty(dir))
            {
                StatusText = "ReShade is not installed for this emulator.";
                return;
            }

            var sharers = plugin.ConfigStore.LoadAll()
                .Where(p => p.Value != null && p.Value.Enabled &&
                            ReshadeEmulatorSupport.PathsEqual(p.Value.InjectedDirectory, dir))
                .ToList();
            var others = sharers.Count(p => p.Key != SelectedGame.Id);
            var emulatorName = SelectedEmulatorName ?? "the emulator";

            if (others > 0)
            {
                var answer = System.Windows.MessageBox.Show(
                    "ReShade is installed in " + emulatorName + " (" + dir + ") and is also used by " + others +
                    " other game(s). Remove it from the emulator for all of them?\n\nTheir presets are kept. " +
                    "To switch ReShade off for this game only, use \"Don't use ReShade for this game\".",
                    "ReShade Manager",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Question);
                if (answer != System.Windows.MessageBoxResult.Yes) return;
            }

            if (source.VulkanLayerInstalled)
            {
                StatusText = "Removing ReShade from the Vulkan layer allowlist (this may prompt for administrator permission)...";
                bool ok = false;
                string layerError = null;
                await Task.Run(() =>
                {
                    ok = ReshadeVulkanLayerService.RemoveApp(source.VulkanLayerTargetExePath, source.VulkanLayerArchitecture, out layerError);
                });
                if (!ok)
                {
                    StatusText = $"Vulkan layer removal failed: {layerError}";
                    return;
                }
            }

            var warnings = new List<string>();
            await Task.Run(() => { warnings = injection.Remove(dir, source); });

            // Every record that pointed at this folder is detached; the files are gone.
            var detached = new List<ReshadeGameConfig>(sharers.Select(p => p.Value));
            if (cfg != null && !detached.Contains(cfg)) detached.Add(cfg);
            foreach (var c in detached)
            {
                c.Enabled = false;
                c.VulkanLayerInstalled = false;
                c.VulkanLayerTargetExePath = null;
                c.HostedByOptiScaler = false;
                c.HostedBackupFile = null;
                c.HostedPreviousLoadReshade = null;
                c.InjectedAddons = new List<string>();
                c.InjectedIniFiles = new List<string>();
                c.DoNotUseReShadeForThisGame = false;
            }
            foreach (var pair in sharers)
                plugin.ConfigStore.Save(pair.Key, pair.Value);
            if (cfg != null && plugin.ConfigStore.Load(SelectedGame.Id) != null)
                plugin.ConfigStore.Save(SelectedGame.Id, cfg);

            if (cfg != null) ReshadeConfig = cfg;
            Detect();
            StatusText = "ReShade was removed from " + emulatorName + " (" + dir + ")" +
                         (others > 0 ? " for " + (others + 1) + " games" : "") + ". Presets were kept." +
                         (warnings.Count > 0 ? " " + string.Join(" ", warnings) : "");
        }

        /// <summary>
        /// Prefer a real Play Action path; otherwise scan install dir for the largest .exe.
        /// </summary>
        internal static string ResolveExePath(Game game, out bool fromPlayAction)
        {
            fromPlayAction = false;
            if (game == null) return null;

            // Emulated game: the process that renders is the emulator, so that is where ReShade goes.
            var emulator = ReshadeEmulatorSupport.Resolve(ReshadeEmulatorSupport.Api, game);
            if (emulator.IsEmulatorGame)
            {
                fromPlayAction = !string.IsNullOrEmpty(emulator.ExePath);
                return emulator.ExePath;
            }

            try
            {
                var action = game.GameActions?.FirstOrDefault(a =>
                    a.IsPlayAction && !string.IsNullOrEmpty(a.Path) &&
                    a.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !a.Path.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) &&
                    !a.Path.StartsWith("com.", StringComparison.OrdinalIgnoreCase));

                if (action != null)
                {
                    var path = action.Path;
                    if (!Path.IsPathRooted(path) && !string.IsNullOrEmpty(game.InstallDirectory))
                        path = Path.Combine(game.InstallDirectory, path);

                    if (File.Exists(path))
                    {
                        fromPlayAction = true;
                        return path;
                    }
                }
            }
            catch { }

            if (string.IsNullOrEmpty(game.InstallDirectory) || !Directory.Exists(game.InstallDirectory))
                return null;

            try
            {
                var gameName = (game.Name ?? "").ToLowerInvariant();
                var gameTokens = TokenizeName(gameName);

                var candidates = Directory.EnumerateFiles(game.InstallDirectory, "*.exe", SearchOption.AllDirectories)
                    .Where(p => !IsNonGameExecutable(p))
                    .Select(p =>
                    {
                        long size = 0;
                        try { size = new FileInfo(p).Length; } catch { }
                        return new { Path = p, Score = ScoreExeCandidate(p, size, gameTokens), Size = size };
                    })
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Size)
                    .ToList();

                return candidates.FirstOrDefault()?.Path;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Installers, redistributables, helpers, and other junk that must never be
        /// treated as the game executable for API detection / injection.
        /// </summary>
        internal static bool IsNonGameExecutable(string path)
        {
            var name = Path.GetFileName(path)?.ToLowerInvariant() ?? "";
            var dir = Path.GetDirectoryName(path)?.ToLowerInvariant() ?? "";

            // Filename patterns
            string[] nameJunk =
            {
                "unins", "uninstall", "setup", "install", "installer",
                "redist", "vcredist", "directx", "dxsetup", "oalinst",
                "crash", "report", "crashreport", "crashpad", "werfault",
                "launcher_helper", "notification_helper", "unitycrash",
                "easyanticheat", "beclient", "battleye", "pbsvc",
                "dotnet", "msiexec", "wmp", "wmplayer", "quicktime",
                "support", "register", "configtool", "cfgtool",
                "patch", "updater", "update", "download",
                "physx", "nvngx", "oinstall", "dotnetfx",
                "vc_red", "vcredist", "xnafx", "ue4prereq", "ue5prereq",
                "prereq", "bootstrap", "splash",
            };
            foreach (var j in nameJunk)
            {
                if (name.Contains(j)) return true;
            }

            // Path segment patterns (redist folders, common runtime dirs)
            string[] dirJunk =
            {
                "\\redist", "\\_commonredist", "\\directx", "\\dxredist",
                "\\vcredist", "\\dotnet", "\\prereq", "\\support",
                "\\__installer", "\\installers", "\\redistributable",
            };
            foreach (var j in dirJunk)
            {
                if (dir.Contains(j)) return true;
            }

            // Tiny binaries are almost never the real game
            try
            {
                if (new FileInfo(path).Length < 100 * 1024) return true;
            }
            catch { }

            return false;
        }

        private static List<string> TokenizeName(string gameName)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(gameName)) return tokens;
            foreach (var part in System.Text.RegularExpressions.Regex.Split(gameName, @"[^a-z0-9]+"))
            {
                if (part.Length >= 3) tokens.Add(part);
            }
            return tokens;
        }

        private static int ScoreExeCandidate(string path, long size, List<string> gameTokens)
        {
            var name = Path.GetFileNameWithoutExtension(path)?.ToLowerInvariant() ?? "";
            var dir = Path.GetDirectoryName(path)?.ToLowerInvariant() ?? "";
            int score = 10;

            // UE shipping binaries are almost always the real game
            if (name.EndsWith("-win64-shipping") || name.EndsWith("-win32-shipping"))
                score += 200;

            // Prefer Binaries\Win64 / Win32 layout
            if (dir.Contains("\\binaries\\win64") || dir.Contains("\\binaries\\win32"))
                score += 80;
            else if (dir.Contains("\\bin") || dir.Contains("\\game"))
                score += 20;

            // Name overlap with the Playnite game title
            if (gameTokens != null)
            {
                foreach (var t in gameTokens)
                {
                    if (name.Contains(t)) score += 40;
                }
            }

            // Larger binaries are more likely the main game (soft preference)
            if (size > 50L * 1024 * 1024) score += 30;
            else if (size > 10L * 1024 * 1024) score += 15;
            else if (size > 1L * 1024 * 1024) score += 5;

            // Penalize obvious helpers still in the candidate set
            if (name.Contains("launcher") || name.Contains("start") || name.Contains("play"))
                score -= 25;

            return score;
        }
    }
}
