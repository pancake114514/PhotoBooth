using System.Text.Json;
using System.Text.RegularExpressions;
using PhotoBooth.Core.Models;

namespace PhotoBooth.Core.Services;

public sealed partial class SettingsService
{
    private static readonly HashSet<string> ThemeModes = ["system", "light", "dark"];
    private static readonly HashSet<string> WheelModes = ["navigate", "zoom"];
    private static readonly HashSet<string> DoubleClickModes = ["fullscreen", "actual"];
    private static readonly HashSet<int> SlideshowIntervals = [2000, 3000, 5000, 8000];
    private static readonly HashSet<string> SidePanelModes = ["open", "closed", "remember"];
    private static readonly HashSet<string> BasemapIds = ["amap", "amap-sat", "osm", "arcgis"];
    private static readonly HashSet<string> DefaultBasemapModes = ["amap", "amap-sat", "osm", "arcgis", "remember"];
    private static readonly HashSet<string> ProxyModes = ["system", "custom"];
    private static readonly HashSet<string> AutoScanModes = ["off", "active", "all"];
    private static readonly HashSet<int> PreviewCacheLimits = [200, 500, 1024];
    private static readonly HashSet<string> DiskIoModes = ["hdd", "balanced", "ssd"];
    private static readonly HashSet<string> ProxySchemes = ["http", "https", "socks5", "socks5h", "socks4"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    private string _settingsFile = "";
    private AppSettings _current = new();

    public event Action<AppSettings>? SettingsChanged;

    [GeneratedRegex(@"^[a-zA-Z0-9._:\[\]-]+$")]
    private static partial Regex HostPattern();

    public static (string? Normalized, string? Error) ValidateProxyUrl(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (null, "请输入代理地址，例如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080");
        }

        var withScheme = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : $"http://{trimmed}";
        if (!Uri.TryCreate(withScheme, UriKind.Absolute, out var uri))
        {
            return (null, "代理地址格式无效，示例：http://127.0.0.1:7890 或 socks5://127.0.0.1:1080");
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (!ProxySchemes.Contains(scheme))
        {
            return (null, "仅支持 http / https / socks5 / socks4 协议");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return (null, "暂不支持带用户名或密码认证的代理地址");
        }

        var host = uri.Host;
        if (string.IsNullOrEmpty(host) || !HostPattern().IsMatch(host))
        {
            return (null, "代理主机名格式无效");
        }

        // 检查是否显式指定了端口（包括 :80 / :443）
        var authority = withScheme[(scheme.Length + 3)..].Split('/', '?', '#')[0];
        var lastColon = authority.LastIndexOf(':');
        var lastBracket = authority.LastIndexOf(']');
        if (lastColon <= lastBracket)
        {
            return (null, "请填写有效端口（1–65535），例如 :7890");
        }

        var portText = authority[(lastColon + 1)..];
        if (!int.TryParse(portText, out var port) || port < 1 || port > 65535)
        {
            return (null, "请填写有效端口（1–65535），例如 :7890");
        }

        var normalizedHost = uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('[')
            ? $"[{host}]"
            : host;
        return ($"{scheme}://{normalizedHost}:{port}", null);
    }

    public static AppSettings Sanitize(AppSettings? raw, AppSettings? fallback = null)
    {
        var b = fallback ?? new AppSettings();
        if (raw is null) return b.Clone();

        var cacheDir = raw.CacheDir?.Trim() ?? b.CacheDir;
        if (string.IsNullOrEmpty(cacheDir))
        {
            cacheDir = "";
        }
        else if (Path.IsPathFullyQualified(cacheDir))
        {
            cacheDir = Path.GetFullPath(cacheDir);
        }
        else
        {
            cacheDir = b.CacheDir;
        }

        return new AppSettings
        {
            Theme = ThemeModes.Contains(raw.Theme) ? raw.Theme : b.Theme,
            LightboxWheelMode = WheelModes.Contains(raw.LightboxWheelMode) ? raw.LightboxWheelMode : b.LightboxWheelMode,
            LightboxDoubleClick = DoubleClickModes.Contains(raw.LightboxDoubleClick) ? raw.LightboxDoubleClick : b.LightboxDoubleClick,
            SlideshowInterval = SlideshowIntervals.Contains(raw.SlideshowInterval) ? raw.SlideshowInterval : b.SlideshowInterval,
            SlideshowLoop = raw.SlideshowLoop,
            LightboxSidePanelMode = SidePanelModes.Contains(raw.LightboxSidePanelMode) ? raw.LightboxSidePanelMode : b.LightboxSidePanelMode,
            LightboxSideOpen = raw.LightboxSideOpen,
            DefaultBasemap = DefaultBasemapModes.Contains(raw.DefaultBasemap) ? raw.DefaultBasemap : b.DefaultBasemap,
            LastBasemap = BasemapIds.Contains(raw.LastBasemap) ? raw.LastBasemap : b.LastBasemap,
            OsmProxyMode = ProxyModes.Contains(raw.OsmProxyMode) ? raw.OsmProxyMode : b.OsmProxyMode,
            OsmProxyUrl = raw.OsmProxyUrl?.Trim() ?? b.OsmProxyUrl,
            AutoScanOnStartup = AutoScanModes.Contains(raw.AutoScanOnStartup) ? raw.AutoScanOnStartup : b.AutoScanOnStartup,
            PreviewCacheLimitMb = PreviewCacheLimits.Contains(raw.PreviewCacheLimitMb) ? raw.PreviewCacheLimitMb : b.PreviewCacheLimitMb,
            DiskIoMode = DiskIoModes.Contains(raw.DiskIoMode) ? raw.DiskIoMode : b.DiskIoMode,
            CacheDir = cacheDir
        };
    }

    public void Initialize(string userDataDir)
    {
        Directory.CreateDirectory(userDataDir);
        _settingsFile = Path.Combine(userDataDir, "settings.json");
        lock (_gate)
        {
            if (File.Exists(_settingsFile))
            {
                try
                {
                    var text = File.ReadAllText(_settingsFile);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
                    _current = Sanitize(loaded, new AppSettings());
                }
                catch
                {
                    _current = new AppSettings();
                }
            }
            else
            {
                _current = new AppSettings();
            }
        }
    }

    public AppSettings Get()
    {
        lock (_gate)
        {
            return _current.Clone();
        }
    }

    public (AppSettings Settings, string? Error) Update(Action<AppSettings> mutator)
    {
        AppSettings snapshot;
        lock (_gate)
        {
            var draft = _current.Clone();
            mutator(draft);
            var next = Sanitize(draft, _current);

            if (next.OsmProxyMode == "custom" && !string.IsNullOrEmpty(next.OsmProxyUrl))
            {
                var (normalized, error) = ValidateProxyUrl(next.OsmProxyUrl);
                if (error is not null)
                {
                    return (_current.Clone(), error);
                }
                next.OsmProxyUrl = normalized!;
            }

            _current = next;
            SaveUnlocked(_current);
            snapshot = _current.Clone();
        }

        SettingsChanged?.Invoke(snapshot);
        return (snapshot, null);
    }

    private void SaveUnlocked(AppSettings s)
    {
        if (string.IsNullOrEmpty(_settingsFile)) return;
        try
        {
            var tmp = $"{_settingsFile}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, JsonOptions));
            File.Move(tmp, _settingsFile, overwrite: true);
        }
        catch
        {
            // 保存失败不阻断运行
        }
    }
}
