using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiveShelf;

internal static class AppIconExtractor
{
    internal const int DefaultIconPixelSize = 64;
    private const int MaxCacheEntries = 256;

    private readonly record struct IconCacheKey(
        string SourceKey,
        long LastWriteTicksUtc,
        long FileLength,
        int PixelSize);

    private static readonly ConcurrentDictionary<IconCacheKey, ImageSource?> Cache = new();

    public static ImageSource? Extract(string exePath, int desiredPixelSize = DefaultIconPixelSize)
    {
        return ExtractForWindow(exePath, string.Empty, IntPtr.Zero, desiredPixelSize);
    }

    internal static ImageSource? TryGetCached(
        string exePath,
        string appUserModelId = "",
        int desiredPixelSize = DefaultIconPixelSize)
    {
        var pixelSize = NormalizePixelSize(desiredPixelSize);
        if (!string.IsNullOrWhiteSpace(appUserModelId))
        {
            var aumidKey = new IconCacheKey($"aumid:{appUserModelId.Trim()}", 0, 0, pixelSize);
            if (Cache.TryGetValue(aumidKey, out var cachedAumid) && cachedAumid is not null)
            {
                return cachedAumid;
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var exeKey = BuildExeCacheKey(exePath, pixelSize);
            if (Cache.TryGetValue(exeKey, out var cachedExe))
            {
                return cachedExe;
            }
        }

        return null;
    }

    internal static ImageSource? ExtractForWindow(
        string exePath,
        string appUserModelId,
        IntPtr windowHwnd,
        int desiredPixelSize = DefaultIconPixelSize)
    {
        var pixelSize = NormalizePixelSize(desiredPixelSize);

        // 1. Packaged / UWP Application User Model ID via Windows Shell image factory.
        if (!string.IsNullOrWhiteSpace(appUserModelId))
        {
            var aumidKey = new IconCacheKey($"aumid:{appUserModelId.Trim()}", 0, 0, pixelSize);
            var aumidIcon = GetOrAddBounded(
                aumidKey,
                () => ExtractShellItemIcon($"shell:AppsFolder\\{appUserModelId.Trim()}", pixelSize));
            if (aumidIcon is not null)
            {
                return aumidIcon;
            }
        }

        // 2. Executable path (cached by path + file LastWriteTimeUtc + FileLength).
        if (!string.IsNullOrWhiteSpace(exePath) &&
            !exePath.EndsWith(@"\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            var exeKey = BuildExeCacheKey(exePath, pixelSize);
            var exeIcon = GetOrAddBounded(exeKey, () =>
            {
                var shellBitmap = ExtractShellItemIcon(exePath, pixelSize);
                if (shellBitmap is not null)
                {
                    return shellBitmap;
                }

                return ExtractShellFileIcon(exePath);
            });
            if (exeIcon is not null)
            {
                return exeIcon;
            }
        }

        // 3. Fallback to window/class icon handle (WM_GETICON / GCLP_HICON) when path is inaccessible or host-wrapped.
        if (windowHwnd != IntPtr.Zero)
        {
            var hIcon = NativeMethods.TryGetWindowIconHandle(windowHwnd);
            if (hIcon != IntPtr.Zero)
            {
                return CreateFrozenBitmapFromUnownedHIcon(hIcon);
            }
        }

        return null;
    }

    internal static int CacheCount => Cache.Count;

    internal static void ClearCache() => Cache.Clear();

    private static ImageSource? GetOrAddBounded(IconCacheKey key, Func<ImageSource?> factory)
    {
        if (Cache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = factory();
        if (Cache.Count >= MaxCacheEntries)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd(key, created);
    }

    private static IconCacheKey BuildExeCacheKey(string exePath, int pixelSize)
    {
        var normalized = exePath.Trim().ToUpperInvariant();
        try
        {
            var info = new FileInfo(exePath);
            if (info.Exists)
            {
                return new IconCacheKey(normalized, info.LastWriteTimeUtc.Ticks, info.Length, pixelSize);
            }
        }
        catch
        {
        }

        return new IconCacheKey(normalized, 0, 0, pixelSize);
    }

    private static int NormalizePixelSize(int desiredPixelSize) =>
        Math.Clamp(desiredPixelSize <= 0 ? DefaultIconPixelSize : desiredPixelSize, 32, 128);

    private static ImageSource? ExtractShellItemIcon(string parsingName, int pixelSize)
    {
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            var hr = SHCreateItemFromParsingName(parsingName, IntPtr.Zero, ref iid, out factory);
            if (hr < 0 || factory is null)
            {
                return null;
            }

            hr = factory.GetImage(
                new SIZE { cx = pixelSize, cy = pixelSize },
                SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK,
                out var hBitmap);
            if (hr < 0 || hBitmap == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return CreateFrozenBitmapFromHBitmapPreservingAlpha(hBitmap);
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (factory is not null && Marshal.IsComObject(factory))
            {
                Marshal.ReleaseComObject(factory);
            }
        }
    }

    private static ImageSource? ExtractShellFileIcon(string path)
    {
        try
        {
            var shfi = new SHFILEINFO();
            var result = SHGetFileInfo(
                path,
                0,
                ref shfi,
                (uint)Marshal.SizeOf<SHFILEINFO>(),
                SHGFI_ICON | SHGFI_LARGEICON);
            if (result == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return CreateFrozenBitmapFromUnownedHIcon(shfi.hIcon);
            }
            finally
            {
                DestroyIcon(shfi.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? CreateFrozenBitmapFromUnownedHIcon(IntPtr hIcon)
    {
        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? CreateFrozenBitmapFromHBitmapPreservingAlpha(IntPtr hBitmap)
    {
        var bmp = default(BITMAP);
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), ref bmp) == 0 ||
            bmp.bmWidth <= 0 ||
            bmp.bmHeight <= 0)
        {
            return null;
        }

        var width = bmp.bmWidth;
        var height = bmp.bmHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        var bi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };

        var hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var rows = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bi, DIB_RGB_COLORS);
            if (rows == 0)
            {
                return null;
            }
        }
        finally
        {
            _ = ReleaseDC(IntPtr.Zero, hdc);
        }

        var hasNonZeroAlpha = false;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0)
            {
                hasNonZeroAlpha = true;
                break;
            }
        }

        var format = hasNonZeroAlpha ? PixelFormats.Pbgra32 : PixelFormats.Bgr32;
        var source = BitmapSource.Create(width, height, 96, 96, format, null, pixels, stride);
        source.Freeze();
        return source;
    }

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SIIGBF_BIGGERSIZEOK = 0x01;
    private const uint SIIGBF_ICONONLY = 0x04;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, ref BITMAP lpvObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbmp,
        uint uStartScan,
        uint cScanLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbi,
        uint uUsage);
}
