namespace JamesTools.Core.Recording;

public enum SteamMarkerTimingConfidence
{
    VerifiedSpanAndFragments,
    DirectMpdMedia,
    UnverifiedNoMedia
}

public enum SteamMarkerSkipReason
{
    None,
    FilteredOut,
    Duplicate,
    InvalidTimestamp,
    NoRecordingSpan,
    OutsideRetainedBuffer,
    MissingFragments,
    AmbiguousSpan
}

public sealed record SteamHighlightMarker(
    long Id,
    long TimelineMs,
    string Type,
    string Icon,
    string Title,
    string Description,
    string SourceTimelineId,
    string Provenance = "steam-timeline-json",
    long DurationMs = 0,
    int? Priority = null)
{
    public SteamWardogsEventCategory Category => Icon switch
    {
        "wd-kill" => SteamWardogsEventCategory.Kills,
        "wd-assist" => SteamWardogsEventCategory.Assists,
        "wd-respawn" => SteamWardogsEventCategory.Revives,
        _ => SteamWardogsEventCategory.Other
    };
}

public sealed record SteamRecordingSpanInfo(
    string RecordingId,
    string RecordingDirectory,
    string MpdPath,
    long TimelineStartMs,
    long TimelineEndMs,
    long OriginalStartMs,
    long DeclaredDurationMs,
    SteamMpdManifest Manifest)
{
    public long ToMediaMs(long timelineMs) => timelineMs - OriginalStartMs;

    public bool ContainsTimelineRange(long timelineMs) => timelineMs >= TimelineStartMs && timelineMs < TimelineEndMs;

    public bool Covers(long timelineMs) => ContainsTimelineRange(timelineMs) && Manifest.HasFragmentsAt(ToMediaMs(timelineMs));
}

public sealed record SteamGameTimeline(
    string Id,
    ulong AppId,
    string GameName,
    SteamAppIdSource? AppIdSource,
    DateTimeOffset RecordedAt,
    DateTimeOffset? EndedAt,
    long? TimelineDurationMs,
    IReadOnlyList<SteamHighlightMarker> Markers,
    IReadOnlyList<SteamRecordingSpanInfo> Spans)
{
    public bool HasUniqueFootage(long timelineMs) => Spans.Count(span => span.Covers(timelineMs)) == 1;
}

public sealed record SteamHighlightsCatalog(
    string RecordingRoot,
    IReadOnlyList<SteamGameTimeline> Timelines,
    int UnreadableTimelines,
    IReadOnlyList<ulong> DiscoveredAppIds);
