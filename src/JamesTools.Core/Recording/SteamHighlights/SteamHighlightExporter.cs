using System.Globalization;
using System.Text.Json;
using JamesTools.Core.Configuration;

namespace JamesTools.Core.Recording;

public sealed record SteamExportOptions(
    bool WriteManifest = true,
    bool WriteBatchManifest = true,
    bool VerifyDecode = false);

public sealed record SteamExportedClip(
    string ClipPath,
    string? ManifestPath,
    SteamPlannedWindow Window,
    MediaInfo Media,
    SteamClipManifest Manifest);

public sealed record SteamHighlightImportResult(
    SteamHighlightPlan Plan,
    IReadOnlyList<SteamExportedClip> Clips,
    string? BatchManifestPath)
{
    public int ExportedClips => Clips.Count;
    public int IncludedEvents => Clips.Sum(c => c.Window.Markers.Count);
    public int SkippedEvents => Plan.SkippedMarkerCount;
}

/// <summary>Experimental FFmpeg stream-copy exporter producing verified persistent MP4 clips and SHA-256 clip manifests.</summary>
public sealed class SteamHighlightExporter(MediaTools media)
{
    public async Task<SteamExportedClip> ExportWindowAsync(
        SteamGameTimeline timeline,
        SteamPlannedWindow window,
        string destination,
        SteamHighlightPlanOptions planOptions,
        SteamExportOptions? exportOptions = null,
        string recordingRoot = "",
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(planOptions);
        exportOptions ??= new();

        destination = ValidateNewMp4Destination(destination);
        var manifestPath = exportOptions.WriteManifest ? SteamClipManifest.ManifestPathFor(destination) : null;
        if (manifestPath is not null && (File.Exists(manifestPath) || Directory.Exists(manifestPath)))
            throw new IOException("A clip manifest already exists at the destination. Existing files aren't overwritten.");

        var manifest = window.Span.Manifest;
        // Recheck fragment existence immediately before staging in case Steam rotated the buffer.
        for (int i = window.FirstFragment; i <= window.LastFragment; i++)
        {
            if (!manifest.HasFragments(i))
                throw new InvalidDataException($"Steam fragment {i} is no longer available for recording '{window.Span.RecordingId}'. Refresh and try again.");
        }

        string folder = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(folder);
        string suffix = Guid.NewGuid().ToString("N");
        string tempOutput = Path.Combine(folder, $".meh-steam-{suffix}.mp4");
        var stagedInputs = new List<string>();

        try
        {
            foreach (var track in manifest.Tracks)
            {
                token.ThrowIfCancellationRequested();
                string staged = Path.Combine(folder, $".meh-steam-{suffix}-t{track.Id}.mp4");
                await using var target = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                stagedInputs.Add(staged);
                await AppendFragmentAsync(manifest.InitPath(track), target, token).ConfigureAwait(false);
                for (int i = window.FirstFragment; i <= window.LastFragment; i++)
                    await AppendFragmentAsync(manifest.FragmentPath(track, i), target, token).ConfigureAwait(false);
            }

            double videoStartSeconds = await ReadVideoStartSecondsAsync(stagedInputs[0], token).ConfigureAwait(false);
            if (Math.Abs(videoStartSeconds - window.MediaStartMs / 1000d) > 0.75)
                throw new InvalidDataException("Steam's fragment timestamps did not match the planned media window. No clip was saved.");

            await media.Execute("ffmpeg", BuildFragmentStreamCopyArguments(stagedInputs, tempOutput, window.MediaStartMs),
                TimeSpan.FromMinutes(3), token).ConfigureAwait(false);

            var probed = await VerifyOutputAsync(
                tempOutput,
                expectedAudioTracks: stagedInputs.Count - 1,
                maxDurationSeconds: Math.Max(1d, (window.MediaEndMs - window.MediaStartMs) / 1000d) + 1.5,
                window,
                exportOptions.VerifyDecode,
                token).ConfigureAwait(false);

            var clipManifest = BuildManifest(
                timeline,
                window,
                planOptions,
                destination,
                tempOutput,
                probed,
                exportOptions.VerifyDecode,
                recordingRoot);

            token.ThrowIfCancellationRequested();
            File.Move(tempOutput, destination, overwrite: false);
            try
            {
                if (manifestPath is not null)
                    clipManifest.WriteAtomic(manifestPath, overwrite: false);
            }
            catch
            {
                // Keep output and manifest consistent: remove clip if manifest creation fails.
                try { File.Delete(destination); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }

            return new SteamExportedClip(destination, manifestPath, window, probed, clipManifest);
        }
        finally
        {
            foreach (var temp in stagedInputs.Append(tempOutput))
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Direct FFmpeg stream-copy export from a readable media file or MPD source using input seeking (-ss/-t -map 0:v:0 -map 0:a? -c copy -movflags +faststart).</summary>
    public async Task<SteamExportedClip> ExportDirectRangeAsync(
        string sourceMediaPath,
        string destination,
        SteamGameTimeline timeline,
        SteamPlannedWindow window,
        SteamHighlightPlanOptions planOptions,
        SteamExportOptions? exportOptions = null,
        string recordingRoot = "",
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(planOptions);
        exportOptions ??= new();

        if (string.IsNullOrWhiteSpace(sourceMediaPath) || !Path.IsPathFullyQualified(sourceMediaPath) || !File.Exists(sourceMediaPath))
            throw new FileNotFoundException("Source media or MPD file does not exist.", sourceMediaPath);

        destination = ValidateNewMp4Destination(destination);
        var manifestPath = exportOptions.WriteManifest ? SteamClipManifest.ManifestPathFor(destination) : null;
        if (manifestPath is not null && (File.Exists(manifestPath) || Directory.Exists(manifestPath)))
            throw new IOException("A clip manifest already exists at the destination. Existing files aren't overwritten.");

        double startSeconds = window.MediaStartMs / 1000d;
        double durationSeconds = Math.Max(0.1, (window.MediaEndMs - window.MediaStartMs) / 1000d);

        string folder = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(folder);
        string tempOutput = Path.Combine(folder, $".meh-steam-{Guid.NewGuid():N}.mp4");
        try
        {
            await media.Execute("ffmpeg", BuildDirectStreamCopyArguments(sourceMediaPath, tempOutput, startSeconds, durationSeconds),
                TimeSpan.FromMinutes(3), token).ConfigureAwait(false);

            int expectedAudioTracks = window.Span.Manifest.Tracks.Count(t => !t.IsVideo);
            var probed = await VerifyOutputAsync(
                tempOutput,
                expectedAudioTracks,
                maxDurationSeconds: durationSeconds + 3.0,
                window,
                exportOptions.VerifyDecode,
                token).ConfigureAwait(false);

            var clipManifest = BuildManifest(
                timeline,
                window,
                planOptions,
                destination,
                tempOutput,
                probed,
                exportOptions.VerifyDecode,
                recordingRoot);

            token.ThrowIfCancellationRequested();
            File.Move(tempOutput, destination, overwrite: false);
            try
            {
                if (manifestPath is not null)
                    clipManifest.WriteAtomic(manifestPath, overwrite: false);
            }
            catch
            {
                try { File.Delete(destination); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }

            return new SteamExportedClip(destination, manifestPath, window, probed, clipManifest);
        }
        finally
        {
            try { if (File.Exists(tempOutput)) File.Delete(tempOutput); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public async Task<SteamHighlightImportResult> ExportPlanAsync(
        SteamHighlightPlan plan,
        string outputDirectory,
        string filePrefix,
        SteamExportOptions? exportOptions = null,
        string recordingRoot = "",
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        exportOptions ??= new();

        if (!IsValidLocalPath(outputDirectory))
            throw new ArgumentException("Choose a local output folder.", nameof(outputDirectory));

        string safePrefix = Storage.RecordingFolderPlanner.SanitiseGameFolderName(filePrefix);
        string fullOutputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutputDirectory);

        var exported = new List<SteamExportedClip>(plan.Windows.Count);
        for (int i = 0; i < plan.Windows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var window = plan.Windows[i];
            progress?.Report($"Exporting Steam highlight {i + 1} of {plan.Windows.Count} ({window.Markers.Count} event(s))…");
            string fileName = FormattableString.Invariant($"{safePrefix}-clip-{window.Index:D2}.mp4");
            string destination = Path.Combine(fullOutputDirectory, fileName);
            var clip = await ExportWindowAsync(plan.Timeline, window, destination, plan.Options, exportOptions, recordingRoot, token)
                .ConfigureAwait(false);
            exported.Add(clip);
        }

        string? batchPath = null;
        if (exportOptions.WriteBatchManifest && (exported.Count > 0 || plan.SkippedMarkers.Count > 0))
        {
            batchPath = Path.Combine(fullOutputDirectory, $"{safePrefix}-import-manifest.json");
            var batch = new SteamImportBatchManifest(
                SteamImportBatchManifest.CurrentSchemaVersion,
                Experimental: true,
                CreatedUtc: DateTimeOffset.UtcNow,
                AppId: plan.Timeline.AppId,
                GameName: plan.Timeline.GameName,
                TimelineId: plan.Timeline.Id,
                RecordingRoot: recordingRoot,
                ExportedClips: exported.Count,
                IncludedEvents: exported.Sum(c => c.Window.Markers.Count),
                SkippedEvents: plan.SkippedMarkerCount,
                Clips: exported.Select(c => new SteamImportBatchClipEntry(
                    c.Window.Index,
                    c.ClipPath,
                    c.ManifestPath,
                    c.Manifest.Output.Sha256,
                    c.Manifest.Output.SizeBytes,
                    c.Media.Duration,
                    c.Window.Markers.Count)).ToArray(),
                Skipped: plan.SkippedMarkers.Select(s => new SteamImportBatchSkippedEntry(
                    s.Marker.Id,
                    s.Marker.TimelineMs,
                    s.Marker.Icon,
                    s.Marker.Title,
                    s.Reason.ToString(),
                    s.Message)).ToArray());
            batch.WriteAtomic(batchPath, overwrite: false);
        }

        return new SteamHighlightImportResult(plan, exported, batchPath);
    }

    public static string[] BuildFragmentStreamCopyArguments(IReadOnlyList<string> trackInputs, string output, long startMediaMs)
    {
        var args = new List<string> { "-nostdin", "-v", "error", "-n", "-copyts" };
        var offset = (-startMediaMs / 1000m).ToString(CultureInfo.InvariantCulture);
        foreach (var input in trackInputs)
            args.AddRange(["-itsoffset", offset, "-protocol_whitelist", "file", "-f", "mov", "-i", input]);
        args.AddRange(["-map", "0:v:0"]);
        for (int i = 1; i < trackInputs.Count; i++)
            args.AddRange(["-map", FormattableString.Invariant($"{i}:a:0")]);
        args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", "-f", "mp4", output]);
        return args.ToArray();
    }

    public static string[] BuildDirectStreamCopyArguments(string source, string output, double startSeconds, double durationSeconds)
    {
        return
        [
            "-nostdin", "-v", "error", "-n",
            "-ss", Math.Max(0, startSeconds).ToString("R", CultureInfo.InvariantCulture),
            "-i", source,
            "-t", durationSeconds.ToString("R", CultureInfo.InvariantCulture),
            "-map", "0:v:0", "-map", "0:a?",
            "-c", "copy",
            "-avoid_negative_ts", "make_zero",
            "-movflags", "+faststart",
            "-f", "mp4", output
        ];
    }

    private async Task<MediaInfo> VerifyOutputAsync(
        string outputPath,
        int expectedAudioTracks,
        double maxDurationSeconds,
        SteamPlannedWindow window,
        bool verifyDecode,
        CancellationToken token)
    {
        var info = await media.ProbeAsync(outputPath, token).ConfigureAwait(false);
        if (info.VideoTracks != 1 || info.AudioTracks != expectedAudioTracks || info.Duration <= 0 || info.Duration > maxDurationSeconds)
            throw new InvalidDataException("The exported Steam clip failed stream or duration verification. No clip was saved.");

        foreach (var marker in window.Markers)
        {
            double offsetSeconds = marker.ClipOffsetMs / 1000d;
            if (offsetSeconds < 0 || offsetSeconds >= info.Duration)
                throw new InvalidDataException("The exported Steam clip did not cover all planned highlight marker timestamps. No clip was saved.");
        }

        if (verifyDecode)
        {
            await media.Execute("ffmpeg", ["-nostdin", "-v", "error", "-xerror", "-i", outputPath, "-map", "0:v:0", "-map", "0:a?", "-f", "null", "-"],
                TimeSpan.FromMinutes(3), token).ConfigureAwait(false);
        }

        return info;
    }

    private static SteamClipManifest BuildManifest(
        SteamGameTimeline timeline,
        SteamPlannedWindow window,
        SteamHighlightPlanOptions planOptions,
        string finalClipPath,
        string verifiedFileOnDisk,
        MediaInfo probed,
        bool decodeVerified,
        string recordingRoot)
    {
        var fileInfo = new FileInfo(verifiedFileOnDisk);
        var sha256 = SteamClipManifest.ComputeSha256(verifiedFileOnDisk);
        return new SteamClipManifest(
            SteamClipManifest.CurrentSchemaVersion,
            Experimental: true,
            CreatedUtc: DateTimeOffset.UtcNow,
            AppId: timeline.AppId,
            GameName: timeline.GameName,
            AppIdSource: timeline.AppIdSource?.ToString() ?? "Unknown",
            Source: new SteamClipManifestSource(
                RecordingRoot: recordingRoot,
                TimelineId: timeline.Id,
                TimelineRecordedAtUtc: timeline.RecordedAt.ToUniversalTime(),
                RecordingId: window.Span.RecordingId,
                MpdPath: window.Span.MpdPath,
                SegmentDurationMs: window.Span.Manifest.FragmentMs,
                FirstFragment: window.FirstFragment,
                LastFragment: window.LastFragment,
                OriginalStartMs: window.Span.OriginalStartMs,
                RetainedStartMs: window.Span.TimelineStartMs,
                RetainedEndMs: window.Span.TimelineEndMs),
            Window: new SteamClipManifestWindow(
                WindowIndex: window.Index,
                RequestedStartTimelineMs: window.RequestedStartTimelineMs,
                RequestedEndTimelineMs: window.RequestedEndTimelineMs,
                StartTimelineMs: window.StartTimelineMs,
                EndTimelineMs: window.EndTimelineMs,
                MediaStartMs: window.MediaStartMs,
                MediaEndMs: window.MediaEndMs,
                PrePaddingSeconds: planOptions.PrePaddingSeconds,
                PostPaddingSeconds: planOptions.PostPaddingSeconds,
                MergeGapSeconds: planOptions.MergeGapSeconds,
                ClampedStart: window.ClampedStart,
                ClampedEnd: window.ClampedEnd,
                KeyframeAligned: true,
                TimingConfidence: window.TimingConfidence.ToString()),
            Output: new SteamClipManifestOutput(
                ClipPath: finalClipPath,
                FileName: Path.GetFileName(finalClipPath),
                SizeBytes: fileInfo.Length,
                Sha256: sha256,
                DurationSeconds: probed.Duration,
                VideoTracks: probed.VideoTracks,
                AudioTracks: probed.AudioTracks,
                StreamCopy: true,
                DecodeVerified: decodeVerified,
                Verified: true),
            Events: window.Markers.Select(m => new SteamClipManifestEvent(
                m.Marker.Id,
                m.Marker.TimelineMs,
                m.Marker.DurationMs,
                m.ClipOffsetMs,
                m.MediaMs,
                m.Marker.Type,
                m.Marker.Icon,
                m.Marker.Title,
                m.Marker.Description,
                m.Marker.Priority,
                m.Marker.Provenance)).ToArray());
    }

    private async Task<double> ReadVideoStartSecondsAsync(string path, CancellationToken token)
    {
        var json = await media.Execute("ffprobe", ["-v", "error", "-protocol_whitelist", "file", "-format_whitelist", "mov",
            "-select_streams", "v:0", "-show_entries", "stream=start_time", "-of", "json", path],
            TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.GetArrayLength() == 1 &&
            streams[0].TryGetProperty("start_time", out var start) &&
            double.TryParse(start.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
            double.IsFinite(seconds))
            return seconds;
        throw new InvalidDataException("Steam's video fragment timestamp could not be verified.");
    }

    private static async Task AppendFragmentAsync(string path, Stream target, CancellationToken token)
    {
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
        if (source.Length is < 1 or > 256L * 1024 * 1024)
            throw new InvalidDataException("A Steam video fragment is empty or unusually large.");
        await source.CopyToAsync(target, token).ConfigureAwait(false);
    }

    private static bool IsValidLocalPath(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           Path.IsPathFullyQualified(path) &&
           !path.StartsWith(@"\\", StringComparison.Ordinal) &&
           !path.Contains("://", StringComparison.Ordinal) &&
           (path.Length <= 2 || !path.AsSpan(2).Contains(':'));

    private static string ValidateNewMp4Destination(string destination)
    {
        if (!IsValidLocalPath(destination) || !string.Equals(Path.GetExtension(destination), ".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a new local MP4 file.", nameof(destination));
        destination = Path.GetFullPath(destination);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Choose a new MP4 filename. Existing files aren't overwritten.");
        return destination;
    }
}
