using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    // DLSS 5 part of the per-game panel: renodx-dlss5 on its own (64-bit games with DLSS) or through the DLSS5-Feeder (32-bit games, games without DLSS).
    public partial class GameSettingsViewModel
    {
        private string dlss5StatusText = "DLSS 5 needs ReShade (add-on build). Installing it here sets that up first.";
        public string Dlss5StatusText { get => dlss5StatusText; set => SetValue(ref dlss5StatusText, value); }

        private bool dlss5Installed;
        /// <summary>DLSS 5 is installed in this game (shows Remove).</summary>
        public bool Dlss5Installed { get => dlss5Installed; set => SetValue(ref dlss5Installed, value); }
        private bool dlss5ShowInstall = true;
        /// <summary>Shows Install and the route box: DLSS 5 is not installed yet, or the game still has the old AIO files.</summary>
        public bool Dlss5ShowInstall { get => dlss5ShowInstall; set => SetValue(ref dlss5ShowInstall, value); }

        public ICommand InstallDlss5Command => new RelayCommand(async () => await InstallDlss5NowAsync());

        public string[] Dlss5RouteOptions => Dlss5Service.RouteOptions;
        private string dlss5RouteChoice = Dlss5Service.RouteAuto;
        /// <summary>Auto picks the route per game; the other two force one. Not saved: Auto is what it is for every session.</summary>
        public string Dlss5RouteChoice { get => dlss5RouteChoice; set => SetValue(ref dlss5RouteChoice, value ?? Dlss5Service.RouteAuto); }
        public ICommand OpenDlss5FeederPageCommand => new RelayCommand(() =>
        {
            try { Process.Start(Dlss5Service.FeederReleasesUrl); }
            catch (Exception ex) { StatusText = "Couldn't open the page: " + ex.Message; }
        });
        public ICommand RemoveDlss5Command => new RelayCommand(RemoveDlss5);
        public ICommand OpenDlss5PageCommand => new RelayCommand(() =>
        {
            try { Process.Start(Dlss5Service.SourceUrl); }
            catch (Exception ex) { StatusText = "Couldn't open the page: " + ex.Message; }
        });
        public ICommand OpenDlss5RuntimeFolderCommand => new RelayCommand(() =>
        {
            try
            {
                var folder = plugin.Dlss5.ResolveRuntimeFolder();
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex) { StatusText = "Couldn't open the folder: " + ex.Message; }
        });

        /// <summary>Shows whether DLSS 5 is in this game and what is still missing. No network.</summary>
        internal void RefreshDlss5Status()
        {
            try
            {
                var cfg = ReshadeConfig;
                var installedNow = cfg != null && cfg.Enabled && cfg.Dlss5Enabled;
                Dlss5Installed = installedNow;
                // An old AIO install still needs the Install button (it migrates it); everything else is installed once and updated at game start.
                Dlss5ShowInstall = !installedNow || Dlss5Service.IsLegacyInstall(cfg);
                if (cfg != null && cfg.Enabled && cfg.Dlss5Enabled)
                {
                    var feeder = Dlss5Service.IsFeederRoute(cfg);
                    var text = "DLSS 5 is installed" + (feeder ? " through the Feeder" + (cfg.Dlss5Is32 ? " (32-bit, 64-bit helper in host64)" : string.Empty) : string.Empty) +
                               (string.IsNullOrEmpty(cfg.Dlss5Tag) ? "." : " (" + cfg.Dlss5Tag + (feeder && !string.IsNullOrEmpty(cfg.Dlss5FeederTag) ? ", Feeder " + cfg.Dlss5FeederTag : string.Empty) + ").");
                    if (Dlss5Service.IsLegacyInstall(cfg))
                        text = "This game still has the old DLSS5 ReShade AIO files. Press Install DLSS 5 to switch it to the renodx-dlss5 add-on (the old files are removed), or Remove DLSS 5.";
                    var dir = cfg.InjectedDirectory;
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && !Dlss5Service.IsLegacyInstall(cfg))
                    {
                        var runtimeDir = feeder && cfg.Dlss5Is32 ? Path.Combine(dir, Dlss5Service.HostFolderName) : dir;
                        var missing = Dlss5Service.RequiredRuntimeFiles.Where(n => !File.Exists(Path.Combine(runtimeDir, n))).ToList();
                        if (missing.Count > 0)
                            text += " Still missing the NVIDIA runtime files " + string.Join(", ", missing) +
                                    ": put them in the runtime folder (button below) and start the game: they are copied in at launch.";
                    }
                    var conflicts = plugin.Dlss5.FindConflictingAddons(cfg);
                    if (conflicts.Count > 0)
                    {
                        var managed = conflicts.Where(c => cfg.InjectedAddons != null &&
                            cfg.InjectedAddons.Any(n => string.Equals(n, Path.GetFileName(c), StringComparison.OrdinalIgnoreCase))).ToList();
                        text += " Another DLSS add-on is loaded in this game: " + string.Join(", ", conflicts) +
                                " (a second tab in ReShade's overlay; two DLSS add-ons fight over the same frames, and renodx-dlss replaces the Feeder). " +
                                (managed.Count > 0
                                    ? "ReShade Manager copied it from the Add-ons list: untick it for this game (or in the global add-ons), then restart the game."
                                    : "It is a loose file in the game folder: delete or rename it, then restart the game.");
                    }
                    Dlss5StatusText = text;
                    return;
                }

                Dlss5StatusText = cfg != null && cfg.Enabled
                    ? "DLSS 5 is not installed for this game."
                    : "DLSS 5 needs ReShade (add-on build). Installing it here sets that up first.";
            }
            catch (Exception ex)
            {
                Dlss5StatusText = "Could not check DLSS 5: " + ex.Message;
            }
        }

        internal async Task InstallDlss5NowAsync()
        {
            if (SelectedGame == null || Busy) return;

            try
            {
                // Checked first so ReShade is not set up for a game that cannot get DLSS 5 anyway.
                if (!plugin.Dlss5.HasAddon)
                {
                    StatusText = "The renodx-dlss5 add-on is not imported yet. Import renodx-dlss5.addon64 (or an archive that has it) under Downloads > DLSS 5 in the ReShade Manager settings, then press Install / update again.";
                    return;
                }
                var is32 = plugin.Dlss5.Is32Bit(ReshadeConfig, LastDetectedArch);
                string routeReason;
                var feeder = plugin.Dlss5.ShouldUseFeeder(Dlss5RouteChoice, is32, ReshadeConfig, SelectedGame.InstallDirectory, out routeReason);
                if (is32 && !feeder)
                {
                    StatusText = "The renodx-dlss5 add-on is 64-bit only, and this game is 32-bit. Set the route to Auto or \"" + Dlss5Service.RouteFeeder + "\": the Feeder runs the add-on in a 64-bit helper next to the game.";
                    return;
                }

                var cfg = ReshadeConfig;
                if (cfg == null || !cfg.Enabled)
                {
                    if (IsEmulatorGame)
                    {
                        StatusText = "DLSS 5 is not installed for emulated games (the emulator folder is shared by every game).";
                        return;
                    }

                    // The add-on only loads in the add-on build, so this game uses it from now on.
                    StatusText = "Setting up ReShade (add-on build) for this game first…";
                    if (!await plugin.Dlss5.EnsureAddonBuildAsync(msg => StatusText = msg).ConfigureAwait(true))
                    {
                        StatusText = "DLSS 5 needs the ReShade add-on build, which could not be installed.";
                        return;
                    }
                    if (!string.Equals(ReshadeConfig?.PreferredBuild, "addon", StringComparison.OrdinalIgnoreCase))
                        SelectedBuildPreference = "ReShade Addon";

                    await InjectAsync();
                    cfg = ReshadeConfig;
                    if (cfg == null || !cfg.Enabled)
                    {
                        RefreshDlss5Status();
                        return; // InjectAsync already said why in the status line
                    }
                }

                Busy = true;
                if (feeder)
                {
                    StatusText = "Getting the DLSS5-Feeder from its GitHub releases…";
                    var feederResult = await plugin.Dlss5.EnsureFeederDownloadedAsync(false).ConfigureAwait(true);
                    if (!feederResult.Success)
                    {
                        StatusText = feederResult.Message;
                        return;
                    }
                }

                var problem = plugin.Dlss5.CheckGame(cfg, LastDetectedArch);
                if (problem != null)
                {
                    StatusText = problem;
                    return;
                }

                // The add-on only loads in the add-on build of ReShade; switching builds means a fresh inject, so do not do it silently.
                if (!plugin.Dlss5.UsesAddonBuild(cfg))
                {
                    StatusText = "This game uses the standard ReShade build. Switch it to \"ReShade Addon\" in the game's ReShade build section and inject again, then install DLSS 5.";
                    return;
                }

                string note = null;
                if (feeder)
                {
                    cfg.Dlss5Is32 = is32;
                    problem = await Task.Run(() => plugin.Dlss5.CopyFeederIntoGame(cfg, out note)).ConfigureAwait(true);
                }
                else
                    problem = await Task.Run(() => plugin.Dlss5.CopyIntoGame(cfg, out note)).ConfigureAwait(true);
                if (problem != null)
                {
                    StatusText = problem;
                    return;
                }

                if (feeder)
                {
                    var presetProblem = plugin.Dlss5.ApplyFeederPreset(SelectedGame, cfg);
                    if (presetProblem != null) note = (string.IsNullOrEmpty(note) ? string.Empty : note + " ") + presetProblem;
                }

                plugin.ConfigStore.Save(SelectedGame.Id, cfg);
                StatusText = feeder
                    ? "DLSS 5 is installed through the Feeder (" + routeReason + "; " + (cfg.Dlss5Tag ?? "renodx-dlss5") + ", Feeder " + (cfg.Dlss5FeederTag ?? "?") + "). " +
                      "Start the game: line 1 of dlss5-feed.log (next to the exe" + (is32 ? ", and host64\\dlss5-feed-host.log" : string.Empty) + ") names the Feeder version, and Alt+C opens its menu. " +
                      "Turn the game's own DLSS / antialiasing off. Direct3D 9 games need dgVoodoo2 in front of them first." +
                      (string.IsNullOrEmpty(note) ? string.Empty : " " + note)
                    : "DLSS 5 is installed with renodx-dlss5 alone (" + routeReason + "; " + (cfg.Dlss5Tag ?? "renodx-dlss5") + "). " +
                      "Start the game, open ReShade (Home) and look under Add-ons for the DLSS 5 / Neural Rendering section: " +
                      "it needs a game that has DLSS itself (Direct3D 12); the add-on's status shows \"waiting\" until it gets frames. " +
                      "If it stays on \"waiting\" (a DirectX 11 game, or no DLSS in the game), set the route to \"" + Dlss5Service.RouteFeeder + "\" and install again." +
                      (string.IsNullOrEmpty(note) ? string.Empty : " " + note);
                RefreshDlss5Status();
            }
            catch (Exception ex)
            {
                StatusText = "Couldn't install DLSS 5: " + ex.Message;
            }
            finally
            {
                Busy = false;
            }
        }

        private void RemoveDlss5()
        {
            if (SelectedGame == null || ReshadeConfig == null) return;
            StatusText = plugin.Dlss5.RemoveFromGame(SelectedGame, ReshadeConfig);
            RefreshDlss5Status();
        }
    }
}
