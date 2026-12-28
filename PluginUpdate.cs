using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Playnite.SDK;

namespace ReShadeInjector
{
    /// <summary>Update checks against this extension's GitHub releases (same behaviour as Playnite Overlay 3000).</summary>
    internal static class PluginUpdate
    {
        private const string Repo = "pahan3000/ReShadeInjector";
        private const string DisplayName = "ReShade Manager";
        private const string ReleaseUrl = "https://github.com/" + Repo + "/releases/latest";
        internal static readonly string[] Modes = { "Start", "Daily", "Weekly", "Monthly", "Never" };
        private static string dataPath;

        internal static string InstalledVersion
        {
            get
            {
                try
                {
                    var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                    var m = Regex.Match(File.ReadAllText(Path.Combine(dir, "extension.yaml")),
                        @"^\s*Version:\s*([0-9][0-9\.]*)", RegexOptions.Multiline);
                    if (m.Success) return m.Groups[1].Value;
                }
                catch { }
                return Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            }
        }

        // State file lines: mode, last check (UTC ticks), last version a notification was shown for.
        private static string Read(int line, string fallback)
        {
            try
            {
                var lines = File.ReadAllLines(Path.Combine(dataPath, "update-check.txt"));
                return lines.Length > line && lines[line].Length > 0 ? lines[line] : fallback;
            }
            catch { return fallback; }
        }

        private static void Write(int line, string value)
        {
            try
            {
                var lines = new[] { Read(0, "Weekly"), Read(1, "0"), Read(2, "-") };
                lines[line] = value;
                Directory.CreateDirectory(dataPath);
                File.WriteAllLines(Path.Combine(dataPath, "update-check.txt"), lines);
            }
            catch { }
        }

        internal static string Mode
        {
            get { return Read(0, "Weekly"); }
            set { Write(0, value); }
        }

        /// <summary>Blocking. Returns the newer version or null; error is set when the check failed.</summary>
        internal static string Check(out string error)
        {
            error = null;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                var request = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
                request.UserAgent = "ReShadeInjector-UpdateCheck";
                request.Accept = "application/vnd.github+json";
                request.Timeout = 12000;
                string body;
                using (var response = request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream()))
                    body = reader.ReadToEnd();
                var tag = Regex.Match(body, "\"tag_name\"\\s*:\\s*\"v?(\\d+(?:\\.\\d+){1,3})");
                if (!tag.Success) { error = "Could not read the latest version."; return null; }
                Write(1, DateTime.UtcNow.Ticks.ToString());
                return new Version(tag.Groups[1].Value) > new Version(InstalledVersion) ? tag.Groups[1].Value : null;
            }
            catch (WebException ex)
            {
                var http = ex.Response as HttpWebResponse;
                error = http != null && http.StatusCode == HttpStatusCode.NotFound
                    ? "No releases were found yet."
                    : "Could not reach GitHub. Try again later.";
            }
            catch (Exception ex) { error = "Update check failed: " + ex.Message; }
            return null;
        }

        internal static void Open()
        {
            try { Process.Start(new ProcessStartInfo(ReleaseUrl) { UseShellExecute = true }); } catch { }
        }

        internal static void Start(string userDataPath, IPlayniteAPI api)
        {
            dataPath = userDataPath;
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(25));
                var mode = Mode;
                if (mode == "Never") return;
                var days = mode == "Start" ? 0 : mode == "Daily" ? 1 : mode == "Monthly" ? 30 : 7;
                long ticks;
                long.TryParse(Read(1, "0"), out ticks);
                if (DateTime.UtcNow.Ticks - ticks < TimeSpan.FromDays(days).Ticks) return;
                string error;
                var latest = Check(out error);
                if (latest == null || Read(2, "-") == latest) return;
                Write(2, latest);
                api.Notifications.Add(new NotificationMessage("ReShadeInjector-plugin-update",
                    DisplayName + " " + latest + " is available (installed: " + InstalledVersion + "). Click to open the download page.",
                    NotificationType.Info, () => Open()));
            });
        }
    }

    /// <summary>"Extension updates" block on the settings page. Changes apply immediately.</summary>
    public sealed class PluginUpdatePanel : StackPanel
    {
        public PluginUpdatePanel()
        {
            Margin = new Thickness(0, 12, 0, 8);
            Children.Add(new TextBlock { Text = "ReShade Manager " + PluginUpdate.InstalledVersion, Margin = new Thickness(0, 0, 0, 6) });

            var row = new WrapPanel();
            var check = new Button { Content = "Check for extension updates", MinHeight = 34, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 10, 0) };
            var mode = new ComboBox { Width = 140, ItemsSource = PluginUpdate.Modes, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Automatic extension update check" };
            var status = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            row.Children.Add(check);
            row.Children.Add(mode);
            Children.Add(row);
            Children.Add(status);

            Loaded += (s, e) => mode.SelectedItem = PluginUpdate.Mode;
            mode.SelectionChanged += (s, e) =>
            {
                e.Handled = true;
                var value = mode.SelectedItem as string;
                if (value != null) PluginUpdate.Mode = value;
            };
            check.Click += async (s, e) =>
            {
                check.IsEnabled = false;
                status.Text = "Checking for updates…";
                string error = null;
                var latest = await Task.Run(() => PluginUpdate.Check(out error));
                check.IsEnabled = true;
                status.Text = error ?? (latest == null ? "You have the latest version." : "Version " + latest + " is available. Opening the download page…");
                if (latest != null) PluginUpdate.Open();
            };
        }
    }
}
