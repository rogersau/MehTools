using System.IO;
using System.Windows;
using System.Windows.Controls;
using JamesTools.Core.Configuration;
using JamesTools.Core.Platform;
using JamesTools.Core.Recording;
using JamesTools.Core.Sessions;

namespace JamesTools;

public partial class SteamWardogsWindow : Window
{
    private readonly Func<string> toolsFolder;
    private readonly Func<string?> discoverRecordingFolder;
    private readonly SteamHighlightSettings padding;
    private readonly Func<SteamWardogsTimeline, string, bool>? attachMontage;
    private readonly Func<IReadOnlyList<GameRule>>? configuredGamesProvider;
    private readonly Func<IReadOnlyList<SteamGame>>? steamCatalogProvider;
    private readonly Dictionary<string, HashSet<long>> includedByTimeline = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private IReadOnlyList<SteamGameTimeline> allTimelines = [];
    private GameSession? preferredSession;
    private string? root;
    private bool busy;
    private bool closed;
    private bool shuttingDown;
    private bool updatingFilters;
    private TaskCompletionSource? idle;

    internal SteamWardogsWindow(Func<string> toolsFolder, Func<string?>? discoverRecordingFolder = null, SteamHighlightSettings? preferences = null,
        GameSession? session = null, Func<SteamWardogsTimeline, string, bool>? attachMontage = null)
        : this(toolsFolder, discoverRecordingFolder, preferences, session, attachMontage, null, null)
    {
    }

    internal SteamWardogsWindow(Func<string> toolsFolder, Func<string?>? discoverRecordingFolder, SteamHighlightSettings? preferences,
        GameSession? session, Func<SteamWardogsTimeline, string, bool>? attachMontage,
        Func<IReadOnlyList<GameRule>>? configuredGamesProvider, Func<IReadOnlyList<SteamGame>>? steamCatalogProvider)
    {
        this.toolsFolder = toolsFolder;
        this.discoverRecordingFolder = discoverRecordingFolder ?? SteamGameDetector.FindGameRecordingDirectory;
        padding = (preferences ?? new()).Copy();
        preferredSession = session;
        this.attachMontage = attachMontage;
        this.configuredGamesProvider = configuredGamesProvider;
        this.steamCatalogProvider = steamCatalogProvider;
        InitializeComponent();
        var mergeInfo = padding.MergeGapSeconds > 0 ? $", merging gaps up to {padding.MergeGapSeconds}s" : "";
        PaddingText.Text = $"Clips include about {padding.BeforeSeconds}s before and {padding.AfterSeconds}s after each event{mergeInfo}, aligned to Steam fragments. Change timing in Recording settings.";
        Loaded += OnLoaded;
        Closed += (_, _) => { closed = true; lifetime.Cancel(); lifetime.Dispose(); };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        await RefreshAsync(preferSession: preferredSession is not null);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await RefreshAsync(preferSession: preferredSession is not null && TimelineBox.SelectedItem is null);

    internal async Task ReviewSessionAsync(GameSession session)
    {
        if (busy || closed) return;
        preferredSession = session;
        await RefreshAsync(preferSession: true);
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the folder shown in Steam → Settings → Game Recording" };
        if (Directory.Exists(root)) picker.InitialDirectory = root;
        if (picker.ShowDialog(this) != true) return;
        root = picker.FolderName;
        await RefreshAsync(preferSession: preferredSession is not null && TimelineBox.SelectedItem is null);
    }

    private Task RefreshAsync(bool preferSession = false) => RunAsync("Reading Steam timelines…", async token =>
    {
        var selectedAppId = (GameBox.SelectedItem as GameFilterRow)?.AppId;
        var selectedId = (TimelineBox.SelectedItem as TimelineRow)?.Timeline.Id;
        root ??= await Task.Run(discoverRecordingFolder, token);
        if (closed) return;
        FolderLabel.Text = root ?? "Steam recording folder not detected";
        GameBox.ItemsSource = null;
        TimelineBox.ItemsSource = null;
        allTimelines = [];
        if (root is null)
        {
            SteamStatus.Text = "Choose the folder shown in Steam → Settings → Game Recording.";
            return;
        }
        string path = root;
        var configuredGames = configuredGamesProvider?.Invoke();
        var catalog = await Task.Run(() =>
        {
            IReadOnlyList<SteamGame>? steamCatalog = null;
            if (steamCatalogProvider is not null)
            {
                try { steamCatalog = steamCatalogProvider(); }
                catch { steamCatalog = null; }
            }
            return SteamTimelineReader.Read(path, new SteamTimelineReadOptions(
                IncludeFootage: true,
                IncludeAchievements: true,
                SteamCatalog: steamCatalog,
                ConfiguredGames: configuredGames), token);
        }, token);
        if (closed) return;

        allTimelines = catalog.Timelines;
        var gameRows = new List<GameFilterRow> { new(null, $"All Steam games ({allTimelines.Count})") };
        foreach (var group in allTimelines.GroupBy(t => t.AppId).OrderBy(g => g.First().GameName, StringComparer.OrdinalIgnoreCase))
            gameRows.Add(new(group.Key, $"{group.First().GameName} ({group.Key}) · {group.Count()}"));

        updatingFilters = true;
        try
        {
            GameBox.ItemsSource = gameRows;
            GameBox.SelectedItem = gameRows.FirstOrDefault(g => g.AppId == selectedAppId) ?? gameRows[0];
        }
        finally { updatingFilters = false; }

        PopulateTimelines(preferSession, selectedId, catalog.UnreadableTimelines);
    });

    private void Game_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updatingFilters) return;
        PopulateTimelines(preferSession: false, selectedId: (TimelineBox.SelectedItem as TimelineRow)?.Timeline.Id, unreadableTimelines: 0);
    }

    private void PopulateTimelines(bool preferSession, string? selectedId, int unreadableTimelines)
    {
        var filterAppId = (GameBox.SelectedItem as GameFilterRow)?.AppId;
        var filtered = filterAppId is ulong appId
            ? allTimelines.Where(t => t.AppId == appId).ToArray()
            : allTimelines.ToArray();

        var rows = filtered.Select(t => new TimelineRow(t, ToDisplayEvents(t))).ToArray();
        TimelineBox.ItemsSource = rows;

        if (preferSession && preferredSession is { } session)
        {
            var matched = MatchHistoricalGameTimeline(session, filtered);
            TimelineBox.SelectedItem = rows.FirstOrDefault(row => row.Timeline.Id == matched?.Id);
            if (matched is null && rows.Length > 0)
                SteamStatus.Text = "No unique Steam timeline matched this session. You can choose a Steam session by date and time.";
        }
        else
        {
            TimelineBox.SelectedItem = rows.FirstOrDefault(row => row.Timeline.Id == selectedId) ??
                rows.FirstOrDefault(row => row.Events.Any(ev => ev.HasFootage)) ??
                rows.FirstOrDefault(row => row.Events.Count > 0) ??
                rows.FirstOrDefault();
        }

        if (rows.Length == 0)
        {
            UpdateEventRows();
            SteamStatus.Text = "No Steam recordings found. Enable Game Recording in Steam and refresh after playing.";
        }
        if (unreadableTimelines > 0)
            SteamStatus.Text += $" {unreadableTimelines} timeline file(s) could not be read.";
    }

    private static IReadOnlyList<SteamWardogsEvent> ToDisplayEvents(SteamGameTimeline timeline)
    {
        var seen = new HashSet<long>();
        var list = new List<SteamWardogsEvent>();
        foreach (var marker in timeline.Markers)
        {
            if (timeline.AppId == SteamAppIdMapper.WardogsAppId &&
                marker.Type == "event" &&
                !marker.Icon.StartsWith("wd-", StringComparison.Ordinal))
                continue;
            if (!seen.Add(marker.Id)) continue;
            list.Add(new SteamWardogsEvent(
                marker.Id,
                marker.TimelineMs,
                marker.Title,
                marker.Description,
                marker.Icon,
                timeline.HasUniqueFootage(marker.TimelineMs)));
        }
        return list;
    }

    private static SteamGameTimeline? MatchHistoricalGameTimeline(GameSession session, IReadOnlyList<SteamGameTimeline> timelines)
    {
        if (session.Status is not (SessionStatus.Completed or SessionStatus.Interrupted or SessionStatus.WatchingStopped) ||
            session.EndedUtc is not { } ended || ended <= session.StartedUtc)
            return null;
        var start = new DateTimeOffset(session.StartedUtc.ToUniversalTime());
        var end = new DateTimeOffset(ended.ToUniversalTime());
        var minimumOverlap = (end - start) / 2;
        var matches = timelines.Where(t => t.EndedAt is { } steamEnd &&
            t.RecordedAt <= start.AddSeconds(35) &&
            (steamEnd - end).Duration() <= TimeSpan.FromSeconds(90) &&
            (steamEnd < end ? steamEnd : end) - (t.RecordedAt > start ? t.RecordedAt : start) >= minimumOverlap)
            .Take(2).ToArray();
        return matches is [var only] ? only : null;
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateEventRows();

    private TimelineRow? SelectedTimelineRow => TimelineBox.SelectedItem as TimelineRow;
    private SteamGameTimeline? SelectedTimeline => SelectedTimelineRow?.Timeline;

    private HashSet<long> IncludedEvents(TimelineRow timelineRow)
    {
        if (!includedByTimeline.TryGetValue(timelineRow.Timeline.Id, out var included))
            includedByTimeline[timelineRow.Timeline.Id] = included = timelineRow.Events.Where(ev => ev.HasFootage).Select(ev => ev.Id).ToHashSet();
        return included;
    }

    private void UpdateEventRows()
    {
        if (EventsTable is null || FilterBox is null || TimelineBox is null) return;
        long? currentId = (EventsTable.SelectedItem as EventRow)?.Event.Id;
        var timelineRow = SelectedTimelineRow;
        var included = timelineRow is null ? new HashSet<long>() : IncludedEvents(timelineRow);
        if (timelineRow is not null)
            included.IntersectWith(timelineRow.Events.Where(ev => ev.HasFootage).Select(ev => ev.Id));

        var rows = (timelineRow?.Events ?? []).Where(ev => FilterBox.SelectedIndex switch
        {
            1 => ev.Category == SteamWardogsEventCategory.Kills,
            2 => ev.Category == SteamWardogsEventCategory.Assists,
            3 => ev.Category == SteamWardogsEventCategory.Revives,
            4 => ev.Category == SteamWardogsEventCategory.Other,
            _ => true
        }).Select(ev => new EventRow(ev, included.Contains(ev.Id))).ToArray();

        EventsTable.ItemsSource = rows;
        EventsTable.SelectedItem = rows.FirstOrDefault(row => row.Event.Id == currentId) ?? rows.FirstOrDefault();
        UpdateControls();
        if (timelineRow is null) return;
        SteamStatus.Text = timelineRow.Events.Count == 0
            ? $"Steam saved no event markers for this {timelineRow.Timeline.GameName} session."
            : rows.Length == 0 ? "No events match this filter."
            : $"{rows.Length} event(s), {rows.Count(row => row.Event.HasFootage)} with matched footage ({timelineRow.Timeline.GameName} · AppID {timelineRow.Timeline.AppId}).";
    }

    private void Event_Changed(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void EventIncluded_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTimelineRow is not { } timelineRow ||
            sender is not System.Windows.Controls.CheckBox { DataContext: EventRow { Event.HasFootage: true } row } check) return;
        var included = IncludedEvents(timelineRow);
        row.Included = check.IsChecked == true;
        if (row.Included) included.Add(row.Event.Id);
        else included.Remove(row.Event.Id);
        UpdateControls();
    }

    private void UseShownEvents_Click(object sender, RoutedEventArgs e) => ChangeSelection(clear: true, includeShown: true);
    private void IncludeShownEvents_Click(object sender, RoutedEventArgs e) => ChangeSelection(clear: false, includeShown: true);
    private void ClearEvents_Click(object sender, RoutedEventArgs e) => ChangeSelection(clear: true, includeShown: false);

    private void ChangeSelection(bool clear, bool includeShown)
    {
        if (SelectedTimelineRow is not { } timelineRow) return;
        var included = IncludedEvents(timelineRow);
        if (clear) included.Clear();
        if (includeShown)
            included.UnionWith(EventsTable.Items.OfType<EventRow>().Where(row => row.Event.HasFootage).Select(row => row.Event.Id));
        UpdateEventRows();
    }

    private async void Montage_Click(object sender, RoutedEventArgs e)
    {
        if (root is not { } recordingRoot || SelectedTimelineRow is not { Timeline: { EndedAt: not null, AppId: SteamAppIdMapper.WardogsAppId } timeline } timelineRow) return;
        long[] ids = IncludedEvents(timelineRow).ToArray();
        if (ids.Length == 0) return;
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save selected Steam events as one highlights video", Filter = "MP4 video (*.mp4)|*.mp4", DefaultExt = ".mp4",
            FileName = $"WARDOGS Steam highlights - {timeline.RecordedAt.LocalDateTime:yyyy-MM-dd HH-mm-ss}.mp4"
        };
        if (Directory.Exists(padding.OutputFolder)) picker.InitialDirectory = padding.OutputFolder;
        if (picker.ShowDialog(this) != true) return;
        string destination = picker.FileName;
        await RunAsync("Building a video from the checked Steam events…", async token =>
        {
            var wardogsTimeline = SteamWardogsLibrary.Read(recordingRoot, token).Timelines.SingleOrDefault(t => t.Id == timeline.Id)
                ?? throw new InvalidDataException("Steam's WARDOGS timeline changed before export.");
            var exporter = new SteamWardogsClips(new MediaTools(toolsFolder()));
            var progress = new Progress<string>(message =>
            {
                if (!closed && busy && !shuttingDown) SteamStatus.Text = message;
            });
            var result = await Task.Run(() => exporter.ExportMontageAsync(recordingRoot, wardogsTimeline, destination,
                padding.BeforeSeconds, padding.AfterSeconds, progress, selectedEventIds: ids, token: token), token);
            if (result.Path is null)
            {
                if (!closed) SteamStatus.Text = "No video saved. Steam no longer has footage for the selected events.";
                return;
            }
            string attachment;
            try { attachment = attachMontage?.Invoke(wardogsTimeline, result.Path) == true ? " Added to the matching Meh Tools session." : ""; }
            catch (Exception ex) { attachment = " Couldn't attach it to Sessions. " + ex.Message; }
            if (!closed)
                SteamStatus.Text = $"Saved {result.IncludedEvents} event(s) to {result.Path}." +
                    (result.SkippedEvents > 0 ? $" Skipped {result.SkippedEvents} without footage." : "") + attachment;
        });
    }

    private async void ImportClips_Click(object sender, RoutedEventArgs e)
    {
        if (root is not { } recordingRoot || SelectedTimelineRow is not { } timelineRow) return;
        var ids = IncludedEvents(timelineRow).ToHashSet();
        if (ids.Count == 0) return;
        var picker = new Microsoft.Win32.OpenFolderDialog { Title = "Choose folder for exported Steam highlight clips and manifests" };
        if (Directory.Exists(padding.OutputFolder)) picker.InitialDirectory = padding.OutputFolder;
        if (picker.ShowDialog(this) != true) return;
        string outputFolder = picker.FolderName;
        var timeline = timelineRow.Timeline;

        await RunAsync("Planning and exporting Steam highlight clips…", async token =>
        {
            var planOptions = new SteamHighlightPlanOptions(
                PrePaddingSeconds: padding.BeforeSeconds,
                PostPaddingSeconds: padding.AfterSeconds,
                MergeGapSeconds: padding.MergeGapSeconds,
                SelectedEventIds: ids);
            var refreshed = await Task.Run(() => SteamTimelineReader.Read(recordingRoot, new SteamTimelineReadOptions(
                AppIdFilter: timeline.AppId,
                IncludeFootage: true,
                IncludeAchievements: true,
                ConfiguredGames: configuredGamesProvider?.Invoke()), token).Timelines.SingleOrDefault(t => t.Id == timeline.Id), token)
                ?? throw new InvalidDataException("This Steam timeline is no longer available. Refresh the list.");
            var plan = SteamHighlightPlanner.Plan(refreshed, planOptions, token);
            if (plan.Windows.Count == 0)
            {
                if (!closed) SteamStatus.Text = "No clips exported. Steam no longer has matched footage for the selected events.";
                return;
            }
            var progress = new Progress<string>(message =>
            {
                if (!closed && busy && !shuttingDown) SteamStatus.Text = message;
            });
            var exporter = new SteamHighlightExporter(new MediaTools(toolsFolder()));
            var prefix = $"{refreshed.GameName}-{refreshed.RecordedAt.LocalDateTime:yyyyMMdd-HHmmss}";
            var result = await Task.Run(() => exporter.ExportPlanAsync(
                plan,
                outputFolder,
                prefix,
                new SteamExportOptions(WriteManifest: padding.WriteClipManifest, WriteBatchManifest: padding.WriteClipManifest),
                recordingRoot,
                progress,
                token), token);

            if (!closed)
            {
                var manifestNote = padding.WriteClipManifest ? " with verified .manifest.json files" : "";
                SteamStatus.Text = $"Exported {result.ExportedClips} clip(s) ({result.IncludedEvents} event(s)){manifestNote} to {outputFolder}." +
                    (result.SkippedEvents > 0 ? $" {result.SkippedEvents} skipped." : "");
            }
        });
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mehtools-steam-preview-{Guid.NewGuid():N}.mp4");
        await MakeClipAsync(path, preview: true);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTimelineRow is not { } row || EventsTable.SelectedItem is not EventRow marker) return;
        var safeGame = JamesTools.Core.Storage.RecordingFolderPlanner.SanitiseGameFolderName(row.Timeline.GameName);
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Steam highlight", Filter = "MP4 video (*.mp4)|*.mp4", DefaultExt = ".mp4",
            FileName = $"{safeGame}-Steam-{row.Timeline.RecordedAt.LocalDateTime:yyyyMMdd-HHmmss}-{marker.Event.Id}.mp4"
        };
        if (Directory.Exists(padding.OutputFolder)) picker.InitialDirectory = padding.OutputFolder;
        if (picker.ShowDialog(this) == true) await MakeClipAsync(picker.FileName, preview: false);
    }

    private Task MakeClipAsync(string path, bool preview)
    {
        if (root is not { } recordingRoot || SelectedTimelineRow is not { } timelineRow ||
            EventsTable.SelectedItem is not EventRow { Event.HasFootage: true } selected) return Task.CompletedTask;
        var timeline = timelineRow.Timeline;
        return RunAsync(preview ? "Preparing the event preview…" : "Saving Steam highlight…", async token =>
        {
            bool previewOpened = false;
            try
            {
                string tools = toolsFolder();
                var refreshed = await Task.Run(() => SteamTimelineReader.Read(recordingRoot, new SteamTimelineReadOptions(
                    AppIdFilter: timeline.AppId,
                    IncludeFootage: true,
                    IncludeAchievements: true,
                    ConfiguredGames: configuredGamesProvider?.Invoke()), token).Timelines.SingleOrDefault(t => t.Id == timeline.Id), token)
                    ?? throw new InvalidDataException("Steam no longer has uniquely matched footage for this event. Refresh the list.");
                var planOptions = new SteamHighlightPlanOptions(
                    PrePaddingSeconds: padding.BeforeSeconds,
                    PostPaddingSeconds: padding.AfterSeconds,
                    MergeGapSeconds: 0,
                    SelectedEventIds: new HashSet<long> { selected.Event.Id });
                var plan = SteamHighlightPlanner.Plan(refreshed, planOptions, token);
                if (plan.Windows.Count != 1)
                    throw new InvalidDataException("Steam no longer has uniquely matched footage for this event. Refresh the list.");

                var exporter = new SteamHighlightExporter(new MediaTools(tools));
                var clip = await Task.Run(() => exporter.ExportWindowAsync(
                    refreshed,
                    plan.Windows[0],
                    path,
                    planOptions,
                    new SteamExportOptions(WriteManifest: !preview && padding.WriteClipManifest, WriteBatchManifest: false),
                    recordingRoot,
                    token), token);
                if (closed) return;
                if (preview)
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(clip.ClipPath) { UseShellExecute = true });
                    previewOpened = true;
                    SteamStatus.Text = "Opened preview clip in your default video player.";
                }
                else
                {
                    var manifestNote = clip.ManifestPath is not null ? " + verified manifest" : "";
                    SteamStatus.Text = $"Saved {clip.Media.Duration:0.#} seconds{manifestNote} to {clip.ClipPath}.";
                }
            }
            finally { if (preview && !previewOpened) DeletePreview(path); }
        });
    }

    private async Task RunAsync(string message, Func<CancellationToken, Task> action)
    {
        if (busy || closed || shuttingDown) return;
        busy = true;
        var operation = idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SteamStatus.Text = message;
        UpdateControls();
        try { await action(lifetime.Token); }
        catch (OperationCanceledException) when (closed || shuttingDown) { }
        catch (Exception ex)
        {
            if (!closed) SteamStatus.Text = ex.Message;
        }
        finally
        {
            busy = false;
            if (!closed) UpdateControls();
            operation.TrySetResult();
        }
    }

    internal async Task ShutdownAsync()
    {
        if (closed || shuttingDown) return;
        shuttingDown = true;
        UpdateControls();
        lifetime.Cancel();
        if (idle is { } operation) await operation.Task;
        if (closed) return;
        if (!closed) Close();
    }

    private void UpdateControls()
    {
        if (PreviewButton is null) return;
        var enabled = !busy && !shuttingDown;
        BrowseFolder.IsEnabled = RefreshButton.IsEnabled = GameBox.IsEnabled = TimelineBox.IsEnabled = FilterBox.IsEnabled = EventsTable.IsEnabled = enabled;
        PreviewButton.IsEnabled = ExportButton.IsEnabled = enabled && EventsTable.SelectedItem is EventRow { Event.HasFootage: true };
        var timelineRow = SelectedTimelineRow;
        var timeline = timelineRow?.Timeline;
        int count = timelineRow is null ? 0 : IncludedEvents(timelineRow).Count;
        bool hasShown = EventsTable.Items.OfType<EventRow>().Any(row => row.Event.HasFootage);
        UseShownEventsButton.IsEnabled = IncludeShownEventsButton.IsEnabled = enabled && hasShown;
        ClearEventsButton.IsEnabled = enabled && count > 0;
        ImportClipsButton.IsEnabled = enabled && count > 0;
        MontageButton.IsEnabled = enabled && count > 0 && timeline?.EndedAt is not null && timeline.AppId == SteamAppIdMapper.WardogsAppId;
        SelectedEventCount.Text = timeline?.EndedAt is null && count > 0
            ? $"{count} checked · waiting for Steam to finalize" : $"{count} checked across all filters";
    }

    private static void DeletePreview(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record GameFilterRow(ulong? AppId, string Label);

    private sealed record TimelineRow(SteamGameTimeline Timeline, IReadOnlyList<SteamWardogsEvent> Events)
    {
        public string Label => $"{Timeline.GameName} ({Timeline.AppId}) · {Timeline.RecordedAt.LocalDateTime:g} · {Events.Count} event(s)";
    }

    private sealed class EventRow(SteamWardogsEvent gameEvent, bool included)
    {
        public SteamWardogsEvent Event { get; } = gameEvent;
        public bool Included { get; set; } = included;
        public string Time => $"{Event.TimelineMs / 3600000:00}:{Event.TimelineMs / 60000 % 60:00}:{Event.TimelineMs / 1000 % 60:00}.{Event.TimelineMs % 1000:000}";
        public string Coverage => Event.HasFootage ? "Available" : "Unavailable";
    }
}
