using System.Globalization;
using System.Text;
using System.Text.Json;
using JamesTools.Core.Configuration;
using JamesTools.Core.Platform;

namespace JamesTools.Core.Recording;

public sealed record SteamTimelineReadOptions(
    ulong? AppIdFilter = null,
    bool IncludeFootage = true,
    bool IncludeAchievements = true,
    IReadOnlyList<SteamGame>? SteamCatalog = null,
    IReadOnlyList<GameRule>? ConfiguredGames = null);

/// <summary>Experimental read-only local adapter for Steam Game Recording timelines, protobuf spans, and MPD manifests across any Steam AppID.</summary>
public static class SteamTimelineReader
{
    public static SteamHighlightsCatalog Read(string root, SteamTimelineReadOptions? options = null, CancellationToken token = default)
    {
        options ??= new();
        root = LocalDirectory(root);
        var jsonDirectory = Path.Combine(root, "timelines");
        if (!File.Exists(Path.Combine(root, "gamerecording.pb")) && !Directory.Exists(jsonDirectory))
            throw new DirectoryNotFoundException("Choose the Game Recording folder from Steam settings, not its video or timelines subfolder.");

        var index = options.IncludeFootage ? ReadIndex(root, options.AppIdFilter, token) : null;
        if (!Directory.Exists(jsonDirectory))
            return new(root, [], 0, index?.Values.Select(v => v.AppId).Distinct().Order().ToArray() ?? []);

        var timelines = new List<SteamGameTimeline>();
        var appIds = new HashSet<ulong>();
        int unreadable = 0;

        foreach (var path in Directory.EnumerateFiles(jsonDirectory, "timeline_*.json"))
        {
            token.ThrowIfCancellationRequested();
            string id = Path.GetFileNameWithoutExtension(path);
            if (!SteamAppIdMapper.TryParseTimelineAppId(id, out ulong appId)) continue;
            if (options.AppIdFilter is ulong wantedAppId && appId != wantedAppId) continue;

            try
            {
                using var doc = JsonDocument.Parse(SteamWardogsLibrary.ReadBounded(path));
                var json = doc.RootElement;
                if (!ReadNumber(json, "daterecorded", out long date) || date is < 1 or > 253402300799)
                    throw new InvalidDataException("The Steam timeline has no valid recording date.");

                var recordedAt = DateTimeOffset.FromUnixTimeSeconds(date);
                // Strictly match gamerecording.pb by timeline ID, AppID, AND recorded date; never guess by modification times.
                var indexedRow = index?.GetValueOrDefault(id);
                bool indexed = indexedRow is { } r && r.AppId == appId && r.Date == date;
                var spans = indexed ? indexedRow!.Value.Spans : Array.Empty<SteamRecordingSpanInfo>();

                bool hasEnd = ReadNumber(json, "endtime", out long endMs) && endMs is > 0 and <= int.MaxValue &&
                    endMs <= (DateTimeOffset.MaxValue - recordedAt).TotalMilliseconds;
                bool indexAgrees = indexed && indexedRow!.Value.DurationMs is > 0 and <= int.MaxValue &&
                    indexedRow.Value.DurationMs <= endMs + 2000;
                DateTimeOffset? endedAt = hasEnd && (!options.IncludeFootage || indexAgrees)
                    ? recordedAt.AddMilliseconds(endMs)
                    : null;

                var markers = new List<SteamHighlightMarker>();
                if (json.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in entries.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        var entryType = ReadString(item, "type");
                        if (entryType is not ("event" or "achievement")) continue;
                        if (entryType == "achievement" && !options.IncludeAchievements) continue;
                        if (!ReadNumber(item, "id", out long eventId) || eventId < 1) continue;
                        if (!ReadNumber(item, "time", out long timeMs)) continue;

                        long durationMs = ReadNumber(item, "duration", out long dur) && dur > 0 ? dur : 0;
                        int? priority = ReadNumber(item, "priority", out long prio) || ReadNumber(item, "clip_priority", out prio)
                            ? (int?)Math.Clamp(prio, 0, 10)
                            : null;
                        var icon = ReadString(item, "icon") ?? (entryType == "achievement" ? "steam-achievement" : "");
                        var title = ReadString(item, "title") ?? (string.IsNullOrWhiteSpace(icon) ? entryType : icon);
                        var description = ReadString(item, "description") ?? "";

                        markers.Add(new SteamHighlightMarker(
                            eventId,
                            timeMs,
                            entryType,
                            icon,
                            title,
                            description,
                            id,
                            "steam-timeline-json",
                            durationMs,
                            priority));
                    }
                }

                if (markers.Count > 0 || spans.Count > 0 || endedAt is not null)
                {
                    var (gameName, appIdSource) = SteamAppIdMapper.ResolveGameName(appId, options.SteamCatalog, options.ConfiguredGames);
                    appIds.Add(appId);
                    timelines.Add(new SteamGameTimeline(
                        id,
                        appId,
                        gameName,
                        appIdSource,
                        recordedAt,
                        endedAt,
                        hasEnd ? endMs : null,
                        markers.OrderBy(m => m.TimelineMs).ThenBy(m => m.Id).ToArray(),
                        spans));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                unreadable++;
            }
        }

        return new SteamHighlightsCatalog(
            root,
            timelines.OrderByDescending(t => t.RecordedAt).ToArray(),
            unreadable,
            appIds.Order().ToArray());
    }

    private readonly record struct IndexRow(ulong AppId, long Date, long DurationMs, IReadOnlyList<SteamRecordingSpanInfo> Spans);

    private static Dictionary<string, IndexRow> ReadIndex(string root, ulong? appIdFilter, CancellationToken token)
    {
        var result = new Dictionary<string, IndexRow>(StringComparer.Ordinal);
        byte[] bytes;
        try { bytes = SteamWardogsLibrary.ReadBounded(Path.Combine(root, "gamerecording.pb")); }
        catch (FileNotFoundException) { return result; }

        var file = new SteamProtoReader(bytes);
        while (file.Read(out int field, out ReadOnlySpan<byte> data, out _))
        {
            token.ThrowIfCancellationRequested();
            if (field != 1 || data.IsEmpty) continue;
            var timeline = new SteamProtoReader(data);
            string? id = null;
            ulong game = 0, date = 0, duration = 0;
            while (timeline.Read(out var key, out var value, out var number))
            {
                if (key == 1 && value.Length is > 0 and <= 64) id = Encoding.ASCII.GetString(value);
                else if (key == 2) game = number;
                else if (key == 3) date = number;
                else if (key == 4) duration = number;
            }
            if (game is 0 or > uint.MaxValue || date is 0 or > 253402300799 || id is null) continue;
            if (!SteamAppIdMapper.TryParseTimelineAppId(id, out ulong parsedAppId) || parsedAppId != game) continue;
            if (appIdFilter is ulong wanted && game != wanted) continue;
            if (result.ContainsKey(id))
                throw new InvalidDataException($"Steam's recording index contains duplicate timeline ID '{id}'.");

            var spans = new List<SteamRecordingSpanInfo>();
            timeline = new SteamProtoReader(data);
            while (timeline.Read(out var key, out var value, out _))
            {
                if (key == 5 && !value.IsEmpty && ReadSpan(root, game, value) is { } span)
                    spans.Add(span);
            }
            result.Add(id, new IndexRow(game, (long)date, duration <= int.MaxValue ? (long)duration : 0, spans));
        }
        return result;
    }

    private static SteamRecordingSpanInfo? ReadSpan(string root, ulong expectedAppId, ReadOnlySpan<byte> data)
    {
        var recording = new SteamProtoReader(data);
        string? id = null;
        ulong? start = null, zero = null;
        ulong duration = 0;
        while (recording.Read(out var field, out var value, out var number))
        {
            if (field == 1 && value.Length is > 0 and <= 64) id = Encoding.ASCII.GetString(value);
            else if (field == 2) start = number;
            else if (field == 3) duration = number;
            else if (field == 10) zero = number;
        }
        if (id is null || !SteamAppIdMapper.TryParseRecordingAppId(id, out ulong recordingAppId) || recordingAppId != expectedAppId ||
            start is null || zero is null || zero > start ||
            start > int.MaxValue || duration is 0 or > int.MaxValue)
            return null;

        var directory = Path.Combine(root, "video", id);
        var mpdPath = Path.Combine(directory, "session.mpd");
        try
        {
            var manifest = SteamMpdManifest.Read(directory, requireInitFiles: true);
            var retainedStart = (long)(start.Value - zero.Value);
            // Rolling-buffer trim offset and first fragment media time must agree to within one fragment.
            if (Math.Abs(manifest.FirstMediaMs - retainedStart) > manifest.FragmentMs)
                return null;
            var finish = Math.Min((long)(start.Value + duration), (long)zero.Value + manifest.EndMediaMs);
            var begin = Math.Max((long)start.Value, (long)zero.Value + manifest.FirstMediaMs);
            if (finish <= begin) return null;
            return new SteamRecordingSpanInfo(
                id,
                directory,
                mpdPath,
                begin,
                finish,
                (long)zero.Value,
                (long)duration,
                manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static string LocalDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("Choose a local Steam Game Recording folder.");
        return Path.GetFullPath(path);
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadNumber(JsonElement item, string name, out long number)
    {
        number = 0;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var v) &&
            (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out number) ||
             v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number));
    }
}
