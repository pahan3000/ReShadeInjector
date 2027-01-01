using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ReShadeInjector.ReShade
{
    /// <summary>
    /// Installs ReShade as a Vulkan layer scoped to one specific game, instead of a
    /// per-game proxy DLL. Used for native-Vulkan games, and for D3D9-12 games where
    /// DXVK is already occupying the proxy-DLL slot (see <see cref="IsDxvkPresent"/>).
    ///
    /// IMPORTANT — this is deliberately NOT a bare global Vulkan implicit layer.
    /// An earlier version of this service registered ReShade's own manifest directly
    /// under ImplicitLayers, which the Vulkan loader auto-loads into *every*
    /// Vulkan-touching process on the machine — including plain D3D games, because
    /// NVIDIA's driver creates an incidental Vulkan instance in many D3D titles for
    /// its own overlay/telemetry features. ReShade's DllMain then only gates on
    /// "does a ReShade.ini already exist next to this process's exe?" — a check that
    /// any *unrelated* game with its own classic proxy-DLL ReShade install already
    /// satisfies, for a completely different reason. That combination attaches
    /// ReShade to an incidental, non-swapchain-bearing Vulkan instance in a random
    /// other game and crashes it.
    ///
    /// The fix uses a real Vulkan loader feature (see
    /// KhronosGroup/Vulkan-Loader docs/LoaderLayerInterface.md, "Override Meta-Layer",
    /// and loader.c's app_keys handling): a meta-layer literally named
    /// "VK_LAYER_LUNARG_override" can list `app_keys` — full executable paths it is
    /// restricted to — and `component_layers` it activates only for those paths.
    /// So instead of registering "VK_LAYER_reshade" itself as an implicit (auto-load-
    /// everywhere) layer, it's registered as an *explicit* layer (discoverable by
    /// name, never auto-loaded on its own), and a small per-game override-layer
    /// manifest is what actually turns it on — scoped via app_keys to exactly the
    /// one target exe. Every other process on the machine, including any other game
    /// with its own classic ReShade.ini, never has "VK_LAYER_reshade" instantiated in
    /// it at all.
    ///
    /// Per game this writes/registers:
    ///   - Once per architecture (shared): ReShade32/64.dll + ReShade32/64.json under
    ///     %ProgramData%\ReShade, registered under
    ///     HKLM\SOFTWARE\Khronos\Vulkan\ExplicitLayers (Wow6432Node for 32-bit on a
    ///     64-bit OS).
    ///   - Per game: a small override_<hash>.json next to it, registered under
    ///     ...\Vulkan\ImplicitLayers, with app_keys = [that game's exe path] and
    ///     component_layers = ["VK_LAYER_reshade"].
    ///
    /// Both registry hives require elevation, so — same as ReShade's own Setup.exe —
    /// this always runs through an elevated helper process; expect a UAC prompt.
    /// </summary>
    public static class ReshadeVulkanLayerService
    {
        public static string CommonPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReShade");

        /// <summary>
        /// True if a d3d9.dll, dxgi.dll, or d3d11.dll already sitting in the game folder
        /// identifies itself (via its PE version resource) as DXVK — the same check
        /// ReShade's own Setup.exe uses to decide "default to Vulkan" for a D3D9-12 title.
        /// </summary>
        public static bool IsDxvkPresent(string gameDir)
        {
            if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
                return false;

            // GTX 16 ray tracing runs the game on Vulkan too, so it is treated the same as DXVK.
            // With OptiScaler in the folder, ReShade is loaded by OptiScaler (Direct3D 12) instead.
            if (IsRtLayerPresent(gameDir))
                return !OptiScalerHost.Detect(gameDir).Present;

            return GetModuleProductName(Path.Combine(gameDir, "d3d9.dll")) == "DXVK"
                || GetModuleProductName(Path.Combine(gameDir, "dxgi.dll")) == "DXVK"
                || GetModuleProductName(Path.Combine(gameDir, "d3d11.dll")) == "DXVK";
        }

        /// <summary>True when Playnite Overlay has put its GTX 16 ray tracing files in the folder.</summary>
        public static bool IsRtLayerPresent(string gameDir) =>
            !string.IsNullOrEmpty(gameDir) &&
            (File.Exists(Path.Combine(gameDir, "dxgi.dll.gtx16_ours")) ||
             File.Exists(Path.Combine(gameDir, "d3d12.dll.gtx16_ours")));

        /// <summary>
        /// The ray tracing setup keeps the game's own files as *.gtx16_backup and puts them back when it is switched off.
        /// An old ReShade kept that way would return next to the Vulkan layer, so it is deleted.
        /// </summary>
        public static void DropStashedReShade(string gameDir)
        {
            if (!IsRtLayerPresent(gameDir)) return;
            foreach (var name in new[] { "dxgi.dll", "d3d12.dll", "d3d11.dll", "winmm.dll", "version.dll" })
            {
                var file = Path.Combine(gameDir, name);
                var backup = file + ".gtx16_backup";
                try
                {
                    if (!OptiScalerHost.IsReShadeBinary(backup)) continue;
                    // Without its backup, the ray tracing file must be marked as added or it would never be removed.
                    if (File.Exists(file)) File.WriteAllText(file + ".gtx16_added", "added by Playnite Overlay");
                    File.Delete(backup);
                }
                catch (IOException) { /* the game is running: leave it */ }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static string GetModuleProductName(string path)
        {
            try
            {
                return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).ProductName : null;
            }
            catch
            {
                // Locked file, malformed version resource, etc. — treat as "not DXVK".
                return null;
            }
        }

        private static string LayerModuleName(GameArchitecture arch) =>
            arch == GameArchitecture.X64 ? "ReShade64" : "ReShade32";

        private static bool UseWow6432Node(GameArchitecture arch) =>
            Environment.Is64BitOperatingSystem && arch == GameArchitecture.X86;

        private static string ExplicitLayersKeyPath(GameArchitecture arch) =>
            UseWow6432Node(arch)
                ? @"HKLM:\SOFTWARE\WOW6432Node\Khronos\Vulkan\ExplicitLayers"
                : @"HKLM:\SOFTWARE\Khronos\Vulkan\ExplicitLayers";

        private static string ImplicitLayersKeyPath(GameArchitecture arch) =>
            UseWow6432Node(arch)
                ? @"HKLM:\SOFTWARE\WOW6432Node\Khronos\Vulkan\ImplicitLayers"
                : @"HKLM:\SOFTWARE\Khronos\Vulkan\ImplicitLayers";

        /// <summary>Stable, filesystem-safe id for a given exe path's override manifest.</summary>
        private static string ExeKey(string exePath)
        {
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(exePath.ToLowerInvariant()));
                return BitConverter.ToString(hash).Replace("-", "").Substring(0, 16);
            }
        }

        private static string ComponentLayerManifest(string dllFileName)
        {
            // "VK_LAYER_reshade" is the identifier ReShade's own compiled binary answers
            // to; everything else here is just what the schema requires for a well-formed
            // layer entry. Registered under ExplicitLayers, so this alone never auto-loads
            // — only a matching override-layer's component_layers reference activates it.
            return
"{\n" +
"    \"file_format_version\": \"1.1.1\",\n" +
"    \"layer\": {\n" +
"        \"name\": \"VK_LAYER_reshade\",\n" +
"        \"type\": \"GLOBAL\",\n" +
"        \"library_path\": \".\\\\" + dllFileName + "\",\n" +
"        \"api_version\": \"1.3.0\",\n" +
"        \"implementation_version\": \"1\",\n" +
"        \"description\": \"ReShade post-processing layer (installed by Playnite ReShade Manager)\",\n" +
"        \"disable_environment\": {\n" +
"            \"DISABLE_VK_LAYER_reshade_1\": \"1\"\n" +
"        }\n" +
"    }\n" +
"}\n";
        }

        private static string OverrideLayerManifest(string targetExePath)
        {
            var escapedExe = targetExePath.Replace("\\", "\\\\");
            return
"{\n" +
"    \"file_format_version\": \"1.1.1\",\n" +
"    \"layer\": {\n" +
"        \"name\": \"VK_LAYER_LUNARG_override\",\n" +
"        \"type\": \"GLOBAL\",\n" +
"        \"api_version\": \"1.3.0\",\n" +
"        \"implementation_version\": \"1\",\n" +
"        \"description\": \"Scopes ReShade's Vulkan layer to one game (added by Playnite ReShade Manager)\",\n" +
"        \"component_layers\": [\"VK_LAYER_reshade\"],\n" +
"        \"app_keys\": [\"" + escapedExe + "\"]\n" +
"    }\n" +
"}\n";
        }

        private static string PsQuote(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        /// <summary>
        /// Ensures the shared ReShade component layer is registered (Explicit, so it
        /// never auto-loads on its own), then writes/registers an override-layer
        /// manifest scoped via app_keys to exactly <paramref name="targetExePath"/>.
        /// Idempotent — safe to call again for the same exe.
        /// </summary>
        public static bool InstallAndAddApp(string reshadeFolderPath, string targetExePath, GameArchitecture arch, out string error)
        {
            if (arch == GameArchitecture.Unknown)
            {
                error = "Could not determine game architecture — refusing to guess which ReShade Vulkan layer build to use.";
                return false;
            }
            if (string.IsNullOrEmpty(targetExePath))
            {
                error = "No resolvable game executable to scope the Vulkan layer to.";
                return false;
            }

            var moduleName = LayerModuleName(arch);
            var srcDll = ReshadeLocalSource.GetDllPath(reshadeFolderPath, arch);
            if (!File.Exists(srcDll))
            {
                error = $"ReShade build missing expected file: {srcDll}";
                return false;
            }

            var common = CommonPath;
            var destDll = Path.Combine(common, moduleName + ".dll");
            var destComponentJson = Path.Combine(common, moduleName + ".json");
            var explicitRegKey = ExplicitLayersKeyPath(arch);
            var componentManifest = ComponentLayerManifest(moduleName + ".dll");

            var overrideFileName = "override_" + ExeKey(targetExePath) + ".json";
            var destOverrideJson = Path.Combine(common, overrideFileName);
            var implicitRegKey = ImplicitLayersKeyPath(arch);
            var overrideManifest = OverrideLayerManifest(targetExePath);

            var script = new StringBuilder();
            script.AppendLine("$ErrorActionPreference = 'Stop'");
            script.AppendLine($"New-Item -ItemType Directory -Force -Path {PsQuote(common)} | Out-Null");
            script.AppendLine($"Copy-Item -LiteralPath {PsQuote(srcDll)} -Destination {PsQuote(destDll)} -Force");
            script.AppendLine($"Set-Content -LiteralPath {PsQuote(destComponentJson)} -Value {PsQuote(componentManifest)} -Encoding UTF8 -NoNewline");
            script.AppendLine($"Set-Content -LiteralPath {PsQuote(destOverrideJson)} -Value {PsQuote(overrideManifest)} -Encoding UTF8 -NoNewline");
            // Grant ALL_APPLICATION_PACKAGES read+execute, matching the official installer,
            // so the layer can still load inside UWP/Store sandboxed games.
            script.AppendLine($"try {{ icacls {PsQuote(common)} /grant *S-1-15-2-1:(OI)(CI)RX | Out-Null }} catch {{}}");
            script.AppendLine($"New-Item -Path {PsQuote(explicitRegKey)} -Force | Out-Null");
            script.AppendLine($"New-ItemProperty -Path {PsQuote(explicitRegKey)} -Name {PsQuote(destComponentJson)} -PropertyType DWord -Value 0 -Force | Out-Null");
            script.AppendLine($"New-Item -Path {PsQuote(implicitRegKey)} -Force | Out-Null");
            script.AppendLine($"New-ItemProperty -Path {PsQuote(implicitRegKey)} -Name {PsQuote(destOverrideJson)} -PropertyType DWord -Value 0 -Force | Out-Null");

            if (!RunElevated(script.ToString(), out error)) return false;
            DropStashedReShade(Path.GetDirectoryName(targetExePath));
            return true;
        }

        /// <summary>
        /// Removes just this game's override-layer manifest/registry entry — precise
        /// and game-scoped, unlike deleting the shared component layer registration
        /// (which stays in place, inert, for any other game's override layer to use).
        /// </summary>
        public static bool RemoveApp(string targetExePath, GameArchitecture arch, out string error)
        {
            if (string.IsNullOrEmpty(targetExePath))
            {
                error = null;
                return true; // nothing to do
            }

            var overrideFileName = "override_" + ExeKey(targetExePath) + ".json";
            var destOverrideJson = Path.Combine(CommonPath, overrideFileName);
            var implicitRegKey = ImplicitLayersKeyPath(arch);

            var script = new StringBuilder();
            script.AppendLine("$ErrorActionPreference = 'Stop'");
            script.AppendLine($"try {{ Remove-ItemProperty -Path {PsQuote(implicitRegKey)} -Name {PsQuote(destOverrideJson)} -ErrorAction SilentlyContinue }} catch {{}}");
            script.AppendLine($"if (Test-Path -LiteralPath {PsQuote(destOverrideJson)}) {{ Remove-Item -LiteralPath {PsQuote(destOverrideJson)} -Force }}");

            return RunElevated(script.ToString(), out error);
        }

        private static bool RunElevated(string psScript, out string error)
        {
            string scriptPath = null;
            try
            {
                scriptPath = Path.Combine(Path.GetTempPath(), "reshade_vklayer_" + Guid.NewGuid().ToString("N") + ".ps1");
                File.WriteAllText(scriptPath, psScript, Encoding.UTF8);

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };

                using (var proc = Process.Start(psi))
                {
                    proc.WaitForExit();
                    if (proc.ExitCode != 0)
                    {
                        error = $"Elevated script exited with code {proc.ExitCode}.";
                        return false;
                    }
                }

                error = null;
                return true;
            }
            catch (System.ComponentModel.Win32Exception ex) when ((uint)ex.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED — user declined the UAC prompt.
                error = "The UAC elevation prompt was declined. Installing/updating the Vulkan layer requires " +
                        "administrator permission, the same as ReShade's own Setup.exe (it writes to HKEY_LOCAL_MACHINE).";
                return false;
            }
            catch (Exception ex)
            {
                error = $"Failed to install Vulkan layer: {ex.Message}";
                return false;
            }
            finally
            {
                try { if (scriptPath != null && File.Exists(scriptPath)) File.Delete(scriptPath); }
                catch { /* best effort */ }
            }
        }
    }
}
