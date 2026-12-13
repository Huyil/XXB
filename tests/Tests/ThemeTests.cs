using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using XXB.Desktop;
using XXB.Desktop.Controls;
using XXB.Desktop.Session;
using XXB.Desktop.Themes;
using XXB.Desktop.ViewModels;
using XXB.Desktop.Views;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestThemes()
    {
        var root = Path.Combine(AppContext.BaseDirectory, $"theme-test-{Guid.NewGuid():N}");
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        MainWindow? window = null;

        try
        {
            var store = new PortableStore(root);
            using (var session = new WorkingSession(store))
            {
                Check(ThemeManager.Choices.Count == 3, "light, dark and system appearance choices are available");
                Check(session.ThemeModeKey == ThemeManager.DefaultKey, "legacy settings default to light appearance");
                session.SetThemeModeKey("unknown");
                Check(session.ThemeModeKey == ThemeManager.DefaultKey, "unknown appearance keys are ignored");
                session.SetThemeModeKey("dark");

                ThemeManager.ApplyStartupDefault();
                Check(!ThemeManager.IsDark, "startup uses light appearance when legacy settings contain dark mode");
                AccentThemeManager.Apply(session.AccentThemeKey);
                var viewModel = new WorkbenchViewModel(session);
                window = new MainWindow { DataContext = viewModel };
                app.MainWindow = window;
                window.Show();
                window.UpdateLayout();
                viewModel.Navigate.Execute("Settings");
                window.UpdateLayout();

                var modePicker = FindVisual<ComboBox>(window,
                    item => AutomationProperties.GetAutomationId(item) == "ThemeModeSelector");
                var accentPicker = FindVisual<ComboBox>(window,
                    item => AutomationProperties.GetAutomationId(item) == "AccentThemeSelector")
                    ?? throw new Exception("Accent theme selector missing.");
                Check(modePicker is null, "settings hides the appearance selector");

                var windowSurface = window.Template.FindName("Surface", window) as Border
                    ?? throw new Exception("Main window surface missing.");
                var sidebar = FindVisual<Border>(window,
                    item => item.BorderThickness == new Thickness(0, 0, 1, 0))
                    ?? throw new Exception("Main window sidebar surface missing.");
                ThemeManager.Apply("dark");
                window.UpdateLayout();
                Check(ThemeManager.IsDark &&
                    ((SolidColorBrush)app.Resources["Paper"]).Color == Color.FromRgb(28, 30, 36) &&
                    windowSurface.Background is SolidColorBrush surfaceBrush && surfaceBrush.Color == Color.FromRgb(28, 30, 36) &&
                    sidebar.Background is SolidColorBrush sidebarBrush && sidebarBrush.Color == Color.FromRgb(36, 38, 46),
                    "dark mode immediately refreshes the app, window and sidebar surfaces");

                accentPicker.SelectedValue = "ocean";
                window.UpdateLayout();
                var darkOcean = AccentThemeManager.Get("ocean");
                Check(((SolidColorBrush)app.Resources["Accent"]).Color == darkOcean.DarkAccent &&
                    ((SolidColorBrush)app.Resources["Soft"]).Color == darkOcean.DarkSoft,
                    "dark mode retains and adapts the selected accent");

                var darkInk = ((SolidColorBrush)app.Resources["Ink"]).Color;
                var darkMuted = ((SolidColorBrush)app.Resources["Muted"]).Color;
                session.SaveCatalog([
                    new("theme-audit-1", "鲑鱼", "河流"),
                    new("theme-audit-2", "蓝鳃太阳鱼", "湖泊")
                ]);
                var originalContent = window.Content;
                try
                {
                    foreach (var (pageKey, pageName) in new[]
                    {
                        ("RunPage", "Run"),
                        ("FishingPage", "Fishing"),
                        ("RecognitionPage", "Recognition"),
                        ("DebugPage", "Debug"),
                        ("SettingsPage", "Settings")
                    })
                    {
                        window.Content = new ContentControl
                        {
                            Content = viewModel,
                            ContentTemplate = (DataTemplate)app.FindResource(pageKey)
                        };
                        window.UpdateLayout();
                        CheckDarkTextContrast(window, pageName);

                        if (pageKey == "RunPage")
                        {
                            var moduleList = FindVisual<ListBox>(window,
                                item => AutomationProperties.GetName(item) == "模块清单")
                                ?? throw new Exception("Module list missing in dark mode.");
                            var moduleItem = FindVisual<ListBoxItem>(moduleList)
                                ?? throw new Exception("Module item missing in dark mode.");
                            var moduleName = FindVisual<TextBlock>(moduleItem,
                                item => item.FontWeight == FontWeights.SemiBold && !string.IsNullOrWhiteSpace(item.Text))
                                ?? throw new Exception("Module name missing in dark mode.");
                            Check(moduleItem.Foreground is SolidColorBrush itemForeground && itemForeground.Color == darkInk &&
                                moduleName.Foreground is SolidColorBrush nameForeground && nameForeground.Color == darkInk,
                                "module list name uses the dark theme foreground");
                            var startButton = FindVisual<Button>(moduleItem,
                                item => AutomationProperties.GetName(item) == "启动钓鱼")
                                ?? throw new Exception("Module start button missing in dark mode.");
                            var startGlyph = FindVisual<TextBlock>(startButton,
                                item => item.Text == "\uE768")
                                ?? throw new Exception("Module start glyph missing in dark mode.");
                            Check(IsColor(startGlyph.Foreground, ((SolidColorBrush)app.Resources["OnAccent"]).Color),
                                "module action text inherits the dark accent foreground");

                            var targetLabel = FindVisual<Label>(window, item => Equals(item.Content, "目标窗口"))
                                ?? throw new Exception("Window target label missing in dark mode.");
                            Check(IsColor(targetLabel.Foreground, darkInk),
                                "form labels use the dark theme foreground");
                            var targetPicker = FindVisual<ComboBox>(window, item => item.Name == "TargetPicker")
                                ?? throw new Exception("Window target picker missing in dark mode.");
                            var targetArrow = FindVisual<TextBlock>(targetPicker, item => item.Text == "\uE70D")
                                ?? throw new Exception("Window target picker arrow missing in dark mode.");
                            Check(IsColor(targetArrow.Foreground, darkMuted),
                                "standard combo box arrow uses the dark theme muted foreground");
                        }

                        if (pageKey == "DebugPage")
                        {
                            viewModel.DebugTab = 1;
                            window.UpdateLayout();
                            var safeMode = FindVisual<ToggleSwitch>(window,
                                item => AutomationProperties.GetAutomationId(item) == "SafeMode")
                                ?? throw new Exception("Safe mode switch missing in log settings.");
                            Check(IsColor(safeMode.Foreground, darkInk),
                                "safe mode switch text uses the dark theme foreground");
                        }

                        if (pageKey == "FishingPage")
                        {
                            var fishingTabs = FindVisual<SlidingTabControl>(window)
                                ?? throw new Exception("Fishing tabs missing in dark mode.");
                            for (var tab = 0; tab < 6; tab++)
                            {
                                fishingTabs.SelectedIndex = tab;
                                window.UpdateLayout();
                                CheckDarkTextContrast(window, $"Fishing tab {tab}");
                            }
                        }
                    }
                }
                finally
                {
                    window.Content = originalContent;
                    window.UpdateLayout();
                }

                var catalogDialog = new CatalogEntryDialog("", [], [], []) { Owner = window };
                catalogDialog.Show();
                catalogDialog.UpdateLayout();
                CheckDarkTextContrast(catalogDialog, "Catalog dialog");
                var categoryPicker = FindVisual<ComboBox>(catalogDialog,
                    item => AutomationProperties.GetName(item) == "类别")
                    ?? throw new Exception("Catalog category picker missing in dark mode.");
                var categoryArrow = FindVisual<TextBlock>(categoryPicker, item => item.Text == "\uE70D")
                    ?? throw new Exception("Catalog category picker arrow missing in dark mode.");
                Check(IsColor(categoryArrow.Foreground, darkMuted),
                    "catalog combo box arrow uses the dark theme muted foreground");
                catalogDialog.Close();

                var catalogEditor = new CatalogEditor(session) { Owner = window };
                catalogEditor.Show();
                catalogEditor.UpdateLayout();
                CheckDarkTextContrast(catalogEditor, "Catalog editor");
                var categoryName = FindVisual<TextBlock>(catalogEditor, item => item.Text == "河流")
                    ?? throw new Exception("Catalog category name missing in dark mode.");
                var speciesName = FindVisual<TextBlock>(catalogEditor, item => item.Text == "鲑鱼")
                    ?? throw new Exception("Catalog entry name missing in dark mode.");
                Check(IsColor(categoryName.Foreground, darkInk) && IsColor(speciesName.Foreground, darkInk),
                    "catalog list and table text use the dark theme foreground");
                catalogEditor.Close();

                window.UpdateLayout();
                accentPicker = FindVisual<ComboBox>(window,
                    item => AutomationProperties.GetAutomationId(item) == "AccentThemeSelector")
                    ?? throw new Exception("Accent theme selector missing after page audit.");
                ThemeManager.Apply("light");
                window.UpdateLayout();
                Check(!ThemeManager.IsDark &&
                    ((SolidColorBrush)app.Resources["Accent"]).Color == darkOcean.Accent,
                    "light mode restores the light accent variant");

                ThemeManager.Apply("system");
                ThemeManager.ApplySystemPreference(true);
                Check(ThemeManager.IsDark &&
                    ((SolidColorBrush)app.Resources["Accent"]).Color == darkOcean.DarkAccent,
                    "system dark preference immediately updates the palette and accent");
                ThemeManager.ApplySystemPreference(false);
                Check(!ThemeManager.IsDark &&
                    ((SolidColorBrush)app.Resources["Accent"]).Color == darkOcean.Accent,
                    "system light preference immediately restores the light palette");

                Check(session.ThemeModeKey == "dark" && session.AccentThemeKey == "ocean",
                    "legacy appearance and accent values remain independently persisted");
                window.Close();
                window = null;
            }

            using var restored = new WorkingSession(store);
            Check(restored.ThemeModeKey == "dark" && restored.AccentThemeKey == "ocean",
                "appearance and accent restore across sessions");
            var settings = store.Read<JsonElement>("config/settings.json");
            Check(settings.GetProperty("ThemeModeKey").GetString() == "dark" &&
                settings.GetProperty("AccentThemeKey").GetString() == "ocean",
                "both appearance settings are saved in the existing settings file");
        }
        finally
        {
            ThemeManager.StopWatchingSystemTheme();
            window?.Close();
            app.Shutdown();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        Console.WriteLine("PASS hidden appearance selector, light startup, palettes and persistence");
    }

    private static bool IsColor(Brush? brush, Color color) =>
        brush is SolidColorBrush solid && solid.Color == color;

    private static void CheckDarkTextContrast(DependencyObject root, string area)
    {
        foreach (var text in FindVisuals<TextBlock>(root))
        {
            if (text.Foreground is not SolidColorBrush foreground || !IsNearBlack(foreground.Color) ||
                FindOpaqueBackground(text) is not { } background)
                continue;
            Check(ContrastRatio(foreground.Color, background) >= 4.5,
                $"{area} near-black text '{text.Text}' has readable contrast ({foreground.Color} on {background})");
        }
    }

    private static Color? FindOpaqueBackground(DependencyObject element)
    {
        Color? nearestBorderColor = null;
        for (var current = VisualTreeHelper.GetParent(element); current is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Control control &&
                control.Background is SolidColorBrush controlBrush &&
                controlBrush.Color.A == byte.MaxValue)
                return controlBrush.Color;
            if (nearestBorderColor is null && current is Border border &&
                border.Background is SolidColorBrush borderBrush &&
                borderBrush.Color.A == byte.MaxValue)
                nearestBorderColor = borderBrush.Color;
        }
        return nearestBorderColor;
    }

    private static bool IsNearBlack(Color color) =>
        color.R < 48 && color.G < 48 && color.B < 48;

    private static double ContrastRatio(Color first, Color second)
    {
        var firstLuminance = RelativeLuminance(first);
        var secondLuminance = RelativeLuminance(second);
        return (Math.Max(firstLuminance, secondLuminance) + 0.05) /
               (Math.Min(firstLuminance, secondLuminance) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }

    private static IEnumerable<T> FindVisuals<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
            yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in FindVisuals<T>(VisualTreeHelper.GetChild(root, index)))
                yield return child;
    }
}
