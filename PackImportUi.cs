using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Playnite.SDK;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    /// <summary>What an import did: a message for the user, and the preset files that were added to the preset library.</summary>
    public class PackImportOutcome
    {
        public string Summary { get; set; }
        public List<string> LibraryPresets { get; } = new List<string>();
    }

    /// <summary>
    /// Imports an archive (.zip, .7z) or a folder that holds shaders, textures, add-ons and/or presets. Nothing that is
    /// already installed is copied again; files that exist with different contents are only replaced when the user agrees,
    /// and add-ons (programs that run inside games) are only added after the user confirms. Runs on the UI thread.
    /// </summary>
    internal static class PackImportUi
    {
        public static async Task<PackImportOutcome> RunAsync(
            ReShadeInjectorPlugin plugin, string source, string shadersRoot, Func<string> texturesRoot, string addonsRoot, bool takePresets)
        {
            var api = plugin.PlayniteApi;
            var outcome = new PackImportOutcome();
            string temp = null;
            try
            {
                string folder;
                string packName;
                if (Directory.Exists(source))
                {
                    folder = source;
                    packName = Path.GetFileName(source.TrimEnd('\\', '/'));
                }
                else
                {
                    packName = Path.GetFileNameWithoutExtension(source);
                    temp = Path.Combine(Path.GetTempPath(), "rsm_pack_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(temp);
                    await Task.Run(() => Extract(source, temp)).ConfigureAwait(true);
                    folder = temp;
                }

                var plan = await Task.Run(() => PackImporter.Analyze(folder, packName, shadersRoot, texturesRoot, addonsRoot)).ConfigureAwait(true);

                var hasPresets = takePresets && plan.PresetFiles.Count > 0;
                if (plan.Files.Count == 0 && !hasPresets)
                {
                    outcome.Summary = plan.NoFolderCount > 0
                        ? "Nothing was imported: the folder for these files is not set up yet."
                        : "Nothing to import: no shaders, textures, add-ons or presets were found in " + Path.GetFileName(source.TrimEnd('\\', '/')) + ".";
                    return outcome;
                }

                // Add-ons are programs that run inside games: ask first.
                var includeAddons = false;
                var addons = plan.Files.Where(f => f.Kind == PackFileKind.Addon && f.Status != PackFileStatus.Identical).ToList();
                if (addons.Count > 0)
                {
                    var text = "This archive contains " + addons.Count + " add-on file" + (addons.Count == 1 ? "" : "s") + ":\n" +
                               Bullets(addons.Select(a => a.Display)) +
                               "\nAdd-ons are programs that run inside your games. Only add them if you trust where this came from.\n\nAdd them?";
                    includeAddons = api.Dialogs.ShowMessage(text, "ReShade Manager — add-ons", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
                }

                // Same name, different contents: overwrite or leave.
                var overwrite = false;
                var different = plan.Files.Where(f => f.Status == PackFileStatus.Different && (f.Kind != PackFileKind.Addon || includeAddons)).ToList();
                if (different.Count > 0)
                {
                    var text = different.Count + " file" + (different.Count == 1 ? " is" : "s are") + " already installed with different contents:\n" +
                               Bullets(different.Select(d => d.Display)) +
                               "\nYes = overwrite them with the versions from the archive.\nNo = leave the files you have.";
                    overwrite = api.Dialogs.ShowMessage(text, "ReShade Manager — files already exist", MessageBoxButton.YesNo) == MessageBoxResult.Yes;
                }

                var result = await Task.Run(() =>
                {
                    var r = PackImporter.Commit(plan, includeAddons, overwrite);
                    if (hasPresets) outcome.LibraryPresets.AddRange(plugin.Presets.AddFilesToLibrary(plan.PresetFiles, packName));
                    return r;
                }).ConfigureAwait(true);

                // Files placed in a folder that ReShade Manager keeps up to date make it the user's: stop managing it.
                plugin.ReleaseManagedPackagesUnder(result.WrittenPaths);

                // Add-ons are only listed when the add-ons folder setting points at them.
                if (result.AddedAddons > 0 && string.IsNullOrWhiteSpace(plugin.Settings.Settings.AddonsFolderPath))
                {
                    plugin.Settings.Settings.AddonsFolderPath = addonsRoot;
                    plugin.SavePluginSettings(plugin.Settings.Settings);
                }

                outcome.Summary = Summarize(plan, result, includeAddons, outcome.LibraryPresets.Count);
                return outcome;
            }
            catch (Exception ex)
            {
                outcome.Summary = "The import failed: " + ex.Message;
                return outcome;
            }
            finally
            {
                if (temp != null) { try { Directory.Delete(temp, true); } catch { } }
            }
        }

        private static string Bullets(IEnumerable<string> items)
        {
            var list = items.ToList();
            var sb = new StringBuilder();
            foreach (var item in list.Take(8)) sb.Append("  • ").Append(item).Append('\n');
            if (list.Count > 8) sb.Append("  … and ").Append(list.Count - 8).Append(" more\n");
            return sb.ToString();
        }

        private static string Summarize(PackImportPlan plan, PackImportResult r, bool addonsAllowed, int presets)
        {
            var parts = new List<string>();
            var added = new List<string>();
            if (r.AddedShaders > 0) added.Add(r.AddedShaders + " shader file" + (r.AddedShaders == 1 ? "" : "s"));
            if (r.AddedTextures > 0) added.Add(r.AddedTextures + " texture" + (r.AddedTextures == 1 ? "" : "s"));
            if (r.AddedAddons > 0) added.Add(r.AddedAddons + " add-on" + (r.AddedAddons == 1 ? "" : "s"));
            if (presets > 0) added.Add(presets + " preset" + (presets == 1 ? "" : "s"));
            parts.Add(added.Count > 0 ? "Added " + string.Join(", ", added) + "." : "Nothing new was added.");

            if (r.Identical > 0) parts.Add(r.Identical + " file" + (r.Identical == 1 ? " was" : "s were") + " already installed and skipped.");
            if (r.Overwritten > 0) parts.Add(r.Overwritten + " existing file" + (r.Overwritten == 1 ? "" : "s") + " overwritten.");
            if (r.Left > 0) parts.Add(r.Left + " existing file" + (r.Left == 1 ? "" : "s") + " left as they were.");
            if (!addonsAllowed && plan.Files.Any(f => f.Kind == PackFileKind.Addon && f.Status != PackFileStatus.Identical)) parts.Add("Add-ons were not added.");
            if (plan.NoFolderCount > 0) parts.Add(plan.NoFolderCount + " file" + (plan.NoFolderCount == 1 ? "" : "s") + " skipped because the folder for them is not set up.");
            if (r.Failed.Count > 0) parts.Add("Could not copy: " + string.Join("; ", r.Failed.Take(3)) + (r.Failed.Count > 3 ? " …" : "") + ".");
            return string.Join("\n", parts);
        }

        // ---- Extraction --------------------------------------------------------------------------------

        private static void Extract(string archive, string destination)
        {
            if (string.Equals(Path.GetExtension(archive), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                ReshadeInstaller.ExtractZipSafely(archive, destination);
                return;
            }

            var seven = Find7za();
            if (seven == null)
                throw new InvalidOperationException("Need 7za.exe to unpack this kind of archive. It ships in the extension's Tools folder.");

            var psi = new ProcessStartInfo
            {
                FileName = seven,
                Arguments = "x \"" + archive + "\" -o\"" + destination + "\" -y",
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
                if (p.ExitCode != 0) throw new InvalidOperationException("7za could not unpack the archive (exit " + p.ExitCode + ").");
            }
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
            };
            return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
        }
    }
}
