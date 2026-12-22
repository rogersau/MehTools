using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace JamesTools.Core.Recording;

public sealed record SteamMpdTrack(
    int Id,
    bool IsVideo,
    string InitTemplate,
    string MediaTemplate,
    string? Codecs = null,
    int? Width = null,
    int? Height = null,
    long? Bandwidth = null);

public sealed record SteamMpdSegment(int Number, long StartMs, long DurationMs)
{
    public long EndMs => StartMs + DurationMs;
}

/// <summary>Read-only DASH MPD manifest parser for local Steam Game Recording fragment directories.</summary>
public sealed record SteamMpdManifest(
    string Directory,
    string MpdPath,
    long FragmentMs,
    int FirstNumber,
    long DurationMs,
    IReadOnlyList<SteamMpdTrack> Tracks,
    IReadOnlyList<SteamMpdSegment>? ExplicitSegments = null)
{
    private const int MaxSegmentEntries = 200_000;
    private static readonly Regex SafeTemplatePattern = new(
        @"\A[A-Za-z0-9._\-]+(?:\$(?:RepresentationID|Number(?:%0[1-9]d)?)\$[A-Za-z0-9._\-]*)*\z",
        RegexOptions.CultureInvariant);

    public bool HasSegmentTimeline => ExplicitSegments is { Count: > 0 };

    public long FirstMediaMs => HasSegmentTimeline
        ? ExplicitSegments![0].StartMs
        : (FirstNumber - 1L) * FragmentMs;

    public long EndMediaMs => HasSegmentTimeline
        ? Math.Min(ExplicitSegments![^1].EndMs, FirstMediaMs + DurationMs)
        : FirstMediaMs + DurationMs;

    public int LastExpectedNumber => HasSegmentTimeline
        ? ExplicitSegments![^1].Number
        : checked(FirstNumber + Math.Max(0, (int)((Math.Max(1, DurationMs) - 1) / FragmentMs)));

    public string InitPath(SteamMpdTrack track)
        => Path.Combine(Directory, ExpandTemplate(track.InitTemplate, track.Id, null));

    public string FragmentPath(SteamMpdTrack track, int number)
        => Path.Combine(Directory, ExpandTemplate(track.MediaTemplate, track.Id, number));

    public int FragmentNumberAt(long mediaMs)
    {
        if (mediaMs < 0) throw new ArgumentOutOfRangeException(nameof(mediaMs));
        if (HasSegmentTimeline)
        {
            var segments = ExplicitSegments!;
            if (mediaMs < segments[0].StartMs) return segments[0].Number;
            foreach (var seg in segments)
            {
                if (mediaMs >= seg.StartMs && mediaMs < seg.EndMs) return seg.Number;
            }
            return segments[^1].Number;
        }
        return checked((int)(mediaMs / FragmentMs + 1));
    }

    public long FragmentStartMs(int number)
    {
        if (HasSegmentTimeline)
        {
            var match = ExplicitSegments!.FirstOrDefault(s => s.Number == number);
            if (match is not null) return match.StartMs;
            throw new ArgumentOutOfRangeException(nameof(number));
        }
        return (number - 1L) * FragmentMs;
    }

    public long FragmentEndMs(int number)
    {
        if (HasSegmentTimeline)
        {
            var match = ExplicitSegments!.FirstOrDefault(s => s.Number == number);
            if (match is not null) return match.EndMs;
            throw new ArgumentOutOfRangeException(nameof(number));
        }
        return number * (long)FragmentMs;
    }

    public bool HasFragments(int number)
    {
        if (number < FirstNumber || number > LastExpectedNumber) return false;
        return Tracks.All(t => File.Exists(FragmentPath(t, number)));
    }

    public bool HasFragmentsAt(long mediaMs)
        => mediaMs >= FirstMediaMs && mediaMs < EndMediaMs && HasFragments(FragmentNumberAt(mediaMs));

    public static SteamMpdManifest Read(string directoryOrMpdPath, bool requireInitFiles = true)
    {
        string mpdPath = File.Exists(directoryOrMpdPath)
            ? Path.GetFullPath(directoryOrMpdPath)
            : Path.Combine(Path.GetFullPath(directoryOrMpdPath), "session.mpd");
        string directory = Path.GetDirectoryName(mpdPath)!;
        var bytes = SteamWardogsLibrary.ReadBounded(mpdPath);
        return Parse(bytes, directory, mpdPath, requireInitFiles);
    }

    public static SteamMpdManifest Parse(string xml, string directory, string? mpdPath = null, bool requireInitFiles = false)
        => Parse(System.Text.Encoding.UTF8.GetBytes(xml), directory, mpdPath ?? Path.Combine(directory, "session.mpd"), requireInitFiles);

    private static SteamMpdManifest Parse(byte[] bytes, string directory, string mpdPath, bool requireInitFiles)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 256 * 1024
        });
        XNamespace ns = "urn:mpeg:dash:schema:mpd:2011";
        var root = XDocument.Load(reader).Root;
        if (root?.Name != ns + "MPD" || (string?)root.Attribute("type") != "static" ||
            root.Elements(ns + "Period").ToArray() is not [var period] ||
            XmlConvert.ToTimeSpan((string?)period.Attribute("start") ?? "PT0S") != TimeSpan.Zero)
            throw Unsupported();

        var duration = (long)Math.Round(XmlConvert.ToTimeSpan((string?)root.Attribute("mediaPresentationDuration") ?? "PT0S").TotalMilliseconds);
        if (duration is < 1 or > int.MaxValue) throw Unsupported();

        var tracks = new List<SteamMpdTrack>();
        long fragmentMs = 0;
        int firstNumber = 0;
        IReadOnlyList<SteamMpdSegment>? explicitSegments = null;

        foreach (var set in period.Elements(ns + "AdaptationSet"))
        {
            var type = (string?)set.Attribute("contentType");
            if (type is not ("video" or "audio")) continue;
            if (set.Elements(ns + "Representation").ToArray() is not [var rep] ||
                rep.Elements(ns + "SegmentTemplate").ToArray() is not [var template])
                throw Unsupported();

            if (!int.TryParse((string?)rep.Attribute("id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id is < 0 or > 63 || tracks.Any(t => t.Id == id))
                throw Unsupported();

            var initTemplate = (string?)template.Attribute("initialization");
            var mediaTemplate = (string?)template.Attribute("media");
            if (!IsSafeTemplate(initTemplate) || !IsSafeTemplate(mediaTemplate))
                throw Unsupported();

            if (!int.TryParse((string?)template.Attribute("startNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out var trackFirst) ||
                trackFirst is < 1 or > 1_000_000 ||
                !long.TryParse((string?)template.Attribute("timescale"), NumberStyles.None, CultureInfo.InvariantCulture, out var scale) ||
                scale < 1)
                throw Unsupported();

            long trackFragmentMs;
            IReadOnlyList<SteamMpdSegment>? trackSegments = null;
            var timelineEl = template.Element(ns + "SegmentTimeline");
            if (timelineEl is not null)
            {
                trackSegments = ParseSegmentTimeline(timelineEl, ns, scale, trackFirst);
                trackFragmentMs = (long)Math.Round(trackSegments.Average(s => (double)s.DurationMs));
                if (trackFragmentMs is < 250 or > 30_000) throw Unsupported();
            }
            else
            {
                if (template.HasElements ||
                    !long.TryParse((string?)template.Attribute("duration"), NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
                    length < 1)
                    throw Unsupported();
                trackFragmentMs = checked((long)Math.Round(1000d * length / scale));
                if (trackFragmentMs is < 250 or > 30_000) throw Unsupported();
            }

            if (tracks.Count > 0)
            {
                if (trackFirst != firstNumber || Math.Abs(trackFragmentMs - fragmentMs) > 50)
                    throw Unsupported();
                if ((explicitSegments is null) != (trackSegments is null))
                    throw Unsupported();
                if (explicitSegments is not null && trackSegments is not null && explicitSegments.Count != trackSegments.Count)
                    throw Unsupported();
            }
            else
            {
                fragmentMs = trackFragmentMs;
                firstNumber = trackFirst;
                explicitSegments = trackSegments;
            }

            tracks.Add(new SteamMpdTrack(
                id,
                type == "video",
                initTemplate!,
                mediaTemplate!,
                (string?)rep.Attribute("codecs"),
                TryInt((string?)rep.Attribute("width")),
                TryInt((string?)rep.Attribute("height")),
                TryLong((string?)rep.Attribute("bandwidth"))));
        }

        if (tracks.Count(t => t.IsVideo) != 1 || tracks.Count > 8) throw Unsupported();
        var orderedTracks = tracks.OrderByDescending(t => t.IsVideo).ThenBy(t => t.Id).ToArray();
        var manifest = new SteamMpdManifest(directory, mpdPath, fragmentMs, firstNumber, duration, orderedTracks, explicitSegments);
        if (requireInitFiles && !manifest.Tracks.All(t => File.Exists(manifest.InitPath(t))))
            throw Unsupported();
        return manifest;
    }

    private static IReadOnlyList<SteamMpdSegment> ParseSegmentTimeline(XElement timeline, XNamespace ns, long scale, int startNumber)
    {
        var segments = new List<SteamMpdSegment>();
        long cursor = 0;
        int number = startNumber;
        foreach (var entry in timeline.Elements(ns + "S"))
        {
            if (entry.Attribute("t") is { } tAttr)
            {
                if (!long.TryParse(tAttr.Value, NumberStyles.None, CultureInfo.InvariantCulture, out cursor) || cursor < 0)
                    throw Unsupported();
            }
            if (!long.TryParse((string?)entry.Attribute("d"), NumberStyles.None, CultureInfo.InvariantCulture, out var d) || d <= 0)
                throw Unsupported();
            int repeat = 0;
            if (entry.Attribute("r") is { } rAttr &&
                (!int.TryParse(rAttr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out repeat) || repeat < 0))
                throw Unsupported();
            if (segments.Count + repeat + 1 > MaxSegmentEntries) throw Unsupported();
            for (int i = 0; i <= repeat; i++)
            {
                long startMs = (long)Math.Round(1000d * cursor / scale);
                long durMs = Math.Max(1, (long)Math.Round(1000d * d / scale));
                segments.Add(new(number++, startMs, durMs));
                cursor = checked(cursor + d);
            }
        }
        if (segments.Count == 0) throw Unsupported();
        return segments;
    }

    private static bool IsSafeTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template) || template.Length > 128) return false;
        if (template.Contains("..", StringComparison.Ordinal) || template.Contains('/') || template.Contains('\\')) return false;
        return SafeTemplatePattern.IsMatch(template);
    }

    private static string ExpandTemplate(string template, int repId, int? number)
    {
        string value = template.Replace("$RepresentationID$", repId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (number is int n)
        {
            value = Regex.Replace(value, @"\$Number(?:%0([1-9])d)?\$", match =>
            {
                if (match.Groups[1].Success)
                {
                    int width = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    return n.ToString("D" + width, CultureInfo.InvariantCulture);
                }
                return n.ToString(CultureInfo.InvariantCulture);
            }, RegexOptions.CultureInvariant);
        }
        if (value.Contains('$') || value.Contains("..", StringComparison.Ordinal) || value.Contains('/') || value.Contains('\\'))
            throw Unsupported();
        return value;
    }

    private static int? TryInt(string? raw)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static long? TryLong(string? raw)
        => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static InvalidDataException Unsupported() => new("This Steam recording MPD uses an unsupported or incomplete fragment layout.");
}
