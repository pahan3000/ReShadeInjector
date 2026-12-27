using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Playnite.SDK;
using Playnite.SDK.Models;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    // RenoDX (HDR) and preset download parts of the per-game panel.
    public partial class GameSettingsViewModel
    {
        private static readonly ILogger renoDxLogger = LogManager.GetLogger();

        /// <summary>Set by the library-wide setup: install RenoDX even when the global automatic switch is off.</summary>
        internal bool ForceRenoDx { get; set; }

        /// <summary>The RenoDX add-on found for this inject; added to the add-on list right before injecting.</summary>
        private ReshadeAddonInfo pendingRenoDxAddon;
        private RenoDxResult pendingRenoDxResult;

        private string renoDxStatusText = "RenoDX is looked up when ReShade is injected.";
        public string RenoDxStatusText { get => renoDxStatusText; set => SetValue(ref renoDxStatusText, value); }

        private string renoDxPageUrl;
        /// <summary>Nexus Mods page (or thread) of the matched RenoDX mod, when there is one.</summary>
        public string RenoDxPageUrl
        {
            get => renoDxPageUrl;
            set
            {
                if (SetValue(ref renoDxPageUrl, value)) OnPropertyChanged(nameof(HasRenoDxPage));
            }
        }

        public bool HasRenoDxPage => !string.IsNullOrEmpty(renoDxPageUrl);

        public ICommand EditReshadePresetCommand => new RelayCommand(EditGamePreset);
        public ICommand ImportLibraryPresetsCommand => new RelayCommand(async () => await ImportLibraryPresetsAsync());
        public ICommand OpenRenoDxPageCommand => new RelayCommand(() =>
        {
            Uri uri;
            if (Uri.TryCreate(RenoDxPageUrl, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps)
            {
                try { System.Diagnostics.Process.Start(uri.AbsoluteUri); }
                catch (Exception ex) { StatusText = "Couldn't open the page: " + ex.Message; }
            }
        });

        public bool AutoRenoDxForThisGame
        {
            get => ReshadeConfig == null || !ReshadeConfig.DisableAutoRenoDx;
            set
            {
                if (ReshadeConfig == null) ReshadeConfig = new ReshadeGameConfig();
                ReshadeConfig.DisableAutoRenoDx = !value;
                if (SelectedGame != null)
                {
                    try { plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig); }
                    catch { }
                }
                OnPropertyChanged(nameof(AutoRenoDxForThisGame));
            }
        }

        public ICommand InstallRenoDxCommand => new RelayCommand(async () => await InstallRenoDxNowAsync());
        public ICommand RemoveRenoDxCommand => new RelayCommand(RemoveRenoDx);

        /// <summary>Shows what RenoDX has for this game (name match only, no download). Called when the panel opens.</summary>
        internal void RefreshRenoDxStatus()
        {
            try
            {
                var cfg = ReshadeConfig;
                if (cfg != null && cfg.Enabled && !string.IsNullOrEmpty(cfg.RenoDxAddonFile))
                {
                    RenoDxStatusText = "RenoDX is installed (" + cfg.RenoDxAddonFile + ")" +
                                       (string.IsNullOrEmpty(cfg.RenoDxEntryName) ? "." : " for \"" + cfg.RenoDxEntryName + "\".");
                    return;
                }

                if (plugin.RenoDx.Catalog.Count == 0)
                {
                    RenoDxStatusText = "RenoDX list not loaded yet. It is downloaded the first time it is needed.";
                    return;
                }

                var result = plugin.RenoDx.Evaluate(SelectedGame?.Name, LastDetectedArch, LastDetectedApi);
                RenoDxStatusText = result.Message;
                RenoDxPageUrl = result.PageUrl;
            }
            catch (Exception ex)
            {
                RenoDxStatusText = "Could not check RenoDX: " + ex.Message;
            }
        }

        private ReshadeApiVersion LastDetectedApi => detectedApiValue;

        /// <summary>
        /// Called by the inject flow before the add-on list is read: finds and downloads the matching RenoDX add-on
        /// (and the ReShade add-on build it needs). Leaves <see cref="pendingRenoDxAddon"/> null when nothing applies.
        /// </summary>
        private async Task PrepareRenoDxForInjectAsync(GameArchitecture arch, ReshadeApiVersion api)
        {
            pendingRenoDxAddon = null;
            pendingRenoDxResult = null;
            try
            {
                var settings = plugin.Settings.Settings;
                if (ReshadeConfig?.DisableAutoRenoDx == true) return;
                if (!settings.AutoRenoDx && !ForceRenoDx) return;
                if (SelectedGame == null) return;

                StatusText = "Looking for a RenoDX mod for this game…";
                var result = await plugin.RenoDx.PrepareAsync(SelectedGame.Name, arch, api, false).ConfigureAwait(true);
                RenoDxStatusText = result.Message ?? RenoDxStatusText;
                RenoDxPageUrl = result.PageUrl;
                if (result.State != RenoDxState.Ready) return;

                StatusText = "RenoDX found — making sure the ReShade add-on build is installed…";
                if (!await plugin.RenoDx.EnsureAddonBuildAsync(msg => StatusText = msg).ConfigureAwait(true))
                {
                    RenoDxStatusText = "RenoDX needs the ReShade add-on build (6.8.0 or newer), which could not be installed.";
                    return;
                }

                // RenoDX only loads in the add-on build, so this game uses it from now on.
                if (!string.Equals(ReshadeConfig?.PreferredBuild, "addon", StringComparison.OrdinalIgnoreCase))
                    SelectedBuildPreference = "ReShade Addon";

                pendingRenoDxResult = result;
                pendingRenoDxAddon = new ReshadeAddonInfo
                {
                    FileName = result.FileName,
                    FullPath = result.StoredPath,
                    ArchitectureBits = result.FileName.EndsWith(".addon32", StringComparison.OrdinalIgnoreCase) ? 32
                        : result.FileName.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase) ? 64 : 0
                };

                // The add-ons folder must be set for the add-on list (and later repairs) to see the file.
                if (string.IsNullOrWhiteSpace(settings.AddonsFolderPath))
                {
                    settings.AddonsFolderPath = plugin.ResolveAddonsFolder();
                    plugin.SavePluginSettings(settings);
                }
            }
            catch (Exception ex)
            {
                pendingRenoDxAddon = null;
                pendingRenoDxResult = null;
                RenoDxStatusText = "RenoDX was skipped: " + ex.Message;
            }
        }

        /// <summary>Adds the prepared RenoDX add-on to the list that is about to be injected.</summary>
        private void AddPendingRenoDx(List<ReshadeAddonInfo> selected)
        {
            if (pendingRenoDxAddon == null) return;
            if (selected.Any(a => string.Equals(a.FileName, pendingRenoDxAddon.FileName, StringComparison.OrdinalIgnoreCase))) return;
            selected.Add(pendingRenoDxAddon);
        }

        /// <summary>Records the RenoDX fields on the config the inject just produced.</summary>
        private void ApplyRenoDxToNewConfig(ReshadeGameConfig cfg)
        {
            cfg.PreferredBuild = ReshadeConfig?.PreferredBuild ?? "default";
            // The add-on choices belong to the game, not to one inject.
            cfg.SelectedAddons = plugin.OwnAddonNames(ReshadeConfig);
            cfg.AddonSelectionSaved = true;
            cfg.UseGlobalAddons = ReshadeConfig?.UseGlobalAddons ?? true;
            cfg.DisableAutoRenoDx = ReshadeConfig?.DisableAutoRenoDx ?? false;
            cfg.LibraryPreset = ReshadeConfig?.LibraryPreset;
            cfg.KeepCurrentPreset = ReshadeConfig?.KeepCurrentPreset ?? false;
            // A re-inject must not copy the platform / global preset over the game's own tweaks again.
            cfg.AutoPresetSeeded = ReshadeConfig?.AutoPresetSeeded ?? false;
            cfg.AutoPresetName = ReshadeConfig?.AutoPresetName;
            ApplyChosenPreset(cfg);

            if (pendingRenoDxAddon != null && pendingRenoDxResult != null)
            {
                cfg.RenoDxAddonFile = pendingRenoDxAddon.FileName;
                cfg.RenoDxSourceUrl = pendingRenoDxResult.Url;
                cfg.RenoDxEntryName = pendingRenoDxResult.Entry?.Name;
            }
            else
            {
                // Keep what an earlier install recorded (the add-on is re-copied by the same inject when it was selected).
                cfg.RenoDxAddonFile = ReshadeConfig?.RenoDxAddonFile;
                cfg.RenoDxSourceUrl = ReshadeConfig?.RenoDxSourceUrl;
                cfg.RenoDxEntryName = ReshadeConfig?.RenoDxEntryName;
            }

            // DLSS 5: the old inject's cleanup removed its files, so they are put back from the local copy (no network).
            cfg.Dlss5Enabled = ReshadeConfig?.Dlss5Enabled ?? false;
            cfg.Dlss5Files = new List<string>(ReshadeConfig?.Dlss5Files ?? new List<string>());
            cfg.Dlss5Tag = ReshadeConfig?.Dlss5Tag;
            if (cfg.Dlss5Enabled) plugin.Dlss5.ReapplyAfterInject(cfg);
        }

        internal async Task InstallRenoDxNowAsync()
        {
            if (SelectedGame == null || Busy) return;
            Busy = true;
            try
            {
                var cfg = ReshadeConfig;
                if (cfg == null || !cfg.Enabled)
                {
                    Busy = false;
                    StatusText = "Injecting ReShade (and RenoDX) for this game…";
                    ForceRenoDx = true;
                    await InjectAsync();
                    RefreshRenoDxStatus();
                    return;
                }

                StatusText = "Installing RenoDX…";
                if (!await plugin.RenoDx.EnsureAddonBuildAsync(msg => StatusText = msg).ConfigureAwait(true))
                {
                    StatusText = "RenoDX needs the ReShade add-on build (6.8.0 or newer), which could not be installed.";
                    return;
                }

                var problem = await plugin.RenoDx.AddToInjectedGameAsync(SelectedGame, cfg).ConfigureAwait(true);
                StatusText = problem ?? "RenoDX is installed. Open the ReShade overlay in the game (Home key) to adjust it.";
                RefreshRenoDxStatus();
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't install RenoDX: " + ex.Message;
            }
            finally
            {
                Busy = false;
            }
        }

        private void RemoveRenoDx()
        {
            if (SelectedGame == null || ReshadeConfig == null) return;
            StatusText = plugin.RenoDx.RemoveFromGame(SelectedGame, ReshadeConfig);
            RefreshRenoDxStatus();
        }

        // ---- Imported presets ----------------------------------------------------------------------------

        private const string KeepCurrentPreset = "(keep current preset)";
        private const string AutomaticChoice = "(automatic: platform / global preset)";
        private bool loadingPresets;
        private string selectedLibraryPreset = AutomaticChoice;

        /// <summary>"(automatic ...)" is only offered before ReShade is injected; once injected the dropdown shows the game's real preset.</summary>
        private bool automaticListed = true;

        /// <summary>Text of the "keep what the game has" entry: "(keep current preset)" before injection, the game's own preset name after.</summary>
        private string keepCurrentLabel = KeepCurrentPreset;

        /// <summary>Presets imported in the global settings, plus two first entries: follow the platform / global preset, or leave the game's preset alone.</summary>
        public System.Collections.ObjectModel.ObservableCollection<string> LibraryPresets { get; } =
            new System.Collections.ObjectModel.ObservableCollection<string>();

        public string SelectedLibraryPreset
        {
            get => selectedLibraryPreset;
            set
            {
                if (loadingPresets || value == null || value == selectedLibraryPreset) return;
                selectedLibraryPreset = value;
                OnPropertyChanged(nameof(SelectedLibraryPreset));
                _ = ChoosePresetAsync(value);
            }
        }

        public string LibraryPresetHint
        {
            get
            {
                if (LibraryPresets.Count <= (automaticListed ? 2 : 1))
                    return "No presets imported yet. Import your ReShade presets in the settings (folders section, Presets tab), then pick one here.";

                var text = "Pick one of the presets you imported. It becomes this game's preset; the previous one is kept as a backup.";
                if (!automaticListed) return text;
                try
                {
                    var auto = SelectedGame == null ? null : plugin.Presets.PeekAutomatic(SelectedGame);
                    text += auto == null
                        ? " \"Automatic\" copies a platform rule's or the global preset from the settings into this game once; none applies to this game right now."
                        : " \"Automatic\" currently means a one-time copy of \"" + auto.Name + "\" (" + auto.Source + "); after that the game keeps its own preset.";
                }
                catch { }
                return text;
            }
        }

        /// <summary>Reloads the dropdown from the preset library and selects this game's choice.</summary>
        internal void RefreshLibraryPresets()
        {
            loadingPresets = true;
            try
            {
                var cfg = ReshadeConfig;
                var injected = cfg != null && cfg.Enabled;

                // A game that was injected by an older version still has "ReShadePreset.ini": give it the game's name.
                if (injected && SelectedGame != null && !cfg.IsEmulatorGame)
                    plugin.Presets.AdoptGameNamedPreset(SelectedGame, cfg, true);

                automaticListed = !injected;
                var library = plugin.Presets.ListLibrary();
                keepCurrentLabel = KeepCurrentPreset;
                if (injected && SelectedGame != null)
                {
                    // Once injected, the game's own preset is what the dropdown shows by default.
                    string own = null;
                    try
                    {
                        var target = cfg.IsEmulatorGame ? null : plugin.Presets.GetTargetPath(SelectedGame, cfg);
                        own = string.IsNullOrEmpty(target) ? SelectedGame.Name : Path.GetFileNameWithoutExtension(target);
                    }
                    catch { own = SelectedGame.Name; }
                    if (!string.IsNullOrWhiteSpace(own))
                        keepCurrentLabel = library.Contains(own) ? own + " (this game)" : own;
                }
                LibraryPresets.Clear();
                if (automaticListed) LibraryPresets.Add(AutomaticChoice);
                LibraryPresets.Add(keepCurrentLabel);
                foreach (var name in library) LibraryPresets.Add(name);

                var chosen = cfg?.LibraryPreset;
                if (!string.IsNullOrEmpty(chosen) && LibraryPresets.Contains(chosen)) selectedLibraryPreset = chosen;
                else if (injected) selectedLibraryPreset = keepCurrentLabel; // the game's own preset, not an imported one
                else if (cfg != null && cfg.KeepCurrentPreset) selectedLibraryPreset = keepCurrentLabel;
                else selectedLibraryPreset = AutomaticChoice;
                OnPropertyChanged(nameof(SelectedLibraryPreset));
                OnPropertyChanged(nameof(LibraryPresetHint));
            }
            catch (Exception ex)
            {
                renoDxLogger.Warn(ex, "ReShade Manager: could not list the imported presets");
            }
            finally
            {
                loadingPresets = false;
            }
        }

        /// <summary>
        /// "Import..." in the preset section: adds presets (.ini) or packs (.zip / .7z with presets, shaders, add-ons) to the preset
        /// library, then selects the preset for this game when exactly one was imported.
        /// </summary>
        private async Task ImportLibraryPresetsAsync()
        {
            if (SelectedGame == null || Busy) return;

            List<string> files;
            try { files = PlayniteApi.Dialogs.SelectFiles("ReShade presets and packs (.ini, .zip, .7z)|*.ini;*.zip;*.7z"); }
            catch (Exception ex) { StatusText = "Couldn't open the file picker: " + ex.Message; return; }
            if (files == null || files.Count == 0) return;

            Busy = true;
            try
            {
                StatusText = "Importing...";
                var names = new List<string>();
                var messages = new List<string>();
                var settings = plugin.Settings.Settings;

                foreach (var file in files)
                {
                    if (file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                    {
                        var one = await Task.Run(() => plugin.Presets.Import(file)).ConfigureAwait(true);
                        if (one.Success) names.AddRange(one.Files.Select(f => Path.GetFileNameWithoutExtension(f)));
                        else if (!string.IsNullOrEmpty(one.Message)) messages.Add(one.Message);
                    }
                    else
                    {
                        // An archive may hold presets, shaders, textures and add-ons: the shared importer skips duplicates and asks first.
                        var outcome = await PackImportUi.RunAsync(plugin, file, settings.EffectiveShadersFolder(),
                            () => settings.EffectiveTexturesFolder(), plugin.ResolveAddonsFolder(), true).ConfigureAwait(true);
                        names.AddRange(outcome.LibraryPresets.Select(f => Path.GetFileNameWithoutExtension(f)));
                        if (!string.IsNullOrEmpty(outcome.Summary)) messages.Add(outcome.Summary);
                    }
                }

                // A file still called "ReShadePreset" tells nobody what it is: ask for a real name.
                for (var i = 0; i < names.Count; i++)
                {
                    if (!names[i].StartsWith("ReShadePreset", StringComparison.OrdinalIgnoreCase)) continue;
                    var answer = PlayniteApi.Dialogs.SelectString("Give this preset a name:", "Name your preset", "My preset");
                    if (answer != null && answer.Result && !string.IsNullOrWhiteSpace(answer.SelectedString))
                    {
                        var final = plugin.Presets.Rename(names[i], answer.SelectedString.Trim());
                        if (final != null) names[i] = final;
                    }
                }

                RefreshLibraryPresets();
                ReloadAvailableAddons(); // a pack may have brought add-ons too

                var summary = string.Join(" ", messages.Where(m => !string.IsNullOrEmpty(m)));
                if (names.Count == 1 && LibraryPresets.Contains(names[0]))
                {
                    SelectedLibraryPreset = names[0]; // makes it this game's preset (applied now when ReShade is injected)
                    StatusText = ("Imported \"" + names[0] + "\" and set it as this game's preset. " + summary).Trim();
                }
                else
                {
                    StatusText = (names.Count + " preset" + (names.Count == 1 ? "" : "s") + " imported. Pick one from the list. " + summary).Trim();
                }
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't import: " + ex.Message;
            }
            finally
            {
                Busy = false;
            }
        }

        /// <summary>Opens the editor on the preset this game really uses (or on the chosen imported preset if ReShade is not in the game yet).</summary>
        private void EditGamePreset()
        {
            if (SelectedGame == null) return;
            var presets = plugin.Presets;
            var cfg = ReshadeConfig;
            string path = null;
            string editedLibraryName = null;
            var title = "Edit preset — " + SelectedGame.Name;

            if (cfg != null && cfg.Enabled)
            {
                plugin.PrepareAutomaticPreset(SelectedGame, cfg);
                path = presets.GetTargetPath(SelectedGame, cfg);
                if ((path == null || !File.Exists(path)) && !string.IsNullOrEmpty(cfg.LibraryPreset))
                {
                    // The game has no preset file yet: start it from the chosen imported preset.
                    var source = presets.PathFor(cfg.LibraryPreset);
                    if (presets.Apply(SelectedGame, cfg, source) == null) path = presets.GetTargetPath(SelectedGame, cfg);
                }
            }
            else if (selectedLibraryPreset == AutomaticChoice)
            {
                var auto = presets.PeekAutomatic(SelectedGame);
                if (auto != null)
                {
                    path = auto.Path;
                    editedLibraryName = auto.Name;
                    title = "Edit imported preset — " + auto.Name;
                }
            }
            else if (!string.IsNullOrEmpty(selectedLibraryPreset) && selectedLibraryPreset != keepCurrentLabel)
            {
                path = presets.PathFor(selectedLibraryPreset);
                editedLibraryName = selectedLibraryPreset;
                title = "Edit imported preset — " + selectedLibraryPreset;
            }

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                StatusText = "There is no preset to edit yet. Pick an imported preset in the dropdown first.";
                return;
            }

            var shaderFolders = cfg != null && cfg.Enabled ? presets.GetShaderSearchFolders(cfg) : null;
            if (PresetEditor.Open(plugin, path, title, shaderFolders))
            {
                if (cfg != null && cfg.Enabled)
                {
                    StatusText = "Preset saved for this game only. It is used the next time the game starts (or press the reload key in ReShade).";
                }
                else
                {
                    var games = editedLibraryName == null ? 0 : presets.ReapplyToGames(editedLibraryName);
                    StatusText = "Imported preset saved" + (games > 0 ? " and updated in " + games + " game" + (games == 1 ? "" : "s") : "") + ".";
                }
            }
        }

        private async Task ChoosePresetAsync(string name)
        {
            try
            {
                if (SelectedGame == null) return;
                if (ReshadeConfig == null) ReshadeConfig = new ReshadeGameConfig();

                if (name == keepCurrentLabel)
                {
                    ReshadeConfig.LibraryPreset = null;
                    ReshadeConfig.KeepCurrentPreset = true;
                    plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig);
                    if (ReshadeConfig.Enabled && !ReshadeConfig.IsEmulatorGame)
                        plugin.Presets.ReleaseLibraryPresetPath(ReshadeConfig.InjectedDirectory,
                            plugin.Presets.OwnPresetFileName(SelectedGame, ReshadeConfig, ReshadeConfig.InjectedDirectory));
                    OnPropertyChanged(nameof(LibraryPresetHint));
                    StatusText = "This game keeps its current ReShade preset (no platform or global preset is applied).";
                    return;
                }

                if (name == AutomaticChoice)
                {
                    ReshadeConfig.LibraryPreset = null;
                    ReshadeConfig.KeepCurrentPreset = false;
                    ReshadeConfig.PresetFile = null; // a preset picked inside ReShade's overlay would otherwise keep winning
                    ReshadeConfig.AutoPresetSeeded = false; // copy the current platform / global preset into the game once more
                    plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig);

                    var auto = plugin.Presets.PeekAutomatic(SelectedGame);
                    if (ReshadeConfig.Enabled && !ReshadeConfig.IsEmulatorGame)
                    {
                        AutomaticPreset used;
                        plugin.Presets.ApplyAutomaticPresetPath(SelectedGame, ReshadeConfig, out used);
                    }
                    OnPropertyChanged(nameof(LibraryPresetHint));
                    StatusText = auto == null
                        ? "Automatic: no platform rule or global preset applies to this game right now."
                        : "Automatic: this game got its own copy of \"" + auto.Name + "\" (" + auto.Source + "). Changes you make stay in this game.";
                    return;
                }

                ReshadeConfig.LibraryPreset = name;
                ReshadeConfig.KeepCurrentPreset = false;
                plugin.ConfigStore.Save(SelectedGame.Id, ReshadeConfig);

                if (!ReshadeConfig.Enabled)
                {
                    StatusText = "Preset chosen. It is applied when ReShade is injected into this game.";
                    return;
                }

                var path = plugin.Presets.PathFor(name);
                var problem = plugin.Presets.Apply(SelectedGame, ReshadeConfig, path);
                if (problem != null) { StatusText = problem; return; }

                var missing = await Task.Run(() => plugin.Presets.FindMissingEffects(path)).ConfigureAwait(true);
                StatusText = "\"" + name + "\" is now this game's ReShade preset." + MissingShadersText(missing);
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't apply the preset: " + ex.Message;
            }
        }

        private static string MissingShadersText(List<string> missing)
        {
            if (missing == null || missing.Count == 0) return string.Empty;
            return " Missing shaders: " + string.Join(", ", missing.Take(6)) + (missing.Count > 6 ? " and " + (missing.Count - 6) + " more" : "") +
                   " — install the shader pack that has them.";
        }

        /// <summary>Applies the game's chosen preset to a config that was just injected.</summary>
        private void ApplyChosenPreset(ReshadeGameConfig cfg)
        {
            try
            {
                var name = cfg.LibraryPreset;
                if (SelectedGame == null) return;
                // The game's preset file is named after the game, not "ReShadePreset.ini".
                plugin.Presets.AdoptGameNamedPreset(SelectedGame, cfg, false); // the caller saves cfg
                if (string.IsNullOrEmpty(name))
                {
                    // No preset chosen for this game: follow the platform rule / global preset (emulated games get theirs at launch).
                    if (cfg.Enabled && !cfg.IsEmulatorGame && !cfg.KeepCurrentPreset)
                    {
                        AutomaticPreset used;
                        plugin.Presets.ApplyAutomaticPresetPath(SelectedGame, cfg, out used, false); // the caller saves cfg
                    }
                    return;
                }
                var path = plugin.Presets.PathFor(name);
                if (path == null || !File.Exists(path)) { cfg.LibraryPreset = null; return; }
                plugin.Presets.ApplyFile(SelectedGame, cfg, path);
            }
            catch (Exception ex)
            {
                renoDxLogger.Warn(ex, "ReShade Manager: could not apply the chosen preset after injecting");
            }
        }
    }
}
