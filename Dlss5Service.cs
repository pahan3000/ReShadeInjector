using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using Newtonsoft.Json;
using Playnite.SDK;
using Playnite.SDK.Models;
using ReShadeInjector.ReShade;
using System.Threading.Tasks;

namespace ReShadeInjector
{
    /// <summary>
    /// DLSS 5 for ReShade through the RenoDX "renodx-dlss5.addon64" Neural Rendering add-on (RenoDX Discord, #DLSS5 channel).
    ///
    /// The add-on is closed source and community-distributed, so ReShade Manager does not download it: the user imports the file
    /// (or a folder / archive that has it) once, and it is then copied next to the game's exe, where ReShade (add-on build) loads it.
    ///
    /// What a game needs next to its exe (64-bit games only, ReShade add-on build):
    ///   renodx-dlss5.addon64        the add-on (imported; versioned names such as renodx-dlss5-4.7.addon64 are stored under this name)
    ///   nvngx_dlssnr.dll            Neural Rendering model: usually ships with the add-on, so importing the add-on from a folder or
    ///                               archive picks it up too; it can also be imported on its own
    ///   nvngx_dlss.dll              DLSS runtime (can be downloaded from NVIDIA's public DLSS repository)
    ///   nvngx_dlssg.dll             optional, Frame Generation
    /// The NVIDIA runtimes live in the "runtime folder" and are copied next to every game that gets DLSS 5.
    ///
    /// Two routes: renodx-dlss5 on its own (64-bit games that already have DLSS) and DLSS5-Feeder + renodx-dlss5 (32-bit games,
    /// games without DLSS, Vulkan): see Dlss5Service.Feeder.cs.
    ///
    /// The earlier method of this plugin (DLSS5 ReShade AIO: standalone-dlssnr.addon64 + nvngx.dll bridge + shaders + 32-bit host64)
    /// is gone. Games that still carry its files are cleaned up the next time DLSS 5 is installed or removed for them
    /// (see <see cref="IsLegacyInstall"/> / <see cref="RemoveFiles"/>).
    /// </summary>
    internal partial class Dlss5Service
    {
        /// <summary>Where the add-on is distributed (RenoDX Discord, #DLSS5 channel).</summary>
        public const string SourceUrl = "https://discord.com/invite/renodx";

        /// <summary>ReShade with add-on support is required.</summary>
        public const string MinReshadeVersion = "6.0.0";

        public const string AddonFileName = "renodx-dlss5.addon64";
        private const string AddonPrefix = "renodx-dlss5";
        private const string AddonExtension = ".addon64";

        /// <summary>NVIDIA runtimes the add-on loads. The first two are required, Frame Generation needs the third.</summary>
        public static readonly string[] RequiredRuntimeFiles = { "nvngx_dlssnr.dll", "nvngx_dlss.dll" };
        public const string OptionalRuntimeFile = "nvngx_dlssg.dll";

        /// <summary>All NVIDIA runtime files the add-on can use (the last one is optional, Frame Generation only).</summary>
        public static readonly string[] AllRuntimeFiles = { "nvngx_dlssnr.dll", "nvngx_dlss.dll", "nvngx_dlssg.dll" };

        // Names written by the removed DLSS5 ReShade AIO method. Only used to recognise and clean up old installs.
        private const string LegacyAddonFileName = "standalone-dlssnr.addon64";
        private const string LegacyAddon32FileName = "standalone-dlssnr.addon32";
        private const string LegacyFeedShaderFileName = "DLSS5_AIO_Feed.fx";
        private const string LegacyHostFolderName = "host64";
        private static readonly string LegacyShaderSubFolder = Path.Combine("reshade-shaders", "Shaders");

        private static readonly ILogger logger = LogManager.GetLogger();

        private class AddonMeta
        {
            public string Label { get; set; }
            public string SourceName { get; set; }
            public DateTime ImportedUtc { get; set; }
        }

        private readonly ReShadeInjectorPlugin plugin;
        private readonly string baseFolder;
        private readonly string metaPath;
        private readonly object addonLock = new object();

        public Dlss5Service(ReShadeInjectorPlugin plugin, string dataFolder)
        {
            this.plugin = plugin;
            baseFolder = Path.Combine(dataFolder, "DLSS5");
            metaPath = Path.Combine(baseFolder, "addon.json");
            CleanUpLegacyStore();
        }

        /// <summary>Where the imported add-on is kept.</summary>
        public string StorageFolder => Path.Combine(baseFolder, "Addon");

        /// <summary>Default place for the NVIDIA runtime DLLs (used when no folder is chosen in the settings).</summary>
        public string DefaultRuntimeFolder => Path.Combine(baseFolder, "Runtime");

        public string ResolveRuntimeFolder()
        {
            var configured = plugin.Settings?.Settings?.Dlss5RuntimeFolderPath;
            return string.IsNullOrWhiteSpace(configured) ? DefaultRuntimeFolder : configured;
        }

        /// <summary>Deletes the downloads of the removed DLSS5 ReShade AIO method from the plugin data (games keep their own copies until cleaned up).</summary>
        private void CleanUpLegacyStore()
        {
            try
            {
                foreach (var name in new[] { "Release", "Release32", "Release32.new" })
                {
                    var folder = Path.Combine(baseFolder, name);
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                }
                TryDelete(Path.Combine(baseFolder, "release.json"));
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not remove the old DLSS 5 downloads");
            }
        }

        // ---- State -------------------------------------------------------------------------------

        public string InstalledTag => LoadMeta()?.Label;

        public bool HasAddon => File.Exists(Path.Combine(StorageFolder, AddonFileName));

        /// <summary>NVIDIA runtime files (names) that are missing from the runtime folder.</summary>
        public List<string> MissingRuntimeFiles()
        {
            var folder = ResolveRuntimeFolder();
            return RequiredRuntimeFiles
                .Where(n => string.IsNullOrWhiteSpace(folder) || !File.Exists(Path.Combine(folder, n)))
                .ToList();
        }

        public bool HasRuntimeFile(string name)
        {
            var folder = ResolveRuntimeFolder();
            return !string.IsNullOrWhiteSpace(folder) && File.Exists(Path.Combine(folder, name));
        }

        public List<string> PresentRuntimeFiles() => AllRuntimeFiles.Where(HasRuntimeFile).ToList();

        /// <summary>True when the runtime folder is the default one inside the plugin data (the only place files are ever deleted from).</summary>
        public bool IsDefaultRuntimeFolder
        {
            get
            {
                try { return ReshadeEmulatorSupport.PathsEqual(ResolveRuntimeFolder(), DefaultRuntimeFolder); }
                catch { return false; }
            }
        }

        /// <summary>Status for the settings page: the add-on, the NVIDIA runtimes and the DLSS5-Feeder.</summary>
        public string DescribeState()
        {
            string text;
            if (!HasAddon)
                text = "renodx-dlss5 add-on: not imported yet. Import it under Downloads > DLSS 5.";
            else
            {
                text = "renodx-dlss5 add-on: " + (InstalledTag ?? "imported") + " is ready.";
                var missing = MissingRuntimeFiles();
                text += missing.Count > 0
                    ? " NVIDIA runtime files missing in the runtime folder: " + string.Join(", ", missing) + "."
                    : " NVIDIA runtime files found.";
            }

            text += HasFeeder
                ? " DLSS5-Feeder " + (FeederTag ?? string.Empty) + ": downloaded (32-bit games, games without DLSS)."
                : " DLSS5-Feeder: not downloaded yet (installing DLSS 5 in a game does that by itself when it needs it).";
            return text;
        }

        // ---- Importing the add-on -----------------------------------------------------------------

        private static bool IsAddonName(string fileName)
        {
            return !string.IsNullOrEmpty(fileName) &&
                   fileName.StartsWith(AddonPrefix, StringComparison.OrdinalIgnoreCase) &&
                   fileName.EndsWith(AddonExtension, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Imports one add-on file (renodx-dlss5.addon64 or a versioned name such as renodx-dlss5-4.7.addon64). Blocks; run on a worker thread.</summary>
        public string ImportAddonFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "That file does not exist.";
            if (!IsAddonName(Path.GetFileName(path)))
                return "Pick the renodx-dlss5 add-on (renodx-dlss5.addon64; versioned names like renodx-dlss5-4.7.addon64 work too).";
            if (!LooksLikeBinary(path)) return "That file is not a valid add-on.";

            lock (addonLock)
            {
                try
                {
                    Directory.CreateDirectory(StorageFolder);
                    var destination = Path.Combine(StorageFolder, AddonFileName);
                    var temp = destination + ".import";
                    File.Copy(path, temp, true);
                    if (File.Exists(destination)) File.Delete(destination);
                    File.Move(temp, destination);

                    var label = DescribeAddonFile(destination, Path.GetFileName(path));
                    SaveMeta(new AddonMeta { Label = label, SourceName = Path.GetFileName(path), ImportedUtc = DateTime.UtcNow });
                    return "Imported " + label + ".";
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "ReShade Manager: importing the renodx-dlss5 add-on failed");
                    return "Could not import the add-on: " + ex.Message;
                }
            }
        }

        /// <summary>
        /// Looks through a folder (up to 4 levels deep) for the newest renodx-dlss5*.addon64 and imports it; the NVIDIA runtime DLLs
        /// found in the same folder (nvngx_dlssnr.dll usually ships with the add-on) go into the runtime folder. Blocks; run on a worker thread.
        /// </summary>
        public string ImportAddonFromFolder(string sourceFolder, int maxDepth = 4, string what = "that folder")
        {
            if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
                return "That folder does not exist.";

            var addon = FindNewestAddon(sourceFolder, maxDepth);
            var parts = new List<string>();
            parts.Add(addon == null
                ? "No renodx-dlss5*.addon64 was found in " + what + "."
                : ImportAddonFile(addon.FullName));

            var runtime = ImportRuntimeFiles(sourceFolder, maxDepth);
            if (!runtime.StartsWith("No NVIDIA runtime files", StringComparison.Ordinal) &&
                !runtime.StartsWith("That folder", StringComparison.Ordinal))
                parts.Add(runtime);

            return string.Join(" ", parts);
        }

        /// <summary>Same as <see cref="ImportAddonFromFolder"/> for an archive: only the add-on and the NVIDIA runtime DLLs are taken out of it.</summary>
        public string ImportAddonFromArchive(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
                return "That archive does not exist.";

            var temp = Path.Combine(Path.GetTempPath(), "dlss5_addon_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                var problem = ExtractFromArchive(archivePath, temp, true);
                if (problem != null) return problem;
                return ImportAddonFromFolder(temp, 64, "that archive");
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: importing the renodx-dlss5 add-on from an archive failed");
                return "Could not import from the archive: " + ex.Message;
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            }
        }

        private static FileInfo FindNewestAddon(string root, int maxDepth)
        {
            FileInfo best = null;
            var queue = new Queue<KeyValuePair<string, int>>();
            queue.Enqueue(new KeyValuePair<string, int>(root, 0));
            var visited = 0;
            while (queue.Count > 0 && visited < 5000)
            {
                var item = queue.Dequeue();
                visited++;
                try
                {
                    foreach (var file in Directory.GetFiles(item.Key, "*" + AddonExtension))
                    {
                        if (!IsAddonName(Path.GetFileName(file))) continue;
                        var info = new FileInfo(file);
                        if (!LooksLikeBinary(info.FullName)) continue;
                        if (best == null || info.LastWriteTimeUtc > best.LastWriteTimeUtc) best = info;
                    }
                    if (item.Value >= maxDepth) continue;
                    foreach (var dir in Directory.GetDirectories(item.Key))
                    {
                        // Skip junctions / symlinks so a loop cannot trap the scan.
                        if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        queue.Enqueue(new KeyValuePair<string, int>(dir, item.Value + 1));
                    }
                }
                catch (Exception) { /* unreadable folder: skip it */ }
            }
            return best;
        }

        /// <summary>Name plus the file version the add-on reports, when it has one (e.g. "renodx-dlss5-4.7 0.2026.0927.1512").</summary>
        private static string DescribeAddonFile(string path, string originalName)
        {
            string version = null;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (!string.IsNullOrWhiteSpace(info.FileVersion) && info.FileVersion.Trim() != "0.0.0.0") version = info.FileVersion.Trim();
            }
            catch { }
            var stem = Path.GetFileNameWithoutExtension(originalName);
            return version == null ? stem : stem + " " + version;
        }

        /// <summary>Deletes the imported add-on. Files already copied into games are left alone.</summary>
        public string RemoveStoredAddon()
        {
            lock (addonLock)
            {
                try
                {
                    if (Directory.Exists(StorageFolder)) Directory.Delete(StorageFolder, true);
                    TryDelete(metaPath);
                    return "Removed the renodx-dlss5 add-on. Games that already have DLSS 5 keep their files: remove it there in the game's DLSS 5 section.";
                }
                catch (Exception ex)
                {
                    return "Could not remove the add-on: " + ex.Message;
                }
            }
        }

        // ---- NVIDIA runtime files -----------------------------------------------------------------

        /// <summary>
        /// Looks through a folder (e.g. a game or driver folder you already have; up to 4 levels deep) for the NVIDIA runtime DLLs
        /// and copies what it finds into the runtime folder. Nothing is downloaded here. Blocks; run on a worker thread.
        /// </summary>
        public string ImportRuntimeFiles(string sourceFolder, int maxDepth = 4)
        {
            if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
                return "That folder does not exist.";

            var target = ResolveRuntimeFolder();
            if (string.IsNullOrWhiteSpace(target)) return "No runtime folder is set.";

            var best = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<KeyValuePair<string, int>>();
            queue.Enqueue(new KeyValuePair<string, int>(sourceFolder, 0));
            var visited = 0;
            while (queue.Count > 0 && visited < 5000)
            {
                var item = queue.Dequeue();
                visited++;
                try
                {
                    foreach (var name in AllRuntimeFiles)
                    {
                        var candidate = new FileInfo(Path.Combine(item.Key, name));
                        if (!candidate.Exists || !LooksLikeBinary(candidate.FullName)) continue;
                        FileInfo current;
                        if (!best.TryGetValue(name, out current) || candidate.LastWriteTimeUtc > current.LastWriteTimeUtc)
                            best[name] = candidate;
                    }
                    if (item.Value >= maxDepth) continue;
                    foreach (var dir in Directory.GetDirectories(item.Key))
                    {
                        if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        queue.Enqueue(new KeyValuePair<string, int>(dir, item.Value + 1));
                    }
                }
                catch (Exception) { /* unreadable folder: skip it */ }
            }

            if (best.Count == 0)
                return "No NVIDIA runtime files (" + string.Join(", ", AllRuntimeFiles) + ") were found in that folder.";

            try
            {
                Directory.CreateDirectory(target);
                var copied = new List<string>();
                foreach (var pair in best)
                {
                    var destination = Path.Combine(target, pair.Key);
                    var temp = destination + ".import";
                    File.Copy(pair.Value.FullName, temp, true);
                    if (File.Exists(destination)) File.Delete(destination);
                    File.Move(temp, destination);
                    copied.Add(pair.Key);
                }
                var missing = AllRuntimeFiles.Where(n => !best.ContainsKey(n) && !File.Exists(Path.Combine(target, n))).ToList();
                var text = "Imported " + string.Join(", ", copied) + ".";
                if (missing.Count > 0) text += " Still missing: " + string.Join(", ", missing) + ".";
                return text;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: importing NVIDIA runtime files failed");
                return "Could not import the NVIDIA runtime files: " + ex.Message;
            }
        }

        /// <summary>NVIDIA's own public DLSS SDK repository. It publishes these two runtimes (not nvngx_dlssnr.dll).</summary>
        public const string NvidiaRuntimeBaseUrl = "https://github.com/NVIDIA/DLSS/raw/main/lib/Windows_x86_64/rel/";
        public static readonly string[] NvidiaPublishedFiles = { "nvngx_dlss.dll", "nvngx_dlssg.dll" };

        public bool HasNvidiaPublishedFiles => NvidiaPublishedFiles.All(HasRuntimeFile);

        /// <summary>
        /// Downloads nvngx_dlss.dll (Super Resolution) and nvngx_dlssg.dll (Frame Generation) from NVIDIA's DLSS repository on GitHub
        /// into the runtime folder, under the NVIDIA RTX SDKs license (https://github.com/NVIDIA/DLSS/blob/main/LICENSE.txt).
        /// Everything is downloaded first and only then moved into place. Blocks; run on a worker thread.
        /// </summary>
        public string DownloadNvidiaRuntime(Action<string> status, Action<long, long> progress)
        {
            var target = ResolveRuntimeFolder();
            if (string.IsNullOrWhiteSpace(target)) return "No runtime folder is set.";

            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                Directory.CreateDirectory(target);

                var staged = new List<KeyValuePair<string, string>>();
                try
                {
                    foreach (var name in NvidiaPublishedFiles)
                    {
                        status?.Invoke("Downloading " + name + " from NVIDIA…");
                        var temp = Path.Combine(target, name + ".download");
                        Download(NvidiaRuntimeBaseUrl + name, temp, 60000, progress);
                        if (!LooksLikeBinary(temp))
                        {
                            TryDelete(temp);
                            return "The download of " + name + " was not a valid file.";
                        }
                        staged.Add(new KeyValuePair<string, string>(temp, Path.Combine(target, name)));
                    }

                    foreach (var pair in staged)
                    {
                        if (File.Exists(pair.Value)) File.Delete(pair.Value);
                        File.Move(pair.Key, pair.Value);
                    }
                }
                finally
                {
                    foreach (var pair in staged) TryDelete(pair.Key);
                }

                var text = "Downloaded " + string.Join(", ", NvidiaPublishedFiles) + " from NVIDIA's DLSS repository.";
                if (!HasRuntimeFile("nvngx_dlssnr.dll"))
                    text += " nvngx_dlssnr.dll (Neural Rendering) is not published by NVIDIA: it usually ships with the renodx-dlss5 add-on, so import the add-on from a folder / archive, or use From folder / From archive here.";
                return text;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: NVIDIA runtime download failed");
                return "Could not download the NVIDIA runtime files: " + ex.Message;
            }
        }

        /// <summary>
        /// Same as <see cref="ImportRuntimeFiles"/> for an archive (.zip, or .7z / .rar / .tar / ... through 7-Zip): only the NVIDIA runtime
        /// DLLs are taken out of it, never the whole archive, so a big game archive is fine. Blocks; run on a worker thread.
        /// </summary>
        public string ImportRuntimeFromArchive(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
                return "That archive does not exist.";

            var temp = Path.Combine(Path.GetTempPath(), "dlss5_import_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temp);
                var problem = ExtractFromArchive(archivePath, temp, false);
                if (problem != null) return problem;

                var result = ImportRuntimeFiles(temp, 64);
                return result.StartsWith("No NVIDIA runtime files", StringComparison.Ordinal)
                    ? "No NVIDIA runtime files (" + string.Join(", ", AllRuntimeFiles) + ") were found in that archive."
                    : result;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: importing NVIDIA runtime files from an archive failed");
                return "Could not import from the archive: " + ex.Message;
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            }
        }

        /// <summary>
        /// Takes only the wanted files (the NVIDIA runtime DLLs and, with <paramref name="includeAddon"/>, renodx-dlss5*.addon64) out of an archive
        /// into <paramref name="temp"/>. Returns an error text or null.
        /// </summary>
        private static string ExtractFromArchive(string archivePath, string temp, bool includeAddon)
        {
            if (string.Equals(Path.GetExtension(archivePath), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                // Newest copy of each wanted file only; written flat under their own names, so no archive path can escape the temp folder.
                using (var archive = ZipFile.OpenRead(archivePath))
                {
                    var best = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in archive.Entries)
                    {
                        var path = entry.FullName.Replace('\\', '/');
                        var leaf = path.Substring(path.LastIndexOf('/') + 1);
                        var wanted = AllRuntimeFiles.Any(n => string.Equals(n, leaf, StringComparison.OrdinalIgnoreCase)) ||
                                     (includeAddon && IsAddonName(leaf));
                        if (!wanted || entry.Length > 512L * 1024 * 1024) continue;
                        ZipArchiveEntry current;
                        if (!best.TryGetValue(leaf, out current) || entry.LastWriteTime > current.LastWriteTime) best[leaf] = entry;
                    }
                    foreach (var pair in best) pair.Value.ExtractToFile(Path.Combine(temp, pair.Key), true);
                }
                return null;
            }

            bool fullRar;
            var seven = Find7zip(out fullRar);
            if (seven == null)
                return "Need 7-Zip to open this kind of archive. It ships in the extension's Tools folder; install 7-Zip or use a .zip.";
            if (!fullRar && string.Equals(Path.GetExtension(archivePath), ".rar", StringComparison.OrdinalIgnoreCase))
                return "Opening .rar needs the full 7-Zip (7z.exe with 7z.dll) in the extension's Tools folder or an installed 7-Zip. Only the small 7za.exe was found.";

            var patterns = string.Join(" ", AllRuntimeFiles) + (includeAddon ? " " + AddonPrefix + "*" + AddonExtension : string.Empty);
            var psi = new ProcessStartInfo
            {
                FileName = seven,
                Arguments = "x \"" + archivePath + "\" -o\"" + temp + "\" -y -r " + patterns,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(psi))
            {
                if (process == null) return "Could not start 7-Zip.";
                // Read both streams while waiting so a chatty archive cannot block the process.
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(15 * 60 * 1000))
                {
                    try { process.Kill(); } catch { }
                    return "Opening the archive took too long and was cancelled.";
                }
                if (process.ExitCode != 0 && !Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories).Any())
                    return "7-Zip could not open the archive (exit " + process.ExitCode + ").";
            }
            return null;
        }

        /// <summary>
        /// The full 7-Zip (7z.exe next to its 7z.dll: opens .rar too) from the extension's Tools folder or an installed 7-Zip;
        /// otherwise the bundled 7za.exe, which cannot open RAR (fullRar = false).
        /// </summary>
        private static string Find7zip(out bool fullRar)
        {
            var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            var full = new[]
            {
                Path.Combine(dir, "Tools", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
            };
            foreach (var candidate in full)
            {
                if (File.Exists(candidate) && File.Exists(Path.Combine(Path.GetDirectoryName(candidate), "7z.dll")))
                {
                    fullRar = true;
                    return candidate;
                }
            }

            fullRar = false;
            return new[] { Path.Combine(dir, "Tools", "7za.exe"), Path.Combine(dir, "7za.exe") }.FirstOrDefault(File.Exists);
        }

        /// <summary>Deletes the three NVIDIA runtime files from the default runtime folder. A folder the user chose is never touched.</summary>
        public string RemoveRuntimeFiles()
        {
            if (!IsDefaultRuntimeFolder)
                return "The runtime files are in a folder you chose, so ReShade Manager does not delete them. Remove them there yourself.";
            try
            {
                var folder = ResolveRuntimeFolder();
                foreach (var name in AllRuntimeFiles)
                    TryDelete(Path.Combine(folder, name));
                return "Removed the NVIDIA runtime files from the runtime folder. Games that already have them keep their copies.";
            }
            catch (Exception ex)
            {
                return "Could not remove the NVIDIA runtime files: " + ex.Message;
            }
        }

        // ---- Downloading (NVIDIA runtimes only) -----------------------------------------------------

        private static string CheckUrl(string url, out Uri uri)
        {
            uri = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return "The download link is not valid.";
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return "Only https downloads are allowed.";
            var host = uri.Host.ToLowerInvariant();
            var allowed = host == "github.com" || host == "api.github.com" ||
                          host == "githubusercontent.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
            return allowed ? null : "Downloads are only allowed from GitHub (this link points to " + uri.Host + ").";
        }

        private static void Download(string url, string destination, int timeoutMs, Action<long, long> progress = null)
        {
            Uri uri;
            var problem = CheckUrl(url, out uri);
            if (problem != null) throw new InvalidOperationException(problem);

            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "ReShadeManager";
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = Math.Max(timeoutMs, 30000);
            request.AllowAutoRedirect = true;
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                // The address after redirects must still be a GitHub host.
                string redirectProblem = CheckUrl(response.ResponseUri.AbsoluteUri, out _);
                if (redirectProblem != null) throw new InvalidOperationException(redirectProblem);

                var total = response.ContentLength;
                using (var input = response.GetResponseStream())
                using (var output = File.Create(destination))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        received += read;
                        progress?.Invoke(received, total);
                    }
                }
            }
        }

        /// <summary>A Windows DLL / add-on starts with "MZ". Guards against saving an HTML error page as a binary.</summary>
        private static bool LooksLikeBinary(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length < 4 * 1024) return false;
                using (var stream = File.OpenRead(path))
                    return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
            }
            catch { return false; }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private AddonMeta LoadMeta()
        {
            try { return File.Exists(metaPath) ? JsonConvert.DeserializeObject<AddonMeta>(File.ReadAllText(metaPath)) : null; }
            catch { return null; }
        }

        private void SaveMeta(AddonMeta meta)
        {
            try
            {
                Directory.CreateDirectory(baseFolder);
                File.WriteAllText(metaPath, JsonConvert.SerializeObject(meta));
            }
            catch { }
        }

        // ---- ReShade add-on build ----------------------------------------------------------------

        /// <summary>
        /// The add-on only loads in the add-on build of ReShade. Installs or updates that build when needed.
        /// Run on the UI thread (the installer touches settings).
        /// </summary>
        public async Task<bool> EnsureAddonBuildAsync(Action<string> status)
        {
            string ignored;
            var folder = plugin.ResolveReshadeFolder(true);
            var valid = ReshadeLocalSource.TryValidate(folder, out ignored);
            var version = valid ? ReshadeInstaller.GetInstalledVersion(folder) : null;

            if (valid && (string.IsNullOrEmpty(version) || !ReshadeInstaller.IsNewer(MinReshadeVersion, version)))
                return true;

            try
            {
                status?.Invoke("Installing the ReShade add-on build that DLSS 5 needs…");
                await plugin.InstallLatestReshadeAsync(false, status, null, true).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not install the ReShade add-on build for DLSS 5");
                return false;
            }
            return ReshadeLocalSource.TryValidate(plugin.ResolveReshadeFolder(true), out ignored);
        }

        // ---- Games --------------------------------------------------------------------------------

        /// <summary>Why DLSS 5 cannot be installed for this game, or null when it can.</summary>
        public string CheckGame(ReshadeGameConfig cfg, GameArchitecture arch)
        {
            if (cfg == null || !cfg.Enabled) return "ReShade is not set up for this game yet.";
            if (cfg.IsEmulatorGame) return "DLSS 5 is not installed for emulated games (the emulator folder is shared by every game).";
            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return "The game's ReShade folder no longer exists.";
            return null;
        }

        /// <summary>True for a 32-bit game (manual choice first, then what was detected). The renodx-dlss5 add-on is 64-bit only.</summary>
        public bool Is32Bit(ReshadeGameConfig cfg, GameArchitecture detected)
        {
            var resolved = cfg != null && cfg.ManualArchitecture != GameArchitecture.Unknown ? cfg.ManualArchitecture : detected;
            return resolved == GameArchitecture.X86;
        }

        /// <summary>True when the game's ReShade is the add-on build (the only one that loads .addon64 files).</summary>
        public bool UsesAddonBuild(ReshadeGameConfig cfg)
        {
            return ReshadeEmulatorSupport.PathsEqual(plugin.ResolveReshadeFolderForGame(cfg), plugin.ResolveReshadeFolder(true));
        }

        /// <summary>True when the game still carries files of the removed DLSS5 ReShade AIO method.</summary>
        public static bool IsLegacyInstall(ReshadeGameConfig cfg)
        {
            if (cfg == null || !cfg.Dlss5Enabled) return false;
            return (cfg.Dlss5Files ?? new List<string>()).Any(f =>
            {
                var leaf = Path.GetFileName(f ?? string.Empty);
                return string.Equals(leaf, LegacyAddonFileName, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(leaf, LegacyAddon32FileName, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(leaf, LegacyFeedShaderFileName, StringComparison.OrdinalIgnoreCase);
            });
        }

        /// <summary>
        /// Copies the imported add-on and the NVIDIA runtimes found in the runtime folder into the game and records every file it
        /// wrote in <see cref="ReshadeGameConfig.Dlss5Files"/>. Files of the old DLSS5 ReShade AIO method are removed first.
        /// Returns an error text or null. A note (missing runtimes, other DLSS add-ons in the folder) is returned through <paramref name="note"/>.
        /// </summary>
        public string CopyIntoGame(ReshadeGameConfig cfg, out string note)
        {
            note = null;
            if (cfg == null) return "No ReShade config for this game.";
            if (!HasAddon) return "The renodx-dlss5 add-on has not been imported yet. Import it under Downloads > DLSS 5.";

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return "The game's ReShade folder no longer exists.";

            try
            {
                // Files of the old AIO method, or of the other route, are removed first.
                if (IsLegacyInstall(cfg) || (cfg.Dlss5Enabled && IsFeederRoute(cfg))) RemoveFiles(dir, cfg);

                var written = new List<string>();
                var owned = cfg.Dlss5Files ?? new List<string>();
                CopyNeuralSet(dir, string.Empty, owned, written, ref note);

                var all = new List<string>(written);
                foreach (var old in owned)
                    if (!all.Contains(old, StringComparer.OrdinalIgnoreCase)) all.Add(old);
                cfg.Dlss5Files = all;
                cfg.Dlss5Enabled = true;
                cfg.Dlss5Route = null;
                cfg.Dlss5FeederTag = null;
                cfg.Dlss5Is32 = false;
                cfg.Dlss5Host64Created = false;
                cfg.Dlss5Tag = InstalledTag;
                return null;
            }
            catch (Exception ex)
            {
                return "Could not copy the DLSS 5 files into the game folder (is the game running?): " + ex.Message;
            }
        }

        /// <summary>
        /// Copies renodx-dlss5.addon64 and the NVIDIA runtimes found in the runtime folder into <paramref name="gameDir"/>\<paramref name="subFolder"/>
        /// (empty = next to the exe, "host64" for the 32-bit layout). A runtime DLL the folder already has is never overwritten unless an
        /// earlier install of ours wrote it. Appends notes (missing runtimes, other DLSS add-ons) to <paramref name="note"/>.
        /// </summary>
        private void CopyNeuralSet(string gameDir, string subFolder, List<string> owned, List<string> written, ref string note)
        {
            var target = string.IsNullOrEmpty(subFolder) ? gameDir : Path.Combine(gameDir, subFolder);
            Directory.CreateDirectory(target);

            var relativeAddon = string.IsNullOrEmpty(subFolder) ? AddonFileName : Path.Combine(subFolder, AddonFileName);
            File.Copy(Path.Combine(StorageFolder, AddonFileName), Path.Combine(gameDir, relativeAddon), true);
            if (!written.Contains(relativeAddon, StringComparer.OrdinalIgnoreCase)) written.Add(relativeAddon);

            // NVIDIA runtimes: from the runtime folder when present there.
            var runtime = ResolveRuntimeFolder();
            var missing = new List<string>();
            foreach (var name in RequiredRuntimeFiles.Concat(new[] { OptionalRuntimeFile }))
            {
                var relative = string.IsNullOrEmpty(subFolder) ? name : Path.Combine(subFolder, name);
                var source = string.IsNullOrWhiteSpace(runtime) ? null : Path.Combine(runtime, name);
                var destination = Path.Combine(gameDir, relative);
                if (source != null && File.Exists(source))
                {
                    if (!File.Exists(destination) || owned.Contains(relative, StringComparer.OrdinalIgnoreCase))
                    {
                        File.Copy(source, destination, true);
                        if (!written.Contains(relative, StringComparer.OrdinalIgnoreCase)) written.Add(relative);
                    }
                    else if (!SameContent(source, destination))
                        note = (note == null ? string.Empty : note + " ") + relative + " already exists in the game folder and was not replaced.";
                }
                else if (!File.Exists(destination) && name != OptionalRuntimeFile)
                    missing.Add(name);
            }

            // ReShade loads every add-on in the folder, and two neural add-ons on the same frame fight each other.
            var others = Directory.GetFiles(target, "*" + AddonExtension)
                .Select(Path.GetFileName)
                .Where(n => n.IndexOf("dlss", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            !string.Equals(n, AddonFileName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(n, FeederAddon64, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (others.Count > 0)
                note = (note == null ? string.Empty : note + " ") + "Another DLSS add-on is in " + target + " (" + string.Join(", ", others) +
                       "). Load only one neural add-on at a time: remove it if DLSS 5 looks wrong.";

            if (missing.Count > 0)
                note = (note == null ? string.Empty : note + " ") + "Missing NVIDIA runtime files: " + string.Join(", ", missing) +
                       ". Put them in " + runtime + " and start the game: they are copied in at launch.";
        }

        private static void CopyOne(string source, string dir, string name, List<string> written)
        {
            File.Copy(source, Path.Combine(dir, name), true);
            if (!written.Contains(name, StringComparer.OrdinalIgnoreCase)) written.Add(name);
        }

        private static bool SameContent(string a, string b)
        {
            try
            {
                var fa = new FileInfo(a);
                var fb = new FileInfo(b);
                return fa.Length == fb.Length && fa.LastWriteTimeUtc == fb.LastWriteTimeUtc;
            }
            catch { return false; }
        }

        /// <summary>
        /// Called after a (re-)inject built a new config: the old inject's cleanup removed the DLSS 5 files, so when the game had
        /// DLSS 5 they are put back from the local store. No network. Never throws.
        /// </summary>
        public void ReapplyAfterInject(ReshadeGameConfig cfg)
        {
            try
            {
                if (cfg == null || !cfg.Dlss5Enabled || !cfg.Enabled) return;
                string note;
                var problem = CopyRouteIntoGame(cfg, out note);
                if (problem != null) logger.Warn("ReShade Manager: DLSS 5 could not be restored after the inject: " + problem);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: DLSS 5 could not be restored after the inject");
            }
        }

        /// <summary>
        /// Called right before a game starts: when DLSS 5 was installed for it, puts the files back if something removed them or the
        /// imported add-on changed. A game that still has the old AIO files is left alone until DLSS 5 is installed for it again.
        /// </summary>
        public void RefreshOnLaunch(Game game)
        {
            if (game == null) return;
            var cfg = plugin.ConfigStore.Load(game.Id);
            if (cfg == null || !cfg.Enabled || !cfg.Dlss5Enabled) return;
            if (IsLegacyInstall(cfg) || !HasAddon) return;
            if (IsFeederRoute(cfg) && !HasFeeder) return;

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            // Runtime DLLs that are in the runtime folder but not (yet) in the game are copied in too (nothing else is updated by hand).
            var neuralDir = IsFeederRoute(cfg) && cfg.Dlss5Is32 ? Path.Combine(dir, HostFolderName) : dir;
            var runtimeMissing = RequiredRuntimeFiles.Any(n => !File.Exists(Path.Combine(neuralDir, n)) && HasRuntimeFile(n));

            var needsCopy = runtimeMissing || !string.Equals(cfg.Dlss5Tag, InstalledTag, StringComparison.OrdinalIgnoreCase);
            if (IsFeederRoute(cfg))
            {
                needsCopy = needsCopy || !FeederFilesPresent(cfg, dir) || !File.Exists(Path.Combine(neuralDir, AddonFileName)) ||
                            !string.Equals(cfg.Dlss5FeederTag, FeederTag, StringComparison.OrdinalIgnoreCase);
            }
            else
                needsCopy = needsCopy || !File.Exists(Path.Combine(dir, AddonFileName));
            if (!needsCopy) return;

            string note;
            var problem = CopyRouteIntoGame(cfg, out note);
            if (problem != null) { logger.Warn("ReShade Manager: could not update DLSS 5 in " + dir + ": " + problem); return; }
            try { plugin.ConfigStore.Save(game.Id, cfg); } catch { }
        }

        /// <summary>Puts a game's DLSS 5 files back from the local stores, by the route it was installed with.</summary>
        public string CopyRouteIntoGame(ReshadeGameConfig cfg, out string note)
        {
            return IsFeederRoute(cfg) ? CopyFeederIntoGame(cfg, out note) : CopyIntoGame(cfg, out note);
        }

        /// <summary>
        /// Removes every DLSS 5 file this plugin put into a game (ReShade itself is left alone), including the files of the old
        /// DLSS5 ReShade AIO method (host64 folder, capture shaders) for games installed before.
        /// </summary>
        public static void RemoveFiles(string gameDir, ReshadeGameConfig cfg)
        {
            if (cfg?.Dlss5Files == null || string.IsNullOrWhiteSpace(gameDir)) return;

            foreach (var relative in cfg.Dlss5Files)
            {
                if (string.IsNullOrWhiteSpace(relative)) continue;
                try
                {
                    // Only paths below the game folder are ever touched.
                    var full = Path.GetFullPath(Path.Combine(gameDir, relative));
                    var root = Path.GetFullPath(gameDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(full)) File.Delete(full);
                }
                catch { }
            }

            // Old 32-bit AIO install: host64 only holds the host's files and the logs it wrote. Removed completely when that install
            // created it, otherwise only emptied folders are cleaned up.
            try
            {
                var host = Path.GetFullPath(Path.Combine(gameDir, LegacyHostFolderName));
                var hostRoot = Path.GetFullPath(gameDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                if (Directory.Exists(host) && host.StartsWith(hostRoot, StringComparison.OrdinalIgnoreCase))
                {
                    if (cfg.Dlss5Host64Created) Directory.Delete(host, true);
                    else RemoveEmptyFolders(host);
                }
            }
            catch { }

            // Old AIO capture shaders: their folders are only removed again when nothing else lives in them.
            try
            {
                var shaders = Path.Combine(gameDir, LegacyShaderSubFolder);
                if (Directory.Exists(shaders) && !Directory.EnumerateFileSystemEntries(shaders).Any()) Directory.Delete(shaders);
                var top = Path.Combine(gameDir, "reshade-shaders");
                if (Directory.Exists(top) && !Directory.EnumerateFileSystemEntries(top).Any()) Directory.Delete(top);
            }
            catch { }

            cfg.Dlss5Files = new List<string>();
            cfg.Dlss5Tag = null;
            cfg.Dlss5FeederTag = null;
            cfg.Dlss5Is32 = false;
            cfg.Dlss5Host64Created = false;
        }

        /// <summary>Deletes a folder tree only when it holds no files at all.</summary>
        private static void RemoveEmptyFolders(string folder)
        {
            foreach (var sub in Directory.GetDirectories(folder)) RemoveEmptyFolders(sub);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }

        /// <summary>Removes DLSS 5 from one game and clears the flag so a later inject does not bring it back.</summary>
        public string RemoveFromGame(Game game, ReshadeGameConfig cfg)
        {
            if (game == null || cfg == null || !cfg.Dlss5Enabled) return "DLSS 5 was not installed by ReShade Manager for this game.";
            try
            {
                if (IsFeederRoute(cfg)) TidyFeederPreset(game, cfg);
                if (IsFeederRoute(cfg) && cfg.Dlss5Is32 && !string.IsNullOrWhiteSpace(cfg.InjectedDirectory))
                    ClearGpuPreference(Path.Combine(cfg.InjectedDirectory, FeederHostExeRelative));
                RemoveFiles(cfg.InjectedDirectory, cfg);
                cfg.Dlss5Enabled = false;
                cfg.Dlss5Route = null;
                cfg.Dlss5FeederTag = null;
                plugin.ConfigStore.Save(game.Id, cfg);
                return "DLSS 5 removed from this game.";
            }
            catch (Exception ex)
            {
                return "Could not remove DLSS 5: " + ex.Message;
            }
        }
    }
}
