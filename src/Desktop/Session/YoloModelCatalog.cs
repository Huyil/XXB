using System.IO;
using XXB.Windows.Storage;

namespace XXB.Desktop.Session;

internal enum YoloModelKind { Fish, WhiteLine, Coastline, Keng }

internal sealed class YoloModelCatalog
{
    private readonly string assetsDirectory;
    private readonly string? importedModelsDirectory;

    public YoloModelCatalog(string assetsDirectory, string? importedModelsDirectory = null)
    {
        this.assetsDirectory = Path.GetFullPath(assetsDirectory);
        this.importedModelsDirectory = importedModelsDirectory is null
            ? null
            : Path.GetFullPath(importedModelsDirectory);
    }

    public static YoloModelCatalog Application { get; } = CreateApplication();

    public string[] List(YoloModelKind kind)
    {
        return Directories(kind)
            .SelectMany(ListDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string Import(YoloModelKind kind, string sourcePath)
    {
        if (importedModelsDirectory is null)
            throw new InvalidOperationException("当前模型目录未配置导入位置。");
        if (!string.Equals(Path.GetExtension(sourcePath), ".onnx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 .onnx 格式的 YOLO 模型。");

        var source = Path.GetFullPath(sourcePath);
        if (!File.Exists(source))
            throw new FileNotFoundException("找不到所选模型文件。", source);

        var destinationDirectory = Path.Combine(importedModelsDirectory, Folder(kind));
        Directory.CreateDirectory(destinationDirectory);
        var sourceDirectory = Path.GetDirectoryName(source);
        if (sourceDirectory is not null &&
            string.Equals(Path.GetFullPath(sourceDirectory), destinationDirectory, StringComparison.OrdinalIgnoreCase))
            return Path.GetFileName(source);

        var name = AvailableName(kind, Path.GetFileName(source));
        var destination = Path.Combine(destinationDirectory, name);
        var temporary = Path.Combine(destinationDirectory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, destination);
            return name;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static string? Resolve(YoloModelKind kind, string? configured, IReadOnlyList<string> installed)
    {
        if (installed.Count == 0)
            return null;

        var name = string.IsNullOrEmpty(configured) ? null : Path.GetFileName(configured);
        if (name is not null && Find(installed, name) is { } exact)
            return exact;

        // 没有配置或配置的文件已不存在时，统一使用目录中排序最靠前的模型。
        return First(installed);
    }

    public string Migrate(YoloModelKind kind, string? configured)
    {
        if (string.IsNullOrEmpty(configured))
            return configured ?? "";

        var name = Path.GetFileName(configured);
        var installed = List(kind);
        if (installed.Length == 0)
            return name;
        if (Find(installed, name) is { } exact)
            return exact;
        return Resolve(kind, name, installed) ?? name;
    }

    private static string First(IReadOnlyList<string> installed)
    {
        var first = installed[0];
        for (var index = 1; index < installed.Count; index++)
        {
            if (string.Compare(installed[index], first, StringComparison.OrdinalIgnoreCase) < 0)
                first = installed[index];
        }
        return first;
    }

    public string RequirePath(YoloModelKind kind, string? configured)
    {
        if (Resolve(kind, configured, List(kind)) is { } model)
        {
            foreach (var directory in Directories(kind))
            {
                var path = Path.Combine(directory, model);
                if (File.Exists(path))
                    return path;
            }
        }
        var detail = string.IsNullOrEmpty(configured) ? "" : $"「{configured}」";
        throw new FileNotFoundException($"未找到 YOLO 模型{detail}，请在钓鱼设置中选择可用模型。");
    }

    private static YoloModelCatalog CreateApplication()
    {
        var store = PortableStore.ForApplication();
        return new YoloModelCatalog(Path.Combine(AppContext.BaseDirectory, "assets"),
            Path.Combine(store.DataDirectory, "models"));
    }

    private IEnumerable<string> Directories(YoloModelKind kind)
    {
        yield return Path.Combine(assetsDirectory, Folder(kind));
        if (importedModelsDirectory is not null)
            yield return Path.Combine(importedModelsDirectory, Folder(kind));
    }

    private static string[] ListDirectory(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory)
                .Where(path => string.Equals(Path.GetExtension(path), ".onnx", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName)
                .OfType<string>()
                .ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    private string AvailableName(YoloModelKind kind, string requested)
    {
        var installed = List(kind);
        if (!installed.Contains(requested, StringComparer.OrdinalIgnoreCase))
            return requested;

        var stem = Path.GetFileNameWithoutExtension(requested);
        var extension = Path.GetExtension(requested);
        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{stem} ({suffix}){extension}";
            if (!installed.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                return candidate;
        }
    }

    private static string? Find(IReadOnlyList<string> installed, string? name) =>
        installed.FirstOrDefault(file => string.Equals(file, name, StringComparison.OrdinalIgnoreCase));

    private static string Folder(YoloModelKind kind) => kind switch
    {
        YoloModelKind.Fish => "fish",
        YoloModelKind.WhiteLine => "baixian",
        YoloModelKind.Coastline => "haiyang",
        YoloModelKind.Keng => "keng",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
