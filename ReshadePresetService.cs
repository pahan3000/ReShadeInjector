using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Playnite.SDK;
using Playnite.SDK.Models;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class PresetImportResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }

        /// <summary>The preset .ini files now in the library folder.</summary>
        public List<string> Files { get; set; } = new List<string>();
    }

    /// <summary>The preset a game gets without choosing one itself, and why.</summary>
    public class AutomaticPreset
    {
        public string Name { get; set; }
        public string Path { get; set; }

        /// <summary>"platform rule: Sony PlayStation 2" or "global preset".</summary>
        public string Source { get; set; }
    }

    /// <summary>
    /// Keeps the user's ReShade presets in a library folder and makes one a game's preset.
    /// Which preset a game uses: its own pick (explicit preset, or "keep current"), else the first platform rule that
    /// matches one of its platforms, else the global preset.
    /// </summary>
    internal class ReshadePresetService
    {
        private static readonly ILogger logger = LogManager.GetLogger();


        private readonly ReShadeInjectorPlugin plugin;

        public ReshadePresetService(ReShadeInjectorPlugin plugin)
        {
            this.plugin = plugin;
        }

        public string LibraryFolder => Path.Combine(plugin.GetPluginUserDataPath(), "Presets", "Library");

        // ---- Library ------------------------------------------------------------------------------

        /// <summary>Names (without .ini) of the presets that were imported.</summary>
        public List<string> ListLibrary()
        {
            try
            {
                if (!Directory.Exists(LibraryFolder)) return new List<string>();
                return Directory.EnumerateFiles(LibraryFolder, "*.ini")
                    .Select(Path.GetFileNameWithoutExtension)
                    .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
            catch { return new List<string>(); }
        }

        /// <summary>Full path of an imported preset, or null for a name that is not a plain file name.</summary>
        public string PathFor(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name)) return null;
            return Path.Combine(LibraryFolder, name + ".ini");
        }

        /// <summary>
        /// Renames an imported preset (and the games that use it). Returns the final name, or null when it could not be renamed.
        /// </summary>
        public string Rename(string oldName, string newName)
        {
            try
            {
                var from = PathFor(oldName);
                var clean = Sanitize(newName);
                if (from == null || !File.Exists(from) || string.IsNullOrWhiteSpace(newName)) return null;
                if (string.Equals(clean, oldName, StringComparison.Ordinal)) return oldName;

                var final = clean;
                var n = 2;
                while (File.Exists(PathFor(final)) && !string.Equals(final, oldName, StringComparison.OrdinalIgnoreCase))
                    final = clean + " (" + n++ + ")";

                File.Move(from, PathFor(final));

                foreach (var pair in plugin.ConfigStore.LoadAll())
                {
                    if (pair.Value != null && string.Equals(pair.Value.LibraryPreset, oldName, StringComparison.Ordinal))
                    {
                        pair.Value.LibraryPreset = final;
                        plugin.ConfigStore.Save(pair.Key, pair.Value);
                    }
                }
                return final;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not rename preset " + oldName);
                return null;
            }
        }

        /// <summary>Puts the current copy of an imported preset into every game that uses it. Returns how many games were updated.</summary>
        public int ReapplyToGames(string name)
        {
            var path = PathFor(name);
            if (path == null || !File.Exists(path)) return 0;
            var updated = 0;
            foreach (var pair in plugin.ConfigStore.LoadAll())
            {
                var cfg = pair.Value;
                if (cfg == null || !cfg.Enabled || !string.Equals(cfg.LibraryPreset, name, StringComparison.Ordinal)) continue;
                var game = plugin.PlayniteApi.Database.Games.Get(pair.Key);
                if (game != null && Apply(game, cfg, path) == null) updated++;
            }
            return updated;
        }

        public bool Remove(string name)
        {
            try
            {
                var path = PathFor(name);
                if (path == null || !File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch { return false; }
        }

        // ---- Global and platform presets ------------------------------------------------------------

        private string ExistingPresetPath(string name)
        {
            var path = PathFor(name);
            return path != null && File.Exists(path) ? path : null;
        }

        /// <summary>
        /// The platform-rule / global preset for a game, ignoring what the game itself chose.
        /// Null when no rule matches and there is no global preset (or the preset file is gone).
        /// </summary>
        public AutomaticPreset PeekAutomatic(Game game)
        {
            if (game == null) return null;
            var settings = plugin.Settings?.Settings;
            if (settings == null) return null;

            try
            {
                if (settings.PlatformPresets != null)
                {
                    foreach (var rule in settings.PlatformPresets)
                    {
                        if (rule == null || string.IsNullOrEmpty(rule.Preset) || !rule.Matches(game)) continue;
                        var path = ExistingPresetPath(rule.Preset);
                        if (path == null) continue;
                        var matched = (game.Platforms ?? new List<Playnite.SDK.Models.Platform>())
                            .Where(p => p != null && ((rule.PlatformIds != null && rule.PlatformIds.Contains(p.Id)) ||
                                                      (rule.PlatformNames != null && rule.PlatformNames.Any(n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase)))))
                            .Select(p => p.Name)
                            .FirstOrDefault();
                        return new AutomaticPreset
                        {
                            Name = rule.Preset,
                            Path = path,
                            Source = "platform rule" + (string.IsNullOrEmpty(matched) ? string.Empty : ": " + matched)
                        };
                    }
                }

                if (!string.IsNullOrEmpty(settings.GlobalPreset))
                {
                    var path = ExistingPresetPath(settings.GlobalPreset);
                    if (path != null) return new AutomaticPreset { Name = settings.GlobalPreset, Path = path, Source = "global preset" };
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not work out the platform / global preset");
            }
            return null;
        }

        /// <summary>
        /// The preset a game follows automatically. Null when the game made its own choice (an imported preset,
        /// "keep current", or a preset picked inside ReShade's overlay) or when no rule / global preset applies.
        /// </summary>
        public AutomaticPreset ResolveAutomatic(Game game, ReshadeGameConfig cfg)
        {
            if (cfg != null)
            {
                if (cfg.DoNotUseReShadeForThisGame || cfg.KeepCurrentPreset) return null;
                if (!string.IsNullOrEmpty(cfg.LibraryPreset)) return null;
                if (!string.IsNullOrWhiteSpace(cfg.PresetFile)) return null;
            }
            return PeekAutomatic(game);
        }

        /// <summary>True for a PresetPath value ReShade Manager may replace: empty, the game's default file, or a file of the library.</summary>
        private bool IsManagedPresetValue(string dir, string value, string ownFile)
        {
            if (string.IsNullOrWhiteSpace(value)) return true;
            try
            {
                var clean = value.Trim().Trim('"');
                var full = Path.GetFullPath(Path.IsPathRooted(clean) ? clean : Path.Combine(dir, clean));
                if (string.Equals(full, Path.GetFullPath(Path.Combine(dir, LegacyPresetFile)), StringComparison.OrdinalIgnoreCase)) return true;
                if (!string.IsNullOrEmpty(ownFile) && string.Equals(full, Path.GetFullPath(ownFile), StringComparison.OrdinalIgnoreCase)) return true;
                return IsInsideLibrary(full);
            }
            catch { return false; }
        }

        private bool IsInsideLibrary(string fullPath)
        {
            try
            {
                var library = Path.GetFullPath(LibraryFolder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                return Path.GetFullPath(fullPath).StartsWith(library, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // ---- The game's own preset file ("<game name>.ini") -----------------------------------------

        private const string LegacyPresetFile = "ReShadePreset.ini";

        /// <summary>
        /// File name of the game's own preset: the game's name plus ".ini" instead of the anonymous "ReShadePreset.ini".
        /// A file of that name that is not a ReShade preset (for example the game's own settings file) is never taken over:
        /// the name gets " (ReShade)" added instead.
        /// </summary>
        public string OwnPresetFileName(Game game, ReshadeGameConfig cfg, string dir)
        {
            var clean = Sanitize(game?.Name);
            // These would collide with ReShade's own files.
            if (string.Equals(clean, "ReShade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(clean, "ReShadePreset", StringComparison.OrdinalIgnoreCase))
                clean += " preset";

            var name = clean + ".ini";
            try
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    var full = Path.Combine(dir, name);
                    var ours = cfg?.InjectedIniFiles != null && cfg.InjectedIniFiles.Any(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
                    if (File.Exists(full) && !ours && new FileInfo(full).Length > 0 && !IsPreset(full))
                        name = clean + " (ReShade).ini";
                }
            }
            catch { }
            return name;
        }

        /// <summary>
        /// Renames the game's preset file from "ReShadePreset.ini" to "&lt;game name&gt;.ini" and points the game's ReShade.ini at it
        /// (also for games that are already injected). A preset the user picked inside ReShade's overlay, or a library preset, is left alone.
        /// Returns true when something changed. Emulated games keep their preset in the plugin's data folder and are not touched.
        /// </summary>
        public bool AdoptGameNamedPreset(Game game, ReshadeGameConfig cfg, bool persist = true)
        {
            if (game == null || cfg == null || !cfg.Enabled || cfg.IsEmulatorGame) return false;
            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;

            try
            {
                var ownName = OwnPresetFileName(game, cfg, dir);
                var own = Path.Combine(dir, ownName);
                var legacy = Path.Combine(dir, LegacyPresetFile);

                var current = ReshadeEmulatorSupport.ReadPresetPath(dir);
                string currentFull = null;
                if (!string.IsNullOrWhiteSpace(current))
                {
                    var clean = current.Trim().Trim('"');
                    currentFull = Path.GetFullPath(Path.IsPathRooted(clean) ? clean : Path.Combine(dir, clean));
                }

                var atLegacy = currentFull == null || ReshadeEmulatorSupport.PathsEqual(currentFull, legacy);
                var atOwn = currentFull != null && ReshadeEmulatorSupport.PathsEqual(currentFull, own);
                if (!atLegacy && !atOwn) return false; // a library preset or one picked in ReShade's overlay

                var changed = false;
                if (atLegacy)
                {
                    if (File.Exists(legacy))
                    {
                        if (File.Exists(own)) return false; // both exist: do not overwrite either one
                        File.Move(legacy, own);
                        var legacyBackup = legacy + ".rsm-backup";
                        var ownBackup = own + ".rsm-backup";
                        if (File.Exists(legacyBackup) && !File.Exists(ownBackup)) File.Move(legacyBackup, ownBackup);
                    }

                    string error;
                    if (!ReshadeEmulatorSupport.SetPresetPath(dir, ".\\" + ownName, out error))
                    {
                        logger.Warn("ReShade Manager: could not point ReShade.ini at " + ownName + ": " + error);
                        return false;
                    }
                    changed = true;
                }

                // Remove deletes the files ReShade Manager wrote, so the list has to carry the new name.
                if (cfg.InjectedIniFiles != null)
                {
                    var i = cfg.InjectedIniFiles.FindIndex(f => string.Equals(f, LegacyPresetFile, StringComparison.OrdinalIgnoreCase));
                    if (i >= 0)
                    {
                        cfg.InjectedIniFiles[i] = ownName;
                        changed = true;
                    }
                }

                if (changed && persist) plugin.ConfigStore.Save(game.Id, cfg);
                return changed;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not rename the preset of " + game.Name + " (is the game running?)");
                return false;
            }
        }

        /// <summary>
        /// Games with ReShade in their own folder (not emulated): the platform / global preset is a template. It is copied
        /// ONCE into the game's own ReShadePreset.ini (the previous file is kept as ".rsm-backup"), and the game's
        /// ReShade.ini points at that own file. Changes made in ReShade's overlay therefore stay in this game and never
        /// reach the shared preset or the other games. A game still pointing into the library (older versions shared the
        /// file) is moved onto its own copy of it. A preset the user picked inside ReShade's overlay is left alone.
        /// Returns true when the game's files were changed. <paramref name="persist"/> false: the caller saves cfg itself.
        /// </summary>
        public bool ApplyAutomaticPresetPath(Game game, ReshadeGameConfig cfg, out AutomaticPreset used, bool persist = true)
        {
            used = null;
            if (game == null || cfg == null || !cfg.Enabled || cfg.IsEmulatorGame) return false;
            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;

            try
            {
                // The game's preset file carries the game's name ("ReShadePreset.ini" is renamed here).
                var adopted = AdoptGameNamedPreset(game, cfg, persist);
                var ownName = OwnPresetFileName(game, cfg, dir);
                var own = Path.Combine(dir, ownName);

                var current = ReshadeEmulatorSupport.ReadPresetPath(dir);
                if (!IsManagedPresetValue(dir, current, own)) return adopted;

                var auto = ResolveAutomatic(game, cfg);
                if (auto == null) return ReleaseLibraryPresetPath(dir, ownName) || adopted;

                used = auto;

                // The game always works on its own file, never on the library file.
                var changed = ReleaseLibraryPresetPath(dir, ownName) || adopted;
                if (cfg.AutoPresetSeeded) return changed;

                var backup = own + ".rsm-backup";
                if (File.Exists(own) && !File.Exists(backup)) File.Copy(own, backup);
                File.Copy(auto.Path, own, true);
                cfg.AutoPresetSeeded = true;
                cfg.AutoPresetName = auto.Name;
                if (persist) plugin.ConfigStore.Save(game.Id, cfg);
                return true;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not select the platform / global preset for " + game.Name);
                return false;
            }
        }

        /// <summary>
        /// Points a game folder's ReShade.ini back at the game's own preset file when it points at a library preset.
        /// <paramref name="ownFileName"/> is the game's own file name (see <see cref="OwnPresetFileName"/>); default "ReShadePreset.ini".
        /// </summary>
        public bool ReleaseLibraryPresetPath(string dir, string ownFileName = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
                var current = ReshadeEmulatorSupport.ReadPresetPath(dir);
                if (string.IsNullOrWhiteSpace(current)) return false;
                var clean = current.Trim().Trim('"');
                var full = Path.GetFullPath(Path.IsPathRooted(clean) ? clean : Path.Combine(dir, clean));
                if (!IsInsideLibrary(full)) return false;

                var ownName = string.IsNullOrWhiteSpace(ownFileName) ? LegacyPresetFile : ownFileName;
                // An older default file is carried over to the game-named one, so the game does not lose its own preset.
                var legacy = Path.Combine(dir, LegacyPresetFile);
                var own = Path.Combine(dir, ownName);
                if (!string.Equals(ownName, LegacyPresetFile, StringComparison.OrdinalIgnoreCase) && File.Exists(legacy) && !File.Exists(own))
                {
                    try { File.Move(legacy, own); } catch { ownName = LegacyPresetFile; }
                }
                string error;
                return ReshadeEmulatorSupport.SetPresetPath(dir, ".\\" + ownName, out error);
            }
            catch { return false; }
        }

        /// <summary>Applies the platform / global presets to every injected game that is not emulated (emulated games get theirs at launch).</summary>
        public int ApplyAutomaticToInjectedGames()
        {
            var changed = 0;
            try
            {
                foreach (var pair in plugin.ConfigStore.LoadAll())
                {
                    var cfg = pair.Value;
                    if (cfg == null || !cfg.Enabled || cfg.IsEmulatorGame) continue;
                    var game = plugin.PlayniteApi.Database.Games.Get(pair.Key);
                    AutomaticPreset used;
                    if (game != null && ApplyAutomaticPresetPath(game, cfg, out used)) changed++;
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not apply the platform / global presets");
            }
            return changed;
        }

        // ---- Import -------------------------------------------------------------------------------

        /// <summary>Reads a single preset .ini into the library. (Archives go through <see cref="PackImportUi"/>.) Blocks.</summary>
        public PresetImportResult Import(string path)
        {
            var result = new PresetImportResult();
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) { result.Message = "The file could not be found."; return result; }
                if (!IsPreset(path)) { result.Message = "That file is not a ReShade preset (it has no Techniques= line)."; return result; }

                Directory.CreateDirectory(LibraryFolder);
                result.Files.Add(StoreInLibrary(path, Sanitize(Path.GetFileNameWithoutExtension(path))));
                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: preset import failed for " + path);
                result.Message = "Could not import the preset: " + ex.Message;
                return result;
            }
        }

        /// <summary>Puts presets found in an archive into the library. One preset takes the archive's name. Returns the library files.</summary>
        public List<string> AddFilesToLibrary(IList<string> files, string baseName)
        {
            var added = new List<string>();
            Directory.CreateDirectory(LibraryFolder);
            foreach (var file in files)
            {
                var name = files.Count == 1 ? Sanitize(baseName) : Sanitize(Path.GetFileNameWithoutExtension(file));
                added.Add(StoreInLibrary(file, name));
            }
            return added;
        }

        private string StoreInLibrary(string file, string baseName)
        {
            var target = Path.Combine(LibraryFolder, baseName + ".ini");
            var n = 2;
            while (File.Exists(target))
                target = Path.Combine(LibraryFolder, baseName + " (" + n++ + ").ini");
            File.Copy(file, target);
            return target;
        }

        private static bool IsPreset(string path)
        {
            try
            {
                foreach (var line in File.ReadLines(path))
                    if (line.TrimStart().StartsWith("Techniques=", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        private static string Sanitize(string name)
        {
            var sb = new StringBuilder();
            foreach (var c in name ?? "preset")
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
            var text = sb.ToString().Trim().Trim('.');
            return text.Length == 0 ? "preset" : (text.Length > 80 ? text.Substring(0, 80) : text);
        }

        // ---- Requirements ---------------------------------------------------------------------

        /// <summary>Effect files the preset turns on that are not in the shader folder (e.g. "qUINT_lightroom.fx").</summary>
        public List<string> FindMissingEffects(string presetPath)
        {
            var missing = new List<string>();
            try
            {
                string techniques = null;
                foreach (var line in File.ReadLines(presetPath))
                {
                    var t = line.Trim();
                    if (t.StartsWith("Techniques=", StringComparison.OrdinalIgnoreCase)) { techniques = t.Substring("Techniques=".Length); break; }
                }
                if (string.IsNullOrWhiteSpace(techniques)) return missing;

                var shaders = plugin.Settings.Settings.EffectiveShadersFolder();
                var files = techniques.Split(',')
                    .Select(x => x.Trim())
                    .Where(x => x.Contains("@"))
                    .Select(x => x.Substring(x.LastIndexOf('@') + 1))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (files.Count == 0) return missing;

                var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(shaders) && Directory.Exists(shaders))
                    foreach (var fx in Directory.EnumerateFiles(shaders, "*.fx", SearchOption.AllDirectories))
                        have.Add(Path.GetFileName(fx));

                missing = files.Where(f => !have.Contains(f)).ToList();
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "ReShade Manager: could not check the preset's shaders");
            }
            return missing;
        }

        // ---- Applying ---------------------------------------------------------------------------

        /// <summary>
        /// Makes a library preset the preset of a game: the game's own preset file for emulated games, otherwise the
        /// preset file its ReShade.ini points at. The previous file is kept once as ".rsm-backup". Returns an error or null.
        /// </summary>
        public string Apply(Game game, ReshadeGameConfig cfg, string presetPath)
        {
            if (game == null || cfg == null || !cfg.Enabled) return "ReShade is not set up for this game yet.";
            return ApplyFile(game, cfg, presetPath);
        }

        /// <summary>Like <see cref="Apply"/> but also usable right after an inject, before the config is saved.</summary>
        public string ApplyFile(Game game, ReshadeGameConfig cfg, string presetPath)
        {
            if (game == null || cfg == null) return "ReShade is not set up for this game yet.";
            if (string.IsNullOrEmpty(presetPath) || !File.Exists(presetPath)) return "The preset file is missing.";

            try
            {
                // A game that follows a library preset must not have that shared file overwritten by this one.
                if (!cfg.IsEmulatorGame)
                {
                    ReleaseLibraryPresetPath(cfg.InjectedDirectory, OwnPresetFileName(game, cfg, cfg.InjectedDirectory));
                    AdoptGameNamedPreset(game, cfg, true); // "ReShadePreset.ini" becomes "<game name>.ini"
                }

                var target = GetTargetPath(game, cfg);
                if (target == null) return "The game's ReShade folder no longer exists.";

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                var backup = target + ".rsm-backup";
                if (File.Exists(target) && !File.Exists(backup)) File.Copy(target, backup);
                File.Copy(presetPath, target, true);
                return null;
            }
            catch (Exception ex)
            {
                return "Could not apply the preset (is the game running?): " + ex.Message;
            }
        }

        /// <summary>The preset file a game really uses right now (null when ReShade's folder for the game is gone).</summary>
        public string GetTargetPath(Game game, ReshadeGameConfig cfg)
        {
            if (game == null || cfg == null) return null;

            // A platform / global preset is only a template that was copied into the game: the game's own file is the preset.
            if (cfg.IsEmulatorGame && cfg.UsePerGamePreset) return plugin.GetEffectivePresetPath(game.Id, cfg);

            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            var target = ResolvePresetTarget(dir);
            // ReShade.ini still points into the library (the game just stopped following a rule): the game's own file is the default one.
            return IsInsideLibrary(target) ? Path.Combine(dir, OwnPresetFileName(game, cfg, dir)) : target;
        }

        /// <summary>
        /// Folders ReShade searches for effects in this game (its ReShade.ini EffectSearchPaths), so the editor finds
        /// the same shader files that ReShade shows in its overlay.
        /// </summary>
        public List<string> GetShaderSearchFolders(ReshadeGameConfig cfg)
        {
            var result = new List<string>();
            try
            {
                var dir = cfg?.InjectedDirectory;
                if (string.IsNullOrWhiteSpace(dir)) return result;
                var ini = Path.Combine(dir, "ReShade.ini");
                if (!File.Exists(ini)) return result;

                foreach (var line in File.ReadLines(ini))
                {
                    var l = line.Trim();
                    if (!l.StartsWith("EffectSearchPaths=", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var raw in l.Substring("EffectSearchPaths=".Length).Split(','))
                    {
                        var entry = raw.Trim().TrimEnd('*').TrimEnd('\\', '/');
                        if (entry.Length == 0) continue;
                        var full = Path.GetFullPath(Path.IsPathRooted(entry) ? entry : Path.Combine(dir, entry));
                        if (Directory.Exists(full) && !result.Contains(full, StringComparer.OrdinalIgnoreCase)) result.Add(full);
                    }
                    break;
                }
            }
            catch { }
            return result;
        }

        /// <summary>The preset file a game's ReShade.ini points at (default: ReShadePreset.ini next to it).</summary>
        private static string ResolvePresetTarget(string gameDir)
        {
            var fallback = Path.Combine(gameDir, "ReShadePreset.ini");
            try
            {
                var ini = Path.Combine(gameDir, "ReShade.ini");
                if (!File.Exists(ini)) return fallback;
                foreach (var line in File.ReadLines(ini))
                {
                    var t = line.Trim();
                    if (!t.StartsWith("PresetPath=", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = t.Substring("PresetPath=".Length).Trim();
                    if (value.Length == 0) return fallback;
                    var full = Path.IsPathRooted(value) ? value : Path.Combine(gameDir, value);
                    return Path.GetFullPath(full);
                }
            }
            catch { }
            return fallback;
        }
    }
}
