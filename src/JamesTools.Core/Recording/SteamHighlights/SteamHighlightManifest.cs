using System.Security.Cryptography;
using System.Text.Json;

namespace JamesTools.Core.Recording;

public sealed record SteamClipManifestSource(
    string RecordingRoot,
    string TimelineId,
    DateTimeOffset TimelineRecordedAtUtc,
    string RecordingId,
    string MpdPath,
    long SegmentDurationMs,
    int FirstFragment,
    int LastFragment,
    long OriginalStartMs,
    long RetainedStartMs,
    long RetainedEndMs);

public sealed record SteamClipManifestWindow(
    int WindowIndex,
    long RequestedStartTimelineMs,
    long RequestedEndTimelineMs,
    long StartTimelineMs,
    long EndTimelineMs,
    long MediaStartMs,
    long MediaEndMs,
    int PrePaddingSeconds,
    int PostPaddingSeconds,
    int MergeGapSeconds,
    bool ClampedStart,
    bool ClampedEnd,
    bool KeyframeAligned,
    string TimingConfidence);

public sealed record SteamClipManifestOutput(
    string ClipPath,
    string FileName,
    long SizeBytes,
    string Sha256,
    double DurationSeconds,
    int VideoTracks,
    int AudioTracks,
    bool StreamCopy,
    bool DecodeVerified,
    bool Verified);

public sealed record SteamClipManifestEvent(
    long Id,
    long TimelineMs,
    long DurationMs,
    long ClipOffsetMs,
    long MediaMs,
    string Type,
    string Icon,
    string Title,
    string Description,
    int? Priority,
    string Provenance);

public sealed record SteamClipManifest(
    int SchemaVersion,
    bool Experimental,
    DateTimeOffset CreatedUtc,
    ulong AppId,
    string GameName,
    string AppIdSource,
    SteamClipManifestSource Source,
    SteamClipManifestWindow Window,
    SteamClipManifestOutput Output,
    IReadOnlyList<SteamClipManifestEvent> Events)
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string ManifestPathFor(string clipPath)
        => Path.ChangeExtension(clipPath, ".manifest.json");

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public void WriteAtomic(string manifestPath, bool overwrite = false)
    {
        manifestPath = Path.GetFullPath(manifestPath);
        if (!overwrite && File.Exists(manifestPath))
            throw new IOException("Clip manifest already exists and overwrite is disabled.");
        var folder = Path.GetDirectoryName(manifestPath)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".meh-manifest-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, Serialize(), new System.Text.UTF8Encoding(false));
            if (overwrite && File.Exists(manifestPath))
                File.Move(temp, manifestPath, overwrite: true);
            else
                File.Move(temp, manifestPath, overwrite: false);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static SteamClipManifest Read(string manifestPath)
    {
        var json = File.ReadAllText(manifestPath);
        var manifest = JsonSerializer.Deserialize<SteamClipManifest>(json, JsonOptions)
            ?? throw new InvalidDataException("Clip manifest is empty.");
        if (manifest.SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported clip manifest schema version {manifest.SchemaVersion}.");
        return manifest;
    }

    public static bool VerifyIntegrity(string manifestPath, out string? error)
    {
        error = null;
        try
        {
            var manifest = Read(manifestPath);
            if (!manifest.Output.Verified) { error = "Manifest output is not marked verified."; return false; }
            if (string.IsNullOrWhiteSpace(manifest.Output.ClipPath) || !File.Exists(manifest.Output.ClipPath))
            { error = "Exported clip file referenced by manifest does not exist."; return false; }

            var info = new FileInfo(manifest.Output.ClipPath);
            if (info.Length != manifest.Output.SizeBytes)
            { error = $"Exported clip size mismatch: expected {manifest.Output.SizeBytes}, found {info.Length}."; return false; }

            var actualHash = ComputeSha256(manifest.Output.ClipPath);
            if (!string.Equals(actualHash, manifest.Output.Sha256, StringComparison.OrdinalIgnoreCase))
            { error = "Exported clip SHA-256 hash does not match manifest."; return false; }

            if (manifest.Output.VideoTracks != 1 || manifest.Output.DurationSeconds <= 0)
            { error = "Manifest media metadata indicates invalid video tracks or duration."; return false; }

            if (manifest.Events.Any(e => e.ClipOffsetMs < 0 || e.ClipOffsetMs / 1000d >= manifest.Output.DurationSeconds))
            { error = "One or more manifest events fall outside the verified clip duration."; return false; }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            error = ex.Message;
            return false;
        }
    }

    public static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

public sealed record SteamImportBatchClipEntry(
    int WindowIndex,
    string ClipPath,
    string? ManifestPath,
    string Sha256,
    long SizeBytes,
    double DurationSeconds,
    int EventCount);

public sealed record SteamImportBatchSkippedEntry(
    long EventId,
    long TimelineMs,
    string Icon,
    string Title,
    string Reason,
    string Message);

public sealed record SteamImportBatchManifest(
    int SchemaVersion,
    bool Experimental,
    DateTimeOffset CreatedUtc,
    ulong AppId,
    string GameName,
    string TimelineId,
    string RecordingRoot,
    int ExportedClips,
    int IncludedEvents,
    int SkippedEvents,
    IReadOnlyList<SteamImportBatchClipEntry> Clips,
    IReadOnlyList<SteamImportBatchSkippedEntry> Skipped)
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    public void WriteAtomic(string manifestPath, bool overwrite = false)
    {
        manifestPath = Path.GetFullPath(manifestPath);
        if (!overwrite && File.Exists(manifestPath))
            throw new IOException("Batch import manifest already exists and overwrite is disabled.");
        var folder = Path.GetDirectoryName(manifestPath)!;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".meh-batch-manifest-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, Serialize(), new System.Text.UTF8Encoding(false));
            if (overwrite && File.Exists(manifestPath))
                File.Move(temp, manifestPath, overwrite: true);
            else
                File.Move(temp, manifestPath, overwrite: false);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static SteamImportBatchManifest Read(string manifestPath)
    {
        var manifest = JsonSerializer.Deserialize<SteamImportBatchManifest>(File.ReadAllText(manifestPath), JsonOptions)
            ?? throw new InvalidDataException("Batch import manifest is empty.");
        if (manifest.SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported batch import manifest schema version {manifest.SchemaVersion}.");
        return manifest;
    }
}
