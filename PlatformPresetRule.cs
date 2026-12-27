using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Playnite.SDK.Models;

namespace ReShadeInjector
{
    /// <summary>
    /// "Games on these platforms use this imported preset." Stored in the global settings.
    /// Platforms are matched by Playnite id first and by name second (so a rule survives a re-imported library).
    /// </summary>
    public class PlatformPresetRule : ObservableObject
    {
        private string preset;
        /// <summary>Name of an imported preset (see the Presets tab).</summary>
        public string Preset
        {
            get => preset;
            set { if (SetValue(ref preset, value)) OnPropertyChanged(nameof(Display)); }
        }

        private List<Guid> platformIds = new List<Guid>();
        public List<Guid> PlatformIds
        {
            get => platformIds;
            set { platformIds = value ?? new List<Guid>(); OnPropertyChanged(nameof(PlatformIds)); }
        }

        private List<string> platformNames = new List<string>();
        public List<string> PlatformNames
        {
            get => platformNames;
            set { platformNames = value ?? new List<string>(); OnPropertyChanged(nameof(PlatformNames)); OnPropertyChanged(nameof(Display)); }
        }

        /// <summary>Text shown in the rule list.</summary>
        [JsonIgnore]
        public string Display
        {
            get
            {
                var names = PlatformNames == null || PlatformNames.Count == 0
                    ? "(no platforms)"
                    : string.Join(", ", PlatformNames.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase));
                return names + "  →  " + (string.IsNullOrEmpty(Preset) ? "(no preset)" : Preset);
            }
        }

        public bool Matches(Game game)
        {
            if (game == null) return false;
            try
            {
                if (game.PlatformIds != null && PlatformIds != null && game.PlatformIds.Any(id => PlatformIds.Contains(id)))
                    return true;
                if (game.Platforms != null && PlatformNames != null)
                    return game.Platforms.Any(p => p != null && PlatformNames.Any(n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase)));
            }
            catch { }
            return false;
        }

        public PlatformPresetRule Clone()
        {
            return new PlatformPresetRule
            {
                Preset = Preset,
                PlatformIds = new List<Guid>(PlatformIds ?? new List<Guid>()),
                PlatformNames = new List<string>(PlatformNames ?? new List<string>())
            };
        }
    }
}
