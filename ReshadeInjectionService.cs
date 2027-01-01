using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReShadeInjector.ReShade;

namespace ReShadeInjector.ReShade
{
    /// <summary>
    /// Filesystem work for installing / removing ReShade for a game directory:
    /// architecture + API detection, proxy DLL copy/rename, and selected add-on copy/removal.
    /// </summary>
    public class ReshadeInjectionService
    {
        public GameArchitecture DetectArchitecture(string exePath)
        {
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(fs))
            {
                if (fs.Length < 0x40) return GameArchitecture.Unknown;

                fs.Seek(0x3C, SeekOrigin.Begin);
                var peHeaderOffset = reader.ReadInt32();

                fs.Seek(peHeaderOffset, SeekOrigin.Begin);
                var peSignature = reader.ReadUInt32();
                if (peSignature != 0x00004550) return GameArchitecture.Unknown;

                var machine = reader.ReadUInt16();
                switch (machine)
                {
                    case 0x8664: return GameArchitecture.X64;
                    case 0x014c: return GameArchitecture.X86;
                    default: return GameArchitecture.Unknown;
                }
            }
        }

        /// <summary>
        /// Multi-signal graphics API detection for choosing a ReShade proxy DLL.
        /// Priority of signals (highest wins):
        ///   1. PE import / delay-load tables (weighted scores)
        ///   2. Graphics DLLs sitting next to the exe
        ///   3. Known engine markers in the install tree
        ///   4. Conservative filename heuristics
        /// Finally: if DXVK is already sitting in the game folder (its own d3d9.dll/
        /// dxgi.dll/d3d11.dll identify themselves via file version info), that always
        /// wins and the result becomes Vulkan — DXVK already occupies the D3D proxy-DLL
        /// slot and translates everything to real Vulkan calls, so ReShade has to hook
        /// downstream of that as a Vulkan layer instead. Same override ReShade's own
        /// Setup.exe applies.
        /// </summary>
        public ReshadeApiVersion DetectGraphicsApi(string exePath) => DetectGraphicsApi(exePath, null);

        /// <summary>Why the last <see cref="DetectGraphicsApi(string, string)"/> call chose its API, when it was not the plain import table. Null otherwise.</summary>
        public string LastDetectionReason { get; private set; }

        /// <summary>
        /// Order: launch arguments (-vulkan, -dx12, ...), DXVK in the folder, the usual API of a known emulator,
        /// Vulkan evidence in the exe (runtime-loaded Vulkan, no Direct3D import), the import-table scoring above,
        /// and finally the game's own DLLs and Vulkan files for an exe that said nothing.
        /// </summary>
        public ReshadeApiVersion DetectGraphicsApi(string exePath, string launchArguments) =>
            DetectGraphicsApi(exePath, launchArguments, false);

        /// <summary>
        /// <paramref name="isEmulator"/>: the exe is an emulator (Playnite emulator action, or a well-known emulator exe). The folder an
        /// emulator sits in is not an engine folder (it may be a shared "Emulators" folder with other programs' D3D12 runtimes, shaders,
        /// sibling DLLs), so only the exe itself, its own settings and its usual API count, never what lies around it.
        /// </summary>
        public ReshadeApiVersion DetectGraphicsApi(string exePath, string launchArguments, bool isEmulator)
        {
            LastDetectionReason = null;
            isEmulator = isEmulator || ReshadeEmulatorSupport.IsKnownEmulatorExe(exePath);

            var hint = GraphicsApiDetector.FromLaunchArguments(launchArguments);
            if (hint != null)
            {
                LastDetectionReason = hint.Reason;
                return hint.Api;
            }

            var gameDir = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetDirectoryName(exePath);
            if (ReshadeVulkanLayerService.IsDxvkPresent(gameDir))
            {
                LastDetectionReason = ReshadeVulkanLayerService.IsRtLayerPresent(gameDir)
                    ? "GTX 16 ray tracing runs this game on Vulkan"
                    : "DXVK is in the game folder";
                return ReshadeApiVersion.Vulkan;
            }

            // What the user really picked in the emulator's own settings beats any guess.
            string configuredReason;
            var configured = ReshadeEmulatorSupport.ReadConfiguredApi(exePath, out configuredReason);
            if (configured != ReshadeApiVersion.Unknown)
            {
                LastDetectionReason = configuredReason ?? "renderer set in the emulator";
                return configured;
            }

            // Some emulators are used with a different API than the one their exe imports (PCSX2: Vulkan, RetroArch: Direct3D 11).
            var preferred = ReshadeEmulatorSupport.PreferredApiForEmulatorExe(exePath);
            if (preferred != ReshadeApiVersion.Unknown && !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                LastDetectionReason = "usual API of this emulator";
                return preferred;
            }

            var vulkan = GraphicsApiDetector.DetectVulkan(exePath, !isEmulator && ScanLocalGraphicsLayout(gameDir).HasD3D12Redist);
            if (vulkan != null)
            {
                LastDetectionReason = vulkan.Reason;
                return vulkan.Api;
            }

            var detected = DetectGraphicsApiFromPe(exePath, isEmulator);
            if (detected == ReshadeApiVersion.Unknown && !isEmulator)
            {
                var sibling = GraphicsApiDetector.DetectFromSiblings(gameDir);
                if (sibling != null)
                {
                    LastDetectionReason = sibling.Reason;
                    return sibling.Api;
                }
            }

            return detected;
        }

        private ReshadeApiVersion DetectGraphicsApiFromPe(string exePath, bool isEmulator = false)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return ReshadeApiVersion.Unknown;

            List<string> regular = null;
            List<string> delay = null;
            try
            {
                var imports = PeImportReader.ReadImportedDllNames(exePath);
                regular = imports.Regular;
                delay = imports.Delay;
            }
            catch { }

            var regularScores = ScoreDllNamesToDict(regular, regularImport: true);
            var delayScores = ScoreDllNamesToDict(delay, regularImport: false);

            var gameDir = Path.GetDirectoryName(exePath);
            var layout = isEmulator ? default(LocalGraphicsLayout) : ScanLocalGraphicsLayout(gameDir);

            // Strong on-disk D3D12 redistributable (UE: Binaries\Win64\D3D12\x64\D3D12Core.dll)
            // outranks PE that only statically imports d3d11.dll.
            if (layout.HasD3D12Redist)
            {
                bool peOnlyD3D11 =
                    regularScores.ContainsKey(ReshadeApiVersion.D3D11)
                    && !regularScores.ContainsKey(ReshadeApiVersion.D3D12)
                    && !regularScores.ContainsKey(ReshadeApiVersion.D3D9)
                    && !regularScores.ContainsKey(ReshadeApiVersion.D3D10)
                    && !regularScores.ContainsKey(ReshadeApiVersion.OpenGL)
                    && !regularScores.ContainsKey(ReshadeApiVersion.Vulkan);
                bool peHasD3D12 = regularScores.ContainsKey(ReshadeApiVersion.D3D12)
                    || delayScores.ContainsKey(ReshadeApiVersion.D3D12);
                if (peOnlyD3D11 || peHasD3D12 || regularScores.Count == 0)
                    return ReshadeApiVersion.D3D12;
            }

            var combined = new Dictionary<ReshadeApiVersion, int>(regularScores);
            foreach (var kv in delayScores)
            {
                if (combined.TryGetValue(kv.Key, out var e))
                    combined[kv.Key] = e + kv.Value;
                else
                    combined[kv.Key] = kv.Value;
            }

            if (layout.HasD3D12Redist)
            {
                if (combined.TryGetValue(ReshadeApiVersion.D3D12, out var s12))
                    combined[ReshadeApiVersion.D3D12] = s12 + 80;
                else
                    combined[ReshadeApiVersion.D3D12] = 80;
            }

            var exclusive = ExclusiveGraphicsApi(regularScores);
            if (exclusive != ReshadeApiVersion.Unknown)
            {
                if (exclusive == ReshadeApiVersion.D3D11 && layout.HasD3D12Redist)
                    return ReshadeApiVersion.D3D12;

                // Don't let static-only D3D9 hide delay-loaded D3D11 (Halo MCC pattern)
                bool higherInDelay =
                    (exclusive == ReshadeApiVersion.D3D9 || exclusive == ReshadeApiVersion.D3D10)
                    && (delayScores.ContainsKey(ReshadeApiVersion.D3D11)
                        || delayScores.ContainsKey(ReshadeApiVersion.D3D12)
                        || regularScores.ContainsKey(ReshadeApiVersion.D3D11)
                        || regularScores.ContainsKey(ReshadeApiVersion.D3D12));
                // Vulkan/OpenGL exclusive stays
                if (exclusive == ReshadeApiVersion.Vulkan || exclusive == ReshadeApiVersion.OpenGL)
                    return exclusive;
                if (!higherInDelay && !layout.HasD3D12Redist)
                    return exclusive;
            }

            if (combined.Count > 0)
            {
                var fromCombined = PickBest(combined);
                if (fromCombined != ReshadeApiVersion.Unknown)
                    return fromCombined;
            }

            var weak = new Dictionary<ReshadeApiVersion, int>();
            void AddWeak(ReshadeApiVersion api, int weight)
            {
                if (api == ReshadeApiVersion.Unknown || weight <= 0) return;
                if (weak.TryGetValue(api, out var e)) weak[api] = e + weight;
                else weak[api] = weight;
            }

            try { ScoreEmbeddedApiStrings(exePath, AddWeak); }
            catch { }

            if (!isEmulator && !string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
            {
                ScoreSiblingDlls(gameDir, AddWeak);
                ScoreEngineMarkers(gameDir, exePath, AddWeak);
            }

            if (layout.HasD3D12Redist)
                AddWeak(ReshadeApiVersion.D3D12, 90);
            if (layout.HasD3D11Dll)
                AddWeak(ReshadeApiVersion.D3D11, 25);
            if (layout.HasD3D9Dll)
                AddWeak(ReshadeApiVersion.D3D9, 25);

            var fromName = DetectFromFileName(exePath);
            if (fromName != ReshadeApiVersion.Unknown)
                AddWeak(fromName, weak.Count == 0 ? 40 : 8);

            return PickBest(weak);
        }

        public bool DetectedFromImportTable(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return false;
            try
            {
                var imports = PeImportReader.ReadImportedDllNames(exePath);
                var reg = ScoreDllNamesToDict(imports.Regular, regularImport: true);
                if (reg.Count > 0) return true;
                var del = ScoreDllNamesToDict(imports.Delay, regularImport: false);
                return del.Count > 0;
            }
            catch { return false; }
        }

        private static Dictionary<ReshadeApiVersion, int> ScoreDllNamesToDict(
            IEnumerable<string> names, bool regularImport)
        {
            var scores = new Dictionary<ReshadeApiVersion, int>();
            if (names == null) return scores;

            void Add(ReshadeApiVersion api, int weight)
            {
                if (api == ReshadeApiVersion.Unknown || weight <= 0) return;
                if (scores.TryGetValue(api, out var e)) scores[api] = e + weight;
                else scores[api] = weight;
            }

            var set = new HashSet<string>(
                names.Where(n => !string.IsNullOrEmpty(n)).Select(n => n.ToLowerInvariant()));
            bool Has(string dll) => set.Contains(dll);

            int w = regularImport ? 100 : 35;

            if (Has("vulkan-1.dll") || Has("vulkan.dll"))
                Add(ReshadeApiVersion.Vulkan, w + 40);

            if (Has("d3d12.dll") || Has("d3d12core.dll") || Has("d3d12sdklayers.dll"))
                Add(ReshadeApiVersion.D3D12, w + 25);
            if (Has("d3d11.dll"))
                Add(ReshadeApiVersion.D3D11, w + 25);
            if (Has("d3d11on12.dll"))
            {
                Add(ReshadeApiVersion.D3D12, w + 20);
                Add(ReshadeApiVersion.D3D11, Math.Max(w / 4, 10));
            }
            if (Has("d3d10.dll") || Has("d3d10_1.dll") || Has("d3d10core.dll"))
                Add(ReshadeApiVersion.D3D10, w + 15);
            if (Has("d3d9.dll") || Has("d3d9ex.dll"))
                Add(ReshadeApiVersion.D3D9, w + 20);
            if (Has("opengl32.dll") || Has("libopengl32.dll"))
                Add(ReshadeApiVersion.OpenGL, w + 15);

            // Do not map bare dxgi.dll → D3D11
            return scores;
        }

        private static void ScoreDllNames(
            IEnumerable<string> names,
            int baseWeight,
            Action<ReshadeApiVersion, int> add)
        {
            var dict = ScoreDllNamesToDict(names, regularImport: baseWeight >= 80);
            foreach (var kv in dict)
                add(kv.Key, kv.Value);
        }

        private static void ScoreSiblingDlls(string gameDir, Action<ReshadeApiVersion, int> add)
        {
            var layout = ScanLocalGraphicsLayout(gameDir);
            if (layout.HasD3D12Redist) add(ReshadeApiVersion.D3D12, 50);
            if (layout.HasD3D11Dll) add(ReshadeApiVersion.D3D11, 25);
            if (layout.HasD3D10Dll) add(ReshadeApiVersion.D3D10, 20);
            if (layout.HasD3D9Dll) add(ReshadeApiVersion.D3D9, 25);
        }

        private struct LocalGraphicsLayout
        {
            public bool HasD3D12Redist;
            public bool HasD3D11Dll;
            public bool HasD3D10Dll;
            public bool HasD3D9Dll;
        }

        /// <summary>
        /// Walk a few levels under the exe folder for shipped D3D runtimes
        /// (e.g. UE D3D12\x64\D3D12Core.dll).
        /// </summary>
        private static LocalGraphicsLayout ScanLocalGraphicsLayout(string gameDir)
        {
            var layout = new LocalGraphicsLayout();
            if (string.IsNullOrEmpty(gameDir) || !Directory.Exists(gameDir))
                return layout;

            try
            {
                var queue = new Queue<Tuple<string, int>>();
                queue.Enqueue(Tuple.Create(gameDir, 0));
                const int maxDepth = 3;
                const int maxDirs = 80;
                int visited = 0;

                while (queue.Count > 0 && visited < maxDirs)
                {
                    var item = queue.Dequeue();
                    var dir = item.Item1;
                    var depth = item.Item2;
                    visited++;

                    try
                    {
                        var dirName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

                        // OptiScaler brings its own D3D12 helper folder (D3D12_Optiscaler\D3D12Core.dll). That is not the game's
                        // D3D12 runtime: counting it made Vulkan games with OptiScaler look like Direct3D 12 games.
                        if (!string.IsNullOrEmpty(dirName) && dirName.IndexOf("optiscaler", StringComparison.OrdinalIgnoreCase) >= 0)
                            continue;

                        if (!string.IsNullOrEmpty(dirName) &&
                            dirName.Equals("D3D12", StringComparison.OrdinalIgnoreCase))
                            layout.HasD3D12Redist = true;

                        // A d3d12.dll / d3d11.dll / d3d9.dll that is really OptiScaler (it can be installed under those names) is no runtime either.
                        string optiProxy = null;
                        try { optiProxy = OptiScalerHost.Detect(dir).ProxyName; } catch { }

                        foreach (var file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly))
                        {
                            var name = Path.GetFileName(file).ToLowerInvariant();
                            if (optiProxy != null && string.Equals(name, optiProxy, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (name == "d3d12core.dll" || name == "d3d12.dll" || name == "d3d12sdklayers.dll")
                                layout.HasD3D12Redist = true;
                            else if (name == "d3d11.dll")
                                layout.HasD3D11Dll = true;
                            else if (name == "d3d10.dll" || name == "d3d10_1.dll" || name == "d3d10core.dll")
                                layout.HasD3D10Dll = true;
                            else if (name == "d3d9.dll" || name == "d3d9ex.dll")
                                layout.HasD3D9Dll = true;
                        }

                        if (depth >= maxDepth) continue;
                        foreach (var sub in Directory.EnumerateDirectories(dir))
                        {
                            var subName = Path.GetFileName(sub);
                            if (subName.Equals("Engine", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals("Intermediate", StringComparison.OrdinalIgnoreCase) ||
                                subName.Equals(".git", StringComparison.OrdinalIgnoreCase))
                                continue;
                            queue.Enqueue(Tuple.Create(sub, depth + 1));
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return layout;
        }

        private static void ScoreEngineMarkers(string gameDir, string exePath, Action<ReshadeApiVersion, int> add)
        {
            var markerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddDir(string dir)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                        markerNames.Add(Path.GetFileName(f));
                }
                catch { }
            }
            AddDir(gameDir);
            try
            {
                var parent = Directory.GetParent(gameDir);
                if (parent != null) AddDir(parent.FullName);
                if (parent?.Parent != null) AddDir(parent.Parent.FullName);
            }
            catch { }

            bool HasFile(string name) => markerNames.Contains(name);
            bool HasSubstring(string token) =>
                markerNames.Any(m => m.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0);

            if (HasFile("UnityPlayer.dll") || HasFile("UnityCrashHandler64.exe") || HasFile("UnityCrashHandler32.exe"))
                add(ReshadeApiVersion.D3D11, 15);
            if (HasSubstring("UE5") || HasFile("UnrealEditor.exe"))
                add(ReshadeApiVersion.D3D12, 12);
            else if (HasSubstring("UE4"))
                add(ReshadeApiVersion.D3D11, 12);
            if (HasFile("CrySystem.dll") || HasFile("CryRenderD3D11.dll"))
                add(ReshadeApiVersion.D3D11, 20);
            if (HasFile("CryRenderD3D12.dll"))
                add(ReshadeApiVersion.D3D12, 20);
            if (HasFile("CryRenderD3D9.dll"))
                add(ReshadeApiVersion.D3D9, 20);
        }

        private static void ScoreEmbeddedApiStrings(string exePath, Action<ReshadeApiVersion, int> add)
        {
            const int maxBytes = 6 * 1024 * 1024; // 6 MB is enough; 48 MB made open feel frozen
            byte[] data;
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var len = (int)Math.Min(fs.Length, maxBytes);
                data = new byte[len];
                int read = 0;
                while (read < len)
                {
                    int n = fs.Read(data, read, len - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < len) Array.Resize(ref data, read);
            }

            // ASCII needles (lowercase compare via scanning both cases is expensive;
            // search case-sensitive common spellings).
            void HitAscii(string needle, ReshadeApiVersion api, int weight)
            {
                var bytes = System.Text.Encoding.ASCII.GetBytes(needle);
                if (IndexOfBytes(data, bytes) >= 0)
                    add(api, weight);
            }

            void HitUtf16(string needle, ReshadeApiVersion api, int weight)
            {
                var bytes = System.Text.Encoding.Unicode.GetBytes(needle);
                if (IndexOfBytes(data, bytes) >= 0)
                    add(api, weight);
            }

            // Strong signals — explicit DLL names
            HitAscii("d3d12.dll", ReshadeApiVersion.D3D12, 70);
            HitAscii("D3D12.dll", ReshadeApiVersion.D3D12, 70);
            HitUtf16("d3d12.dll", ReshadeApiVersion.D3D12, 70);
            HitUtf16("D3D12.dll", ReshadeApiVersion.D3D12, 70);

            HitAscii("d3d11.dll", ReshadeApiVersion.D3D11, 55);
            HitAscii("D3D11.dll", ReshadeApiVersion.D3D11, 55);
            HitUtf16("d3d11.dll", ReshadeApiVersion.D3D11, 55);
            HitUtf16("D3D11.dll", ReshadeApiVersion.D3D11, 55);

            HitAscii("d3d9.dll", ReshadeApiVersion.D3D9, 50);
            HitUtf16("d3d9.dll", ReshadeApiVersion.D3D9, 50);

            HitAscii("opengl32.dll", ReshadeApiVersion.OpenGL, 50);
            HitUtf16("opengl32.dll", ReshadeApiVersion.OpenGL, 50);

            HitAscii("vulkan-1.dll", ReshadeApiVersion.Vulkan, 60);
            HitUtf16("vulkan-1.dll", ReshadeApiVersion.Vulkan, 60);
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle)
        {
            if (needle == null || needle.Length == 0 || haystack.Length < needle.Length)
                return -1;
            // First-byte filter: much faster than a pure nested loop on multi-MB buffers.
            byte first = needle[0];
            int limit = haystack.Length - needle.Length;
            for (int i = 0; i <= limit; i++)
            {
                if (haystack[i] != first) continue;
                int j = 1;
                for (; j < needle.Length; j++)
                    if (haystack[i + j] != needle[j]) break;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        private static ReshadeApiVersion ExclusiveGraphicsApi(Dictionary<ReshadeApiVersion, int> scores)
        {
            if (scores == null || scores.Count == 0) return ReshadeApiVersion.Unknown;
            ReshadeApiVersion found = ReshadeApiVersion.Unknown;
            foreach (var api in new[]
            {
                ReshadeApiVersion.D3D9,
                ReshadeApiVersion.D3D10,
                ReshadeApiVersion.D3D11,
                ReshadeApiVersion.D3D12,
                ReshadeApiVersion.OpenGL,
                ReshadeApiVersion.Vulkan
            })
            {
                if (!scores.ContainsKey(api)) continue;
                if (found != ReshadeApiVersion.Unknown)
                    return ReshadeApiVersion.Unknown;
                found = api;
            }
            return found;
        }

        private static ReshadeApiVersion PickBest(Dictionary<ReshadeApiVersion, int> scores)
        {
            if (scores == null || scores.Count == 0)
                return ReshadeApiVersion.Unknown;

            int s9 = 0, s10 = 0, s11 = 0, s12 = 0, sgl = 0, svk = 0;
            scores.TryGetValue(ReshadeApiVersion.D3D9, out s9);
            scores.TryGetValue(ReshadeApiVersion.D3D10, out s10);
            scores.TryGetValue(ReshadeApiVersion.D3D11, out s11);
            scores.TryGetValue(ReshadeApiVersion.D3D12, out s12);
            scores.TryGetValue(ReshadeApiVersion.OpenGL, out sgl);
            scores.TryGetValue(ReshadeApiVersion.Vulkan, out svk);

            // Non-D3D exclusive-ish: high score wins against D3D
            if (svk > 0 && svk >= s11 && svk >= s12 && svk >= s9)
                return ReshadeApiVersion.Vulkan;
            if (sgl > 0 && sgl >= s11 && sgl >= s12 && sgl >= s9 && svk == 0)
                return ReshadeApiVersion.OpenGL;

            if (s9 > 0 && s11 > 0)
                return s9 > s11 * 2 ? ReshadeApiVersion.D3D9 : ReshadeApiVersion.D3D11;
            if (s9 > 0 && s10 > 0)
                return s9 >= s10 ? ReshadeApiVersion.D3D9 : ReshadeApiVersion.D3D10;
            if (s10 > 0 && s11 > 0)
                return s11 >= s10 ? ReshadeApiVersion.D3D11 : ReshadeApiVersion.D3D10;
            if (s11 > 0 && s12 > 0)
            {
                // Prefer D3D12 when it leads; otherwise D3D11. Layout boost usually makes 12 win.
                if (s12 >= s11) return ReshadeApiVersion.D3D12;
                return ReshadeApiVersion.D3D11;
            }

            var order = new[]
            {
                ReshadeApiVersion.D3D12,
                ReshadeApiVersion.D3D11,
                ReshadeApiVersion.D3D9,
                ReshadeApiVersion.D3D10,
                ReshadeApiVersion.Vulkan,
                ReshadeApiVersion.OpenGL
            };
            var max = scores.Values.Max();
            foreach (var api in order)
            {
                if (scores.TryGetValue(api, out var s) && s == max)
                    return api;
            }
            return scores.OrderByDescending(kv => kv.Value).First().Key;
        }

        private static ReshadeApiVersion DetectFromFileName(string exePath)
        {
            var name = Path.GetFileNameWithoutExtension(exePath)?.ToLowerInvariant() ?? "";
            if (name.Contains("vulkan")) return ReshadeApiVersion.Vulkan;
            if (name.Contains("d3d12") || name.Contains("dx12") || name.Contains("directx12") || name.EndsWith("_dx12"))
                return ReshadeApiVersion.D3D12;
            if (name.Contains("d3d11") || name.Contains("dx11") || name.Contains("directx11") || name.EndsWith("_dx11"))
                return ReshadeApiVersion.D3D11;
            if (name.Contains("d3d10") || name.Contains("dx10") || name.Contains("directx10") || name.EndsWith("_dx10"))
                return ReshadeApiVersion.D3D10;
            if (name.Contains("d3d9") || name.Contains("dx9") || name.Contains("directx9") || name.EndsWith("_dx9"))
                return ReshadeApiVersion.D3D9;
            if (name.Contains("opengl") || name.Contains("opengles")) return ReshadeApiVersion.OpenGL;
            return ReshadeApiVersion.Unknown;
        }

        /// <summary>
        /// Copies ReShadeXX.dll renamed to the chosen proxy name, plus any selected add-ons,
        /// into the game directory.
        /// </summary>
        public ReshadeGameConfig Inject(
            string gameDir,
            string reshadeFolderPath,
            GameArchitecture arch,
            ReshadeApiVersion api,
            string proxyDllName,
            IEnumerable<ReshadeAddonInfo> addonsToInject,
            string versionLabel,
            string shadersFolderPath = null,
            string texturesFolderPath = null,
            string bundledIniTemplatePath = null,
            ReshadeHotkeySet hotkeys = null)
        {
            if (arch == GameArchitecture.Unknown)
                throw new InvalidOperationException(
                    "Could not determine game architecture — refusing to guess which ReShade build to use.");

            if (api == ReshadeApiVersion.Vulkan)
                throw new InvalidOperationException(
                    "Vulkan titles need ReShade installed as an implicit layer, not a renamed DLL. " +
                    "This plugin only handles the proxy-DLL path (DirectX / OpenGL).");

            var srcDll = ReshadeLocalSource.GetDllPath(reshadeFolderPath, arch);
            if (!File.Exists(srcDll))
                throw new FileNotFoundException(
                    $"ReShade build missing expected file for {(arch == GameArchitecture.X64 ? "x64" : "x86")}: {srcDll}");

            if (string.IsNullOrWhiteSpace(proxyDllName))
                proxyDllName = ReshadeProxyNames.ForApi(api);

            var destProxy = Path.Combine(gameDir, proxyDllName);

            // Never overwrite another mod's proxy DLL (OptiScaler, DXVK, ...): that would break it silently.
            if (File.Exists(destProxy) && !OptiScalerHost.IsReShadeBinary(destProxy))
            {
                var hint = OptiScalerHost.Detect(gameDir).Present
                    ? "OptiScaler is installed in this game and owns that proxy name. Choose a different ReShade proxy DLL name."
                    : "Pick a different proxy DLL name, or remove the other mod first.";
                throw new InvalidOperationException(
                    $"{proxyDllName} already exists in the game folder and is not ReShade (OptiScaler, DXVK or another mod). " +
                    "Replacing it would break that mod. " + hint);
            }

            File.Copy(srcDll, destProxy, overwrite: true);

            var injectedAddonNames = new List<string>();
            if (addonsToInject != null)
            {
                foreach (var addon in addonsToInject)
                {
                    if (addon == null || string.IsNullOrEmpty(addon.FullPath) || !File.Exists(addon.FullPath))
                        continue;

                    // Prefer matching architecture when the file encodes it.
                    if (addon.ArchitectureBits == 32 && arch == GameArchitecture.X64) continue;
                    if (addon.ArchitectureBits == 64 && arch == GameArchitecture.X86) continue;

                    var destAddon = Path.Combine(gameDir, addon.FileName);
                    File.Copy(addon.FullPath, destAddon, overwrite: true);
                    injectedAddonNames.Add(addon.FileName);
                }
            }

            // Write ReShade.ini (portable paths). Prefer a user INI in the ReShade folder,
            // otherwise the bundled template. Always rewrite Effect/Texture search paths.
            var injectedIniNames = WriteGameReshadeIni(gameDir, reshadeFolderPath, shadersFolderPath, texturesFolderPath, bundledIniTemplatePath, hotkeys);

            return new ReshadeGameConfig
            {
                Enabled = true,
                InstalledVersion = versionLabel,
                ProxyDllName = proxyDllName,
                InjectedAddons = injectedAddonNames,
                InjectedIniFiles = injectedIniNames,
                InjectedDirectory = gameDir
            };
        }

        /// <summary>
        /// Installs ReShade for a game that has OptiScaler: ReShade64.dll next to the exe (the name OptiScaler loads)
        /// plus [Plugins] LoadReshade=true in OptiScaler.ini, instead of a proxy DLL that would fight OptiScaler for
        /// dxgi.dll. Add-ons, ReShade.ini and presets go next to the exe exactly as in the proxy install, which is
        /// also where ReShade looks for its config when its DLL is not named like a proxy.
        /// </summary>
        public ReshadeGameConfig InjectViaOptiScaler(
            string gameDir,
            string reshadeFolderPath,
            GameArchitecture arch,
            ReshadeApiVersion api,
            IEnumerable<ReshadeAddonInfo> addonsToInject,
            string versionLabel,
            string shadersFolderPath = null,
            string texturesFolderPath = null,
            string bundledIniTemplatePath = null,
            ReshadeHotkeySet hotkeys = null)
        {
            if (arch != GameArchitecture.X64)
                throw new InvalidOperationException(
                    "OptiScaler only loads the 64-bit ReShade64.dll, and this game is not 64-bit. " +
                    "Use a normal proxy DLL for 32-bit games.");

            var host = OptiScalerHost.Detect(gameDir);
            if (host.IniPath == null)
                throw new InvalidOperationException(
                    "OptiScaler.ini was not found next to the game exe. Inject OptiScaler first, then ReShade.");

            // An OptiScaler build brings its own ReShade64.dll: keep it and put it back when ReShade is removed.
            var dest = Path.Combine(gameDir, OptiScalerHost.HostedDllName);
            string backupName = null;
            if (File.Exists(dest))
            {
                var backup = dest + OptiScalerHost.BackupSuffix;
                if (!File.Exists(backup)) File.Copy(dest, backup, overwrite: false);
                backupName = Path.GetFileName(backup);
            }

            var cfg = Inject(gameDir, reshadeFolderPath, arch, api, OptiScalerHost.HostedDllName, addonsToInject,
                versionLabel, shadersFolderPath, texturesFolderPath, bundledIniTemplatePath, hotkeys);

            // A switched-off copy (OptiScaler Manager's toggle renames to .disabled) must not linger next to the live one.
            var disabled = dest + OptiScalerHost.DisabledSuffix;
            try { if (File.Exists(disabled)) File.Delete(disabled); } catch { }

            cfg.HostedByOptiScaler = true;
            cfg.HostedBackupFile = backupName;
            cfg.HostedPreviousLoadReshade = OptiScalerHost.ReadLoadReshade(host.IniPath) ?? "auto";
            OptiScalerHost.SetLoadReshade(host.IniPath, "true");
            return cfg;
        }

        /// <summary>
        /// Writes this game's ReShade.ini (+ optional preset) into <paramref name="gameDir"/>.
        ///
        /// For the normal proxy-DLL path this is just where effects/textures get configured.
        /// For the Vulkan-implicit-layer path it is load-bearing: ReShade's DllMain only
        /// initializes for a process when a config file already exists next to that
        /// process's own executable (base path defaults to the target exe's directory
        /// whenever the loaded module isn't named d3d9/dxgi/opengl32/dinput* — which is
        /// exactly the case for the global "ReShade64.dll" layer module). No file there
        /// means ReShade silently no-ops for that game even though the layer is registered
        /// and enabled — so this must run before/alongside the layer-allowlist step, not
        /// be treated as an optional cosmetic step.
        /// </summary>
        public List<string> WriteGameReshadeIni(string gameDir, string reshadeFolderPath, string shadersFolderPath = null, string texturesFolderPath = null, string bundledIniTemplatePath = null, ReshadeHotkeySet hotkeys = null)
        {
            var injectedIniNames = new List<string>();
            var destIni = Path.Combine(gameDir, "ReShade.ini");
            var srcIni = Path.Combine(reshadeFolderPath ?? "", "ReShade.ini");
            string iniText = null;
            if (File.Exists(srcIni))
                iniText = File.ReadAllText(srcIni);
            else if (!string.IsNullOrEmpty(bundledIniTemplatePath) && File.Exists(bundledIniTemplatePath))
                iniText = File.ReadAllText(bundledIniTemplatePath);
            else
                // No template anywhere — still need *a* file to exist so ReShade's own
                // "was this app enabled?" check on the Vulkan layer path passes.
                iniText = "[GENERAL]\n";

            iniText = RewriteIniSearchPaths(iniText, shadersFolderPath, texturesFolderPath);
            iniText = ScrubMachineSpecificPaths(iniText);
            iniText = ReshadeHotkeys.ApplyToIniText(iniText, hotkeys);
            File.WriteAllText(destIni, iniText);
            injectedIniNames.Add("ReShade.ini");

            // Optional preset from the ReShade folder
            var srcPreset = Path.Combine(reshadeFolderPath ?? "", "ReShadePreset.ini");
            if (File.Exists(srcPreset))
            {
                File.Copy(srcPreset, Path.Combine(gameDir, "ReShadePreset.ini"), overwrite: true);
                injectedIniNames.Add("ReShadePreset.ini");
            }

            return injectedIniNames;
        }

        /// <summary>
        /// Removes the proxy DLL, recorded add-ons, and recorded INI files from the game directory.
        /// Idempotent.
        /// </summary>
        public List<string> Remove(string gameDir, ReshadeGameConfig config)
        {
            var warnings = new List<string>();
            if (config == null) return warnings;

            if (config.HostedByOptiScaler)
            {
                RemoveHosted(gameDir, config);
            }
            else if (!string.IsNullOrEmpty(config.ProxyDllName))
            {
                var proxy = Path.Combine(gameDir, config.ProxyDllName);
                if (File.Exists(proxy))
                {
                    // Something else (OptiScaler, ...) may have taken the name since: never delete a file that is not ReShade.
                    if (OptiScalerHost.IsReShadeBinary(proxy))
                        File.Delete(proxy);
                    else
                        warnings.Add($"{config.ProxyDllName} is no longer ReShade (OptiScaler or another mod uses it now), so it was left in place.");
                }
            }

            if (config.InjectedAddons != null)
            {
                foreach (var name in config.InjectedAddons)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    var path = Path.Combine(gameDir, name);
                    if (File.Exists(path))
                        File.Delete(path);
                }
            }

            if (config.InjectedIniFiles != null)
            {
                foreach (var name in config.InjectedIniFiles)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    var path = Path.Combine(gameDir, name);
                    if (File.Exists(path))
                        File.Delete(path);
                }
            }

            // DLSS 5 files (renodx-dlss5 add-on, NVIDIA runtimes; plus any left by the old AIO method) that ReShade Manager put next to ReShade.
            // The Dlss5Enabled flag stays: a re-inject puts the files back, an explicit removal clears it.
            Dlss5Service.RemoveFiles(gameDir, config);

            config.Enabled = false;
            config.InjectedAddons = new List<string>();
            config.InjectedIniFiles = new List<string>();
            return warnings;
        }

        /// <summary>
        /// When OptiScaler is gone from a game, ReShade (loaded as ReShade64.dll through OptiScaler, or moved there by the OptiScaler Manager) would
        /// not load any more. Gives it a normal proxy DLL name back (<paramref name="proxyName"/>: the one the game had, else dxgi.dll for the default).
        /// Never replaces a file that is not ReShade. Returns a short note when something was renamed or could not be, null when nothing was needed.
        /// The caller saves the config.
        /// </summary>
        public static string UnhostIfOptiScalerGone(string gameDir, ReshadeGameConfig cfg, string proxyName)
        {
            try
            {
                if (cfg == null || !cfg.Enabled || cfg.VulkanLayerInstalled || string.IsNullOrWhiteSpace(proxyName) ||
                    string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return null;
                if (string.Equals(proxyName, OptiScalerHost.HostedDllName, StringComparison.OrdinalIgnoreCase)) return null;
                if (OptiScalerHost.Detect(gameDir).Present) return null;

                var hosted = Path.Combine(gameDir, OptiScalerHost.HostedDllName);
                if (!File.Exists(hosted) || !OptiScalerHost.IsReShadeBinary(hosted)) return null;

                var target = Path.Combine(gameDir, proxyName);
                // A ReShade that was moved aside by the OptiScaler Manager: only comes back when its own name is free again.
                if (!cfg.HostedByOptiScaler && File.Exists(target)) return null;
                if (File.Exists(target))
                {
                    if (!OptiScalerHost.IsReShadeBinary(target))
                        return proxyName + " exists in the game folder and is not ReShade, so ReShade64.dll was not renamed.";
                    File.Delete(target);
                }
                File.Move(hosted, target);

                cfg.HostedByOptiScaler = false;
                cfg.HostedBackupFile = null;
                cfg.HostedPreviousLoadReshade = null;
                cfg.ProxyDllName = proxyName;
                return "OptiScaler is gone, so ReShade64.dll was renamed to " + proxyName + ".";
            }
            catch (Exception ex)
            {
                return "Could not rename ReShade64.dll to " + proxyName + ": " + ex.Message + " (close the game and try again).";
            }
        }

        /// <summary>Undoes <see cref="InjectViaOptiScaler"/>: the ReShade64.dll, and LoadReshade back to what it was.</summary>
        private static void RemoveHosted(string gameDir, ReshadeGameConfig config)
        {
            var dll = Path.Combine(gameDir, OptiScalerHost.HostedDllName);
            var disabled = dll + OptiScalerHost.DisabledSuffix;
            var backup = string.IsNullOrEmpty(config.HostedBackupFile) ? null : Path.Combine(gameDir, config.HostedBackupFile);

            if (backup != null && File.Exists(backup))
            {
                File.Copy(backup, dll, overwrite: true); // the ReShade64.dll that was there before
                File.Delete(backup);
            }
            else if (File.Exists(dll))
            {
                File.Delete(dll);
            }
            if (File.Exists(disabled)) File.Delete(disabled);

            var ini = Path.Combine(gameDir, OptiScalerHost.IniFileName);
            if (File.Exists(ini))
                OptiScalerHost.SetLoadReshade(ini, string.IsNullOrWhiteSpace(config.HostedPreviousLoadReshade) ? "false" : config.HostedPreviousLoadReshade);

            config.HostedByOptiScaler = false;
            config.HostedBackupFile = null;
            config.HostedPreviousLoadReshade = null;
        }

        /// <summary>
        /// A ReShade.ini taken from someone's PC can carry that PC's absolute paths (screenshot folder, sound,
        /// post-save program, startup preset). Those paths do not exist on another machine, so they are reset to
        /// values that work anywhere: the game folder, no sound, no program.
        /// </summary>
        public static string ScrubMachineSpecificPaths(string iniText)
        {
            if (string.IsNullOrEmpty(iniText)) return iniText;

            var portable = new[]
            {
                new[] { "SCREENSHOT", "SavePath", ".\\" },
                new[] { "SCREENSHOT", "PostSaveCommandWorkingDirectory", ".\\" },
                new[] { "SCREENSHOT", "SoundPath", "" },
                new[] { "SCREENSHOT", "PostSaveCommand", "" },
                new[] { "GENERAL", "StartupPresetPath", "" },
                new[] { "GENERAL", "IntermediateCachePath", "" }
            };

            foreach (var entry in portable)
            {
                var current = ReadIniValue(iniText, entry[0], entry[1]);
                if (!string.IsNullOrEmpty(current) && LooksLikeAbsolutePath(current))
                    iniText = SetIniValue(iniText, entry[0], entry[1], entry[2]);
            }
            return iniText;
        }

        private static bool LooksLikeAbsolutePath(string value)
        {
            var v = (value ?? string.Empty).Trim().Trim('"');
            return System.Text.RegularExpressions.Regex.IsMatch(v, @"^([A-Za-z]:[\\/]|\\\\)");
        }

        internal static string ReadIniValue(string ini, string section, string key)
        {
            if (string.IsNullOrEmpty(ini)) return null;
            string current = null;
            foreach (var raw in ini.Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    current = line.Substring(1, line.Length - 2);
                    continue;
                }
                if (!string.Equals(current, section, StringComparison.OrdinalIgnoreCase)) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(eq + 1).Trim();
            }
            return null;
        }

        /// <summary>Rewrites the three hotkeys in a game's existing ReShade.ini (no re-injection needed).</summary>
        public bool ApplyHotkeysToGame(string gameDir, ReshadeHotkeySet hotkeys)
        {
            var ini = Path.Combine(gameDir ?? string.Empty, "ReShade.ini");
            if (!File.Exists(ini)) return false;
            var text = File.ReadAllText(ini);
            var updated = ReshadeHotkeys.ApplyToIniText(text, hotkeys);
            if (!string.Equals(text, updated, StringComparison.Ordinal))
                File.WriteAllText(ini, updated);
            return true;
        }

        /// <summary>
        /// Makes the add-on files next to a game's ReShade match <paramref name="wanted"/>: copies the missing or changed ones and
        /// deletes the ones this plugin copied before (<paramref name="previouslyInjected"/>) that are not wanted any more.
        /// <paramref name="keepName"/> (the RenoDX add-on) is never deleted. Returns the names that are in the folder afterwards;
        /// a file that cannot be copied or deleted (the game is running) is described in <paramref name="problems"/>.
        /// </summary>
        public List<string> SyncAddons(string gameDir, GameArchitecture arch, IEnumerable<ReshadeAddonInfo> wanted,
            IEnumerable<string> previouslyInjected, string keepName, List<string> problems)
        {
            var result = new List<string>();
            var wantedList = (wanted ?? Enumerable.Empty<ReshadeAddonInfo>())
                .Where(a => a != null && !string.IsNullOrEmpty(a.FileName))
                .GroupBy(a => a.FileName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            var wantedNames = new HashSet<string>(wantedList.Select(a => a.FileName), StringComparer.OrdinalIgnoreCase);

            foreach (var name in previouslyInjected ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrEmpty(name) || wantedNames.Contains(name)) continue;
                if (!string.IsNullOrEmpty(keepName) && string.Equals(name, keepName, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(name);
                    continue;
                }

                var path = Path.Combine(gameDir, name);
                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception ex)
                {
                    problems?.Add(name + " could not be removed (" + ex.Message + ")");
                    result.Add(name);
                }
            }

            foreach (var addon in wantedList)
            {
                if (string.IsNullOrEmpty(addon.FullPath) || !File.Exists(addon.FullPath))
                {
                    problems?.Add(addon.FileName + " is not in the add-ons folder any more");
                    continue;
                }
                if (addon.ArchitectureBits == 32 && arch == GameArchitecture.X64) continue;
                if (addon.ArchitectureBits == 64 && arch == GameArchitecture.X86) continue;

                var dest = Path.Combine(gameDir, addon.FileName);
                try
                {
                    var src = new FileInfo(addon.FullPath);
                    var have = new FileInfo(dest);
                    if (!have.Exists || have.Length != src.Length || have.LastWriteTimeUtc != src.LastWriteTimeUtc)
                        File.Copy(addon.FullPath, dest, overwrite: true);
                    result.Add(addon.FileName);
                }
                catch (Exception ex)
                {
                    problems?.Add(addon.FileName + " could not be copied (" + ex.Message + ")");
                }
            }
            return result;
        }

        /// <summary>
        /// Replaces the ReShade DLL this plugin installed in a game with the one in the ReShade folder.
        /// False when nothing changed (same build, or the file is no longer ReShade / no longer there).
        /// </summary>
        public bool RefreshDll(ReshadeGameConfig cfg, string reshadeFolderPath)
        {
            if (cfg == null || !cfg.Enabled || cfg.VulkanLayerInstalled || string.IsNullOrWhiteSpace(reshadeFolderPath)) return false;
            var dir = cfg.InjectedDirectory;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;

            var name = cfg.HostedByOptiScaler ? OptiScalerHost.HostedDllName : cfg.ProxyDllName;
            if (string.IsNullOrEmpty(name)) return false;

            var dest = Path.Combine(dir, name);
            if (!File.Exists(dest) || !OptiScalerHost.IsReShadeBinary(dest)) return false;

            string sourceName;
            switch (DetectArchitecture(dest))
            {
                case GameArchitecture.X64: sourceName = ReshadeLocalSource.Dll64; break;
                case GameArchitecture.X86: sourceName = ReshadeLocalSource.Dll32; break;
                default: return false;
            }

            var src = Path.Combine(reshadeFolderPath, sourceName);
            if (!File.Exists(src)) return false;

            var a = new FileInfo(src);
            var b = new FileInfo(dest);
            if (a.Length == b.Length && a.LastWriteTimeUtc == b.LastWriteTimeUtc) return false;

            File.Copy(src, dest, overwrite: true);
            return true;
        }

        /// <summary>
        /// Force EffectSearchPaths / TextureSearchPaths to portable or configured global folders.
        /// Strips machine-specific Special K / absolute paths from a shared ReShade.ini.
        /// </summary>
        public static string RewriteIniSearchPaths(string iniText, string shadersFolder, string texturesFolder)
        {
            if (string.IsNullOrEmpty(iniText)) return iniText;

            var shaders = NormalizeSearchFolder(shadersFolder, "Shaders");
            var textures = NormalizeSearchFolder(texturesFolder, "Textures");
            var effect = shaders != null ? shaders.TrimEnd('\\', '/') + "\\**" : ".\\reshade-shaders\\Shaders\\**";
            var texture = textures != null ? textures.TrimEnd('\\', '/') + "\\**" : ".\\reshade-shaders\\Textures\\**";

            // Also keep a local relative fallback so games still find copied shaders
            if (shaders != null) effect = effect + ",.\\reshade-shaders\\Shaders\\**";
            if (textures != null) texture = texture + ",.\\reshade-shaders\\Textures\\**";

            iniText = SetIniValue(iniText, "GENERAL", "EffectSearchPaths", effect);
            iniText = SetIniValue(iniText, "GENERAL", "TextureSearchPaths", texture);
            iniText = SetIniValue(iniText, "GENERAL", "PresetPath", ".\\ReShadePreset.ini");
            iniText = SetIniValue(iniText, "GENERAL", "IntermediateCachePath", "");
            return iniText;
        }

        private static string NormalizeSearchFolder(string folder, string expectedLeaf)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
            var normalized = folder.TrimEnd('\\', '/');
            if (string.Equals(Path.GetFileName(normalized), expectedLeaf, StringComparison.OrdinalIgnoreCase)) return normalized;
            var child = Path.Combine(normalized, expectedLeaf);
            return Directory.Exists(child) ? child : normalized;
        }

        internal static string SetIniValue(string ini, string section, string key, string value)
        {
            var lines = ini.Replace("\r\n", "\n").Split('\n').ToList();
            string current = null;
            bool replaced = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    current = line.Substring(1, line.Length - 2);
                    continue;
                }
                if (!string.Equals(current, section, StringComparison.OrdinalIgnoreCase))
                    continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var k = line.Substring(0, eq).Trim();
                if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    continue;
                lines[i] = key + "=" + value;
                replaced = true;
                break;
            }
            if (!replaced)
            {
                // append under section
                int insertAt = -1;
                current = null;
                for (int i = 0; i < lines.Count; i++)
                {
                    var line = lines[i].TrimEnd('\r');
                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        if (string.Equals(current, section, StringComparison.OrdinalIgnoreCase) && insertAt < 0)
                            insertAt = i; // shouldn't happen
                        current = line.Substring(1, line.Length - 2);
                        if (string.Equals(current, section, StringComparison.OrdinalIgnoreCase))
                            insertAt = i + 1;
                    }
                }
                if (insertAt >= 0)
                    lines.Insert(insertAt, key + "=" + value);
                else
                {
                    lines.Add("[" + section + "]");
                    lines.Add(key + "=" + value);
                }
            }
            return string.Join("\r\n", lines);
        }


    }

    /// <summary>
    /// Minimal PE import-table reader (same approach as the DXVK plugin).
    /// </summary>
    internal static class PeImportReader
    {
        public struct ImportedDllNames
        {
            public List<string> Regular;
            public List<string> Delay;
        }

        private struct SectionInfo
        {
            public uint VirtualAddress;
            public uint VirtualSize;
            public uint PointerToRawData;
        }

        public static ImportedDllNames ReadImportedDllNames(string exePath)
        {
            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new BinaryReader(fs))
            {
                fs.Seek(0x3C, SeekOrigin.Begin);
                var peHeaderOffset = reader.ReadInt32();

                fs.Seek(peHeaderOffset, SeekOrigin.Begin);
                if (reader.ReadUInt32() != 0x00004550)
                    throw new InvalidDataException("Not a valid PE file.");

                reader.ReadUInt16(); // Machine
                var numberOfSections = reader.ReadUInt16();
                reader.ReadUInt32();
                reader.ReadUInt32();
                reader.ReadUInt32();
                var sizeOfOptionalHeader = reader.ReadUInt16();
                reader.ReadUInt16();

                var optionalHeaderStart = fs.Position;
                var magic = reader.ReadUInt16();
                bool isPe32Plus = magic == 0x20B;

                var dataDirectoryOffset = isPe32Plus ? 112 : 96;

                fs.Seek(optionalHeaderStart + dataDirectoryOffset + 1 * 8, SeekOrigin.Begin);
                var importTableRva = reader.ReadUInt32();
                var importTableSize = reader.ReadUInt32();

                fs.Seek(optionalHeaderStart + dataDirectoryOffset + 13 * 8, SeekOrigin.Begin);
                var delayImportRva = reader.ReadUInt32();
                var delayImportSize = reader.ReadUInt32();

                var regularNames = new List<string>();
                var delayNames = new List<string>();
                if ((importTableRva == 0 || importTableSize == 0) && (delayImportRva == 0 || delayImportSize == 0))
                    return new ImportedDllNames { Regular = regularNames, Delay = delayNames };

                var sectionHeaderStart = optionalHeaderStart + sizeOfOptionalHeader;
                var sections = new List<SectionInfo>();
                fs.Seek(sectionHeaderStart, SeekOrigin.Begin);
                for (int i = 0; i < numberOfSections; i++)
                {
                    fs.Seek(8, SeekOrigin.Current);
                    var virtualSize = reader.ReadUInt32();
                    var virtualAddress = reader.ReadUInt32();
                    var sizeOfRawData = reader.ReadUInt32();
                    var pointerToRawData = reader.ReadUInt32();
                    fs.Seek(16, SeekOrigin.Current);
                    sections.Add(new SectionInfo
                    {
                        VirtualAddress = virtualAddress,
                        VirtualSize = Math.Max(virtualSize, sizeOfRawData),
                        PointerToRawData = pointerToRawData
                    });
                }

                long RvaToOffset(uint rva)
                {
                    foreach (var s in sections)
                    {
                        if (rva >= s.VirtualAddress && rva < s.VirtualAddress + s.VirtualSize)
                            return s.PointerToRawData + (rva - s.VirtualAddress);
                    }
                    throw new InvalidDataException($"RVA 0x{rva:X} not found in any section.");
                }

                string ReadAsciiZ(long offset)
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    var bytes = new List<byte>(64);
                    byte b;
                    while ((b = reader.ReadByte()) != 0)
                        bytes.Add(b);
                    return System.Text.Encoding.ASCII.GetString(bytes.ToArray());
                }

                if (importTableRva != 0 && importTableSize != 0)
                {
                    try
                    {
                        var descriptorOffset = RvaToOffset(importTableRva);
                        const int descriptorSize = 20;

                        while (true)
                        {
                            fs.Seek(descriptorOffset, SeekOrigin.Begin);
                            var originalFirstThunk = reader.ReadUInt32();
                            var timeDateStamp = reader.ReadUInt32();
                            var forwarderChain = reader.ReadUInt32();
                            var nameRva = reader.ReadUInt32();
                            var firstThunk = reader.ReadUInt32();

                            if (originalFirstThunk == 0 && timeDateStamp == 0 && forwarderChain == 0 &&
                                nameRva == 0 && firstThunk == 0)
                                break;

                            if (nameRva != 0)
                                regularNames.Add(ReadAsciiZ(RvaToOffset(nameRva)));

                            descriptorOffset += descriptorSize;
                        }
                    }
                    catch (InvalidDataException) { }
                }

                if (delayImportRva != 0 && delayImportSize != 0)
                {
                    try
                    {
                        var descriptorOffset = RvaToOffset(delayImportRva);
                        const int descriptorSize = 32;

                        while (true)
                        {
                            fs.Seek(descriptorOffset, SeekOrigin.Begin);
                            var attributes = reader.ReadUInt32();
                            var dllNameRva = reader.ReadUInt32();

                            if (attributes == 0 && dllNameRva == 0)
                                break;

                            if (dllNameRva != 0)
                            {
                                try { delayNames.Add(ReadAsciiZ(RvaToOffset(dllNameRva))); }
                                catch (InvalidDataException) { }
                            }

                            descriptorOffset += descriptorSize;
                        }
                    }
                    catch (InvalidDataException) { }
                }

                return new ImportedDllNames { Regular = regularNames, Delay = delayNames };
            }
        }
    }
}
