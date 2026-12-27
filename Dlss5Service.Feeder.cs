using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Microsoft.Win32;
using Playnite.SDK.Models;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class Dlss5Result
    {
        public bool Success { get; set; }
        public string Tag { get; set; }
        public bool Downloaded { get; set; }
        public string Message { get; set; }
    }

    /// <summary>
    /// The DLSS5-Feeder route (https://github.com/jlrouzies-fr/DLSS5-Feeder, the project's own releases page is the only official download).
    /// renodx-dlss5 only does something in a game that makes its own DLSS calls. The Feeder makes those calls for it (from ReShade's frame, depth and
    /// its own motion vectors), which is what makes DLSS 5 possible in 32-bit games and in games without DLSS.
    ///
    /// 64-bit game, next to the exe:   dlss5-feed.addon64, renodx-dlss5.addon64, nvngx_dlssnr.dll, nvngx_dlss.dll (+ nvngx_dlssg.dll),
    ///                                 reshade-shaders\Shaders\DLSS5_Feed.fx
    /// 32-bit game, next to the exe:   dlss5-feed.addon32, reshade-shaders\Shaders\DLSS5_Feed.fx (32-bit ReShade, add-on build)
    ///            in host64\:          dlss5-feed-host64.exe, dxgi.dll (the 64-bit ReShade of the add-on build), renodx-dlss5.addon64, the NVIDIA runtimes
    /// The add-on and the host come from the same release (their protocol versions must match), so both are always installed from the store.
    /// The game's preset gets DLSS5_MV_PROVIDER=5 (built-in motion vectors) and the DLSS5_Feed technique switched on.
    /// </summary>
    internal partial class Dlss5Service
    {
        public const string FeederRepositoryUrl = "https://github.com/jlrouzies-fr/DLSS5-Feeder";
        public const string FeederReleasesUrl = FeederRepositoryUrl + "/releases";
        private const string FeederLatestReleaseApi = "https://api.github.com/repos/jlrouzies-fr/DLSS5-Feeder/releases/latest";

        public const string FeederRouteName = "feeder";
        public const string FeederAddon64 = "dlss5-feed.addon64";
        public const string FeederAddon32 = "dlss5-feed.addon32";
        public const string FeederHostExe = "dlss5-feed-host64.exe";
        public const string FeederShader = "DLSS5_Feed.fx";
        public const string HostFolderName = "host64";
        public const string FeederTechnique = "DLSS5_Feed@DLSS5_Feed.fx";
        public const string FeederRestoreTechnique = "DLSS5_Feed_Restore@DLSS5_Feed.fx";
        private const string MvProviderDefinition = "DLSS5_MV_PROVIDER";

        private static readonly string FeederShaderRelative = Path.Combine("reshade-shaders", "Shaders", FeederShader);
        private static readonly string FeederHostExeRelative = Path.Combine(HostFolderName, FeederHostExe);

        /// <summary>Zip entry (forward slashes) -> path in the store. Only these are ever taken out of the release zip.</summary>
        private static readonly string[][] FeederPieces =
        {
            new[] { FeederAddon64, FeederAddon64 },
            new[] { FeederAddon32, FeederAddon32 },
            new[] { HostFolderName + "/" + FeederHostExe, FeederHostExeRelative },
            new[] { "reshade-shaders/Shaders/" + FeederShader, FeederShaderRelative },
        };

        private class FeederMeta
        {
            public string Tag { get; set; }
            public DateTime CheckedUtc { get; set; }
        }

        private string FeederMetaPath => Path.Combine(baseFolder, "feeder.json");

        /// <summary>Where the downloaded Feeder files are kept.</summary>
        public string FeederStorageFolder => Path.Combine(baseFolder, "Feeder");

        public static bool IsFeederRoute(ReshadeGameConfig cfg)
        {
            return cfg != null && string.Equals(cfg.Dlss5Route, FeederRouteName, StringComparison.OrdinalIgnoreCase);
        }

        public string FeederTag => LoadFeederMeta()?.Tag;

        public bool HasFeeder => FeederPieces.All(p => File.Exists(Path.Combine(FeederStorageFolder, p[1])));

        public string DescribeFeeder()
        {
            return HasFeeder
                ? "DLSS5-Feeder " + (FeederTag ?? "downloaded") + " (32-bit and 64-bit games). Needs the renodx-dlss5 add-on too."
                : "DLSS5-Feeder: makes the DLSS calls renodx-dlss5 needs in 32-bit games and in games without DLSS. Downloaded from its official GitHub releases page, checked against the SHA-256 published there.";
        }

        // ---- Downloading -------------------------------------------------------------------------

        public Task<Dlss5Result> EnsureFeederDownloadedAsync(bool force, int timeoutMs = 30000)
        {
            return Task.Run(() => EnsureFeederDownloaded(force, timeoutMs));
        }

        /// <summary>
        /// Downloads (or re-checks) the newest DLSS5-Feeder release from its official repository. The zip is checked against the SHA-256 that the
        /// release notes publish, and only the four known files are taken out of it, by exact name. A copy downloaded earlier is kept when the
        /// network fails. Blocks; run on a worker thread.
        /// </summary>
        public Dlss5Result EnsureFeederDownloaded(bool force, int timeoutMs)
        {
            lock (addonLock)
            {
                var meta = LoadFeederMeta();
                var have = HasFeeder;
                if (have && !force && meta != null && DateTime.UtcNow - meta.CheckedUtc < TimeSpan.FromHours(12))
                    return new Dlss5Result { Success = true, Tag = meta.Tag, Message = "DLSS5-Feeder " + meta.Tag + " is up to date." };

                var packagePath = Path.Combine(baseFolder, "feeder.zip.download");
                var staging = Path.Combine(baseFolder, "Feeder.new");
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    Directory.CreateDirectory(baseFolder);

                    var release = JObject.Parse(HttpGetString(FeederLatestReleaseApi, timeoutMs));
                    var tag = (string)release["tag_name"];
                    var body = (string)release["body"] ?? string.Empty;
                    var assets = release["assets"] as JArray;
                    if (string.IsNullOrWhiteSpace(tag) || assets == null)
                        return KeepFeeder(have, meta, "GitHub did not return a release for the DLSS5-Feeder.");

                    var asset = assets.OfType<JObject>().FirstOrDefault(a =>
                        Regex.IsMatch((string)a["name"] ?? string.Empty, @"^DLSS5-Feeder-.+\.zip$", RegexOptions.IgnoreCase));
                    var url = asset == null ? null : (string)asset["browser_download_url"];
                    if (asset == null || string.IsNullOrEmpty(url))
                        return KeepFeeder(have, meta, "The latest DLSS5-Feeder release (" + tag + ") has no zip.");

                    if (have && meta != null && string.Equals(meta.Tag, tag, StringComparison.OrdinalIgnoreCase))
                    {
                        meta.CheckedUtc = DateTime.UtcNow;
                        SaveFeederMeta(meta);
                        return new Dlss5Result { Success = true, Tag = tag, Message = "DLSS5-Feeder " + tag + " is up to date." };
                    }

                    Download(url, packagePath, Math.Max(timeoutMs, 60000));

                    // The release notes name the zip and print its SHA-256 beside it.
                    var name = (string)asset["name"];
                    var match = Regex.Match(body, Regex.Escape(name) + @"[^0-9a-fA-F]{0,40}([0-9a-fA-F]{64})");
                    string checksumNote = null;
                    if (match.Success)
                    {
                        string actual;
                        using (var sha = SHA256.Create())
                        using (var stream = File.OpenRead(packagePath))
                            actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
                        if (!string.Equals(actual, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                            return KeepFeeder(have, meta, "The downloaded DLSS5-Feeder zip does not match the SHA-256 published on its release page, so it was not used.");
                    }
                    else
                        checksumNote = " (the release page prints no SHA-256, so the zip could not be checked)";

                    if (Directory.Exists(staging)) Directory.Delete(staging, true);
                    Directory.CreateDirectory(staging);
                    var stageError = ExtractFeederPieces(packagePath, staging);
                    if (stageError != null) return KeepFeeder(have, meta, stageError);

                    try
                    {
                        if (Directory.Exists(FeederStorageFolder)) Directory.Delete(FeederStorageFolder, true);
                        Directory.Move(staging, FeederStorageFolder);
                    }
                    catch (IOException)
                    {
                        return KeepFeeder(have, meta, "The Feeder files are in use, so the update was postponed.");
                    }

                    SaveFeederMeta(new FeederMeta { Tag = tag, CheckedUtc = DateTime.UtcNow });
                    return new Dlss5Result { Success = true, Tag = tag, Downloaded = true, Message = "Downloaded DLSS5-Feeder " + tag + "." + checksumNote };
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "ReShade Manager: DLSS5-Feeder download failed");
                    return KeepFeeder(have, meta, "Could not download the DLSS5-Feeder: " + ex.Message);
                }
                finally
                {
                    TryDelete(packagePath);
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                }
            }
        }

        private static Dlss5Result KeepFeeder(bool haveFiles, FeederMeta meta, string message)
        {
            return haveFiles
                ? new Dlss5Result { Success = true, Tag = meta?.Tag, Message = message + " Using the copy downloaded earlier." }
                : new Dlss5Result { Success = false, Message = message };
        }

        /// <summary>Takes exactly the known files out of the zip (matched by their full path inside it). Returns an error text or null.</summary>
        private static string ExtractFeederPieces(string packagePath, string destinationRoot)
        {
            var root = Path.GetFullPath(destinationRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                foreach (var piece in FeederPieces)
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), piece[0], StringComparison.OrdinalIgnoreCase));
                    if (entry == null) return "The DLSS5-Feeder zip has no " + piece[0] + " (its layout may have changed).";
                    if (entry.Length > 64L * 1024 * 1024) return piece[0] + " in the DLSS5-Feeder zip is larger than expected.";

                    var destination = Path.GetFullPath(Path.Combine(destinationRoot, piece[1]));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return "The DLSS5-Feeder zip has an unexpected path.";
                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    entry.ExtractToFile(destination, true);

                    var isText = piece[1].EndsWith(".fx", StringComparison.OrdinalIgnoreCase);
                    if (isText ? new FileInfo(destination).Length < 1024 : !LooksLikeBinary(destination))
                        return piece[0] + " in the DLSS5-Feeder zip is not a valid file.";
                }
            }
            return null;
        }

        private static string HttpGetString(string url, int timeoutMs)
        {
            Uri uri;
            var problem = CheckUrl(url, out uri);
            if (problem != null) throw new InvalidOperationException(problem);

            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "ReShadeManager";
            request.Accept = "application/vnd.github+json";
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = Math.Max(timeoutMs, 15000);
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
                return reader.ReadToEnd();
        }

        public string RemoveStoredFeeder()
        {
            lock (addonLock)
            {
                try
                {
                    if (Directory.Exists(FeederStorageFolder)) Directory.Delete(FeederStorageFolder, true);
                    TryDelete(FeederMetaPath);
                    return "Removed the DLSS5-Feeder download. Games that already have it keep their files: remove DLSS 5 there in the game's DLSS 5 section.";
                }
                catch (Exception ex)
                {
                    return "Could not remove the DLSS5-Feeder: " + ex.Message;
                }
            }
        }

        private FeederMeta LoadFeederMeta()
        {
            try { return File.Exists(FeederMetaPath) ? JsonConvert.DeserializeObject<FeederMeta>(File.ReadAllText(FeederMetaPath)) : null; }
            catch { return null; }
        }

        private void SaveFeederMeta(FeederMeta meta)
        {
            try
            {
                Directory.CreateDirectory(baseFolder);
                File.WriteAllText(FeederMetaPath, JsonConvert.SerializeObject(meta));
            }
            catch { }
        }

        // ---- Games --------------------------------------------------------------------------------

        /// <summary>True when the Feeder's own files are in the game (the neural add-on is checked separately).</summary>
        public bool FeederFilesPresent(ReshadeGameConfig cfg, string dir)
        {
            if (cfg == null || string.IsNullOrWhiteSpace(dir)) return false;
            return cfg.Dlss5Is32
                ? File.Exists(Path.Combine(dir, FeederAddon32)) && File.Exists(Path.Combine(dir, FeederHostExeRelative)) &&
                  File.Exists(Path.Combine(dir, HostFolderName, "dxgi.dll"))
                : File.Exists(Path.Combine(dir, FeederAddon64));
        }

        /// <summary>
        /// Copies the Feeder, renodx-dlss5 and the NVIDIA runtimes into the game (see the class comment for the layout) and records every file in
        /// <see cref="ReshadeGameConfig.Dlss5Files"/>. <see cref="ReshadeGameConfig.Dlss5Is32"/> says which layout: the caller sets it from the game's
        /// bitness. Files of the old AIO method or of the other route are removed first. Returns an error text or null.
        /// </summary>
        public string CopyFeederIntoGame(ReshadeGameConfig cfg, out string note)
        {
            note = null;
            if (cfg == null) return "No ReShade config for this game.";
            if (!HasFeeder) return "The DLSS5-Feeder has not been downloaded yet.";
            if (!HasAddon) return "The renodx-dlss5 add-on has not been imported yet. Import it under Downloads > DLSS 5.";

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return "The game's ReShade folder no longer exists.";

            var is32 = cfg.Dlss5Is32;
            string reshade64 = null;
            if (is32)
            {
                reshade64 = Path.Combine(plugin.ResolveReshadeFolder(true) ?? string.Empty, ReshadeLocalSource.Dll64);
                if (!File.Exists(reshade64))
                    return "The ReShade add-on build has no " + ReshadeLocalSource.Dll64 + ", which the 64-bit DLSS 5 host needs. Install the add-on build under Downloads > ReShade.";
            }

            try
            {
                // The old AIO files, or the other route's files, go first (that also resets Dlss5Is32, so it is put back).
                if (IsLegacyInstall(cfg) || (cfg.Dlss5Enabled && !IsFeederRoute(cfg)))
                {
                    RemoveFiles(dir, cfg);
                    cfg.Dlss5Is32 = is32;
                }

                var written = new List<string>();
                var owned = cfg.Dlss5Files ?? new List<string>();

                if (is32)
                {
                    var hostDir = Path.Combine(dir, HostFolderName);
                    if (!Directory.Exists(hostDir)) cfg.Dlss5Host64Created = true;
                    Directory.CreateDirectory(hostDir);

                    CopyFromFeederStore(FeederAddon32, dir, FeederAddon32, written);
                    CopyFromFeederStore(FeederHostExeRelative, dir, FeederHostExeRelative, written);

                    // The helper makes its own Direct3D 12 device on DXGI's default adapter. On a laptop that is the integrated GPU, which has no NGX
                    // ("not an NVIDIA GPU" in dlss5-feed-host.log), so Windows is told to run it on the high-performance GPU.
                    if (PreferHighPerformanceGpu(Path.Combine(dir, FeederHostExeRelative)))
                        note = (note == null ? string.Empty : note + " ") + "Windows' graphics preference for the 64-bit helper (host64\\dlss5-feed-host64.exe) was set to High performance, so it runs on your NVIDIA GPU and not on an integrated one.";

                    // The 64-bit ReShade of the host: only ever replaces a dxgi.dll that an earlier install of ours put there.
                    var hostDxgi = Path.Combine(HostFolderName, "dxgi.dll");
                    var hostDxgiPath = Path.Combine(dir, hostDxgi);
                    if (!File.Exists(hostDxgiPath) || owned.Contains(hostDxgi, StringComparer.OrdinalIgnoreCase))
                    {
                        File.Copy(reshade64, hostDxgiPath, true);
                        if (!written.Contains(hostDxgi, StringComparer.OrdinalIgnoreCase)) written.Add(hostDxgi);
                    }
                    else if (!SameContent(reshade64, hostDxgiPath))
                        note = "host64\\dxgi.dll already exists and was not replaced.";

                    CopyNeuralSet(dir, HostFolderName, owned, written, ref note);
                }
                else
                {
                    CopyFromFeederStore(FeederAddon64, dir, FeederAddon64, written);
                    CopyNeuralSet(dir, string.Empty, owned, written, ref note);
                }

                var shaderTarget = Path.Combine(dir, FeederShaderRelative);
                Directory.CreateDirectory(Path.GetDirectoryName(shaderTarget));
                File.Copy(Path.Combine(FeederStorageFolder, FeederShaderRelative), shaderTarget, true);
                if (!written.Contains(FeederShaderRelative, StringComparer.OrdinalIgnoreCase)) written.Add(FeederShaderRelative);

                // Keep what an earlier install wrote and this one did not touch.
                var all = new List<string>(written);
                foreach (var old in owned)
                    if (!all.Contains(old, StringComparer.OrdinalIgnoreCase)) all.Add(old);
                cfg.Dlss5Files = all;
                cfg.Dlss5Enabled = true;
                cfg.Dlss5Route = FeederRouteName;
                cfg.Dlss5Is32 = is32;
                cfg.Dlss5Tag = InstalledTag;
                cfg.Dlss5FeederTag = FeederTag;
                return null;
            }
            catch (Exception ex)
            {
                return "Could not copy the DLSS 5 files into the game folder (is the game running?): " + ex.Message;
            }
        }

        private void CopyFromFeederStore(string storeRelative, string gameDir, string gameRelative, List<string> written)
        {
            var target = Path.Combine(gameDir, gameRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(Path.Combine(FeederStorageFolder, storeRelative), target, true);
            if (!written.Contains(gameRelative, StringComparer.OrdinalIgnoreCase)) written.Add(gameRelative);
        }

        // ---- Other DLSS add-ons in the game ---------------------------------------------------------

        private static readonly string[] OwnAddonFileNames =
        {
            AddonFileName, FeederAddon64, FeederAddon32, "dlss5-feed-helper.addon64"
        };

        /// <summary>
        /// DLSS add-ons in the game's ReShade folder (and host64) that are not ours: ReShade loads every add-on it finds, so a second one shows up as a
        /// second tab in its overlay and the two fight over the same frames (renodx-dlss, for one, replaces the Feeder). Returns paths relative to the folder.
        /// </summary>
        public List<string> FindConflictingAddons(ReshadeGameConfig cfg)
        {
            var found = new List<string>();
            try
            {
                var dir = cfg?.InjectedDirectory;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return found;

                foreach (var sub in new[] { string.Empty, HostFolderName })
                {
                    var folder = string.IsNullOrEmpty(sub) ? dir : Path.Combine(dir, sub);
                    if (!Directory.Exists(folder)) continue;
                    foreach (var file in Directory.GetFiles(folder))
                    {
                        var name = Path.GetFileName(file);
                        var ext = Path.GetExtension(name);
                        if (!string.Equals(ext, ".addon64", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ext, ".addon32", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ext, ".addon", StringComparison.OrdinalIgnoreCase)) continue;
                        var lower = name.ToLowerInvariant();
                        if (lower.IndexOf("dlss", StringComparison.Ordinal) < 0 && lower.IndexOf("deep-fried-chicken", StringComparison.Ordinal) < 0) continue;
                        if (OwnAddonFileNames.Any(o => string.Equals(o, name, StringComparison.OrdinalIgnoreCase))) continue;
                        found.Add(string.IsNullOrEmpty(sub) ? name : Path.Combine(sub, name));
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not look for other DLSS add-ons");
            }
            return found;
        }

        // ---- Choosing the route --------------------------------------------------------------------

        public const string RouteAuto = "Auto";
        public const string RouteDirect = "renodx-dlss5 only";
        public const string RouteFeeder = "Via DLSS5-Feeder";
        public static readonly string[] RouteOptions = { RouteAuto, RouteDirect, RouteFeeder };

        /// <summary>
        /// Picks the route for an install. Auto: 32-bit games need the Feeder; an existing install keeps its route; otherwise a game that has its own
        /// nvngx_dlss.dll can use renodx-dlss5 alone and every other game needs the Feeder. <paramref name="why"/> says in a few words why.
        /// </summary>
        public bool ShouldUseFeeder(string choice, bool is32, ReshadeGameConfig cfg, string installDirectory, out string why)
        {
            if (string.Equals(choice, RouteFeeder, StringComparison.Ordinal)) { why = "chosen by you"; return true; }
            if (string.Equals(choice, RouteDirect, StringComparison.Ordinal)) { why = "chosen by you"; return false; }

            if (is32) { why = "32-bit game"; return true; }
            if (cfg != null && cfg.Dlss5Enabled && !IsLegacyInstall(cfg))
            {
                var feeder = IsFeederRoute(cfg);
                why = "the route this game already uses";
                return feeder;
            }
            if (HasNativeDlss(installDirectory, cfg))
            {
                why = "the game ships its own DLSS";
                return false;
            }
            why = "no DLSS found in the game folder";
            return true;
        }

        /// <summary>True when the game folder (up to 4 levels deep) holds an nvngx_dlss.dll that this plugin did not put there.</summary>
        public bool HasNativeDlss(string installDirectory, ReshadeGameConfig cfg)
        {
            try
            {
                var roots = new List<string>();
                if (!string.IsNullOrWhiteSpace(installDirectory) && Directory.Exists(installDirectory)) roots.Add(installDirectory);
                var reshadeDir = cfg?.InjectedDirectory;
                if (!string.IsNullOrWhiteSpace(reshadeDir) && Directory.Exists(reshadeDir) &&
                    !roots.Any(r => string.Equals(Path.GetFullPath(r).TrimEnd('\\'), Path.GetFullPath(reshadeDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                    roots.Add(reshadeDir);

                var ours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (cfg != null && !string.IsNullOrWhiteSpace(cfg.InjectedDirectory))
                    foreach (var relative in cfg.Dlss5Files ?? new List<string>())
                        try { ours.Add(Path.GetFullPath(Path.Combine(cfg.InjectedDirectory, relative))); } catch { }
                var hostFolder = string.IsNullOrWhiteSpace(cfg?.InjectedDirectory)
                    ? null
                    : Path.GetFullPath(Path.Combine(cfg.InjectedDirectory, HostFolderName)).TrimEnd('\\') + "\\";

                var visited = 0;
                foreach (var root in roots)
                {
                    var queue = new Queue<KeyValuePair<string, int>>();
                    queue.Enqueue(new KeyValuePair<string, int>(root, 0));
                    while (queue.Count > 0 && visited < 3000)
                    {
                        var item = queue.Dequeue();
                        visited++;
                        try
                        {
                            var candidate = Path.GetFullPath(Path.Combine(item.Key, "nvngx_dlss.dll"));
                            if (File.Exists(candidate) && !ours.Contains(candidate) &&
                                (hostFolder == null || !candidate.StartsWith(hostFolder, StringComparison.OrdinalIgnoreCase)))
                                return true;
                            if (item.Value >= 4) continue;
                            foreach (var dir in Directory.GetDirectories(item.Key))
                            {
                                if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                                queue.Enqueue(new KeyValuePair<string, int>(dir, item.Value + 1));
                            }
                        }
                        catch (Exception) { /* unreadable folder: skip it */ }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not look for the game's own DLSS");
            }
            return false;
        }

        // ---- Windows graphics preference ------------------------------------------------------------

        private const string GpuPreferencesKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
        private const string HighPerformanceGpu = "GpuPreference=2;";

        /// <summary>
        /// Sets "High performance" for one exe in Windows' per-app graphics settings (Settings > System > Display > Graphics), unless the user already
        /// has a preference stored for it. Returns true when a value was written. Never throws.
        /// </summary>
        private static bool PreferHighPerformanceGpu(string exePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;
                using (var key = Registry.CurrentUser.CreateSubKey(GpuPreferencesKey))
                {
                    if (key == null) return false;
                    if (key.GetValue(Path.GetFullPath(exePath)) != null) return false;
                    key.SetValue(Path.GetFullPath(exePath), HighPerformanceGpu, RegistryValueKind.String);
                    return true;
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not set the graphics preference for the DLSS 5 helper");
                return false;
            }
        }

        /// <summary>Removes the High performance value this plugin set for an exe (a different value the user chose is left alone).</summary>
        private static void ClearGpuPreference(string exePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(exePath)) return;
                using (var key = Registry.CurrentUser.OpenSubKey(GpuPreferencesKey, true))
                {
                    var name = Path.GetFullPath(exePath);
                    if (key != null && string.Equals(key.GetValue(name) as string, HighPerformanceGpu, StringComparison.Ordinal))
                        key.DeleteValue(name, false);
                }
            }
            catch { }
        }

        // ---- The game's preset --------------------------------------------------------------------

        private static List<string> SplitList(string value)
        {
            return (value ?? string.Empty).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }

        /// <summary>
        /// Switches the DLSS5_Feed technique on in the game's preset and selects the Feeder's built-in motion vectors (DLSS5_MV_PROVIDER=5)
        /// unless the preset already chose a provider. The preset is backed up once (.rsm-backup). Returns an error text or null.
        /// </summary>
        public string ApplyFeederPreset(Game game, ReshadeGameConfig cfg)
        {
            try
            {
                var path = plugin.Presets.GetTargetPath(game, cfg);
                if (string.IsNullOrWhiteSpace(path)) return "Could not find the game's ReShade preset, so DLSS5_Feed was not switched on.";

                var preset = File.Exists(path) ? ReshadePresetFile.Load(path) : ReshadePresetFile.Parse(string.Empty);
                var changed = false;

                var definitions = SplitList(preset.Get(string.Empty, "PreprocessorDefinitions"));
                if (!definitions.Any(d => d.StartsWith(MvProviderDefinition + "=", StringComparison.Ordinal)))
                {
                    definitions.Add(MvProviderDefinition + "=5");
                    preset.Set(string.Empty, "PreprocessorDefinitions", string.Join(",", definitions));
                    changed = true;
                }

                if (!preset.IsEnabled(FeederTechnique))
                {
                    preset.SetEnabled(FeederTechnique, true);
                    changed = true;
                }

                if (!changed) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var backup = path + ".rsm-backup";
                if (File.Exists(path) && !File.Exists(backup)) File.Copy(path, backup);
                preset.Save(path);
                return null;
            }
            catch (Exception ex)
            {
                return "Could not set up DLSS5_Feed in the game's preset (is the game running?): " + ex.Message;
            }
        }

        /// <summary>Switches the Feeder's techniques off again and drops the motion-vector definition this plugin added. Best effort, never throws.</summary>
        private void TidyFeederPreset(Game game, ReshadeGameConfig cfg)
        {
            try
            {
                var path = plugin.Presets.GetTargetPath(game, cfg);
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

                var preset = ReshadePresetFile.Load(path);
                var changed = false;
                foreach (var technique in new[] { FeederTechnique, FeederRestoreTechnique })
                {
                    if (!preset.IsEnabled(technique)) continue;
                    preset.SetEnabled(technique, false);
                    changed = true;
                }

                var definitions = SplitList(preset.Get(string.Empty, "PreprocessorDefinitions"));
                var kept = definitions.Where(d => !string.Equals(d, MvProviderDefinition + "=5", StringComparison.Ordinal)).ToList();
                if (kept.Count != definitions.Count)
                {
                    preset.Set(string.Empty, "PreprocessorDefinitions", string.Join(",", kept));
                    changed = true;
                }

                if (changed) preset.Save(path);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not switch the DLSS5-Feeder off in the preset");
            }
        }
    }
}
