using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace SpeakerPipeline.Migrate;

internal sealed record PlanningRow(string Sheet, int Row, string Name, int? Priority, string? Status, string? Deadline,
    string? EventDates, string? Location, string? Angle, string? Notes, string? Lead, string? SourceLink)
{
    public string Reference => $"{Sheet}!A{Row}";
}

internal sealed record PlanningWorkbook(string Hash, IReadOnlyList<PlanningRow> Rows)
{
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly string[] Headers = ["Opportunity", "priority", "Current status", "CFP deadline", "Event dates", "Location and format", "Talk angle", "Notes", "Lead source", "Source link"];
    internal static readonly string[] DataSheets = ["Submit", "Outreach", "Watch and deferred", "Scheduled", "Closed", "Passed"];

    public static PlanningWorkbook Read(string path)
    {
        using var stream = File.OpenRead(PrivateFiles.ValidatePath(path));
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
        stream.Position = 0;
        using var zip = new ZipArchive(stream);
        if (zip.Entries.Count > 1000 || zip.Entries.Sum(e => e.Length) > 64 * 1024 * 1024) throw new ArgumentException("Workbook exceeds the supported size.");
        var book = ReadPart(zip, "xl/workbook.xml");
        var links = Relationships(zip, "xl/workbook.xml");
        var strings = zip.GetEntry("xl/sharedStrings.xml") is null ? [] : ReadPart(zip, "xl/sharedStrings.xml").Root!
            .Elements(Sheet + "si").Select(ReadText).ToArray();
        var date1904 = book.Root?.Element(Sheet + "workbookPr")?.Attribute("date1904")?.Value is "1" or "true";
        var result = new List<PlanningRow>();
        var seen = new HashSet<string>();
        foreach (var sheet in book.Descendants(Sheet + "sheet"))
        {
            var name = (string?)sheet.Attribute("name") ?? "";
            if (name == "Coverage") continue;
            if (!DataSheets.Contains(name) || !seen.Add(name)) throw new ArgumentException("Unrecognized or duplicate inventory sheet; review the workbook layout.");
            var part = Resolve("xl/workbook.xml", links[(string)sheet.Attribute(Rel + "id")!].Target);
            var page = ReadPart(zip, part);
            var external = Relationships(zip, part);
            var hyperlinks = page.Descendants(Sheet + "hyperlink").Where(h => h.Attribute(Rel + "id") is not null)
                .ToDictionary(h => (string)h.Attribute("ref")!, h => external[(string)h.Attribute(Rel + "id")!]);
            var headerSeen = false;
            foreach (var row in page.Descendants(Sheet + "row"))
            {
                var index = (int)row.Attribute("r")!;
                if (index < 5) continue;
                string?[] values = new string[10];
                foreach (var cell in row.Elements(Sheet + "c"))
                {
                    var addr = (string?)cell.Attribute("r") ?? "";
                    var col = addr.Length > 1 && char.IsAsciiDigit(addr[1]) ? addr[0] - 'A' : -1;
                    if (cell.Element(Sheet + "f") is not null) throw new ArgumentException("Review formulas in the inventory data; export their reviewed values before import.");
                    var type = (string?)cell.Attribute("t") ?? "n";
                    var raw = (string?)cell.Element(Sheet + "v");
                    var value = type switch
                    {
                        "s" when int.TryParse(raw, out var n) && n >= 0 && n < strings.Length => strings[n],
                        "inlineStr" => ReadText(cell),
                        "e" => throw new ArgumentException("Workbook contains an Excel error in an inventory row."),
                        _ => raw
                    };
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (col is < 0 or > 9) throw new ArgumentException("A populated inventory column is unrecognized.");
                    if (index > 5 && col is 3 or 4 && type == "n" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
                    {
                        var date = DateTime.FromOADate(serial + (date1904 ? 1462 : 0));
                        value = date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    }
                    values[col] = value.Trim();
                }
                if (index == 5)
                {
                    headerSeen = Headers.Select((h, i) => i == 1 ? values[i]?.EndsWith(h, StringComparison.OrdinalIgnoreCase) == true : values[i] == h).All(v => v);
                    if (!headerSeen) throw new ArgumentException("The inventory column headers differ from the supported planning workbook.");
                    continue;
                }
                if (values.All(v => v is null)) continue;
                if (!headerSeen || values[0] is null) throw new ArgumentException("A populated inventory row has missing headers or name.");
                int? rank = null;
                if (values[1] is { } priority)
                    rank = int.TryParse(priority, NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r > 0 ? r : throw new ArgumentException("A workbook priority requires review.");
                var url = hyperlinks.TryGetValue($"J{index}", out var link) && link.External ? link.Target : values[9];
                result.Add(new(name, index, values[0]!, rank, values[2], values[3], values[4], values[5], values[6], values[7], values[8], url));
            }
            if (!headerSeen) throw new ArgumentException("An inventory sheet is missing its header.");
        }
        if (result.Count == 0) throw new ArgumentException("The workbook contains no inventory rows.");
        return new(hash, result);
    }

    private static Dictionary<string, (string Target, bool External)> Relationships(ZipArchive zip, string part)
    {
        var i = part.LastIndexOf('/');
        var path = part[..(i + 1)] + "_rels/" + part[(i + 1)..] + ".rels";
        return zip.GetEntry(path) is null ? [] : ReadPart(zip, path).Root!.Elements().ToDictionary(x => (string)x.Attribute("Id")!,
            x => ((string)x.Attribute("Target")!, (string?)x.Attribute("TargetMode") == "External"));
    }
    private static string Resolve(string part, string target)
    {
        var location = new Uri(new Uri("https://package.invalid/" + part), target);
        if (location.Host != "package.invalid" || location.Query.Length != 0) throw new ArgumentException("Workbook worksheet must be an internal part.");
        return location.AbsolutePath.TrimStart('/');
    }
    private static XDocument ReadPart(ZipArchive zip, string name)
    {
        using var stream = (zip.GetEntry(name) ?? throw new ArgumentException("Workbook part is missing.")).Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024 });
        return XDocument.Load(reader);
    }
    private static string ReadText(XElement element) => string.Concat(element.Descendants(Sheet + "t").Select(t => t.Value));
}
