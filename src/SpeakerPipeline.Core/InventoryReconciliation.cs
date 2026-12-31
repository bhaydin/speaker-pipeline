using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpeakerPipeline.Core;

/// <summary>A single organizer-published continuous span of local program dates.</summary>
public sealed record InventoryEditionDates(string SourceUrl, DateTimeOffset CheckedAtUtc, DateOnly Start, DateOnly End, string Detail);

public sealed record InventoryClassification([property: JsonRequired] OpportunityKind Kind, [property: JsonRequired] EngagementRoute Route,
    [property: JsonRequired] EventFormat Format,
    DateOnly? ReviewBy = null, int? ReviewCadenceDays = null, string? DiscoverySource = null,
    DateTimeOffset? FirstSeenUtc = null, string? ListingUrl = null);

/// <summary>A reviewed historical workbook row. Fields with no recorded value preserve live values.</summary>
public sealed record InventoryChange(
    string SourceRow, string SourceFingerprint, string Slug, string? ExpectedVersion, string Evidence,
    EventRecord? Create, OpportunityStatus? OwnerStatus, int? OwnerPriority, string? TalkAngle,
    string? Notes, string? NextAction, string? DecisionReason, int? RevisitYear,
    string? SourceName = null, string? SourceUrl = null, bool Closed = false, CfpEvidenceRecord? VerifiedCfp = null, bool ReplaceDeclineReason = false,
    InventoryEditionDates? EditionDates = null, string? SubmissionUrl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryClassification? Classification = null)
{
    public static string? OrganizerFactsFingerprint(CfpEvidenceRecord? cfp, InventoryEditionDates? dates, string? submissionUrl,
        InventoryClassification? classification = null) =>
        classification is not null ? InventoryPlan.Hash(new { Cfp = cfp, Dates = dates, SubmissionUrl = submissionUrl, Classification = classification }) :
            cfp is null && dates is null ? null : InventoryPlan.Hash(new { Cfp = cfp, Dates = dates, SubmissionUrl = submissionUrl });

    public OpportunityRecord Project(OpportunityRecord? before)
    {
        if (!SlugSanitizer.IsValid(Slug) || Slug.StartsWith("__", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(SourceRow) || !InventoryPlan.IsHash(SourceFingerprint)
            || string.IsNullOrWhiteSpace(Evidence) || OwnerPriority is < 1 || RevisitYear is < 1900 or > 9999
            || TalkAngle?.Length > 2000 || NextAction?.Length > 2000 || Notes?.Length > 8000 ||
            DecisionReason?.Length > 8000 || (SourceUrl is not null && EditionResolver.PageKey(SourceUrl) is null)
            || (OwnerStatus is { } status && (!Enum.IsDefined(status) || status == OpportunityStatus.Dropped))
            || (ReplaceDeclineReason && (OwnerStatus != OpportunityStatus.NotPursuing || RevisitYear is not null))
            || (OwnerStatus == OpportunityStatus.NotPursuing && string.IsNullOrWhiteSpace(DecisionReason)))
            throw new ArgumentException("Invalid historical inventory decision.");
        if (VerifiedCfp is { } verified && (!verified.IsOrganizerSource || EditionResolver.PageKey(verified.SourceUrl) is null ||
            verified.CheckedAtUtc == default || !Enum.IsDefined(verified.Status) || !Enum.IsDefined(verified.DeadlinePrecision) ||
            (verified.DeadlinePrecision is CfpDeadlinePrecision.DateOnly or CfpDeadlinePrecision.ZonedTime) != verified.Deadline.HasValue))
            throw new ArgumentException("A CFP correction must identify a checked organizer page and the precision of its cutoff.");
        if (EditionDates is { } dates && (EditionResolver.PageKey(dates.SourceUrl) is null || dates.CheckedAtUtc == default ||
            dates.Start == default || dates.End < dates.Start || string.IsNullOrWhiteSpace(dates.Detail) || dates.Detail.Length > 2000))
            throw new ArgumentException("Edition dates must include an ordered calendar range and a dated organizer source.");
        if (SubmissionUrl is not null && (VerifiedCfp is null || EditionResolver.PageKey(SubmissionUrl) is null))
            throw new ArgumentException("A corrected submission address requires a public URL and reviewed organizer CFP evidence.");
        if (before is null && (Create is null || ExpectedVersion is not null || Create.Slug != Slug
            || string.IsNullOrWhiteSpace(Create.Name) || Create.ETag is not null || Create.DoNotResurface || Create.RecordedSubmissionStatus is not null))
            throw new ArgumentException("A new edition requires reviewed source facts and a create-only precondition.");
        if (before is not null && (Create is not null || before.Slug != Slug || before.ETag != ExpectedVersion))
            throw new ArgumentException("The inventory change does not match its source version.");
        var prior = before ?? new OpportunityRecord { Event = Create!, PlacementSource = PlacementSource.Migration };
        if (RevisitYear is { } revisit && (OwnerStatus != OpportunityStatus.NotPursuing || (EditionResolver.EditionYear(prior.Event) is { } edition && revisit <= edition)))
            throw new ArgumentException("A historical deferral needs a target year after its source edition.");
        if (prior.DoNotResurface && OwnerStatus is not null)
            throw new ArgumentException("Retain a permanently suppressed edition or explicitly restore it through its owner action.");
        var declineReason = prior.DeclineReason;
        if (OwnerStatus.HasValue)
        {
            if (OwnerStatus != OpportunityStatus.NotPursuing || RevisitYear.HasValue) declineReason = null;
            else if (ReplaceDeclineReason || declineReason is null) declineReason = DecisionReason;
        }
        if (Classification is { } c && (before is null || before.DoNotResurface || before.Status is OpportunityStatus.NotPursuing
            or OpportunityStatus.Dropped or OpportunityStatus.Rejected or OpportunityStatus.Delivered || !Enum.IsDefined(c.Format)
            || !Enum.IsDefined(c.Kind) || !Enum.IsDefined(c.Route) || OwnerStatus is not null || Notes is not null || OwnerPriority is not null ||
            c.ListingUrl is not null && EditionResolver.PageKey(c.ListingUrl) is null ||
            c.DiscoverySource is not null && c.DiscoverySource != "Search" && !Enum.IsDefined(typeof(SourceSeenOn), c.DiscoverySource)))
            throw new ArgumentException("Classification requires a reviewed in-play edition and known values.");
        var projected = prior with
        {
            Event = prior.Event with
            {
                EditionNameAliases = SourceName is null || SourceName == prior.Event.Name ? prior.Event.EditionNameAliases :
                    (prior.Event.EditionNameAliases ?? []).Append(SourceName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                EditionSourceUrls = SourceUrl is null ? prior.Event.EditionSourceUrls : (prior.Event.EditionSourceUrls ?? []).Append(SourceUrl).Distinct(StringComparer.Ordinal).ToArray(),
                CfpStatus = VerifiedCfp?.Status ?? (Closed ? CfpStatus.Closed : prior.Event.CfpStatus),
                CfpEvidence = VerifiedCfp ?? prior.Event.CfpEvidence,
                EventDateStart = EditionDates is null ? prior.Event.EventDateStart : EditionDates.Start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                EventDateEnd = EditionDates is null ? prior.Event.EventDateEnd : EditionDates.End.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                CfpUrl = SubmissionUrl ?? prior.Event.CfpUrl,
                Kind = Classification?.Kind ?? prior.Event.Kind, Route = Classification?.Route ?? prior.Event.Route,
                Format = Classification?.Format ?? prior.Event.Format,
                ReviewBy = Classification is null ? prior.Event.ReviewBy : Classification.ReviewBy,
                ReviewCadenceDays = Classification is null ? prior.Event.ReviewCadenceDays : Classification.ReviewCadenceDays,
                DiscoverySource = prior.Event.DiscoverySource ?? Classification?.DiscoverySource,
                DiscoveryFirstSeenUtc = prior.Event.DiscoveryFirstSeenUtc ?? Classification?.FirstSeenUtc,
                DiscoveryListingUrl = prior.Event.DiscoveryListingUrl ?? Classification?.ListingUrl,
                CfpDeadline = VerifiedCfp is null ? prior.Event.CfpDeadline : VerifiedCfp.Deadline
            },
            PlacementSource = OwnerStatus is null || OwnerStatus == prior.UserStatus ? prior.PlacementSource : PlacementSource.Migration,
            UserStatus = OwnerStatus ?? prior.UserStatus,
            OwnerPriority = OwnerPriority ?? prior.OwnerPriority,
            ProposedTalkAngle = TalkAngle ?? prior.ProposedTalkAngle,
            OwnerNextAction = NextAction ?? prior.OwnerNextAction,
            UserNotes = Notes ?? prior.UserNotes,
            DeclineReason = declineReason,
            SnoozedUntilUtc = OwnerStatus is null || OwnerStatus == prior.Status ? prior.SnoozedUntilUtc : null,
            RevisitYear = OwnerStatus is null ? RevisitYear ?? prior.RevisitYear : RevisitYear
        };
        if (!projected.Event.HasValidRoute())
            throw new ArgumentException("Standing routes require a review date and cadence without a CFP deadline.");
        return projected;
    }
}

public sealed record InventoryPlan(string WorkbookHash, string SnapshotChecksum, InventoryChange[] Changes, string? ReviewChecksum = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };
    public static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
    public static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public string Fingerprint() => Hash(this);

    public static IReadOnlyDictionary<string, OpportunityRecord> ReadOpportunities(MaintenanceSnapshot snapshot)
    {
        if (!snapshot.Tables.TryGetValue("Opportunities", out var rows) ||
            !rows.Any(e => e.PartitionKey == "__migration" && e.RowKey == "ready"))
            throw new ArgumentException("Snapshot must contain the initialized, authoritative opportunities table.");
        return rows.Where(e => e.RowKey == "current").ToDictionary(e => e.PartitionKey, ReadCurrent, StringComparer.Ordinal);
    }

    private static OpportunityRecord ReadCurrent(MaintenanceEntity e)
    {
        const string prefix = "OpportunityJson";
        var props = e.Properties;
        string payload;
        if (props.TryGetValue(prefix, out var value)) payload = value.Value;
        else if (props.TryGetValue(prefix + "ChunkCount", out var chunks) && int.TryParse(chunks.Value, out var n) && n is > 0 and <= 40)
            payload = string.Concat(Enumerable.Range(0, n).Select(i => props.TryGetValue(prefix + "Chunk" + i, out var part)
                ? part.Value : throw new ArgumentException("Incomplete opportunity in snapshot.")));
        else throw new ArgumentException("Missing opportunity in snapshot.");
        var state = JsonSerializer.Deserialize<OpportunityRecord>(payload, Json);
        if (state?.Slug != e.PartitionKey) throw new ArgumentException("Opportunity key differs from its snapshot partition.");
        return string.IsNullOrEmpty(state.ETag) ? state with { ETag = e.ETag } : state;
    }
}

public sealed record InventoryRequest(InventoryPlan Plan, string PlanHash, MaintenanceSnapshot Snapshot, bool Restore, bool Apply);
public sealed record InventoryResult(string PlanHash, bool Restore, bool Applied, int Changed, int PreviouslyCompleted, int Unapplied);
public interface IInventoryReconciliationService
{
    Task<InventoryResult> ExecuteAsync(InventoryRequest request, CancellationToken ct = default);
}
