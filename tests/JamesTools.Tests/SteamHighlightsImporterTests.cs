using System.Security.Cryptography;
using System.Text;
using JamesTools.Core.Configuration;
using JamesTools.Core.Platform;
using JamesTools.Core.Recording;

internal static class SteamHighlightsImporterTests
{
    public static async Task Run()
    {
        VerifyAppIdMapping();
        VerifyMpdParser();
        VerifyTimelineReaderAndMultiRecording();
        VerifyWindowPlanner();
        await VerifyExporterAndManifestAsync();
        await VerifyDirectRangeExportAsync();
    }

    private static void VerifyAppIdMapping()
    {
        using var temp = new TempDirectory();
        var steamApps = Directory.CreateDirectory(Path.Combine(temp.Path, "steamapps")).FullName;
        var common = Directory.CreateDirectory(Path.Combine(steamApps, "common")).FullName;
        var cs2Dir = Directory.CreateDirectory(Path.Combine(common, "Counter-Strike Global Offensive")).FullName;
        var wardogsDir = Directory.CreateDirectory(Path.Combine(common, "WARDOGS")).FullName;
        var adjacentDir = Directory.CreateDirectory(Path.Combine(common, "Counter-Strike Global Offensive-mods")).FullName;
        var toolDir = Directory.CreateDirectory(Path.Combine(common, "Steamworks Shared")).FullName;

        File.WriteAllText(Path.Combine(steamApps, "appmanifest_730.acf"), """
            "AppState"
            {
                "appid"         "730"
                "name"          "Counter-Strike 2"
                "installdir"    "Counter-Strike Global Offensive"
                "StateFlags"    "4"
            }
            """);
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_1867240.acf"), """
            "AppState"
            {
                "appid"         "1867240"
                "name"          "WARDOGS"
                "installdir"    "WARDOGS"
                "StateFlags"    "4"
            }
            """);
        // Mismatched appid between filename and contents must be rejected.
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_999.acf"), """
            "AppState"
            {
                "appid"         "1234"
                "name"          "Mismatch Game"
                "installdir"    "WARDOGS"
                "StateFlags"    "4"
            }
            """);
        // Uninstalled manifest (bit 4 clear) and tool/SDK manifest must be ignored.
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_570.acf"), """
            "AppState"
            {
                "appid"         "570"
                "name"          "Dota 2"
                "installdir"    "WARDOGS"
                "StateFlags"    "0"
            }
            """);
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_228980.acf"), """
            "AppState"
            {
                "appid"         "228980"
                "name"          "Steamworks Common Redistributables"
                "installdir"    "Steamworks Shared"
                "StateFlags"    "4"
            }
            """);

        var catalog = SteamGameDetector.DiscoverFromLibraries([temp.Path]);
        Check(catalog.Count == 2, $"expected 2 valid Steam games, got {catalog.Count}");
        Check(catalog.Single(g => g.AppId == 730).Name == "Counter-Strike 2", "CS2 manifest AppID was not parsed");
        Check(catalog.Single(g => g.AppId == 1867240).Name == "WARDOGS", "WARDOGS manifest AppID was not parsed");

        // Manifest resolution + directory boundary check.
        var cs2Exe = Path.Combine(cs2Dir, "game", "bin", "win64", "cs2.exe");
        var cs2Rule = new GameRule { Name = "CS2", ExecutablePath = cs2Exe };
        var cs2Mapped = SteamAppIdMapper.Resolve(cs2Rule, catalog);
        Check(cs2Mapped is { AppId: 730, Source: SteamAppIdSource.SteamManifest, GameName: "CS2" },
            "Steam manifest AppID mapping failed");

        var adjacentRule = new GameRule { Name = "Mod", ExecutablePath = Path.Combine(adjacentDir, "cs2.exe") };
        Check(SteamAppIdMapper.Resolve(adjacentRule, catalog) is null,
            "adjacent directory bypassed Steam root boundary");

        // Explicit GameRule.SteamAppId takes precedence over manifest.
        var explicitRule = new GameRule { Name = "Custom CS2", ExecutablePath = cs2Exe, SteamAppId = 440 };
        var explicitMapped = SteamAppIdMapper.Resolve(explicitRule, catalog);
        Check(explicitMapped is { AppId: 440, Source: SteamAppIdSource.ExplicitGameRule, GameName: "Custom CS2" },
            "explicit GameRule.SteamAppId did not override manifest");

        // Known WARDOGS fallback works without Steam manifest; unknown games return null (no guessing).
        var wardogsFallback = SteamAppIdMapper.Resolve(new GameRule { Name = "WARDOGS", ExecutablePath = @"C:\Other\Wardogs.exe" }, []);
        Check(wardogsFallback is { AppId: 1867240, Source: SteamAppIdSource.KnownGameFallback },
            "WARDOGS fallback AppID mapping failed");
        Check(SteamAppIdMapper.Resolve(new GameRule { Name = "Random Game", ExecutablePath = @"C:\Other\random.exe" }, catalog) is null,
            "unmapped game should not fabricate an AppID");

        // Timeline and recording ID AppID extraction across varying AppID lengths.
        Check(SteamAppIdMapper.TryParseTimelineAppId("timeline_73020261110_013150", out var id730) && id730 == 730, "3-digit timeline AppID parse failed");
        Check(SteamAppIdMapper.TryParseTimelineAppId("timeline_186724020261110_013150", out var idWd) && idWd == 1867240, "7-digit timeline AppID parse failed");
        Check(!SteamAppIdMapper.TryParseTimelineAppId("timeline_020261110_013150", out _), "zero AppID accepted");
        Check(!SteamAppIdMapper.TryParseTimelineAppId("timeline_73020261332_013150", out _), "invalid date accepted in timeline ID");
        Check(SteamAppIdMapper.TryParseRecordingAppId("bg_730_20261110_013318", out var rec730) && rec730 == 730, "bg recording AppID parse failed");
        Check(SteamAppIdMapper.TryParseRecordingAppId("clip_1867240_20261110_013318", out var clipWd) && clipWd == 1867240, "clip recording AppID parse failed");
        Check(!SteamAppIdMapper.TryParseRecordingAppId("../bg_730_20261110_013318", out _), "traversal recording ID accepted");

        // Settings round-trip and validation for SteamAppId, MergeGapSeconds, WriteClipManifest.
        var store = new SettingsStore(temp.Path);
        var settings = new AppSettings
        {
            SteamHighlights = new() { BeforeSeconds = 8, AfterSeconds = 12, MergeGapSeconds = 5, WriteClipManifest = false },
            Games = [new() { Name = "CS2", ExecutablePath = cs2Exe, SteamAppId = 730 }]
        };
        var reloaded = store.Deserialize(store.Serialize(settings.Snapshot()));
        Check(reloaded.SteamHighlights is { BeforeSeconds: 8, AfterSeconds: 12, MergeGapSeconds: 5, WriteClipManifest: false } &&
            reloaded.Games[0].SteamAppId == 730, "new Steam importer settings did not round-trip");
        var invalid = new AppSettings
        {
            SteamHighlights = new() { MergeGapSeconds = 61 },
            Games = [new() { Name = "Bad", ExecutablePath = cs2Exe, SteamAppId = 0 }]
        };
        var errors = SettingsValidation.Validate(invalid);
        Check(errors.Any(e => e.Contains("merge gap", StringComparison.OrdinalIgnoreCase)), "invalid merge gap accepted");
        Check(errors.Any(e => e.Contains("Steam AppID", StringComparison.OrdinalIgnoreCase)), "zero Steam AppID accepted");
        SettingsStore.Normalize(invalid);
        Check(invalid.SteamHighlights.MergeGapSeconds == 0 && invalid.Games[0].SteamAppId is null, "normalization did not clear invalid Steam importer settings");
    }

    private static void VerifyMpdParser()
    {
        using var temp = new TempDirectory();

        // 1. Standard fixed-duration SegmentTemplate with video + 2 audio tracks and codec metadata.
        var fixedDir = Directory.CreateDirectory(Path.Combine(temp.Path, "fixed")).FullName;
        var fixedXml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT12.5S">
              <Period start="PT0S">
                <AdaptationSet contentType="video">
                  <Representation id="0" codecs="hvc1.1.6.L150.90" width="2560" height="1440" bandwidth="32000000">
                    <SegmentTemplate timescale="1000000" duration="3000000" initialization="init-stream$RepresentationID$.m4s" media="chunk-stream$RepresentationID$-$Number%05d$.m4s" startNumber="5"/>
                  </Representation>
                </AdaptationSet>
                <AdaptationSet contentType="audio">
                  <Representation id="1" codecs="mp4a.40.2" bandwidth="128000">
                    <SegmentTemplate timescale="1000000" duration="3000000" initialization="init-stream$RepresentationID$.m4s" media="chunk-stream$RepresentationID$-$Number%05d$.m4s" startNumber="5"/>
                  </Representation>
                </AdaptationSet>
                <AdaptationSet contentType="audio">
                  <Representation id="2" codecs="mp4a.40.2" bandwidth="128000">
                    <SegmentTemplate timescale="1000000" duration="3000000" initialization="init-stream$RepresentationID$.m4s" media="chunk-stream$RepresentationID$-$Number%05d$.m4s" startNumber="5"/>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var fixedManifest = SteamMpdManifest.Parse(fixedXml, fixedDir, requireInitFiles: false);
        Check(fixedManifest.Tracks.Count == 3 && fixedManifest.Tracks[0] is { IsVideo: true, Width: 2560, Height: 1440, Codecs: "hvc1.1.6.L150.90" },
            "fixed MPD video metadata or multi-audio tracks not parsed");
        Check(fixedManifest.FragmentMs == 3000 && fixedManifest.FirstNumber == 5 && fixedManifest.FirstMediaMs == 12000 && fixedManifest.EndMediaMs == 24500,
            "fixed MPD startNumber/media range calculation incorrect");
        Check(Path.GetFileName(fixedManifest.FragmentPath(fixedManifest.Tracks[0], 5)) == "chunk-stream0-00005.m4s",
            "fixed MPD fragment template expansion incorrect");

        // 2. SegmentTimeline MPD with explicit t/d/r repeats.
        var timelineDir = Directory.CreateDirectory(Path.Combine(temp.Path, "timeline")).FullName;
        var timelineXml = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT11S">
              <Period start="PT0S">
                <AdaptationSet contentType="video">
                  <Representation id="0" width="1920" height="1080">
                    <SegmentTemplate timescale="1000" initialization="init-stream$RepresentationID$.m4s" media="chunk-stream$RepresentationID$-$Number%05d$.m4s" startNumber="1">
                      <SegmentTimeline>
                        <S t="0" d="3000" r="2"/>
                        <S d="2000"/>
                      </SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
                <AdaptationSet contentType="audio">
                  <Representation id="1">
                    <SegmentTemplate timescale="1000" initialization="init-stream$RepresentationID$.m4s" media="chunk-stream$RepresentationID$-$Number%05d$.m4s" startNumber="1">
                      <SegmentTimeline>
                        <S t="0" d="3000" r="2"/>
                        <S d="2000"/>
                      </SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var segManifest = SteamMpdManifest.Parse(timelineXml, timelineDir, requireInitFiles: false);
        Check(segManifest.HasSegmentTimeline && segManifest.ExplicitSegments!.Count == 4, "SegmentTimeline segment count incorrect");
        Check(segManifest.FragmentStartMs(4) == 9000 && segManifest.FragmentEndMs(4) == 11000 && segManifest.FragmentNumberAt(9500) == 4,
            "SegmentTimeline variable last segment boundary incorrect");

        // 3. Reject path traversal & DTD/XXE.
        RejectSync(() => SteamMpdManifest.Parse(fixedXml.Replace("chunk-stream$RepresentationID$-$Number%05d$.m4s", "../escape-$Number$.m4s"), fixedDir));
        RejectSync(() => SteamMpdManifest.Parse("<!DOCTYPE foo [<!ENTITY xxe 'bad'>]>" + fixedXml, fixedDir));
    }

    private static void VerifyTimelineReaderAndMultiRecording()
    {
        using var temp = new TempDirectory();
        var timelines = Directory.CreateDirectory(Path.Combine(temp.Path, "timelines")).FullName;

        // Multi-recording CS2 timeline (AppID 730) with rolling-buffer trim in span 1 + fresh span 2.
        const string cs2Timeline = "timeline_73020261110_013150";
        const string cs2Rec1 = "bg_730_20261110_013318";
        const string cs2Rec2 = "bg_730_20261110_014000";
        const string wdTimeline = "timeline_186724020261110_020000";

        // Span 1: original zero=54000, rolling-buffer trimmed to start=60000 (6s into media -> startNumber=3), duration=9000 (chunks 3,4,5).
        WriteSyntheticRecording(temp.Path, cs2Rec1, firstNumber: 3, durationSeconds: 9, fragments: [3, 4, 5], audioTracks: 2);
        // Span 2: starts at 120000, zero=120000, duration=9000 (chunks 1,2,3).
        WriteSyntheticRecording(temp.Path, cs2Rec2, firstNumber: 1, durationSeconds: 9, fragments: [1, 2, 3], audioTracks: 1);

        File.WriteAllBytes(Path.Combine(temp.Path, "gamerecording.pb"), [
            .. Message(1,
                Text(1, cs2Timeline), Number(2, 730), Number(3, 1794274310), Number(4, 130000),
                Message(5, Text(1, cs2Rec1), Number(2, 60000), Number(3, 9000), Number(10, 54000)),
                Message(5, Text(1, cs2Rec2), Number(2, 120000), Number(3, 9000), Number(10, 120000))),
            .. Message(1,
                Text(1, wdTimeline), Number(2, 1867240), Number(3, 1794276000), Number(4, 60000))
        ]);

        File.WriteAllText(Path.Combine(timelines, cs2Timeline + ".json"), """
            {
              "daterecorded": "1794274310",
              "endtime": "135000",
              "entries": [
                {"id": "10", "type": "event", "time": "55000", "icon": "cs-kill", "title": "Trimmed Kill", "priority": 2},
                {"id": "11", "type": "event", "time": "61500", "icon": "cs-kill", "title": "Headshot", "description": "AK-47", "priority": 3},
                {"id": "12", "type": "achievement", "time": "124000", "title": "Clutch Master", "priority": 2}
              ]
            }
            """);
        File.WriteAllText(Path.Combine(timelines, wdTimeline + ".json"), """
            {"daterecorded":"1794276000","endtime":"60000","entries":[{"id":"1","type":"event","time":"10000","icon":"wd-kill","title":"Killed"}]}
            """);
        // Mismatched daterecorded must NOT link footage.
        File.WriteAllText(Path.Combine(timelines, "timeline_73020261111_010000.json"), """
            {"daterecorded":"1794300000","endtime":"50000","entries":[{"id":"1","type":"event","time":"10000","icon":"cs-kill","title":"Unlinked"}]}
            """);
        // Malformed JSON counted as unreadable.
        File.WriteAllText(Path.Combine(timelines, "timeline_73020261112_010000.json"), "{ broken");

        var steamCatalog = new[] { new SteamGame("Counter-Strike 2", @"C:\Steam\steamapps\common\CS2", 730) };
        var all = SteamTimelineReader.Read(temp.Path, new SteamTimelineReadOptions(SteamCatalog: steamCatalog));
        Check(all.UnreadableTimelines == 1 && all.DiscoveredAppIds.SequenceEqual(new ulong[] { 730, 1867240 }),
            "multi-game catalog did not discover expected AppIDs or count unreadable file");

        var cs2Only = SteamTimelineReader.Read(temp.Path, new SteamTimelineReadOptions(AppIdFilter: 730, SteamCatalog: steamCatalog));
        Check(cs2Only.Timelines.Count == 2 && cs2Only.Timelines.All(t => t.AppId == 730 && t.GameName == "Counter-Strike 2" && t.AppIdSource == SteamAppIdSource.SteamManifest),
            "AppID filter or Steam manifest game-name mapping failed");

        var mainTimeline = cs2Only.Timelines.Single(t => t.Id == cs2Timeline);
        Check(mainTimeline.Spans.Count == 2 && mainTimeline.Markers.Count == 3, "multi-recording spans or achievements were not read");
        Check(!mainTimeline.HasUniqueFootage(55000), "trimmed rolling-buffer event falsely reported footage");
        Check(mainTimeline.HasUniqueFootage(61500) && mainTimeline.HasUniqueFootage(124000), "covered events across two spans were not matched");
    }

    private static void VerifyWindowPlanner()
    {
        using var temp = new TempDirectory();
        var rec1 = WriteSyntheticRecording(temp.Path, "bg_730_20261110_010000", firstNumber: 1, durationSeconds: 30, fragments: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], audioTracks: 1);
        var manifest1 = SteamMpdManifest.Read(rec1);
        // Remove fragment 6 (15s..18s) to simulate a missing-fragment gap in the middle of the buffer!
        File.Delete(Path.Combine(rec1, "chunk-stream0-00006.m4s"));

        var span1 = new SteamRecordingSpanInfo("bg_730_20261110_010000", rec1, manifest1.MpdPath, 10_000, 40_000, 10_000, 30_000, manifest1);
        var markers = new SteamHighlightMarker[]
        {
            new(1, 11_500, "event", "cs-kill", "First Kill", "Mid", "tl1", Priority: 3),
            new(1, 11_500, "event", "cs-kill", "Duplicate ID", "Mid", "tl1", Priority: 3),
            new(2, 11_500, "event", "cs-kill", "First Kill", "Equivalent", "tl1", Priority: 3),
            new(3, 21_500, "event", "cs-kill", "Nearby Kill", "Site A", "tl1", Priority: 2), // frag 4 -> 21.5s is media 11.5s (frag 4 = 9..12s).
            new(4, 26_000, "event", "cs-kill", "Missing Frag Kill", "", "tl1", Priority: 2), // media 16s -> frag 6 (deleted!)
            new(5, 31_000, "event", "cs-kill", "After Gap Kill", "", "tl1", Priority: 2), // media 21s -> frag 8 (21..24s)
            new(6, 5_000, "event", "cs-kill", "Before Buffer", "", "tl1", Priority: 2),
            new(7, 36_000, "event", "cs-assist", "Low Priority", "", "tl1", Priority: 1),
            new(8, -100, "event", "cs-kill", "Invalid Negative", "", "tl1", Priority: 3)
        };
        var timeline = new SteamGameTimeline("tl1", 730, "Counter-Strike 2", SteamAppIdSource.SteamManifest,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(40), 40_000, markers, [span1]);

        // Plan with Pre=2s, Post=2s, MergeGap=5s, MinPriority=2.
        // Marker 1 (12s, frag 1) -> [10..14s] -> frags 1..2 (media 0..6s, timeline 10..16s).
        // Marker 3 (21.5s, frag 4) -> [19.5..23.5s] -> frags 4..5 (media 9..15s, timeline 19..25s).
        // Gap between end of Window 1 (16s) and start of Window 2 (19s) is 3s <= MergeGap(5s), AND frag 3 exists -> MERGES into frags 1..5!
        // Marker 5 (31s, frag 8) -> [29..33s] -> frags 7..8 (media 18..24s, timeline 28..34s).
        // Gap between end of merged (25s) and start of Window 3 (28s) is 3s <= 5s, BUT frag 6 is MISSING -> MUST NOT MERGE across missing gap!
        var plan = SteamHighlightPlanner.Plan(timeline, new SteamHighlightPlanOptions(
            PrePaddingSeconds: 2,
            PostPaddingSeconds: 2,
            MergeGapSeconds: 5,
            MinPriority: 2));

        Check(plan.Windows.Count == 2, $"expected 2 windows (merged before gap, separate after missing frag), got {plan.Windows.Count}");
        Check(plan.Windows[0] is { Index: 1, FirstFragment: 1, LastFragment: 5, ClampedStart: true } &&
            plan.Windows[0].Markers.Select(m => m.Marker.Id).SequenceEqual(new long[] { 1, 3 }) &&
            plan.Windows[0].Markers[0].ClipOffsetMs == 1500 &&
            plan.Windows[0].Markers[1].ClipOffsetMs == 11500,
            "nearby-window merge or ClipOffsetMs calculation failed");
        Check(plan.Windows[1] is { Index: 2, FirstFragment: 7, LastFragment: 8 } &&
            plan.Windows[1].Markers.Single().Marker.Id == 5 &&
            plan.Windows[1].Markers.Single().ClipOffsetMs == 3000,
            "window after missing-fragment gap was incorrectly merged or miscalculated");

        Check(plan.SkippedMarkers.Count == 6, $"expected 6 skipped markers, got {plan.SkippedMarkers.Count}");
        Check(plan.SkippedMarkers.Count(s => s.Reason == SteamMarkerSkipReason.Duplicate) == 2, "duplicate ID/equivalent marker skip count wrong");
        Check(plan.SkippedMarkers.Any(s => s.Marker.Id == 4 && s.Reason == SteamMarkerSkipReason.MissingFragments), "missing fragment skip reason wrong");
        Check(plan.SkippedMarkers.Any(s => s.Marker.Id == 6 && s.Reason == SteamMarkerSkipReason.OutsideRetainedBuffer), "outside buffer skip reason wrong");
        Check(plan.SkippedMarkers.Any(s => s.Marker.Id == 7 && s.Reason == SteamMarkerSkipReason.FilteredOut), "priority filter skip reason wrong");
        Check(plan.SkippedMarkers.Any(s => s.Marker.Id == 8 && s.Reason == SteamMarkerSkipReason.InvalidTimestamp), "negative timestamp skip reason wrong");

        // Direct standalone MPD planning (no gamerecording.pb).
        var directPlan = SteamHighlightPlanner.PlanForMpd(
            730, "Counter-Strike 2", "direct-tl", DateTimeOffset.UtcNow, manifest1,
            [new(99, 4500, "event", "cs-kill", "Direct Kill", "", "direct-tl", DurationMs: 4000)],
            new SteamHighlightPlanOptions(PrePaddingSeconds: 1, PostPaddingSeconds: 1));
        Check(directPlan.Windows.Count == 1 &&
            directPlan.Windows[0].TimingConfidence == SteamMarkerTimingConfidence.DirectMpdMedia &&
            directPlan.Windows[0] is { FirstFragment: 2, LastFragment: 4 },
            "direct MPD range-event planning failed");
    }

    private static async Task VerifyExporterAndManifestAsync()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "steam")).FullName;
        var outDir = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName;
        var rec = WriteSyntheticRecording(root, "bg_730_20261110_010000", firstNumber: 3, durationSeconds: 12, fragments: [3, 4, 5, 6], audioTracks: 2);
        var manifest = SteamMpdManifest.Read(rec);
        var span = new SteamRecordingSpanInfo("bg_730_20261110_010000", rec, manifest.MpdPath, 106_000, 118_000, 100_000, 12_000, manifest);
        var timeline = new SteamGameTimeline("timeline_73020261110_010000", 730, "Counter-Strike 2", SteamAppIdSource.ExplicitGameRule,
            DateTimeOffset.FromUnixTimeSeconds(1794274310), DateTimeOffset.FromUnixTimeSeconds(1794274430), 120_000,
            [
                new(1, 107_500, "event", "cs-kill", "Double Kill", "Mirage", "timeline_73020261110_010000", Priority: 3),
                new(2, 109_000, "event", "cs-kill", "Triple Kill", "Mirage", "timeline_73020261110_010000", Priority: 3),
                new(3, 50_000, "event", "cs-kill", "Expired Kill", "", "timeline_73020261110_010000", Priority: 2)
            ],
            [span]);

        var plan = SteamHighlightPlanner.Plan(timeline, new SteamHighlightPlanOptions(PrePaddingSeconds: 2, PostPaddingSeconds: 2));
        Check(plan.Windows.Count == 1 && plan.SkippedMarkerCount == 1, "expected 1 merged window and 1 expired skip");

        var argsSeen = new List<(string Tool, string[] Args)>();
        bool nullDecodeCalled = false;
        double startPts = 6.01;
        string failMode = "";

        var fakeMedia = new MediaTools("", (tool, arguments, _, _) =>
        {
            var a = arguments.ToArray();
            argsSeen.Add((tool, a));
            if (tool == "ffmpeg")
            {
                if (a.Contains("null"))
                {
                    nullDecodeCalled = true;
                    if (failMode == "decode") throw new IOException("decode error");
                    return Task.FromResult("");
                }
                if (failMode == "ffmpeg") throw new IOException("ffmpeg failed");
                var inputs = a.Select((p, i) => (p, i)).Where(x => x.p == "-i").Select(x => a[x.i + 1]).ToArray();
                Check(inputs.Length == 3, "expected 1 video + 2 audio track inputs");
                Check(a.Contains("-c") && a.Contains("copy") && a.Contains("+faststart") && a.Contains("1:a:0") && a.Contains("2:a:0"),
                    "stream-copy FFmpeg arguments missing multi-audio or faststart flags");
                File.WriteAllText(a[^1], "synthetic-mp4-payload-verified");
                return Task.FromResult("");
            }
            if (a.Contains("stream=start_time"))
                return Task.FromResult(FormattableString.Invariant($$"""{"streams":[{"start_time":"{{startPts}}"}]}"""));
            if (failMode == "badtracks")
                return Task.FromResult("""{"format":{"duration":"6.0"},"streams":[{"codec_type":"video"},{"codec_type":"audio"}]}""");
            if (failMode == "badduration")
                return Task.FromResult("""{"format":{"duration":"9.5"},"streams":[{"codec_type":"video"},{"codec_type":"audio"},{"codec_type":"audio"}]}""");
            return Task.FromResult("""{"format":{"duration":"6.05"},"streams":[{"codec_type":"video"},{"codec_type":"audio"},{"codec_type":"audio"}]}""");
        });

        var exporter = new SteamHighlightExporter(fakeMedia);
        var result = await exporter.ExportPlanAsync(plan, outDir, "CS2-Highlights",
            new SteamExportOptions(WriteManifest: true, WriteBatchManifest: true, VerifyDecode: true), root);

        Check(result is { ExportedClips: 1, IncludedEvents: 2, SkippedEvents: 1 } && nullDecodeCalled,
            "batch export result counts or decode verification failed");
        var exported = result.Clips[0];
        Check(File.Exists(exported.ClipPath) && exported.ManifestPath is not null && File.Exists(exported.ManifestPath),
            "exported clip or manifest file missing");
        Check(result.BatchManifestPath is not null && File.Exists(result.BatchManifestPath),
            "batch import manifest missing");

        // Verify manifest contents and cryptographic integrity!
        Check(SteamClipManifest.VerifyIntegrity(exported.ManifestPath!, out var integrityError),
            "manifest integrity check failed: " + integrityError);
        var loaded = SteamClipManifest.Read(exported.ManifestPath!);
        Check(loaded is { SchemaVersion: 1, Experimental: true, AppId: 730, GameName: "Counter-Strike 2", AppIdSource: "ExplicitGameRule" } &&
            loaded.Output is { StreamCopy: true, DecodeVerified: true, Verified: true, VideoTracks: 1, AudioTracks: 2 } &&
            loaded.Events.Count == 2 && loaded.Events[0].ClipOffsetMs == 1500 && loaded.Events[1].ClipOffsetMs == 3000,
            "loaded clip manifest metadata mismatch");
        var batch = SteamImportBatchManifest.Read(result.BatchManifestPath!);
        Check(batch is { ExportedClips: 1, IncludedEvents: 2, SkippedEvents: 1 } &&
            batch.Skipped.Single().Reason == nameof(SteamMarkerSkipReason.OutsideRetainedBuffer),
            "batch import manifest summary mismatch");

        // Tamper detection!
        var originalBytes = File.ReadAllBytes(exported.ClipPath);
        File.WriteAllText(exported.ClipPath, "TAMPERED-mp4-payload-verified!");
        Check(!SteamClipManifest.VerifyIntegrity(exported.ManifestPath!, out var tamperError) &&
            tamperError!.Contains("SHA-256", StringComparison.OrdinalIgnoreCase),
            "manifest integrity did not catch tampered clip");
        File.WriteAllBytes(exported.ClipPath, originalBytes);
        Check(SteamClipManifest.VerifyIntegrity(exported.ManifestPath!, out _), "restored clip should pass integrity again");

        // Failure safety: bad PTS, bad track count, bad duration, decode failure, overwrite refusal -> zero leaked files or manifests!
        foreach (var scenario in new[] { "pts", "badtracks", "badduration", "decode", "ffmpeg" })
        {
            failMode = scenario == "pts" ? "" : scenario;
            startPts = scenario == "pts" ? 0.0 : 6.01;
            var failDest = Path.Combine(outDir, $"fail-{scenario}.mp4");
            await RejectAsync<Exception>(() => exporter.ExportWindowAsync(timeline, plan.Windows[0], failDest, plan.Options,
                new SteamExportOptions(WriteManifest: true, VerifyDecode: true), root));
            Check(!File.Exists(failDest) && !File.Exists(SteamClipManifest.ManifestPathFor(failDest)),
                $"failed scenario '{scenario}' left clip or manifest behind");
        }
        failMode = "";
        startPts = 6.01;
        await RejectAsync<IOException>(() => exporter.ExportWindowAsync(timeline, plan.Windows[0], exported.ClipPath, plan.Options,
            new SteamExportOptions(WriteManifest: true), root));
        Check(!Directory.EnumerateFiles(outDir, ".meh-*").Any(), "temporary files leaked in output directory");
    }

    private static async Task VerifyDirectRangeExportAsync()
    {
        using var temp = new TempDirectory();
        var rec = WriteSyntheticRecording(temp.Path, "bg_730_20261110_010000", firstNumber: 1, durationSeconds: 15, fragments: [1, 2, 3, 4, 5], audioTracks: 1);
        var manifest = SteamMpdManifest.Read(rec);
        var plan = SteamHighlightPlanner.PlanForMpd(730, "Counter-Strike 2", "tl-direct", DateTimeOffset.UtcNow, manifest,
            [new(1, 6500, "event", "cs-kill", "Direct Event", "", "tl-direct")],
            new SteamHighlightPlanOptions(PrePaddingSeconds: 2, PostPaddingSeconds: 2));

        string[]? capturedFfmpeg = null;
        var fakeMedia = new MediaTools("", (tool, arguments, _, _) =>
        {
            var a = arguments.ToArray();
            if (tool == "ffmpeg")
            {
                capturedFfmpeg = a;
                File.WriteAllText(a[^1], "direct-stream-copy-payload");
                return Task.FromResult("");
            }
            return Task.FromResult("""{"format":{"duration":"6.0"},"streams":[{"codec_type":"video"},{"codec_type":"audio"}]}""");
        });

        var dest = Path.Combine(temp.Path, "direct.mp4");
        var clip = await new SteamHighlightExporter(fakeMedia).ExportDirectRangeAsync(
            manifest.MpdPath, dest, plan.Timeline, plan.Windows[0], plan.Options,
            new SteamExportOptions(WriteManifest: true), temp.Path);

        Check(capturedFfmpeg is not null && capturedFfmpeg.Contains("-ss") && capturedFfmpeg.Contains("0:v:0") &&
            capturedFfmpeg.Contains("0:a?") && capturedFfmpeg.Contains("copy") && capturedFfmpeg.Contains("+faststart"),
            "direct stream-copy FFmpeg args did not match expected spec");
        Check(clip.ManifestPath is not null && SteamClipManifest.VerifyIntegrity(clip.ManifestPath, out _),
            "direct stream-copy manifest failed verification");
    }

    /// <summary>Real FFmpeg/ffprobe end-to-end test using 100% synthetic lavfi testsrc + sine DASH fragments (zero copyrighted media).</summary>
    public static async Task RunRealFfmpegIntegration()
    {
        using var temp = new TempDirectory();
        var steamRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "steam-recordings")).FullName;
        var outputDir = Directory.CreateDirectory(Path.Combine(temp.Path, "exported-clips")).FullName;
        const ulong appId = 730;
        const string timelineId = "timeline_73020261110_013150";
        const string recordingId = "bg_730_20261110_013318";
        var recDir = Directory.CreateDirectory(Path.Combine(steamRoot, "video", recordingId)).FullName;
        var timelinesDir = Directory.CreateDirectory(Path.Combine(steamRoot, "timelines")).FullName;

        string ffmpegBin = OperatingSystem.IsWindows() ? MediaTools.Resolve("", "ffmpeg") : "ffmpeg";
        string ffprobeBin = OperatingSystem.IsWindows() ? MediaTools.Resolve("", "ffprobe") : "ffprobe";

        // Generate a real 9-second synthetic DASH recording (3x 3-second fMP4 chunks, H.264 + stereo AAC) matching Steam's exact layout!
        await MediaTools.RunAsync(ffmpegBin, [
            "-nostdin", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=size=320x180:rate=30:duration=9",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=9",
            "-map", "0:v:0", "-map", "1:a:0",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "90", "-keyint_min", "90", "-sc_threshold", "0",
            "-c:a", "aac", "-ac", "2", "-ar", "48000", "-b:a", "128k",
            "-f", "dash", "-seg_duration", "3", "-use_template", "1", "-use_timeline", "0",
            "-init_seg_name", "init-stream$RepresentationID$.m4s",
            "-media_seg_name", "chunk-stream$RepresentationID$-$Number%05d$.m4s",
            Path.Combine(recDir, "session.mpd")
        ], TimeSpan.FromSeconds(60), default);

        // Snapshot source hashes to prove Steam's original fragments are NEVER modified.
        var sourceFiles = Directory.EnumerateFiles(recDir).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var beforeHashes = sourceFiles.ToDictionary(p => p, p => SHA256.HashData(File.ReadAllBytes(p)));

        // Write matching gamerecording.pb & timeline JSON with two events (one covered at 4.5s -> chunk 2, one expired at 50s).
        File.WriteAllBytes(Path.Combine(steamRoot, "gamerecording.pb"),
            Message(1, Text(1, timelineId), Number(2, appId), Number(3, 1794274310), Number(4, 15000),
                Message(5, Text(1, recordingId), Number(2, 10000), Number(3, 9000), Number(10, 10000))));
        File.WriteAllText(Path.Combine(timelinesDir, timelineId + ".json"), """
            {
              "daterecorded": "1794274310",
              "endtime": "60000",
              "entries": [
                {"id": "1", "type": "event", "time": "14500", "icon": "cs-kill", "title": "Synthetic Kill", "description": "Lavfi test pattern", "priority": 3},
                {"id": "2", "type": "event", "time": "55000", "icon": "cs-kill", "title": "Expired Kill", "priority": 2}
              ]
            }
            """);

        var catalog = SteamTimelineReader.Read(steamRoot, new SteamTimelineReadOptions(
            AppIdFilter: appId,
            SteamCatalog: [new SteamGame("Counter-Strike 2", Path.Combine(temp.Path, "CS2"), appId)]));
        Check(catalog.Timelines.Count == 1, "real synthetic MPD catalog read failed");

        var plan = SteamHighlightPlanner.Plan(catalog.Timelines[0], new SteamHighlightPlanOptions(PrePaddingSeconds: 1, PostPaddingSeconds: 1));
        Check(plan.Windows.Count == 1 && plan.SkippedMarkerCount == 1, "real synthetic MPD window plan count mismatch");

        var realTools = new MediaTools("", (tool, args, timeout, ct) =>
            MediaTools.RunAsync(tool == "ffmpeg" ? ffmpegBin : ffprobeBin, args, timeout, ct));
        var exporter = new SteamHighlightExporter(realTools);
        var result = await exporter.ExportPlanAsync(plan, outputDir, "CS2-Synthetic",
            new SteamExportOptions(WriteManifest: true, WriteBatchManifest: true, VerifyDecode: true), steamRoot);

        Check(result is { ExportedClips: 1, IncludedEvents: 1, SkippedEvents: 1 }, "real FFmpeg export counts mismatch");
        var clip = result.Clips[0];
        Check(clip.Media is { VideoTracks: 1, AudioTracks: 1, Duration: >= 2.5 and <= 9.5 }, $"unexpected exported clip duration/tracks: {clip.Media}");
        Check(clip.ManifestPath is not null, "real exported clip missing manifest path");
        var integrityOk = SteamClipManifest.VerifyIntegrity(clip.ManifestPath!, out var err);
        Check(integrityOk, "real exported clip failed manifest integrity: " + err);
        foreach (var (file, hash) in beforeHashes)
            Check(SHA256.HashData(File.ReadAllBytes(file)).SequenceEqual(hash), "source Steam file was modified: " + file);

        Console.WriteLine($"PASS real FFmpeg synthetic Steam Highlights Importer integration: exported {clip.Media.Duration:0.00}s MP4 ({clip.Manifest.Output.SizeBytes} bytes, sha256={clip.Manifest.Output.Sha256[..12]}…), 1 video / {clip.Media.AudioTracks} audio, decode & manifest verified.");
    }

    private static string WriteSyntheticRecording(string root, string id, int firstNumber, int durationSeconds, int[] fragments, int audioTracks)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "video", id)).FullName;
        var sb = new StringBuilder();
        sb.Append(FormattableString.Invariant($"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT{durationSeconds}S"><Period start="PT0S">"""));
        sb.Append(TrackXml(0, "video", firstNumber));
        for (int a = 1; a <= audioTracks; a++) sb.Append(TrackXml(a, "audio", firstNumber));
        sb.Append("</Period></MPD>");
        File.WriteAllText(Path.Combine(dir, "session.mpd"), sb.ToString());

        for (int t = 0; t <= audioTracks; t++)
        {
            File.WriteAllText(Path.Combine(dir, $"init-stream{t}.m4s"), $"init{t}|");
            foreach (int f in fragments)
                File.WriteAllText(Path.Combine(dir, FormattableString.Invariant($"chunk-stream{t}-{f:D5}.m4s")), $"{t}-{f}|");
        }
        return dir;

        static string TrackXml(int repId, string kind, int first) => FormattableString.Invariant($$"""
            <AdaptationSet contentType="{{kind}}"><Representation id="{{repId}}">
              <SegmentTemplate timescale="1000000" duration="3000000" initialization="init-stream$RepresentationID$.m4s" media="chunk-stream$RepresentationID$-$Number%05d$.m4s" startNumber="{{first}}"/>
            </Representation></AdaptationSet>
            """);
    }

    private static byte[] Message(int field, params byte[][] fields) => Bytes(field, fields.SelectMany(x => x).ToArray());
    private static byte[] Text(int field, string text) => Bytes(field, Encoding.ASCII.GetBytes(text));
    private static byte[] Bytes(int field, byte[] value) => [.. Varint((ulong)((field << 3) | 2)), .. Varint((ulong)value.Length), .. value];
    private static byte[] Number(int field, ulong value) => [.. Varint((ulong)(field << 3)), .. Varint(value)];
    private static IEnumerable<byte> Varint(ulong v)
    {
        for (; v >= 128; v >>= 7) yield return (byte)(v | 128);
        yield return (byte)v;
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void RejectSync(Action action)
    {
        try { action(); throw new Exception("Expected exception was not thrown."); }
        catch (Exception ex) when (ex is not InvalidOperationException && ex.Message != "Expected exception was not thrown.") { }
    }
    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); throw new Exception("Expected " + typeof(T).Name); }
        catch (T) { }
    }
}
