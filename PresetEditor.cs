using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Playnite.SDK;

namespace ReShadeInjector
{
    /// <summary>
    /// A small editor for a ReShade preset, so values can be changed without starting the game: the effects on the left
    /// (tick to turn on or off), the selected effect's settings on the right with sliders, dropdowns and checkboxes read from
    /// the effect's source (when it is in the shader folder), or plain text boxes when it is not.
    /// </summary>
    internal class PresetEditor
    {
        private sealed class EffectItem
        {
            public string Technique;
            public string Name;
            public string File;
        }

        private readonly ReShadeInjectorPlugin plugin;
        private readonly ReshadePresetFile preset;
        private readonly string path;
        private readonly Dictionary<string, string> fxIndex;
        private readonly Dictionary<string, string> includeIndex;
        private readonly List<string> searchFolders;
        private readonly Dictionary<string, List<ShaderUniform>> uniformCache = new Dictionary<string, List<ShaderUniform>>(StringComparer.OrdinalIgnoreCase);

        private ListBox effectList;
        private StackPanel settingsPanel;
        private TextBox filterBox;
        private TextBlock statusText;
        private bool dirty;
        private bool saved;
        private bool refreshingList;
        private string selectedTechnique;

        private PresetEditor(ReShadeInjectorPlugin plugin, string path, ReshadePresetFile preset,
            Dictionary<string, string> fxIndex, Dictionary<string, string> includeIndex, List<string> searchFolders)
        {
            this.plugin = plugin;
            this.path = path;
            this.preset = preset;
            this.fxIndex = fxIndex;
            this.includeIndex = includeIndex;
            this.searchFolders = searchFolders;
        }

        /// <summary>Opens the editor for a preset file. Returns true when the user saved changes.</summary>
        public static bool Open(ReShadeInjectorPlugin plugin, string path, string title, IEnumerable<string> extraShaderFolders = null)
        {
            var api = plugin.PlayniteApi;
            ReshadePresetFile preset;
            try
            {
                preset = ReshadePresetFile.Load(path);
            }
            catch (Exception ex)
            {
                api.Dialogs.ShowErrorMessage("Couldn't read the preset: " + ex.Message, "ReShade Manager");
                return false;
            }

            // The game's own shader folders first (that is what ReShade shows), then the plugin's shader folder.
            var folders = new List<string>();
            if (extraShaderFolders != null) folders.AddRange(extraShaderFolders.Where(f => !string.IsNullOrWhiteSpace(f)));
            var main = plugin.Settings.Settings.EffectiveShadersFolder();
            if (!string.IsNullOrWhiteSpace(main)) folders.Add(main);
            folders = folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var fx = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fxh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders) IndexFolder(folder, fx, fxh);

            var editor = new PresetEditor(plugin, path, preset, fx, fxh, folders);
            return editor.Show(title);
        }

        /// <summary>Adds the .fx and .fxh files of a folder (and below) to the indexes; the first file with a name wins.</summary>
        private static void IndexFolder(string folder, Dictionary<string, string> fx, Dictionary<string, string> fxh)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file);
                    var name = Path.GetFileName(file);
                    if (string.Equals(ext, ".fx", StringComparison.OrdinalIgnoreCase)) { if (!fx.ContainsKey(name)) fx[name] = file; }
                    else if (string.Equals(ext, ".fxh", StringComparison.OrdinalIgnoreCase)) { if (!fxh.ContainsKey(name)) fxh[name] = file; }
                }
            }
            catch { }
        }

        private bool Show(string title)
        {
            var window = plugin.PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = true
            });
            window.Title = title;
            window.Width = 920;
            window.Height = 680;
            window.MinWidth = 700;
            window.MinHeight = 440;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            AppearancePalette.Apply(window, plugin.Settings.Settings.ThemePreset, plugin.Settings.Settings.GlassEffect);
            window.SetResourceReference(Control.BackgroundProperty, "ReShadeBg");
            try { window.Owner = plugin.PlayniteApi.Dialogs.GetCurrentAppWindow(); }
            catch { window.WindowStartupLocation = WindowStartupLocation.CenterScreen; }

            var dock = new DockPanel { Margin = new Thickness(12) };

            // Bottom bar: status on the left, Save / Cancel on the right.
            var bottom = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(bottom, Dock.Bottom);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var save = new Button { Content = "Save", MinWidth = 90, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Right);
            bottom.Children.Add(buttons);
            statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            statusText.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");
            bottom.Children.Add(statusText);
            dock.Children.Add(bottom);

            // Left: filter + effect list. Right: settings of the selected effect.
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var left = new DockPanel();
            filterBox = new TextBox { Margin = new Thickness(0, 0, 0, 8), ToolTip = "Search effects" };
            DockPanel.SetDock(filterBox, Dock.Top);
            left.Children.Add(filterBox);
            effectList = new ListBox { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            ScrollViewer.SetHorizontalScrollBarVisibility(effectList, ScrollBarVisibility.Disabled);
            left.Children.Add(effectList);
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            settingsPanel = new StackPanel();
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = settingsPanel };
            Grid.SetColumn(scroll, 2);
            grid.Children.Add(scroll);
            dock.Children.Add(grid);

            window.Content = dock;

            filterBox.TextChanged += (s, e) => RefreshEffectList();
            effectList.SelectionChanged += (s, e) =>
            {
                if (refreshingList) return;
                var item = (effectList.SelectedItem as ListBoxItem)?.Tag as EffectItem;
                if (item != null) { selectedTechnique = item.Technique; ShowSettings(item); }
            };

            save.Click += (s, e) => Save(window);
            cancel.Click += (s, e) => window.Close();
            window.Closing += (s, e) =>
            {
                if (!dirty || saved) return;
                var answer = plugin.PlayniteApi.Dialogs.ShowMessage("Close without saving your changes?", "ReShade Manager", MessageBoxButton.YesNo);
                if (answer != MessageBoxResult.Yes) e.Cancel = true;
            };

            RefreshEffectList();
            statusText.Text = fxIndex.Count == 0
                ? "No shader files were found, so settings are shown as plain values."
                : "Use the switch next to an effect to turn it on or off. Changes are written when you press Save.";

            window.ShowDialog();
            return saved;
        }

        private void Save(Window window)
        {
            try
            {
                var inLibrary = string.Equals(Path.GetDirectoryName(path), plugin.Presets.LibraryFolder, StringComparison.OrdinalIgnoreCase);
                var backup = path + ".rsm-backup";
                if (!inLibrary && File.Exists(path) && !File.Exists(backup)) File.Copy(path, backup);

                preset.Save(path);
                saved = true;
                window.Close();
            }
            catch (Exception ex)
            {
                statusText.Text = "Couldn't save (is the game running?): " + ex.Message;
            }
        }

        // ---- Effect list -----------------------------------------------------------------------------

        private void RefreshEffectList()
        {
            refreshingList = true;
            try
            {
                var query = (filterBox.Text ?? string.Empty).Trim();
                var enabled = new HashSet<string>(preset.EnabledTechniques, StringComparer.Ordinal);

                var items = preset.AllTechniques()
                    .Select(t =>
                    {
                        string name, file;
                        ReshadePresetFile.SplitTechnique(t, out name, out file);
                        return new EffectItem { Technique = t, Name = name, File = file };
                    })
                    .Where(i => query.Length == 0 ||
                                i.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (i.File ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                    .OrderByDescending(i => enabled.Contains(i.Technique))
                    .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                effectList.Items.Clear();
                ListBoxItem toSelect = null;
                foreach (var effect in items)
                {
                    var item = new ListBoxItem { Tag = effect, ToolTip = effect.File };

                    // The name selects the row; only the switch on the right turns the effect on or off.
                    var row = new Grid { Margin = new Thickness(2, 3, 2, 3) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var label = new TextBlock { Text = effect.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                    label.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeText");
                    Grid.SetColumn(label, 0);

                    var check = new CheckBox
                    {
                        IsChecked = enabled.Contains(effect.Technique),
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        ToolTip = "Turn this effect on or off"
                    };
                    Grid.SetColumn(check, 1);

                    var technique = effect.Technique;
                    check.Checked += (s, e) => SetEnabled(technique, true);
                    check.Unchecked += (s, e) => SetEnabled(technique, false);

                    row.Children.Add(label);
                    row.Children.Add(check);
                    item.Content = row;
                    effectList.Items.Add(item);
                    if (effect.Technique == selectedTechnique) toSelect = item;
                }

                if (toSelect != null) toSelect.IsSelected = true;
            }
            finally
            {
                refreshingList = false;
            }

            if (selectedTechnique == null || effectList.SelectedItem == null)
            {
                settingsPanel.Children.Clear();
                settingsPanel.Children.Add(Muted("Pick an effect on the left to see its settings."));
            }
        }

        private void SetEnabled(string technique, bool on)
        {
            preset.SetEnabled(technique, on);
            dirty = true;
        }

        // ---- Settings of one effect ----------------------------------------------------------------------

        private TextBlock Muted(string text)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeTextMuted");
            return t;
        }

        private TextBlock Heading(string text, double size)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeText");
            return t;
        }

        private List<ShaderUniform> UniformsFor(string file)
        {
            if (string.IsNullOrEmpty(file)) return new List<ShaderUniform>();
            List<ShaderUniform> cached;
            if (uniformCache.TryGetValue(file, out cached)) return cached;

            var list = new List<ShaderUniform>();
            string fxPath;
            if (fxIndex.TryGetValue(file, out fxPath))
            {
                try { list = ReshadeShaderInfo.Parse(ReshadeShaderInfo.ReadWithIncludes(fxPath, searchFolders, includeIndex)); }
                catch { }
            }
            uniformCache[file] = list;
            return list;
        }

        private void ShowSettings(EffectItem effect)
        {
            settingsPanel.Children.Clear();
            settingsPanel.Children.Add(Heading(effect.Name, 18));
            if (!string.IsNullOrEmpty(effect.File)) settingsPanel.Children.Add(Muted(effect.File));

            if (string.IsNullOrEmpty(effect.File))
            {
                settingsPanel.Children.Add(Muted("This effect has no settings block in the preset."));
                return;
            }

            // The effect's own block, plus variants such as "[File+.fx]" that some effects write.
            var sections = preset.Sections
                .Where(s => s.Name.Length > 0 && string.Equals(s.Name.Replace("+", string.Empty), effect.File, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var primary = sections.FirstOrDefault(s => string.Equals(s.Name, effect.File, StringComparison.OrdinalIgnoreCase))?.Name ?? effect.File;

            var uniforms = UniformsFor(effect.File);
            string sourcePath;
            if (!fxIndex.TryGetValue(effect.File, out sourcePath))
                settingsPanel.Children.Add(Muted("The effect's file was not found in " + searchFolders.Count + " shader folder" +
                    (searchFolders.Count == 1 ? "" : "s") + ", so its sliders and names are not available and the saved values are shown as they are."));
            else if (uniforms.Count == 0)
                settingsPanel.Children.Add(Muted("Found " + sourcePath + ", but its settings could not be read, so the saved values are shown as they are."));
            else
                settingsPanel.Children.Add(Muted("Settings read from " + sourcePath));

            var rows = 0;

            // Settings of one category sit in a collapsible group, like the headers in ReShade's own overlay.
            var groups = new List<List<ShaderUniform>>();
            foreach (var u in uniforms)
            {
                if (groups.Count == 0 || CategoryOf(groups[groups.Count - 1][0]) != CategoryOf(u))
                    groups.Add(new List<ShaderUniform>());
                groups[groups.Count - 1].Add(u);
            }

            foreach (var group in groups)
            {
                var category = CategoryOf(group[0]);
                var host = new StackPanel();
                foreach (var u in group)
                {
                    host.Children.Add(BuildRow(primary, u.Name, u));
                    rows++;
                }

                if (category == null)
                {
                    settingsPanel.Children.Add(host);
                    continue;
                }

                // Closed when the effect asks for it, and for groups that only hold help text.
                var closed = group.Any(x => x.CategoryClosed) || group.All(x => x.IsTextOnly);
                var expander = new Expander { Header = category, IsExpanded = !closed, Content = host, Margin = new Thickness(0, 4, 0, 10) };
                expander.SetResourceReference(Control.ForegroundProperty, "ReShadeText");
                settingsPanel.Children.Add(expander);
            }

            // Keys that are in the preset but that the effect source did not explain (or no source was found).
            var known = new HashSet<string>(uniforms.Select(u => u.Name), StringComparer.Ordinal);
            var extra = new List<KeyValuePair<string, string>>();
            foreach (var section in sections)
                foreach (var line in section.Lines.Where(l => l.IsPair))
                    if (!(section.Name == primary && known.Contains(line.Key)))
                        extra.Add(new KeyValuePair<string, string>(section.Name, line.Key));

            if (extra.Count > 0)
            {
                // Many raw values (curve nodes, internal state) would bury everything else: fold them away.
                var host = new StackPanel();
                foreach (var pair in extra)
                {
                    host.Children.Add(BuildRow(pair.Key, pair.Value, null));
                    rows++;
                }

                var title = uniforms.Count > 0 ? "Other values in the preset" : "Values in the preset";
                if (extra.Count > 12)
                {
                    var expander = new Expander { Header = title + " (" + extra.Count + ")", IsExpanded = false, Content = host, Margin = new Thickness(0, 6, 0, 0) };
                    expander.SetResourceReference(Control.ForegroundProperty, "ReShadeText");
                    settingsPanel.Children.Add(expander);
                }
                else
                {
                    settingsPanel.Children.Add(Heading(title, 14));
                    settingsPanel.Children.Add(host);
                }
            }

            if (rows == 0)
                settingsPanel.Children.Add(Muted("Nothing to change here: the preset has no saved values for this effect."));
        }

        private UIElement BuildRow(string section, string key, ShaderUniform u)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            var current = preset.Get(section, key) ?? (u != null ? u.Default : null) ?? string.Empty;
            Action<string> set = value => { preset.Set(section, key, value); dirty = true; };

            // Help text that an effect hangs on a dummy setting: nothing to edit, just show it.
            if (u != null && u.IsTextOnly)
            {
                var note = !string.IsNullOrWhiteSpace(u.Text) ? u.Text.Trim() : (u.Label ?? string.Empty).Trim();
                if (note.Length > 0) panel.Children.Add(Muted(note));
                else panel.Margin = new Thickness(0);
                return panel;
            }

            // On/off
            if (u != null && u.IsBool)
            {
                var check = new CheckBox
                {
                    Content = u.DisplayName,
                    IsChecked = current == "1" || string.Equals(current, "true", StringComparison.OrdinalIgnoreCase),
                    ToolTip = u.Tooltip
                };
                check.Checked += (s, e) => set("1");
                check.Unchecked += (s, e) => set("0");
                panel.Children.Add(check);
                return panel;
            }

            // A value the effect source did not explain: make the name readable and use a checkbox for obvious on/off keys.
            if (u == null)
            {
                var pretty = Humanize(key);
                if ((current == "0" || current == "1") && IsSwitchKey(key))
                {
                    var flag = new CheckBox { Content = pretty, IsChecked = current == "1", ToolTip = key };
                    flag.Checked += (s, e) => set("1");
                    flag.Unchecked += (s, e) => set("0");
                    panel.Children.Add(flag);
                    return panel;
                }
                panel.Children.Add(Label(pretty, key));
            }
            else
                panel.Children.Add(Label(u.DisplayName, u.Tooltip));

            // Dropdown
            if (u != null && u.Items != null && u.Items.Count > 0 && u.IsInteger)
            {
                var combo = new ComboBox { ItemsSource = u.Items, ToolTip = u.Tooltip };
                int index;
                if (!int.TryParse(current, NumberStyles.Integer, CultureInfo.InvariantCulture, out index)) index = 0;
                combo.SelectedIndex = Math.Max(0, Math.Min(u.Items.Count - 1, index));
                combo.SelectionChanged += (s, e) =>
                {
                    if (combo.SelectedIndex >= 0) set(combo.SelectedIndex.ToString(CultureInfo.InvariantCulture));
                };
                panel.Children.Add(combo);
                return panel;
            }

            // Slider with a number box
            if (u != null && u.IsNumber && u.Min.HasValue && u.Max.HasValue && u.Max.Value > u.Min.Value)
            {
                var integer = u.IsInteger;
                double value;
                if (!double.TryParse(current, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) value = u.Min.Value;

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });

                var slider = new Slider
                {
                    Minimum = u.Min.Value,
                    Maximum = u.Max.Value,
                    Value = Math.Max(u.Min.Value, Math.Min(u.Max.Value, value)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                if (integer) { slider.TickFrequency = 1; slider.IsSnapToTickEnabled = true; }
                else slider.SmallChange = (u.Max.Value - u.Min.Value) / 100.0;

                var box = new TextBox { Text = Format(value, integer) };
                Grid.SetColumn(box, 1);

                var syncing = false;
                slider.ValueChanged += (s, e) =>
                {
                    if (syncing) return;
                    syncing = true;
                    box.Text = Format(slider.Value, integer);
                    set(Format(slider.Value, integer));
                    syncing = false;
                };
                Action commitBox = () =>
                {
                    double typed;
                    if (!double.TryParse(box.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out typed))
                    {
                        box.Text = Format(slider.Value, integer);
                        return;
                    }
                    // A typed value may lie outside the slider's range (ReShade allows that too): keep it as typed.
                    syncing = true;
                    slider.Value = Math.Max(slider.Minimum, Math.Min(slider.Maximum, typed));
                    syncing = false;
                    box.Text = Format(typed, integer);
                    set(Format(typed, integer));
                };
                box.LostFocus += (s, e) => commitBox();
                box.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) commitBox(); };

                row.Children.Add(slider);
                row.Children.Add(box);
                panel.Children.Add(row);
                return panel;
            }

            // Anything else (colors, vectors, unknown keys): the raw value.
            var text = new TextBox { Text = current, ToolTip = u?.Tooltip };
            text.LostFocus += (s, e) =>
            {
                if (text.Text != current) { current = text.Text; set(text.Text); }
            };
            panel.Children.Add(text);
            return panel;
        }

        private static string CategoryOf(ShaderUniform u)
        {
            return string.IsNullOrWhiteSpace(u.Category) ? null : u.Category.Trim();
        }

        private static bool IsSwitchKey(string key)
        {
            var k = key.ToUpperInvariant();
            return k.StartsWith("BYPASS", StringComparison.Ordinal) || k.StartsWith("ENABLE", StringComparison.Ordinal) ||
                   k.StartsWith("USE_", StringComparison.Ordinal) || k.StartsWith("DISABLE", StringComparison.Ordinal) ||
                   k.StartsWith("E_BYPASS", StringComparison.Ordinal);
        }

        /// <summary>"TONECURVE_SHADOWS" → "Tonecurve Shadows".</summary>
        private static string Humanize(string key)
        {
            var words = key.Replace('_', ' ').Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", words.Select(w => w.Length <= 1 ? w : char.ToUpperInvariant(w[0]) + w.Substring(1).ToLowerInvariant()));
        }

        private TextBlock Label(string text, string tooltip)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), ToolTip = tooltip };
            t.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeText");
            return t;
        }

        /// <summary>Numbers are written the way ReShade writes them: six decimals for floats.</summary>
        private static string Format(double value, bool integer)
        {
            return integer
                ? Math.Round(value).ToString("0", CultureInfo.InvariantCulture)
                : value.ToString("0.000000", CultureInfo.InvariantCulture);
        }
    }
}
