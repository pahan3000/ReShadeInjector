using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using ReShadeInjector.ReShade;

namespace ReShadeInjector
{
    public class ReshadeGameConfigStore
    {
        private readonly string filePath;
        private readonly string emulatorApiPath;
        private Dictionary<string, EmulatorApiChoice> emulatorApi;
        private Dictionary<string, ReshadeGameConfig> cache;
        private readonly object sync = new object();

        public ReshadeGameConfigStore(string pluginUserDataPath)
        {
            filePath = Path.Combine(pluginUserDataPath, "reshade_game_configs.json");
            emulatorApiPath = Path.Combine(pluginUserDataPath, "reshade_emulator_api.json");
        }

        private void EnsureLoaded()
        {
            if (cache != null) return;

            try
            {
                cache = File.Exists(filePath)
                    ? JsonConvert.DeserializeObject<Dictionary<string, ReshadeGameConfig>>(File.ReadAllText(filePath))
                      ?? new Dictionary<string, ReshadeGameConfig>()
                    : new Dictionary<string, ReshadeGameConfig>();
            }
            catch
            {
                cache = new Dictionary<string, ReshadeGameConfig>();
            }

            // A separate preset per emulated game is always on now (there is no switch for it any more).
            foreach (var cfg in cache.Values)
                if (cfg != null) cfg.UsePerGamePreset = true;
        }

        public ReshadeGameConfig Load(Guid gameId)
        {
            lock (sync)
            {
                EnsureLoaded();
                return cache.TryGetValue(gameId.ToString(), out var cfg) ? cfg : null;
            }
        }

        /// <summary>Every stored game config (copy of the list, safe to iterate while saving).</summary>
        public List<KeyValuePair<Guid, ReshadeGameConfig>> LoadAll()
        {
            lock (sync)
            {
                EnsureLoaded();
                var all = new List<KeyValuePair<Guid, ReshadeGameConfig>>();
                foreach (var pair in cache)
                {
                    Guid id;
                    if (Guid.TryParse(pair.Key, out id) && pair.Value != null)
                        all.Add(new KeyValuePair<Guid, ReshadeGameConfig>(id, pair.Value));
                }
                return all;
            }
        }

        public void Save(Guid gameId, ReshadeGameConfig config)
        {
            lock (sync)
            {
                EnsureLoaded();
                cache[gameId.ToString()] = config;
                Persist();
            }
        }

        public void Remove(Guid gameId)
        {
            lock (sync)
            {
                EnsureLoaded();
                cache.Remove(gameId.ToString());
                Persist();
            }
        }

        // ---- API / bitness chosen per emulator (keyed by the emulator exe), never per game ----

        public class EmulatorApiChoice
        {
            public ReshadeApiVersion Api { get; set; } = ReshadeApiVersion.Unknown;
            public GameArchitecture Architecture { get; set; } = GameArchitecture.Unknown;
        }

        private void EnsureEmulatorApiLoaded()
        {
            if (emulatorApi != null) return;
            try
            {
                emulatorApi = File.Exists(emulatorApiPath)
                    ? JsonConvert.DeserializeObject<Dictionary<string, EmulatorApiChoice>>(File.ReadAllText(emulatorApiPath))
                      ?? new Dictionary<string, EmulatorApiChoice>()
                    : new Dictionary<string, EmulatorApiChoice>();
            }
            catch { emulatorApi = new Dictionary<string, EmulatorApiChoice>(); }
        }

        /// <summary>The API the user picked for this emulator exe, or null when it is on auto-detect.</summary>
        public EmulatorApiChoice GetEmulatorApi(string exePath)
        {
            var key = ReshadeEmulatorSupport.NormalizePath(exePath);
            if (key == null) return null;
            lock (sync)
            {
                EnsureEmulatorApiLoaded();
                foreach (var pair in emulatorApi)
                    if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) && pair.Value != null && pair.Value.Api != ReshadeApiVersion.Unknown)
                        return pair.Value;
                return null;
            }
        }

        /// <summary>Remembers the choice for the emulator; Unknown clears it (back to auto-detect).</summary>
        public void SetEmulatorApi(string exePath, ReshadeApiVersion api, GameArchitecture arch)
        {
            var key = ReshadeEmulatorSupport.NormalizePath(exePath);
            if (key == null) return;
            lock (sync)
            {
                EnsureEmulatorApiLoaded();
                string existing = null;
                foreach (var k in emulatorApi.Keys)
                    if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) { existing = k; break; }
                if (existing != null) emulatorApi.Remove(existing);
                if (api != ReshadeApiVersion.Unknown)
                    emulatorApi[key] = new EmulatorApiChoice { Api = api, Architecture = arch };
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(emulatorApiPath));
                    File.WriteAllText(emulatorApiPath, JsonConvert.SerializeObject(emulatorApi, Formatting.Indented));
                }
                catch { }
            }
        }

        private void Persist()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath));
            File.WriteAllText(filePath, JsonConvert.SerializeObject(cache, Formatting.Indented));
        }
    }
}
