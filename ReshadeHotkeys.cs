using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ReShadeInjector.ReShade
{
    /// <summary>The three in-game ReShade hotkeys this extension manages (global defaults and per-game overrides).</summary>
    public class ReshadeHotkeySet
    {
        public string Overlay { get; set; }
        public string Effects { get; set; }
        public string Screenshot { get; set; }
    }

    /// <summary>
    /// ReShade stores a hotkey as "virtualKey,ctrl,shift,alt" in ReShade.ini [INPUT] (Key* entries).
    /// Choices are shown as "36 (Home)"; "auto" leaves the template's default alone, "global" (per game only)
    /// means "use the global setting".
    /// </summary>
    public static class ReshadeHotkeys
    {
        public const string Auto = "auto";
        public const string Global = "global";

        private static readonly string[] KeyChoices =
        {
            "36 (Home)", "45 (Insert)", "35 (End)", "33 (Page Up)", "34 (Page Down)", "46 (Delete)",
            "19 (Pause)", "145 (Scroll Lock)", "44 (Print Screen)", "8 (Backspace)", "192 (` / ~)",
            "112 (F1)", "113 (F2)", "114 (F3)", "115 (F4)", "116 (F5)", "117 (F6)",
            "118 (F7)", "119 (F8)", "120 (F9)", "121 (F10)", "122 (F11)", "123 (F12)",
            "0 (disabled)"
        };

        /// <summary>Choices for the global settings page.</summary>
        public static List<string> GlobalChoices
        {
            get
            {
                var list = new List<string> { Auto };
                list.AddRange(KeyChoices);
                return list;
            }
        }

        /// <summary>Choices for a single game: "global" first.</summary>
        public static List<string> PerGameChoices
        {
            get
            {
                var list = new List<string> { Global };
                list.AddRange(KeyChoices);
                return list;
            }
        }

        /// <summary>"36 (Home)" -> "36"; "auto" / "global" / junk -> that word or "auto".</summary>
        public static string Normalize(string choice)
        {
            if (string.IsNullOrWhiteSpace(choice)) return Auto;
            var text = choice.Trim();
            if (string.Equals(text, Global, StringComparison.OrdinalIgnoreCase)) return Global;
            if (string.Equals(text, Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
            var m = Regex.Match(text, @"^\d+");
            return m.Success ? m.Value : Auto;
        }

        /// <summary>The per-game choice if it names a key, otherwise the global one.</summary>
        public static string Resolve(string perGame, string global)
        {
            var game = Normalize(perGame);
            if (!string.Equals(game, Global, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(game, Auto, StringComparison.OrdinalIgnoreCase))
                return game;
            return Normalize(global);
        }

        /// <summary>Writes the hotkeys into ReShade.ini text. Entries that resolve to "auto" are left untouched.</summary>
        public static string ApplyToIniText(string iniText, ReshadeHotkeySet keys)
        {
            if (string.IsNullOrEmpty(iniText) || keys == null) return iniText;
            iniText = Set(iniText, "KeyOverlay", keys.Overlay);
            iniText = Set(iniText, "KeyEffects", keys.Effects);
            iniText = Set(iniText, "KeyScreenshot", keys.Screenshot);
            return iniText;
        }

        private static string Set(string iniText, string key, string normalized)
        {
            if (string.IsNullOrEmpty(normalized) ||
                string.Equals(normalized, Auto, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, Global, StringComparison.OrdinalIgnoreCase))
                return iniText;
            return ReshadeInjectionService.SetIniValue(iniText, "INPUT", key, normalized + ",0,0,0");
        }

        /// <summary>Reads Key* back out of ReShade.ini as a choice label ("auto" when unknown or not a plain key).</summary>
        public static string ReadChoice(string iniText, string key)
        {
            if (string.IsNullOrEmpty(iniText)) return Auto;
            var inInput = false;
            foreach (var raw in iniText.Replace("\r\n", "\n").Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    inInput = string.Equals(line, "[INPUT]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inInput) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0 || !string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;

                var first = line.Substring(eq + 1).Split(',')[0].Trim();
                foreach (var choice in KeyChoices)
                    if (Normalize(choice) == first) return choice;
                return Auto;
            }
            return Auto;
        }
    }
}
