using System.Globalization;
using System.IO;
using OpenUninstall.Core;

namespace OpenUninstall.Host;

internal sealed record StartupOptions
{
    public bool Offscreen { get; private set; }
    public string? Screenshot { get; private set; }
    public int DelayMs { get; private set; } = 2600;
    public int? PreviewWidth { get; private set; }
    public int? PreviewHeight { get; private set; }
    public int PreviewZoom { get; private set; } = 100;
    public string Theme { get; private set; } = "";
    public Guid? Handoff { get; private set; }
    public string QueryString { get; private set; } = "";
    public bool Automation => Offscreen || Screenshot != null;

    // WPF uses device-independent units. An explicit offscreen size names the
    // output PNG in pixels, even when the desktop is smaller than the preview.
    internal (double Width, double Height, double MinWidth, double MinHeight) InitialBounds(
        double workWidth, double workHeight, double dpiX = 1, double dpiY = 1)
    {
        if (Offscreen)
        {
            var width = (PreviewWidth ?? 1220) / dpiX;
            var height = (PreviewHeight ?? 780) / dpiY;
            return (width, height, width, height);
        }

        return (Math.Min(1220, workWidth), Math.Min(780, workHeight),
            Math.Min(980, workWidth), Math.Min(620, workHeight));
    }

    public static StartupOptions Parse(string[] args)
    {
        var options = new StartupOptions();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var query = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i].ToLowerInvariant();
            if (!seen.Add(key))
                throw new ArgumentException($"重复的启动参数 {key}");
            if (key == "--offscreen")
            {
                options.Offscreen = true;
                continue;
            }
            if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"启动参数 {key} 缺少值");
            var value = args[i];
            switch (key)
            {
                case "--theme":
                case "--view":
                case "--select":
                case "--query":
                    if (key == "--theme") options.Theme = value;
                    if (!string.IsNullOrWhiteSpace(value))
                        query.Add($"{key[2..]}={Uri.EscapeDataString(value)}");
                    break;
                case "--screenshot":
                    options.Screenshot = ParseScreenshotPath(value);
                    break;
                case "--delay":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delay))
                        throw new ArgumentException("截图延迟必须为整数毫秒");
                    options.DelayMs = Math.Clamp(delay, 500, 15000);
                    break;
                case "--size":
                    var dimensions = value.Split('x');
                    if (dimensions.Length != 2 ||
                        !int.TryParse(dimensions[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
                        !int.TryParse(dimensions[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
                        width is < 980 or > 3840 || height is < 620 or > 2160)
                        throw new ArgumentException("截图窗口尺寸超出允许范围");
                    options.PreviewWidth = width;
                    options.PreviewHeight = height;
                    break;
                case "--zoom":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var zoom) ||
                        zoom is < 75 or > 200)
                        throw new ArgumentException("截图缩放百分比必须介于 75 和 200");
                    options.PreviewZoom = zoom;
                    break;
                case "--handoff":
                    if (!Guid.TryParseExact(value, "N", out var nonce) || nonce == Guid.Empty)
                        throw new ArgumentException("无效的管理员重启标识");
                    options.Handoff = nonce;
                    break;
                default:
                    throw new ArgumentException($"未知启动参数 {key}");
            }
        }
        if (!options.Offscreen && (seen.Contains("--size") || seen.Contains("--zoom")))
            throw new ArgumentException("预览尺寸和缩放仅用于离屏验收");
        if (options.Handoff.HasValue && options.Automation)
            throw new ArgumentException("自动化模式不能接管桌面实例");
        options.QueryString = query.Count == 0 ? "" : "?" + string.Join("&", query);
        return options;
    }

    private static string ParseScreenshotPath(string value)
    {
        // GetFullPath 会折叠某些尾点/尾空格，必须先检查用户实际给出的每一段。
        if (!value.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            (Path.IsPathRooted(value) && !Path.IsPathFullyQualified(value)) ||
            value.Split('\\', '/').Any(segment => segment is not ("." or "..") &&
                (segment.EndsWith('.') || segment.EndsWith(' '))) ||
            !LocalResourcePath.TryValidate(Path.IsPathFullyQualified(value) ? value : Path.GetFullPath(value),
                out var path, allowMissing: true))
            throw new ArgumentException("截图必须保存到本地普通目录下的 PNG 文件");
        return path;
    }

    public static void SaveScreenshot(string path, MemoryStream png)
    {
        if (png.Length < 8 || !png.GetBuffer().AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("WebView2 未返回有效的 PNG 截图");
        var target = ParseScreenshotPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // 禁止覆盖已有文件，包括硬链接。截屏异常也不向用户指定位置追加错误文件。
        using var output = new FileStream(ParseScreenshotPath(target), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        png.WriteTo(output);
    }
}
