using System;
using System.Collections.Generic;

namespace ReShadeInjector.ReShade
{
    public enum GameArchitecture
    {
        Unknown,
        X86,
        X64
    }

    /// <summary>
    /// Graphics API a game targets, used to pick the proxy DLL name ReShade is
    /// renamed to (d3d9.dll, dxgi.dll, opengl32.dll, …).
    /// </summary>
    public enum ReshadeApiVersion
    {
        Unknown,
        D3D9,
        D3D10,
        D3D11,
        D3D12,
        OpenGL,
        Vulkan
    }

    /// <summary>
    /// Proxy filename ReShade is installed as. Vulkan is handled differently
    /// (implicit layer) and is not offered as a simple rename target.
    /// </summary>
    public static class ReshadeProxyNames
    {
        public static string ForApi(ReshadeApiVersion api)
        {
            switch (api)
            {
                case ReshadeApiVersion.D3D9: return "d3d9.dll";
                case ReshadeApiVersion.D3D10:
                case ReshadeApiVersion.D3D11:
                case ReshadeApiVersion.D3D12: return "dxgi.dll";
                case ReshadeApiVersion.OpenGL: return "opengl32.dll";
                default: return "dxgi.dll"; // safe default for unknown DX titles
            }
        }
    }

    /// <summary>One discovered add-on file under the configured addons folder.</summary>
    public class ReshadeAddonInfo
    {
        public string FileName { get; set; }
        public string FullPath { get; set; }
        /// <summary>32, 64, or 0 if the extension does not encode architecture.</summary>
        public int ArchitectureBits { get; set; }
        public string DisplayName => FileName;
    }

    /// <summary>Per-game ReShade state, persisted via ReshadeGameConfigStore.</summary>
    public class ReshadeGameConfig
    {
        public bool Enabled { get; set; }

        /// <summary>Label for the ReShade build that was injected (folder name).</summary>
        public string InstalledVersion { get; set; }

        /// <summary>Proxy DLL name that was written (e.g. dxgi.dll, d3d9.dll).</summary>
        public string ProxyDllName { get; set; }

        /// <summary>Addon filenames (not full paths) that were copied next to the proxy.</summary>
        public List<string> InjectedAddons { get; set; } = new List<string>();

        /// <summary>
        /// Config/preset INI filenames copied from the ReShade source folder
        /// (e.g. ReShade.ini, ReShadePreset.ini). Tracked so Remove only deletes
        /// files this plugin wrote.
        /// </summary>
        public List<string> InjectedIniFiles { get; set; } = new List<string>();

        /// <summary>
        /// User-picked exe path when auto-detection is wrong (multi-exe / launcher stubs).
        /// </summary>
        public string ManualExePath { get; set; }

        /// <summary>
        /// Exact folder the proxy + addons were copied into. Remove uses this so a later
        /// exe-resolution change cannot leave orphaned files.
        /// </summary>
        public string InjectedDirectory { get; set; }

        public ReshadeApiVersion ManualApiVersion { get; set; } = ReshadeApiVersion.Unknown;
        public GameArchitecture ManualArchitecture { get; set; } = GameArchitecture.Unknown;

        /// <summary>
        /// True when this game was set up via the Vulkan implicit-layer path
        /// (native Vulkan, or a D3D9-12 title where DXVK already owns the proxy-DLL
        /// slot) rather than the normal renamed-proxy-DLL inject. No ProxyDllName/
        /// InjectedAddons/InjectedIniFiles apply in that case — Remove() routes to
        /// <see cref="ReshadeVulkanLayerService.RemoveApp"/> instead of deleting files
        /// from the game folder.
        /// </summary>
        public bool VulkanLayerInstalled { get; set; }

        /// <summary>Per-game ReShade hotkeys: "global" (use the settings page), or a virtual-key code.</summary>
        public string HotkeyOverlay { get; set; } = "global";
        public string HotkeyEffects { get; set; } = "global";
        public string HotkeyScreenshot { get; set; } = "global";

        /// <summary>
        /// True when ReShade is loaded through OptiScaler (ReShade64.dll next to the exe + LoadReshade=true in
        /// OptiScaler.ini) instead of being installed as a proxy DLL of its own. ProxyDllName is "ReShade64.dll" then.
        /// </summary>
        public bool HostedByOptiScaler { get; set; }

        /// <summary>Name of the copy kept of a ReShade64.dll that was already in the game folder (restored on Remove).</summary>
        public string HostedBackupFile { get; set; }

        /// <summary>OptiScaler.ini's LoadReshade value before ReShade Manager set it ("auto" / "true" / "false").</summary>
        public string HostedPreviousLoadReshade { get; set; }

        /// <summary>
        /// Which ReShade build to inject for this game: "default" (use global preference),
        /// "standard", or "addon".
        /// </summary>
        public string PreferredBuild { get; set; } = "default";

        /// <summary>Add-on file names ticked for this game in its panel (kept even while ReShade is not injected yet).</summary>
        public List<string> SelectedAddons { get; set; } = new List<string>();

        /// <summary>
        /// True once the panel saved an add-on selection. Games injected by an older version have none: for them the add-ons
        /// that were copied at the time count as the selection.
        /// </summary>
        public bool AddonSelectionSaved { get; set; }

        /// <summary>Also inject the add-ons that are ticked in the global settings (Add-ons tab).</summary>
        public bool UseGlobalAddons { get; set; } = true;

        /// <summary>RenoDX add-on file (e.g. renodx-eldenring.addon64) that ReShade Manager copied into this game.</summary>
        public string RenoDxAddonFile { get; set; }

        /// <summary>Where that add-on came from, so it can be kept up to date.</summary>
        public string RenoDxSourceUrl { get; set; }

        /// <summary>Name of the RenoDX list entry that was matched to this game.</summary>
        public string RenoDxEntryName { get; set; }

        /// <summary>The user turned automatic RenoDX off for this game.</summary>
        public bool DisableAutoRenoDx { get; set; }

        /// <summary>DLSS 5 (renodx-dlss5 add-on) was installed for this game by ReShade Manager.</summary>
        public bool Dlss5Enabled { get; set; }

        /// <summary>Files (relative to the game's ReShade folder) that the DLSS 5 install wrote, so Remove only deletes those.</summary>
        public List<string> Dlss5Files { get; set; } = new List<string>();

        /// <summary>Label (name + file version) of the renodx-dlss5 add-on that is in the game.</summary>
        public string Dlss5Tag { get; set; }

        /// <summary>DLSS 5 was installed with the 32-bit layout (Feeder add-on32 in the game, the 64-bit host and renodx-dlss5 in host64).</summary>
        public bool Dlss5Is32 { get; set; }

        /// <summary>The host64 folder did not exist before DLSS 5 was installed, so Remove may delete all of it (it only holds the host's files and logs).</summary>
        public bool Dlss5Host64Created { get; set; }

        /// <summary>"feeder" when DLSS 5 runs through DLSS5-Feeder (32-bit games, games without DLSS); empty = renodx-dlss5 on its own (64-bit games that have DLSS).</summary>
        public string Dlss5Route { get; set; }

        /// <summary>Release tag of the DLSS5-Feeder that is in the game.</summary>
        public string Dlss5FeederTag { get; set; }

        /// <summary>Name of the imported ReShade preset (from the preset library) chosen for this game.</summary>
        public string LibraryPreset { get; set; }

        /// <summary>
        /// The user chose "(keep current preset)" for this game: neither a platform rule nor the global preset is applied.
        /// With no LibraryPreset and this false, the game follows the platform rule / global preset ("automatic").
        /// </summary>
        public bool KeepCurrentPreset { get; set; }

        /// <summary>
        /// The platform rule / global preset was already copied into this game's own preset file. That copy is only made once:
        /// from then on the game edits its own file and the shared preset is never touched. Cleared when the user picks
        /// "automatic" again, which copies the current platform / global preset once more.
        /// </summary>
        public bool AutoPresetSeeded { get; set; }

        /// <summary>
        /// Name of the platform / global preset this game's own preset file was copied from. Shown in the game panel's preset
        /// dropdown once ReShade is injected (the "automatic" entry only exists before that).
        /// </summary>
        public string AutoPresetName { get; set; }

        /// <summary>Exe path that was added to ReShadeApps.ini's allowlist, so Remove() knows what to un-list.</summary>
        public string VulkanLayerTargetExePath { get; set; }

        /// <summary>Architecture the Vulkan layer manifest/registry entry was installed for — needed to find the right registry hive (Wow6432Node or not) when removing.</summary>
        public GameArchitecture VulkanLayerArchitecture { get; set; } = GameArchitecture.Unknown;

        // ---- Emulated games ------------------------------------------------------------------
        // ReShade can only live next to the emulator's exe, so every game that runs through the
        // same emulator shares one injected folder. What stays individual is the preset: it is
        // swapped in (PresetPath in the emulator's ReShade.ini) each time the game starts.

        /// <summary>True when this game runs through an emulator, so ReShade is injected into the emulator's folder.</summary>
        public bool IsEmulatorGame { get; set; }

        /// <summary>
        /// User-set override for games that start their emulator through a plain "file" play action
        /// (so Playnite does not know they are emulated). Treats the game like an emulator game.
        /// </summary>
        public bool ManualEmulatorMode { get; set; }

        /// <summary>The emulator executable ReShade was injected for.</summary>
        public string EmulatorExePath { get; set; }

        public string EmulatorName { get; set; }

        /// <summary>Opt this emulator game out by selecting an empty ReShade preset at launch.</summary>
        public bool DoNotUseReShadeForThisGame { get; set; }

        /// <summary>Swap in this game's own preset every time it starts (emulator games only).</summary>
        public bool UsePerGamePreset { get; set; } = true;

        /// <summary>
        /// Absolute path of the preset this game uses. Empty = the managed file under the plugin's
        /// data folder. Updated automatically when the user switches presets inside ReShade's overlay.
        /// </summary>
        public string PresetFile { get; set; }
    }
}
