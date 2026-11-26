using System.Collections.Generic;
using Kil0bitSystemMonitor.Models;
using Xunit;

namespace Kil0bitSystemMonitor.Tests
{
    /// <summary>
    /// Every AppConfig notification triggers a full config-file rewrite and an overlay repaint,
    /// so a setter that fires on an unchanged value turns an idempotent assignment into disk I/O.
    /// These tests pin that behaviour down.
    /// </summary>
    public class AppConfigTests
    {
        private static List<string> Track(AppConfig c)
        {
            var names = new List<string>();
            c.PropertyChanged += (s, e) => names.Add(e.PropertyName ?? "");
            return names;
        }

        [Fact]
        public void A_fresh_install_launches_with_windows()
        {
            // A monitor that has to be started by hand is off exactly when something goes
            // wrong. ConfigService rewrites the Run key from this value on every launch, so it
            // is the only default that matters: an installer-written key would be removed on
            // first start if this were false.
            Assert.True(new AppConfig().LaunchOnStartup);
        }

        [Fact]
        public void Assigning_a_different_bool_notifies()
        {
            var c = new AppConfig();
            var seen = Track(c);

            c.ShowOverlay = !c.ShowOverlay;

            Assert.Contains(nameof(AppConfig.ShowOverlay), seen);
        }

        [Fact]
        public void Assigning_the_same_bool_does_not_notify()
        {
            var c = new AppConfig { ShowOverlay = true };
            var seen = Track(c);

            c.ShowOverlay = true;

            Assert.Empty(seen);
        }

        [Fact]
        public void Assigning_the_same_double_does_not_notify()
        {
            // AlignToTaskbarCenter assigns Y on every WM_SETTINGCHANGE, almost always with the
            // value it already holds. Unguarded, each of those rewrote the whole config file.
            var c = new AppConfig { Y = 1040 };
            var seen = Track(c);

            c.Y = 1040;

            Assert.Empty(seen);
        }

        [Fact]
        public void Assigning_a_different_double_notifies()
        {
            var c = new AppConfig { Y = 1040 };
            var seen = Track(c);

            c.Y = 1041;

            Assert.Contains(nameof(AppConfig.Y), seen);
        }

        [Fact]
        public void Assigning_the_same_string_does_not_notify()
        {
            var c = new AppConfig { NetworkAdapter = "Wi-Fi" };
            var seen = Track(c);

            c.NetworkAdapter = "Wi-Fi";

            Assert.Empty(seen);
        }

        [Fact]
        public void Assigning_the_same_null_string_does_not_notify()
        {
            var c = new AppConfig { NetLabelColorHex = null };
            var seen = Track(c);

            c.NetLabelColorHex = null;

            Assert.Empty(seen);
        }

        [Fact]
        public void Clearing_a_section_override_notifies_once()
        {
            var c = new AppConfig { NetLabelColorHex = "#FF0000" };
            var seen = Track(c);

            c.NetLabelColorHex = null;

            Assert.Equal(new[] { nameof(AppConfig.NetLabelColorHex) }, seen);
        }

        [Fact]
        public void Changing_a_colour_also_notifies_its_derived_property()
        {
            var c = new AppConfig { AccentColorHex = "#FFFFFF" };
            var seen = Track(c);

            c.AccentColorHex = "#FF00FF";

            Assert.Contains(nameof(AppConfig.AccentColorHex), seen);
            Assert.Contains(nameof(AppConfig.AccentColor), seen);
        }

        [Fact]
        public void Reassigning_the_same_colour_notifies_neither_the_hex_nor_the_derived_property()
        {
            var c = new AppConfig { AccentColorHex = "#FF00FF" };
            var seen = Track(c);

            c.AccentColorHex = "#FF00FF";

            Assert.Empty(seen);
        }

        [Fact]
        public void Column_spacing_is_clamped_to_its_supported_range()
        {
            var c = new AppConfig();

            c.ColumnSpacing = 999;
            Assert.Equal(20, c.ColumnSpacing);

            c.ColumnSpacing = -5;
            Assert.Equal(0, c.ColumnSpacing);
        }

        [Fact]
        public void A_clamped_assignment_that_does_not_change_the_value_does_not_notify()
        {
            var c = new AppConfig();
            c.ColumnSpacing = 20;
            var seen = Track(c);

            c.ColumnSpacing = 50; // clamps to 20, which it already is

            Assert.Empty(seen);
        }

        [Fact]
        public void The_Ask_window_size_defaults_to_640_by_720_and_is_clamped_and_NaN_is_the_default()
        {
            var c = new AppConfig();
            Assert.Equal(640, c.AskWidth);
            Assert.Equal(720, c.AskHeight);

            c.AskWidth = 100;
            c.AskHeight = 100;
            Assert.Equal(420, c.AskWidth);
            Assert.Equal(420, c.AskHeight);

            c.AskWidth = 1_000_000;
            c.AskHeight = double.PositiveInfinity;
            Assert.Equal(10_000, c.AskWidth);
            Assert.Equal(10_000, c.AskHeight);

            c.AskWidth = double.NegativeInfinity;
            Assert.Equal(420, c.AskWidth);

            c.AskWidth = 800;
            c.AskHeight = 900;
            c.AskWidth = double.NaN;
            c.AskHeight = double.NaN;
            Assert.Equal(640, c.AskWidth);
            Assert.Equal(720, c.AskHeight);
        }

        [Fact]
        public void The_Ask_window_size_round_trips_and_an_older_config_gets_the_default()
        {
            var back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(
                System.Text.Json.JsonSerializer.Serialize(new AppConfig { AskWidth = 800, AskHeight = 600 }))!;
            Assert.Equal(800, back.AskWidth);
            Assert.Equal(600, back.AskHeight);

            var older = System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{}")!;
            Assert.Equal(640, older.AskWidth);
            Assert.Equal(720, older.AskHeight);
            Assert.Equal(10_000, System.Text.Json.JsonSerializer.Deserialize<AppConfig>("{\"AskWidth\": 99999}")!.AskWidth);
        }

        [Fact]
        public void Setting_the_same_Ask_size_does_not_notify()
        {
            var c = new AppConfig();
            var seen = Track(c);
            c.AskWidth = 640;
            c.AskHeight = 720;
            Assert.Empty(seen);

            c.AskWidth = 700;
            Assert.Equal(new[] { nameof(AppConfig.AskWidth) }, seen);
        }

        [Fact]
        public void Graph_history_seconds_is_clamped()
        {
            var c = new AppConfig();

            c.GraphHistorySeconds = 1;
            Assert.Equal(10, c.GraphHistorySeconds);

            c.GraphHistorySeconds = 10_000;
            Assert.Equal(300, c.GraphHistorySeconds);
        }

        [Fact]
        public void Graphs_are_off_by_default_so_the_overlay_looks_unchanged_after_upgrade()
        {
            var c = new AppConfig();
            Assert.False(c.ShowGraphs);
        }

        [Fact]
        public void Display_style_remains_the_label_width_axis()
        {
            // ShowGraphs is deliberately separate from DisplayStyle so compact labels and graphs
            // can be combined.
            var c = new AppConfig { DisplayStyle = "Compact", ShowGraphs = true };

            Assert.Equal("Compact", c.DisplayStyle);
            Assert.True(c.ShowGraphs);
        }

        [Fact]
        public void New_configs_carry_the_current_schema_version()
        {
            var c = new AppConfig();
            Assert.Equal(AppConfig.CurrentVersion, c.ConfigVersion);
            Assert.Equal("Segoe UI", c.FontFamily);
        }

        [Fact]
        public void Prior_configs_on_tahoma_restore_taskbar_overlay_font_to_segoe_ui_while_custom_fonts_stay()
        {
            var v2Tahoma = new AppConfig { ConfigVersion = 2, FontFamily = "Tahoma" };
            Assert.True(Kil0bitSystemMonitor.Services.ConfigService.MigrateLoadedConfig(v2Tahoma));
            Assert.Equal("Segoe UI", v2Tahoma.FontFamily);
            Assert.Equal(AppConfig.CurrentVersion, v2Tahoma.ConfigVersion);

            var custom = new AppConfig { ConfigVersion = 2, FontFamily = "Consolas" };
            Assert.True(Kil0bitSystemMonitor.Services.ConfigService.MigrateLoadedConfig(custom));
            Assert.Equal("Consolas", custom.FontFamily);
        }

        [Fact]
        public void Hover_panels_default_on()
        {
            var c = new AppConfig();
            Assert.True(c.HoverPanels);
        }

        [Fact]
        public void Avoid_start_menu_default_on()
        {
            // Pre-existing configs lack the field; deserializing must land on true so the
            // overlap fix applies to upgraders without a settings visit.
            var c = new AppConfig();
            Assert.True(c.AvoidStartMenu);
        }

        [Fact]
        public void Stacked_taskbar_defaults_on_so_old_configs_inherit_the_new_look()
        {
            // Configs saved before the field existed deserialize without it and must land on
            // true, which is what makes the iStat layout the default after an upgrade.
            var c = new AppConfig();
            Assert.True(c.StackedTaskbar);

            var seen = Track(c);
            c.StackedTaskbar = false;
            Assert.Contains(nameof(AppConfig.StackedTaskbar), seen);
        }
    }
}
