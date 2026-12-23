namespace XXB.Core.Flowers;

public enum FlowerFamilyId
{
    Daisy,
    MoonRose,
    Lily,
    Sunflower,
    KingProtea,
    Amaryllis,
    Dahlia,
    Bellflower,
    Agapanthus,
    WinterAdonis,
    Canna,
    Portulaca,
    Violet
}

public enum FlowerColorId
{
    White,
    Yellow,
    Teal,
    Champagne,
    Lime,
    DeepViolet,
    Pink,
    Blue,
    Mauve,
    Cream,
    BlackVelvet,
    GoldenYellow,
    Red,
    Tangerine,
    Green,
    PastelPink,
    Purple,
    Blush,
    Russet,
    Sunset,
    Orange,
    Canary,
    Amethyst,
    Coral,
    SkyBlue,
    RosePink,
    Starlace,
    Fuchsia,
    Primrose,
    Twilight,
    NightStar,
    Saffron,
    BlueAndWhite,
    BabyBlue,
    Frostwhite,
    JadeGold,
    PinkSunset
}

public enum FlowerCategoryId
{
    Permanent,
    Starsea,
    Seasonal
}

public sealed record FlowerFamilyDefinition(
    FlowerFamilyId Id,
    string Name,
    FlowerCategoryId CategoryId);

public sealed record FlowerCategoryDefinition(FlowerCategoryId Id, string Name);

public sealed record FlowerPlant(FlowerFamilyId Family, FlowerColorId Color);

public sealed record FlowerHybridRecipe(
    FlowerFamilyId Family,
    FlowerColorId ParentA,
    FlowerColorId ParentB,
    FlowerColorId Result);

public static class FlowerCatalog
{
    private static readonly IReadOnlyList<FlowerFamilyDefinition> families =
        Array.AsReadOnly<FlowerFamilyDefinition>(
        [
            new(FlowerFamilyId.Daisy, "雏菊", FlowerCategoryId.Permanent),
            new(FlowerFamilyId.MoonRose, "月季", FlowerCategoryId.Permanent),
            new(FlowerFamilyId.Lily, "百合", FlowerCategoryId.Permanent),
            new(FlowerFamilyId.Sunflower, "向日葵", FlowerCategoryId.Permanent),
            new(FlowerFamilyId.KingProtea, "帝王花", FlowerCategoryId.Permanent),
            new(FlowerFamilyId.Amaryllis, "朱顶红", FlowerCategoryId.Permanent),
            new(FlowerFamilyId.Dahlia, "小丽花", FlowerCategoryId.Starsea),
            new(FlowerFamilyId.Bellflower, "风铃草", FlowerCategoryId.Starsea),
            new(FlowerFamilyId.Agapanthus, "百子莲", FlowerCategoryId.Starsea),
            new(FlowerFamilyId.WinterAdonis, "冰凌花", FlowerCategoryId.Seasonal),
            new(FlowerFamilyId.Canna, "美人蕉", FlowerCategoryId.Starsea),
            new(FlowerFamilyId.Portulaca, "马齿苋", FlowerCategoryId.Starsea),
            new(FlowerFamilyId.Violet, "紫罗兰", FlowerCategoryId.Starsea)
        ]);

    private static readonly IReadOnlyList<FlowerCategoryDefinition> categories =
        Array.AsReadOnly<FlowerCategoryDefinition>(
        [
            new(FlowerCategoryId.Permanent, "常驻花卉"),
            new(FlowerCategoryId.Starsea, "星海花种"),
            new(FlowerCategoryId.Seasonal, "赛季限定")
        ]);

    private static readonly IReadOnlyDictionary<FlowerFamilyId, FlowerFamilyDefinition> familiesById =
        families.ToDictionary(family => family.Id);

    private static readonly IReadOnlyDictionary<FlowerFamilyId, IReadOnlyDictionary<FlowerColorId, string>>
        familyColorNames = new Dictionary<FlowerFamilyId, IReadOnlyDictionary<FlowerColorId, string>>
        {
            [FlowerFamilyId.Bellflower] = new Dictionary<FlowerColorId, string>
            {
                [FlowerColorId.Coral] = "浅粉",
                [FlowerColorId.SkyBlue] = "淡蓝",
                [FlowerColorId.RosePink] = "绯粉",
                [FlowerColorId.Starlace] = "星漫"
            },
            [FlowerFamilyId.Amaryllis] = new Dictionary<FlowerColorId, string>
            {
                [FlowerColorId.Orange] = "橘"
            },
            [FlowerFamilyId.WinterAdonis] = new Dictionary<FlowerColorId, string>
            {
                [FlowerColorId.SkyBlue] = "浅蓝"
            },
            [FlowerFamilyId.Agapanthus] = new Dictionary<FlowerColorId, string>
            {
                [FlowerColorId.BabyBlue] = "摇篮"
            },
            [FlowerFamilyId.Violet] = new Dictionary<FlowerColorId, string>
            {
                [FlowerColorId.Fuchsia] = "嫣红",
                [FlowerColorId.Primrose] = "鹅黄",
                [FlowerColorId.Twilight] = "嫣夜"
            }
        };

    private static readonly IReadOnlyDictionary<FlowerColorId, string> colorNames =
        new Dictionary<FlowerColorId, string>
        {
            [FlowerColorId.White] = "白",
            [FlowerColorId.Yellow] = "黄",
            [FlowerColorId.Teal] = "青",
            [FlowerColorId.Champagne] = "香槟",
            [FlowerColorId.Lime] = "青夏",
            [FlowerColorId.DeepViolet] = "堇紫",
            [FlowerColorId.Pink] = "粉",
            [FlowerColorId.Blue] = "蓝",
            [FlowerColorId.Mauve] = "紫霞",
            [FlowerColorId.Cream] = "奶黄",
            [FlowerColorId.BlackVelvet] = "黑绒",
            [FlowerColorId.GoldenYellow] = "灿黄",
            [FlowerColorId.Red] = "红",
            [FlowerColorId.Tangerine] = "炽橙",
            [FlowerColorId.Green] = "绿",
            [FlowerColorId.PastelPink] = "淡粉",
            [FlowerColorId.Purple] = "紫",
            [FlowerColorId.Blush] = "奶桃",
            [FlowerColorId.Russet] = "瑰茶",
            [FlowerColorId.Sunset] = "炽霞",
            [FlowerColorId.Orange] = "橙",
            [FlowerColorId.Canary] = "雀黄",
            [FlowerColorId.Amethyst] = "嫣紫",
            [FlowerColorId.Coral] = "浅粉",
            [FlowerColorId.SkyBlue] = "淡蓝",
            [FlowerColorId.RosePink] = "绯粉",
            [FlowerColorId.Starlace] = "星漫",
            [FlowerColorId.Fuchsia] = "嫣红",
            [FlowerColorId.Primrose] = "鹅黄",
            [FlowerColorId.Twilight] = "嫣夜",
            [FlowerColorId.NightStar] = "星什",
            [FlowerColorId.Saffron] = "炽金",
            [FlowerColorId.BlueAndWhite] = "蓝白",
            [FlowerColorId.BabyBlue] = "宝蓝",
            [FlowerColorId.Frostwhite] = "寒霜",
            [FlowerColorId.JadeGold] = "玉金",
            [FlowerColorId.PinkSunset] = "霞粉"
        };

    public static IReadOnlyList<FlowerFamilyDefinition> Families => families;
    public static IReadOnlyList<FlowerCategoryDefinition> Categories => categories;

    public static FlowerFamilyDefinition GetFamily(FlowerFamilyId id) => familiesById[id];

    public static string GetColorName(FlowerFamilyId family, FlowerColorId color) =>
        familyColorNames.TryGetValue(family, out var names) && names.TryGetValue(color, out var name)
            ? name
            : colorNames[color];
}

public static class FlowerHybridizationRules
{
    private static readonly IReadOnlyList<FlowerHybridRecipe> recipes = Array.AsReadOnly<FlowerHybridRecipe>(
    [
        new(FlowerFamilyId.Daisy, FlowerColorId.White, FlowerColorId.Yellow, FlowerColorId.Champagne),
        new(FlowerFamilyId.Daisy, FlowerColorId.Teal, FlowerColorId.Teal, FlowerColorId.Lime),
        new(FlowerFamilyId.Daisy, FlowerColorId.Champagne, FlowerColorId.Lime, FlowerColorId.DeepViolet),
        new(FlowerFamilyId.MoonRose, FlowerColorId.Pink, FlowerColorId.Blue, FlowerColorId.Mauve),
        new(FlowerFamilyId.MoonRose, FlowerColorId.Teal, FlowerColorId.Teal, FlowerColorId.Cream),
        new(FlowerFamilyId.MoonRose, FlowerColorId.Mauve, FlowerColorId.Mauve, FlowerColorId.BlackVelvet),
        new(FlowerFamilyId.Lily, FlowerColorId.Yellow, FlowerColorId.White, FlowerColorId.GoldenYellow),
        new(FlowerFamilyId.Lily, FlowerColorId.Teal, FlowerColorId.Teal, FlowerColorId.Mauve),
        new(FlowerFamilyId.Lily, FlowerColorId.Mauve, FlowerColorId.Mauve, FlowerColorId.BlackVelvet),
        new(FlowerFamilyId.Sunflower, FlowerColorId.Yellow, FlowerColorId.Red, FlowerColorId.Tangerine),
        new(FlowerFamilyId.Sunflower, FlowerColorId.Green, FlowerColorId.Green, FlowerColorId.Cream),
        new(FlowerFamilyId.Sunflower, FlowerColorId.Tangerine, FlowerColorId.Cream, FlowerColorId.PastelPink),
        new(FlowerFamilyId.KingProtea, FlowerColorId.Purple, FlowerColorId.White, FlowerColorId.Blush),
        new(FlowerFamilyId.KingProtea, FlowerColorId.Red, FlowerColorId.Red, FlowerColorId.Russet),
        new(FlowerFamilyId.KingProtea, FlowerColorId.Russet, FlowerColorId.Russet, FlowerColorId.Sunset),
        new(FlowerFamilyId.Amaryllis, FlowerColorId.Red, FlowerColorId.White, FlowerColorId.Blush),
        new(FlowerFamilyId.Amaryllis, FlowerColorId.Orange, FlowerColorId.Orange, FlowerColorId.Canary),
        new(FlowerFamilyId.Amaryllis, FlowerColorId.Canary, FlowerColorId.Canary, FlowerColorId.Lime),
        new(FlowerFamilyId.Dahlia, FlowerColorId.Yellow, FlowerColorId.Teal, FlowerColorId.Cream),
        new(FlowerFamilyId.Dahlia, FlowerColorId.Yellow, FlowerColorId.Orange, FlowerColorId.PastelPink),
        new(FlowerFamilyId.Dahlia, FlowerColorId.Cream, FlowerColorId.PastelPink, FlowerColorId.Blush),
        new(FlowerFamilyId.Dahlia, FlowerColorId.PastelPink, FlowerColorId.PastelPink, FlowerColorId.Amethyst),
        new(FlowerFamilyId.Bellflower, FlowerColorId.White, FlowerColorId.White, FlowerColorId.Coral),
        new(FlowerFamilyId.Bellflower, FlowerColorId.Yellow, FlowerColorId.Teal, FlowerColorId.SkyBlue),
        new(FlowerFamilyId.Bellflower, FlowerColorId.Yellow, FlowerColorId.Coral, FlowerColorId.RosePink),
        new(FlowerFamilyId.Bellflower, FlowerColorId.RosePink, FlowerColorId.SkyBlue, FlowerColorId.Starlace),
        new(FlowerFamilyId.Violet, FlowerColorId.Purple, FlowerColorId.Pink, FlowerColorId.Fuchsia),
        new(FlowerFamilyId.Violet, FlowerColorId.Pink, FlowerColorId.Teal, FlowerColorId.Primrose),
        new(FlowerFamilyId.Violet, FlowerColorId.Purple, FlowerColorId.Fuchsia, FlowerColorId.Twilight),
        new(FlowerFamilyId.Violet, FlowerColorId.Twilight, FlowerColorId.Twilight, FlowerColorId.BlackVelvet),
        new(FlowerFamilyId.Violet, FlowerColorId.Primrose, FlowerColorId.Twilight, FlowerColorId.NightStar),
        new(FlowerFamilyId.Canna, FlowerColorId.Red, FlowerColorId.Orange, FlowerColorId.Blush),
        new(FlowerFamilyId.Canna, FlowerColorId.Yellow, FlowerColorId.Yellow, FlowerColorId.Saffron),
        new(FlowerFamilyId.Canna, FlowerColorId.Saffron, FlowerColorId.Saffron, FlowerColorId.JadeGold),
        new(FlowerFamilyId.Canna, FlowerColorId.Blush, FlowerColorId.JadeGold, FlowerColorId.Champagne),
        new(FlowerFamilyId.Portulaca, FlowerColorId.Purple, FlowerColorId.White, FlowerColorId.Fuchsia),
        new(FlowerFamilyId.Portulaca, FlowerColorId.Purple, FlowerColorId.Yellow, FlowerColorId.Tangerine),
        new(FlowerFamilyId.Portulaca, FlowerColorId.White, FlowerColorId.Fuchsia, FlowerColorId.Blush),
        new(FlowerFamilyId.Portulaca, FlowerColorId.Yellow, FlowerColorId.Blush, FlowerColorId.Sunset),
        new(FlowerFamilyId.Portulaca, FlowerColorId.Blush, FlowerColorId.Blush, FlowerColorId.PinkSunset),
        new(FlowerFamilyId.Agapanthus, FlowerColorId.Blue, FlowerColorId.White, FlowerColorId.BlueAndWhite),
        new(FlowerFamilyId.Agapanthus, FlowerColorId.Purple, FlowerColorId.White, FlowerColorId.Blush),
        new(FlowerFamilyId.Agapanthus, FlowerColorId.White, FlowerColorId.BlueAndWhite, FlowerColorId.BabyBlue),
        new(FlowerFamilyId.Agapanthus, FlowerColorId.Purple, FlowerColorId.Blush, FlowerColorId.BlackVelvet),
        new(FlowerFamilyId.WinterAdonis, FlowerColorId.Orange, FlowerColorId.White, FlowerColorId.Cream),
        new(FlowerFamilyId.WinterAdonis, FlowerColorId.Red, FlowerColorId.White, FlowerColorId.Blush),
        new(FlowerFamilyId.WinterAdonis, FlowerColorId.White, FlowerColorId.Cream, FlowerColorId.SkyBlue),
        new(FlowerFamilyId.WinterAdonis, FlowerColorId.White, FlowerColorId.SkyBlue, FlowerColorId.Frostwhite)
    ]);

    public static IReadOnlyList<FlowerHybridRecipe> Recipes => recipes;
}
