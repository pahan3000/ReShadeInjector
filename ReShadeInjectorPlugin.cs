using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class ReShadeInjectorPlugin : GenericPlugin
    {
        public override Guid Id { get; } = Guid.Parse("a1b2c3d4-e5f6-7890-abcd-ef1234567890");

        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly ConcurrentDictionary<Guid, byte> autoInjectPending = new ConcurrentDictionary<Guid, byte>();

        /// <summary>Prevents the same key press from opening the game panel twice (PreProcessInput can fire more than once).</summary>
        private bool hotkeyHandling;
        private Window openGameWindow;
        private Guid openGameWindowGameId;
        private Window openSettingsWindow;
        private Grid topPanelIconRoot;
        private UIElement legacyTopPanelIcon;
        private UIElement modernTopPanelIcon;

        public ReShadeInjectorSettingsViewModel Settings { get; }
        public ReshadeGameConfigStore ConfigStore { get; }
        internal RenoDxService RenoDx { get; }
        internal Dlss5Service Dlss5 { get; }
        internal ReshadePresetService Presets { get; }

        public ReShadeInjectorPlugin(IPlayniteAPI api) : base(api)
        {
            Settings = new ReShadeInjectorSettingsViewModel(this);
            MigrateStandardBuildIntoDedicatedFolder();
            Settings.RefreshFolderStatusPublic();
            Settings.Settings.PropertyChanged += (sender, args) =>
            {
                if (args.PropertyName == nameof(ReShadeInjectorSettings.TopPanelIcon) ||
                    args.PropertyName == nameof(ReShadeInjectorSettings.ShowTopPanelIcon))
                    UpdateTopPanelIcon();
            };
            ConfigStore = new ReshadeGameConfigStore(GetPluginUserDataPath());
            RenoDx = new RenoDxService(this, GetPluginUserDataPath());
            Dlss5 = new Dlss5Service(this, GetPluginUserDataPath());
            Presets = new ReshadePresetService(this);
            ReshadeEmulatorSupport.Api = api;

            // plugin.Settings is assigned now, so folder resolution uses the saved paths.
            Settings.InitializeStatus();

            Properties = new GenericPluginProperties
            {
                HasSettings = true
            };
        }

        public override ISettings GetSettings(bool firstRunSettings) => Settings;

        public override UserControl GetSettingsView(bool firstRunSettings) => new ReShadeInjectorSettingsView();

        public override IEnumerable<TopPanelItem> GetTopPanelItems()
        {
            yield return new TopPanelItem
            {
                Icon = BuildTopPanelIcon(),
                Title = "ReShade Manager — manage ReShade for the selected game",
                Activated = () =>
                {
                    try
                    {
                        var game = PlayniteApi.MainView.SelectedGames?.FirstOrDefault();
                        if (game == null)
                        {
                            PlayniteApi.Dialogs.ShowMessage(
                                "Select a game in your library first, then click this icon to " +
                                "detect, inject, or remove ReShade for it.",
                                "ReShade Manager");
                            return;
                        }

                        OpenGameReshadeWindow(game);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "ReShade Manager: topbar icon action failed");
                        SafeShowError("Couldn't open the ReShade panel for the selected game.", ex);
                    }
                }
            };
        }

        private FrameworkElement BuildTopPanelIcon()
        {
            if (topPanelIconRoot != null)
                return topPanelIconRoot;

            topPanelIconRoot = new Grid { Width = 24, Height = 24 };
            legacyTopPanelIcon = CreateLegacyTopPanelIcon();
            modernTopPanelIcon = CreateModernTopPanelIcon();
            topPanelIconRoot.Children.Add(legacyTopPanelIcon);
            topPanelIconRoot.Children.Add(modernTopPanelIcon);
            UpdateTopPanelIcon();
            return topPanelIconRoot;
        }

        /// <summary>
        /// "Modern" top bar icon: the current ReShade icon (the ReShade colour ring, cropped to
        /// the artwork so it fills the slot). Falls back to a simple "R" tile if the file is missing.
        /// </summary>
        private UIElement CreateModernTopPanelIcon()
        {
            try
            {
                var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                var iconPath = Path.Combine(dir ?? "", "Resources", "reshade_icon_modern.png");
                if (!File.Exists(iconPath))
                    iconPath = Path.Combine(dir ?? "", "Resources", "reshade_icon.png");

                if (File.Exists(iconPath))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(iconPath, UriKind.Absolute);
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 48;
                    bitmap.DecodePixelHeight = 48;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    var image = new Image { Source = bitmap, Width = 24, Height = 24, Stretch = Stretch.Uniform };
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    return image;
                }
            }
            catch { }

            return new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x2B, 0x3C)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x55, 0xB8, 0xF2)),
                BorderThickness = new Thickness(1.4),
                Child = new TextBlock
                {
                    Text = "R",
                    FontSize = 15,
                    FontWeight = FontWeights.Bold,
                    FontFamily = new FontFamily("Segoe UI"),
                    Foreground = new SolidColorBrush(Color.FromRgb(0x82, 0xD3, 0xFF)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -1, 0, 0)
                }
            };
        }

        private UIElement CreateLegacyTopPanelIcon()
        {
            try
            {
                var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                var iconPath = Path.Combine(dir ?? "", "Resources", "reshade_icon_32.png");
                if (!File.Exists(iconPath))
                    iconPath = Path.Combine(dir ?? "", "Resources", "reshade_icon.png");

                if (File.Exists(iconPath))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(iconPath, UriKind.Absolute);
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 22;
                    bitmap.DecodePixelHeight = 22;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return new Image { Source = bitmap, Width = 22, Height = 22, Stretch = Stretch.Uniform };
                }
            }
            catch { }

            return new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x26)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x58, 0x58, 0x60)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "RS",
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x7E, 0xC8, 0xE3)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        private void UpdateTopPanelIcon()
        {
            if (topPanelIconRoot == null) return;
            Action update = () =>
            {
                var settings = Settings?.Settings;
                topPanelIconRoot.Visibility = settings?.ShowTopPanelIcon == true
                    ? Visibility.Visible : Visibility.Collapsed;
                var modern = string.Equals(settings?.TopPanelIcon, "Modern", StringComparison.OrdinalIgnoreCase);
                if (legacyTopPanelIcon != null)
                    legacyTopPanelIcon.Visibility = modern ? Visibility.Collapsed : Visibility.Visible;
                if (modernTopPanelIcon != null)
                    modernTopPanelIcon.Visibility = modern ? Visibility.Visible : Visibility.Collapsed;
            };
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) update();
            else dispatcher.BeginInvoke(new Action(update));
        }

        /// <summary>Apply the saved global hotkeys to already-injected games, preserving per-game overrides.</summary>
        public int ApplyGlobalHotkeysToInjectedGames()
        {
            var settings = Settings?.Settings;
            if (settings == null || ConfigStore == null) return 0;

            var service = new ReshadeInjectionService();
            var updated = 0;
            foreach (var pair in ConfigStore.LoadAll())
            {
                var config = pair.Value;
                if (config == null || !config.Enabled || string.IsNullOrWhiteSpace(config.InjectedDirectory))
                    continue;

                var keys = new ReshadeHotkeySet
                {
                    Overlay = ReshadeHotkeys.Resolve(config.HotkeyOverlay, settings.HotkeyOverlay),
                    Effects = ReshadeHotkeys.Resolve(config.HotkeyEffects, settings.HotkeyEffects),
                    Screenshot = ReshadeHotkeys.Resolve(config.HotkeyScreenshot, settings.HotkeyScreenshot)
                };

                try
                {
                    if (service.ApplyHotkeysToGame(config.InjectedDirectory, keys))
                        updated++;
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "ReShade Manager: could not update hotkeys for game " + pair.Key);
                }
            }

            return updated;
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            if (!HasUsableReshadeBuild() && !Settings.Settings.AutoRenoDx) yield break;
            yield return new GameMenuItem
            {
                Description = "Install RenoDX (HDR mod)",
                MenuSection = "ReShade Manager",
                Action = async a =>
                {
                    try
                    {
                        foreach (var game in (a.Games ?? new List<Game>()).ToList())
                        {
                            var vm = new GameSettingsViewModel(this, game) { ForceRenoDx = true };
                            vm.Detect();
                            await vm.InstallRenoDxNowAsync();
                            NotifyInfo("reshade-manager-renodx-" + game.Id, game.Name + ": " + (vm.StatusText ?? vm.RenoDxStatusText));
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "ReShade Manager: RenoDX game menu action failed");
                        SafeShowError("Couldn't install RenoDX.", ex);
                    }
                }
            };
            yield return new GameMenuItem
            {
                Description = "Manage ReShade",
                MenuSection = "ReShade Manager",
                Action = a =>
                {
                    try
                    {
                        var game = a.Games?.FirstOrDefault();
                        if (game == null) return;
                        OpenGameReshadeWindow(game);
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "ReShade Manager: game menu action failed");
                        SafeShowError("Couldn't open the ReShade panel for this game.", ex);
                    }
                }
            };
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem
            {
                Description = "Match library with RenoDX…",
                MenuSection = "ReShade Manager",
                Action = async a =>
                {
                    try { await RenoDx.RunLibrarySetupAsync(); }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "ReShade Manager: RenoDX library setup failed");
                        SafeShowError("Couldn't match the library with RenoDX.", ex);
                    }
                }
            };
            yield return new MainMenuItem
            {
                Description = "Open global settings",
                MenuSection = "ReShade Manager",
                Action = a => OpenGlobalSettingsWindow()
            };
        }

        private bool HasUsableReshadeBuild()
        {
            return ReshadeLocalSource.TryValidate(ResolveReshadeFolder(false), out _)
                || ReshadeLocalSource.TryValidate(ResolveReshadeFolder(true), out _);
        }

        // ---- Notifications ---------------------------------------------------------------------

        internal void NotifyInfo(string id, string text)
        {
            try { PlayniteApi.Notifications.Add(id, text, NotificationType.Info); }
            catch { /* notifications are optional */ }
        }

        internal void NotifyError(string id, string text)
        {
            try { PlayniteApi.Notifications.Add(id, text, NotificationType.Error); }
            catch { }
        }

        // ---- Updating ReShade ------------------------------------------------------------------

        /// <summary>Where the standard ReShade build is kept when the user never picked a folder.</summary>
        public string DefaultReshadeFolder => Path.Combine(GetPluginUserDataPath(), "ReShade", "ReShade");

        /// <summary>Managed location for downloaded add-ons when the user has not selected a folder.</summary>
        public string DefaultAddonsFolder => Path.Combine(GetPluginUserDataPath(), "Addons");

        public string ResolveAddonsFolder()
        {
            return string.IsNullOrWhiteSpace(Settings?.Settings?.AddonsFolderPath)
                ? DefaultAddonsFolder
                : Settings.Settings.AddonsFolderPath;
        }

        public string ResolveManagedShaderFolder(bool textures)
        {
            var settings = Settings?.Settings;
            if (settings == null) return null;

            var configured = textures ? settings.TexturesFolderPath : settings.ShadersFolderPath;
            if (!string.IsNullOrWhiteSpace(configured)) return configured;

            var effective = textures ? settings.EffectiveTexturesFolder() : settings.EffectiveShadersFolder();
            if (!string.IsNullOrWhiteSpace(effective)) return effective;

            var reshadeFolder = ResolveReshadeFolder(false);
            return textures
                ? ReshadeInstaller.DefaultTexturesFolder(reshadeFolder)
                : ReshadeInstaller.DefaultShadersFolder(reshadeFolder);
        }

        /// <summary>
        /// Every folder a managed shader/texture pack may live in: the configured root, the effective
        /// root and the default under the ReShade folder. Checking all of them means a pack stays
        /// "installed" even if the saved path and the folder it was installed to ever disagree.
        /// </summary>
        private List<string> ManagedShaderRoots(bool textures)
        {
            var roots = new List<string>();
            var settings = Settings?.Settings;
            AddRoot(roots, ResolveManagedShaderFolder(textures));
            if (settings != null)
            {
                AddRoot(roots, textures ? settings.TexturesFolderPath : settings.ShadersFolderPath);
                try { AddRoot(roots, textures ? settings.EffectiveTexturesFolder() : settings.EffectiveShadersFolder()); } catch { }
            }
            var reshadeFolder = ResolveReshadeFolder(false);
            AddRoot(roots, textures
                ? ReshadeInstaller.DefaultTexturesFolder(reshadeFolder)
                : ReshadeInstaller.DefaultShadersFolder(reshadeFolder));
            return roots;
        }

        private List<string> ManagedAddonRoots()
        {
            var roots = new List<string>();
            AddRoot(roots, ResolveAddonsFolder());
            AddRoot(roots, DefaultAddonsFolder);
            return roots;
        }

        private static void AddRoot(List<string> roots, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            foreach (var existing in roots)
                if (string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)) return;
            roots.Add(path);
        }

        // ---- Managed shader / add-on packages: what they are and which version is installed ------------

        internal sealed class ManagedPackage
        {
            public string Name;
            public string RepositoryUrl;
            /// <summary>Release asset to install. Null for shader packs, which come from the default branch.</summary>
            public string AssetPattern;
            public bool IsAddon => AssetPattern != null;
        }

        /// <summary>Keep in sync with the install commands in ReShadeInjectorSettingsViewModel.</summary>
        internal static readonly ManagedPackage[] ManagedPackages =
        {
            new ManagedPackage { Name = "CShade", RepositoryUrl = "https://github.com/papadanku/CShade" },
            new ManagedPackage { Name = "iMMERSE", RepositoryUrl = "https://github.com/martymcmodding/iMMERSE" },
            new ManagedPackage { Name = "ZenteonFX", RepositoryUrl = "https://github.com/Zenteon/ZenteonFX" },
            new ManagedPackage { Name = "LumeniteFX", RepositoryUrl = "https://github.com/umar-afzaal/LumeniteFX" },
            new ManagedPackage { Name = "CRT-Royale", RepositoryUrl = "https://github.com/akgunter/crt-royale-reshade" },
            new ManagedPackage { Name = "REST", RepositoryUrl = "https://github.com/Pav-Osmolski/ReshadeEffectShaderToggler", AssetPattern = @"^REST-Enhanced-Modern-v[\d.]+\.zip$" },
            new ManagedPackage { Name = "ShaderToggler", RepositoryUrl = "https://github.com/FransBouma/ShaderToggler", AssetPattern = @"^ShaderToggler_v\d+\.zip$" },
        };

        private readonly object packageVersionLock = new object();

        private string PackageVersionFile => Path.Combine(GetPluginUserDataPath(), "PackageVersions.json");

        private static string PackageVersionKey(bool addon, string name) => (addon ? "addon:" : "shaders:") + name;

        /// <summary>Commit SHA (shader packs) or release tag (add-ons) recorded when the package was last installed here.</summary>
        internal string GetPackageVersion(bool addon, string name)
        {
            try
            {
                lock (packageVersionLock)
                {
                    if (!File.Exists(PackageVersionFile)) return null;
                    var versions = JObject.Parse(File.ReadAllText(PackageVersionFile));
                    return (string)versions[PackageVersionKey(addon, name)];
                }
            }
            catch { return null; }
        }

        private void SetPackageVersion(bool addon, string name, string version)
        {
            try
            {
                lock (packageVersionLock)
                {
                    var versions = File.Exists(PackageVersionFile) ? JObject.Parse(File.ReadAllText(PackageVersionFile)) : new JObject();
                    if (string.IsNullOrWhiteSpace(version)) versions.Remove(PackageVersionKey(addon, name));
                    else versions[PackageVersionKey(addon, name)] = version;
                    Directory.CreateDirectory(Path.GetDirectoryName(PackageVersionFile));
                    File.WriteAllText(PackageVersionFile, versions.ToString());
                }
            }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not remember the installed version of " + name); }
        }

        private static string ShortVersion(string version) =>
            !string.IsNullOrEmpty(version) && version.Length == 40 && Regex.IsMatch(version, "^[0-9a-fA-F]{40}$") ? version.Substring(0, 7) : version;

        private const string ManagedMarkerFile = ".reshade-manager";

        /// <summary>True when the folder exists, has files, and was not installed by ReShade Manager.</summary>
        private bool HasUserFiles(string folder, string name, bool addon)
        {
            try
            {
                return Directory.Exists(folder) &&
                       Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any() &&
                       !IsManagedFolder(folder, addon, name);
            }
            catch { return false; }
        }


        /// <summary>
        /// A package folder belongs to ReShade Manager (so updates may replace it and Remove may delete it) only when this
        /// plugin installed it: it carries a marker file, or the plugin recorded a version for it. A folder with the same name
        /// that the user put there (for example their own iMMERSE Pro/Ultimate files) is never touched.
        /// </summary>
        internal bool IsManagedFolder(string folder, bool addon, string name)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
                if (File.Exists(Path.Combine(folder, ManagedMarkerFile))) return true;
                return !string.IsNullOrEmpty(GetPackageVersion(addon, name));
            }
            catch { return false; }
        }

        private static void WriteManagedMarker(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                    File.WriteAllText(Path.Combine(folder, ManagedMarkerFile),
                        "Installed by ReShade Manager. Delete this file to keep updates from replacing this folder.");
            }
            catch { }
        }

        /// <summary>
        /// Files the user imported into a package folder make that folder theirs: it is no longer updated or replaced by
        /// ReShade Manager.
        /// </summary>
        internal void ReleaseManagedPackagesUnder(IEnumerable<string> paths)
        {
            try
            {
                var files = (paths ?? Enumerable.Empty<string>()).Select(Path.GetFullPath).ToList();
                if (files.Count == 0) return;

                foreach (var package in ManagedPackages)
                {
                    var roots = package.IsAddon ? ManagedAddonRoots() : ManagedShaderRoots(false).Concat(ManagedShaderRoots(true)).ToList();
                    foreach (var root in roots)
                    {
                        var folder = Path.Combine(root, package.Name);
                        if (!Directory.Exists(folder)) continue;
                        var prefix = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        if (!files.Any(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;

                        try { File.Delete(Path.Combine(folder, ManagedMarkerFile)); } catch { }
                        SetPackageVersion(package.IsAddon, package.Name, null);
                    }
                }
            }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not release managed packages"); }
        }

        // ---- Things the user imported from an archive or folder (not installed from the Downloads tab) ----

        /// <summary>A shader folder or add-on that came from "From archive" / "From folder" (or was put there by hand).</summary>
        public class ImportedComponent
        {
            public string Name { get; set; }
            public string Path { get; set; }
            public string Detail { get; set; }
            public bool IsFile { get; set; }
        }

        private static bool IsInsideFolder(string path, string root)
        {
            try
            {
                var full = System.IO.Path.GetFullPath(path).TrimEnd('\\', '/');
                var prefix = System.IO.Path.GetFullPath(root).TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
                return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>Shader folders in the shaders folder that ReShade Manager did not install itself (imported packs, your own copies).</summary>
        public List<ImportedComponent> ListImportedShaders()
        {
            var list = new List<ImportedComponent>();
            try
            {
                var root = Settings?.Settings?.EffectiveShadersFolder();
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return list;

                foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var name = System.IO.Path.GetFileName(dir);
                    var package = ManagedPackages.FirstOrDefault(p => !p.IsAddon && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (package != null && IsManagedFolder(dir, false, package.Name)) continue; // listed as the downloaded pack

                    int effects;
                    try
                    {
                        effects = Directory.EnumerateFiles(dir, "*.fx", SearchOption.AllDirectories).Count();
                        if (effects == 0 && !Directory.EnumerateFiles(dir, "*.fxh", SearchOption.AllDirectories).Any()) continue;
                    }
                    catch { continue; }

                    list.Add(new ImportedComponent { Name = name, Path = dir, Detail = effects + (effects == 1 ? " effect" : " effects") });
                }
            }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not list the imported shaders"); }
            return list;
        }

        /// <summary>Add-on folders / files in the add-ons folder that came from an imported archive or folder (not REST, ShaderToggler or RenoDX).</summary>
        public List<ImportedComponent> ListImportedAddons()
        {
            var list = new List<ImportedComponent>();
            try
            {
                var root = ResolveAddonsFolder();
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return list;

                foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    var name = System.IO.Path.GetFileName(dir);
                    if (string.Equals(name, "RenoDX", StringComparison.OrdinalIgnoreCase)) continue; // has its own tab
                    var package = ManagedPackages.FirstOrDefault(p => p.IsAddon && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (package != null && IsManagedFolder(dir, true, package.Name)) continue;

                    int count;
                    try { count = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count(ReshadeInstaller.IsAddonBinary); }
                    catch { continue; }
                    if (count == 0) continue;
                    list.Add(new ImportedComponent { Name = name, Path = dir, Detail = count + (count == 1 ? " add-on" : " add-ons") });
                }

                foreach (var file in Directory.EnumerateFiles(root).Where(ReshadeInstaller.IsAddonBinary).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    list.Add(new ImportedComponent { Name = System.IO.Path.GetFileName(file), Path = file, Detail = "add-on file", IsFile = true });
            }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not list the imported add-ons"); }
            return list;
        }

        /// <summary>Deletes an imported shader folder / add-on (only inside the shaders or add-ons folder).</summary>
        public string RemoveImportedComponent(ImportedComponent item, bool addon)
        {
            if (item == null || string.IsNullOrEmpty(item.Path)) return "Nothing to remove.";
            var root = addon ? ResolveAddonsFolder() : Settings?.Settings?.EffectiveShadersFolder();
            if (string.IsNullOrWhiteSpace(root) || !IsInsideFolder(item.Path, root))
                return "Refused: " + item.Name + " is not inside the " + (addon ? "add-ons" : "shaders") + " folder.";

            if (item.IsFile) { if (File.Exists(item.Path)) File.Delete(item.Path); }
            else if (Directory.Exists(item.Path)) Directory.Delete(item.Path, true);

            return item.Name + " removed.";
        }

        public bool IsShaderPackageInstalled(string packageName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(packageName)) return false;
                foreach (var root in ManagedShaderRoots(false))
                {
                    var folder = Path.Combine(root, packageName);
                    if (IsManagedFolder(folder, false, packageName) &&
                        Directory.EnumerateFiles(folder, "*.fx", SearchOption.AllDirectories).Any())
                        return true;
                }
                return false;
            }
            catch { return false; }
        }

        public bool IsAddonPackageInstalled(string packageName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(packageName)) return false;
                foreach (var root in ManagedAddonRoots())
                {
                    var folder = Path.Combine(root, packageName);
                    if (IsManagedFolder(folder, true, packageName) &&
                        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(ReshadeInstaller.IsAddonBinary))
                        return true;
                }
                return false;
            }
            catch { return false; }
        }

        public string RemoveShaderPackage(string packageName)
        {
            ValidateManagedPackageName(packageName);
            var removed = false;
            foreach (var textures in new[] { false, true })
            {
                foreach (var root in ManagedShaderRoots(textures))
                {
                    var folder = Path.Combine(root, packageName);
                    // Only folders ReShade Manager installed are deleted (a same-named folder the user brought is left alone).
                    if (Directory.Exists(folder) && IsManagedFolder(folder, false, packageName))
                    {
                        Directory.Delete(folder, true);
                        removed = true;
                    }
                }
            }
            SetPackageVersion(false, packageName, null);
            Settings.RefreshFolderStatusPublic();
            return removed ? packageName + " shaders and textures removed." : packageName + " is not installed.";
        }

        public string RemoveAddonPackage(string packageName)
        {
            ValidateManagedPackageName(packageName);
            foreach (var root in ManagedAddonRoots())
            {
                var folder = Path.Combine(root, packageName);
                if (Directory.Exists(folder) && IsManagedFolder(folder, true, packageName))
                    Directory.Delete(folder, true);
            }
            SetPackageVersion(true, packageName, null);
            Settings.RefreshAddonsScanPublic();
            Settings.RefreshFolderStatusPublic();
            return packageName + " add-on removed.";
        }

        public string RemoveManagedReshadeBuild(bool addon)
        {
            var folder = ResolveReshadeFolder(addon);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                foreach (var dll in new[] { ReshadeLocalSource.Dll32, ReshadeLocalSource.Dll64 })
                {
                    var path = Path.Combine(folder, dll);
                    if (File.Exists(path)) File.Delete(path);
                }

                var marker = Path.Combine(folder, ReshadeInstaller.VersionMarkerFile);
                if (File.Exists(marker)) File.Delete(marker);
            }

            var settings = Settings.Settings;
            if (addon)
            {
                settings.ReshadeAddonFolderPath = string.Empty;
                string ignored;
                if (settings.UseAddonBuild && ReshadeLocalSource.TryValidate(ResolveReshadeFolder(false), out ignored))
                    settings.UseAddonBuild = false;
            }
            else
            {
                settings.ReshadeFolderPath = string.Empty;
            }

            SavePluginSettings(settings);
            Settings.RefreshFolderStatusPublic();
            return addon ? "ReShade Add-on build removed." : "ReShade build removed.";
        }

        private static void ValidateManagedPackageName(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName) ||
                !Regex.IsMatch(packageName, @"^[A-Za-z0-9_-]+$"))
                throw new ArgumentException("Invalid managed package name.", nameof(packageName));
        }

        /// <summary>
        /// Default add-on build folder: subfolder "ReShade Addon" next to the standard ReShade install.
        /// </summary>
        public string DefaultReshadeAddonFolder
        {
            get
            {
                var standard = string.IsNullOrWhiteSpace(Settings?.Settings?.ReshadeFolderPath)
                    ? DefaultReshadeFolder
                    : Settings.Settings.ReshadeFolderPath;
                // Dedicated layout: the add-on build is the standard build's sibling, not nested inside it.
                if (ReshadeInstaller.IsDedicatedStandardFolder(standard))
                    return Path.Combine(ReshadeInstaller.ParentOf(standard), "ReShade Addon");
                return Path.Combine(standard, "ReShade Addon");
            }
        }

        /// <summary>
        /// Older versions kept the standard build directly in {data}/ReShade (add-on build nested inside it).
        /// It now lives in {data}/ReShade/ReShade, next to {data}/ReShade/ReShade Addon, with the shader pack
        /// shared in {data}/ReShade/reshade-shaders. Moves the build's loose files (DLLs, ReShade.ini, version
        /// marker, ...) over and repoints the setting. Folders are left where they are. Safe to run on every
        /// start; a folder the user picked themselves is never touched.
        /// </summary>
        private void MigrateStandardBuildIntoDedicatedFolder()
        {
            try
            {
                var s = Settings?.Settings;
                if (s == null) return;

                var root = Path.Combine(GetPluginUserDataPath(), "ReShade");
                var dedicated = DefaultReshadeFolder;
                var usesDefault = string.IsNullOrWhiteSpace(s.ReshadeFolderPath) ||
                                  ReshadeEmulatorSupport.PathsEqual(s.ReshadeFolderPath, root);
                if (!usesDefault) return;

                string ignored;
                if (Directory.Exists(root) &&
                    ReshadeLocalSource.TryValidate(root, out ignored) &&
                    !ReshadeLocalSource.TryValidate(dedicated, out ignored))
                {
                    Directory.CreateDirectory(dedicated);
                    foreach (var file in Directory.GetFiles(root))
                    {
                        var dest = Path.Combine(dedicated, Path.GetFileName(file));
                        if (!File.Exists(dest)) File.Move(file, dest);
                    }
                }

                if (ReshadeEmulatorSupport.PathsEqual(s.ReshadeFolderPath, root))
                {
                    s.ReshadeFolderPath = dedicated;
                    SavePluginSettings(s);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not move the standard build into its own folder");
            }
        }

        /// <summary>Resolved folder for the standard or add-on build.</summary>
        public string ResolveReshadeFolder(bool addon)
        {
            var s = Settings?.Settings;
            if (addon)
            {
                var explicitPath = s?.ReshadeAddonFolderPath;
                if (!string.IsNullOrWhiteSpace(explicitPath))
                {
                    // Ignore the old standalone AppData\...\ReShadeAddon default so the
                    // add-on build follows the standard folder's "ReShade Addon" subfolder instead.
                    try
                    {
                        var legacy = Path.GetFullPath(Path.Combine(GetPluginUserDataPath(), "ReShadeAddon"))
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        var current = Path.GetFullPath(explicitPath)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (!string.Equals(current, legacy, StringComparison.OrdinalIgnoreCase))
                            return explicitPath;
                    }
                    catch
                    {
                        return explicitPath;
                    }
                }
                return DefaultReshadeAddonFolder;
            }
            return string.IsNullOrWhiteSpace(s?.ReshadeFolderPath)
                ? DefaultReshadeFolder
                : s.ReshadeFolderPath;
        }

        /// <summary>
        /// Resolves which build folder a game should use.
        /// Per-game PreferredBuild: "standard" / "addon" / "default" (falls back to global UseAddonBuild).
        /// </summary>
        public string ResolveReshadeFolderForGame(ReshadeGameConfig cfg)
        {
            var preferAddon = Settings?.Settings?.UseAddonBuild == true;
            var choice = cfg?.PreferredBuild;
            if (string.Equals(choice, "standard", StringComparison.OrdinalIgnoreCase))
                preferAddon = false;
            else if (string.Equals(choice, "addon", StringComparison.OrdinalIgnoreCase))
                preferAddon = true;

            var primary = ResolveReshadeFolder(preferAddon);
            if (ReshadeLocalSource.TryValidate(primary, out _))
                return primary;

            // Fall back to the other build if the preferred one is missing.
            var fallback = ResolveReshadeFolder(!preferAddon);
            if (ReshadeLocalSource.TryValidate(fallback, out _))
                return fallback;
            return primary;
        }

        // ---- Add-ons: one global list + what each game ticked itself -----------------------------------

        private static bool SameFile(string a, string b)
        {
            return !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The add-ons this game picked itself in its panel. A game injected by an older version never saved a selection:
        /// the add-ons that were copied back then count as its selection (RenoDX has its own switch and is left out).
        /// </summary>
        public List<string> OwnAddonNames(ReshadeGameConfig cfg)
        {
            var names = new List<string>();
            if (cfg == null) return names;
            if (cfg.SelectedAddons != null) names.AddRange(cfg.SelectedAddons);
            if (!cfg.AddonSelectionSaved && cfg.InjectedAddons != null)
                names.AddRange(cfg.InjectedAddons.Where(n => !SameFile(n, cfg.RenoDxAddonFile)));
            return names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Every add-on file a game should have: the global ones (unless the game opted out) plus its own, found in the add-ons folder.</summary>
        public List<ReshadeAddonInfo> WantedAddons(ReshadeGameConfig cfg, IEnumerable<string> ownNames = null)
        {
            var names = new List<string>();
            if (cfg == null || cfg.UseGlobalAddons)
                names.AddRange(Settings?.Settings?.GlobalAddons ?? Enumerable.Empty<string>());
            names.AddRange(ownNames ?? OwnAddonNames(cfg));

            var found = new List<ReshadeAddonInfo>();
            var wanted = names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (wanted.Count == 0) return found;

            var available = ReshadeAddonScanner.Scan(ResolveAddonsFolder());
            foreach (var name in wanted)
            {
                var match = available.FirstOrDefault(a => SameFile(a.FileName, name));
                if (match != null) found.Add(match);
            }
            return found;
        }

        private GameArchitecture AddonArchitecture(ReshadeGameConfig cfg, ReshadeInjectionService injection)
        {
            try
            {
                var dllName = cfg.HostedByOptiScaler ? OptiScalerHost.HostedDllName : cfg.ProxyDllName;
                if (!string.IsNullOrEmpty(dllName) && !string.IsNullOrEmpty(cfg.InjectedDirectory))
                {
                    var path = Path.Combine(cfg.InjectedDirectory, dllName);
                    if (File.Exists(path))
                    {
                        var arch = injection.DetectArchitecture(path);
                        if (arch != GameArchitecture.Unknown) return arch;
                    }
                }
            }
            catch { }
            return cfg.ManualArchitecture;
        }

        /// <summary>
        /// Makes the add-on files in an injected game match what it should have right now (global + its own list).
        /// Saves the game's config. Returns a text about files that could not be handled (usually: the game is running), or null.
        /// </summary>
        public string SyncAddonsForGame(Guid gameId, ReshadeGameConfig cfg)
        {
            if (cfg == null || !cfg.Enabled || cfg.VulkanLayerInstalled) return null;
            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

            var injection = new ReshadeInjectionService();
            var arch = AddonArchitecture(cfg, injection);
            if (arch == GameArchitecture.Unknown) return null;

            // Several games (one emulator) share this folder: only add files there, never delete what another game may use.
            var shared = IsInjectedDirectoryShared(gameId, dir);
            var problems = new List<string>();
            var now = injection.SyncAddons(dir, arch, WantedAddons(cfg),
                shared ? new List<string>() : cfg.InjectedAddons, cfg.RenoDxAddonFile, problems);
            if (shared) now = now.Union(cfg.InjectedAddons ?? new List<string>(), StringComparer.OrdinalIgnoreCase).ToList();

            cfg.InjectedAddons = now;
            ConfigStore.Save(gameId, cfg);
            return problems.Count == 0 ? null : string.Join("; ", problems);
        }

        /// <summary>Applies the global add-on list to every game ReShade is injected into (called when the settings are saved).</summary>
        public int SyncAddonsForInjectedGames()
        {
            var count = 0;
            foreach (var pair in ConfigStore.LoadAll())
            {
                var cfg = pair.Value;
                if (cfg == null || !cfg.Enabled || cfg.VulkanLayerInstalled) continue;
                try
                {
                    SyncAddonsForGame(pair.Key, cfg);
                    count++;
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "ReShade Manager: could not update the add-ons of game " + pair.Key);
                }
            }
            return count;
        }

        /// <summary>True when the build in this folder is the add-on build (the only one that loads add-ons).</summary>
        public static bool IsAddonBuildFolder(string folder)
        {
            return ReshadeInstaller.IsAddonBuild(folder);
        }

        /// <summary>
        /// Downloads the newest ReShade from reshade.me into the matching build folder and, when the toggle is on,
        /// replaces the DLL in every game that uses that build. With <paramref name="onlyIfNewer"/> nothing is
        /// downloaded when the installed build is already current. Run on the UI thread (it touches settings).
        /// <paramref name="forceAddon"/> selects standard (false) or add-on (true); null uses the global default.
        /// </summary>
        public async Task<string> InstallLatestReshadeAsync(bool onlyIfNewer, Action<string> status, Action<long, long> progress, bool? forceAddon = null)
        {
            var s = Settings.Settings;
            var wantAddon = forceAddon ?? s.UseAddonBuild;
            status?.Invoke("Checking reshade.me for the newest ReShade…");
            var release = await Task.Run(() => ReshadeInstaller.GetLatest(wantAddon)).ConfigureAwait(true);

            var folder = ResolveReshadeFolder(wantAddon);
            string ignored;
            var haveBuild = ReshadeLocalSource.TryValidate(folder, out ignored);
            var installed = ReshadeInstaller.GetInstalledVersion(folder);
            if (onlyIfNewer && haveBuild && !ReshadeInstaller.IsNewer(release.Version, installed))
                return "ReShade is up to date (" + (installed ?? release.Version) + ").";

            var temp = Path.Combine(Path.GetTempPath(),
                "ReShade_Setup_" + release.Version + (release.Addon ? "_Addon" : string.Empty) + ".exe");
            List<string> names;
            try
            {
                status?.Invoke("Downloading ReShade " + release.Version + (release.Addon ? " (add-on build)" : string.Empty) + "…");
                await Task.Run(() => ReshadeInstaller.Download(release.Url, temp, progress)).ConfigureAwait(true);
                status?.Invoke("Unpacking ReShade " + release.Version + "…");
                names = await Task.Run(() => ReshadeInstaller.ExtractBuild(temp, folder)).ConfigureAwait(true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            ReshadeInstaller.WriteVersionMarker(folder, release.Version, release.Addon);
            // Keep the add-on path pinned under the standard install when using the default layout.
            if (wantAddon && string.IsNullOrWhiteSpace(s.ReshadeAddonFolderPath))
                s.ReshadeAddonFolderPath = folder;
            return await FinishInstallAsync(folder, wantAddon, "ReShade " + release.Version + " installed (" + string.Join(", ", names) + ").", status, progress).ConfigureAwait(true);
        }

        /// <summary>Installs ReShade from a Setup.exe / .zip the user already has into the matching build folder.</summary>
        public async Task<string> InstallReshadeFromArchiveAsync(
            string archivePath,
            Action<string> status,
            Action<long, long> progress,
            bool? forceAddon = null)
        {
            var isAddon = forceAddon ?? ((Path.GetFileName(archivePath) ?? string.Empty)
                .IndexOf("addon", StringComparison.OrdinalIgnoreCase) >= 0);
            var folder = ResolveReshadeFolder(isAddon);

            status?.Invoke("Unpacking " + Path.GetFileName(archivePath) + "…");
            var names = await Task.Run(() => ReshadeInstaller.ExtractBuild(archivePath, folder)).ConfigureAwait(true);

            var m = Regex.Match(Path.GetFileName(archivePath) ?? string.Empty, @"(\d+\.\d+\.\d+)");
            var marker = Path.Combine(folder, ReshadeInstaller.VersionMarkerFile);
            if (m.Success)
                ReshadeInstaller.WriteVersionMarker(folder, m.Value, isAddon);
            else
                try { if (File.Exists(marker)) File.Delete(marker); } catch { }

            return await FinishInstallAsync(folder, isAddon, "ReShade installed from " + Path.GetFileName(archivePath) + " (" + string.Join(", ", names) + ").", status, progress).ConfigureAwait(true);
        }

        /// <summary>Copies a locally extracted ReShade build into the manager's standard/add-on build folder.</summary>
        public async Task<string> InstallReshadeFromFolderAsync(string sourceFolder, Action<string> status, Action<long, long> progress)
        {
            string validationError;
            if (!ReshadeLocalSource.TryValidate(sourceFolder, out validationError))
                throw new InvalidOperationException(validationError);

            var source = Path.GetFullPath(sourceFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var addonFiles = Directory.EnumerateFiles(source, "*.addon*", SearchOption.TopDirectoryOnly).Any();
            var isAddon = Path.GetFileName(source).IndexOf("addon", StringComparison.OrdinalIgnoreCase) >= 0 || addonFiles;
            var destination = Path.GetFullPath(ResolveReshadeFolder(isAddon))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
                return await FinishInstallAsync(destination, isAddon, "ReShade folder is already selected.", status, progress).ConfigureAwait(true);

            var sourcePrefix = source + Path.DirectorySeparatorChar;
            if (destination.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a ReShade source folder that does not contain the manager's install folder.");

            status?.Invoke("Installing ReShade from folder…");
            var version = ReshadeInstaller.GetInstalledVersion(source);
            var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
            await Task.Run(() =>
            {
                Directory.CreateDirectory(destination);
                foreach (var file in files)
                {
                    var relative = file.Substring(source.Length)
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var target = Path.Combine(destination, relative);
                    var targetDirectory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(targetDirectory))
                        Directory.CreateDirectory(targetDirectory);
                    File.Copy(file, target, overwrite: true);
                }
            }).ConfigureAwait(true);

            var marker = Path.Combine(destination, ReshadeInstaller.VersionMarkerFile);
            if (!string.IsNullOrEmpty(version))
                ReshadeInstaller.WriteVersionMarker(destination, version, isAddon);
            else
                try { if (File.Exists(marker)) File.Delete(marker); } catch { }

            return await FinishInstallAsync(destination, isAddon, "ReShade installed from folder.", status, progress).ConfigureAwait(true);
        }

        /// <summary>Downloads the standard shader pack (reshade-shaders, slim) next to the ReShade build.</summary>
        public async Task<string> InstallStandardShadersAsync(Action<string> status, Action<long, long> progress)
        {
            var s = Settings.Settings;
            var folder = string.IsNullOrWhiteSpace(s.ReshadeFolderPath) ? DefaultReshadeFolder : s.ReshadeFolderPath;
            var shaders = ReshadeInstaller.DefaultShadersFolder(folder);
            var textures = ReshadeInstaller.DefaultTexturesFolder(folder);
            var temp = Path.Combine(Path.GetTempPath(), "reshade-shaders-slim_" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                status?.Invoke("Downloading the standard ReShade shaders…");
                await Task.Run(() => ReshadeInstaller.Download(ReshadeInstaller.ShaderPackUrl, temp, progress)).ConfigureAwait(true);
                status?.Invoke("Unpacking the shaders…");
                await Task.Run(() => ReshadeInstaller.InstallShaderPack(temp, shaders, textures)).ConfigureAwait(true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            // Make these exact folders active even when an older, now-empty path was saved.
            s.ShadersFolderPath = shaders;
            s.TexturesFolderPath = textures;
            SavePluginSettings(s);
            return "Standard shaders installed to " + shaders + ".";
        }

        /// <summary>Downloads a public GitHub shader repository and installs it in an isolated shader subfolder.</summary>
        public async Task<string> InstallGitHubShaderRepositoryAsync(
            string packageName,
            string repositoryUrl,
            Action<string> status,
            Action<long, long> progress)
        {
            if (string.IsNullOrWhiteSpace(packageName))
                throw new ArgumentException("A shader package name is required.", nameof(packageName));

            var s = Settings.Settings;
            var shadersRoot = ResolveManagedShaderFolder(false);
            var texturesRoot = ResolveManagedShaderFolder(true);

            if (string.IsNullOrWhiteSpace(shadersRoot) || string.IsNullOrWhiteSpace(texturesRoot))
                throw new InvalidOperationException("Could not determine the ReShade shader and texture folders.");

            var archive = Path.Combine(Path.GetTempPath(), "reshade_" + Guid.NewGuid().ToString("N") + ".zip");
            var shaderPackageFolder = Path.Combine(shadersRoot, packageName);
            var texturePackageFolder = Path.Combine(texturesRoot, packageName);

            // A folder with this name that ReShade Manager did not install belongs to the user (their own copy of the pack).
            // Installing would replace everything in it, so ask first.
            if (HasUserFiles(shaderPackageFolder, packageName, false) || HasUserFiles(texturePackageFolder, packageName, false))
            {
                var answer = PlayniteApi.Dialogs.ShowMessage(
                    "A folder named \"" + packageName + "\" already exists in your shader folders, but ReShade Manager did not install it. " +
                    "It may be your own copy (for example a Pro or Ultimate version).\n\n" +
                    "Installing the public " + packageName + " from GitHub will REPLACE everything in that folder.\n\nReplace it?",
                    "ReShade Manager", MessageBoxButton.YesNo);
                if (answer != MessageBoxResult.Yes)
                    return packageName + " was not installed: a folder with that name already exists and was left alone.";
            }
            try
            {
                status?.Invoke("Checking GitHub for " + packageName + "…");
                string headSha = null;
                try { headSha = await Task.Run(() => ReshadeInstaller.GetGitHubHeadSha(repositoryUrl)).ConfigureAwait(true); }
                catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not read the latest commit of " + packageName); }
                var archiveUrl = await Task.Run(() => ReshadeInstaller.GetGitHubRepositoryArchiveUrl(repositoryUrl))
                    .ConfigureAwait(true);
                status?.Invoke("Downloading " + packageName + " from GitHub…");
                await Task.Run(() => ReshadeInstaller.Download(archiveUrl, archive, progress)).ConfigureAwait(true);
                status?.Invoke("Installing " + packageName + " shaders…");
                var effectCount = await Task.Run(() =>
                    ReshadeInstaller.InstallGitHubShaderPack(archive, shaderPackageFolder, texturePackageFolder))
                    .ConfigureAwait(true);

                SetPackageVersion(false, packageName, headSha);
                WriteManagedMarker(shaderPackageFolder);
                WriteManagedMarker(texturePackageFolder);
                s.ShadersFolderPath = shadersRoot;
                s.TexturesFolderPath = texturesRoot;
                SavePluginSettings(s);
                Settings.RefreshFolderStatusPublic();
                return packageName + " installed (" + effectCount + " shader effects).";
            }
            finally
            {
                try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            }
        }

        /// <summary>Downloads a release asset and installs only its add-on binaries into a managed package folder.</summary>
        public async Task<string> InstallGitHubAddonRepositoryAsync(
            string packageName,
            string repositoryUrl,
            string assetNamePattern,
            Action<string> status,
            Action<long, long> progress)
        {
            ValidateManagedPackageName(packageName);
            var addonsRoot = ResolveAddonsFolder();
            var packageFolder = Path.Combine(addonsRoot, packageName);
            var archive = Path.Combine(Path.GetTempPath(), "reshade_addon_" + Guid.NewGuid().ToString("N") + ".zip");

            try
            {
                status?.Invoke("Checking GitHub for " + packageName + "…");
                string releaseTag = null;
                var assetUrl = await Task.Run(() =>
                    ReshadeInstaller.GetLatestGitHubReleaseAssetUrl(repositoryUrl, assetNamePattern, out releaseTag))
                    .ConfigureAwait(true);
                status?.Invoke("Downloading " + packageName + "…");
                await Task.Run(() => ReshadeInstaller.Download(assetUrl, archive, progress)).ConfigureAwait(true);
                status?.Invoke("Installing " + packageName + " add-on…");
                var count = await Task.Run(() =>
                    ReshadeInstaller.InstallGitHubAddonPackage(archive, packageFolder)).ConfigureAwait(true);

                SetPackageVersion(true, packageName, releaseTag);
                WriteManagedMarker(packageFolder);
                Settings.Settings.AddonsFolderPath = addonsRoot;
                SavePluginSettings(Settings.Settings);
                Settings.RefreshAddonsScanPublic();
                return packageName + " installed (" + count + " add-on file(s)).";
            }
            finally
            {
                try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            }
        }

        private async Task<string> FinishInstallAsync(string folder, bool isAddon, string summary, Action<string> status, Action<long, long> progress)
        {
            var s = Settings.Settings;
            ReshadeInstaller.EnsureDefaultIni(folder);
            if (isAddon)
                s.ReshadeAddonFolderPath = folder;
            else
                s.ReshadeFolderPath = folder;

            // Keep the standard shader pack available after every fresh install or update.
            try { summary += " " + await InstallStandardShadersAsync(status, progress).ConfigureAwait(true); }
            catch (Exception ex) { summary += " (Shaders: " + ex.Message + ")"; }

            if (s.AutoUpdateInjectedGames)
            {
                status?.Invoke("Updating ReShade in the games it is injected into…");
                summary += " " + UpdateInjectedGames();
            }

            SavePluginSettings(s);
            Settings.RefreshFolderStatusPublic();
            return summary;
        }

        /// <summary>
        /// Called by the companion DXVK Manager after it has taken over the proxy-DLL names.
        /// Removes any leftover proxy install for the game, ensures ReShade.ini exists next to the
        /// exe, installs the scoped Vulkan layer, and updates this plugin's per-game config so the
        /// UI stays consistent. Returns a short status message (success or failure reason).
        /// Safe to call when ReShade was never installed for the game — it will still set up the layer.
        /// </summary>
        public string TryConvertGameToVulkanLayer(Game game)
        {
            if (game == null)
                return "No game provided.";
            if (!HasUsableReshadeBuild())
                return "ReShade build is not configured in ReShade Manager.";

            try
            {
                var cfg = ConfigStore.Load(game.Id) ?? new ReshadeGameConfig();
                var injection = new ReshadeInjectionService();

                string exePath = null;
                if (!string.IsNullOrEmpty(cfg.ManualExePath) && File.Exists(cfg.ManualExePath))
                    exePath = cfg.ManualExePath;
                else
                    exePath = GameSettingsViewModel.ResolveExePath(game, out _);

                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                    return "Could not resolve the game executable for the Vulkan layer.";

                var gameDir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
                    return "Could not resolve the game folder.";

                var arch = cfg.ManualArchitecture != GameArchitecture.Unknown
                    ? cfg.ManualArchitecture
                    : injection.DetectArchitecture(exePath);
                if (arch == GameArchitecture.Unknown)
                    return "Could not determine game architecture.";

                var folder = ResolveReshadeFolderForGame(cfg);
                if (!ReshadeLocalSource.TryValidate(folder, out var folderErr))
                    return folderErr ?? "ReShade build folder is invalid.";

                // Drop any previous proxy-DLL install so we don't leave a mixed state.
                if (cfg.Enabled && !cfg.VulkanLayerInstalled && !string.IsNullOrEmpty(cfg.InjectedDirectory))
                {
                    try { injection.Remove(cfg.InjectedDirectory, cfg); }
                    catch { /* best-effort */ }
                }

                var s = Settings.Settings;
                var pluginDir = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "";
                var bundledIni = Path.Combine(pluginDir, "Resources", "ReShade.ini");
                var iniFiles = injection.WriteGameReshadeIni(
                    gameDir, folder, s.EffectiveShadersFolder(), s.EffectiveTexturesFolder(),
                    bundledIni, null);

                if (!ReshadeVulkanLayerService.InstallAndAddApp(folder, exePath, arch, out var layerError))
                    return "Vulkan layer install failed: " + (layerError ?? "unknown error");

                var newCfg = new ReshadeGameConfig
                {
                    Enabled = true,
                    InstalledVersion = ReshadeLocalSource.GetDisplayLabel(folder) ?? "ReShade",
                    VulkanLayerInstalled = true,
                    VulkanLayerTargetExePath = exePath,
                    VulkanLayerArchitecture = arch,
                    InjectedDirectory = gameDir,
                    InjectedIniFiles = iniFiles,
                    ManualExePath = cfg.ManualExePath,
                    ManualApiVersion = cfg.ManualApiVersion,
                    ManualArchitecture = cfg.ManualArchitecture,
                    PreferredBuild = cfg.PreferredBuild,
                    SelectedAddons = cfg.SelectedAddons,
                    AddonSelectionSaved = cfg.AddonSelectionSaved,
                    UseGlobalAddons = cfg.UseGlobalAddons,
                    HotkeyOverlay = cfg.HotkeyOverlay,
                    HotkeyEffects = cfg.HotkeyEffects,
                    HotkeyScreenshot = cfg.HotkeyScreenshot,
                    IsEmulatorGame = cfg.IsEmulatorGame,
                    ManualEmulatorMode = cfg.ManualEmulatorMode,
                    EmulatorExePath = cfg.EmulatorExePath,
                    EmulatorName = cfg.EmulatorName,
                    UsePerGamePreset = cfg.UsePerGamePreset,
                    PresetFile = cfg.PresetFile,
                    LibraryPreset = cfg.LibraryPreset,
                    KeepCurrentPreset = cfg.KeepCurrentPreset,
                };
                ConfigStore.Save(game.Id, newCfg);

                return "ReShade re-installed as a Vulkan layer (runs after DXVK).";
            }
            catch (Exception ex)
            {
                logger.Error(ex, "ReShade Manager: TryConvertGameToVulkanLayer failed for " + game.Name);
                return "ReShade Vulkan layer conversion failed: " + ex.Message;
            }
        }

        /// <summary>Replaces the ReShade DLL in every game this plugin injected ReShade into (proxy and OptiScaler-hosted).</summary>
        public string UpdateInjectedGames()
        {
            var injection = new ReshadeInjectionService();
            int total = 0, updated = 0;
            var failures = new List<string>();

            foreach (var pair in ConfigStore.LoadAll())
            {
                var cfg = pair.Value;
                if (cfg == null || !cfg.Enabled || cfg.VulkanLayerInstalled) continue;
                total++;

                var game = PlayniteApi.Database.Games.Get(pair.Key);
                try
                {
                    var folder = ResolveReshadeFolderForGame(cfg);
                    if (injection.RefreshDll(cfg, folder))
                    {
                        cfg.InstalledVersion = ReshadeLocalSource.GetDisplayLabel(folder) ?? cfg.InstalledVersion;
                        ConfigStore.Save(pair.Key, cfg);
                        updated++;
                    }
                }
                catch (Exception ex)
                {
                    failures.Add((game?.Name ?? pair.Key.ToString()) + ": " + ex.Message);
                    logger.Warn("ReShade Manager: could not update ReShade in '" + (game?.Name ?? pair.Key.ToString()) + "': " + ex.Message);
                }
            }

            var vulkanCount = ConfigStore.LoadAll().Count(pair => pair.Value != null && pair.Value.Enabled && pair.Value.VulkanLayerInstalled);
            if (total == 0) return "No games have ReShade injected as a DLL." + (vulkanCount > 0 ? " Vulkan layer installs require manual re-injection (administrator permission)." : "");
            var text = $"Updated ReShade in {updated} of {total} injected game(s).";
            if (failures.Count > 0)
                text += " Failed (is the game running?): " + string.Join("; ", failures) + ".";
            if (vulkanCount > 0) text += " Vulkan layer installs require manual re-injection (administrator permission).";
            return text;
        }

        // ---- Emulated games: one shared ReShade per emulator, one preset per game ------------------
        //
        // ReShade has to sit next to the exe that renders, which for an emulated game is the emulator.
        // All games of that emulator therefore share one injection (proxy DLL + ReShade.ini). What is
        // kept per game is the preset: its PresetPath is written into the emulator's ReShade.ini right
        // before the game starts, so ReShade loads (and saves to) that game's own file.

        /// <summary>Managed preset file for a game. Lives in the plugin's data folder, never in the emulator folder.</summary>
        public string GetManagedPresetPath(Guid gameId)
        {
            return Path.Combine(GetPluginUserDataPath(), "Presets", gameId.ToString(), "ReShadePreset.ini");
        }

        private string GetNoEffectsPresetPath(Guid gameId)
        {
            return Path.Combine(GetPluginUserDataPath(), "Presets", gameId.ToString(), "ReShadeDisabled.ini");
        }

        /// <summary>Selects an empty preset so a shared emulator install has no active effects for this game.</summary>
        public bool ApplyNoEffectsPreset(Game game, ReshadeGameConfig cfg)
        {
            if (game == null || cfg == null || !cfg.IsEmulatorGame ||
                !cfg.DoNotUseReShadeForThisGame || string.IsNullOrWhiteSpace(cfg.InjectedDirectory) ||
                !Directory.Exists(cfg.InjectedDirectory))
                return false;

            try
            {
                var path = GetNoEffectsPresetPath(game.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if (!File.Exists(path))
                    File.WriteAllText(path, "[GENERAL]\r\nTechniques=\r\nTechniqueSorting=\r\n");

                string error;
                if (!ReshadeEmulatorSupport.SetPresetPath(cfg.InjectedDirectory, path, out error))
                {
                    logger.Warn("ReShade Manager: could not disable ReShade effects for '" + game.Name + "': " + error);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not prepare the no-effects preset for '" + game.Name + "'");
                return false;
            }
        }

        /// <summary>The preset this game uses: the one picked in ReShade's overlay, else the managed file.</summary>
        public string GetEffectivePresetPath(Guid gameId, ReshadeGameConfig cfg)
        {
            return !string.IsNullOrWhiteSpace(cfg?.PresetFile) ? cfg.PresetFile : GetManagedPresetPath(gameId);
        }

        /// <summary>True when another game that has ReShade enabled uses the same injected folder.</summary>
        public bool IsInjectedDirectoryShared(Guid gameId, string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            foreach (var pair in ConfigStore.LoadAll())
            {
                if (pair.Key == gameId) continue;
                var other = pair.Value;
                if (other == null || !other.Enabled || string.IsNullOrWhiteSpace(other.InjectedDirectory)) continue;
                if (ReshadeEmulatorSupport.PathsEqual(other.InjectedDirectory, directory)) return true;
            }
            return false;
        }

        /// <summary>
        /// Makes sure the game's preset folder exists and, for a game without a preset file, seeds it once: from the
        /// platform rule / global preset when one applies, else from the ReShadePreset.ini of the ReShade folder.
        /// After that the game only ever uses its own file.
        /// </summary>
        private string EnsureGamePreset(Game game, ReshadeGameConfig cfg)
        {
            var gameId = game.Id;
            var path = GetEffectivePresetPath(gameId, cfg);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                if (!File.Exists(path))
                {
                    var auto = Presets.ResolveAutomatic(game, cfg);
                    string seed = auto?.Path;
                    if (seed == null)
                    {
                        var folder = ResolveReshadeFolderForGame(cfg);
                        seed = string.IsNullOrWhiteSpace(folder) ? null : Path.Combine(folder, "ReShadePreset.ini");
                    }
                    if (seed != null && File.Exists(seed))
                    {
                        File.Copy(seed, path, false);
                        if (auto != null)
                        {
                            cfg.AutoPresetName = auto.Name;
                            try { ConfigStore.Save(gameId, cfg); } catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not prepare the preset folder for " + gameId);
            }
            return path;
        }

        /// <summary>Makes sure the game has its own preset file (copied once from the platform / global preset) so it can be opened in the editor.</summary>
        public void PrepareAutomaticPreset(Game game, ReshadeGameConfig cfg)
        {
            if (game == null || cfg == null || !cfg.Enabled) return;
            if (cfg.IsEmulatorGame)
            {
                if (cfg.UsePerGamePreset && !cfg.DoNotUseReShadeForThisGame) EnsureGamePreset(game, cfg);
            }
            else
            {
                Presets.ApplyAutomaticPresetPath(game, cfg, out _);
            }
        }

        /// <summary>Points the emulator's ReShade.ini at this game's preset. False when nothing applies or the ini could not be written.</summary>
        public bool ApplyPerGamePreset(Game game, ReshadeGameConfig cfg, out string presetPath)
        {
            presetPath = null;
            if (game == null || cfg == null || !cfg.Enabled || !cfg.IsEmulatorGame ||
                cfg.DoNotUseReShadeForThisGame || !cfg.UsePerGamePreset) return false;

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;

            // The game's own file (seeded once from the platform rule / global preset); never the shared library file.
            presetPath = EnsureGamePreset(game, cfg);
            string error;
            if (!ReshadeEmulatorSupport.SetPresetPath(dir, presetPath, out error))
            {
                logger.Warn("ReShade Manager: could not select the preset for '" + game.Name + "': " + error);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Runs just before Playnite starts a game. For emulated games: repairs ReShade if the emulator
        /// folder lost it (emulator updates often wipe the folder), then selects this game's preset.
        /// </summary>
        public override void OnGameStarting(OnGameStartingEventArgs args)
        {
            base.OnGameStarting(args);
            try { PrepareGameLaunch(args?.Game, args?.SourceAction); }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not prepare ReShade for the game launch"); }
            try { HealOptiScalerRemoval(args?.Game); }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not check OptiScaler for the game launch"); }
            try { RenoDx.RefreshOnLaunch(args?.Game); }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not refresh RenoDX for the game launch"); }
            try { Dlss5.RefreshOnLaunch(args?.Game); }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not refresh DLSS 5 for the game launch"); }
        }

        /// <summary>The proxy DLL name ReShade gets back when OptiScaler is removed: the API chosen for the game, else dxgi.dll.</summary>
        public string DefaultProxyNameFor(ReshadeGameConfig cfg)
        {
            return cfg != null && cfg.ManualApiVersion != ReshadeApiVersion.Unknown ? ReshadeProxyNames.ForApi(cfg.ManualApiVersion) : "dxgi.dll";
        }

        /// <summary>OptiScaler was removed from a game that loaded ReShade through it: ReShade64.dll goes back to a normal proxy name.</summary>
        private void HealOptiScalerRemoval(Game game)
        {
            if (game == null) return;
            var cfg = ConfigStore.Load(game.Id);
            if (cfg == null || !cfg.Enabled || cfg.IsEmulatorGame) return;
            var name = cfg.HostedByOptiScaler ? DefaultProxyNameFor(cfg) : cfg.ProxyDllName;
            var note = ReshadeInjectionService.UnhostIfOptiScalerGone(cfg.InjectedDirectory, cfg, name);
            if (note == null) return;
            ConfigStore.Save(game.Id, cfg);
            logger.Info("ReShade Manager: " + note);
        }

        private void PrepareGameLaunch(Game game, GameAction sourceAction)
        {
            if (game == null) return;
            var cfg = ConfigStore.Load(game.Id);

            // A ReShade install belongs to the emulator folder, not an individual ROM.
            // Link a new game to an already-managed install so it receives its own preset
            // automatically instead of being left on whichever preset ran last.
            if (cfg == null)
            {
                var resolved = ReshadeEmulatorSupport.Resolve(PlayniteApi, game, sourceAction);
                if (resolved.IsEmulatorGame && !string.IsNullOrWhiteSpace(resolved.ExePath))
                {
                    var emulatorDir = Path.GetDirectoryName(resolved.ExePath);
                    var installed = ConfigStore.LoadAll()
                        .Where(pair => pair.Value != null && pair.Value.Enabled &&
                                       !string.IsNullOrWhiteSpace(pair.Value.InjectedDirectory) &&
                                       ReshadeEmulatorSupport.PathsEqual(pair.Value.InjectedDirectory, emulatorDir))
                        .Select(pair => pair.Value)
                        .FirstOrDefault();
                    if (installed != null)
                    {
                        cfg = new ReshadeGameConfig
                        {
                            Enabled = true,
                            InstalledVersion = installed.InstalledVersion,
                            ProxyDllName = installed.ProxyDllName,
                            InjectedAddons = new List<string>(installed.InjectedAddons ?? new List<string>()),
                            InjectedIniFiles = new List<string>(installed.InjectedIniFiles ?? new List<string>()),
                            InjectedDirectory = installed.InjectedDirectory,
                            VulkanLayerInstalled = installed.VulkanLayerInstalled,
                            VulkanLayerTargetExePath = installed.VulkanLayerTargetExePath,
                            VulkanLayerArchitecture = installed.VulkanLayerArchitecture,
                            HostedByOptiScaler = installed.HostedByOptiScaler,
                            HostedBackupFile = installed.HostedBackupFile,
                            HostedPreviousLoadReshade = installed.HostedPreviousLoadReshade,
                            IsEmulatorGame = true,
                            EmulatorExePath = resolved.ExePath,
                            EmulatorName = resolved.EmulatorName,
                            UsePerGamePreset = true
                        };
                        ConfigStore.Save(game.Id, cfg);
                    }
                }
            }

            // Games with ReShade in their own folder: start from the platform / global preset once, then keep their own copy (a preset picked in the overlay is left alone).
            if (cfg != null && cfg.Enabled && !cfg.IsEmulatorGame)
            {
                Presets.ApplyAutomaticPresetPath(game, cfg, out _);
                return;
            }

            if (cfg == null || !cfg.IsEmulatorGame) return;

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                logger.Warn("ReShade Manager: the ReShade folder of '" + game.Name + "' no longer exists: " + dir);
                return;
            }

            // The game was switched to another emulator after ReShade was injected: do not touch the old folder.
            if (!cfg.ManualEmulatorMode)
            {
                var current = ReshadeEmulatorSupport.Resolve(PlayniteApi, game, sourceAction);
                var currentExe = !string.IsNullOrWhiteSpace(cfg.ManualExePath) && File.Exists(cfg.ManualExePath)
                    ? cfg.ManualExePath
                    : current.ExePath;
                if (current.IsEmulatorGame && !string.IsNullOrEmpty(currentExe) &&
                    !ReshadeEmulatorSupport.PathsEqual(Path.GetDirectoryName(currentExe), dir))
                {
                    NotifyInfo("reshade-manager-emulator-changed-" + game.Id,
                        "ReShade Manager: '" + game.Name + "' now starts a different emulator than the one ReShade was injected into. " +
                        "Open Manage ReShade for this game and inject again.");
                    return;
                }
            }

            if (cfg.DoNotUseReShadeForThisGame)
            {
                ApplyNoEffectsPreset(game, cfg);
                return;
            }

            if (!cfg.Enabled) return;

            RepairEmulatorInjection(cfg);

            string presetPath;
            ApplyPerGamePreset(game, cfg, out presetPath);

            // Per-game hotkeys live in the same shared ini, so they are applied at launch as well.
            var settings = Settings.Settings;
            var keys = new ReshadeHotkeySet
            {
                Overlay = ReshadeHotkeys.Resolve(cfg.HotkeyOverlay, settings.HotkeyOverlay),
                Effects = ReshadeHotkeys.Resolve(cfg.HotkeyEffects, settings.HotkeyEffects),
                Screenshot = ReshadeHotkeys.Resolve(cfg.HotkeyScreenshot, settings.HotkeyScreenshot)
            };
            try { new ReshadeInjectionService().ApplyHotkeysToGame(dir, keys); }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not apply hotkeys before launching '" + game.Name + "'"); }
        }

        /// <summary>Puts back the proxy DLL, add-ons and ReShade.ini if an emulator update deleted them.</summary>
        private void RepairEmulatorInjection(ReshadeGameConfig cfg)
        {
            try
            {
                var dir = cfg.InjectedDirectory;
                var folder = ResolveReshadeFolderForGame(cfg);
                if (!ReshadeLocalSource.TryValidate(folder, out _)) return;

                var injection = new ReshadeInjectionService();
                var settings = Settings.Settings;

                if (!cfg.VulkanLayerInstalled)
                {
                    var dllName = cfg.HostedByOptiScaler ? OptiScalerHost.HostedDllName : cfg.ProxyDllName;
                    if (!string.IsNullOrEmpty(dllName) && !File.Exists(Path.Combine(dir, dllName)))
                    {
                        var arch = cfg.ManualArchitecture;
                        var exeForArch = !string.IsNullOrEmpty(cfg.EmulatorExePath) ? cfg.EmulatorExePath : cfg.ManualExePath;
                        if (arch == GameArchitecture.Unknown && !string.IsNullOrEmpty(exeForArch) && File.Exists(exeForArch))
                            arch = injection.DetectArchitecture(exeForArch);

                        if (arch != GameArchitecture.Unknown)
                        {
                            var source = ReshadeLocalSource.GetDllPath(folder, arch);
                            if (File.Exists(source))
                            {
                                File.Copy(source, Path.Combine(dir, dllName), true);
                                logger.Info("ReShade Manager: restored " + dllName + " in " + dir);
                            }
                        }
                    }
                }

                if (cfg.InjectedAddons != null && cfg.InjectedAddons.Count > 0)
                {
                    List<ReshadeAddonInfo> available = null;
                    foreach (var name in cfg.InjectedAddons)
                    {
                        if (string.IsNullOrEmpty(name) || File.Exists(Path.Combine(dir, name))) continue;
                        if (available == null) available = ReshadeAddonScanner.Scan(ResolveAddonsFolder());
                        var match = available.FirstOrDefault(a => string.Equals(a.FileName, name, StringComparison.OrdinalIgnoreCase));
                        if (match != null) File.Copy(match.FullPath, Path.Combine(dir, name), true);
                    }
                }

                if (!File.Exists(Path.Combine(dir, "ReShade.ini")))
                {
                    var pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                    var bundledIni = Path.Combine(pluginDir, "Resources", "ReShade.ini");
                    injection.WriteGameReshadeIni(dir, folder, settings.EffectiveShadersFolder(), settings.EffectiveTexturesFolder(), bundledIni, null);
                    logger.Info("ReShade Manager: restored ReShade.ini in " + dir);
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not repair ReShade in " + cfg.InjectedDirectory);
            }
        }

        /// <summary>
        /// When the game ends, remember a preset the user switched to inside ReShade's overlay (ReShade writes the
        /// choice into ReShade.ini), so that game keeps using it next time instead of snapping back.
        /// </summary>
        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            base.OnGameStopped(args);
            try { RememberChosenPreset(args?.Game); }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not read the preset used by the game that just closed"); }
        }

        private void RememberChosenPreset(Game game)
        {
            if (game == null) return;
            var cfg = ConfigStore.Load(game.Id);
            if (cfg == null || !cfg.Enabled || !cfg.IsEmulatorGame || !cfg.UsePerGamePreset) return;

            var dir = cfg.InjectedDirectory;
            var configured = ReshadeEmulatorSupport.ReadPresetPath(dir);
            if (string.IsNullOrWhiteSpace(configured)) return;

            var chosen = configured.Trim().Trim('"');
            if (!Path.IsPathRooted(chosen)) chosen = Path.Combine(dir, chosen);

            // Still the file we selected, or the emulator folder's generic default: nothing to remember.
            if (ReshadeEmulatorSupport.PathsEqual(chosen, GetEffectivePresetPath(game.Id, cfg))) return;
            var auto = Presets.ResolveAutomatic(game, cfg);
            if (auto != null && ReshadeEmulatorSupport.PathsEqual(chosen, auto.Path)) return;
            if (ReshadeEmulatorSupport.PathsEqual(chosen, Path.Combine(dir, "ReShadePreset.ini"))) return;

            cfg.PresetFile = ReshadeEmulatorSupport.NormalizePath(chosen);
            ConfigStore.Save(game.Id, cfg);
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            base.OnApplicationStarted(args);
            PluginUpdate.Start(GetPluginUserDataPath(), PlayniteApi);
            PlayniteApi.Database.Games.ItemCollectionChanged += Games_ItemCollectionChanged;
            PlayniteApi.Database.Games.ItemUpdated += Games_ItemUpdated;
            try { InputManager.Current.PreProcessInput += OnPreProcessInput; } catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not register Playnite shortcut"); }
            InjectInstalledGames();

            // Keep the RenoDX game list fresh in the background so matching works instantly and offline later.
            if (Settings.Settings.AutoRenoDx)
            {
                _ = Task.Run(() =>
                {
                    try { string ignored; RenoDx.EnsureCatalog(false, out ignored); }
                    catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not refresh the RenoDX list"); }
                });
            }

            // Silent updates follow the user's check frequency exactly (no extra checks) and install what they find.
            var silent = Settings.Settings.SilentUpdates;
            if (silent ? !ShouldCheckForUpdateNow() : (!Settings.Settings.InstallUpdatesOnLaunch && !ShouldCheckForUpdateNow())) return;
            Application.Current?.Dispatcher?.BeginInvoke(new Action(async () =>
            {
                if (silent)
                {
                    var done = await RunManagedUpdatesAsync(true, null, null, true);
                    if (!string.IsNullOrWhiteSpace(done)) logger.Info("ReShade Manager silent update: " + done);
                    return;
                }

                // Startup checks are quiet: only a found (or installed) update is announced, never failures or "unknown" states.
                var summary = await RunManagedUpdatesAsync(Settings.Settings.InstallUpdatesOnLaunch, null, null, true);
                if (Settings.Settings.NotifyOnUpdateAvailable && !string.IsNullOrWhiteSpace(summary))
                    PlayniteApi.Notifications.Add(new NotificationMessage(
                        "reshade-manager-update-check", summary, NotificationType.Info, OpenUpdatesSection));
            }));
        }

        private readonly System.Threading.SemaphoreSlim updateGate = new System.Threading.SemaphoreSlim(1, 1);
        internal async Task<string> RunManagedUpdatesAsync(bool install, Action<string> status, Action<long, long> progress, bool quiet = false)
        {
            if (!await updateGate.WaitAsync(0)) return "An update check is already running.";
            try
            {
                var lines = new List<string>();
                var visitedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool failed = false;
                // Quiet runs (startup) keep failures out of the summary so they never raise a notification.
                Action<string> fail = line =>
                {
                    failed = true;
                    if (quiet) logger.Warn("ReShade Manager update check: " + line);
                    else lines.Add(line);
                };
                foreach (var addon in new[] { false, true })
                {
                    var folder = ResolveReshadeFolder(addon);
                    if (!ReshadeLocalSource.TryValidate(folder, out _)) continue;
                    var name = addon ? "ReShade Addon" : "ReShade";
                    if (!visitedFolders.Add(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    { fail(name + ": update failed: multiple builds share the same folder."); continue; }
                    try
                    {
                        status?.Invoke("Checking " + name + "…");
                        var latest = await Task.Run(() => ReshadeInstaller.GetLatest(addon));
                        var current = ReshadeInstaller.GetInstalledVersion(folder);
                        if (!string.IsNullOrEmpty(current) && !ReshadeInstaller.IsNewer(latest.Version, current))
                        {
                            // Do not notify when the installed build is already current.
                        }
                        else if (!install)
                        {
                            if (!string.IsNullOrEmpty(current)) lines.Add(name + ": update available: " + latest.Version + ".");
                            else if (!quiet) lines.Add(name + ": installed version unknown; latest is " + latest.Version + ".");
                        }
                        else
                            lines.Add(name + ": " + await InstallLatestReshadeAsync(true, status, progress, addon));
                    }
                    catch (Exception ex) { fail(name + ": check/update failed: " + ex.Message); }
                }

                // Shader packs and add-ons that were installed through this extension.
                foreach (var package in ManagedPackages)
                {
                    try
                    {
                        var installed = package.IsAddon ? IsAddonPackageInstalled(package.Name) : IsShaderPackageInstalled(package.Name);
                        if (!installed) continue;

                        status?.Invoke("Checking " + package.Name + "…");
                        var latest = await Task.Run(() => package.IsAddon
                            ? ReshadeInstaller.GetLatestGitHubReleaseTag(package.RepositoryUrl)
                            : ReshadeInstaller.GetGitHubHeadSha(package.RepositoryUrl));
                        var current = GetPackageVersion(package.IsAddon, package.Name);
                        if (!string.IsNullOrEmpty(current) && string.Equals(current, latest, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!install)
                        {
                            if (string.IsNullOrEmpty(current))
                            {
                                if (!quiet) lines.Add(package.Name + ": installed version unknown; latest is " + ShortVersion(latest) + ".");
                            }
                            else
                                lines.Add(package.Name + ": update available: " + ShortVersion(latest) + ".");
                        }
                        else if (package.IsAddon)
                            lines.Add(package.Name + ": " + await InstallGitHubAddonRepositoryAsync(package.Name, package.RepositoryUrl, package.AssetPattern, status, progress));
                        else
                            lines.Add(package.Name + ": " + await InstallGitHubShaderRepositoryAsync(package.Name, package.RepositoryUrl, status, progress));
                    }
                    catch (Exception ex) { fail(package.Name + ": check/update failed: " + ex.Message); }
                }

                if (!failed) { Settings.Settings.LastUpdateCheckUtc = DateTime.UtcNow; SavePluginSettings(Settings.Settings); }
                return string.Join("\n", lines);
            }
            finally { updateGate.Release(); }
        }

        /// <summary>
        /// Returns true when the configured update frequency says we should hit reshade.me right now.
        /// </summary>
        private bool ShouldCheckForUpdateNow()
        {
            var s = Settings.Settings;
            switch (s.UpdateCheck)
            {
                case ReShadeInjectorSettings.UpdateCheckFrequency.Never:
                    return false;
                case ReShadeInjectorSettings.UpdateCheckFrequency.OnLaunch:
                    return true;
                case ReShadeInjectorSettings.UpdateCheckFrequency.Weekly:
                    return !s.LastUpdateCheckUtc.HasValue ||
                           (DateTime.UtcNow - s.LastUpdateCheckUtc.Value) >= TimeSpan.FromDays(7);
                case ReShadeInjectorSettings.UpdateCheckFrequency.Monthly:
                    return !s.LastUpdateCheckUtc.HasValue ||
                           (DateTime.UtcNow - s.LastUpdateCheckUtc.Value) >= TimeSpan.FromDays(30);
                default:
                    return false;
            }
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            try
            {
                PlayniteApi.Database.Games.ItemCollectionChanged -= Games_ItemCollectionChanged;
                PlayniteApi.Database.Games.ItemUpdated -= Games_ItemUpdated;
                InputManager.Current.PreProcessInput -= OnPreProcessInput;
            }
            catch { }
            base.OnApplicationStopped(args);
        }

        private void OnPreProcessInput(object sender, PreProcessInputEventArgs e)
        {
            if (hotkeyHandling) return;
            var keyEvent = e?.StagingItem?.Input as KeyEventArgs;
            // Only react to a real key-down; PreProcessInput is also raised for key-up and other stages.
            if (keyEvent == null) return;
            // Playnite Fullscreen turns controller buttons into synthetic key events, and unmapped buttons
            // arrive as Key.None. Reading IsDown/IsRepeat on those makes WPF validate the key and throw
            // InvalidEnumArgumentException, which Playnite reports as a crash. Ignore them.
            try
            {
                var rawKey = keyEvent.Key == Key.System ? keyEvent.SystemKey : keyEvent.Key;
                if (rawKey == Key.None) return;
                if (keyEvent.IsRepeat || !keyEvent.IsDown) return;
            }
            catch { return; }
            if (keyEvent.RoutedEvent != null && keyEvent.RoutedEvent != Keyboard.KeyDownEvent && keyEvent.RoutedEvent != Keyboard.PreviewKeyDownEvent)
                return;

            var focused = Keyboard.FocusedElement;
            if (focused is TextBoxBase || focused is PasswordBox || focused is ComboBox) return;

            var settings = Settings.Settings;
            if (settings == null) return;

            var gameHotkey = settings.PlayniteMenuHotkey;
            var settingsHotkey = settings.GlobalSettingsHotkey;
            var isGameHotkey = !string.IsNullOrWhiteSpace(gameHotkey)
                && !string.Equals(gameHotkey, "None", StringComparison.OrdinalIgnoreCase)
                && PlayniteHotkey.Matches(gameHotkey, keyEvent);
            var isSettingsHotkey = !string.IsNullOrWhiteSpace(settingsHotkey)
                && !string.Equals(settingsHotkey, "None", StringComparison.OrdinalIgnoreCase)
                && PlayniteHotkey.Matches(settingsHotkey, keyEvent);

            if (!isGameHotkey && !isSettingsHotkey) return;

            keyEvent.Handled = true;
            hotkeyHandling = true;
            try
            {
                if (isSettingsHotkey)
                {
                    try
                    {
                        if (openSettingsWindow != null && openSettingsWindow.IsVisible)
                            openSettingsWindow.Close();
                        else
                            OpenGlobalSettingsWindow();
                    }
                    catch (Exception ex) { logger.Error(ex, "ReShade Manager: global settings shortcut failed"); }
                    return;
                }

                if (openGameWindow != null && openGameWindow.IsVisible)
                {
                    try { openGameWindow.Close(); }
                    catch (Exception ex) { logger.Error(ex, "ReShade Manager: closing game settings shortcut failed"); }
                    return;
                }

                if (!HasUsableReshadeBuild()) return;
                var game = PlayniteApi.MainView.SelectedGames?.FirstOrDefault();
                if (game == null) return;
                try { OpenGameReshadeWindow(game); }
                catch (Exception ex) { logger.Error(ex, "ReShade Manager: Playnite shortcut failed"); }
            }
            finally
            {
                // Clear after the current input pipeline finishes so a second stage of the same key does not re-fire.
                Application.Current?.Dispatcher?.BeginInvoke(new Action(() => hotkeyHandling = false),
                    System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        public override void OnGameInstalled(OnGameInstalledEventArgs args)
        {
            if (Settings.Settings.AutoInjectOnInstall && args?.Game != null) ScheduleAutoInject(args.Game);
        }

        private void Games_ItemCollectionChanged(object sender, ItemCollectionChangedEventArgs<Game> e)
        {
            if (!Settings.Settings.AutoInjectOnInstall) return;
            if (e?.AddedItems != null) foreach (var game in e.AddedItems) ScheduleAutoInject(game);
        }

        private void Games_ItemUpdated(object sender, ItemUpdatedEventArgs<Game> e)
        {
            if (!Settings.Settings.AutoInjectOnInstall || e?.UpdatedItems == null) return;
            foreach (var update in e.UpdatedItems) if (update?.NewData != null) ScheduleAutoInject(update.NewData);
        }

        private void ScheduleAutoInject(Game game)
        {
            if (game == null || !autoInjectPending.TryAdd(game.Id, 0)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    // Run after OptiScaler's bounded install-path retries so it can
                    // claim the proxy first; ReShade then hosts through OptiScaler
                    // or uses the DXVK/Vulkan-layer path when appropriate.
                    await Task.Delay(30000).ConfigureAwait(false);
                    var current = PlayniteApi.Database.Games.Get(game.Id);
                    if (current == null) return;
                    var operation = Application.Current.Dispatcher.InvokeAsync(() => TryAutoInjectAsync(current));
                    await operation.Task.Unwrap();
                }
                catch (Exception ex) { logger.Warn(ex, "ReShade Manager: automatic injection scheduling failed"); }
                finally { autoInjectPending.TryRemove(game.Id, out _); }
            });
        }

        private async Task TryAutoInjectAsync(Game game)
        {
            try
            {
                if (!Settings.Settings.AutoInjectOnInstall || !HasUsableReshadeBuild()) return;
                var existing = ConfigStore.Load(game.Id);
                // InstalledVersion stays after Remove, so a game the user removed ReShade from is left alone.
                if (existing != null && (existing.Enabled || existing.DoNotUseReShadeForThisGame ||
                                         !string.IsNullOrEmpty(existing.InstalledVersion))) return;
                var skipReason = OnlineGameGuard.SkipReason(game, game.InstallDirectory);
                if (skipReason != null)
                {
                    logger.Info($"ReShade Manager: auto-inject skipped for '{game.Name}' — {skipReason}.");
                    return;
                }
                var vm = new GameSettingsViewModel(this, game);
                vm.Detect();
                await vm.AutoInjectAsync();
            }
            catch (Exception ex) { logger.Warn(ex, "ReShade Manager: auto-inject failed for " + game.Name); }
        }

        /// <summary>Injects games that were already installed, one at a time. Emulated games are left to the user.</summary>
        private void InjectInstalledGames()
        {
            Application.Current?.Dispatcher?.BeginInvoke(new Action(async () =>
            {
                try
                {
                    // Give OptiScaler Manager time to go first, so ReShade can load through it.
                    await Task.Delay(90000);
                    foreach (var game in PlayniteApi.Database.Games.ToList())
                    {
                        if (!Settings.Settings.AutoInjectOnInstall) return;
                        if (!game.IsInstalled || string.IsNullOrWhiteSpace(game.InstallDirectory) ||
                            !System.IO.Directory.Exists(game.InstallDirectory)) continue;
                        if (game.GameActions?.Any(a => a.Type == GameActionType.Emulator) == true) continue;
                        if (!autoInjectPending.TryAdd(game.Id, 0)) continue;
                        try { await TryAutoInjectAsync(game); }
                        finally { autoInjectPending.TryRemove(game.Id, out _); }
                        await Task.Delay(1000);
                    }
                }
                catch (Exception ex) { logger.Warn(ex, "ReShade Manager: injecting installed games failed"); }
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private ReShadeInjectorSettingsView openSettingsView;
        private bool showUpdatesOnOpen;

        /// <summary>Click action of the update notifications: global settings with the Updates section open.</summary>
        private void OpenUpdatesSection()
        {
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (openSettingsWindow?.IsVisible == true && openSettingsView != null)
                {
                    openSettingsView.ShowUpdates();
                    openSettingsWindow.Activate();
                    return;
                }
                showUpdatesOnOpen = true;
                OpenGlobalSettingsWindow();
            }));
        }

        public void OpenGlobalSettingsWindow()
        {
            if (openSettingsWindow != null)
            {
                try
                {
                    if (openSettingsWindow.IsVisible)
                    {
                        openSettingsWindow.Close();
                        return;
                    }
                }
                catch { }
                openSettingsWindow = null;
            }

            Settings.BeginEdit();
            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = true
            });
            window.Title = "ReShade Manager — Settings";
            window.Width = 760;
            window.Height = 820;
            window.MinWidth = 620;
            window.MinHeight = 520;
            window.ResizeMode = ResizeMode.CanResize;
            AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            window.SetResourceReference(Control.BackgroundProperty, "ReShadeBg");
            System.ComponentModel.PropertyChangedEventHandler updateSettingsAppearance = (sender, args) =>
            {
                if (string.IsNullOrEmpty(args.PropertyName) ||
                    args.PropertyName == nameof(ReShadeInjectorSettings.ThemePreset) ||
                    args.PropertyName == nameof(ReShadeInjectorSettings.GlassEffect))
                    AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            };
            Settings.Settings.PropertyChanged += updateSettingsAppearance;
            window.AllowsTransparency = false;
            var dock = new DockPanel();
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(10)
            };
            var save = new Button { Content = "Save", MinWidth = 90, Margin = new Thickness(4) };
            var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(4) };
            save.Click += (s, e) => { Settings.EndEdit(); window.DialogResult = true; window.Close(); };
            cancel.Click += (s, e) => { Settings.CancelEdit(); window.DialogResult = false; window.Close(); };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);
            dock.Children.Add(buttons);
            var settingsView = new ReShadeInjectorSettingsView { DataContext = Settings };
            openSettingsView = settingsView;
            if (showUpdatesOnOpen) { showUpdatesOnOpen = false; settingsView.ShowUpdates(); }
            var buttonStyle = settingsView.TryFindResource("GlobalSettingsButton") as Style;
            if (buttonStyle != null)
            {
                save.Style = buttonStyle;
                save.SetResourceReference(Control.BackgroundProperty, "UiPrimary");
                save.SetResourceReference(Control.ForegroundProperty, "UiPrimaryText");
                cancel.Style = buttonStyle;
            }
            dock.Children.Add(settingsView);
            window.Content = dock;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Loaded += (_, __) =>
            {
                try
                {
                    var work = SystemParameters.WorkArea;
                    window.Left = work.Left + Math.Max(0, (work.Width - window.ActualWidth) / 2);
                    window.Top = work.Top + Math.Max(0, (work.Height - window.ActualHeight) / 2);
                }
                catch { }
            };

            openSettingsWindow = window;
            window.Closed += (s, e) =>
            {
                Settings.Settings.PropertyChanged -= updateSettingsAppearance;
                if (ReferenceEquals(openSettingsWindow, window)) openSettingsWindow = null;
            };

            window.ShowDialog();
            if (window.DialogResult != true) Settings.CancelEdit();
        }

        private void OpenGameReshadeWindow(Game game)
        {
            if (game == null) return;

            // Toggle: if the same game panel is already open, close it (menu + shortcut both use this).
            if (openGameWindow != null && openGameWindowGameId == game.Id)
            {
                try
                {
                    if (openGameWindow.IsVisible)
                    {
                        openGameWindow.Close();
                        return;
                    }
                }
                catch { }
                openGameWindow = null;
            }

            var vm = new GameSettingsViewModel(this, game);
            var view = new GameSettingsView { DataContext = vm };
            AppearancePalette.Apply(view, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            System.ComponentModel.PropertyChangedEventHandler updateGameAppearance = (sender, args) =>
            {
                if (string.IsNullOrEmpty(args.PropertyName) ||
                    args.PropertyName == nameof(ReShadeInjectorSettings.ThemePreset) ||
                    args.PropertyName == nameof(ReShadeInjectorSettings.GlassEffect))
                {
                    AppearancePalette.Apply(view, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
                    var ownerWindow = Window.GetWindow(view);
                    if (ownerWindow != null) AppearancePalette.Apply(ownerWindow, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
                }
            };
            Settings.Settings.PropertyChanged += updateGameAppearance;

            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = false
            });

            window.Title = $"ReShade Manager — {game.Name}";
            window.Content = view;
            AppearancePalette.Apply(window, Settings.Settings.ThemePreset, Settings.Settings.GlassEffect);
            window.SetResourceReference(Control.BackgroundProperty, "ReShadeBg");
            window.Width = 520;
            window.MinWidth = 520;
            window.SizeToContent = SizeToContent.Height;
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;

            try
            {
                window.Owner = PlayniteApi.Dialogs.GetCurrentAppWindow();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not resolve current app window");
                window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            vm.CloseRequested = () => window.Close();

            // Hotkey while the dialog is focused (ShowDialog owns input) — same binding closes it.
            window.PreviewKeyDown += (s, e) =>
            {
                try
                {
                    var hk = Settings?.Settings?.PlayniteMenuHotkey;
                    if (!string.IsNullOrWhiteSpace(hk)
                        && !string.Equals(hk, "None", StringComparison.OrdinalIgnoreCase)
                        && PlayniteHotkey.Matches(hk, e))
                    {
                        e.Handled = true;
                        window.Close();
                    }
                }
                catch { }
            };


            // Show the window immediately. Detect() can take several seconds on large
            // game EXEs (embedded API string scan), so running it before ShowDialog
            // made the panel feel frozen for ~5s.
            vm.StatusText = "Detecting…";
            vm.DetectedApiText = "Detecting…";
            vm.DetectedArchitectureText = "Detecting…";

            openGameWindow = window;
            openGameWindowGameId = game.Id;
            window.Closed += (s, e) =>
            {
                Settings.Settings.PropertyChanged -= updateGameAppearance;
                if (ReferenceEquals(openGameWindow, window))
                {
                    openGameWindow = null;
                    openGameWindowGameId = Guid.Empty;
                }
            };

            window.Loaded += (_, __) =>
            {
                try
                {
                    vm.Detect();
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "ReShade Manager: Detect() failed on window open");
                    vm.StatusText = $"Couldn't check ReShade status for this game: {ex.Message}";
                }
            };

            window.ShowDialog();
        }

        private void SafeShowError(string message, Exception ex)
        {
            try
            {
                PlayniteApi.Dialogs.ShowErrorMessage($"{message}\n\n{ex.Message}", "ReShade Manager");
            }
            catch { }
        }
    }
}
