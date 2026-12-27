using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Playnite.SDK;

namespace ReShadeInjector
{
    /// <summary>
    /// Small dialog to create or edit a "platforms → preset" rule: tick the platforms, pick the preset.
    /// Built in code like the preset editor, so it follows the same theme.
    /// </summary>
    internal static class PlatformPresetDialog
    {
        // Platforms up to the PS2 era (compared with every non-letter/number removed and lower-cased).
        // Only a shortcut for ticking boxes: the user can always change the ticks afterwards.
        private static readonly HashSet<string> RetroPlatforms = new HashSet<string>
        {
            "nes", "nintendoentertainmentsystem", "famicom", "snes", "supernintendoentertainmentsystem", "supernintendo", "superfamicom",
            "nintendo64", "n64", "nintendogamecube", "gamecube", "gc", "nintendogameboy", "gameboy", "nintendogameboycolor", "gameboycolor",
            "nintendogameboyadvance", "gameboyadvance", "gba", "virtualboy", "nintendovirtualboy",
            "sega", "segamastersystem", "mastersystem", "segagenesis", "genesis", "segamegadrive", "megadrive", "segasaturn", "saturn",
            "segadreamcast", "dreamcast", "segagamegear", "gamegear", "segacd", "segamegacd", "sega32x", "32x", "segasg1000", "sg1000",
            "sonyplaystation", "playstation", "playstation1", "psx", "ps1", "psone", "sonyplaystation2", "playstation2", "ps2",
            "microsoftxbox", "xbox", "atari2600", "atari5200", "atari7800", "atarilynx", "atarijaguar", "atarist", "neogeo", "snkneogeo",
            "neogeocd", "neogeopocket", "neogeopocketcolor", "pcengine", "pcenginecd", "nectg16", "turbografx16", "turbografxcd",
            "arcade", "mame", "3do", "3dointeractivemultiplayer", "colecovision", "intellivision", "wonderswan", "wonderswancolor",
            "commodore64", "c64", "amiga", "zxspectrum", "msx", "msx2"
        };

        private static string Normalize(string name)
        {
            return Regex.Replace((name ?? string.Empty).ToLowerInvariant(), "[^a-z0-9]", string.Empty);
        }

        /// <summary>Shows the dialog. Returns the new or changed rule, or null when cancelled. <paramref name="existing"/> is not modified.</summary>
        public static PlatformPresetRule Show(ReShadeInjectorPlugin plugin, PlatformPresetRule existing, IList<string> presetNames)
        {
            var api = plugin.PlayniteApi;
            var platforms = api.Database.Platforms
                .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name))
                .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            if (platforms.Count == 0)
            {
                api.Dialogs.ShowMessage("Your Playnite library has no platforms yet. Add platforms to your games first.", "ReShade Manager");
                return null;
            }

            var window = api.Dialogs.CreateWindow(new WindowCreationOptions { ShowMinimizeButton = false, ShowMaximizeButton = false });
            window.Title = existing == null ? "New platform preset rule" : "Edit platform preset rule";
            window.Width = 460;
            window.Height = 620;
            window.MinWidth = 400;
            window.MinHeight = 420;
            window.ResizeMode = ResizeMode.CanResize;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            AppearancePalette.Apply(window, plugin.Settings.Settings.ThemePreset, plugin.Settings.Settings.GlassEffect);
            window.SetResourceReference(Control.BackgroundProperty, "ReShadeBg");
            try { window.Owner = api.Dialogs.GetCurrentAppWindow(); }
            catch { window.WindowStartupLocation = WindowStartupLocation.CenterScreen; }

            var dock = new DockPanel { Margin = new Thickness(14) };

            // Buttons
            PlatformPresetRule result = null;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var ok = new Button { Content = "OK", MinWidth = 90, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4), IsDefault = true };
            var cancel = new Button { Content = "Cancel", MinWidth = 90, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 4, 10, 4), IsCancel = true };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Bottom);
            dock.Children.Add(buttons);

            // Preset
            var top = new StackPanel();
            var presetLabel = new TextBlock { Text = "Preset for these platforms", Margin = new Thickness(0, 0, 0, 4) };
            presetLabel.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeText");
            var presetBox = new ComboBox { ItemsSource = presetNames, Margin = new Thickness(0, 0, 0, 12) };
            if (existing != null && presetNames.Contains(existing.Preset)) presetBox.SelectedItem = existing.Preset;
            else if (presetNames.Count > 0) presetBox.SelectedIndex = 0;

            var platformLabel = new TextBlock { Text = "Platforms", Margin = new Thickness(0, 0, 0, 4) };
            platformLabel.SetResourceReference(TextBlock.ForegroundProperty, "ReShadeText");
            top.Children.Add(presetLabel);
            top.Children.Add(presetBox);
            top.Children.Add(platformLabel);

            var quick = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var retroButton = new Button { Content = "Tick retro platforms (up to PS2 era)", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 4) };
            var clearButton = new Button { Content = "Clear", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 0, 4) };
            quick.Children.Add(retroButton);
            quick.Children.Add(clearButton);
            top.Children.Add(quick);
            DockPanel.SetDock(top, Dock.Top);
            dock.Children.Add(top);

            // Platform list
            var list = new StackPanel();
            var boxes = new List<KeyValuePair<CheckBox, Playnite.SDK.Models.Platform>>();
            foreach (var p in platforms)
            {
                var ticked = existing != null &&
                             ((existing.PlatformIds != null && existing.PlatformIds.Contains(p.Id)) ||
                              (existing.PlatformNames != null && existing.PlatformNames.Any(n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase))));
                var box = new CheckBox { Content = p.Name, IsChecked = ticked, Margin = new Thickness(2, 3, 2, 3) };
                box.SetResourceReference(Control.ForegroundProperty, "ReShadeText");
                list.Children.Add(box);
                boxes.Add(new KeyValuePair<CheckBox, Playnite.SDK.Models.Platform>(box, p));
            }
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list };
            dock.Children.Add(scroll);

            retroButton.Click += (s, e) =>
            {
                foreach (var pair in boxes)
                    if (RetroPlatforms.Contains(Normalize(pair.Value.Name))) pair.Key.IsChecked = true;
            };
            clearButton.Click += (s, e) => { foreach (var pair in boxes) pair.Key.IsChecked = false; };

            ok.Click += (s, e) =>
            {
                var chosen = boxes.Where(pair => pair.Key.IsChecked == true).Select(pair => pair.Value).ToList();
                var preset = presetBox.SelectedItem as string;
                if (string.IsNullOrEmpty(preset))
                {
                    api.Dialogs.ShowMessage("Pick a preset first. Import presets in the Presets tab if the list is empty.", "ReShade Manager");
                    return;
                }
                if (chosen.Count == 0)
                {
                    api.Dialogs.ShowMessage("Tick at least one platform.", "ReShade Manager");
                    return;
                }
                result = new PlatformPresetRule
                {
                    Preset = preset,
                    PlatformIds = chosen.Select(p => p.Id).ToList(),
                    PlatformNames = chosen.Select(p => p.Name).ToList()
                };
                window.DialogResult = true;
                window.Close();
            };
            cancel.Click += (s, e) => { window.DialogResult = false; window.Close(); };

            window.Content = dock;
            window.ShowDialog();
            return result;
        }
    }
}
