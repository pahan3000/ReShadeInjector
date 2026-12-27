using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ReShadeInjector
{
    public enum PackFileKind { Shader, Texture, Addon }

    /// <summary>What importing a file would do: it is new, the same file is already installed, or a different file with that name is.</summary>
    public enum PackFileStatus { New, Identical, Different }

    public class PackFile
    {
        public PackFileKind Kind { get; set; }
        public PackFileStatus Status { get; set; }

        /// <summary>The file inside the (extracted) archive or folder.</summary>
        public string Source { get; set; }

        /// <summary>Where it would be written (for a different file: the file that would be replaced).</summary>
        public string Destination { get; set; }

        /// <summary>Short name for messages, e.g. "crt-royale\lib\blur.fxh".</summary>
        public string Display { get; set; }
    }

    public class PackImportPlan
    {
        public string PackName { get; set; }
        public List<PackFile> Files { get; } = new List<PackFile>();

        /// <summary>Preset .ini files found (they are not copied here: the caller puts them in the preset library).</summary>
        public List<string> PresetFiles { get; } = new List<string>();

        /// <summary>Shaders/textures/add-ons that could not be placed because their destination folder is unknown.</summary>
        public int NoFolderCount { get; set; }

        /// <summary>Everything else in the archive (documents, programs, ...), never copied.</summary>
        public int IgnoredCount { get; set; }

        public IEnumerable<PackFile> Of(PackFileKind kind, PackFileStatus status) =>
            Files.Where(f => f.Kind == kind && f.Status == status);
    }

    public class PackImportResult
    {
        public int Added { get; set; }
        public int AddedShaders { get; set; }
        public int AddedTextures { get; set; }
        public int AddedAddons { get; set; }
        public int Overwritten { get; set; }
        public int Left { get; set; }
        public int Identical { get; set; }
        public List<string> Failed { get; } = new List<string>();

        /// <summary>Every file that was written or replaced.</summary>
        public List<string> WrittenPaths { get; } = new List<string>();
    }

    /// <summary>
    /// Works out what an extracted shader pack / archive / folder would change, without changing anything, and then
    /// carries it out. Identical files are never copied again; files that exist with different contents are only
    /// replaced when the caller says so.
    /// </summary>
    public static class PackImporter
    {
        private static readonly string[] ShaderExtensions = { ".fx", ".fxh", ".hlsl", ".hlsli", ".h", ".inc" };
        private static readonly string[] TextureExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".tga", ".dds" };
        private static readonly string[] AddonExtensions = { ".addon", ".addon32", ".addon64" };
        private static readonly string[] IgnoredPresetNames = { "reshade.ini", "reshadeapps.ini", "reshadegui.ini" };

        /// <summary>
        /// Looks through an extracted archive or a plain folder. Roots may be null (that kind is then counted as "no folder").
        /// <paramref name="texturesRoot"/> is only asked for when a texture is found.
        /// </summary>
        public static PackImportPlan Analyze(string folder, string packName, string shadersRoot, Func<string> texturesRoot, string addonsRoot)
        {
            var plan = new PackImportPlan { PackName = SafeName(packName) };
            var all = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();

            var anyShadersFolder = all.Any(f => Segments(folder, f).Any(s => s.Equals("Shaders", StringComparison.OrdinalIgnoreCase)));
            // Without a Shaders folder, effects sit loose: paths are then taken relative to the folder of the shallowest .fx.
            string looseBase = null;
            if (!anyShadersFolder)
            {
                var firstFx = all.Where(f => f.EndsWith(".fx", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f.Count(c => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar))
                    .FirstOrDefault();
                if (firstFx != null) looseBase = Path.GetDirectoryName(firstFx);
            }

            Dictionary<string, List<string>> shaderIndex = null, textureIndex = null, addonIndex = null;
            string texRoot = null;
            var texRootAsked = false;

            foreach (var file in all)
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                var segments = Segments(folder, file);

                if (ext == ".ini")
                {
                    if (!IgnoredPresetNames.Contains(Path.GetFileName(file).ToLowerInvariant()) && IsPreset(file)) plan.PresetFiles.Add(file);
                    else plan.IgnoredCount++;
                    continue;
                }

                if (AddonExtensions.Contains(ext))
                {
                    if (string.IsNullOrWhiteSpace(addonsRoot)) { plan.NoFolderCount++; continue; }
                    if (addonIndex == null) addonIndex = Index(addonsRoot);
                    var name = Path.GetFileName(file);
                    Classify(plan, PackFileKind.Addon, file, name, addonsRoot, name, Path.Combine(addonsRoot, plan.PackName, name), addonIndex);
                    continue;
                }

                if (ShaderExtensions.Contains(ext) && (anyShadersFolder ? Anchor(segments, "Shaders") >= 0 : looseBase != null))
                {
                    if (string.IsNullOrWhiteSpace(shadersRoot)) { plan.NoFolderCount++; continue; }
                    string rel;
                    if (anyShadersFolder) rel = string.Join(Path.DirectorySeparatorChar.ToString(), segments.Skip(Anchor(segments, "Shaders") + 1));
                    else rel = file.Substring(looseBase.Length).TrimStart('\\', '/');
                    if (rel.Length == 0) { plan.IgnoredCount++; continue; }
                    if (shaderIndex == null) shaderIndex = Index(shadersRoot);
                    Classify(plan, PackFileKind.Shader, file, rel, shadersRoot, Path.GetFileName(file), Path.Combine(shadersRoot, rel), shaderIndex);
                    continue;
                }

                if (TextureExtensions.Contains(ext) && Anchor(segments, "Textures") >= 0)
                {
                    if (!texRootAsked) { texRootAsked = true; texRoot = texturesRoot?.Invoke(); }
                    if (string.IsNullOrWhiteSpace(texRoot)) { plan.NoFolderCount++; continue; }
                    var rel = string.Join(Path.DirectorySeparatorChar.ToString(), segments.Skip(Anchor(segments, "Textures") + 1));
                    if (rel.Length == 0) { plan.IgnoredCount++; continue; }
                    if (textureIndex == null) textureIndex = Index(texRoot);
                    Classify(plan, PackFileKind.Texture, file, rel, texRoot, Path.GetFileName(file), Path.Combine(texRoot, rel), textureIndex);
                    continue;
                }

                plan.IgnoredCount++;
            }
            return plan;
        }

        /// <summary>Applies a plan. Add-ons are only written when <paramref name="includeAddons"/> is set.</summary>
        public static PackImportResult Commit(PackImportPlan plan, bool includeAddons, bool overwriteDifferent)
        {
            var result = new PackImportResult();
            foreach (var file in plan.Files)
            {
                if (file.Kind == PackFileKind.Addon && !includeAddons) continue;

                if (file.Status == PackFileStatus.Identical) { result.Identical++; continue; }
                if (file.Status == PackFileStatus.Different && !overwriteDifferent) { result.Left++; continue; }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file.Destination));
                    File.Copy(file.Source, file.Destination, true);
                    result.WrittenPaths.Add(file.Destination);
                    if (file.Status == PackFileStatus.Different) { result.Overwritten++; continue; }

                    result.Added++;
                    if (file.Kind == PackFileKind.Shader) result.AddedShaders++;
                    else if (file.Kind == PackFileKind.Texture) result.AddedTextures++;
                    else result.AddedAddons++;
                }
                catch (Exception ex)
                {
                    result.Failed.Add(file.Display + " (" + ex.Message + ")");
                }
            }
            return result;
        }

        // ---- helpers ------------------------------------------------------------------------------

        private static void Classify(PackImportPlan plan, PackFileKind kind, string source, string display, string root,
            string fileName, string newDestination, Dictionary<string, List<string>> index)
        {
            var entry = new PackFile { Kind = kind, Source = source, Display = display, Destination = newDestination, Status = PackFileStatus.New };

            // The same file name anywhere in the folder counts: a second copy of an effect would load twice.
            List<string> existing;
            if (index.TryGetValue(fileName, out existing) && existing.Count > 0)
            {
                if (existing.Any(path => SameContent(path, source)))
                    entry.Status = PackFileStatus.Identical;
                else
                {
                    entry.Status = PackFileStatus.Different;
                    // Replace the copy at the same relative place if there is one, otherwise the first one found.
                    entry.Destination = existing.FirstOrDefault(p => string.Equals(p, newDestination, StringComparison.OrdinalIgnoreCase)) ?? existing[0];
                }
            }
            plan.Files.Add(entry);
        }

        private static Dictionary<string, List<string>> Index(string root)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!Directory.Exists(root)) return map;
                foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileName(path);
                    List<string> list;
                    if (!map.TryGetValue(name, out list)) { list = new List<string>(); map[name] = list; }
                    list.Add(path);
                }
            }
            catch { }
            return map;
        }

        private static bool SameContent(string a, string b)
        {
            try
            {
                var fa = new FileInfo(a);
                var fb = new FileInfo(b);
                if (fa.Length != fb.Length) return false;
                using (var sha = SHA1.Create())
                using (var sa = File.OpenRead(a))
                using (var sb = File.OpenRead(b))
                    return sha.ComputeHash(sa).SequenceEqual(sha.ComputeHash(sb));
            }
            catch { return false; }
        }

        private static string[] Segments(string root, string file)
        {
            var rel = file.Substring(root.Length).TrimStart('\\', '/');
            return rel.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>Index of the first folder segment with this name (the file name itself does not count), or -1.</summary>
        private static int Anchor(string[] segments, string name)
        {
            for (var i = 0; i < segments.Length - 1; i++)
                if (segments[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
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

        public static string SafeName(string name)
        {
            var chars = (name ?? "pack").Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == ' ' ? c : '_').ToArray();
            var text = new string(chars).Trim();
            return text.Length == 0 ? "pack" : (text.Length > 60 ? text.Substring(0, 60) : text);
        }
    }
}
