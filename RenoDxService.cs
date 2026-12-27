using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Newtonsoft.Json;
using Playnite.SDK;
using Playnite.SDK.Models;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public enum RenoDxState
    {
        /// <summary>The wiki has nothing for this game.</summary>
        NoMatch,

        /// <summary>A similar name exists, but it is not close enough to apply without asking.</summary>
        Suggestion,

        /// <summary>A mod exists but cannot be installed automatically (Nexus-only, in progress, no build for this architecture).</summary>
        NotAutomatic,

        /// <summary>A matching mod was found and, once downloaded, <see cref="RenoDxResult.StoredPath"/> points at it.</summary>
        Ready,

        Failed
    }

    public class RenoDxResult
    {
        public RenoDxState State { get; set; }
        public RenoDxEntry Entry { get; set; }
        public double Score { get; set; }
        public string Url { get; set; }
        public string FileName { get; set; }
        public string StoredPath { get; set; }

        /// <summary>True when a new or changed file was fetched just now.</summary>
        public bool Downloaded { get; set; }

        public string Message { get; set; }

        /// <summary>The mod's Nexus Mods page (or its discussion thread) for mods that cannot be installed automatically.</summary>
        public string PageUrl { get; set; }
    }

    public class RenoDxLibraryItem
    {
        public Game Game { get; set; }
        public RenoDxMatch Match { get; set; }
        public bool AlreadySetUp { get; set; }
    }

    /// <summary>
    /// Finds the RenoDX add-on for a game (from the RenoDX wiki list), downloads it, keeps it current and puts it next to
    /// ReShade. Add-ons are only fetched over https from GitHub hosts: they run inside the game process.
    /// </summary>
    internal class RenoDxService
    {
        /// <summary>RenoDX needs ReShade with add-on support from this version on (per the RenoDX wiki).</summary>
        public const string MinReshadeVersion = "6.8.0";

        private static readonly ILogger logger = LogManager.GetLogger();

        private class FileMeta
        {
            public string ETag { get; set; }
            public string LastModified { get; set; }
            public DateTime CheckedUtc { get; set; }
        }

        private readonly ReShadeInjectorPlugin plugin;
        private readonly string metaPath;
        private readonly object metaLock = new object();
        private readonly object catalogLock = new object();
        private Dictionary<string, FileMeta> meta;

        public RenoDxCatalogStore Catalog { get; }

        public RenoDxService(ReShadeInjectorPlugin plugin, string dataFolder)
        {
            this.plugin = plugin;
            Catalog = new RenoDxCatalogStore(dataFolder);
            metaPath = Path.Combine(dataFolder, "renodx_files.json");
        }

        /// <summary>Where downloaded RenoDX add-ons are kept (inside the add-ons folder, so the add-on list shows them too).</summary>
        public string StorageFolder => Path.Combine(plugin.ResolveAddonsFolder(), "RenoDX");

        // ---- Catalog -----------------------------------------------------------------------

        /// <summary>Loads the wiki list when the cached copy is missing or older than three days. Blocks.</summary>
        public bool EnsureCatalog(bool force, out string error)
        {
            error = null;
            lock (catalogLock)
            {
                if (!force && !Catalog.IsStale(TimeSpan.FromDays(3))) return true;
                string refreshError;
                if (Catalog.Refresh(out refreshError)) return true;
                error = refreshError;
                return Catalog.Count > 0; // offline: the cached list is still good
            }
        }

        /// <summary>Name matching only, no network. Safe on any thread.</summary>
        public RenoDxResult Evaluate(string gameName, GameArchitecture arch, ReshadeApiVersion api)
        {
            var match = Catalog.Match(gameName, arch, api);
            if (match == null)
                return new RenoDxResult { State = RenoDxState.NoMatch, Message = "No RenoDX mod is listed for this game." };

            var entry = match.Entry;
            var result = new RenoDxResult { Entry = entry, Score = match.Score, PageUrl = entry.NexusUrl ?? entry.PageUrl };

            if (!match.IsConfident)
            {
                result.State = RenoDxState.Suggestion;
                result.Message = "Possible RenoDX mod: " + entry.Name + " (not installed automatically, the name is not an exact match).";
                return result;
            }

            if (!entry.HasDownload)
            {
                result.State = RenoDxState.NotAutomatic;
                result.Message = "RenoDX lists " + entry.Name + ", but only as a Nexus Mods download, which cannot be installed automatically." +
                                 (result.PageUrl != null ? " Get it here: " + result.PageUrl : string.Empty);
                return result;
            }

            if (!entry.Working && !plugin.Settings.Settings.RenoDxIncludeInProgress)
            {
                result.State = RenoDxState.NotAutomatic;
                result.Message = "RenoDX lists " + entry.Name + " as still in progress, so it was not installed automatically." +
                                 " Turn on \"Also install in-progress mods\" in the global settings to include these.";
                return result;
            }

            result.State = RenoDxState.Ready;
            result.Message = "RenoDX mod found: " + entry.Name +
                             (entry.IsGeneric ? " (generic " + entry.Engine + " mod)" : string.Empty) + ".";
            return result;
        }

        // ---- Downloading ---------------------------------------------------------------------

        /// <summary>Match + download in one step, on a worker thread.</summary>
        public Task<RenoDxResult> PrepareAsync(string gameName, GameArchitecture arch, ReshadeApiVersion api, bool forceCheck)
        {
            return Task.Run(() =>
            {
                string catalogError;
                EnsureCatalog(false, out catalogError);

                var result = Evaluate(gameName, arch, api);
                if (result.State == RenoDxState.NoMatch && Catalog.Count == 0 && catalogError != null)
                    result.Message = catalogError;
                if (result.State != RenoDxState.Ready) return result;

                result.Url = result.Entry.UrlFor(arch);
                if (string.IsNullOrEmpty(result.Url))
                {
                    result.State = RenoDxState.NotAutomatic;
                    result.Message = result.Entry.Name + " has no RenoDX add-on for this game's architecture.";
                    return result;
                }
                return Fetch(result, 20000, forceCheck);
            });
        }

        /// <summary>Downloads (or re-checks) the add-on at result.Url. Blocks. An existing local copy is kept when the network fails.</summary>
        public RenoDxResult Fetch(RenoDxResult result, int timeoutMs, bool forceCheck)
        {
            Uri uri;
            string problem = CheckUrl(result.Url, out uri);
            if (problem != null) return Fail(result, problem);

            var fileName = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            if (string.IsNullOrEmpty(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !ReshadeInstaller.IsAddonBinary(fileName))
                return Fail(result, "The download link does not point to a ReShade add-on file.");

            var destination = Path.Combine(StorageFolder, OwnerFolder(uri), fileName);
            result.FileName = fileName;
            result.StoredPath = destination;

            FileMeta known = GetMeta(result.Url);
            var haveFile = File.Exists(destination);

            // Checked recently: use the local copy without touching the network.
            if (haveFile && !forceCheck && known != null && DateTime.UtcNow - known.CheckedUtc < TimeSpan.FromHours(12))
                return result;

            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.UserAgent = "ReShadeManager";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = Math.Max(timeoutMs, 15000);
                request.AllowAutoRedirect = true;

                if (haveFile && known != null)
                {
                    if (!string.IsNullOrEmpty(known.ETag))
                        request.Headers[HttpRequestHeader.IfNoneMatch] = known.ETag;
                    else if (!string.IsNullOrEmpty(known.LastModified))
                    {
                        DateTime modified;
                        if (DateTime.TryParse(known.LastModified, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out modified))
                            request.IfModifiedSince = modified;
                    }
                }

                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    // The final address after redirects must still be a GitHub host.
                    string redirectProblem = CheckUrl(response.ResponseUri.AbsoluteUri, out _);
                    if (redirectProblem != null) return KeepOrFail(result, haveFile, redirectProblem);

                    Directory.CreateDirectory(Path.GetDirectoryName(destination));
                    var temp = destination + ".download";
                    using (var input = response.GetResponseStream())
                    using (var output = File.Create(temp))
                        input.CopyTo(output);

                    if (!LooksLikeBinary(temp))
                    {
                        TryDelete(temp);
                        return KeepOrFail(result, haveFile, "The download was not a valid add-on file.");
                    }

                    try
                    {
                        if (File.Exists(destination)) File.Delete(destination);
                        File.Move(temp, destination);
                    }
                    catch (IOException)
                    {
                        // The old file is in use (a game with it loaded is running). Keep it, try again next time.
                        TryDelete(temp);
                        return result;
                    }

                    SetMeta(result.Url, new FileMeta
                    {
                        ETag = response.Headers["ETag"],
                        LastModified = response.Headers["Last-Modified"],
                        CheckedUtc = DateTime.UtcNow
                    });
                    result.Downloaded = true;
                    return result;
                }
            }
            catch (WebException ex)
            {
                var http = ex.Response as HttpWebResponse;
                if (http != null && http.StatusCode == HttpStatusCode.NotModified)
                {
                    if (known != null) { known.CheckedUtc = DateTime.UtcNow; SetMeta(result.Url, known); }
                    return result;
                }
                return KeepOrFail(result, haveFile, "Could not download the RenoDX add-on: " + ex.Message);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: RenoDX download failed for " + result.Url);
                return KeepOrFail(result, haveFile, "Could not download the RenoDX add-on: " + ex.Message);
            }
        }

        private static RenoDxResult KeepOrFail(RenoDxResult result, bool haveFile, string message)
        {
            if (haveFile) { result.Message = message + " Using the copy downloaded earlier."; return result; }
            return Fail(result, message);
        }

        private static RenoDxResult Fail(RenoDxResult result, string message)
        {
            result.State = RenoDxState.Failed;
            result.Message = message;
            return result;
        }

        private static string CheckUrl(string url, out Uri uri)
        {
            uri = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)) return "The download link is not valid.";
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return "Only https downloads are allowed for RenoDX add-ons.";
            var host = uri.Host.ToLowerInvariant();
            var allowed = host == "github.com" || host.EndsWith(".github.io", StringComparison.Ordinal) ||
                          host == "githubusercontent.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
            return allowed ? null : "RenoDX add-ons are only downloaded from GitHub (this one points to " + uri.Host + ").";
        }

        /// <summary>Folder name for the add-on's origin, so two maintainers' files with the same name never overwrite each other.</summary>
        private static string OwnerFolder(Uri uri)
        {
            var host = uri.Host.ToLowerInvariant();
            string owner;
            if (host.EndsWith(".github.io", StringComparison.Ordinal))
                owner = host.Substring(0, host.Length - ".github.io".Length);
            else
            {
                var segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                owner = segments.Length > 0 ? segments[0] : host;
            }

            var sb = new StringBuilder();
            foreach (var c in owner)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.Length == 0 ? "other" : sb.ToString();
        }

        /// <summary>An add-on is a Windows DLL: it starts with "MZ". Guards against saving an HTML error page as an add-on.</summary>
        private static bool LooksLikeBinary(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Length < 32 * 1024) return false;
                using (var stream = File.OpenRead(path))
                    return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
            }
            catch { return false; }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private FileMeta GetMeta(string url)
        {
            lock (metaLock)
            {
                LoadMeta();
                FileMeta value;
                return meta.TryGetValue(url, out value) ? value : null;
            }
        }

        private void SetMeta(string url, FileMeta value)
        {
            lock (metaLock)
            {
                LoadMeta();
                meta[url] = value;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(metaPath));
                    File.WriteAllText(metaPath, JsonConvert.SerializeObject(meta));
                }
                catch { }
            }
        }

        private void LoadMeta()
        {
            if (meta != null) return;
            try
            {
                meta = File.Exists(metaPath)
                    ? JsonConvert.DeserializeObject<Dictionary<string, FileMeta>>(File.ReadAllText(metaPath)) ?? new Dictionary<string, FileMeta>()
                    : new Dictionary<string, FileMeta>();
            }
            catch { meta = new Dictionary<string, FileMeta>(); }
        }

        // ---- ReShade add-on build --------------------------------------------------------------

        /// <summary>
        /// RenoDX only loads in the add-on build of ReShade 6.8.0 or newer. Installs or updates that build when needed.
        /// Run on the UI thread (the installer touches settings).
        /// </summary>
        public async Task<bool> EnsureAddonBuildAsync(Action<string> status)
        {
            string ignored;
            var folder = plugin.ResolveReshadeFolder(true);
            var valid = ReshadeLocalSource.TryValidate(folder, out ignored);
            var version = valid ? ReshadeInstaller.GetInstalledVersion(folder) : null;

            // A build whose version cannot be read is trusted rather than reinstalled on every run.
            if (valid && (string.IsNullOrEmpty(version) || !ReshadeInstaller.IsNewer(MinReshadeVersion, version)))
                return true;

            try
            {
                status?.Invoke("Installing the ReShade add-on build that RenoDX needs…");
                await plugin.InstallLatestReshadeAsync(false, status, null, true).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not install the ReShade add-on build for RenoDX");
                return false;
            }
            return ReshadeLocalSource.TryValidate(plugin.ResolveReshadeFolder(true), out ignored);
        }

        // ---- Games that already have ReShade ------------------------------------------------------

        /// <summary>Copies the downloaded add-on next to the game's ReShade and records it in the game's config. Returns an error text or null.</summary>
        public string ApplyToInjectedGame(Game game, ReshadeGameConfig cfg, RenoDxResult result)
        {
            if (game == null || cfg == null || !cfg.Enabled) return "ReShade is not set up for this game yet.";
            if (cfg.VulkanLayerInstalled) return "RenoDX is not installed for games that use ReShade's Vulkan layer.";
            if (result == null || string.IsNullOrEmpty(result.StoredPath) || !File.Exists(result.StoredPath))
                return "The RenoDX add-on file is missing.";

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return "The game's ReShade folder no longer exists.";

            try
            {
                if (cfg.InjectedAddons == null) cfg.InjectedAddons = new List<string>();

                // A different RenoDX file installed earlier by this plugin (the wiki switched files): remove it.
                var old = cfg.RenoDxAddonFile;
                if (!string.IsNullOrEmpty(old) && !string.Equals(old, result.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(Path.Combine(dir, old));
                    cfg.InjectedAddons.RemoveAll(n => string.Equals(n, old, StringComparison.OrdinalIgnoreCase));
                }

                File.Copy(result.StoredPath, Path.Combine(dir, result.FileName), true);
                if (!cfg.InjectedAddons.Any(n => string.Equals(n, result.FileName, StringComparison.OrdinalIgnoreCase)))
                    cfg.InjectedAddons.Add(result.FileName);

                cfg.RenoDxAddonFile = result.FileName;
                cfg.RenoDxSourceUrl = result.Url;
                cfg.RenoDxEntryName = result.Entry?.Name;
                plugin.ConfigStore.Save(game.Id, cfg);
                return null;
            }
            catch (Exception ex)
            {
                return "Could not copy the RenoDX add-on into the game folder (is the game running?): " + ex.Message;
            }
        }

        /// <summary>
        /// Called right before a game starts: when RenoDX was installed for it, checks for a newer build (short timeout, so a
        /// slow connection never holds up the launch) and puts the file back if something removed it.
        /// </summary>
        public void RefreshOnLaunch(Game game)
        {
            var settings = plugin.Settings.Settings;
            if (game == null || !settings.AutoRenoDx) return;

            var cfg = plugin.ConfigStore.Load(game.Id);
            if (cfg == null || !cfg.Enabled || cfg.VulkanLayerInstalled || cfg.DisableAutoRenoDx ||
                string.IsNullOrEmpty(cfg.RenoDxAddonFile) || string.IsNullOrEmpty(cfg.RenoDxSourceUrl))
                return;

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            var result = new RenoDxResult { State = RenoDxState.Ready, Url = cfg.RenoDxSourceUrl };
            if (settings.RenoDxKeepUpdated)
                Fetch(result, 6000, false);
            else
            {
                Uri uri;
                if (CheckUrl(cfg.RenoDxSourceUrl, out uri) != null) return;
                result.FileName = cfg.RenoDxAddonFile;
                result.StoredPath = Path.Combine(StorageFolder, OwnerFolder(uri), cfg.RenoDxAddonFile);
            }

            if (result.State == RenoDxState.Failed || string.IsNullOrEmpty(result.StoredPath) || !File.Exists(result.StoredPath)) return;

            var target = Path.Combine(dir, cfg.RenoDxAddonFile);
            if (!string.Equals(result.FileName, cfg.RenoDxAddonFile, StringComparison.OrdinalIgnoreCase)) return;
            if (result.Downloaded || !File.Exists(target))
            {
                try { File.Copy(result.StoredPath, target, true); }
                catch (Exception ex) { logger.Warn(ex, "ReShade Manager: could not update RenoDX in " + dir); }
            }
        }

        /// <summary>Removes the RenoDX add-on this plugin put into a game (the ReShade install itself is left alone).</summary>
        public string RemoveFromGame(Game game, ReshadeGameConfig cfg)
        {
            if (game == null || cfg == null || string.IsNullOrEmpty(cfg.RenoDxAddonFile)) return "RenoDX was not installed by ReShade Manager for this game.";
            try
            {
                var dir = cfg.InjectedDirectory;
                if (!string.IsNullOrWhiteSpace(dir)) TryDelete(Path.Combine(dir, cfg.RenoDxAddonFile));
                var name = cfg.RenoDxAddonFile;
                cfg.InjectedAddons?.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                cfg.RenoDxAddonFile = null;
                cfg.RenoDxSourceUrl = null;
                cfg.RenoDxEntryName = null;
                plugin.ConfigStore.Save(game.Id, cfg);
                return "RenoDX removed from this game.";
            }
            catch (Exception ex)
            {
                return "Could not remove RenoDX: " + ex.Message;
            }
        }

        /// <summary>
        /// Adds RenoDX to a game that already has ReShade (no new inject): detects the exe, fetches the matching add-on and
        /// copies it in. Returns null on success, otherwise the reason.
        /// </summary>
        public async Task<string> AddToInjectedGameAsync(Game game, ReshadeGameConfig cfg)
        {
            if (game == null || cfg == null || !cfg.Enabled) return "ReShade is not set up for this game yet.";
            if (cfg.VulkanLayerInstalled) return "RenoDX is not installed for games that use ReShade's Vulkan layer.";

            var info = await Task.Run(() =>
            {
                var injection = new ReshadeInjectionService();
                var exe = !string.IsNullOrEmpty(cfg.ManualExePath) && File.Exists(cfg.ManualExePath)
                    ? cfg.ManualExePath
                    : GameSettingsViewModel.ResolveExePath(game, out _);
                var arch = cfg.ManualArchitecture;
                var api = cfg.ManualApiVersion;
                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                {
                    if (arch == GameArchitecture.Unknown) arch = injection.DetectArchitecture(exe);
                    if (api == ReshadeApiVersion.Unknown) api = injection.DetectGraphicsApi(exe);
                }
                return new KeyValuePair<GameArchitecture, ReshadeApiVersion>(arch, api);
            }).ConfigureAwait(true);

            var result = await PrepareAsync(game.Name, info.Key, info.Value, true).ConfigureAwait(true);
            if (result.State != RenoDxState.Ready) return result.Message;

            // The add-on only loads in the add-on build of ReShade; switching builds means a fresh inject, so do not do it silently.
            var usesAddonBuild = ReshadeEmulatorSupport.PathsEqual(plugin.ResolveReshadeFolderForGame(cfg), plugin.ResolveReshadeFolder(true));
            if (!usesAddonBuild)
                return "This game uses the standard ReShade build. Switch it to \"ReShade Addon\" in the game's ReShade panel and inject again, then RenoDX will be installed.";

            return ApplyToInjectedGame(game, cfg, result);
        }

        // ---- Whole library ---------------------------------------------------------------------

        /// <summary>Matches every installed game's name against the list. No exe scanning, no downloads. Blocks; run on a worker thread.</summary>
        public List<RenoDxLibraryItem> ScanLibrary(out string error)
        {
            var items = new List<RenoDxLibraryItem>();
            EnsureCatalog(false, out error);
            if (Catalog.Count == 0) return items;

            foreach (var game in plugin.PlayniteApi.Database.Games.ToList())
            {
                if (game == null || !game.IsInstalled || string.IsNullOrWhiteSpace(game.Name)) continue;
                var match = Catalog.Match(game.Name, GameArchitecture.Unknown, ReshadeApiVersion.Unknown);
                if (match == null) continue;

                var cfg = plugin.ConfigStore.Load(game.Id);
                items.Add(new RenoDxLibraryItem
                {
                    Game = game,
                    Match = match,
                    AlreadySetUp = cfg != null && cfg.Enabled && !string.IsNullOrEmpty(cfg.RenoDxAddonFile)
                });
            }
            return items.OrderBy(i => i.Game.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>
        /// Match the library, then (after one confirmation) set up ReShade with RenoDX in every game that has a mod and
        /// install RenoDX in games that already have ReShade. Runs on the UI thread; every step awaits.
        /// </summary>
        public async Task RunLibrarySetupAsync()
        {
            var api = plugin.PlayniteApi;
            plugin.NotifyInfo("reshade-manager-renodx-library", "RenoDX: matching your library with the RenoDX list…");
            string error = null;
            var items = await Task.Run(() => ScanLibrary(out error)).ConfigureAwait(true);
            if (items.Count == 0)
            {
                api.Dialogs.ShowErrorMessage(error ?? "No installed game matches the RenoDX list.", "ReShade Manager");
                return;
            }

            var settings = plugin.Settings.Settings;
            var todo = items.Where(i => i.Match.IsConfident && i.Match.Entry.HasDownload &&
                                        (i.Match.Entry.Working || settings.RenoDxIncludeInProgress)).ToList();
            var suggestions = items.Where(i => i.Match.IsSuggestion).ToList();
            var pending = todo.Where(i => !i.AlreadySetUp).ToList();
            var manual = items.Where(i => i.Match.IsConfident && !i.Match.Entry.HasDownload).ToList();

            var text = new StringBuilder();
            text.AppendLine("RenoDX has a mod for " + todo.Count + " of your installed games" +
                            (todo.Count - pending.Count > 0 ? " (" + (todo.Count - pending.Count) + " already set up)." : "."));
            foreach (var item in pending.Take(15))
                text.AppendLine("  • " + item.Game.Name);
            if (pending.Count > 15) text.AppendLine("  … and " + (pending.Count - 15) + " more");
            if (manual.Count > 0)
            {
                text.AppendLine();
                text.AppendLine(manual.Count + " more have a mod that is only on Nexus Mods (download it there):");
                foreach (var item in manual.Take(8))
                    text.AppendLine("  • " + item.Game.Name + "  →  " + (item.Match.Entry.NexusUrl ?? item.Match.Entry.PageUrl ?? "see the RenoDX wiki"));
                if (manual.Count > 8) text.AppendLine("  … and " + (manual.Count - 8) + " more (see the RenoDX wiki)");
            }
            if (suggestions.Count > 0)
            {
                text.AppendLine();
                text.AppendLine(suggestions.Count + " more look similar but are not an exact name match, so they are skipped:");
                foreach (var item in suggestions.Take(8))
                    text.AppendLine("  • " + item.Game.Name + "  →  " + item.Match.Entry.Name);
            }

            if (pending.Count == 0)
            {
                api.Dialogs.ShowMessage(text.ToString(), "ReShade Manager — RenoDX");
                return;
            }

            text.AppendLine();
            text.AppendLine("Install ReShade and RenoDX in the " + pending.Count + " games now? This can take a while.");
            if (api.Dialogs.ShowMessage(text.ToString(), "ReShade Manager — RenoDX", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            // RenoDX needs the ReShade add-on build; fetch it once up front instead of failing game by game.
            plugin.NotifyInfo("reshade-manager-renodx-library", "RenoDX: making sure the ReShade add-on build is installed…");
            if (!await EnsureAddonBuildAsync(null).ConfigureAwait(true))
            {
                api.Dialogs.ShowErrorMessage("The ReShade add-on build (6.8.0 or newer) could not be installed, so RenoDX cannot be set up.", "ReShade Manager");
                return;
            }

            var ok = 0;
            var skipped = new List<string>();
            var failed = new List<string>();
            for (var i = 0; i < pending.Count; i++)
            {
                var game = pending[i].Game;
                plugin.NotifyInfo("reshade-manager-renodx-library", "RenoDX: setting up " + (i + 1) + " of " + pending.Count + " — " + game.Name);
                try
                {
                    var existing = plugin.ConfigStore.Load(game.Id);
                    if (existing != null && existing.Enabled)
                    {
                        // ReShade is already in this game: only add RenoDX.
                        var problem = await AddToInjectedGameAsync(game, existing).ConfigureAwait(true);
                        if (problem == null) ok++;
                        else skipped.Add(game.Name + " — " + problem);
                        continue;
                    }

                    var vm = new GameSettingsViewModel(plugin, game) { ForceRenoDx = true };
                    vm.Detect();
                    await vm.AutoInjectAsync().ConfigureAwait(true);
                    var cfg = plugin.ConfigStore.Load(game.Id);
                    if (cfg != null && cfg.Enabled && !string.IsNullOrEmpty(cfg.RenoDxAddonFile)) ok++;
                    else if (cfg != null && cfg.Enabled) skipped.Add(game.Name + " — " + (vm.RenoDxStatusText ?? "RenoDX was not installed"));
                    else failed.Add(game.Name + " — " + (vm.StatusText ?? "ReShade could not be set up"));
                }
                catch (Exception ex)
                {
                    logger.Warn(ex, "ReShade Manager: RenoDX library setup failed for " + game.Name);
                    failed.Add(game.Name + " — " + ex.Message);
                }
            }

            var summary = new StringBuilder();
            summary.AppendLine("RenoDX installed in " + ok + " game" + (ok == 1 ? "" : "s") + ".");
            if (skipped.Count > 0)
            {
                summary.AppendLine(skipped.Count + " could not get RenoDX:");
                foreach (var line in skipped.Take(10)) summary.AppendLine("  • " + line);
            }
            if (failed.Count > 0)
            {
                summary.AppendLine(failed.Count + " could not be set up:");
                foreach (var line in failed.Take(10)) summary.AppendLine("  • " + line);
            }
            api.Dialogs.ShowMessage(summary.ToString(), "ReShade Manager — RenoDX");
        }
    }
}
