using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using XXB.Core.Fishing;
using XXB.Desktop;
using XXB.Desktop.Session;
using XXB.Desktop.ViewModels;
using XXB.Windows.Inference;
using XXB.Windows.Storage;

internal static partial class Program
{
    private static void TestYoloModels(Backend benchmarkBackend)
    {
        var testDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var root = Path.GetFullPath(Path.Combine(testDirectory, $"yolo-model-test-{Guid.NewGuid():N}"));
        var assets = Path.Combine(root, "app", "assets");
        var catalog = new YoloModelCatalog(assets);
        // 产品不再内置默认模型名；测试用固定文件名构造资产目录。
        const string FishModel = "fish_n_640.onnx";
        const string LineModel = "baixian_n_960.onnx";
        const string CoastModel = "haiyang_n_960.onnx";
        var store = new PortableStore(root);
        string Put(string folder, string model)
        {
            var directory = Directory.CreateDirectory(Path.Combine(assets, folder));
            var path = Path.Combine(directory.FullName, model);
            File.WriteAllText(path, model);
            return path;
        }

        try
        {
            Check(catalog.List(YoloModelKind.Fish).Length == 0, "missing YOLO directory has no options");
            var customRoot = Path.Combine(root, "custom-assets");
            Directory.CreateDirectory(Path.Combine(customRoot, "haiyang"));
            File.WriteAllText(Path.Combine(customRoot, "haiyang", "海洋0.3_n_960.onnx"), "custom");
            var customCatalog = new YoloModelCatalog(customRoot);
            Check(YoloModelCatalog.Resolve(YoloModelKind.Coastline, CoastModel,
                    customCatalog.List(YoloModelKind.Coastline)) == "海洋0.3_n_960.onnx" &&
                customCatalog.Migrate(YoloModelKind.Coastline, CoastModel) == "海洋0.3_n_960.onnx" &&
                customCatalog.RequirePath(YoloModelKind.Coastline, null) == Path.Combine(customRoot, "haiyang", "海洋0.3_n_960.onnx") &&
                customCatalog.Migrate(YoloModelKind.Coastline, "") == "",
                "a folder without the standard name falls back to the model it contains and leaves an unset model unset");
            var oldFishPath = Put("fish", FishModel);
            Put("fish", "alternate.onnx");
            Put("fish", "notes.txt");
            Directory.CreateDirectory(Path.Combine(assets, "fish", "directory.onnx"));
            Put("baixian", LineModel);
            Put("haiyang", CoastModel);
            var legacyFish = new InferenceOptions(Backend.CPU, 61, "best.onnx");
            var legacyLine = new InferenceOptions(Backend.DirectML, 47, "baixain.onnx");
            var legacyOptions = new FishingOptions { Coastline = new(Model: "haiyang.onnx") };
            var legacyPreset = new FishingPreset(legacyOptions, legacyFish with { Model = "best_640.onnx" }, legacyLine, false);
            var templates = JsonSerializer.SerializeToElement(new
            {
                builtinPresetVersion = 2,
                templates = new[] { new { name = "Migrated", @params = new { csharpPreset = legacyPreset } } }
            });
            const string settingsFile = "config/settings.json";
            store.Write(settingsFile, new { Fish = legacyFish, Line = legacyLine, Fishing = legacyOptions, Templates = templates });

            using var session = new WorkingSession(store, catalog);
            var migrated = store.Read<JsonElement>(settingsFile);
            // 不再有旧名→新名的映射表，找不到的配置统一回落到目录中排序最靠前的模型（alternate.onnx）。
            var migratedFish = legacyFish with { Model = "alternate.onnx" };
            Check(session.GetInference(InferenceTask.Detection) == migratedFish &&
                migrated.GetProperty("Fish").GetProperty("Model").GetString() == "alternate.onnx" &&
                session.GetInference(InferenceTask.LineSegmentation) == legacyLine with { Model = LineModel } &&
                session.FishingOptions.Coastline.Model == CoastModel &&
                session.ReadFishingTemplate("Migrated")?.Detection.Model == "alternate.onnx",
                "old settings and presets migrate to the actual model without changing inference parameters");

            var app = new App();
            app.InitializeComponent();
            var viewModel = new WorkbenchViewModel(session);
            var window = new MainWindow { DataContext = viewModel };
            var source = YoloModelCatalog.Application.RequirePath(YoloModelKind.Fish, "fish-cpu.onnx");
            try
            {
                window.Show();
                viewModel.Navigate.Execute("Fishing");
                viewModel.AutoFind = true;
                viewModel.FishingTab = 2;
                Check(PumpUntil(() => FindVisual<ComboBox>(window, combo => combo.Name == "FishModel") is { IsVisible: true }, 3000),
                    "the fish model picker is reachable from the Fishing page");
                var picker = FindVisual<ComboBox>(window, combo => combo.Name == "FishModel")!;
                var fishBenchmark = FindVisual<Button>(window, button => button.Name == "FishBenchmark");
                Check(fishBenchmark is { IsVisible: true, IsEnabled: true } && IsBelowModel(fishBenchmark, picker),
                    "the fish benchmark button appears immediately below its model");
                Check(picker.Items.Cast<string>().SequenceEqual(["alternate.onnx", FishModel]) &&
                    Equals(picker.SelectedItem, "alternate.onnx"),
                    "the picker includes only files from its corresponding folder, with the migrated model selected");

                Put("fish", "new-model.ONNX");
                picker.IsDropDownOpen = true;
                Check(PumpUntil(() => picker.Items.Contains("new-model.ONNX"), 2000) &&
                    Equals(picker.SelectedItem, "alternate.onnx"),
                    "opening the picker discovers new files and keeps a valid selection");
                picker.IsDropDownOpen = false;
                File.Delete(oldFishPath);
                picker.IsDropDownOpen = true;
                Check(PumpUntil(() => !picker.Items.Contains(FishModel) &&
                        Equals(picker.SelectedItem, "alternate.onnx"), 2000) &&
                    picker.ToolTip is null && fishBenchmark!.IsEnabled,
                    "reopening a folder whose selected model was removed falls back to the remaining model");
                picker.IsDropDownOpen = false;
                picker.SelectedItem = "new-model.ONNX";
                Check(session.GetInference(InferenceTask.Detection).Model == "new-model.ONNX",
                    "the new filename is selectable and persisted");
                Check(viewModel.LineModels.SequenceEqual([LineModel]) &&
                    viewModel.CoastlineModels.SequenceEqual([CoastModel]),
                    "white-line and coastline lists remain isolated");

                File.Copy(source, catalog.RequirePath(YoloModelKind.Fish, "new-model.ONNX"), overwrite: true);
                viewModel.DetectionBackend = benchmarkBackend;
                fishBenchmark!.Command.Execute(null);
                Check(viewModel.FishBenchmarkResult == "测速中…" && !fishBenchmark.IsEnabled,
                    "the benchmark starts without a target and disables repeat clicks");
                viewModel.DetectionBackend = benchmarkBackend == Backend.CPU ? Backend.DirectML : Backend.CPU;
                Check(viewModel.FishBenchmarkResult is null, "a different fish backend does not show the pending run");
                Check(PumpUntil(() => fishBenchmark.IsEnabled, 300000) && viewModel.FishBenchmarkResult is null,
                    "the finished fish benchmark does not appear under another backend");
                viewModel.DetectionBackend = benchmarkBackend;
                Check(IsTiming(viewModel.FishBenchmarkResult),
                    $"the selected fish model and backend report a single elapsed time: {viewModel.FishBenchmarkResult}");
                window.UpdateLayout();
                var fishBenchmarkResult = FindVisual<TextBlock>(window,
                    block => AutomationProperties.GetAutomationId(block) == "FishBenchmarkResult");
                Check(fishBenchmarkResult is { IsVisible: true, TextTrimming: TextTrimming.CharacterEllipsis } &&
                    IsSameRow(fishBenchmark!, fishBenchmarkResult),
                    "the fish benchmark result shares the button row");
                Console.WriteLine($"Fish ({benchmarkBackend}): {viewModel.FishBenchmarkResult}");
                picker.SelectedItem = "alternate.onnx";
                Check(viewModel.FishBenchmarkResult is null, "another model does not inherit the previous timings");

                viewModel.AutoPatrol = true;
                viewModel.LineBackend = Backend.CPU;
                var tabs = FindVisual<TabControl>(window, control => control.Items.Count == 7 &&
                    control.Items[1] is TabItem { Header: "寻路" });
                Check(tabs is not null, "the fishing tabs are reachable");
                tabs!.SelectedIndex = 1;
                Check(PumpUntil(() => FindVisual<ComboBox>(window, combo => combo.Name == "LineModel") is { IsVisible: true }, 3000),
                    "the patrol page shows the white-line model");
                var patrolBenchmark = FindVisual<Button>(window, button => button.Name == "PatrolBenchmark");
                var linePicker = FindVisual<ComboBox>(window, combo => combo.Name == "LineModel")!;
                Check(patrolBenchmark is { IsVisible: true, IsEnabled: true } && IsBelowModel(patrolBenchmark, linePicker),
                    "the patrol benchmark appears directly under the white-line model");
                File.Copy(source, catalog.RequirePath(YoloModelKind.WhiteLine, LineModel), overwrite: true);
                patrolBenchmark!.Command.Execute(null);
                Check(PumpUntil(() => patrolBenchmark.IsEnabled, 60000) && IsTiming(viewModel.PatrolBenchmarkResult),
                    $"the white-line model and patrol backend report a single elapsed time: {viewModel.PatrolBenchmarkResult}");
                window.UpdateLayout();
                var patrolBenchmarkResult = FindVisual<TextBlock>(window,
                    block => AutomationProperties.GetAutomationId(block) == "PatrolBenchmarkResult");
                Check(patrolBenchmarkResult is { IsVisible: true, TextTrimming: TextTrimming.CharacterEllipsis } &&
                    IsSameRow(patrolBenchmark, patrolBenchmarkResult),
                    "the patrol benchmark result shares the button row");
                Console.WriteLine($"White line (CPU): {viewModel.PatrolBenchmarkResult}");
                viewModel.LineBackend = Backend.CUDA;
                Check(viewModel.PatrolBenchmarkResult is null, "changing the patrol backend hides the old result");
                viewModel.LineBackend = Backend.CPU;
                viewModel.PatrolMethodIndex = (int)PatrolMethod.Coastline;
                Check(PumpUntil(() => FindVisual<ComboBox>(window, combo => combo.Name == "CoastModel") is { IsVisible: true }, 3000),
                    "the patrol page shows the coastline model when selected");
                var coastPicker = FindVisual<ComboBox>(window, combo => combo.Name == "CoastModel")!;
                Check(IsBelowModel(patrolBenchmark!, coastPicker), "the same benchmark follows the coastline model");
                Check(viewModel.PatrolBenchmarkResult is null, "the coastline model does not inherit white-line timings");
                patrolBenchmark.Command.Execute(null);
                Check(PumpUntil(() => patrolBenchmark.IsEnabled, 60000) &&
                    viewModel.PatrolBenchmarkResult is { } error && error.StartsWith("测速失败：", StringComparison.Ordinal),
                    $"an invalid coastline model reports a benchmark error: {viewModel.PatrolBenchmarkResult}");

                static bool IsTiming(string? result) =>
                    result is not null && Regex.IsMatch(result, @"\A耗时 [0-9]+\.[0-9]ms\z");

                bool IsBelowModel(Button button, ComboBox model)
                {
                    var gap = button.TranslatePoint(new Point(), window).Y -
                        model.TranslatePoint(new Point(0, model.ActualHeight), window).Y;
                    return gap is >= 0 and <= 12;
                }

                bool IsSameRow(FrameworkElement button, FrameworkElement result)
                {
                    var buttonCenter = button.TranslatePoint(new Point(0, button.ActualHeight / 2), window).Y;
                    var resultCenter = result.TranslatePoint(new Point(0, result.ActualHeight / 2), window).Y;
                    return Math.Abs(buttonCenter - resultCenter) <= 1;
                }
            }
            finally
            {
                window.Close();
            }

            var installedModel = catalog.RequirePath(YoloModelKind.Fish, "new-model.ONNX");
            using (var model = new YoloModel(catalog.RequirePath(YoloModelKind.Fish, "new-model.ONNX"), false)) { }
            File.WriteAllText(installedModel, "invalid replacement");
            try
            {
                using var model = new YoloModel(catalog.RequirePath(YoloModelKind.Fish, "new-model.ONNX"), false);
                throw new InvalidOperationException("The model load must read the current contents of a same-name replacement.");
            }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
            }
            Console.WriteLine("PASS YOLO benchmark, picker refresh, old model migration, and same-name reload");
        }
        finally
        {
            if (string.Equals(Path.GetDirectoryName(root), testDirectory, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
