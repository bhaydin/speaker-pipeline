using System.Text.Json;
using SpeakerPipeline.Core;
using SpeakerPipeline.SearchReplay;

try
{
    Archive archive;
    var synthetic = args.Length == 0;
    if (args is ["--example"])
    {
        Console.WriteLine(JsonSerializer.Serialize(SyntheticWeek(), new JsonSerializerOptions(Replay.Json) { WriteIndented = true }));
        return 0;
    }
    if (synthetic) archive = SyntheticWeek();
    else if (args is ["--private", var path] && !InCi() && OutsideCheckout(path))
        archive = JsonSerializer.Deserialize<Archive>(await File.ReadAllTextAsync(path), Replay.Json) ?? throw new InvalidDataException();
    else throw new InvalidDataException();

    var days = archive.Days.OrderBy(d => d.Date).ToArray();
    if (days.Length != 7 || days.Where((d, i) => d.Date != days[0].Date.AddDays(i)).Any()
        || archive.MaxTargets <= 0 || archive.MaxRechecks < 0 || archive.FamiliarOrganizers.Length == 0
        || archive.FamiliarOrganizers.Any(string.IsNullOrWhiteSpace)
        || archive.MaxQueries < 1 || archive.MaxResults is < 1 or > 10)
        throw new InvalidDataException();

    var organizers = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var fact in days.SelectMany(d => d.Truth))
    {
        if (string.IsNullOrWhiteSpace(fact.Edition) || string.IsNullOrWhiteSpace(fact.Organizer)
            || (organizers.TryGetValue(fact.Edition, out var prior) && prior != fact.Organizer)
            || !ValidDeadline(fact)) throw new InvalidDataException();
        organizers[fact.Edition] = fact.Organizer;
    }
    var frozenEditions = days.SelectMany(d => d.Inventory.Select(i => i.Slug)).ToHashSet();
    var familiarOrganizers = archive.FamiliarOrganizers.ToHashSet();
    foreach (var id in frozenEditions) familiarOrganizers.Add(organizers[id]);
    var baselineWeek = new HashSet<string>();
    var combinedWeek = new Dictionary<string, string>();
    int losses = 0, recurring = 0, falseOpens = 0, wrongEditions = 0, deadlineErrors = 0, attempts = 0;
    foreach (var day in days)
    {
        if (day.Tavily.Length < 1) throw new InvalidDataException();
        var truth = day.Truth.ToDictionary(t => t.Edition);
        if (day.Pages.Any(p => p.Edition is not null && !truth.ContainsKey(p.Edition))) throw new InvalidDataException();
        foreach (var page in day.Pages) page.Validate();
        var baseline = await Replay.RunAsync(day, archive, false);
        var combined = await Replay.RunAsync(day, archive, true);
        if (baseline.Attempts != 0 || baseline.Extractions > archive.MaxTargets || combined.Extractions > archive.MaxTargets)
            throw new InvalidDataException();
        attempts += combined.Attempts;
        var reference = Score(day, baseline);
        var withSearch = Score(day, combined);
        bool IsFamiliar(string id) => familiarOrganizers.Contains(truth[id].Organizer);
        var familiar = baseline.CheckedEditions.Where(IsFamiliar).ToArray();
        recurring += familiar.Length;
        losses += familiar.Except(combined.CheckedEditions)
            .Union(reference.Verified.Where(IsFamiliar).Except(withSearch.Verified)).Count();
        baselineWeek.UnionWith(reference.Verified);
        foreach (var id in withSearch.Verified) combinedWeek[id] = truth[id].Organizer;
        falseOpens += withSearch.FalseOpens;
        wrongEditions += withSearch.WrongEditions;
        deadlineErrors += withSearch.DeadlineErrors;
    }
    var added = combinedWeek.Where(kv => !baselineWeek.Contains(kv.Key) && !frozenEditions.Contains(kv.Key)
        && !familiarOrganizers.Contains(kv.Value)).ToArray();
    var addedOrganizers = added.Select(kv => kv.Value).Distinct().Count();
    Console.WriteLine($"{(synthetic ? "Synthetic" : "Private")} offline replay: 7 paired days, {attempts} simulated provider attempts.");
    Console.WriteLine($"Recurring edition-days: {recurring} baseline, {losses} lost. Incremental verified editions: {added.Length} from {addedOrganizers} unfamiliar organizers.");
    Console.WriteLine($"False opens: {falseOpens}. Wrong-edition merges: {wrongEditions}. Deadline errors: {deadlineErrors}.");
    return recurring > 0 && losses == 0 && added.Length >= 2 && addedOrganizers >= 2 && falseOpens + wrongEditions + deadlineErrors == 0 ? 0 : 1;
}
catch (Exception)
{
    // Input values, paths and deserialization errors can contain private material.
    Console.Error.WriteLine("Replay incomplete. Use the built-in fixture or a complete external seven-day capture. See docs/discovery-search.md.");
    return 2;
}

static bool InCi() => new[] { "CI", "GITHUB_ACTIONS", "TF_BUILD" }.Any(k => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)));

static Archive SyntheticWeek()
{
    var sample = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "search-replay-day.json"));
    var archive = JsonSerializer.Deserialize<Archive>(sample, Replay.Json) ?? throw new InvalidDataException();
    var day = archive.Days.Single();
    return archive with { Days = Enumerable.Range(0, 7).Select(i => day with { Date = day.Date.AddDays(i) }).ToArray() };
}

static bool OutsideCheckout(string path)
{
    if (!Path.IsPathFullyQualified(path)) return false;
    for (var dir = new FileInfo(path).Directory; dir is not null; dir = dir.Parent)
    {
        var git = Path.Combine(dir.FullName, ".git");
        if (Directory.Exists(git) || File.Exists(git) || File.Exists(Path.Combine(dir.FullName, "SpeakerPipeline.slnx"))) return false;
    }
    return true;
}

static (HashSet<string> Verified, int FalseOpens, int WrongEditions, int DeadlineErrors) Score(Day day, Outcome arm)
{
    var truth = day.Truth.ToDictionary(t => t.Edition);
    var pages = day.Pages.ToDictionary(p => p.Url);
    var verified = new HashSet<string>();
    int falseOpens = 0, wrongEditions = 0, deadlineErrors = 0;
    var asOf = Replay.AsOf(day.Date);
    var current = day.Inventory.Select(OpportunityMapping.Project).ToDictionary(e => e.Slug);
    foreach (var row in arm.Writes)
    {
        current.TryGetValue(row.Slug, out var previous);
        current[row.Slug] = row;
        // Check each write, including a wrong merge that another observation later corrects.
        var provenance = (row.EditionSourceUrls ?? []).Except(previous?.EditionSourceUrls ?? []);
        if (row.CfpEvidence is { } evidence && evidence != previous?.CfpEvidence) provenance = provenance.Append(evidence.SourceUrl);
        if (provenance.Any(url => pages.TryGetValue(url, out var page) && page.Edition is not null && page.Edition != row.Slug))
            wrongEditions++;
        if (!truth.TryGetValue(row.Slug, out var expected))
        {
            if (CfpAvailability.IsConfirmedOpen(row, asOf)) falseOpens++;
            continue;
        }
        if (CfpAvailability.IsConfirmedOpen(row, asOf))
        {
            if (!pages.TryGetValue(row.CfpEvidence!.SourceUrl, out var source) || source.Edition is null)
                throw new InvalidDataException();
            if (!expected.Open || source.Edition != row.Slug) falseOpens++;
        }
        if (row.CfpEvidence is { IsOrganizerSource: true } fact && fact.CheckedAtUtc == asOf)
        {
            if (fact.DeadlinePrecision != expected.Precision || !SameCutoff(fact.Deadline, expected)
                || !SameCutoff(row.CfpDeadline, expected)) deadlineErrors++;
        }
    }
    foreach (var row in current.Values)
    {
        if (row.CfpEvidence is not { } evidence || evidence.CheckedAtUtc != asOf || !CfpAvailability.IsConfirmedOpen(row, asOf)) continue;
        if (truth.TryGetValue(row.Slug, out var expected) && expected.Open && pages.TryGetValue(evidence.SourceUrl, out var page)
            && page.Edition == row.Slug && evidence.DeadlinePrecision == expected.Precision && SameCutoff(evidence.Deadline, expected))
            verified.Add(row.Slug);
    }
    return (verified, falseOpens, wrongEditions, deadlineErrors);
}

static bool SameCutoff(DateTimeOffset? actual, Truth expected) =>
    expected.Precision == CfpDeadlinePrecision.DateOnly
        ? actual is { TimeOfDay.Ticks: 0 } && actual.Value.Date == expected.Deadline?.Date
        : actual == expected.Deadline;

static bool ValidDeadline(Truth fact) => fact.Precision switch
{
    CfpDeadlinePrecision.DateOnly => fact.Deadline is { TimeOfDay.Ticks: 0 },
    CfpDeadlinePrecision.ZonedTime => fact.Deadline.HasValue,
    CfpDeadlinePrecision.Rolling or CfpDeadlinePrecision.Unknown => fact.Deadline is null,
    _ => false,
};
