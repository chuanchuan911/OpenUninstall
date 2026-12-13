using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using UninstallTools;

namespace OpenUninstall.Core;

/// <summary>
/// 高速按需 32×32 PNG 图标缓存：优先使用 BCUninstaller 解析结果（支持 UWP/Steam/Win32），
/// 失败时回退至 Win32 PrivateExtractIconsW，内存缓存直接供 WebView2 虚拟主机流式返回。
/// </summary>
public sealed class IconCacheService
{
    private readonly ConcurrentDictionary<string, byte[]> _pngCache = new(StringComparer.Ordinal);
    private readonly Lazy<byte[]> _fallbackPng;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIconsW(
        string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public IconCacheService()
    {
        _fallbackPng = new Lazy<byte[]>(CreateFallbackIconPng);
    }

    public void Clear() => _pngCache.Clear();

    public byte[]? GetRealIconPng(string appId, ApplicationUninstallerEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(appId) || entry == null)
            return null;

        if (_pngCache.TryGetValue(appId, out var cached))
            return cached.Length > 0 ? cached : null;

        var bytes = ExtractPngForEntry(entry);
        _pngCache[appId] = bytes ?? Array.Empty<byte>();
        return bytes;
    }

    public byte[] GetIconPng(string appId, ApplicationUninstallerEntry? entry)
    {
        return GetRealIconPng(appId, entry) ?? _fallbackPng.Value;
    }

    private static byte[]? ExtractPngForEntry(ApplicationUninstallerEntry? entry)
    {
        if (entry == null) return null;

        // 1. 优先尝试从 DisplayIcon 直接按 32x32 清晰提取（避免 16px 模糊拉伸）
        if (!string.IsNullOrWhiteSpace(entry.DisplayIcon))
        {
            var png = TryExtractFromSpec(entry.DisplayIcon);
            if (png != null) return png;
        }

        // 2. 尝试 BCUninstaller 内置提取（支持 Store/UWP PNG、Steam、MSI 等）
        // 注意：entry.GetIcon() 返回内部 IconBitmap 引用而非副本，切勿使用 using 提前释放！
        try
        {
            var icon = entry.GetIcon();
            if (icon != null)
                return IconToPngBytes(icon);
        }
        catch
        {
            // 忽略提取异常，继续回退
        }

        // 3. 回退到安装目录或卸载器可执行文件（拒绝 UNC 路径防 SMB 离线卡死）
        if (!string.IsNullOrWhiteSpace(entry.InstallLocation) &&
            !entry.InstallLocation.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) &&
            Directory.Exists(entry.InstallLocation))
        {
            var bestExe = FindBestExe(entry.InstallLocation, entry.DisplayName);
            if (!string.IsNullOrWhiteSpace(bestExe))
            {
                var png = TryExtractFromFile(bestExe, 0);
                if (png != null) return png;
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.UninstallerFullFilename) &&
            !entry.UninstallerFullFilename.TrimStart().StartsWith(@"\\", StringComparison.Ordinal) &&
            File.Exists(entry.UninstallerFullFilename) &&
            !entry.UninstallerFullFilename.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            var png = TryExtractFromFile(entry.UninstallerFullFilename, 0);
            if (png != null) return png;
        }

        return null;
    }

    private static byte[]? TryExtractFromSpec(string spec)
    {
        var s = spec.Trim();
        var idx = 0;

        var wasQuoted = false;
        if (s.StartsWith('"'))
        {
            var endQuote = s.IndexOf('"', 1);
            if (endQuote > 1)
            {
                wasQuoted = true;
                var tail = s[(endQuote + 1)..].Trim();
                s = s[1..endQuote];
                if (tail.StartsWith(',') && int.TryParse(tail[1..].Trim(), out var parsed))
                    idx = parsed;
            }
        }

        if (!wasQuoted)
        {
            var comma = s.LastIndexOf(',');
            if (comma > 1 && int.TryParse(s[(comma + 1)..].Trim(), out var parsed2))
            {
                idx = parsed2;
                s = s[..comma].Trim();
            }
        }

        s = Environment.ExpandEnvironmentVariables(s.Trim('"'));
        // 拒绝 UNC 网络路径防离线卡死
        if (s.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(s))
            return null;

        // UWP / MSIX 应用常直接给 PNG 图片路径
        var ext = Path.GetExtension(s).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".bmp")
        {
            try
            {
                using var img = Image.FromFile(s);
                return ResizeToPng(img, 48);
            }
            catch { return null; }
        }

        return TryExtractFromFile(s, idx);
    }

    private static byte[]? TryExtractFromFile(string filePath, int iconIndex)
    {
        var handles = new IntPtr[1];
        var ids = new uint[1];
        try
        {
            var count = PrivateExtractIconsW(filePath, iconIndex, 48, 48, handles, ids, 1, 0);
            if ((count == 0 || count == uint.MaxValue || handles[0] == IntPtr.Zero) && iconIndex != 0)
                count = PrivateExtractIconsW(filePath, 0, 48, 48, handles, ids, 1, 0);
            if (count == 0 || count == uint.MaxValue || handles[0] == IntPtr.Zero)
                count = PrivateExtractIconsW(filePath, iconIndex, 32, 32, handles, ids, 1, 0);

            if (count > 0 && count != uint.MaxValue && handles[0] != IntPtr.Zero)
            {
                try
                {
                    using var icon = Icon.FromHandle(handles[0]);
                    return IconToPngBytes(icon);
                }
                finally
                {
                    DestroyIcon(handles[0]);
                }
            }
        }
        catch
        {
            // 忽略单个损坏文件
        }
        return null;
    }

    private static string? FindBestExe(string dir, string displayName)
    {
        try
        {
            var normName = new string(displayName.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            string? best = null;
            int bestScore = -1;
            long bestSize = -1;

            foreach (var file in Directory.EnumerateFiles(dir, "*.exe"))
            {
                var baseName = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (baseName.StartsWith("unins") || baseName.StartsWith("setup") ||
                    baseName.StartsWith("update") || baseName.StartsWith("crash") || baseName.Contains("helper"))
                    continue;

                var score = 0;
                var normBase = new string(baseName.Where(char.IsLetterOrDigit).ToArray());
                if (!string.IsNullOrEmpty(normName) && normBase.Contains(normName)) score += 100;
                else if (!string.IsNullOrEmpty(normBase) && normName.Contains(normBase)) score += 50;

                long len;
                try { len = new FileInfo(file).Length; }
                catch { continue; }
                if (score > bestScore || (score == bestScore && len > bestSize))
                {
                    bestScore = score;
                    bestSize = len;
                    best = file;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] IconToPngBytes(Icon icon)
    {
        using var bmp = icon.ToBitmap();
        return ResizeToPng(bmp, 48);
    }

    private static byte[] ResizeToPng(Image source, int size)
    {
        using var target = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(target))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(source, 0, 0, size, size);
        }
        using var ms = new MemoryStream();
        target.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static byte[] CreateFallbackIconPng()
    {
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(40, 128, 148, 176));
            using var pen = new Pen(Color.FromArgb(140, 148, 163, 184), 1.5f);
            g.FillRectangle(bg, 4, 4, 24, 24);
            g.DrawRectangle(pen, 4.5f, 4.5f, 23f, 23f);
            g.DrawLine(pen, 10, 13, 22, 13);
            g.DrawLine(pen, 10, 19, 18, 19);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }
}
