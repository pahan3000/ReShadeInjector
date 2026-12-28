using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Playnite.SDK.Models;

namespace ReShadeInjector
{
    /// <summary>Auto-inject leaves out games with anti-cheat and online games (injecting can get an account banned).</summary>
    internal static class OnlineGameGuard
    {
        private static readonly string[] AntiCheatNames =
        {
            "easyanticheat", "start_protected_game", "battleye", "beclient", "beservice", "eaanticheat",
            "anticheatexpert", "punkbuster", "pnkbstr", "gameguard", "xigncode", "equ8"
        };

        /// <summary>Why the game must not be auto-injected, or null when nothing was found.</summary>
        public static string SkipReason(Game game, string folder)
        {
            if (IsOnline(game)) return "online game";
            if (HasAntiCheat(string.IsNullOrWhiteSpace(game.InstallDirectory) || !Directory.Exists(game.InstallDirectory)
                    ? folder : game.InstallDirectory))
                return "anti-cheat found";
            return null;
        }

        // Goes by what Playnite's metadata says: features such as "Online Co-Op", or MMO genres and tags.
        private static bool IsOnline(Game game)
        {
            var names = new[]
                {
                    game.Features?.Select(x => x.Name),
                    game.Genres?.Select(x => x.Name),
                    game.Tags?.Select(x => x.Name)
                }
                .Where(x => x != null)
                .SelectMany(x => x);
            return names.Any(n => n != null &&
                (n.IndexOf("online", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 n.IndexOf("MMO", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 n.IndexOf("massively", StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private static bool HasAntiCheat(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return false;
            var queue = new Queue<KeyValuePair<string, int>>();
            queue.Enqueue(new KeyValuePair<string, int>(root, 0));
            var visited = 0;
            while (queue.Count > 0 && visited++ < 3000)
            {
                var current = queue.Dequeue();
                try
                {
                    foreach (var entry in new DirectoryInfo(current.Key).EnumerateFileSystemInfos())
                    {
                        if (AntiCheatNames.Any(n => entry.Name.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
                            return true;
                        if (current.Value < 5 && entry is DirectoryInfo)
                            queue.Enqueue(new KeyValuePair<string, int>(entry.FullName, current.Value + 1));
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return false;
        }
    }
}
