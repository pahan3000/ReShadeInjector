using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReShadeInjector.ReShade
{
    /// <summary>One detection result: the API and a short, human-readable reason for it.</summary>
    public sealed class ApiHint
    {
        public ReshadeApiVersion Api { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Extra graphics-API evidence on top of the import-table scoring in <see cref="ReshadeInjectionService"/>.
    /// It exists for games the import table cannot classify: ports that load Vulkan at runtime (volk, SDL, shadPS4 style),
    /// engines whose renderer lives in a DLL next to a thin exe, and games told which API to use on the command line.
    ///
    /// Self-contained on purpose (it only needs PeImportReader, ReshadeApiVersion and the namespace's enums), so the same
    /// file can be dropped into another extension. Every method is safe to call on the UI thread's behalf from a worker:
    /// results are cached per file (path, size, timestamp), and the string scan only reads data sections, never code or resources.
    /// </summary>
    public static class GraphicsApiDetector
    {
        // ---- 1. Launch arguments ---------------------------------------------------------------

        private static readonly HashSet<string> ApiKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "renderer", "gfx", "graphicsapi", "graphics-api", "api", "rhi", "video", "gpuapi", "backend",
            "driver", "graphics", "renderapi", "renderingapi", "rendering-driver"
        };

        private static ReshadeApiVersion ApiFromWord(string word)
        {
            switch ((word ?? string.Empty).Trim().Trim('"').ToLowerInvariant())
            {
                case "vulkan":
                case "vk": return ReshadeApiVersion.Vulkan;
                case "dx12":
                case "d3d12":
                case "directx12": return ReshadeApiVersion.D3D12;
                case "dx11":
                case "d3d11":
                case "directx11": return ReshadeApiVersion.D3D11;
                case "dx10":
                case "d3d10":
                case "directx10": return ReshadeApiVersion.D3D10;
                case "dx9":
                case "d3d9":
                case "directx9": return ReshadeApiVersion.D3D9;
                case "opengl":
                case "gl":
                case "glcore":
                case "opengles": return ReshadeApiVersion.OpenGL;
                default: return ReshadeApiVersion.Unknown;
            }
        }

        /// <summary>
        /// Reads the API from launch arguments such as -vulkan, -dx12, -force-d3d11, -force-glcore, --renderer=vulkan.
        /// Null when the arguments do not name one.
        /// </summary>
        public static ApiHint FromLaunchArguments(string arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments)) return null;

            foreach (Match m in Regex.Matches(arguments, "\"[^\"]*\"|\\S+"))
            {
                var token = m.Value.Trim().Trim('"').Trim();
                if (token.Length < 2) continue;

                var body = token.TrimStart('-', '/');
                if (body.Length == token.Length) continue; // not an option
                if (body.StartsWith("force-", StringComparison.OrdinalIgnoreCase) ||
                    body.StartsWith("force_", StringComparison.OrdinalIgnoreCase))
                    body = body.Substring(6);

                ReshadeApiVersion api;
                var sep = body.IndexOfAny(new[] { '=', ':' });
                if (sep > 0)
                {
                    if (!ApiKeys.Contains(body.Substring(0, sep))) continue;
                    api = ApiFromWord(body.Substring(sep + 1));
                }
                else
                {
                    api = ApiFromWord(body);
                }

                if (api != ReshadeApiVersion.Unknown)
                    return new ApiHint { Api = api, Reason = "launch argument " + token };
            }
            return null;
        }

        // ---- 2. Vulkan in the exe ----------------------------------------------------------------

        private const long ExeScanBudget = 160L * 1024 * 1024;
        private const long DllScanBudget = 48L * 1024 * 1024;
        private const int MaxNeedleLength = 64;

        // Needle tags: 0 = the loader's file name ("vulkan-1.dll"), 1.. = Vulkan entry points a real renderer uses.
        // Entry points every SDL / loader stub carries (vkGetInstanceProcAddr, vkCreateInstance) are left out on purpose:
        // statically linked SDL would otherwise turn every OpenGL/D3D game into a "Vulkan game".
        private static readonly string[] HeavyFunctions =
        {
            "vkCreateDevice", "vkQueueSubmit", "vkCmdDraw", "vkCreateSwapchainKHR",
            "vkCreateGraphicsPipelines", "VK_KHR_swapchain"
        };

        private static readonly byte[][] NeedleBytes;
        private static readonly int[] NeedleTag;
        private static readonly List<int>[] NeedlesByFirstByte = new List<int>[256];
        private static readonly int TagCount = HeavyFunctions.Length + 1;

        private sealed class VkScan
        {
            public bool LoaderString;
            public int HeavyHits;
            public bool Strong => HeavyHits >= 3 || (LoaderString && HeavyHits >= 2);
        }

        private static readonly Dictionary<string, VkScan> ScanCache = new Dictionary<string, VkScan>();
        private static readonly object CacheLock = new object();

        static GraphicsApiDetector()
        {
            var bytes = new List<byte[]>();
            var tags = new List<int>();

            bytes.Add(Encoding.ASCII.GetBytes("vulkan-1.dll")); tags.Add(0);
            bytes.Add(Encoding.Unicode.GetBytes("vulkan-1.dll")); tags.Add(0);
            for (int i = 0; i < HeavyFunctions.Length; i++)
            {
                bytes.Add(Encoding.ASCII.GetBytes(HeavyFunctions[i]));
                tags.Add(i + 1);
            }

            NeedleBytes = bytes.ToArray();
            NeedleTag = tags.ToArray();
            for (int i = 0; i < NeedleBytes.Length; i++)
            {
                var first = NeedleBytes[i][0];
                if (NeedlesByFirstByte[first] == null) NeedlesByFirstByte[first] = new List<int>();
                NeedlesByFirstByte[first].Add(i);
            }
        }

        private sealed class ImportInfo
        {
            public bool Vulkan;
            public bool OpenGL;
            public bool D3D9, D3D10, D3D11, D3D12;
            public bool AnyD3D => D3D9 || D3D10 || D3D11 || D3D12;
        }

        private static ImportInfo ReadImports(string path)
        {
            var info = new ImportInfo();
            try
            {
                var imports = PeImportReader.ReadImportedDllNames(path);
                var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (imports.Regular != null)
                    foreach (var n in imports.Regular) if (!string.IsNullOrEmpty(n)) all.Add(n);
                if (imports.Delay != null)
                    foreach (var n in imports.Delay) if (!string.IsNullOrEmpty(n)) all.Add(n);

                info.Vulkan = all.Contains("vulkan-1.dll") || all.Contains("vulkan.dll");
                info.OpenGL = all.Contains("opengl32.dll");
                info.D3D12 = all.Contains("d3d12.dll") || all.Contains("d3d12core.dll");
                info.D3D11 = all.Contains("d3d11.dll");
                info.D3D10 = all.Contains("d3d10.dll") || all.Contains("d3d10_1.dll") || all.Contains("d3d10core.dll");
                info.D3D9 = all.Contains("d3d9.dll") || all.Contains("d3d9ex.dll");
            }
            catch { /* packed or protected exe: no import information, the other signals still apply */ }
            return info;
        }

        private static bool LooksLikeBrowserEngine(string dir)
        {
            // Chromium / CEF / Electron apps carry Vulkan strings (ANGLE, Dawn) without being Vulkan games.
            try
            {
                if (string.IsNullOrEmpty(dir)) return false;
                return File.Exists(Path.Combine(dir, "libcef.dll")) ||
                       File.Exists(Path.Combine(dir, "v8_context_snapshot.bin")) ||
                       File.Exists(Path.Combine(dir, "chrome_100_percent.pak"));
            }
            catch { return false; }
        }

        /// <summary>
        /// Vulkan for games that the import table calls "unknown" or "DirectX 12":
        ///  - the exe imports vulkan-1.dll and no Direct3D, or
        ///  - the exe has no Direct3D import and carries the entry points of a real Vulkan renderer (loaded at runtime).
        /// A game that really links Direct3D (or ships the D3D12 runtime) is left to the normal scoring.
        /// Strings such as "d3d12.dll" are deliberately not counted against Vulkan: SDL, Qt and cross-API engines contain them
        /// for backends they never use, which is what made Vulkan ports look like DirectX 12 games.
        /// </summary>
        public static ApiHint DetectVulkan(string exePath, bool hasD3D12Runtime)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;
            if (LooksLikeBrowserEngine(Path.GetDirectoryName(exePath))) return null;

            var imports = ReadImports(exePath);
            if (imports.AnyD3D) return null;
            if (imports.Vulkan)
                return new ApiHint { Api = ReshadeApiVersion.Vulkan, Reason = "the exe imports vulkan-1.dll and no Direct3D" };
            if (hasD3D12Runtime) return null;

            var scan = ScanForVulkan(exePath, ExeScanBudget);
            if (scan.Strong)
                return new ApiHint { Api = ReshadeApiVersion.Vulkan, Reason = "the exe loads Vulkan at run time and has no Direct3D import" };

            // The exe says nothing (no Direct3D import, no clear Vulkan strings) but ships Vulkan / SPIR-V libraries beside it.
            if (!imports.OpenGL)
            {
                var lib = FindVulkanLibrary(Path.GetDirectoryName(exePath));
                if (lib != null)
                    return new ApiHint { Api = ReshadeApiVersion.Vulkan, Reason = "no Direct3D import, and " + lib + " (a Vulkan / SPIR-V library) is next to the exe" };
            }
            return null;
        }

        /// <summary>
        /// File name of a Vulkan-only library in the folder (the loader, a SPIR-V compiler, a software Vulkan driver), or null.
        /// Vendor upscaler DLLs such as amd_fidelityfx_vk.dll are not counted: OptiScaler copies those into every game.
        /// </summary>
        private static string FindVulkanLibrary(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
                foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    var n = Path.GetFileName(file).ToLowerInvariant();
                    if (n == "vulkan-1.dll" || n == "vulkan.dll" || n.StartsWith("glslang", StringComparison.Ordinal) ||
                        n.StartsWith("spirv", StringComparison.Ordinal) || n.StartsWith("shaderc", StringComparison.Ordinal) ||
                        n.StartsWith("libshaderc", StringComparison.Ordinal) || n.StartsWith("vk_swiftshader", StringComparison.Ordinal) ||
                        n.StartsWith("vklayer_", StringComparison.Ordinal) || n.StartsWith("libmoltenvk", StringComparison.Ordinal))
                        return Path.GetFileName(file);
                }
            }
            catch { }
            return null;
        }

        // ---- 3. Engine DLLs and files next to the exe ---------------------------------------------

        private static readonly string[] SkippedDllPrefixes =
        {
            "msvcp", "vcruntime", "api-ms", "ucrtbase", "concrt", "vccorlib", "d3d", "dxgi", "opengl32", "dinput",
            "xinput", "steam", "galaxy", "eossdk", "discord", "oo2core", "bink", "fmod", "wwise", "physx", "nvngx",
            "nvapi", "amd_", "ffx_", "libcurl", "libssl", "libcrypto", "openssl", "zlib", "sdl", "reshade", "dxvk",
            "vkd3d", "optiscaler", "crashpad", "libcef", "cef", "ffmpeg", "avcodec", "avformat", "tbb", "mimalloc",
            "openal", "wrap_oal", "libogg", "libvorbis", "unitycrash", "vulkan"
        };

        private static bool IsSkippedDll(string fileName)
        {
            var n = (fileName ?? string.Empty).ToLowerInvariant();
            return SkippedDllPrefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal));
        }

        private static bool HasVulkanFileName(string name)
        {
            var n = (name ?? string.Empty).ToLowerInvariant();
            return n.Contains("vulkan") || n.Contains("spirv") || n.Contains("shaderc") || n.Contains("glslang") ||
                   n.Contains("moltenvk") || n.Contains("vk_swiftshader") || n.EndsWith(".spv", StringComparison.Ordinal);
        }

        /// <summary>
        /// For an exe that told nothing (a launcher, or an engine that keeps its renderer in a DLL): looks at the biggest
        /// game DLLs next to it and at Vulkan files in the folder. Returns null when there is nothing to go on.
        /// </summary>
        public static ApiHint DetectFromSiblings(string gameDir)
        {
            try
            {
                if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir)) return null;
                if (LooksLikeBrowserEngine(gameDir)) return null;

                var vulkanImport = false;
                var vulkanStrings = false;
                string vulkanDll = null;
                bool d3d9 = false, d3d10 = false, d3d11 = false, d3d12 = false;
                string d3dDll = null;

                var dlls = new DirectoryInfo(gameDir).EnumerateFiles("*.dll", SearchOption.TopDirectoryOnly)
                    .Where(f => f.Length >= 512 * 1024 && !IsSkippedDll(f.Name))
                    .OrderByDescending(f => f.Length)
                    .Take(6)
                    .ToList();

                long budget = ExeScanBudget;
                foreach (var dll in dlls)
                {
                    var imports = ReadImports(dll.FullName);
                    if (imports.Vulkan) { vulkanImport = true; vulkanDll = vulkanDll ?? dll.Name; }
                    if (imports.AnyD3D)
                    {
                        d3d9 |= imports.D3D9; d3d10 |= imports.D3D10; d3d11 |= imports.D3D11; d3d12 |= imports.D3D12;
                        d3dDll = d3dDll ?? dll.Name;
                    }
                    if (!vulkanStrings && budget > 0)
                    {
                        var scanBudget = Math.Min(DllScanBudget, budget);
                        budget -= scanBudget;
                        if (ScanForVulkan(dll.FullName, scanBudget).Strong)
                        {
                            vulkanStrings = true;
                            vulkanDll = vulkanDll ?? dll.Name;
                        }
                    }
                }

                var anyD3D = d3d9 || d3d10 || d3d11 || d3d12;

                if ((vulkanImport || vulkanStrings) && !anyD3D)
                    return new ApiHint { Api = ReshadeApiVersion.Vulkan, Reason = "the game DLL " + vulkanDll + " uses Vulkan and no Direct3D" };

                if (!anyD3D && !vulkanImport && !vulkanStrings && HasVulkanFiles(gameDir))
                    return new ApiHint { Api = ReshadeApiVersion.Vulkan, Reason = "Vulkan / SPIR-V files in the game folder" };

                if (anyD3D && !vulkanImport && !vulkanStrings)
                {
                    var api = d3d12 ? ReshadeApiVersion.D3D12 : d3d11 ? ReshadeApiVersion.D3D11 : d3d9 ? ReshadeApiVersion.D3D9 : ReshadeApiVersion.D3D10;
                    return new ApiHint { Api = api, Reason = "the game DLL " + d3dDll + " imports it" };
                }
            }
            catch { }
            return null;
        }

        private static bool HasVulkanFiles(string gameDir)
        {
            try
            {
                var seen = 0;
                var queue = new Queue<Tuple<string, int>>();
                queue.Enqueue(Tuple.Create(gameDir, 0));
                while (queue.Count > 0 && seen < 400)
                {
                    var item = queue.Dequeue();
                    foreach (var entry in Directory.EnumerateFileSystemEntries(item.Item1))
                    {
                        if (++seen > 400) break;
                        var name = Path.GetFileName(entry);
                        if (HasVulkanFileName(name)) return true;
                        if (item.Item2 < 2 && Directory.Exists(entry)) queue.Enqueue(Tuple.Create(entry, item.Item2 + 1));
                    }
                }
            }
            catch { }
            return false;
        }

        // ---- String scan over the data sections ---------------------------------------------------

        private static VkScan ScanForVulkan(string path, long budget)
        {
            FileInfo fi;
            try
            {
                fi = new FileInfo(path);
                if (!fi.Exists) return new VkScan();
            }
            catch { return new VkScan(); }

            var key = path.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks + "|" + budget;
            lock (CacheLock)
            {
                VkScan cached;
                if (ScanCache.TryGetValue(key, out cached)) return cached;
            }

            var result = new VkScan();
            try
            {
                var found = new bool[TagCount];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    foreach (var range in GetScanRanges(fs, fi.Length, budget))
                        if (ScanRange(fs, range[0], range[1], found)) break;
                }

                result.LoaderString = found[0];
                for (int i = 1; i < found.Length; i++)
                    if (found[i]) result.HeavyHits++;
            }
            catch { }

            lock (CacheLock)
            {
                if (ScanCache.Count > 64) ScanCache.Clear();
                ScanCache[key] = result;
            }
            return result;
        }

        /// <summary>Raw-data ranges of the sections that can hold strings: everything except code and resources.</summary>
        private static List<long[]> GetScanRanges(FileStream fs, long fileLength, long budget)
        {
            var ranges = new List<long[]>();
            try
            {
                using (var br = new BinaryReader(fs, Encoding.UTF8, true))
                {
                    fs.Seek(0x3C, SeekOrigin.Begin);
                    var pe = br.ReadInt32();
                    if (pe < 0 || pe > fileLength - 24) throw new InvalidDataException();
                    fs.Seek(pe, SeekOrigin.Begin);
                    if (br.ReadUInt32() != 0x00004550) throw new InvalidDataException();

                    br.ReadUInt16(); // machine
                    var sectionCount = br.ReadUInt16();
                    br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt32();
                    var optionalSize = br.ReadUInt16();
                    br.ReadUInt16();

                    var table = pe + 24L + optionalSize;
                    long total = 0;
                    for (int s = 0; s < sectionCount && s < 96; s++)
                    {
                        fs.Seek(table + 40L * s, SeekOrigin.Begin);
                        var nameBytes = br.ReadBytes(8);
                        br.ReadUInt32(); // virtual size
                        br.ReadUInt32(); // virtual address
                        var rawSize = br.ReadUInt32();
                        var rawPtr = br.ReadUInt32();
                        br.ReadUInt32(); br.ReadUInt32(); br.ReadUInt16(); br.ReadUInt16();
                        var characteristics = br.ReadUInt32();

                        var name = Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
                        if (rawSize == 0 || rawPtr == 0 || rawPtr >= fileLength) continue;
                        if ((characteristics & 0x20000020u) != 0) continue; // executable / code
                        if (name.Equals(".rsrc", StringComparison.OrdinalIgnoreCase)) continue;

                        var length = Math.Min((long)rawSize, fileLength - rawPtr);
                        if (total + length > budget) length = budget - total;
                        if (length <= 0) break;
                        ranges.Add(new[] { (long)rawPtr, length });
                        total += length;
                    }
                }
            }
            catch
            {
                ranges.Clear();
            }

            if (ranges.Count == 0) // not a readable PE: look at the start of the file
                ranges.Add(new[] { 0L, Math.Min(fileLength, Math.Min(budget, 16L * 1024 * 1024)) });
            return ranges;
        }

        private static bool ScanDone(bool[] found)
        {
            var heavy = 0;
            for (int i = 1; i < found.Length; i++) if (found[i]) heavy++;
            return heavy >= 3 && found[0];
        }

        /// <summary>Scans one range for the needles. True when everything that can be learned has been found.</summary>
        private static bool ScanRange(FileStream fs, long start, long length, bool[] found)
        {
            const int chunk = 4 * 1024 * 1024;
            var buffer = new byte[chunk + MaxNeedleLength];
            var pos = start;
            var end = start + length;

            while (pos < end)
            {
                fs.Seek(pos, SeekOrigin.Begin);
                var want = (int)Math.Min((long)buffer.Length, end - pos);
                var got = 0;
                while (got < want)
                {
                    var n = fs.Read(buffer, got, want - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got <= 0) break;

                for (int i = 0; i < got; i++)
                {
                    var candidates = NeedlesByFirstByte[buffer[i]];
                    if (candidates == null) continue;
                    for (int k = 0; k < candidates.Count; k++)
                    {
                        var needle = NeedleBytes[candidates[k]];
                        if (i + needle.Length > got) continue;
                        int j = 1;
                        for (; j < needle.Length; j++)
                            if (buffer[i + j] != needle[j]) break;
                        if (j == needle.Length) found[NeedleTag[candidates[k]]] = true;
                    }
                }

                if (ScanDone(found)) return true;
                pos += chunk; // the 64 spare bytes of the buffer overlap the next chunk, so no needle is cut in two
            }
            return false;
        }
    }
}
