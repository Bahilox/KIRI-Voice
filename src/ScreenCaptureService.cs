using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KiriVoice;

public sealed record ScreenShareSource(string Name, IntPtr WindowHandle, int X, int Y, int Width, int Height, bool IsWindow);

public static class ScreenCaptureService
{
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;

    public static List<ScreenShareSource> GetSources()
    {
        var result = new List<ScreenShareSource>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle)) return true;
            var title = new StringBuilder(512);
            GetWindowText(handle, title, title.Capacity);
            var name = title.ToString().Trim();
            if (string.IsNullOrWhiteSpace(name)) return true;
            if (!GetWindowRect(handle, out var rect)) return true;
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width < 240 || height < 160) return true;
            result.Add(new ScreenShareSource(name, handle, rect.Left, rect.Top, width, height, true));
            return true;
        }, IntPtr.Zero);

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr hdc, ref RECT rect, IntPtr data) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var bounds = info.rcMonitor;
                result.Add(new ScreenShareSource(
                    $"Экран {result.Count(x => !x.IsWindow) + 1} ({bounds.Right - bounds.Left} × {bounds.Bottom - bounds.Top})",
                    IntPtr.Zero, bounds.Left, bounds.Top,
                    bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, false));
            }
            return true;
        }, IntPtr.Zero);

        return result.OrderByDescending(x => x.IsWindow).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static byte[] CaptureJpeg(ScreenShareSource source)
    {
        var width = Math.Clamp(source.Width, 1, 7680);
        var height = Math.Clamp(source.Height, 1, 4320);
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new InvalidOperationException("Не удалось получить доступ к экрану.");
        var memoryDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, width, height);
        if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero)
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException("Не удалось создать буфер захвата экрана.");
        }

        var previous = SelectObject(memoryDc, bitmap);
        try
        {
            var captured = source.IsWindow && source.WindowHandle != IntPtr.Zero
                ? PrintWindow(source.WindowHandle, memoryDc, PW_RENDERFULLCONTENT)
                : false;
            if (!captured)
            {
                if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, source.X, source.Y, SRCCOPY | CAPTUREBLT))
                    throw new InvalidOperationException("Не удалось захватить выбранное окно или экран.");
            }

            DrawCapturedCursor(memoryDc, source);
            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };
            var stride = width * 4;
            var pixels = new byte[stride * height];
            SelectObject(memoryDc, previous);
            if (GetDIBits(memoryDc, bitmap, 0, (uint)height, pixels, ref info, DIB_RGB_COLORS) == 0)
                throw new InvalidOperationException("Не удалось прочитать изображение экрана.");

            BitmapSource frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            frame.Freeze();
            if (frame.PixelWidth > 960)
            {
                var scale = 960.0 / frame.PixelWidth;
                var resized = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                resized.Freeze();
                frame = resized;
            }
            return EncodeJpeg(frame);
        }
        finally
        {
            SelectObject(memoryDc, previous);
            DeleteObject(bitmap);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawCapturedCursor(IntPtr targetDc, ScreenShareSource source)
    {
        var cursor = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref cursor) || (cursor.flags & CURSOR_SHOWING) == 0 || cursor.hCursor == IntPtr.Zero)
            return;

        var localX = cursor.ptScreenPos.X - source.X;
        var localY = cursor.ptScreenPos.Y - source.Y;
        if (localX < 0 || localY < 0 || localX >= source.Width || localY >= source.Height)
            return;

        if (!GetIconInfo(cursor.hCursor, out var iconInfo)) return;
        try
        {
            DrawIconEx(targetDc, localX - (int)iconInfo.xHotspot, localY - (int)iconInfo.yHotspot,
                cursor.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        finally
        {
            if (iconInfo.hbmMask != IntPtr.Zero) DeleteObject(iconInfo.hbmMask);
            if (iconInfo.hbmColor != IntPtr.Zero) DeleteObject(iconInfo.hbmColor);
        }
    }

    private const uint CURSOR_SHOWING = 0x00000001;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }
    private static byte[] EncodeJpeg(BitmapSource frame)
    {
        foreach (var quality in new[] { 58, 48, 38, 28, 20 })
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var output = new MemoryStream();
            encoder.Save(output);
            if (output.Length <= 60 * 1024) return output.ToArray();
        }

        var scale = 640.0 / frame.PixelWidth;
        var reduced = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        reduced.Freeze();
        var fallback = new JpegBitmapEncoder { QualityLevel = 25 };
        fallback.Frames.Add(BitmapFrame.Create(reduced));
        using var stream = new MemoryStream();
        fallback.Save(stream);
        if (stream.Length > 60 * 1024)
            throw new InvalidOperationException("Кадр экрана не удалось сжать до допустимого размера.");
        return stream.ToArray();
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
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
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO cursorInfo);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out ICONINFO iconInfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr hIcon, int width, int height, uint step, IntPtr flickerFreeDraw, uint flags);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFO info, uint usage);
}
