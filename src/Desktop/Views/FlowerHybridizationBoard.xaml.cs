using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XXB.Core.Flowers;

namespace XXB.Desktop.Views;

public partial class FlowerHybridizationBoard : UserControl
{
    internal FlowerHybridizationBoardViewModel ViewModel { get; }

    public FlowerHybridizationBoard()
    {
        InitializeComponent();
        ViewModel = new FlowerHybridizationBoardViewModel();
        DataContext = ViewModel;
    }

    private void OnRecipeNodeSelected(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FlowerColorOption color)
            ViewModel.SelectFlower(color);
    }

    private void OnFlowerImageLoaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FlowerColorOption color)
            _ = color.LoadImageAsync();
    }
}

internal sealed class FlowerHybridizationBoardViewModel
{
    private static readonly IReadOnlyDictionary<FlowerColorId, string> ColorHex =
        new Dictionary<FlowerColorId, string>
    {
        [FlowerColorId.White] = "#F5F5EF",
        [FlowerColorId.Yellow] = "#E7C64B",
        [FlowerColorId.Champagne] = "#E6D1A1",
        [FlowerColorId.Teal] = "#4BA2A1",
        [FlowerColorId.Lime] = "#A4C44A",
        [FlowerColorId.DeepViolet] = "#7864A5",
        [FlowerColorId.Pink] = "#D97C9A",
        [FlowerColorId.Blue] = "#5284BE",
        [FlowerColorId.Mauve] = "#8657B0",
        [FlowerColorId.Cream] = "#F0E5C7",
        [FlowerColorId.BlackVelvet] = "#443B49",
        [FlowerColorId.GoldenYellow] = "#EBAE28",
        [FlowerColorId.Red] = "#C84D51",
        [FlowerColorId.Tangerine] = "#E47735",
        [FlowerColorId.Green] = "#6C965F",
        [FlowerColorId.PastelPink] = "#E5A6B6",
        [FlowerColorId.Purple] = "#8056A6",
        [FlowerColorId.Blush] = "#E7B596",
        [FlowerColorId.Russet] = "#A95776",
        [FlowerColorId.Sunset] = "#E17162",
        [FlowerColorId.Orange] = "#E88434",
        [FlowerColorId.Canary] = "#E8D75A",
        [FlowerColorId.Amethyst] = "#8E68B8",
        [FlowerColorId.Coral] = "#E58277",
        [FlowerColorId.SkyBlue] = "#73B7D5",
        [FlowerColorId.RosePink] = "#D77F9E",
        [FlowerColorId.Starlace] = "#C18CDA",
        [FlowerColorId.Fuchsia] = "#B3568E",
        [FlowerColorId.Primrose] = "#D7D66D",
        [FlowerColorId.Twilight] = "#666B8E",
        [FlowerColorId.NightStar] = "#3F4863",
        [FlowerColorId.Saffron] = "#D49A24",
        [FlowerColorId.BlueAndWhite] = "#B3CEE0",
        [FlowerColorId.BabyBlue] = "#3157B6",
        [FlowerColorId.Frostwhite] = "#DCEBF4",
        [FlowerColorId.JadeGold] = "#CDB34F",
        [FlowerColorId.PinkSunset] = "#D991A5"
    };

    private readonly IReadOnlyDictionary<FlowerFamilyId, IReadOnlyList<FlowerColorOption>> colorsByFamily;
    private FlowerColorOption? selectedColor;

    public FlowerHybridizationBoardViewModel()
    {
        var recipes = FlowerHybridizationRules.Recipes;
        var colorsByFamilyAndId = recipes
            .SelectMany(recipe => new[]
            {
                (recipe.Family, Id: recipe.ParentA),
                (recipe.Family, Id: recipe.ParentB),
                (recipe.Family, Id: recipe.Result)
            })
            .Distinct()
            .ToDictionary(
                item => (item.Family, item.Id),
                item => CreateColorOption(item.Family, item.Id));
        colorsByFamily = recipes
            .GroupBy(recipe => recipe.Family)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<FlowerColorOption>)group
                    .SelectMany(recipe => new[] { recipe.ParentA, recipe.ParentB, recipe.Result })
                    .Distinct()
                    .Select(id => colorsByFamilyAndId[(group.Key, id)])
                    .ToArray());
        var familyCards = FlowerCatalog.Families
            .Select(family => CreateFamilyCard(family.Id, recipes, colorsByFamilyAndId))
            .ToArray();
        CategoryGroups = FlowerCatalog.Categories
            .Select(category => new FlowerRecipeCategory(
                category.Name,
                familyCards.Where(card => card.CategoryId == category.Id).ToArray()))
            .Where(category => category.Cards.Count > 0)
            .ToArray();
        FamilyCards = familyCards;
    }

    public IReadOnlyList<FlowerFamilyCard> FamilyCards { get; }
    public IReadOnlyList<FlowerRecipeCategory> CategoryGroups { get; }

    public FlowerColorOption? SelectedColor
    {
        get => selectedColor;
        set
        {
            if (ReferenceEquals(selectedColor, value))
                return;

            selectedColor?.SetSelected(false);
            selectedColor = value;
            selectedColor?.SetSelected(true);
        }
    }

    public void SelectFlower(FlowerColorOption color)
    {
        if (!colorsByFamily.TryGetValue(color.FamilyId, out var familyColors) ||
            !familyColors.Contains(color))
            return;

        SelectedColor = color;
    }

    private static FlowerFamilyCard CreateFamilyCard(
        FlowerFamilyId family,
        IReadOnlyList<FlowerHybridRecipe> recipes,
        IReadOnlyDictionary<(FlowerFamilyId Family, FlowerColorId Id), FlowerColorOption> colors)
    {
        var familyRecipes = recipes
            .Where(recipe => recipe.Family == family)
            .ToArray();
        var recipesByResult = familyRecipes.ToDictionary(recipe => recipe.Result);
        var nodes = new List<FlowerRecipeNode>();
        var connectors = new List<FlowerRecipeConnector>();
        var hybridNodesByResult = new Dictionary<FlowerColorId, FlowerRecipeNode>();
        var baseParentsByResult =
            new Dictionary<FlowerColorId, (FlowerRecipeNode? ParentA, FlowerRecipeNode? ParentB)>();
        var depthByResult = new Dictionary<FlowerColorId, int>();
        var calculatingDepth = new HashSet<FlowerColorId>();
        var leafIndex = 0;

        int GetDepth(FlowerColorId id)
        {
            if (!recipesByResult.TryGetValue(id, out var recipe))
                return 0;

            if (depthByResult.TryGetValue(id, out var depth))
                return depth;

            if (!calculatingDepth.Add(id))
                throw new InvalidOperationException($"Flower recipe cycle detected at '{id}'.");

            depth = Math.Max(GetDepth(recipe.ParentA), GetDepth(recipe.ParentB)) + 1;
            calculatingDepth.Remove(id);
            depthByResult.Add(id, depth);
            return depth;
        }

        var orderedRecipes = familyRecipes
            .Select((recipe, index) => (Recipe: recipe, Index: index, Depth: GetDepth(recipe.Result)))
            .OrderBy(item => item.Depth)
            .ThenBy(item => item.Index)
            .ToArray();

        FlowerRecipeNode? CreateBaseParent(FlowerColorId id)
        {
            if (recipesByResult.ContainsKey(id))
                return null;

            var baseFlower = new FlowerRecipeNode(
                colors[(family, id)],
                0,
                leafIndex++ * FlowerRecipeDiagramLayout.NodeWidth
                    + FlowerRecipeDiagramLayout.NodeWidth / 2);
            nodes.Add(baseFlower);
            return baseFlower;
        }

        double FindAdjacentCenter(
            FlowerRecipeNode anchor,
            int depth,
            FlowerRecipeNode? ignoredNode = null,
            FlowerRecipeNode? resultPartner = null)
        {
            var occupiedNodes = nodes
                .Where(node => node.Depth == depth
                    && !ReferenceEquals(node, anchor)
                    && !ReferenceEquals(node, ignoredNode))
                .ToArray();
            var occupiedResults = resultPartner is null
                ? Array.Empty<FlowerRecipeNode>()
                : nodes.Where(node => node.Depth == depth + 1).ToArray();
            var currentLeft = nodes.Min(node => node.Left);
            var currentRight = nodes.Max(node => node.Left + FlowerRecipeDiagramLayout.NodeWidth);

            return Enumerable.Range(1, nodes.Count + 1)
                .SelectMany(distance => new[]
                {
                    anchor.CenterX - distance * FlowerRecipeDiagramLayout.NodeWidth,
                    anchor.CenterX + distance * FlowerRecipeDiagramLayout.NodeWidth
                })
                .Where(centerX => occupiedNodes.All(node =>
                    Math.Abs(node.CenterX - centerX) >= FlowerRecipeDiagramLayout.NodeWidth))
                .Where(centerX => resultPartner is null || occupiedResults.All(node =>
                    Math.Abs((resultPartner.CenterX + centerX) / 2 - node.CenterX)
                        >= FlowerRecipeDiagramLayout.NodeWidth))
                .OrderBy(centerX => Math.Abs(centerX - anchor.CenterX))
                .ThenBy(centerX =>
                    Math.Max(0, currentLeft - (centerX - FlowerRecipeDiagramLayout.NodeWidth / 2))
                    + Math.Max(0, centerX + FlowerRecipeDiagramLayout.NodeWidth / 2 - currentRight))
                .ThenBy(centerX => centerX)
                .First();
        }

        foreach (var item in orderedRecipes)
        {
            baseParentsByResult.Add(item.Recipe.Result,
                (CreateBaseParent(item.Recipe.ParentA), CreateBaseParent(item.Recipe.ParentB)));
        }

        foreach (var item in orderedRecipes)
        {
            var recipe = item.Recipe;
            var baseParents = baseParentsByResult[recipe.Result];
            var parentAIsHybrid = recipesByResult.ContainsKey(recipe.ParentA);
            var parentBIsHybrid = recipesByResult.ContainsKey(recipe.ParentB);
            var parentA = parentAIsHybrid
                ? hybridNodesByResult[recipe.ParentA]
                : baseParents.ParentA!;
            var parentB = parentBIsHybrid
                ? hybridNodesByResult[recipe.ParentB]
                : baseParents.ParentB!;

            if (parentAIsHybrid != parentBIsHybrid)
            {
                var hybridParent = parentAIsHybrid ? parentA : parentB;
                var baseParent = parentAIsHybrid ? parentB : parentA;
                baseParent.SetPosition(
                    hybridParent.Depth,
                    FindAdjacentCenter(
                        hybridParent,
                        hybridParent.Depth,
                        baseParent,
                        hybridParent));
            }

            if (parentAIsHybrid && parentBIsHybrid && recipe.ParentA == recipe.ParentB)
            {
                parentB = new FlowerRecipeNode(
                    parentA.Color,
                    parentA.Depth,
                    FindAdjacentCenter(parentA, parentA.Depth, resultPartner: parentA),
                    isDisplayCopy: true);
                nodes.Add(parentB);
            }

            var resultNode = new FlowerRecipeNode(
                colors[(family, recipe.Result)],
                item.Depth,
                (parentA.CenterX + parentB.CenterX) / 2);
            hybridNodesByResult.Add(recipe.Result, resultNode);
            nodes.Add(resultNode);
            connectors.Add(new FlowerRecipeConnector(parentA, parentB, resultNode));
        }

        var minLeft = nodes.Min(node => node.Left);
        if (minLeft < 0)
        {
            foreach (var node in nodes)
                node.OffsetX(-minLeft);
        }

        var width = nodes.Max(node => node.Left + FlowerRecipeDiagramLayout.NodeWidth);
        var height = nodes.Max(node => node.Depth) * FlowerRecipeDiagramLayout.LayerSpacing
            + FlowerRecipeDiagramLayout.NodeHeight;
        var diagram = new FlowerRecipeDiagram(nodes, connectors, width, height);
        var familyDefinition = FlowerCatalog.GetFamily(family);
        return new FlowerFamilyCard(
            family,
            familyDefinition.Name,
            familyDefinition.CategoryId,
            diagram);
    }

    private static FlowerColorOption CreateColorOption(FlowerFamilyId family, FlowerColorId id)
    {
        if (!ColorHex.TryGetValue(id, out var hex))
            throw new InvalidOperationException($"No display color is configured for '{id}'.");

        var color = (Color)ColorConverter.ConvertFromString(hex)!;
        var swatch = new SolidColorBrush(color);
        swatch.Freeze();
        var contrast = (0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B) > 150
            ? Colors.Black
            : Colors.White;
        var textBrush = new SolidColorBrush(contrast);
        textBrush.Freeze();
        var icon = FlowerIconCatalog.Resolve(family, id);
        return new FlowerColorOption(
            family,
            id,
            FlowerCatalog.GetColorName(family, id),
            swatch,
            textBrush,
            icon.ImagePath,
            icon.Backplate);
    }
}

internal sealed class FlowerColorOption(
    FlowerFamilyId familyId,
    FlowerColorId colorId,
    string name,
    Brush swatch,
    Brush textBrush,
    string? imagePath,
    Brush backplate) : INotifyPropertyChanged
{
    private bool isSelected;
    private bool imageLoadStarted;
    private ImageSource? image;

    public event PropertyChangedEventHandler? PropertyChanged;
    public FlowerFamilyId FamilyId => familyId;
    public FlowerColorId ColorId => colorId;
    public string Name => name;
    public Brush Swatch => swatch;
    public Brush TextBrush => textBrush;
    public ImageSource? Image => image;
    public Brush Backplate => backplate;
    public Visibility FallbackVisibility => image is null ? Visibility.Visible : Visibility.Collapsed;
    public bool IsSelected => isSelected;

    public async Task LoadImageAsync()
    {
        if (imagePath is null || imageLoadStarted || image is not null)
            return;

        imageLoadStarted = true;
        var decodedImage = await FlowerIconCatalog.LoadImageAsync(imagePath);
        if (decodedImage is null)
            return;

        image = decodedImage;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Image)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FallbackVisibility)));
    }

    public void SetSelected(bool value)
    {
        if (isSelected == value)
            return;
        isSelected = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
    }
}

internal sealed class FlowerFamilyCard(
    FlowerFamilyId familyId,
    string family,
    FlowerCategoryId categoryId,
    FlowerRecipeDiagram diagram)
{
    public FlowerFamilyId FamilyId => familyId;
    public string Family => family;
    public FlowerCategoryId CategoryId => categoryId;
    public FlowerRecipeDiagram Diagram => diagram;
    public double CardWidth => diagram.Width + 18;
}

internal sealed class FlowerRecipeCategory(string name, IReadOnlyList<FlowerFamilyCard> cards)
{
    public string Name => name;
    public IReadOnlyList<FlowerFamilyCard> Cards => cards;
}

internal sealed class FlowerRecipeDiagram(
    IReadOnlyList<FlowerRecipeNode> nodes,
    IReadOnlyList<FlowerRecipeConnector> connectors,
    double width,
    double height)
{
    public IReadOnlyList<FlowerRecipeNode> Nodes => nodes;
    public IReadOnlyList<FlowerRecipeConnector> Connectors => connectors;
    public double Width => width;
    public double Height => height;
}

internal static class FlowerRecipeDiagramLayout
{
    public const double NodeWidth = 48;
    public const double NodeHeight = 52;
    public const double LayerSpacing = 64;
}

internal sealed class FlowerRecipeNode(
    FlowerColorOption color,
    int depth,
    double centerX,
    bool isDisplayCopy = false)
{
    public FlowerColorOption Color => color;
    public int Depth { get; private set; } = depth;
    public double CenterX { get; private set; } = centerX;
    public bool IsDisplayCopy { get; } = isDisplayCopy;
    public double Left => CenterX - FlowerRecipeDiagramLayout.NodeWidth / 2;
    public double Top => Depth * FlowerRecipeDiagramLayout.LayerSpacing;
    public double BottomY => Top + FlowerRecipeDiagramLayout.NodeHeight;

    public void SetPosition(int newDepth, double newCenterX)
    {
        Depth = newDepth;
        CenterX = newCenterX;
    }

    public void OffsetX(double amount) => CenterX += amount;
}

internal sealed class FlowerRecipeConnector(
    FlowerRecipeNode parentA,
    FlowerRecipeNode parentB,
    FlowerRecipeNode result)
{
    public FlowerRecipeNode ParentA => parentA;
    public FlowerRecipeNode ParentB => parentB;
    public FlowerRecipeNode Result => result;
    public double BusY => Math.Max(parentA.BottomY, parentB.BottomY)
        + (result.Top - Math.Max(parentA.BottomY, parentB.BottomY)) / 2;
}

internal static class FlowerIconCatalog
{
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);
    private static readonly ConcurrentDictionary<string, Lazy<Task<ImageSource?>>> ImageCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<FlowerFamilyId, string> FamilySlugs =
        new Dictionary<FlowerFamilyId, string>
        {
            [FlowerFamilyId.Daisy] = "daisy",
            [FlowerFamilyId.MoonRose] = "mooncycle-rose",
            [FlowerFamilyId.Lily] = "lily",
            [FlowerFamilyId.Sunflower] = "sunflower",
            [FlowerFamilyId.KingProtea] = "king-protea",
            [FlowerFamilyId.Amaryllis] = "amaryllis",
            [FlowerFamilyId.Dahlia] = "dwarf-dahlia",
            [FlowerFamilyId.Bellflower] = "bellflower",
            [FlowerFamilyId.Agapanthus] = "agapanthus",
            [FlowerFamilyId.WinterAdonis] = "winter-adonis",
            [FlowerFamilyId.Canna] = "canna",
            [FlowerFamilyId.Portulaca] = "moss-rose",
            [FlowerFamilyId.Violet] = "violet"
        };

    private static readonly IReadOnlyDictionary<FlowerColorId, string> ColorSlugs =
        new Dictionary<FlowerColorId, string>
        {
            [FlowerColorId.White] = "white",
            [FlowerColorId.Yellow] = "yellow",
            [FlowerColorId.Teal] = "teal",
            [FlowerColorId.Champagne] = "champagne",
            [FlowerColorId.Lime] = "lime",
            [FlowerColorId.DeepViolet] = "violet",
            [FlowerColorId.Pink] = "pink",
            [FlowerColorId.Blue] = "blue",
            [FlowerColorId.Mauve] = "mauve",
            [FlowerColorId.Cream] = "cream",
            [FlowerColorId.BlackVelvet] = "black-velvet",
            [FlowerColorId.GoldenYellow] = "golden-yellow",
            [FlowerColorId.Red] = "red",
            [FlowerColorId.Tangerine] = "tangerine",
            [FlowerColorId.Green] = "green",
            [FlowerColorId.PastelPink] = "pastel-pink",
            [FlowerColorId.Purple] = "purple",
            [FlowerColorId.Blush] = "blush",
            [FlowerColorId.Russet] = "russet",
            [FlowerColorId.Sunset] = "sunset",
            [FlowerColorId.Orange] = "orange",
            [FlowerColorId.Canary] = "canary",
            [FlowerColorId.Amethyst] = "amethyst",
            [FlowerColorId.Coral] = "coral",
            [FlowerColorId.SkyBlue] = "sky-blue",
            [FlowerColorId.RosePink] = "rose-pink",
            [FlowerColorId.Starlace] = "starlace",
            [FlowerColorId.Fuchsia] = "fuchsia",
            [FlowerColorId.Primrose] = "primrose",
            [FlowerColorId.Twilight] = "twilight",
            [FlowerColorId.NightStar] = "nightstar",
            [FlowerColorId.Saffron] = "saffron",
            [FlowerColorId.BlueAndWhite] = "blue-and-white",
            [FlowerColorId.BabyBlue] = "baby-blue",
            [FlowerColorId.Frostwhite] = "frostwhite",
            [FlowerColorId.JadeGold] = "jade-gold",
            [FlowerColorId.PinkSunset] = "pink-sunset"
        };

    private static readonly string AssetDirectory =
        Path.Combine(AppContext.BaseDirectory, "assets", "flowers");
    private static readonly IReadOnlyDictionary<string, string> Qualities = LoadQualities();

    public static FlowerIconInfo Resolve(FlowerFamilyId family, FlowerColorId color)
    {
        var fallback = QualityBrush("Common");
        var fileName = GetFileName(family, color);
        if (fileName is null)
            return new FlowerIconInfo(null, fallback);

        var path = Path.Combine(AssetDirectory, fileName);
        if (!Qualities.TryGetValue(fileName, out var quality))
            return new FlowerIconInfo(null, fallback);

        return new FlowerIconInfo(path, QualityBrush(quality));
    }

    public static Task<ImageSource?> LoadImageAsync(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return ImageCache.GetOrAdd(
            fullPath,
            imagePath => new Lazy<Task<ImageSource?>>(
                () => DecodeImageAsync(imagePath),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private static async Task<ImageSource?> DecodeImageAsync(string path)
    {
        try
        {
            await DecodeSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(path, UriKind.Absolute);
                    bitmap.DecodePixelWidth = 64;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return (ImageSource)bitmap;
                }).ConfigureAwait(false);
            }
            finally
            {
                DecodeSlots.Release();
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or FormatException
                or InvalidOperationException
                or NotSupportedException)
        {
            return null;
        }
    }

    public static string? GetFileName(FlowerFamilyId family, FlowerColorId color)
    {
        if (!FamilySlugs.TryGetValue(family, out var familySlug))
            return null;
        if (family == FlowerFamilyId.Violet && color == FlowerColorId.Purple)
            return "violet.webp";
        if (!ColorSlugs.TryGetValue(color, out var colorSlug))
            return null;
        return $"{colorSlug}-{familySlug}.webp";
    }

    private static Brush QualityBrush(string quality)
    {
        var hex = quality switch
        {
            "Uncommon" => "#C6DAF2",
            "Rare" => "#D6C8EA",
            "Stellar" => "#F0D48B",
            _ => "#D8DDE3"
        };
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        brush.Freeze();
        return brush;
    }

    private static IReadOnlyDictionary<string, string> LoadQualities()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AssetDirectory, "manifest.json")));
            return document.RootElement.GetProperty("flowers")
                .EnumerateArray()
                .ToDictionary(
                    item => item.GetProperty("file").GetString()!,
                    item => item.GetProperty("quality").GetString()!,
                    StringComparer.Ordinal);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or InvalidOperationException
                or KeyNotFoundException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }
}

internal sealed record FlowerIconInfo(string? ImagePath, Brush Backplate);
