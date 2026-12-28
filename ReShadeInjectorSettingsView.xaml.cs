using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.ComponentModel;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Playnite.SDK;

namespace ReShadeInjector
{
    public partial class ReShadeInjectorSettingsView : UserControl
    {
        public const string ReshadeDownloadUrl = "https://reshade.me/";

        /// <summary>Opens the Updates section (used when an update notification is clicked).</summary>
        public void ShowUpdates()
        {
            Dispatcher.BeginInvoke(new System.Action(() =>
            {
                UpdatesSection.IsExpanded = true;
                UpdatesSection.BringIntoView();
            }), System.Windows.Threading.DispatcherPriority.ContextIdle);
        }

        public ReShadeInjectorSettingsView()
        {
            InitializeComponent();
            Loaded += (_, __) => AttachAppearanceSettings();
            Unloaded += (_, __) => DetachAppearanceSettings();
            DataContextChanged += (_, __) =>
            {
                if (IsLoaded) AttachAppearanceSettings();
            };
        }

        private ReShadeInjectorSettingsViewModel Vm => DataContext as ReShadeInjectorSettingsViewModel;
        private ReShadeInjectorSettings appearanceSettings;

        private void AttachAppearanceSettings()
        {
            var settings = Vm?.Settings;
            if (!ReferenceEquals(appearanceSettings, settings))
            {
                DetachAppearanceSettings();
                appearanceSettings = settings;
                if (appearanceSettings != null)
                    appearanceSettings.PropertyChanged += AppearanceSettingsChanged;
            }
            AppearancePalette.Apply(this, appearanceSettings?.ThemePreset, appearanceSettings?.GlassEffect == true);
        }

        private void DetachAppearanceSettings()
        {
            if (appearanceSettings != null)
                appearanceSettings.PropertyChanged -= AppearanceSettingsChanged;
            appearanceSettings = null;
        }

        private void AppearanceSettingsChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) ||
                e.PropertyName == nameof(ReShadeInjectorSettings.ThemePreset) ||
                e.PropertyName == nameof(ReShadeInjectorSettings.GlassEffect))
                AppearancePalette.Apply(this, appearanceSettings?.ThemePreset, appearanceSettings?.GlassEffect == true);
        }

        private void CapturePlayniteHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = Vm;
            if (vm == null || !PlayniteHotkey.TryCapture(e, out var binding)) return;
            vm.Settings.PlayniteMenuHotkey = binding;
            e.Handled = true;
        }

        private void ClearPlayniteHotkey_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm != null) vm.Settings.PlayniteMenuHotkey = "None";
        }

        private void CaptureGlobalSettingsHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var vm = Vm;
            if (vm == null || !PlayniteHotkey.TryCapture(e, out var binding)) return;
            vm.Settings.GlobalSettingsHotkey = binding;
            e.Handled = true;
        }

        private void ClearGlobalSettingsHotkey_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm != null) vm.Settings.GlobalSettingsHotkey = "None";
        }

        private void OpenReshadeDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = ReshadeDownloadUrl, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open browser:\n" + ex.Message, "ReShade Manager");
            }
        }

        private void OpenShaderRepository_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            Uri uri;
            var url = button?.Tag as string;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the GitHub repository:\n" + ex.Message, "ReShade Manager");
            }
        }

        private async void InstallShaders_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm == null) return;
            var api = vm.GetPlayniteApi();
            if (api == null) return;

            var archive = api.Dialogs.SelectFile("Shader pack archive|*.zip;*.7z|All files|*.*");
            if (string.IsNullOrEmpty(archive) || !File.Exists(archive)) return;

            var target = ResolveShadersTarget(vm);
            if (string.IsNullOrEmpty(target)) return;

            try
            {
                IsEnabled = false;
                var outcome = await PackImportUi.RunAsync(vm.Plugin, archive, target,
                    () => ResolveTexturesTarget(vm, target), vm.Plugin.ResolveAddonsFolder(), false);
                vm.RefreshFolderStatusPublic();
                api.Dialogs.ShowMessage(outcome.Summary, "ReShade Manager");
            }
            catch (Exception ex)
            {
                api.Dialogs.ShowErrorMessage("Shader install failed:\n" + ex.Message, "ReShade Manager");
            }
            finally
            {
                IsEnabled = true;
            }
        }

        private async void InstallShadersFromFolder_Click(object sender, RoutedEventArgs e)
        {
            var vm = Vm;
            if (vm == null) return;
            var api = vm.GetPlayniteApi();
            if (api == null) return;

            var source = api.Dialogs.SelectFolder();
            if (string.IsNullOrEmpty(source) || !Directory.Exists(source)) return;

            var target = ResolveShadersTarget(vm);
            if (string.IsNullOrEmpty(target)) return;

            try
            {
                IsEnabled = false;
                var outcome = await PackImportUi.RunAsync(vm.Plugin, source, target,
                    () => ResolveTexturesTarget(vm, target), vm.Plugin.ResolveAddonsFolder(), false);
                vm.RefreshFolderStatusPublic();
                api.Dialogs.ShowMessage(outcome.Summary, "ReShade Manager");
            }
            catch (Exception ex)
            {
                api.Dialogs.ShowErrorMessage("Shader install failed:\n" + ex.Message, "ReShade Manager");
            }
            finally
            {
                IsEnabled = true;
            }
        }

        /// <summary>Textures go to the saved textures folder, or one next to the shaders folder (remembered once used).</summary>
        private static string ResolveTexturesTarget(ReShadeInjectorSettingsViewModel vm, string shadersTarget)
        {
            var textures = vm.Settings.TexturesFolderPath;
            if (!string.IsNullOrWhiteSpace(textures)) return textures;

            textures = shadersTarget.EndsWith("Shaders", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Path.GetDirectoryName(shadersTarget) ?? shadersTarget, "Textures")
                : Path.Combine(shadersTarget, "Textures");
            vm.Settings.TexturesFolderPath = textures;
            return textures;
        }

        /// <summary>
        /// Destination for shader installs: saved path if set, otherwise the conventional
        /// default next to the ReShade build (created on demand).
        /// </summary>
        private static string ResolveShadersTarget(ReShadeInjectorSettingsViewModel vm)
        {
            var target = vm.Settings.ShadersFolderPath;
            if (!string.IsNullOrWhiteSpace(target))
            {
                Directory.CreateDirectory(target);
                return target;
            }

            // Prefer the already-resolved display path / default under ReShade.
            target = vm.DisplayShadersFolderPath;
            if (string.IsNullOrWhiteSpace(target))
                return null;

            Directory.CreateDirectory(target);
            vm.Settings.ShadersFolderPath = target;
            return target;
        }

        private static void ExtractShaderPack(string archivePath, string shadersTarget, ReShadeInjectorSettingsViewModel vm)
        {
            var temp = Path.Combine(Path.GetTempPath(), "reshade_shaders_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                if (string.Equals(Path.GetExtension(archivePath), ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ZipFile.ExtractToDirectory(archivePath, temp);
                }
                else
                {
                    // .7z (and anything else) via the bundled 7za
                    var seven = Find7za();
                    if (seven == null)
                        throw new InvalidOperationException(
                            "Need 7za.exe to unpack this archive. It ships in the extension's Tools folder.");

                    var psi = new ProcessStartInfo
                    {
                        FileName = seven,
                        Arguments = "x \"" + archivePath + "\" -o\"" + temp + "\" -y",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) throw new InvalidOperationException("Failed to start 7za.");
                        p.StandardOutput.ReadToEnd();
                        p.StandardError.ReadToEnd();
                        p.WaitForExit(120000);
                        if (p.ExitCode != 0)
                            throw new InvalidOperationException("7za failed (exit " + p.ExitCode + ").");
                    }
                }

                // Find a folder that looks like Shaders (contains .fx) or use root
                string shaderSrc = null;
                string textureSrc = null;

                var fxFiles = Directory.EnumerateFiles(temp, "*.fx", SearchOption.AllDirectories).Take(1).ToList();
                if (fxFiles.Count > 0)
                {
                    // Prefer a directory named Shaders
                    var shadersDir = Directory.EnumerateDirectories(temp, "Shaders", SearchOption.AllDirectories).FirstOrDefault();
                    shaderSrc = shadersDir ?? Path.GetDirectoryName(fxFiles[0]);
                }
                else
                {
                    shaderSrc = temp;
                }

                var texturesDir = Directory.EnumerateDirectories(temp, "Textures", SearchOption.AllDirectories).FirstOrDefault();
                if (texturesDir != null)
                    textureSrc = texturesDir;

                Directory.CreateDirectory(shadersTarget);
                CopyDirMerge(shaderSrc, shadersTarget);

                if (textureSrc != null)
                {
                    var texTarget = vm.Settings.TexturesFolderPath;
                    if (string.IsNullOrWhiteSpace(texTarget))
                    {
                        // Default next to shaders: .../Textures if shaders ends with Shaders
                        if (shadersTarget.EndsWith("Shaders", StringComparison.OrdinalIgnoreCase))
                            texTarget = Path.Combine(Path.GetDirectoryName(shadersTarget) ?? shadersTarget, "Textures");
                        else
                            texTarget = Path.Combine(shadersTarget, "Textures");
                        vm.Settings.TexturesFolderPath = texTarget;
                    }
                    Directory.CreateDirectory(texTarget);
                    CopyDirMerge(textureSrc, texTarget);
                }
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }

        private static void CopyDirMerge(string src, string dest)
        {
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
            foreach (var dir in Directory.GetDirectories(src))
                CopyDirMerge(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }

        private static string Find7za()
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            var candidates = new[]
            {
                Path.Combine(dir, "Tools", "7za.exe"),
                Path.Combine(dir, "7za.exe"),
                Path.Combine(dir, "Tools", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7za.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7za.exe"),
            };
            return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
        }
    }
}
