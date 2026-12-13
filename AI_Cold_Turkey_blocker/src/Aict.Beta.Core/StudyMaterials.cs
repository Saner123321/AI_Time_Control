using System.Collections.Immutable;
using System.Text.Json;
using Aict.Core;

namespace Aict.Beta;

public sealed record StudyMaterials {
    public ImmutableArray<string> Files { get; init; } = [];
    public ImmutableArray<string> Folders { get; init; } = [];
    public ImmutableArray<string> Sites { get; init; } = [];
    public int IdleMinutes { get; init; } = 5;

    public static string SettingsPath(string runId) =>
        Path.ChangeExtension(DeviceSyncSettings.SettingsPath(runId), "materials.json");

    public static string SiteCachePath(string runId, byte[] key) =>
        Path.ChangeExtension(SettingsPath(runId), DeviceSyncEncryption.FilePrefix(key) + "sites.json");

    public static StudyMaterials ReadLocal(string runId) {
        string path = SettingsPath(runId);
        if (!File.Exists(path)) return new();
        var settings = PolicyJson.Parse<StudyMaterials>(File.ReadAllText(path));
        settings.Validate();
        return settings;
    }

    public static StudyMaterials ReadEffective(string runId, out bool receiving) {
        var local = ReadLocal(runId);
        string path = DeviceSyncSettings.SettingsPath(runId);
        receiving = false;
        if (!File.Exists(path)) return local;
        var pairing = PolicyJson.Parse<DeviceSyncSettings>(File.ReadAllText(path));
        if (pairing.PublishRules) return local;
        receiving = true;
        string cache = SiteCachePath(runId, pairing.Key());
        var sites = File.Exists(cache) ? PolicyJson.Parse<StudySites>(File.ReadAllText(cache)).Sites : [];
        ValidateSites(sites);
        return local with { Sites = sites };
    }

    public static string NormalizeSite(string value) {
        value = value.Trim();
        if (value.Length == 0 || value.Contains('*') || value.Contains('\\') || value.StartsWith('/') ||
            value.Length > 1 && value[1] == ':')
            throw new ArgumentException("请输入域名或具体的 HTTP(S) 页面地址。");
        return WebsitePattern.Normalize(value);
    }

    public static void ValidateSites(ImmutableArray<string> sites) {
        if (sites.IsDefault || sites.Length > 100 || sites.Any(site =>
                string.IsNullOrWhiteSpace(site) || site != NormalizeSite(site)))
            throw new ArgumentException("学习网站格式无效，最多可添加 100 条。");
    }

    public void Validate() {
        if (IdleMinutes is < 1 or > 60)
            throw new ArgumentException("请将自动暂停时间设为 1 至 60 分钟。");
        if (Files.IsDefault || Folders.IsDefault || Files.Length + Folders.Length > 500 ||
            Files.Concat(Folders).Any(path => string.IsNullOrWhiteSpace(path) ||
                !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path != Path.GetFullPath(path)))
            throw new ArgumentException("请使用本机磁盘的完整路径，最多可添加 500 个文件和文件夹。");
        ValidateSites(Sites);
    }

    public bool MatchesFile(string address) {
        if (!address.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsFile ||
            uri.Host.Length != 0 || uri.IsUnc || uri.AbsolutePath.EndsWith('/')) return false;
        string path = uri.LocalPath;
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.AsSpan(2).Contains(':')) return false;
        path = Path.GetFullPath(path);
        return Files.Contains(path, StringComparer.OrdinalIgnoreCase) ||
            Folders.Any(folder => path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));
    }

    public bool MatchesSite(string address) =>
        !Sites.IsEmpty && !BilibiliPlayback.IsPlayback(address) && !BilibiliPlayback.IsLiveRoom(address)
        && !YouTubeReview.IsPlayback(address) && WebsitePattern.In(Sites, address);

    // Only the local native host sees file URLs. The service receives an idle threshold on a match.
    public BrowserSample Apply(BrowserSample sample) {
        var clean = sample with { LocalStudyUrl = null, MaterialIdleMinutes = 0 };
        if (!sample.Focused || sample.ActiveTabId is null) return clean;
        try {
            bool matched = sample.Url is {} url ? MatchesSite(url)
                : sample.LocalStudyUrl is { Length: <= 8192 } local && MatchesFile(local);
            return matched ? clean with { MaterialIdleMinutes = IdleMinutes } : clean;
        } catch (Exception error) when (error is ArgumentException or FormatException or IOException or NotSupportedException) {
            return clean;
        }
    }
}

public sealed record StudySites(Guid DeviceId, ImmutableArray<string> Sites);

public sealed class MaterialObserver(string runId) {
    StudyMaterials current = new();
    long refreshAt;

    public StudyMaterials Current() {
        if (Environment.TickCount64 < refreshAt) return current;
        refreshAt = Environment.TickCount64 + 3000;
        try {
            current = StudyMaterials.ReadEffective(runId, out _);
        } catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or JsonException or FormatException or NotSupportedException) {
            current = new();
        }
        return current;
    }
}
