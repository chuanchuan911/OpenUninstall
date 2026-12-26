using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UninstallTools;

namespace OpenUninstall.Core;

/// <summary>宿主的本地资源路径。先按盘符和路径段拒绝网络、设备、数据流及重解析点，再访问叶节点。</summary>
public static class LocalResourcePath
{
    public static bool TryValidate(string? raw, out string path, bool allowMissing = false)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(raw) || raw.Length < 3 ||
            !char.IsAsciiLetter(raw[0]) || raw[1] != ':' || raw[2] is not ('\\' or '/') ||
            raw.AsSpan(2).IndexOf(':') >= 0 || raw.Any(char.IsControl))
            return false;

        try
        {
            var input = raw.Replace('/', '\\').TrimEnd('\\');
            var parts = input.Length > 2 ? input[3..].Split('\\') : Array.Empty<string>();
            foreach (var part in parts)
            {
                if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return false;
                var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
                if (stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
                    (stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3])))
                    return false;
            }
            var current = raw[..2] + "\\";
            if (new DriveInfo(current).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                return false;
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                try
                {
                    if ((File.GetAttributes(current) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                        return false;
                }
                catch (Exception ex) when (allowMissing && ex is (FileNotFoundException or DirectoryNotFoundException))
                {
                    break;
                }
            }
            path = input.Length == 2 ? current : input;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>
/// 按扫描条目缓存 48×48 PNG。刷新后相同应用 ID 的新条目不会复用旧图标或旧的提取失败结果。
/// </summary>
public sealed class IconCacheService
{
    private static readonly string[] KnownIcons =
        ["DisplayIcon.ico", "Icon.ico", "app.ico", "appicon.ico", "application.ico", "logo.ico"];

    private readonly ConditionalWeakTable<ApplicationUninstallerEntry, Lazy<byte[]?>> _pngCache = new();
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

        return _pngCache.GetValue(entry, static item =>
            new Lazy<byte[]?>(() => ExtractPngForEntry(item))).Value;
    }

    public byte[] GetIconPng(string appId, ApplicationUninstallerEntry? entry)
    {
        return GetRealIconPng(appId, entry) ?? _fallbackPng.Value;
    }

    // GDI+ 对损坏或不支持的图像也可能报告 OutOfMemoryException。
    private static bool InvalidIcon(Exception ex) => ex is ArgumentException or InvalidOperationException
        or ExternalException or OutOfMemoryException or IOException or UnauthorizedAccessException or NotSupportedException;

    private static byte[]? ExtractPngForEntry(ApplicationUninstallerEntry entry)
    {
        // 1. 优先尝试从 DisplayIcon 直接按 48x48 清晰提取（避免 16px 模糊拉伸）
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
        catch (Exception ex) when (InvalidIcon(ex))
        {
            // 缓存图标不可用，继续尝试本地安装目录。
        }

        // 3. BCU 快速扫描不再解码图标。只为当前请求复核候选目录和文件，避免读入离线或重定向资源。
        foreach (var candidate in new[] { entry.InstallLocation, entry.UninstallerLocation }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!LocalResourcePath.TryValidate(candidate, out var folder) ||
                folder.Length <= 3 || !Directory.Exists(folder)) continue;
            foreach (var name in KnownIcons)
            {
                var file = Path.Combine(folder, name);
                if (!LocalResourcePath.TryValidate(file, out _) || !File.Exists(file)) continue;
                var png = TryExtractFromFile(file, 0);
                if (png != null) return png;
            }
        }
        foreach (var candidate in entry.GetSortedExecutables().Take(2))
        {
            if (!LocalResourcePath.TryValidate(candidate, out var path) || !File.Exists(path)) continue;
            var png = TryExtractFromFile(path, 0);
            if (png != null) return png;
        }

        // 4. 回退到安装目录或卸载器可执行文件（拒绝 UNC 路径防 SMB 离线卡死）
        if (LocalResourcePath.TryValidate(entry.InstallLocation, out var installDir) &&
            installDir.Length > 3 && Directory.Exists(installDir))
        {
            var bestExe = FindBestExe(installDir, entry.DisplayName);
            if (!string.IsNullOrWhiteSpace(bestExe))
            {
                var png = TryExtractFromFile(bestExe, 0);
                if (png != null) return png;
            }
        }

        if (LocalResourcePath.TryValidate(entry.UninstallerFullFilename, out var uninstaller) &&
            File.Exists(uninstaller) && !uninstaller.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase))
        {
            var png = TryExtractFromFile(uninstaller, 0);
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

        if (!LocalResourcePath.TryValidate(Environment.ExpandEnvironmentVariables(s.Trim('"')), out var path)
            || !File.Exists(path))
            return null;

        // UWP / MSIX 应用常直接给 PNG 图片路径
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp")
        {
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length > 16 * 1024 * 1024) return null;
                using var img = Image.FromStream(file, useEmbeddedColorManagement: false, validateImageData: false);
                if (img.Width > 4096 || img.Height > 4096) return null;
                return ResizeToPng(img, 48);
            }
            catch (Exception ex) when (InvalidIcon(ex)) { return null; }
        }

        return TryExtractFromFile(path, idx);
    }

    private static byte[]? TryExtractFromFile(string filePath, int iconIndex)
    {
        if (Path.GetExtension(filePath).ToLowerInvariant() is not (".ico" or ".exe" or ".dll" or ".icl" or ".cpl"))
            return null;
        byte[]? Extract(int index, int size)
        {
            var handles = new IntPtr[1];
            try
            {
                var count = PrivateExtractIconsW(filePath, index, size, size, handles, new uint[1], 1, 0);
                if (count != 1 || handles[0] == IntPtr.Zero) return null;
                using var icon = Icon.FromHandle(handles[0]);
                return IconToPngBytes(icon);
            }
            catch (Exception ex) when (InvalidIcon(ex)) { return null; }
            finally
            {
                if (handles[0] != IntPtr.Zero) DestroyIcon(handles[0]);
            }
        }
        return Extract(iconIndex, 48) ?? (iconIndex != 0 ? Extract(0, 48) : null) ?? Extract(iconIndex, 32);
    }

    private static string? FindBestExe(string dir, string displayName)
    {
        try
        {
            var normName = new string((displayName ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            string? best = null;
            int bestScore = -1;
            long bestSize = -1;

            foreach (var file in Directory.EnumerateFiles(dir, "*.exe").Take(256))
            {
                if (!LocalResourcePath.TryValidate(file, out _)) continue;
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
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (score > bestScore || (score == bestScore && len > bestSize))
                {
                    bestScore = score;
                    bestSize = len;
                    best = file;
                }
            }
            return best;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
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
