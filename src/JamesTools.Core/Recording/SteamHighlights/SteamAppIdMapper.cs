using System.Globalization;
using System.Text.RegularExpressions;
using JamesTools.Core.Configuration;
using JamesTools.Core.Platform;

namespace JamesTools.Core.Recording;

public enum SteamAppIdSource
{
    ExplicitGameRule,
    SteamManifest,
    KnownGameFallback
}

public sealed record SteamAppIdMapping(ulong AppId, string GameName, SteamAppIdSource Source, string? InstallDirectory = null);

/// <summary>Explicit Steam AppID mapping from configured game rules, Steam app manifests, and curated fallbacks.</summary>
public static class SteamAppIdMapper
{
    public const ulong WardogsAppId = 1867240;

    private static readonly Regex TimelineIdPattern = new(
        @"\Atimeline_([1-9][0-9]{0,9})([0-9]{4})([0-9]{2})([0-9]{2})_([0-9]{2})([0-9]{2})([0-9]{2})\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex RecordingIdPattern = new(
        @"\A(?:bg|clip)_([1-9][0-9]{0,9})_([0-9]{4})([0-9]{2})([0-9]{2})_([0-9]{2})([0-9]{2})([0-9]{2})\z",
        RegexOptions.CultureInvariant);

    public static IReadOnlyDictionary<ulong, string> KnownAppNames { get; } = new Dictionary<ulong, string>
    {
        [WardogsAppId] = "WARDOGS"
    };

    public static bool TryParseTimelineAppId(string? timelineId, out ulong appId)
    {
        appId = 0;
        if (string.IsNullOrWhiteSpace(timelineId)) return false;
        var match = TimelineIdPattern.Match(timelineId);
        if (!match.Success || !IsValidTimestamp(match)) return false;
        return ulong.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            && appId is > 0 and <= uint.MaxValue;
    }

    public static bool TryParseRecordingAppId(string? recordingId, out ulong appId)
    {
        appId = 0;
        if (string.IsNullOrWhiteSpace(recordingId)) return false;
        var match = RecordingIdPattern.Match(recordingId);
        if (!match.Success || !IsValidTimestamp(match)) return false;
        return ulong.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out appId)
            && appId is > 0 and <= uint.MaxValue;
    }

    public static SteamAppIdMapping? Resolve(GameRule game, IReadOnlyList<SteamGame>? steamCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (game.SteamAppId is ulong explicitId && explicitId is > 0 and <= uint.MaxValue)
        {
            var manifestMatch = FindCatalogMatchByAppId(explicitId, steamCatalog)
                ?? FindCatalogMatchByExecutable(game.ExecutablePath, steamCatalog);
            var name = !string.IsNullOrWhiteSpace(game.Name)
                ? game.Name.Trim()
                : manifestMatch?.Name ?? KnownAppNames.GetValueOrDefault(explicitId) ?? $"Steam App {explicitId}";
            return new(explicitId, name, SteamAppIdSource.ExplicitGameRule, manifestMatch?.RootDirectory);
        }

        if (FindCatalogMatchByExecutable(game.ExecutablePath, steamCatalog) is { AppId: ulong manifestId } steamGame &&
            manifestId is > 0 and <= uint.MaxValue)
        {
            var name = !string.IsNullOrWhiteSpace(game.Name) ? game.Name.Trim() : steamGame.Name;
            return new(manifestId, name, SteamAppIdSource.SteamManifest, steamGame.RootDirectory);
        }

        if (SteamWardogsLibrary.IsWardogs(game.Name, game.ExecutablePath))
        {
            var name = !string.IsNullOrWhiteSpace(game.Name) ? game.Name.Trim() : KnownAppNames[WardogsAppId];
            return new(WardogsAppId, name, SteamAppIdSource.KnownGameFallback);
        }

        return null;
    }

    public static SteamAppIdMapping? ResolveForExecutable(
        string? executablePath,
        IReadOnlyList<SteamGame>? steamCatalog = null,
        IReadOnlyList<GameRule>? configuredGames = null,
        string? displayName = null)
    {
        if (!string.IsNullOrWhiteSpace(executablePath) && configuredGames is not null)
        {
            var configured = configuredGames.FirstOrDefault(g =>
                ExecutablePathRules.EqualsPath(g.ExecutablePath, executablePath) ||
                string.Equals(NormalizeForComparison(g.ExecutablePath), NormalizeForComparison(executablePath), StringComparison.OrdinalIgnoreCase));
            if (configured is not null)
                return Resolve(configured, steamCatalog);
        }

        if (FindCatalogMatchByExecutable(executablePath, steamCatalog) is { AppId: ulong manifestId } steamGame &&
            manifestId is > 0 and <= uint.MaxValue)
            return new(manifestId, string.IsNullOrWhiteSpace(displayName) ? steamGame.Name : displayName.Trim(), SteamAppIdSource.SteamManifest, steamGame.RootDirectory);

        if (SteamWardogsLibrary.IsWardogs(displayName, executablePath))
            return new(WardogsAppId, string.IsNullOrWhiteSpace(displayName) ? KnownAppNames[WardogsAppId] : displayName.Trim(), SteamAppIdSource.KnownGameFallback);

        return null;
    }

    public static (string Name, SteamAppIdSource? Source) ResolveGameName(
        ulong appId,
        IReadOnlyList<SteamGame>? steamCatalog = null,
        IReadOnlyList<GameRule>? configuredGames = null)
    {
        if (configuredGames is not null)
        {
            var rule = configuredGames.FirstOrDefault(g => g.SteamAppId == appId && !string.IsNullOrWhiteSpace(g.Name));
            if (rule is not null) return (rule.Name.Trim(), SteamAppIdSource.ExplicitGameRule);
        }

        var manifest = FindCatalogMatchByAppId(appId, steamCatalog);
        if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Name))
            return (manifest.Name.Trim(), SteamAppIdSource.SteamManifest);

        if (KnownAppNames.TryGetValue(appId, out var known))
            return (known, SteamAppIdSource.KnownGameFallback);

        return ($"Steam App {appId}", null);
    }

    private static SteamGame? FindCatalogMatchByAppId(ulong appId, IReadOnlyList<SteamGame>? catalog)
        => catalog?.FirstOrDefault(g => g.AppId == appId);

    private static SteamGame? FindCatalogMatchByExecutable(string? executablePath, IReadOnlyList<SteamGame>? catalog)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || catalog is null || catalog.Count == 0) return null;
        var normalizedExe = NormalizeForComparison(executablePath);
        if (normalizedExe is null) return null;

        SteamGame? best = null;
        int bestLength = -1;
        foreach (var game in catalog)
        {
            if (game.AppId is not (> 0 and <= uint.MaxValue)) continue;
            var normalizedRoot = NormalizeForComparison(game.RootDirectory);
            if (normalizedRoot is null || normalizedRoot.Length <= bestLength) continue;
            if (IsChildPath(normalizedExe, normalizedRoot))
            {
                best = game;
                bestLength = normalizedRoot.Length;
            }
        }
        return best;
    }

    private static string? NormalizeForComparison(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim().Replace('\\', '/').TrimEnd('/');
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool IsChildPath(string path, string root)
        => path.Length > root.Length &&
           path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
           path[root.Length] == '/';

    private static bool IsValidTimestamp(Match match)
    {
        return int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year) &&
               int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int month) &&
               int.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int day) &&
               int.TryParse(match.Groups[5].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int hour) &&
               int.TryParse(match.Groups[6].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minute) &&
               int.TryParse(match.Groups[7].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int second) &&
               year is >= 2000 and <= 2100 && month is >= 1 and <= 12 &&
               day >= 1 && day <= DateTime.DaysInMonth(year, month) &&
               hour is >= 0 and <= 23 && minute is >= 0 and <= 59 && second is >= 0 and <= 59;
    }
}
