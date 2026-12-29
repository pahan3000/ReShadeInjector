using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows;
using Playnite.SDK;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class ReShadeInjectorSettingsViewModel : ObservableObject, ISettings
    {
        private readonly ReShadeInjectorPlugin plugin;
        private ReShadeInjectorSettings editingBackup;

        private ReShadeInjectorSettings settings;
        public ReShadeInjectorSettings Settings
        {
            get => settings;
            set => SetValue(ref settings, value);
        }

        private string folderStatusText;
        public string FolderStatusText
        {
            get => folderStatusText;
            set => SetValue(ref folderStatusText, value);
        }

        private string addonsStatusText;
        public string AddonsStatusText
        {
            get => addonsStatusText;
            set => SetValue(ref addonsStatusText, value);
        }

        private string installOrUpdateButtonText = "Install";
        public string InstallOrUpdateButtonText
        {
            get => installOrUpdateButtonText;
            set => SetValue(ref installOrUpdateButtonText, value);
        }

        // ---- Download / install progress ----------------------------------------------------------
        private bool actionBusy;
        public bool ActionBusy
        {
            get => actionBusy;
            private set
            {
                if (SetValue(ref actionBusy, value))
                {
                    OnPropertyChanged(nameof(ActionIdle));
                    OnPropertyChanged(nameof(ProgressVisibility));
                }
            }
        }

        public bool ActionIdle => !ActionBusy;

        public System.Windows.Visibility ProgressVisibility =>
            ActionBusy ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private string actionStatusText;
        public string ActionStatusText
        {
            get => actionStatusText;
            set => SetValue(ref actionStatusText, value);
        }

        private double progressValue;
        public double ProgressValue
        {
            get => progressValue;
            set => SetValue(ref progressValue, value);
        }

        private bool progressIndeterminate = true;
        public bool ProgressIndeterminate
        {
            get => progressIndeterminate;
            set => SetValue(ref progressIndeterminate, value);
        }

        private string currentStep = string.Empty;
        private int lastPercent = -1;

        public List<string> GlobalHotkeyChoices { get; } = ReshadeHotkeys.GlobalChoices;
        public List<string> TopPanelIconChoices { get; } = new List<string>
        {
            "Legacy",
            "Modern"
        };

        private bool hasAvailableUpdates;
        public bool HasAvailableUpdates
        {
            get => hasAvailableUpdates;
            set => SetValue(ref hasAvailableUpdates, value);
        }

        public List<string> AutomaticUpdateChoices { get; } = new List<string>
        {
            "Check on launch",
            "Check weekly",
            "Check monthly",
            "Check and install on launch",
            "Never"
        };

        public List<string> DefaultBuildChoices { get; } = new List<string>
        {
            "ReShade",
            "ReShade Addon"
        };

        public string SelectedDefaultBuild
        {
            get => Settings.UseAddonBuild ? "ReShade Addon" : "ReShade";
            set
            {
                Settings.UseAddonBuild = string.Equals(value, "ReShade Addon", StringComparison.OrdinalIgnoreCase);
                OnPropertyChanged(nameof(SelectedDefaultBuild));
            }
        }

        /// <summary>
        /// Display path for the ReShade Addon build (resolved; empty path uses the default
        /// under the standard ReShade folder).
        /// </summary>
        public string EffectiveAddonFolderPath
        {
            get
            {
                var path = plugin.ResolveReshadeFolder(true);
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                    return path ?? string.Empty;
                return path;
            }
        }

        /// <summary>
        /// Standard ReShade folder path for the UI (resolved; empty path uses the plugin default).
        /// </summary>
        public string DisplayReshadeFolderPath
        {
            get
            {
                var path = plugin.ResolveReshadeFolder(false);
                if (string.IsNullOrWhiteSpace(path))
                    return string.Empty;
                return path;
            }
        }

        private bool standardBuildInstalled;
        public bool StandardBuildInstalled
        {
            get => standardBuildInstalled;
            private set => SetValue(ref standardBuildInstalled, value);
        }

        private bool addonBuildInstalled;
        public bool AddonBuildInstalled
        {
            get => addonBuildInstalled;
            private set => SetValue(ref addonBuildInstalled, value);
        }
        private bool cShadeInstalled;
        public bool CShadeInstalled { get => cShadeInstalled; private set => SetValue(ref cShadeInstalled, value); }
        private bool immerseInstalled;
        public bool IMMERSEInstalled { get => immerseInstalled; private set => SetValue(ref immerseInstalled, value); }
        private bool zenteonFXInstalled;
        public bool ZenteonFXInstalled { get => zenteonFXInstalled; private set => SetValue(ref zenteonFXInstalled, value); }
        private bool crtRoyaleInstalled;
        public bool CrtRoyaleInstalled { get => crtRoyaleInstalled; private set => SetValue(ref crtRoyaleInstalled, value); }
        private bool lumeniteFXInstalled;
        public bool LumeniteFXInstalled { get => lumeniteFXInstalled; private set => SetValue(ref lumeniteFXInstalled, value); }
        private bool restAddonInstalled;
        public bool RestAddonInstalled { get => restAddonInstalled; private set => SetValue(ref restAddonInstalled, value); }
        private bool shaderTogglerInstalled;
        public bool ShaderTogglerInstalled { get => shaderTogglerInstalled; private set => SetValue(ref shaderTogglerInstalled, value); }

        private bool hasInstalledComponents;
        /// <summary>True when at least one managed build, shader pack or add-on is installed.</summary>
        public bool HasInstalledComponents
        {
            get => hasInstalledComponents;
            private set
            {
                if (SetValue(ref hasInstalledComponents, value))
                    OnPropertyChanged(nameof(NoInstalledComponents));
            }
        }
        public bool NoInstalledComponents => !HasInstalledComponents;
        public bool NoInstalledBuilds => !(StandardBuildInstalled || AddonBuildInstalled);
        public bool NoInstalledShaders => !(CShadeInstalled || IMMERSEInstalled || ZenteonFXInstalled || LumeniteFXInstalled || CrtRoyaleInstalled) && ImportedShaders.Count == 0;

        /// <summary>Shader folders that came from an archive / folder import (or were put there by hand).</summary>
        public ObservableCollection<ReShadeInjectorPlugin.ImportedComponent> ImportedShaders { get; } =
            new ObservableCollection<ReShadeInjectorPlugin.ImportedComponent>();

        /// <summary>Add-ons that came from an archive / folder import.</summary>
        public ObservableCollection<ReShadeInjectorPlugin.ImportedComponent> ImportedAddons { get; } =
            new ObservableCollection<ReShadeInjectorPlugin.ImportedComponent>();

        public ICommand RemoveImportedShaderCommand => CreateImportedRemoveCommand(false);
        public ICommand RemoveImportedAddonCommand => CreateImportedRemoveCommand(true);

        private ICommand CreateImportedRemoveCommand(bool addon)
        {
            return new ParamCommand(parameter =>
            {
                var item = parameter as ReShadeInjectorPlugin.ImportedComponent;
                if (item == null) return;
                var answer = MessageBox.Show(
                    "Delete \"" + item.Name + "\" from disk? These are files you imported (" + item.Detail + ").",
                    "ReShade Manager",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;

                try
                {
                    ActionStatusText = plugin.RemoveImportedComponent(item, addon);
                    RefreshFolderStatus();
                    RefreshAddonsScan();
                }
                catch (Exception ex)
                {
                    ActionStatusText = "Failed to remove " + item.Name + ": " + ex.Message;
                }
            });
        }
        public bool NoInstalledAddons => !(RestAddonInstalled || ShaderTogglerInstalled) && ImportedAddons.Count == 0;

        public string SelectedAutomaticUpdate
        {
            get
            {
                if (Settings.SilentUpdates)
                {
                    if (Settings.UpdateCheck == ReShadeInjectorSettings.UpdateCheckFrequency.OnLaunch)
                        return "Check and install on launch";
                }

                if (Settings.InstallUpdatesOnLaunch) return "Check and install on launch";
                switch (Settings.UpdateCheck)
                {
                    case ReShadeInjectorSettings.UpdateCheckFrequency.OnLaunch: return "Check on launch";
                    case ReShadeInjectorSettings.UpdateCheckFrequency.Weekly: return "Check weekly";
                    case ReShadeInjectorSettings.UpdateCheckFrequency.Monthly: return "Check monthly";
                    default: return "Never";
                }
            }
            set
            {
                var choice = value ?? "Never";
                var install = choice.StartsWith("Check and install", StringComparison.OrdinalIgnoreCase);
                ReShadeInjectorSettings.UpdateCheckFrequency frequency;
                if (choice.IndexOf("weekly", StringComparison.OrdinalIgnoreCase) >= 0)
                    frequency = ReShadeInjectorSettings.UpdateCheckFrequency.Weekly;
                else if (choice.IndexOf("monthly", StringComparison.OrdinalIgnoreCase) >= 0)
                    frequency = ReShadeInjectorSettings.UpdateCheckFrequency.Monthly;
                else if (choice.IndexOf("launch", StringComparison.OrdinalIgnoreCase) >= 0)
                    frequency = ReShadeInjectorSettings.UpdateCheckFrequency.OnLaunch;
                else
                    frequency = ReShadeInjectorSettings.UpdateCheckFrequency.Never;

                Settings.UpdateCheck = frequency;
                Settings.InstallUpdatesOnLaunch = false;
                Settings.SilentUpdates = install;
                Settings.AutoUpdateInjectedGames = install;
                OnPropertyChanged(nameof(SelectedAutomaticUpdate));
            }
        }

        public ICommand DownloadLatestCommand =>
            new RelayCommand(async () => await RunActionAsync((status, progress) => plugin.InstallLatestReshadeAsync(false, status, progress, false)));

        public ICommand DownloadLatestAddonCommand =>
            new RelayCommand(async () => await RunActionAsync((status, progress) => plugin.InstallLatestReshadeAsync(false, status, progress, true)));

        public ICommand InstallStandardFromExeCommand => CreateInstallFromExeCommand(false);
        public ICommand InstallAddonFromExeCommand => CreateInstallFromExeCommand(true);

        private ICommand CreateInstallFromExeCommand(bool addon)
        {
            return new RelayCommand(async () =>
            {
                var file = plugin.PlayniteApi.Dialogs.SelectFile("ReShade Setup executable|*.exe|All files|*.*");
                if (string.IsNullOrEmpty(file)) return;
                await RunActionAsync((status, progress) =>
                    plugin.InstallReshadeFromArchiveAsync(file, status, progress, addon));
            });
        }

        public ICommand InstallCShadeCommand => CreateShaderPackageCommand(
            "CShade", "https://github.com/papadanku/CShade");
        public ICommand InstallIMMERSECommand => CreateShaderPackageCommand(
            "iMMERSE", "https://github.com/martymcmodding/iMMERSE");
        public ICommand InstallZenteonFXCommand => CreateShaderPackageCommand(
            "ZenteonFX", "https://github.com/Zenteon/ZenteonFX");
        public ICommand InstallCrtRoyaleCommand => CreateShaderPackageCommand(
            "CRT-Royale", "https://github.com/akgunter/crt-royale-reshade");
        public ICommand InstallLumeniteFXCommand => CreateShaderPackageCommand(
            "LumeniteFX", "https://github.com/umar-afzaal/LumeniteFX");

        public ICommand InstallRestAddonCommand => CreateAddonPackageCommand(
            "REST", "https://github.com/Pav-Osmolski/ReshadeEffectShaderToggler", @"^REST-Enhanced-Modern-v[\d.]+\.zip$");
        public ICommand InstallShaderTogglerCommand => CreateAddonPackageCommand(
            "ShaderToggler", "https://github.com/FransBouma/ShaderToggler", @"^ShaderToggler_v\d+\.zip$");

        public ICommand RemoveStandardBuildCommand => CreateRemoveCommand(
            "standard ReShade build", () => StandardBuildInstalled, () => plugin.RemoveManagedReshadeBuild(false));
        public ICommand RemoveAddonBuildCommand => CreateRemoveCommand(
            "ReShade Add-on build", () => AddonBuildInstalled, () => plugin.RemoveManagedReshadeBuild(true));
        public ICommand RemoveCShadeCommand => CreateRemoveCommand("CShade shaders", () => CShadeInstalled, () => plugin.RemoveShaderPackage("CShade"));
        public ICommand RemoveIMMERSECommand => CreateRemoveCommand("iMMERSE shaders", () => IMMERSEInstalled, () => plugin.RemoveShaderPackage("iMMERSE"));
        public ICommand RemoveZenteonFXCommand => CreateRemoveCommand("ZenteonFX shaders", () => ZenteonFXInstalled, () => plugin.RemoveShaderPackage("ZenteonFX"));
        public ICommand RemoveCrtRoyaleCommand => CreateRemoveCommand("CRT-Royale shaders", () => CrtRoyaleInstalled, () => plugin.RemoveShaderPackage("CRT-Royale"));
        public ICommand RemoveLumeniteFXCommand => CreateRemoveCommand("LumeniteFX shaders", () => LumeniteFXInstalled, () => plugin.RemoveShaderPackage("LumeniteFX"));
        public ICommand RemoveRestAddonCommand => CreateRemoveCommand("REST add-on", () => RestAddonInstalled, () => plugin.RemoveAddonPackage("REST"));
        public ICommand RemoveShaderTogglerCommand => CreateRemoveCommand("ShaderToggler add-on", () => ShaderTogglerInstalled, () => plugin.RemoveAddonPackage("ShaderToggler"));

        private ICommand CreateShaderPackageCommand(string packageName, string repositoryUrl) =>
            new RelayCommand(async () => await RunActionAsync(
                (status, progress) => plugin.InstallGitHubShaderRepositoryAsync(
                    packageName, repositoryUrl, status, progress)));

        private ICommand CreateAddonPackageCommand(string packageName, string repositoryUrl, string assetPattern) =>
            new RelayCommand(async () => await RunActionAsync(
                (status, progress) => plugin.InstallGitHubAddonRepositoryAsync(
                    packageName, repositoryUrl, assetPattern, status, progress)));

        private ICommand CreateRemoveCommand(string itemName, Func<bool> isInstalled, Func<string> remove)
        {
            return new RelayCommand(() =>
            {
                if (!isInstalled()) return;
                var answer = MessageBox.Show(
                    "Remove the managed " + itemName + "?",
                    "ReShade Manager",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;

                try
                {
                    ActionStatusText = remove();
                    OnPropertyChanged(nameof(SelectedDefaultBuild));
                    RefreshFolderStatus();
                    RefreshAddonsScan();
                }
                catch (Exception ex)
                {
                    ActionStatusText = "Failed to remove " + itemName + ": " + ex.Message;
                }
            }, isInstalled);
        }

        public ICommand CheckManagedUpdatesCommand =>
            new RelayCommand(async () => await CheckManagedUpdatesAsync());
        public ICommand UpdateManagedComponentsCommand =>
            new RelayCommand(async () => await UpdateManagedComponentsAsync());

        private async Task CheckManagedUpdatesAsync()
        {
            if (ActionBusy) return;
            HasAvailableUpdates = false;
            await RunActionAsync(async (status, progress) =>
            {
                var result = await plugin.RunManagedUpdatesAsync(false, status, progress);
                HasAvailableUpdates = ContainsConfirmedUpdate(result);
                return string.IsNullOrWhiteSpace(result) ? "No updates found." : result;
            });
        }

        private async Task UpdateManagedComponentsAsync()
        {
            if (ActionBusy || !HasAvailableUpdates) return;
            HasAvailableUpdates = false;
            Settings.AutoUpdateInjectedGames = true;
            await RunActionAsync(async (status, progress) =>
            {
                var result = await plugin.RunManagedUpdatesAsync(true, status, progress);
                return string.IsNullOrWhiteSpace(result) ? "No updates needed." : result;
            });
        }

        private static bool ContainsConfirmedUpdate(string summary)
        {
            return !string.IsNullOrWhiteSpace(summary) &&
                summary.IndexOf("update available:", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public ICommand UpdateInjectedGamesCommand =>
            new RelayCommand(() => ActionStatusText = plugin.UpdateInjectedGames());

        public ICommand OpenReshadeFolderCommand => new RelayCommand(() => OpenFolder(DisplayReshadeFolderPath, plugin.DefaultReshadeFolder));
        public ICommand OpenReshadeAddonFolderCommand => new RelayCommand(() => OpenFolder(EffectiveAddonFolderPath, plugin.DefaultReshadeAddonFolder));
        public ICommand OpenShadersFolderCommand => new RelayCommand(() => OpenFolder(DisplayShadersFolderPath));
        public ICommand OpenTexturesFolderCommand => new RelayCommand(() => OpenFolder(DisplayTexturesFolderPath));
        public ICommand OpenAddonsFolderCommand => new RelayCommand(() => OpenFolder(Settings.AddonsFolderPath));

        /// <summary>Effective shaders folder for the UI (saved path or default next to ReShade).</summary>
        public string DisplayShadersFolderPath
        {
            get
            {
                var path = Settings?.EffectiveShadersFolder();
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                // Show the conventional default even if it does not exist yet.
                var reshade = plugin.ResolveReshadeFolder(false);
                return string.IsNullOrWhiteSpace(reshade)
                    ? string.Empty
                    : ReshadeInstaller.DefaultShadersFolder(reshade);
            }
        }

        /// <summary>Effective textures folder for the UI (saved path or default next to ReShade).</summary>
        public string DisplayTexturesFolderPath
        {
            get
            {
                var path = Settings?.EffectiveTexturesFolder();
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
                var reshade = plugin.ResolveReshadeFolder(false);
                return string.IsNullOrWhiteSpace(reshade)
                    ? string.Empty
                    : ReshadeInstaller.DefaultTexturesFolder(reshade);
            }
        }

        private static void OpenFolder(string path, string fallback = null)
        {
            var target = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path)
                ? path
                : (!string.IsNullOrWhiteSpace(fallback) && Directory.Exists(fallback) ? fallback : null);
            if (target == null)
            {
                // Fall back to opening the parent if the exact folder does not exist yet.
                if (!string.IsNullOrWhiteSpace(path))
                {
                    try
                    {
                        var parent = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                            target = parent;
                    }
                    catch { }
                }
            }
            if (target == null) return;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
            }
            catch { /* explorer may be unavailable */ }
        }

        private async Task RunActionAsync(Func<Action<string>, Action<long, long>, Task<string>> action)
        {
            if (ActionBusy) return;
            ActionBusy = true;
            ProgressValue = 0;
            ProgressIndeterminate = true;
            lastPercent = -1;
            try
            {
                var result = await action(
                    text => { currentStep = text; ActionStatusText = text; },
                    ReportProgress);
                ActionStatusText = result;
            }
            catch (Exception ex)
            {
                ActionStatusText = "Failed: " + ex.Message;
            }
            finally
            {
                ActionBusy = false;
                RefreshFolderStatus();
                RefreshAddonsScan();
            }
        }

        // Called from the download thread: marshal to the UI thread and only update when the percentage moves.
        private void ReportProgress(long received, long total)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (total > 0)
                {
                    var percent = (int)Math.Min(100L, received * 100L / total);
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    ProgressIndeterminate = false;
                    ProgressValue = percent;
                    ActionStatusText = currentStep + " " + percent + "% (" + FormatMegabytes(received) + " of " + FormatMegabytes(total) + ")";
                }
                else
                {
                    ProgressIndeterminate = true;
                    ActionStatusText = currentStep + " " + FormatMegabytes(received);
                }
            }));
        }

        private static string FormatMegabytes(long bytes)
        {
            return (bytes / 1048576.0).ToString("0.0") + " MB";
        }

        public ObservableCollection<ReshadeAddonInfo> ScannedAddons { get; } =
            new ObservableCollection<ReshadeAddonInfo>();

        public ReShadeInjectorSettingsViewModel(ReShadeInjectorPlugin plugin)
        {
            this.plugin = plugin;

            var saved = plugin.LoadPluginSettings<ReShadeInjectorSettings>();
            Settings = saved ?? new ReShadeInjectorSettings();
            // The unified selector no longer offers scheduled silent installs.
            // Keep their saved check cadence, but make those modes check-only.
            if (Settings.SilentUpdates && Settings.UpdateCheck != ReShadeInjectorSettings.UpdateCheckFrequency.OnLaunch)
                Settings.SilentUpdates = false;

            // Do NOT compute install status here. This constructor runs inside the plugin's own
            // constructor, so plugin.Settings is still null: every plugin.Resolve*/Is*Installed call
            // would fall back to defaults (or return false) and the UI would claim nothing is
            // installed until some later install triggered a refresh. The plugin calls
            // InitializeStatus() as soon as it has assigned this view model.
        }

        /// <summary>Computes the installed/not-installed state once the plugin can resolve folders from these settings.</summary>
        public void InitializeStatus()
        {
            RefreshFolderStatus();
            RefreshAddonsScan();
        }

        public ICommand BrowseReshadeFolderCommand => new RelayCommand(BrowseReshadeFolder);
        public ICommand BrowseReshadeAddonFolderCommand => new RelayCommand(BrowseReshadeAddonFolder);
        public ICommand BrowseAddonsFolderCommand => new RelayCommand(BrowseAddonsFolder);
        public ICommand BrowseShadersFolderCommand => new RelayCommand(BrowseShadersFolder);
        public ICommand BrowseTexturesFolderCommand => new RelayCommand(BrowseTexturesFolder);
        public ICommand RescanAddonsCommand => new RelayCommand(RefreshAddonsScan);

        // ---- Presets tab -----------------------------------------------------------------------

        private ObservableCollection<string> importedPresets;
        private string selectedImportedPreset;
        private string presetsMessage;

        /// <summary>ReShade presets the user imported (the per-game settings offer them in a dropdown).</summary>
        public ObservableCollection<string> ImportedPresets
        {
            get
            {
                if (importedPresets == null)
                {
                    importedPresets = new ObservableCollection<string>();
                    ReloadImportedPresets();
                }
                return importedPresets;
            }
        }

        public string SelectedImportedPreset
        {
            get => selectedImportedPreset;
            set => SetValue(ref selectedImportedPreset, value);
        }

        public string PresetsStatusText
        {
            get
            {
                if (!string.IsNullOrEmpty(presetsMessage)) return presetsMessage;
                return ImportedPresets.Count == 0
                    ? "No presets imported yet."
                    : ImportedPresets.Count + " preset" + (ImportedPresets.Count == 1 ? "" : "s") + " imported.";
            }
        }

        public ICommand ImportPresetsCommand => new RelayCommand(async () => await ImportPresetsAsync());
        public ICommand RemovePresetCommand => new RelayCommand(RemoveSelectedPreset);
        public ICommand RenamePresetCommand => new RelayCommand(RenameSelectedPreset);
        public ICommand EditPresetCommand => new RelayCommand(EditSelectedPreset);
        public ICommand OpenPresetFolderCommand => new RelayCommand(() =>
        {
            try { System.IO.Directory.CreateDirectory(plugin.Presets.LibraryFolder); } catch { }
            OpenFolder(plugin.Presets.LibraryFolder);
        });

        private void ReloadImportedPresets()
        {
            if (importedPresets == null) return;
            importedPresets.Clear();
            if (plugin.Presets != null)
                foreach (var name in plugin.Presets.ListLibrary()) importedPresets.Add(name);

            globalPresetChoices.Clear();
            globalPresetChoices.Add(NoGlobalPreset);
            foreach (var name in importedPresets) globalPresetChoices.Add(name);
            OnPropertyChanged(nameof(GlobalPresetChoice));

            OnPropertyChanged(nameof(PresetsStatusText));
        }

        // ---- Global preset and platform rules ----------------------------------------------------

        private const string NoGlobalPreset = "(none)";
        private readonly ObservableCollection<string> globalPresetChoices = new ObservableCollection<string>();
        private PlatformPresetRule selectedPlatformRule;

        /// <summary>"(none)" plus the imported presets, for the default-preset dropdown.</summary>
        public ObservableCollection<string> GlobalPresetChoices
        {
            get { var ensureLoaded = ImportedPresets; return globalPresetChoices; }
        }

        /// <summary>The preset every game uses unless a platform rule or the game itself says otherwise.</summary>
        public string GlobalPresetChoice
        {
            get
            {
                var name = Settings.GlobalPreset;
                return !string.IsNullOrEmpty(name) && ImportedPresets.Contains(name) ? name : NoGlobalPreset;
            }
            set
            {
                if (value == null) return; // the dropdown clears its selection while the list is rebuilt
                Settings.GlobalPreset = value == NoGlobalPreset ? null : value;
                OnPropertyChanged(nameof(GlobalPresetChoice));
            }
        }

        public PlatformPresetRule SelectedPlatformRule
        {
            get => selectedPlatformRule;
            set => SetValue(ref selectedPlatformRule, value);
        }

        public ICommand AddPlatformRuleCommand => new RelayCommand(AddPlatformRule);
        public ICommand EditPlatformRuleCommand => new RelayCommand(EditPlatformRule);
        public ICommand RemovePlatformRuleCommand => new RelayCommand(RemovePlatformRule);

        private void AddPlatformRule()
        {
            if (ImportedPresets.Count == 0)
            {
                presetsMessage = "Import a preset first, then make a rule for it.";
                OnPropertyChanged(nameof(PresetsStatusText));
                return;
            }

            var rule = PlatformPresetDialog.Show(plugin, null, ImportedPresets.ToList());
            if (rule == null) return;
            TakePlatformsFromOtherRules(rule, null);
            Settings.PlatformPresets.Add(rule);
            SelectedPlatformRule = rule;
        }

        private void EditPlatformRule()
        {
            var current = SelectedPlatformRule;
            if (current == null)
            {
                presetsMessage = "Select a rule in the list first.";
                OnPropertyChanged(nameof(PresetsStatusText));
                return;
            }

            var changed = PlatformPresetDialog.Show(plugin, current, ImportedPresets.ToList());
            if (changed == null) return;
            TakePlatformsFromOtherRules(changed, current);
            current.Preset = changed.Preset;
            current.PlatformIds = changed.PlatformIds;
            current.PlatformNames = changed.PlatformNames;
        }

        private void RemovePlatformRule()
        {
            var current = SelectedPlatformRule;
            if (current == null) return;
            Settings.PlatformPresets.Remove(current);
            SelectedPlatformRule = null;
        }

        /// <summary>A platform can only follow one rule: the rule that was just saved takes its platforms from the others (empty rules go away).</summary>
        private void TakePlatformsFromOtherRules(PlatformPresetRule winner, PlatformPresetRule skip)
        {
            foreach (var other in Settings.PlatformPresets.ToList())
            {
                if (ReferenceEquals(other, winner) || ReferenceEquals(other, skip)) continue;
                other.PlatformIds = other.PlatformIds.Where(id => !winner.PlatformIds.Contains(id)).ToList();
                other.PlatformNames = other.PlatformNames
                    .Where(n => !winner.PlatformNames.Any(w => string.Equals(w, n, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (other.PlatformNames.Count == 0 && other.PlatformIds.Count == 0) Settings.PlatformPresets.Remove(other);
            }
        }

        /// <summary>Follows a renamed (or, with a null name, removed) library preset in the global preset and the rules.</summary>
        private void UpdatePresetReferences(string oldName, string newName)
        {
            foreach (var target in new[] { Settings, editingBackup })
            {
                if (target == null) continue;
                if (string.Equals(target.GlobalPreset, oldName, StringComparison.Ordinal)) target.GlobalPreset = newName;
                if (target.PlatformPresets == null) continue;
                foreach (var rule in target.PlatformPresets.ToList())
                {
                    if (!string.Equals(rule.Preset, oldName, StringComparison.Ordinal)) continue;
                    if (newName == null) target.PlatformPresets.Remove(rule);
                    else rule.Preset = newName;
                }
            }
            OnPropertyChanged(nameof(GlobalPresetChoice));
        }

        private async Task ImportPresetsAsync()
        {
            var files = plugin.PlayniteApi.Dialogs.SelectFiles("ReShade presets and packs (.ini, .zip, .7z)|*.ini;*.zip;*.7z");
            if (files == null || files.Count == 0) return;

            presetsMessage = "Importing…";
            OnPropertyChanged(nameof(PresetsStatusText));

            var libraryFiles = new List<string>();
            var messages = new List<string>();
            foreach (var file in files)
            {
                if (file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                {
                    var one = await Task.Run(() => plugin.Presets.Import(file)).ConfigureAwait(true);
                    if (one.Success) libraryFiles.AddRange(one.Files); else messages.Add(one.Message);
                }
                else
                {
                    // An archive may hold presets, shaders, textures and add-ons: shared importer (skips duplicates, asks before overwriting).
                    var settings = plugin.Settings.Settings;
                    var outcome = await PackImportUi.RunAsync(plugin, file, settings.EffectiveShadersFolder(),
                        () => settings.EffectiveTexturesFolder(), plugin.ResolveAddonsFolder(), true).ConfigureAwait(true);
                    libraryFiles.AddRange(outcome.LibraryPresets);
                    messages.Add(outcome.Summary);
                }
            }

            presetsMessage = libraryFiles.Count + " preset" + (libraryFiles.Count == 1 ? "" : "s") + " imported. " + string.Join(" ", messages.Where(m => !string.IsNullOrEmpty(m)));

            // A file still called "ReShadePreset" tells nobody what it is: ask for a real name.
            foreach (var file in libraryFiles)
            {
                var current = System.IO.Path.GetFileNameWithoutExtension(file);
                if (!current.StartsWith("ReShadePreset", StringComparison.OrdinalIgnoreCase)) continue;
                var answer = plugin.PlayniteApi.Dialogs.SelectString("Give this preset a name:", "Name your preset", "My preset");
                if (answer != null && answer.Result && !string.IsNullOrWhiteSpace(answer.SelectedString))
                    plugin.Presets.Rename(current, answer.SelectedString.Trim());
            }
            ReloadImportedPresets();
        }

        private void RenameSelectedPreset()
        {
            var name = SelectedImportedPreset;
            if (string.IsNullOrEmpty(name)) { presetsMessage = "Select a preset in the list first."; OnPropertyChanged(nameof(PresetsStatusText)); return; }

            var answer = plugin.PlayniteApi.Dialogs.SelectString("New name for this preset:", "Rename preset", name);
            if (answer == null || !answer.Result || string.IsNullOrWhiteSpace(answer.SelectedString)) return;

            var final = plugin.Presets.Rename(name, answer.SelectedString.Trim());
            presetsMessage = final != null ? "Renamed to \"" + final + "\"." : "Couldn't rename the preset.";
            if (final != null && final != name) UpdatePresetReferences(name, final);
            ReloadImportedPresets();
            if (final != null) SelectedImportedPreset = final;
        }

        private void EditSelectedPreset()
        {
            var name = SelectedImportedPreset;
            var path = plugin.Presets.PathFor(name);
            if (string.IsNullOrEmpty(name) || path == null || !System.IO.File.Exists(path))
            {
                presetsMessage = "Select a preset in the list first.";
                OnPropertyChanged(nameof(PresetsStatusText));
                return;
            }

            if (PresetEditor.Open(plugin, path, "Edit preset — " + name))
            {
                var games = plugin.Presets.ReapplyToGames(name);
                presetsMessage = "\"" + name + "\" saved" + (games > 0 ? " and updated in " + games + " game" + (games == 1 ? "" : "s") : "") + ".";
            }
            else presetsMessage = null;
            OnPropertyChanged(nameof(PresetsStatusText));
        }

        private void RemoveSelectedPreset()
        {
            var name = SelectedImportedPreset;
            if (string.IsNullOrEmpty(name)) return;
            var removed = plugin.Presets.Remove(name);
            presetsMessage = removed ? "\"" + name + "\" removed." : "Couldn't remove \"" + name + "\".";
            if (removed) UpdatePresetReferences(name, null);
            ReloadImportedPresets();
        }

        // ---- RenoDX tab ------------------------------------------------------------------------

        private bool renoDxListBusy;
        private string renoDxListMessage;

        public string RenoDxListStatusText
        {
            get
            {
                if (renoDxListBusy) return "Downloading the RenoDX game list…";
                if (!string.IsNullOrEmpty(renoDxListMessage)) return renoDxListMessage;
                var catalog = plugin.RenoDx?.Catalog;
                if (catalog == null || catalog.Count == 0)
                    return "RenoDX game list: not downloaded yet. It loads the first time it is needed, or press Refresh list.";
                return "RenoDX game list: " + catalog.Count + " entries, updated " + catalog.FetchedUtc.ToLocalTime().ToString("g") + ".";
            }
        }

        public ICommand RefreshRenoDxListCommand => new RelayCommand(async () => await RefreshRenoDxListAsync());
        public ICommand OpenRenoDxFolderCommand => new RelayCommand(() => OpenFolder(plugin.RenoDx.StorageFolder, plugin.ResolveAddonsFolder()));

        private async System.Threading.Tasks.Task RefreshRenoDxListAsync()
        {
            if (renoDxListBusy) return;
            renoDxListBusy = true;
            renoDxListMessage = null;
            OnPropertyChanged(nameof(RenoDxListStatusText));
            try
            {
                string error = null;
                var ok = await System.Threading.Tasks.Task.Run(() => plugin.RenoDx.EnsureCatalog(true, out error)).ConfigureAwait(true);
                renoDxListMessage = error;
                if (!ok && string.IsNullOrEmpty(error)) renoDxListMessage = "Could not download the RenoDX game list.";
            }
            finally
            {
                renoDxListBusy = false;
                OnPropertyChanged(nameof(RenoDxListStatusText));
            }
        }

        // ---- DLSS 5 tab ------------------------------------------------------------------------

        public string Dlss5StatusText => plugin.Dlss5.DescribeState();

        public string DisplayDlss5RuntimeFolder => plugin.Dlss5.ResolveRuntimeFolder();

        public ICommand OpenDlss5FolderCommand => new RelayCommand(() => OpenFolder(plugin.Dlss5.StorageFolder));
        public ICommand OpenDlss5FeederFolderCommand => new RelayCommand(() =>
        {
            var folder = plugin.Dlss5.FeederStorageFolder;
            OpenFolder(Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder));
        });
        public ICommand OpenDlss5RuntimeFolderCommand => new RelayCommand(() =>
        {
            try { Directory.CreateDirectory(plugin.Dlss5.ResolveRuntimeFolder()); } catch { }
            OpenFolder(plugin.Dlss5.ResolveRuntimeFolder());
        });
        public ICommand BrowseDlss5RuntimeFolderCommand => new RelayCommand(() =>
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;
            Settings.Dlss5RuntimeFolderPath = selected;
            OnPropertyChanged(nameof(DisplayDlss5RuntimeFolder));
            OnPropertyChanged(nameof(Dlss5StatusText));
        });
        public ICommand ResetDlss5RuntimeFolderCommand => new RelayCommand(() =>
        {
            Settings.Dlss5RuntimeFolderPath = null;
            OnPropertyChanged(nameof(DisplayDlss5RuntimeFolder));
            OnPropertyChanged(nameof(Dlss5StatusText));
        });
        public ICommand OpenDlss5PageCommand => new RelayCommand(() =>
        {
            try { Process.Start(Dlss5Service.SourceUrl); } catch { }
        });

        // ---- DLSS 5 in the Downloads section ---------------------------------------------------

        public bool Dlss5AddonInstalled => plugin.Dlss5.HasAddon;
        public bool Dlss5FeederInstalled => plugin.Dlss5.HasFeeder;
        /// <summary>Either DLSS 5 download is present (shows the DLSS 5 tab in the settings).</summary>
        public bool Dlss5ComponentsInstalled => Dlss5AddonInstalled || Dlss5FeederInstalled;
        public string Dlss5FeederDescription => plugin.Dlss5.DescribeFeeder();
        public string Dlss5FeederInstalledDetail => (plugin.Dlss5.FeederTag ?? "downloaded") + " \u00B7 32-bit and 64-bit games \u00B7 used together with renodx-dlss5";

        public string Dlss5AddonDescription =>
            plugin.Dlss5.HasAddon
                ? "renodx-dlss5 add-on " + (plugin.Dlss5.InstalledTag ?? "") + " (64-bit games; needs the ReShade Add-on build). Installed per game in the game's settings."
                : "RenoDX renodx-dlss5 Neural Rendering add-on. It is closed source and shared in the RenoDX Discord (#DLSS5), so it is not downloaded here: import renodx-dlss5.addon64, or a folder / archive that has it (nvngx_dlssnr.dll is picked up from there too).";

        public bool Dlss5RuntimeComplete => !plugin.Dlss5.MissingRuntimeFiles().Any();
        public bool Dlss5NvidiaDownloaded => plugin.Dlss5.HasNvidiaPublishedFiles;

        // Installed components > DLSS 5
        public bool Dlss5RuntimePresent => plugin.Dlss5.PresentRuntimeFiles().Count > 0;
        public bool Dlss5RuntimeRemovable => plugin.Dlss5.IsDefaultRuntimeFolder;
        public bool NoInstalledDlss5 => !(Dlss5AddonInstalled || Dlss5FeederInstalled || Dlss5RuntimePresent);
        public string Dlss5InstalledDetail =>
            (plugin.Dlss5.InstalledTag ?? "imported") + " \u00B7 64-bit games";
        public string Dlss5RuntimeInstalledDetail =>
            string.Join(", ", plugin.Dlss5.PresentRuntimeFiles()) + " \u00B7 " + plugin.Dlss5.ResolveRuntimeFolder();

        public ICommand RemoveDlss5AddonCommand => CreateRemoveCommand(
            "renodx-dlss5 add-on", () => Dlss5AddonInstalled, () => plugin.Dlss5.RemoveStoredAddon());
        public ICommand RemoveDlss5FeederCommand => CreateRemoveCommand(
            "DLSS5-Feeder", () => Dlss5FeederInstalled, () => plugin.Dlss5.RemoveStoredFeeder());
        public ICommand RemoveDlss5RuntimeCommand => CreateRemoveCommand(
            "NVIDIA runtime DLLs", () => Dlss5RuntimePresent && Dlss5RuntimeRemovable, () => plugin.Dlss5.RemoveRuntimeFiles());

        public string Dlss5RuntimeDescription
        {
            get
            {
                var svc = plugin.Dlss5;
                var parts = Dlss5Service.AllRuntimeFiles.Select(n =>
                    n + (svc.HasRuntimeFile(n) ? " \u2713" : (n == Dlss5Service.OptionalRuntimeFile ? " (optional, missing)" : " (missing)")));
                return "NVIDIA runtime DLLs: " + string.Join("   ", parts) +
                       ". Download gets nvngx_dlss.dll and nvngx_dlssg.dll from NVIDIA's DLSS repository on GitHub (NVIDIA RTX SDKs license). " +
                       "nvngx_dlssnr.dll is not published there: it usually ships with the renodx-dlss5 add-on (importing the add-on from a folder / archive picks it up), or use From folder / From archive here.";
            }
        }

        private void RefreshDlss5Downloads()
        {
            OnPropertyChanged(nameof(Dlss5AddonInstalled));
            OnPropertyChanged(nameof(Dlss5FeederInstalled));
            OnPropertyChanged(nameof(Dlss5ComponentsInstalled));
            OnPropertyChanged(nameof(Dlss5FeederDescription));
            OnPropertyChanged(nameof(Dlss5FeederInstalledDetail));
            OnPropertyChanged(nameof(Dlss5AddonDescription));
            OnPropertyChanged(nameof(Dlss5RuntimeComplete));
            OnPropertyChanged(nameof(Dlss5NvidiaDownloaded));
            OnPropertyChanged(nameof(Dlss5RuntimePresent));
            OnPropertyChanged(nameof(Dlss5RuntimeRemovable));
            OnPropertyChanged(nameof(NoInstalledDlss5));
            OnPropertyChanged(nameof(Dlss5InstalledDetail));
            OnPropertyChanged(nameof(Dlss5RuntimeInstalledDetail));
            OnPropertyChanged(nameof(Dlss5RuntimeDescription));
            OnPropertyChanged(nameof(Dlss5StatusText));
        }

        public ICommand DownloadDlss5FeederCommand => new RelayCommand(async () =>
        {
            if (ActionBusy) return;
            await RunActionAsync(async (status, progress) =>
            {
                status("Checking the DLSS5-Feeder releases on GitHub\u2026");
                var result = await plugin.Dlss5.EnsureFeederDownloadedAsync(true).ConfigureAwait(true);
                return result.Message;
            });
        });

        public ICommand OpenDlss5FeederPageCommand => new RelayCommand(() =>
        {
            try { Process.Start(Dlss5Service.FeederReleasesUrl); } catch { }
        });

        /// <summary>One import button: the add-on file itself (renodx-dlss5*.addon64) or an archive that has it.</summary>
        public ICommand ImportDlss5AddonCommand => new RelayCommand(async () =>
        {
            if (ActionBusy) return;
            var selected = plugin.PlayniteApi.Dialogs.SelectFile(
                "renodx-dlss5 add-on or archive|*.addon64;*.zip;*.7z;*.rar;*.tar;*.gz;*.xz|All files|*.*");
            if (string.IsNullOrEmpty(selected)) return;
            var isAddon = string.Equals(Path.GetExtension(selected), ".addon64", StringComparison.OrdinalIgnoreCase);
            await RunActionAsync(async (status, progress) =>
            {
                status(isAddon ? "Importing the renodx-dlss5 add-on\u2026" : "Looking for the renodx-dlss5 add-on in the archive\u2026");
                return await Task.Run(() => isAddon
                    ? plugin.Dlss5.ImportAddonFile(selected)
                    : plugin.Dlss5.ImportAddonFromArchive(selected)).ConfigureAwait(true);
            });
        });

        public ICommand DownloadDlss5NvidiaCommand => new RelayCommand(async () => await RunActionAsync(async (status, progress) =>
            await Task.Run(() => plugin.Dlss5.DownloadNvidiaRuntime(status, progress)).ConfigureAwait(true)));

        /// <summary>One import button: an NVIDIA runtime DLL (its folder's runtime DLLs are taken together) or an archive that has them.</summary>
        public ICommand ImportDlss5RuntimeCommand => new RelayCommand(async () =>
        {
            if (ActionBusy) return;
            var selected = plugin.PlayniteApi.Dialogs.SelectFile(
                "NVIDIA runtime DLL or archive|nvngx_*.dll;*.zip;*.7z;*.rar;*.tar;*.gz;*.xz|All files|*.*");
            if (string.IsNullOrEmpty(selected)) return;
            var isDll = string.Equals(Path.GetExtension(selected), ".dll", StringComparison.OrdinalIgnoreCase);
            await RunActionAsync(async (status, progress) =>
            {
                status(isDll ? "Importing NVIDIA runtime files\u2026" : "Looking for NVIDIA runtime files in the archive\u2026");
                // A picked DLL brings the other nvngx_*.dll files that sit in the same folder (no subfolders).
                return await Task.Run(() => isDll
                    ? plugin.Dlss5.ImportRuntimeFiles(Path.GetDirectoryName(selected), 0)
                    : plugin.Dlss5.ImportRuntimeFromArchive(selected)).ConfigureAwait(true);
            });
        });

        public IPlayniteAPI GetPlayniteApi() => plugin.PlayniteApi;
        internal ReShadeInjectorPlugin Plugin => plugin;

        public void RefreshFolderStatusPublic() => RefreshFolderStatus();
        public void RefreshAddonsScanPublic() => RefreshAddonsScan();

        private void BrowseShadersFolder()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;
            Settings.ShadersFolderPath = selected;
            RefreshFolderStatus();
        }

        private void BrowseTexturesFolder()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;
            Settings.TexturesFolderPath = selected;
        }

        private void BrowseReshadeFolder()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;

            Settings.ReshadeFolderPath = selected;
            // Keep the add-on build as a subfolder of the standard install.
            Settings.ReshadeAddonFolderPath = Path.Combine(selected, "ReShade Addon");
            OnPropertyChanged(nameof(DisplayReshadeFolderPath));
            OnPropertyChanged(nameof(EffectiveAddonFolderPath));
            RefreshFolderStatus();
        }

        private void BrowseReshadeAddonFolder()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;

            Settings.ReshadeAddonFolderPath = selected;
            OnPropertyChanged(nameof(EffectiveAddonFolderPath));
            RefreshFolderStatus();
        }

        private void BrowseAddonsFolder()
        {
            var selected = plugin.PlayniteApi.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(selected)) return;

            Settings.AddonsFolderPath = selected;
            RefreshAddonsScan();
        }

        private void RefreshFolderStatus()
        {
            // Drop saved paths whose directories were deleted so the UI does not keep showing them.
            if (!string.IsNullOrWhiteSpace(Settings.ReshadeFolderPath) &&
                !Directory.Exists(Settings.ReshadeFolderPath))
            {
                Settings.ReshadeFolderPath = string.Empty;
                Settings.ReshadeAddonFolderPath = string.Empty;
            }

            OnPropertyChanged(nameof(DisplayReshadeFolderPath));
            OnPropertyChanged(nameof(EffectiveAddonFolderPath));
            OnPropertyChanged(nameof(DisplayShadersFolderPath));
            OnPropertyChanged(nameof(DisplayTexturesFolderPath));

            // Always resolve (empty path → plugin default under user data). This way a build
            // installed into the default location shows as installed even before the path is
            // written back into settings, and after the user clears the path field.
            string standardError = null;
            string addonError = null;
            var standardPath = plugin.ResolveReshadeFolder(false);
            var addonPath = plugin.ResolveReshadeFolder(true);

            var standardOk = !string.IsNullOrEmpty(standardPath) &&
                             Directory.Exists(standardPath) &&
                             ReshadeLocalSource.TryValidate(standardPath, out standardError);
            if (!standardOk && standardError == null)
                standardError = "no folder selected";

            var addonOk = !string.IsNullOrEmpty(addonPath) &&
                          Directory.Exists(addonPath) &&
                          ReshadeLocalSource.TryValidate(addonPath, out addonError);

            StandardBuildInstalled = standardOk;
            AddonBuildInstalled = addonOk;
            InstallOrUpdateButtonText = (standardOk || addonOk) ? "Update" : "Install";
            FolderStatusText =
                (standardOk ? "ReShade: installed." : "ReShade: not installed.") + " " +
                (addonOk ? "ReShade Addon: installed." : "ReShade Addon: not installed.");
            RefreshManagedPackageStatus();
        }

        private void RefreshManagedPackageStatus()
        {
            CShadeInstalled = plugin.IsShaderPackageInstalled("CShade");
            IMMERSEInstalled = plugin.IsShaderPackageInstalled("iMMERSE");
            ZenteonFXInstalled = plugin.IsShaderPackageInstalled("ZenteonFX");
            LumeniteFXInstalled = plugin.IsShaderPackageInstalled("LumeniteFX");
            CrtRoyaleInstalled = plugin.IsShaderPackageInstalled("CRT-Royale");
            RestAddonInstalled = plugin.IsAddonPackageInstalled("REST");
            ShaderTogglerInstalled = plugin.IsAddonPackageInstalled("ShaderToggler");

            ImportedShaders.Clear();
            foreach (var item in plugin.ListImportedShaders()) ImportedShaders.Add(item);
            ImportedAddons.Clear();
            foreach (var item in plugin.ListImportedAddons()) ImportedAddons.Add(item);

            HasInstalledComponents = ImportedShaders.Count > 0 || ImportedAddons.Count > 0 || StandardBuildInstalled || AddonBuildInstalled ||
                CShadeInstalled || IMMERSEInstalled || ZenteonFXInstalled || LumeniteFXInstalled || CrtRoyaleInstalled ||
                RestAddonInstalled || ShaderTogglerInstalled || plugin.Dlss5.HasAddon || plugin.Dlss5.HasFeeder || plugin.Dlss5.PresentRuntimeFiles().Count > 0;
            OnPropertyChanged(nameof(NoInstalledBuilds));
            OnPropertyChanged(nameof(NoInstalledShaders));
            OnPropertyChanged(nameof(NoInstalledAddons));
            RefreshDlss5Downloads();
            CommandManager.InvalidateRequerySuggested();
        }

        private string GetShaderFolderStatus()
        {
            var shaderFolder = Settings.EffectiveShadersFolder();
            return shaderFolder != null
                ? "Shader effects found: " + shaderFolder + "."
                : "No shader effects found. Install a pack from Downloads or select a folder containing .fx files.";
        }

        /// <summary>The add-ons found in the add-ons folder, each with a tick: ticked ones go into every game (Settings.GlobalAddons).</summary>
        public ObservableCollection<AddonSelectionItem> GlobalAddonChoices { get; } =
            new ObservableCollection<AddonSelectionItem>();

        private bool loadingGlobalAddons;

        private void RefreshAddonsScan()
        {
            ScannedAddons.Clear();
            loadingGlobalAddons = true;
            try
            {
                GlobalAddonChoices.Clear();

                // Same folder the games use: the chosen one, else the default under the plugin's data folder.
                var folder = string.IsNullOrWhiteSpace(Settings.AddonsFolderPath) ? plugin.DefaultAddonsFolder : Settings.AddonsFolderPath;
                if (!Directory.Exists(folder))
                {
                    AddonsStatusText = string.IsNullOrWhiteSpace(Settings.AddonsFolderPath)
                        ? "Add-ons are optional. Download one under Downloads > Add-ons or choose a folder with your own."
                        : "Saved add-on folder not found (optional). Browse to choose another folder.";
                    return;
                }

                var found = ReshadeAddonScanner.Scan(folder);
                var ticked = new HashSet<string>(Settings.GlobalAddons ?? new ObservableCollection<string>(), StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in found)
                {
                    ScannedAddons.Add(a);
                    if (!seen.Add(a.FileName)) continue;
                    GlobalAddonChoices.Add(new AddonSelectionItem
                    {
                        Info = a,
                        IsSelected = ticked.Contains(a.FileName),
                        Changed = OnGlobalAddonToggled
                    });
                }

                AddonsStatusText = found.Count == 0
                    ? "Folder is valid but no .addon32 / .addon64 / .addon files were found."
                    : $"Found {found.Count} add-on(s). Tick the ones every game should get; a game can opt out, and can tick more of its own.";
            }
            finally
            {
                loadingGlobalAddons = false;
            }
        }

        private void OnGlobalAddonToggled(AddonSelectionItem item)
        {
            if (loadingGlobalAddons || item?.Info == null) return;
            var list = Settings.GlobalAddons;
            var existing = list.FirstOrDefault(n => string.Equals(n, item.Info.FileName, StringComparison.OrdinalIgnoreCase));
            if (item.IsSelected && existing == null) list.Add(item.Info.FileName);
            else if (!item.IsSelected && existing != null) list.Remove(existing);
        }

        public void BeginEdit()
        {
            editingBackup = Settings.Clone();
            // Packs can be installed/removed behind our back (or by an older run), so re-check on open.
            RefreshFolderStatus();
            RefreshAddonsScan();
        }

        public void CancelEdit()
        {
            if (editingBackup != null)
            {
                Settings.CopyFrom(editingBackup);
                OnPropertyChanged(nameof(SelectedAutomaticUpdate));
                OnPropertyChanged(nameof(SelectedDefaultBuild));
                RefreshFolderStatus();
                RefreshAddonsScan();
            }
        }

        public void EndEdit()
        {
            plugin.SavePluginSettings(Settings);
            plugin.ApplyGlobalHotkeysToInjectedGames();
            plugin.Presets.ApplyAutomaticToInjectedGames();
            // The global add-on list may have changed: copy / remove the files in every injected game.
            Task.Run(() => plugin.SyncAddonsForInjectedGames());
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();

            if (!string.IsNullOrEmpty(Settings.ReshadeFolderPath) &&
                !ReshadeLocalSource.TryValidate(Settings.ReshadeFolderPath, out var error))
            {
                errors.Add(error);
            }

            RefreshFolderStatus();
            RefreshAddonsScan();
            return errors.Count == 0;
        }
    }
}
