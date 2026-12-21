using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using XXB.Core.CreatureOcr;

namespace XXB.Windows.Storage;

public static class CreatureCatalog
{
    private const string LegacyInsectHabitat = "昆虫";

    public static IReadOnlyList<CatalogEntry> ReadLegacyEntries(JsonElement document)
    {
        var entries = new List<CatalogEntry>();
        var version = document.GetProperty("version").GetInt32();
        if (version is not (1 or 2))
            throw new InvalidDataException("旧版生物目录版本不受支持。");
        var habitats = new HashSet<string>();
        foreach (var group in document.GetProperty("categories").EnumerateArray())
        {
            var habitat = Label(group.GetProperty("name").GetString());
            if (habitat == "未收录" || !habitats.Add(habitat))
                throw new InvalidDataException("分类重复或使用了保留名称。");
            foreach (var species in group.GetProperty("species").EnumerateArray())
            {
                var name = Label(species.GetProperty("name").GetString());
                var id = Label(species.GetProperty("id").GetString());
                var quality = version == 2 && species.TryGetProperty("quality", out var value)
                    ? QualityLabel(value.GetString())
                    : "未标注";
                entries.Add(new(id, name, habitat, quality));
            }
        }
        return Validate(entries);
    }

    public static Dictionary<string, string> Locations(IEnumerable<CatalogEntry> entries) =>
        entries.GroupBy(entry => entry.Name).ToDictionary(group => group.Key,
            group => group.Select(entry => entry.Habitat).Distinct().Take(2).Count() == 1 ? group.First().Habitat : "未收录");

    public static JsonElement ToDocument(IEnumerable<CatalogEntry> entries) => JsonSerializer.SerializeToElement(new
    {
        version = 2,
        categories = Validate(entries).GroupBy(entry => entry.Habitat).Select(group => new
        {
            name = group.Key,
            species = group.Select(entry => new
            {
                id = entry.Id,
                name = entry.Name,
                quality = entry.Quality
            })
        })
    });

    public static Dictionary<string, string> ReadWorkbook(string path) => Locations(ReadWorkbookEntries(path));

    public static Dictionary<string, string> Qualities(IEnumerable<CatalogEntry> entries) =>
        entries.GroupBy(entry => entry.Name).ToDictionary(group => group.Key,
            group => group.Select(entry => QualityLabel(entry.Quality)).Distinct().Take(2).Count() == 1
                ? QualityLabel(group.First().Quality) : "未标注");

    public static IReadOnlyList<CatalogEntry> ApplyVerifiedQualities(
        IEnumerable<CatalogEntry> entries,
        IEnumerable<CatalogEntry> verifiedEntries)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["彩虹鳟"] = "虹鳟",
            ["黄金突额隆头鱼"] = "金黄突额隆头鱼",
            ["黑珍珠鳉"] = "黑珍珠鱂"
        };
        var verified = Qualities(verifiedEntries);
        return entries.Select(entry =>
        {
            if (QualityLabel(entry.Quality) != "未标注")
                return entry with { Quality = QualityLabel(entry.Quality) };

            var sourceName = aliases.GetValueOrDefault(entry.Name, entry.Name);
            return entry with { Quality = verified.GetValueOrDefault(sourceName, "未标注") };
        }).ToArray();
    }

    public static IReadOnlyList<CatalogEntry> ApplyVerifiedInsectHabitats(
        IReadOnlyList<CatalogEntry> entries,
        IReadOnlyList<CatalogEntry> verifiedEntries)
    {
        if (!entries.Any(entry => entry.Habitat == LegacyInsectHabitat))
            return entries;

        var verified = verifiedEntries.ToLookup(entry => entry.Name, StringComparer.Ordinal);
        var names = entries.ToLookup(entry => entry.Name, StringComparer.Ordinal);
        return entries.Select(entry =>
        {
            if (entry.Habitat != LegacyInsectHabitat || names[entry.Name].Count() != 1)
                return entry;

            var matches = verified[entry.Name];
            if (matches.Count() != 1)
                return entry;

            // Refined workbook rows retain the ID of their original catalog group.
            var source = matches.First();
            return source.Habitat != LegacyInsectHabitat &&
                source.Id == StableId(LegacyInsectHabitat, entry.Name)
                ? entry with { Habitat = source.Habitat }
                : entry;
        }).ToArray();
    }

    public static IReadOnlyList<CatalogEntry> ReadWorkbookEntries(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var workbook = ReadXml(archive, "xl/workbook.xml");
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var sheetId = (string?)workbook.Descendants(ns + "sheet")
            .Single(sheet => (string?)sheet.Attribute("name") == "名字与出没地").Attribute(rel + "id");
        var relationship = ReadXml(archive, "xl/_rels/workbook.xml.rels").Root!.Elements()
            .Single(entry => (string?)entry.Attribute("Id") == sheetId);
        var target = (string)relationship.Attribute("Target")!;
        var sheetPath = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
        var shared = archive.GetEntry("xl/sharedStrings.xml") is null ? [] :
            ReadXml(archive, "xl/sharedStrings.xml").Descendants(ns + "si")
                .Select(value => string.Concat(value.Descendants(ns + "t").Select(part => part.Value))).ToArray();
        var rows = ReadXml(archive, sheetPath).Descendants(ns + "row").Select(row =>
            row.Elements(ns + "c").ToDictionary(
                cell => new string(((string)cell.Attribute("r")!).TakeWhile(char.IsLetter).ToArray()),
                cell => (string?)cell.Attribute("t") switch
                {
                    "s" => shared[int.Parse(cell.Element(ns + "v")!.Value)].Trim(),
                    "inlineStr" => string.Concat(cell.Descendants(ns + "t").Select(part => part.Value)).Trim(),
                    _ => ((string?)cell.Element(ns + "v"))?.Trim() ?? ""
                })).ToArray();
        var nameColumn = rows[0].Single(cell => cell.Value == "名字").Key;
        var habitatColumn = rows[0].Single(cell => cell.Value == "出没地").Key;
        var qualityColumn = rows[0].Where(cell => cell.Value == "品质")
            .Select(cell => cell.Key).FirstOrDefault();
        var originalHabitatColumn = rows[0].Where(cell => cell.Value == "原分类")
            .Select(cell => cell.Key).FirstOrDefault();
        var result = new List<CatalogEntry>();
        var seen = new HashSet<(string, string)>();
        foreach (var row in rows.Skip(1))
        {
            var name = row.GetValueOrDefault(nameColumn);
            var habitat = row.GetValueOrDefault(habitatColumn);
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(habitat) && seen.Add((habitat, name)))
            {
                var originalHabitat = originalHabitatColumn is null ? null : row.GetValueOrDefault(originalHabitatColumn);
                result.Add(new(StableId(string.IsNullOrEmpty(originalHabitat) ? habitat : originalHabitat, name), name, habitat,
                    qualityColumn is not null ? QualityLabel(row.GetValueOrDefault(qualityColumn)) : "未标注"));
            }
        }
        return result;
    }

    public static string StableId(string habitat, string name)
    {
        // Match the legacy catalog's UUIDv5 namespace and byte order.
        var nameBytes = Encoding.UTF8.GetBytes($"xxb:{habitat}:{name}");
        var input = new byte[16 + nameBytes.Length];
        new Guid("6ba7b811-9dad-11d1-80b4-00c04fd430c8").TryWriteBytes(input, bigEndian: true, out _);
        nameBytes.CopyTo(input, 16);
        var hash = SHA1.HashData(input);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString("N");
    }

    private static string Label(string? value) => !string.IsNullOrWhiteSpace(value)
        ? value.Trim() : throw new InvalidDataException("名称或生物标识不能为空。");

    private static string QualityLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "未标注" : value.Trim();

    private static CatalogEntry[] Validate(IEnumerable<CatalogEntry> entries)
    {
        var result = entries.Select(entry => new CatalogEntry(
            Label(entry.Id), Label(entry.Name), Label(entry.Habitat), QualityLabel(entry.Quality))).ToArray();
        if (result.Any(entry => entry.Habitat == "未收录"))
            throw new InvalidDataException("“未收录”是保留分类。");
        if (result.GroupBy(entry => entry.Id).Any(group => group.Count() > 1))
            throw new InvalidDataException("生物标识重复。");
        if (result.GroupBy(entry => (entry.Habitat, entry.Name)).Any(group => group.Count() > 1))
            throw new InvalidDataException("同一分类不能有同名生物。");
        return result;
    }

    private static XDocument ReadXml(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)?.Open() ?? throw new InvalidDataException($"Missing workbook entry {name}.");
        return XDocument.Load(stream);
    }
}
