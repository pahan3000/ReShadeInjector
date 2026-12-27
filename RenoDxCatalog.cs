using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace ReShadeInjector.ReShade
{
    /// <summary>One game (or engine-wide mod) from the RenoDX wiki's Mods list.</summary>
    public class RenoDxEntry
    {
        public string Name { get; set; }
        public string Maintainer { get; set; }

        /// <summary>Direct download of the 64-bit add-on, when the wiki has one.</summary>
        public string Url64 { get; set; }

        /// <summary>Direct download of the 32-bit add-on, when the wiki has one.</summary>
        public string Url32 { get; set; }

        /// <summary>Nexus page (not downloadable automatically).</summary>
        public string NexusUrl { get; set; }

        /// <summary>Discussion / thread link on the name cell, if any.</summary>
        public string PageUrl { get; set; }

        /// <summary>True when the wiki marks the mod as working (the construction sign marks "in progress").</summary>
        public bool Working { get; set; }

        public string Note { get; set; }

        /// <summary>Null for a mod made for this game, otherwise the name of the generic engine mod (Unity, Unreal, Source).</summary>
        public string Engine { get; set; }

        /// <summary>Lower-case text of a "(DX11)" / "(Vulkan)" style tag in the name, used to tell variants apart.</summary>
        public string VariantTag { get; set; }

        [JsonIgnore]
        public bool IsGeneric => !string.IsNullOrEmpty(Engine);

        public string UrlFor(GameArchitecture arch)
        {
            if (arch == GameArchitecture.X64) return Url64;
            if (arch == GameArchitecture.X86) return Url32;
            return Url64 ?? Url32;
        }

        public bool HasDownload => !string.IsNullOrEmpty(Url64) || !string.IsNullOrEmpty(Url32);
    }

    public class RenoDxMatch
    {
        public RenoDxEntry Entry { get; set; }

        /// <summary>1.0 = same name, 0.97 = same name apart from edition words, below = fuzzy similarity.</summary>
        public double Score { get; set; }

        /// <summary>True when the match is safe to apply without asking.</summary>
        public bool IsConfident => Score >= RenoDxMatcher.AutoThreshold;

        /// <summary>True when it is close enough to show as "did you mean ...?".</summary>
        public bool IsSuggestion => Score >= RenoDxMatcher.SuggestThreshold && Score < RenoDxMatcher.AutoThreshold;
    }

    /// <summary>Name normalisation and matching between Playnite game names and wiki names.</summary>
    public class RenoDxMatcher
    {
        public const double AutoThreshold = 0.92;
        public const double SuggestThreshold = 0.80;

        private static readonly Dictionary<string, string> Roman = new Dictionary<string, string>
        {
            { "ii", "2" }, { "iii", "3" }, { "iv", "4" }, { "vi", "6" }, { "vii", "7" }, { "viii", "8" },
            { "ix", "9" }, { "xi", "11" }, { "xii", "12" }, { "xiii", "13" }, { "xiv", "14" }, { "xv", "15" },
            { "xvi", "16" }, { "xx", "20" }
        };

        private static readonly Regex Parentheses = new Regex(@"\([^)]*\)|\[[^\]]*\]", RegexOptions.Compiled);
        private static readonly Regex NonAlnum = new Regex(@"[^a-z0-9]+", RegexOptions.Compiled);
        private static readonly Regex EditionWords = new Regex(
            @"\b(?:(?:definitive|complete|ultimate|deluxe|enhanced|gold|legendary|anniversary|special|collectors|standard|game of the year|goty|directors) (?:edition|cut)|directors cut|remastered|remaster|hd)\b",
            RegexOptions.Compiled);

        private sealed class Key
        {
            public string Normalized;
            public string NoEdition;
            public string Numbers;
            public RenoDxEntry Entry;
        }

        private readonly List<Key> keys = new List<Key>();
        private readonly Dictionary<string, List<Key>> exact = new Dictionary<string, List<Key>>();
        private readonly Dictionary<string, List<Key>> edition = new Dictionary<string, List<Key>>();

        public RenoDxMatcher(IEnumerable<RenoDxEntry> entries)
        {
            if (entries == null) return;
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Name)) continue;
                foreach (var name in NameVariants(entry.Name))
                {
                    var normalized = Normalize(name);
                    if (normalized.Length < 2) continue;
                    var key = new Key
                    {
                        Normalized = normalized,
                        NoEdition = StripEdition(normalized),
                        Numbers = NumberTokens(normalized),
                        Entry = entry
                    };
                    keys.Add(key);
                    AddTo(exact, key.Normalized, key);
                    if (key.NoEdition.Length >= 2) AddTo(edition, key.NoEdition, key);
                }
            }
        }

        private static void AddTo(Dictionary<string, List<Key>> map, string text, Key key)
        {
            List<Key> list;
            if (!map.TryGetValue(text, out list))
            {
                list = new List<Key>();
                map[text] = list;
            }
            list.Add(key);
        }

        /// <summary>The wiki sometimes lists two games in one cell ("A & B", "A / B"); each part is matchable.</summary>
        private static IEnumerable<string> NameVariants(string name)
        {
            yield return name;
            foreach (var separator in new[] { " / ", " & " })
            {
                if (name.IndexOf(separator, StringComparison.Ordinal) < 0) continue;
                foreach (var part in name.Split(new[] { separator }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = part.Trim();
                    if (trimmed.Length >= 4 && trimmed.Any(char.IsLetter)) yield return trimmed;
                }
            }
        }

        /// <summary>Lower-case letters and digits only, no trademark signs, no (tags), roman numerals turned into digits.</summary>
        public static string Normalize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;

            var s = name.ToLowerInvariant();
            s = Parentheses.Replace(s, string.Empty);
            s = s.Replace("&", " and ");

            var decomposed = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var c in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (c == '\'' || c == '\u2019' || c == '\u2018' || c == '`' || c == '\u00B4') continue;
                sb.Append(c);
            }

            s = NonAlnum.Replace(sb.ToString(), " ").Trim();
            if (s.StartsWith("the ", StringComparison.Ordinal)) s = s.Substring(4);

            var tokens = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                string digit;
                if (Roman.TryGetValue(tokens[i], out digit)) tokens[i] = digit;
            }
            return string.Join(" ", tokens);
        }

        private static string StripEdition(string normalized)
        {
            var s = EditionWords.Replace(normalized, " ");
            return Regex.Replace(s, @"\s+", " ").Trim();
        }

        private static string NumberTokens(string normalized)
        {
            var numbers = normalized.Split(' ').Where(t => t.Length > 0 && t.All(char.IsDigit)).OrderBy(t => t, StringComparer.Ordinal);
            return string.Join(",", numbers);
        }

        private static double Similarity(string a, string b)
        {
            var max = Math.Max(a.Length, b.Length);
            if (max == 0) return 1.0;
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) previous[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
                }
                var swap = previous; previous = current; current = swap;
            }
            return 1.0 - (double)previous[b.Length] / max;
        }

        /// <summary>
        /// Best catalog entry for a game name. Entries without a download for the game's architecture are skipped
        /// (when the architecture is known). Returns null when nothing is at least a suggestion.
        /// </summary>
        public RenoDxMatch FindBest(string gameName, GameArchitecture arch, ReshadeApiVersion api)
        {
            var normalized = Normalize(gameName);
            if (normalized.Length < 2) return null;

            List<Key> candidates;
            double score = 0;

            if (exact.TryGetValue(normalized, out candidates)) score = 1.0;
            else
            {
                var noEdition = StripEdition(normalized);
                if (noEdition.Length >= 2 && edition.TryGetValue(noEdition, out candidates)) score = 0.97;
            }

            if (candidates != null)
            {
                var picked = Pick(candidates, arch, api);
                if (picked != null) return new RenoDxMatch { Entry = picked.Entry, Score = score };
                // Same name but no download for this architecture: fall through to the fuzzy pass for other names.
            }

            var numbers = NumberTokens(normalized);
            Key best = null;
            double bestScore = 0;
            foreach (var key in keys)
            {
                if (key.Numbers != numbers) continue;
                if (SkipForArch(key.Entry, arch)) continue;
                var longer = Math.Max(key.Normalized.Length, normalized.Length);
                if (Math.Abs(key.Normalized.Length - normalized.Length) > longer * 0.2) continue;
                var s = Similarity(key.Normalized, normalized);
                if (s > bestScore) { bestScore = s; best = key; }
            }

            if (best != null && bestScore >= SuggestThreshold)
                return new RenoDxMatch { Entry = best.Entry, Score = Math.Min(bestScore, 0.96) };
            return null;
        }

        /// <summary>An entry that has downloads, none of them for this architecture, cannot work. Nexus-only entries stay (reported, not downloaded).</summary>
        private static bool SkipForArch(RenoDxEntry entry, GameArchitecture arch)
        {
            return arch != GameArchitecture.Unknown && entry.HasDownload && entry.UrlFor(arch) == null;
        }

        private static Key Pick(List<Key> candidates, GameArchitecture arch, ReshadeApiVersion api)
        {
            Key best = null;
            double bestRank = double.MinValue;
            foreach (var key in candidates)
            {
                if (SkipForArch(key.Entry, arch)) continue;
                double rank = 0;
                if (!key.Entry.IsGeneric) rank += 2;
                if (key.Entry.Working) rank += 1;
                rank += VariantRank(key.Entry.VariantTag, api);
                if (rank > bestRank) { bestRank = rank; best = key; }
            }
            return best;
        }

        /// <summary>A "(Vulkan)" mod is better for a Vulkan game, a "(DX11)" mod for a D3D11 game; unknown tags are neutral.</summary>
        private static double VariantRank(string tag, ReshadeApiVersion api)
        {
            if (string.IsNullOrEmpty(tag) || api == ReshadeApiVersion.Unknown) return 0;

            ReshadeApiVersion tagged = ReshadeApiVersion.Unknown;
            if (tag.IndexOf("vulkan", StringComparison.Ordinal) >= 0) tagged = ReshadeApiVersion.Vulkan;
            else if (tag.IndexOf("dx12", StringComparison.Ordinal) >= 0) tagged = ReshadeApiVersion.D3D12;
            else if (tag.IndexOf("dx11", StringComparison.Ordinal) >= 0) tagged = ReshadeApiVersion.D3D11;
            else if (tag.IndexOf("dx10", StringComparison.Ordinal) >= 0) tagged = ReshadeApiVersion.D3D10;
            else if (tag.IndexOf("dx9", StringComparison.Ordinal) >= 0) tagged = ReshadeApiVersion.D3D9;
            if (tagged == ReshadeApiVersion.Unknown) return 0;

            return tagged == api ? 1.5 : -1.0;
        }
    }

    /// <summary>Turns the RenoDX wiki's Mods page (markdown) into catalog entries.</summary>
    public static class RenoDxWikiParser
    {
        private static readonly Regex AddonLink = new Regex(@"\]\((https?://[^)\s]+?\.addon(?:32|64))\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NexusLink = new Regex(@"\]\((https?://(?:www\.)?nexusmods\.com/[^)\s]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NameLink = new Regex(@"^\[([^\]]+)\]\(([^)]*)\)", RegexOptions.Compiled);
        private static readonly Regex Quoted = new Regex("\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex Tag = new Regex(@"\(([^)]*)\)", RegexOptions.Compiled);
        private static readonly Regex Separator = new Regex(@"^\|\s*:?-", RegexOptions.Compiled);
        private static readonly Regex EngineHeading = new Regex(@"^###\s", RegexOptions.Compiled);

        public static List<RenoDxEntry> Parse(string markdown)
        {
            var result = new List<RenoDxEntry>();
            if (string.IsNullOrEmpty(markdown)) return result;

            var lines = markdown.Replace("\r\n", "\n").Split('\n');
            var mode = "start";
            string engine = null, engine64 = null, engine32 = null;
            var inNameTable = false; // only rows of a table whose header starts with "Name" are games

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];

                if (line.StartsWith("# List", StringComparison.Ordinal)) { mode = "main"; continue; }
                if (line.StartsWith("## Multi-Game", StringComparison.Ordinal)) { mode = "multi"; engine = null; continue; }
                if (line.StartsWith("# Related", StringComparison.Ordinal) || line.StartsWith("# Deprecated", StringComparison.Ordinal))
                {
                    mode = "skip";
                    continue;
                }

                if (mode == "multi" && EngineHeading.IsMatch(line))
                {
                    engine = line.TrimStart('#').Trim();
                    var cut = engine.IndexOf("[!", StringComparison.Ordinal);
                    if (cut >= 0) engine = engine.Substring(0, cut).Trim();
                    engine64 = null;
                    engine32 = null;

                    // The links sit on the heading itself or on the line right below it.
                    var text = line + "\n" + (i + 1 < lines.Length ? lines[i + 1] : string.Empty);
                    foreach (Match m in AddonLink.Matches(text))
                    {
                        var url = m.Groups[1].Value;
                        if (url.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase)) engine64 = url;
                        else engine32 = url;
                    }
                    continue;
                }

                if (mode != "main" && mode != "multi") continue;
                if (!line.TrimStart().StartsWith("|", StringComparison.Ordinal)) { inNameTable = false; continue; }
                if (Separator.IsMatch(line.TrimStart())) continue;

                var cells = SplitCells(line);
                if (cells.Count < 2) continue;
                if (string.Equals(cells[0], "Name", StringComparison.OrdinalIgnoreCase)) { inNameTable = true; continue; }
                if (!inNameTable) continue;

                if (mode == "main" && cells.Count >= 3)
                {
                    var entry = NewEntry(cells[0]);
                    entry.Maintainer = cells[1];
                    foreach (Match m in AddonLink.Matches(cells[2]))
                        SetUrl(entry, m.Groups[1].Value);
                    var nexus = NexusLink.Match(cells[2]);
                    if (nexus.Success) entry.NexusUrl = nexus.Groups[1].Value;
                    var statusCell = cells.Count > 3 ? cells[3] : string.Empty;
                    entry.Working = statusCell.IndexOf("white_check_mark", StringComparison.Ordinal) >= 0;
                    var note = Quoted.Match(statusCell);
                    entry.Note = note.Success ? note.Groups[1].Value : null;
                    if (entry.HasDownload || entry.NexusUrl != null) result.Add(entry);
                }
                else if (mode == "multi" && engine != null && (engine64 != null || engine32 != null))
                {
                    var entry = NewEntry(cells[0]);
                    entry.Engine = engine;
                    entry.Url64 = engine64;
                    entry.Url32 = engine32;
                    entry.Working = cells[1].IndexOf("white_check_mark", StringComparison.Ordinal) >= 0;
                    entry.Note = cells.Count > 2 && cells[2].Length > 0 ? cells[2] : null;
                    result.Add(entry);
                }
            }
            return result;
        }

        private static RenoDxEntry NewEntry(string nameCell)
        {
            var entry = new RenoDxEntry();
            var link = NameLink.Match(nameCell);
            if (link.Success)
            {
                entry.Name = link.Groups[1].Value.Trim();
                var page = link.Groups[2].Value.Trim();
                if (page.StartsWith("http", StringComparison.OrdinalIgnoreCase)) entry.PageUrl = page;
            }
            else
            {
                entry.Name = nameCell.Trim();
            }
            entry.Name = entry.Name.Replace("**", string.Empty).Trim();

            var tag = Tag.Match(entry.Name);
            if (tag.Success) entry.VariantTag = tag.Groups[1].Value.ToLowerInvariant();
            return entry;
        }

        private static void SetUrl(RenoDxEntry entry, string url)
        {
            if (url.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase)) entry.Url64 = url;
            else entry.Url32 = url;
        }

        private static List<string> SplitCells(string line)
        {
            var text = line.Trim();
            if (text.StartsWith("|", StringComparison.Ordinal)) text = text.Substring(1);
            if (text.EndsWith("|", StringComparison.Ordinal)) text = text.Substring(0, text.Length - 1);
            return text.Split('|').Select(c => c.Trim()).ToList();
        }
    }

    /// <summary>Keeps the parsed wiki list on disk so matching works offline and startup does not hit the network every time.</summary>
    public class RenoDxCatalogStore
    {
        public const string WikiUrl = "https://raw.githubusercontent.com/wiki/clshortfuse/renodx/Mods.md";

        private class CacheFile
        {
            public DateTime FetchedUtc { get; set; }
            public List<RenoDxEntry> Entries { get; set; }
        }

        private readonly string cachePath;
        private readonly object sync = new object();
        private List<RenoDxEntry> entries = new List<RenoDxEntry>();
        private RenoDxMatcher matcher = new RenoDxMatcher(null);
        private DateTime fetchedUtc = DateTime.MinValue;

        public RenoDxCatalogStore(string folder)
        {
            cachePath = Path.Combine(folder, "renodx_catalog.json");
            LoadCache();
        }

        public int Count { get { lock (sync) return entries.Count; } }
        public DateTime FetchedUtc { get { lock (sync) return fetchedUtc; } }

        public bool IsStale(TimeSpan maxAge)
        {
            lock (sync) return entries.Count == 0 || DateTime.UtcNow - fetchedUtc > maxAge;
        }

        public RenoDxMatch Match(string gameName, GameArchitecture arch, ReshadeApiVersion api)
        {
            RenoDxMatcher current;
            lock (sync) current = matcher;
            return current.FindBest(gameName, arch, api);
        }

        private void LoadCache()
        {
            try
            {
                if (!File.Exists(cachePath)) return;
                var cache = JsonConvert.DeserializeObject<CacheFile>(File.ReadAllText(cachePath));
                if (cache?.Entries == null || cache.Entries.Count == 0) return;
                Replace(cache.Entries, cache.FetchedUtc);
            }
            catch
            {
                // A damaged cache is simply refetched.
            }
        }

        private void Replace(List<RenoDxEntry> list, DateTime fetched)
        {
            var newMatcher = new RenoDxMatcher(list);
            lock (sync)
            {
                entries = list;
                matcher = newMatcher;
                fetchedUtc = fetched;
            }
        }

        /// <summary>Downloads and parses the wiki list. Blocks; run on a worker thread. False (with an error) keeps the old list.</summary>
        public bool Refresh(out string error)
        {
            error = null;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                string markdown;
                using (var client = new WebClient())
                {
                    client.Encoding = Encoding.UTF8;
                    client.Headers[HttpRequestHeader.UserAgent] = "ReShadeManager";
                    markdown = client.DownloadString(WikiUrl);
                }

                var list = RenoDxWikiParser.Parse(markdown);
                if (list.Count < 50)
                {
                    error = "The RenoDX list looked incomplete (" + list.Count + " games), so the old list was kept.";
                    return false;
                }

                var now = DateTime.UtcNow;
                Replace(list, now);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cachePath));
                    File.WriteAllText(cachePath, JsonConvert.SerializeObject(new CacheFile { FetchedUtc = now, Entries = list }));
                }
                catch
                {
                    // Not being able to cache is not fatal.
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Could not download the RenoDX list: " + ex.Message;
                return false;
            }
        }
    }
}
