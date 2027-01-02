using System.Text;
using System.Text.Json;

namespace SpeakerPipeline.Core;

public sealed record EditionReview(string Url, string PageHash, string Name, string Source, DateTimeOffset? Start,
    DateTimeOffset? End, DateTimeOffset? Deadline, string[] Matches, EventRecord? Proposed,
    DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc, int Seen, string? Resolution = null,
    string? Actor = null, string? Command = null, string? Target = null, DateTimeOffset? ResolvedAtUtc = null)
{
    public const string Kind = "editionreviews";
    public static string Key(string value) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static EditionReview Read(VersionedOperation row) =>
        JsonSerializer.Deserialize<EditionReview>(row.Document.Payload) ?? throw new InvalidDataException("Invalid edition review.");
    public OperationDocument Document(DateTimeOffset now) => new(Kind, Key(Url), JsonSerializer.Serialize(this), now);

    public bool CanReplace(EditionReview previous)
    {
        if (previous.Resolution is null) return previous.Command is null;
        if (DifferentEdition(previous)) return true;
        // Revisit a resolved standing opportunity only when its classification changes.
        // A new verification timestamp or calculated review date alone is not a change.
        return previous.Resolution is "Attach" or "Create" && Proposed is { IsStanding: true } next && next.HasValidRoute()
            && (next.Kind != previous.Proposed?.Kind || next.Route != previous.Proposed?.Route ||
                next.ReviewCadenceDays != previous.Proposed?.ReviewCadenceDays);
    }

    public bool DifferentEdition(EditionReview previous) =>
        Start is { } start && previous.Start is { } prior && start.Date != prior.Date ||
        !EditionResolver.SameSeries(AsEvent(), previous.AsEvent()) ||
        EditionResolver.EditionYear(AsEvent()) is { } year && EditionResolver.EditionYear(previous.AsEvent()) is { } earlier && year != earlier;

    private EventRecord AsEvent() => new() { Slug = "candidate", Name = Name, EventDateStart = Start,
        Category = EventCategory.Monitor, Priority = Priority.Low, EventType = EventType.Conference };
}
