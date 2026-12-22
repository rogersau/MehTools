using JamesTools.Core.Configuration;

namespace JamesTools.Core.Recording;

public sealed record SteamHighlightPlanOptions(
    int PrePaddingSeconds = SteamHighlightSettings.DefaultPaddingSeconds,
    int PostPaddingSeconds = SteamHighlightSettings.DefaultPaddingSeconds,
    int MergeGapSeconds = 0,
    int? MinPriority = null,
    IReadOnlySet<string>? IncludedIcons = null,
    IReadOnlySet<long>? SelectedEventIds = null,
    bool DeduplicateEquivalentMarkers = true)
{
    public void Validate()
    {
        if (!SteamHighlightSettings.ValidPadding(PrePaddingSeconds, PostPaddingSeconds))
            throw new ArgumentException("Choose 0–60 seconds before and after each event, with at least one side above zero.");
        if (!SteamHighlightSettings.ValidMergeGap(MergeGapSeconds))
            throw new ArgumentException("Choose a merge gap between 0 and 60 seconds.");
        if (MinPriority is < 0 or > 10)
            throw new ArgumentOutOfRangeException(nameof(MinPriority));
    }
}

public sealed record SteamPlannedMarker(
    SteamHighlightMarker Marker,
    long ClipOffsetMs,
    long MediaMs,
    SteamMarkerTimingConfidence Confidence);

public sealed record SteamSkippedMarker(
    SteamHighlightMarker Marker,
    SteamMarkerSkipReason Reason,
    string Message);

public sealed record SteamPlannedWindow(
    int Index,
    SteamRecordingSpanInfo Span,
    int FirstFragment,
    int LastFragment,
    long RequestedStartTimelineMs,
    long RequestedEndTimelineMs,
    long StartTimelineMs,
    long EndTimelineMs,
    long MediaStartMs,
    long MediaEndMs,
    bool ClampedStart,
    bool ClampedEnd,
    SteamMarkerTimingConfidence TimingConfidence,
    IReadOnlyList<SteamPlannedMarker> Markers)
{
    public TimeSpan PlannedDuration => TimeSpan.FromMilliseconds(Math.Max(0, MediaEndMs - MediaStartMs));
}

public sealed record SteamHighlightPlan(
    SteamGameTimeline Timeline,
    SteamHighlightPlanOptions Options,
    IReadOnlyList<SteamPlannedWindow> Windows,
    IReadOnlyList<SteamSkippedMarker> SkippedMarkers)
{
    public int IncludedMarkerCount => Windows.Sum(w => w.Markers.Count);
    public int SkippedMarkerCount => SkippedMarkers.Count;
}

/// <summary>Deterministic timeline/MPD highlight window planner: normalizes, deduplicates, pads, merges nearby windows, clamps to retained media, and records skip reasons.</summary>
public static class SteamHighlightPlanner
{
    public static SteamHighlightPlan Plan(
        SteamGameTimeline timeline,
        SteamHighlightPlanOptions? options = null,
        CancellationToken token = default)
        => PlanCore(timeline, options ?? new(), SteamMarkerTimingConfidence.VerifiedSpanAndFragments, token);

    /// <summary>Plans windows directly against a standalone MPD manifest and validated marker list (without gamerecording.pb).</summary>
    public static SteamHighlightPlan PlanForMpd(
        ulong appId,
        string gameName,
        string timelineId,
        DateTimeOffset recordedAt,
        SteamMpdManifest manifest,
        IReadOnlyList<SteamHighlightMarker> markers,
        SteamHighlightPlanOptions? options = null,
        long originalStartMs = 0,
        long? retainedStartMs = null,
        long? retainedEndMs = null,
        SteamAppIdSource? appIdSource = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(markers);
        long start = retainedStartMs ?? (originalStartMs + manifest.FirstMediaMs);
        long end = retainedEndMs ?? (originalStartMs + manifest.EndMediaMs);
        var span = new SteamRecordingSpanInfo(
            Path.GetFileName(manifest.Directory),
            manifest.Directory,
            manifest.MpdPath,
            Math.Max(start, originalStartMs + manifest.FirstMediaMs),
            Math.Min(end, originalStartMs + manifest.EndMediaMs),
            originalStartMs,
            manifest.DurationMs,
            manifest);
        var timeline = new SteamGameTimeline(
            timelineId,
            appId,
            gameName,
            appIdSource,
            recordedAt,
            recordedAt.AddMilliseconds(Math.Max(0, span.TimelineEndMs)),
            span.TimelineEndMs,
            markers,
            span.TimelineEndMs > span.TimelineStartMs ? [span] : []);
        return PlanCore(timeline, options ?? new(), SteamMarkerTimingConfidence.DirectMpdMedia, token);
    }

    private sealed record CandidateWindow(
        SteamRecordingSpanInfo Span,
        int FirstFragment,
        int LastFragment,
        long RequestedStartTimelineMs,
        long RequestedEndTimelineMs,
        bool ClampedStart,
        bool ClampedEnd,
        SteamMarkerTimingConfidence Confidence,
        List<(SteamHighlightMarker Marker, long MediaMs)> Markers);

    private static SteamHighlightPlan PlanCore(
        SteamGameTimeline timeline,
        SteamHighlightPlanOptions options,
        SteamMarkerTimingConfidence verifiedConfidence,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        options.Validate();

        var skipped = new List<SteamSkippedMarker>();
        var candidates = new List<CandidateWindow>();
        var seenIds = new HashSet<long>();
        var seenKeys = new HashSet<(long TimeMs, string Icon, string Title)>();

        long preMs = options.PrePaddingSeconds * 1000L;
        long postMs = options.PostPaddingSeconds * 1000L;
        long mergeGapMs = options.MergeGapSeconds * 1000L;

        foreach (var marker in timeline.Markers.OrderBy(m => m.TimelineMs).ThenBy(m => m.Id))
        {
            token.ThrowIfCancellationRequested();

            if (!seenIds.Add(marker.Id))
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.Duplicate, $"Duplicate marker ID {marker.Id}."));
                continue;
            }
            if (options.DeduplicateEquivalentMarkers &&
                !seenKeys.Add((marker.TimelineMs, marker.Icon ?? "", marker.Title ?? "")))
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.Duplicate, "Duplicate marker with identical timestamp, icon, and title."));
                continue;
            }
            if (options.SelectedEventIds is not null && !options.SelectedEventIds.Contains(marker.Id))
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.FilteredOut, "Excluded by event selection."));
                continue;
            }
            if (options.IncludedIcons is not null && !options.IncludedIcons.Contains(marker.Icon ?? ""))
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.FilteredOut, $"Icon '{marker.Icon}' excluded by filter."));
                continue;
            }
            if (options.MinPriority is int minPriority && (marker.Priority ?? 0) < minPriority)
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.FilteredOut, $"Priority below minimum ({minPriority})."));
                continue;
            }
            if (marker.TimelineMs < 0)
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.InvalidTimestamp, "Marker has a negative timeline timestamp."));
                continue;
            }
            if (timeline.Spans.Count == 0)
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.NoRecordingSpan, "Timeline has no verified retained recording spans."));
                continue;
            }

            var matchingRangeSpans = timeline.Spans.Where(s => s.ContainsTimelineRange(marker.TimelineMs)).ToArray();
            if (matchingRangeSpans.Length == 0)
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.OutsideRetainedBuffer, "Marker timestamp falls outside retained recording coverage."));
                continue;
            }
            if (matchingRangeSpans.Length > 1)
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.AmbiguousSpan, "Multiple overlapping recording spans cover this marker timestamp."));
                continue;
            }

            var span = matchingRangeSpans[0];
            var mediaMs = span.ToMediaMs(marker.TimelineMs);
            if (!span.Manifest.HasFragmentsAt(mediaMs))
            {
                skipped.Add(new(marker, SteamMarkerSkipReason.MissingFragments, "Video or audio fragments for this marker are missing from disk."));
                continue;
            }

            long requestedStart = marker.TimelineMs - preMs;
            long requestedEnd = marker.TimelineMs + Math.Max(0, marker.DurationMs) + Math.Max(1, postMs);

            long clampedStartTimeline = Math.Max(span.TimelineStartMs, requestedStart);
            long clampedEndTimeline = Math.Min(span.TimelineEndMs, requestedEnd);
            bool clampedStart = requestedStart < span.TimelineStartMs;
            bool clampedEnd = requestedEnd > span.TimelineEndMs;

            var manifest = span.Manifest;
            int center = manifest.FragmentNumberAt(mediaMs);
            int wantedFirst = manifest.FragmentNumberAt(Math.Max(manifest.FirstMediaMs, clampedStartTimeline - span.OriginalStartMs));
            int wantedLast = manifest.FragmentNumberAt(Math.Max(manifest.FirstMediaMs, clampedEndTimeline - span.OriginalStartMs - 1));

            int first = center;
            int last = center;
            while (first > wantedFirst && manifest.HasFragments(first - 1)) first--;
            while (last < wantedLast && manifest.HasFragments(last + 1)) last++;

            if (first > wantedFirst) clampedStart = true;
            if (last < wantedLast) clampedEnd = true;

            candidates.Add(new CandidateWindow(
                span,
                first,
                last,
                requestedStart,
                requestedEnd,
                clampedStart,
                clampedEnd,
                verifiedConfidence,
                [(marker, mediaMs)]));
        }

        var merged = new List<CandidateWindow>();
        foreach (var group in candidates.GroupBy(c => c.Span))
        {
            CandidateWindow? current = null;
            foreach (var next in group.OrderBy(c => c.FirstFragment).ThenBy(c => c.LastFragment))
            {
                if (current is not null && CanMerge(current, next, mergeGapMs))
                {
                    current = current with
                    {
                        LastFragment = Math.Max(current.LastFragment, next.LastFragment),
                        RequestedStartTimelineMs = Math.Min(current.RequestedStartTimelineMs, next.RequestedStartTimelineMs),
                        RequestedEndTimelineMs = Math.Max(current.RequestedEndTimelineMs, next.RequestedEndTimelineMs),
                        ClampedStart = current.ClampedStart || next.ClampedStart,
                        ClampedEnd = current.ClampedEnd || next.ClampedEnd,
                        Markers = current.Markers.Concat(next.Markers).ToList()
                    };
                    continue;
                }
                if (current is not null) merged.Add(current);
                current = next;
            }
            if (current is not null) merged.Add(current);
        }

        var ordered = merged
            .Select(c =>
            {
                long mediaStart = c.Span.Manifest.FragmentStartMs(c.FirstFragment);
                long mediaEnd = Math.Min(c.Span.Manifest.FragmentEndMs(c.LastFragment), c.Span.Manifest.EndMediaMs);
                long startTimeline = c.Span.OriginalStartMs + mediaStart;
                long endTimeline = c.Span.OriginalStartMs + mediaEnd;
                return (Candidate: c, MediaStart: mediaStart, MediaEnd: mediaEnd, StartTimeline: startTimeline, EndTimeline: endTimeline);
            })
            .OrderBy(x => x.StartTimeline)
            .ThenBy(x => x.Candidate.Span.RecordingId, StringComparer.Ordinal)
            .ToArray();

        var plannedWindows = new List<SteamPlannedWindow>(ordered.Length);
        for (int i = 0; i < ordered.Length; i++)
        {
            var item = ordered[i];
            var plannedMarkers = item.Candidate.Markers
                .OrderBy(m => m.Marker.TimelineMs)
                .ThenBy(m => m.Marker.Id)
                .Select(m => new SteamPlannedMarker(
                    m.Marker,
                    m.Marker.TimelineMs - item.StartTimeline,
                    m.MediaMs,
                    item.Candidate.Confidence))
                .ToArray();

            plannedWindows.Add(new SteamPlannedWindow(
                i + 1,
                item.Candidate.Span,
                item.Candidate.FirstFragment,
                item.Candidate.LastFragment,
                item.Candidate.RequestedStartTimelineMs,
                item.Candidate.RequestedEndTimelineMs,
                item.StartTimeline,
                item.EndTimeline,
                item.MediaStart,
                item.MediaEnd,
                item.Candidate.ClampedStart,
                item.Candidate.ClampedEnd,
                item.Candidate.Confidence,
                plannedMarkers));
        }

        return new SteamHighlightPlan(timeline, options, plannedWindows, skipped);
    }

    private static bool CanMerge(CandidateWindow current, CandidateWindow next, long mergeGapMs)
    {
        if (next.FirstFragment <= current.LastFragment + 1) return true;
        if (mergeGapMs <= 0) return false;

        var manifest = current.Span.Manifest;
        long currentEnd = current.Span.OriginalStartMs + manifest.FragmentEndMs(current.LastFragment);
        long nextStart = next.Span.OriginalStartMs + manifest.FragmentStartMs(next.FirstFragment);
        if (nextStart - currentEnd > mergeGapMs) return false;

        // Only merge across nearby windows when every intermediate fragment exists contiguously.
        for (int f = current.LastFragment + 1; f < next.FirstFragment; f++)
        {
            if (!manifest.HasFragments(f)) return false;
        }
        return true;
    }
}
