using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ReShadeInjector.ReShade
{
    /// <summary>
    /// Everything about getting ReShade onto the disk: finding the newest version, downloading the official
    /// installer from reshade.me, pulling ReShade32.dll / ReShade64.dll out of it, and the standard shader pack.
    /// The same code serves the "Download &amp; install" button, "Install from archive" and the automatic update.
    /// </summary>
    public static class ReshadeInstaller
    {
        public const string VersionMarkerFile = ".reshade_version";
        public const string ShaderPackUrl = "https://github.com/crosire/reshade-shaders/archive/refs/heads/slim.zip";

        private const string HomePage = "https://reshade.me/";
        private const string TagsApi = "https://api.github.com/repos/crosire/reshade/tags?per_page=30";

        public class ReleaseInfo
        {
            public string Version { get; set; }
            public bool Addon { get; set; }
            public string Url { get; set; }
        }

        // ---- Finding the newest version ---------------------------------------------------------

        /// <summary>
        /// Newest ReShade release. reshade.me is asked first (its download links are the source of truth),
        /// GitHub's tag list is the fallback. Addon = the build with full add-on support.
        /// </summary>
        public static ReleaseInfo GetLatest(bool addon)
        {
            string version = null;
            try { version = HighestVersion(Regex.Matches(HttpGetString(HomePage), @"ReShade_Setup_(\d+\.\d+\.\d+)(?:_Addon)?\.exe", RegexOptions.IgnoreCase)); }
            catch { }

            if (version == null)
            {
                try { version = HighestVersion(Regex.Matches(HttpGetString(TagsApi), @"""name""\s*:\s*""v?(\d+\.\d+\.\d+)""")); }
                catch { }
            }

            if (version == null)
                throw new InvalidOperationException("Could not find the latest ReShade version: reshade.me and GitHub could not be reached.");

            return new ReleaseInfo
            {
                Version = version,
                Addon = addon,
                Url = "https://reshade.me/downloads/ReShade_Setup_" + version + (addon ? "_Addon" : string.Empty) + ".exe"
            };
        }

        private static string HighestVersion(MatchCollection matches)
        {
            Version best = null;
            string bestText = null;
            foreach (Match m in matches)
            {
                var text = m.Groups[1].Value;
                Version v;
                if (!Version.TryParse(text, out v)) continue;
                if (best == null || v > best) { best = v; bestText = text; }
            }
            return bestText;
        }

        public static bool IsNewer(string latest, string installed)
        {
            Version l, i;
            if (!Version.TryParse(latest, out l)) return false;
            if (!Version.TryParse(installed, out i)) return true; // nothing usable installed
            return l > i;
        }

        // ---- Installed version -----------------------------------------------------------------

        /// <summary>"6.6.2" for the build in the folder, from our marker or else the DLL's version resource.</summary>
        public static string GetInstalledVersion(string folder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;

                var marker = Path.Combine(folder, VersionMarkerFile);
                if (File.Exists(marker))
                {
                    var m = Regex.Match(File.ReadAllText(marker), @"\d+\.\d+\.\d+");
                    if (m.Success) return m.Value;
                }

                foreach (var name in new[] { ReshadeLocalSource.Dll64, ReshadeLocalSource.Dll32 })
                {
                    var path = Path.Combine(folder, name);
                    if (!File.Exists(path)) continue;
                    var info = FileVersionInfo.GetVersionInfo(path);
                    var m = Regex.Match(info.FileVersion ?? info.ProductVersion ?? string.Empty, @"\d+\.\d+\.\d+");
                    if (m.Success) return m.Value;
                }
            }
            catch { }
            return null;
        }

        public static void WriteVersionMarker(string folder, string version, bool addon)
        {
            try { File.WriteAllText(Path.Combine(folder, VersionMarkerFile), version + (addon ? " (add-on build)" : string.Empty)); }
            catch { }
        }

        /// <summary>True when the folder holds the add-on build (the marker ReShade Manager wrote says so, or the folder is called "...addon...").</summary>
        public static bool IsAddonBuild(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            try
            {
                var marker = Path.Combine(folder, VersionMarkerFile);
                if (File.Exists(marker) && File.ReadAllText(marker).IndexOf("add-on build", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                var leaf = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? string.Empty;
                return leaf.IndexOf("addon", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        // ---- Downloading -----------------------------------------------------------------------

        /// <summary>Downloads a file, reporting (received, total) bytes. Blocks; run it on a worker thread.</summary>
        public static void Download(string url, string destination, Action<long, long> progress)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var client = new WebClient())
            {
                client.Headers[HttpRequestHeader.UserAgent] = "ReShadeManager";
                client.Headers[HttpRequestHeader.Referer] = HomePage; // reshade.me refuses downloads without it
                if (progress != null)
                    client.DownloadProgressChanged += (s, e) => progress(e.BytesReceived, e.TotalBytesToReceive);
                client.DownloadFileTaskAsync(new Uri(url), destination).GetAwaiter().GetResult();
            }
        }

        private static string HttpGetString(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var client = new WebClient())
            {
                client.Headers[HttpRequestHeader.UserAgent] = "ReShadeManager";
                client.Headers[HttpRequestHeader.Referer] = HomePage;
                return client.DownloadString(url);
            }
        }

        /// <summary>Resolves a GitHub repository's current default-branch source archive.</summary>
        public static string GetGitHubRepositoryArchiveUrl(string repositoryUrl)
        {
            string owner;
            string repo;
            ParseGitHubRepository(repositoryUrl, out owner, out repo);

            var apiUrl = "https://api.github.com/repos/" + owner + "/" + repo;
            var metadata = HttpGetString(apiUrl);
            var branchMatch = Regex.Match(metadata, "\"default_branch\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
            if (!branchMatch.Success)
                throw new InvalidOperationException("GitHub did not provide the repository's default branch.");

            var branchParts = branchMatch.Groups[1].Value.Split('/');
            var escapedBranch = string.Join("/", branchParts.Select(Uri.EscapeDataString));
            return "https://codeload.github.com/" + owner + "/" + repo + "/zip/refs/heads/" + escapedBranch;
        }

        /// <summary>Commit SHA at the head of the repository's default branch (what a shader pack download contains).</summary>
        public static string GetGitHubHeadSha(string repositoryUrl)
        {
            string owner;
            string repo;
            ParseGitHubRepository(repositoryUrl, out owner, out repo);
            var commit = JObject.Parse(HttpGetString("https://api.github.com/repos/" + owner + "/" + repo + "/commits/HEAD"));
            var sha = (string)commit["sha"];
            if (string.IsNullOrWhiteSpace(sha))
                throw new InvalidOperationException("GitHub did not return the latest commit of " + repo + ".");
            return sha;
        }

        /// <summary>Tag of the repository's latest non-draft GitHub release.</summary>
        public static string GetLatestGitHubReleaseTag(string repositoryUrl)
        {
            string owner;
            string repo;
            ParseGitHubRepository(repositoryUrl, out owner, out repo);
            var release = JObject.Parse(HttpGetString(
                "https://api.github.com/repos/" + owner + "/" + repo + "/releases/latest"));
            var tag = (string)release["tag_name"];
            if (string.IsNullOrWhiteSpace(tag))
                throw new InvalidOperationException("GitHub did not return the latest release of " + repo + ".");
            return tag;
        }

        /// <summary>Finds a matching asset in the repository's latest non-draft GitHub release.</summary>
        public static string GetLatestGitHubReleaseAssetUrl(string repositoryUrl, string assetNamePattern)
        {
            string tag;
            return GetLatestGitHubReleaseAssetUrl(repositoryUrl, assetNamePattern, out tag);
        }

        /// <summary>Same as above, and also returns the release tag so it can be remembered as the installed version.</summary>
        public static string GetLatestGitHubReleaseAssetUrl(string repositoryUrl, string assetNamePattern, out string releaseTag)
        {
            string owner;
            string repo;
            ParseGitHubRepository(repositoryUrl, out owner, out repo);
            if (string.IsNullOrWhiteSpace(assetNamePattern))
                throw new ArgumentException("An asset-name pattern is required.", nameof(assetNamePattern));

            var release = JObject.Parse(HttpGetString(
                "https://api.github.com/repos/" + owner + "/" + repo + "/releases/latest"));
            releaseTag = (string)release["tag_name"];
            var assets = release["assets"] as JArray;
            if (assets == null)
                throw new InvalidOperationException("GitHub did not return release assets for " + repo + ".");

            var matching = assets.OfType<JObject>()
                .Where(asset => Regex.IsMatch((string)asset["name"] ?? string.Empty, assetNamePattern, RegexOptions.IgnoreCase))
                .OrderByDescending(asset =>
                {
                    var version = Regex.Match((string)asset["name"] ?? string.Empty, @"v(\d+)", RegexOptions.IgnoreCase);
                    int number;
                    return version.Success && int.TryParse(version.Groups[1].Value, out number) ? number : 0;
                })
                .FirstOrDefault();

            var url = (string)matching?["browser_download_url"];
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("No matching install package was found in the latest release of " + repo + ".");
            return url;
        }

        private static void ParseGitHubRepository(string repositoryUrl, out string owner, out string repo)
        {
            owner = null;
            repo = null;
            Uri repositoryUri;
            if (!Uri.TryCreate(repositoryUrl, UriKind.Absolute, out repositoryUri) ||
                !string.Equals(repositoryUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(repositoryUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The repository must be an HTTPS GitHub URL.");

            var parts = repositoryUri.AbsolutePath.Trim('/').Split('/');
            if (parts.Length != 2)
                throw new InvalidOperationException("Expected a GitHub repository URL such as https://github.com/owner/repository.");

            owner = Uri.UnescapeDataString(parts[0]);
            repo = Uri.UnescapeDataString(parts[1]);
            if (!Regex.IsMatch(owner, @"^[A-Za-z0-9_.-]+$") ||
                !Regex.IsMatch(repo, @"^[A-Za-z0-9_.-]+$"))
                throw new InvalidOperationException("The GitHub repository URL contains an invalid owner or repository name.");
        }

        // ---- Extracting ------------------------------------------------------------------------

        /// <summary>
        /// Pulls ReShade32.dll / ReShade64.dll out of the official Setup.exe (via 7-Zip), a .zip, or a .7z
        /// and copies them into <paramref name="targetDir"/>. Returns the names that were installed.
        /// </summary>
        public static List<string> ExtractBuild(string archivePath, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            var temp = Path.Combine(Path.GetTempPath(), "reshade_extract_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                if (string.Equals(Path.GetExtension(archivePath), ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ZipFile.ExtractToDirectory(archivePath, temp);
                }
                else
                {
                    var seven = Find7za();
                    if (seven == null)
                        throw new InvalidOperationException(
                            "Need 7za.exe to unpack ReShade Setup.exe / .7z. It ships in the extension's Tools folder; install 7-Zip or pass a .zip of the DLLs.");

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

                var dlls = Directory.EnumerateFiles(temp, "ReShade*.dll", SearchOption.AllDirectories)
                    .Where(f =>
                    {
                        var n = Path.GetFileName(f);
                        return n.Equals(ReshadeLocalSource.Dll32, StringComparison.OrdinalIgnoreCase) ||
                               n.Equals(ReshadeLocalSource.Dll64, StringComparison.OrdinalIgnoreCase);
                    })
                    .ToList();

                if (dlls.Count == 0)
                    throw new InvalidOperationException("No ReShade32.dll / ReShade64.dll found in the archive.");

                var installed = new List<string>();
                foreach (var dll in dlls)
                {
                    var name = Path.GetFileName(dll);
                    File.Copy(dll, Path.Combine(targetDir, name), overwrite: true);
                    installed.Add(name);
                }
                return installed;
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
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
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7za.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7za.exe"),
            };
            return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
        }

        // ---- Default config + shaders ----------------------------------------------------------

        /// <summary>Puts the bundled, portable ReShade.ini into the folder when it has none yet.</summary>
        public static void EnsureDefaultIni(string folder)
        {
            try
            {
                var destIni = Path.Combine(folder, "ReShade.ini");
                if (File.Exists(destIni)) return;
                var bundled = Path.Combine(
                    Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty,
                    "Resources", "ReShade.ini");
                if (File.Exists(bundled)) File.Copy(bundled, destIni, overwrite: false);
            }
            catch { }
        }

        /// <summary>Folder the standard shader pack is installed to when the user never picked one.</summary>
        public static string DefaultShadersFolder(string reshadeFolder)
        {
            var root = ShadersRootFor(reshadeFolder);
            return root == null ? null : Path.Combine(root, "reshade-shaders", "Shaders");
        }

        public static string DefaultTexturesFolder(string reshadeFolder)
        {
            var root = ShadersRootFor(reshadeFolder);
            return root == null ? null : Path.Combine(root, "reshade-shaders", "Textures");
        }

        /// <summary>
        /// In the dedicated layout ({data}/ReShade/ReShade) the shader pack is shared by both builds, so it
        /// stays in the parent ({data}/ReShade/reshade-shaders). For any other folder it sits inside that folder.
        /// </summary>
        private static string ShadersRootFor(string reshadeFolder)
        {
            if (string.IsNullOrWhiteSpace(reshadeFolder)) return null;
            return IsDedicatedStandardFolder(reshadeFolder) ? ParentOf(reshadeFolder) : reshadeFolder;
        }

        /// <summary>True for the default standard-build folder: a "ReShade" folder directly inside another "ReShade" folder.</summary>
        public static bool IsDedicatedStandardFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return false;
            var parent = ParentOf(folder);
            return parent != null &&
                   string.Equals(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "ReShade", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Path.GetFileName(parent), "ReShade", StringComparison.OrdinalIgnoreCase);
        }

        public static string ParentOf(string folder)
        {
            return Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        /// <summary>
        /// Unpacks a shader pack .zip (the standard "reshade-shaders" or any other): .fx files go to
        /// <paramref name="shadersTarget"/>, a Textures folder to <paramref name="texturesTarget"/>.
        /// </summary>
        public static void InstallShaderPack(string zipPath, string shadersTarget, string texturesTarget)
        {
            var temp = Path.Combine(Path.GetTempPath(), "reshade_shaders_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                ZipFile.ExtractToDirectory(zipPath, temp);

                string shaderSrc;
                var fx = Directory.EnumerateFiles(temp, "*.fx", SearchOption.AllDirectories).FirstOrDefault();
                if (fx != null)
                {
                    var shadersDir = Directory.EnumerateDirectories(temp, "Shaders", SearchOption.AllDirectories).FirstOrDefault();
                    shaderSrc = shadersDir ?? Path.GetDirectoryName(fx);
                }
                else
                {
                    shaderSrc = temp;
                }

                Directory.CreateDirectory(shadersTarget);
                CopyDirMerge(shaderSrc, shadersTarget);

                var texturesDir = Directory.EnumerateDirectories(temp, "Textures", SearchOption.AllDirectories).FirstOrDefault();
                if (texturesDir != null && !string.IsNullOrWhiteSpace(texturesTarget))
                {
                    Directory.CreateDirectory(texturesTarget);
                    CopyDirMerge(texturesDir, texturesTarget);
                }
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }

        /// <summary>
        /// Installs one GitHub shader repository into its own managed subfolders. Extraction is
        /// path-checked so archive entries cannot write outside the temporary directory.
        /// </summary>
        public static int InstallGitHubShaderPack(string zipPath, string shadersTarget, string texturesTarget)
        {
            var temp = Path.Combine(Path.GetTempPath(), "reshade_github_shaders_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                ExtractZipSafely(zipPath, temp);

                var shaderSource = Directory.GetDirectories(temp, "*", SearchOption.AllDirectories)
                    .Where(path => string.Equals(Path.GetFileName(path), "Shaders", StringComparison.OrdinalIgnoreCase))
                    .Where(path => Directory.EnumerateFiles(path, "*.fx", SearchOption.AllDirectories).Any())
                    .OrderBy(path => path.Length)
                    .FirstOrDefault();

                if (shaderSource == null)
                {
                    var firstEffect = Directory.EnumerateFiles(temp, "*.fx", SearchOption.AllDirectories).FirstOrDefault();
                    if (firstEffect != null)
                        shaderSource = Path.GetDirectoryName(firstEffect);
                }

                if (string.IsNullOrEmpty(shaderSource))
                    throw new InvalidOperationException("The GitHub archive did not contain any ReShade .fx shaders.");

                var effectCount = Directory.EnumerateFiles(shaderSource, "*.fx", SearchOption.AllDirectories).Count();
                ReplacePackageDirectory(shaderSource, shadersTarget);

                var texturesSource = Directory.GetDirectories(temp, "*", SearchOption.AllDirectories)
                    .Where(path => string.Equals(Path.GetFileName(path), "Textures", StringComparison.OrdinalIgnoreCase))
                    .Where(path => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any())
                    .OrderBy(path => path.Length)
                    .FirstOrDefault();

                if (!string.IsNullOrEmpty(texturesTarget) && texturesSource != null)
                    ReplacePackageDirectory(texturesSource, texturesTarget);

                return effectCount;
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }

        /// <summary>Extracts only ReShade add-on binaries from an official GitHub release ZIP.</summary>
        public static int InstallGitHubAddonPackage(string zipPath, string targetFolder)
        {
            var temp = Path.Combine(Path.GetTempPath(), "reshade_github_addon_" + Guid.NewGuid().ToString("N"));
            var staging = Path.Combine(Path.GetTempPath(), "reshade_addon_stage_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            Directory.CreateDirectory(staging);
            try
            {
                ExtractZipSafely(zipPath, temp);
                var addonFiles = Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories)
                    .Where(IsAddonBinary)
                    .ToList();
                if (addonFiles.Count == 0)
                    throw new InvalidOperationException("The GitHub release ZIP did not contain any .addon32, .addon64 or .addon files.");

                var copiedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in addonFiles)
                {
                    var name = Path.GetFileName(file);
                    if (!copiedNames.Add(name))
                        throw new InvalidOperationException("The release contains duplicate add-on filenames: " + name);
                    File.Copy(file, Path.Combine(staging, name), true);
                }

                ReplacePackageDirectory(staging, targetFolder);
                return copiedNames.Count;
            }
            finally
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        }

        public static bool IsAddonBinary(string path)
        {
            var extension = Path.GetExtension(path);
            return string.Equals(extension, ".addon32", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".addon64", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".addon", StringComparison.OrdinalIgnoreCase);
        }

        private static void ReplacePackageDirectory(string source, string target)
        {
            var fullTarget = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrEmpty(parent))
                throw new InvalidOperationException("Could not determine the shader package destination.");
            Directory.CreateDirectory(parent);

            var suffix = ".reshade-" + Guid.NewGuid().ToString("N");
            var stage = fullTarget + suffix + "-new";
            var backup = fullTarget + suffix + "-old";
            try
            {
                CopyDirMerge(source, stage);
                if (Directory.Exists(fullTarget))
                    Directory.Move(fullTarget, backup);
                try
                {
                    Directory.Move(stage, fullTarget);
                }
                catch
                {
                    if (Directory.Exists(backup) && !Directory.Exists(fullTarget))
                        Directory.Move(backup, fullTarget);
                    throw;
                }

                try { if (Directory.Exists(backup)) Directory.Delete(backup, true); } catch { }
            }
            finally
            {
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            }
        }

        internal static void ExtractZipSafely(string zipPath, string destination)
        {
            var destinationRoot = Path.GetFullPath(destination)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var destinationPrefix = destinationRoot + Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar)
                        .Replace('\\', Path.DirectorySeparatorChar);
                    if (Path.IsPathRooted(relative))
                        throw new InvalidOperationException("The shader archive contains an invalid rooted path.");

                    var target = Path.GetFullPath(Path.Combine(destinationRoot, relative));
                    if (!target.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(target, destinationRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The shader archive contains a path outside its extraction folder.");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }

                    var parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    if (File.Exists(target))
                        File.Delete(target);
                    entry.ExtractToFile(target);
                }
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
    }
}
