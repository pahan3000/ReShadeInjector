using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ReShadeInjector
{
    /// <summary>One line of a preset file. Lines that are not "key=value" (blank lines, comments) are kept as they are.</summary>
    public class PresetLine
    {
        public string Key { get; set; }
        public string Value { get; set; }
        public string Raw { get; set; }
        public bool IsPair => Key != null;

        public string ToText() => IsPair ? Key + "=" + Value : Raw;
    }

    /// <summary>A "[file.fx]" block of a preset. The lines before the first block form a block with an empty name.</summary>
    public class PresetSection
    {
        public string Name { get; set; }
        public List<PresetLine> Lines { get; } = new List<PresetLine>();
    }

    /// <summary>
    /// A ReShade preset (.ini) that can be changed and written back without disturbing anything it does not understand.
    /// The first lines hold "Techniques=" (the effects that are on) and "TechniqueSorting=" (all effects, in run order);
    /// every "[Effect.fx]" block holds that effect's settings.
    /// </summary>
    public class ReshadePresetFile
    {
        public const string TechniquesKey = "Techniques";
        public const string SortingKey = "TechniqueSorting";

        private string newline = "\r\n";

        public List<PresetSection> Sections { get; } = new List<PresetSection>();

        public static ReshadePresetFile Load(string path)
        {
            return Parse(File.ReadAllText(path));
        }

        public static ReshadePresetFile Parse(string text)
        {
            var file = new ReshadePresetFile();
            file.newline = text.Contains("\r\n") ? "\r\n" : "\n";

            var current = new PresetSection { Name = string.Empty };
            file.Sections.Add(current);

            var lines = text.Replace("\r\n", "\n").Split('\n');
            var count = lines.Length;
            // A trailing newline produces one empty last element that is not a real line.
            if (count > 0 && lines[count - 1].Length == 0) count--;

            for (var i = 0; i < count; i++)
            {
                var raw = lines[i];
                var trimmed = raw.Trim();

                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal) && trimmed.Length > 2)
                {
                    current = new PresetSection { Name = trimmed.Substring(1, trimmed.Length - 2) };
                    file.Sections.Add(current);
                    continue;
                }

                var eq = raw.IndexOf('=');
                if (eq > 0 && !trimmed.StartsWith(";", StringComparison.Ordinal) && !trimmed.StartsWith("#", StringComparison.Ordinal))
                    current.Lines.Add(new PresetLine { Key = raw.Substring(0, eq).Trim(), Value = raw.Substring(eq + 1), Raw = raw });
                else
                    current.Lines.Add(new PresetLine { Raw = raw });
            }
            return file;
        }

        public string ToText()
        {
            var sb = new StringBuilder();
            foreach (var section in Sections)
            {
                if (section.Name.Length > 0) sb.Append('[').Append(section.Name).Append(']').Append(newline);
                foreach (var line in section.Lines) sb.Append(line.ToText()).Append(newline);
            }
            return sb.ToString();
        }

        public void Save(string path)
        {
            File.WriteAllText(path, ToText(), new UTF8Encoding(false));
        }

        // ---- Settings ----------------------------------------------------------------------------

        public PresetSection FindSection(string name)
        {
            return Sections.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        public string Get(string section, string key)
        {
            var s = FindSection(section);
            var line = s?.Lines.LastOrDefault(l => l.IsPair && string.Equals(l.Key, key, StringComparison.Ordinal));
            return line?.Value;
        }

        /// <summary>Changes a value (adds the key, and the block, when missing).</summary>
        public void Set(string section, string key, string value)
        {
            var s = FindSection(section);
            if (s == null)
            {
                s = new PresetSection { Name = section };
                Sections.Add(s);
            }

            var line = s.Lines.LastOrDefault(l => l.IsPair && string.Equals(l.Key, key, StringComparison.Ordinal));
            if (line != null) { line.Value = value; return; }

            // New keys go after the last real line of the block, not after trailing blank lines.
            var index = s.Lines.Count;
            while (index > 0 && !s.Lines[index - 1].IsPair && s.Lines[index - 1].Raw.Trim().Length == 0) index--;
            s.Lines.Insert(index, new PresetLine { Key = key, Value = value });
        }

        // ---- Effects (techniques) ------------------------------------------------------------------

        private static List<string> Split(string value)
        {
            return (value ?? string.Empty).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        }

        /// <summary>Effects that are switched on.</summary>
        public List<string> EnabledTechniques => Split(Get(string.Empty, TechniquesKey));

        /// <summary>Every effect the preset knows about, in run order, without repeats.</summary>
        public List<string> AllTechniques()
        {
            var all = Split(Get(string.Empty, SortingKey));
            foreach (var t in EnabledTechniques)
                if (!all.Contains(t, StringComparer.Ordinal)) all.Add(t);
            return all.Distinct(StringComparer.Ordinal).ToList();
        }

        public bool IsEnabled(string technique)
        {
            return EnabledTechniques.Contains(technique, StringComparer.Ordinal);
        }

        public void SetEnabled(string technique, bool enabled)
        {
            var order = AllTechniques();
            if (!order.Contains(technique, StringComparer.Ordinal))
            {
                order.Add(technique);
                Set(string.Empty, SortingKey, string.Join(",", order));
            }

            var on = new HashSet<string>(EnabledTechniques, StringComparer.Ordinal);
            if (enabled) on.Add(technique); else on.Remove(technique);
            Set(string.Empty, TechniquesKey, string.Join(",", order.Where(on.Contains)));
        }

        /// <summary>"Name@File.fx" → ("Name", "File.fx"); an entry without "@" has no file.</summary>
        public static void SplitTechnique(string technique, out string name, out string file)
        {
            var at = technique.LastIndexOf('@');
            if (at < 0) { name = technique; file = null; return; }
            name = technique.Substring(0, at);
            file = technique.Substring(at + 1);
        }
    }
}
