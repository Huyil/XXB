using System.IO;
using XXB.Windows.Storage;

namespace XXB.Desktop.Session;

internal enum YoloModelKind { Fish, WhiteLine, Coastline, Keng }

internal sealed class YoloModelCatalog
{
    private readonly string assetsDirectory;
    private readonly string? userModelsDirectory;

    public YoloModelCatalog(string assetsDirectory, string? userModelsDirectory = null)
    {
        this.assetsDirectory = Path.GetFullPath(assetsDirectory);
        this.userModelsDirectory = userModelsDirectory is null
            ? null
            : Path.GetFullPath(userModelsDirectory);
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

    public string EnsureUserModelDirectory(YoloModelKind kind)
    {
        if (userModelsDirectory is null)
            throw new InvalidOperationException("当前模型目录未配置用户数据位置。");

        var directory = Path.Combine(userModelsDirectory, Folder(kind));
        Directory.CreateDirectory(directory);
        return directory;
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
        if (userModelsDirectory is not null)
            yield return Path.Combine(userModelsDirectory, Folder(kind));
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
