namespace SpeakerPipeline.Core;

/// <summary>Only a standalone approval on the last nonblank owner note line authorizes a sponsored route.</summary>
public static class SponsorshipApproval
{
    public static bool IsApproved(string? ownerNotes)
    {
        var latest = ownerNotes?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?.ToLowerInvariant();
        if (latest?.EndsWith('.') == true) latest = latest[..^1];
        return latest is "sponsorship approved" or "approve sponsorship" or "pursue sponsorship";
    }
}
