using System.Diagnostics;
using System.Runtime.InteropServices;
#if WINDOWS
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
#endif

namespace PhoneBox.Agent;

public sealed record DesktopFrameResult(
    bool Ok,
    byte[] JpegBytes,
    int Width,
    int Height,
    int DesktopWidth,
    int DesktopHeight,
    string? Error = null,
    double CursorNx = 0.5,
    double CursorNy = 0.5,
    double ViewLeftNorm = 0.0,
    double ViewTopNorm = 0.0,
    double ViewWidthNorm = 1.0,
    double ViewHeightNorm = 1.0);

public sealed record DesktopInputResult(bool Ok, string Output, long DurationMs = 0);

/// <summary>
/// Captures DPI-accurate scaled desktop JPEG frames with visible cursor overlay (and optional cursor zoom)
/// and executes authenticated mouse/keyboard/trackpad input via <see cref="KeySender"/>.
/// Never logs plaintext typed text to the audit file.
/// </summary>
public sealed class RemoteDesktopService(RemoteAuditLogger audit)
{
    public DesktopFrameResult CaptureScreenJpeg(int maxWidth = 1024, long quality = 60, bool zoom = false, double zoomFactor = 2.5)
    {
#if WINDOWS
        var prevDpi = SetThreadDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        try
        {
            var deskW = GetSystemMetrics(SmCxScreen);
            var deskH = GetSystemMetrics(SmCyScreen);
            if (deskW <= 0 || deskH <= 0)
            {
                var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
                deskW = bounds.Width;
                deskH = bounds.Height;
            }
            if (deskW <= 0 || deskH <= 0)
                return new DesktopFrameResult(false, [], 0, 0, 0, 0, "Invalid desktop bounds.");

            GetCursorPositionAndVisible(out var curX, out var curY, out var cursorVisible, out var hCursor);
            curX = Math.Clamp(curX, 0, deskW - 1);
            curY = Math.Clamp(curY, 0, deskH - 1);
            var cursorNx = curX / (double)Math.Max(1, deskW - 1);
            var cursorNy = curY / (double)Math.Max(1, deskH - 1);

            var cropRect = ComputeViewportCrop(deskW, deskH, curX, curY, zoom, zoomFactor);
            var targetW = Math.Clamp(maxWidth, 320, cropRect.Width);
            var targetH = Math.Max(180, (int)Math.Round(cropRect.Height * (targetW / (double)cropRect.Width)));

            using var capture = new Bitmap(cropRect.Width, cropRect.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(capture))
            {
                g.CopyFromScreen(cropRect.X, cropRect.Y, 0, 0, cropRect.Size, CopyPixelOperation.SourceCopy);
                DrawCursorOverlay(g, curX - cropRect.X, curY - cropRect.Y, cursorVisible, hCursor);
            }

            using var scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb);
            using (var gs = Graphics.FromImage(scaled))
            {
                gs.InterpolationMode = InterpolationMode.HighQualityBilinear;
                gs.DrawImage(capture, 0, 0, targetW, targetH);
            }

            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ms = new MemoryStream();
            if (codec is not null)
            {
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 25L, 85L));
                scaled.Save(ms, codec, ep);
            }
            else
            {
                scaled.Save(ms, ImageFormat.Jpeg);
            }
            return new DesktopFrameResult(
                true,
                ms.ToArray(),
                targetW,
                targetH,
                deskW,
                deskH,
                Error: null,
                CursorNx: cursorNx,
                CursorNy: cursorNy,
                ViewLeftNorm: cropRect.X / (double)deskW,
                ViewTopNorm: cropRect.Y / (double)deskH,
                ViewWidthNorm: cropRect.Width / (double)deskW,
                ViewHeightNorm: cropRect.Height / (double)deskH);
        }
        catch (Exception ex)
        {
            return new DesktopFrameResult(false, [], 0, 0, 0, 0,
                $"Desktop capture unavailable (screen may be locked on Windows Secure Desktop): {ex.Message}");
        }
        finally
        {
            if (prevDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(prevDpi);
        }
#else
        return new DesktopFrameResult(false, [], 0, 0, 0, 0, "Desktop screen capture is supported on Windows hosts.");
#endif
    }

    internal static (int X, int Y, int Width, int Height) ComputeCropBounds(
        int deskW, int deskH, int curX, int curY, bool zoom, double zoomFactor)
    {
        if (!zoom || zoomFactor <= 1.05 || deskW < 400 || deskH < 300)
            return (0, 0, deskW, deskH);

        var clampedFactor = Math.Clamp(zoomFactor, 1.25, 4.0);
        var cropW = Math.Clamp((int)Math.Round(deskW / clampedFactor), 320, deskW);
        var cropH = Math.Clamp((int)Math.Round(deskH / clampedFactor), 180, deskH);
        var left = Math.Clamp(curX - cropW / 2, 0, Math.Max(0, deskW - cropW));
        var top = Math.Clamp(curY - cropH / 2, 0, Math.Max(0, deskH - cropH));
        return (left, top, cropW, cropH);
    }

#if WINDOWS
    private static Rectangle ComputeViewportCrop(int deskW, int deskH, int curX, int curY, bool zoom, double zoomFactor)
    {
        var (x, y, w, h) = ComputeCropBounds(deskW, deskH, curX, curY, zoom, zoomFactor);
        return new Rectangle(x, y, w, h);
    }

    private static void GetCursorPositionAndVisible(out int x, out int y, out bool visible, out IntPtr hCursor)
    {
        x = 0;
        y = 0;
        visible = false;
        hCursor = IntPtr.Zero;
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (GetCursorInfo(ref ci))
        {
            x = ci.ptScreenPos.X;
            y = ci.ptScreenPos.Y;
            visible = (ci.flags & CursorShowing) != 0;
            hCursor = ci.hCursor;
        }
        else if (GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            visible = true;
        }
    }

    private static void DrawCursorOverlay(Graphics g, int relX, int relY, bool visible, IntPtr hCursor)
    {
        // High-contrast target ring makes the cursor easy to spot over bright webpages or text on a phone screen.
        using (var outer = new Pen(Color.FromArgb(220, 0, 0, 0), 4f))
        using (var inner = new Pen(Color.FromArgb(235, 0, 229, 255), 2f))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.DrawEllipse(outer, relX - 11, relY - 11, 22, 22);
            g.DrawEllipse(inner, relX - 11, relY - 11, 22, 22);
        }

        if (!visible || hCursor == IntPtr.Zero) return;
        try
        {
            var drawX = relX;
            var drawY = relY;
            if (GetIconInfo(hCursor, out var info))
            {
                try
                {
                    drawX -= info.xHotspot;
                    drawY -= info.yHotspot;
                }
                finally
                {
                    if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
                    if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                }
            }
            var hdc = g.GetHdc();
            try
            {
                DrawIconEx(hdc, drawX, drawY, hCursor, 0, 0, 0, IntPtr.Zero, DiNormal);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        catch
        {
            // Keep target ring even if OS rejects drawing a protected or animated cursor handle.
        }
    }

    private static readonly IntPtr DpiAwarenessPerMonitorV2 = new(-4);
    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;
    private const int CursorShowing = 0x00000001;
    private const uint DiNormal = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO pci);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, IntPtr hbrFlickerFreeDraw, uint diFlags);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
#endif

    private static void PauseHoverIfLive()
    {
        if (KeySender.TestMouseSink is null) Thread.Sleep(15);
    }

    public DesktopInputResult ExecuteInput(
        string action,
        double nx,
        double ny,
        int scrollDelta,
        string? text,
        string? keySpec,
        string route,
        string sourceIp,
        string deviceId,
        int dx = 0,
        int dy = 0)
    {
        var sw = Stopwatch.StartNew();
        var act = (action ?? "").Trim().ToLowerInvariant();
        var explicitCoords = !double.IsNaN(nx) && !double.IsNaN(ny)
            && nx >= 0.0 && ny >= 0.0 && nx <= 1.0 && ny <= 1.0
            && (Math.Abs(nx - 0.5) > 0.0005 || Math.Abs(ny - 0.5) > 0.0005);
        if (double.IsNaN(nx) || double.IsInfinity(nx)) nx = 0.5;
        if (double.IsNaN(ny) || double.IsInfinity(ny)) ny = 0.5;
        nx = Math.Clamp(nx, 0.0, 1.0);
        ny = Math.Clamp(ny, 0.0, 1.0);

        try
        {
            switch (act)
            {
                case "tap":
                    KeySender.MouseMoveNormalized(nx, ny);
                    PauseHoverIfLive();
                    KeySender.MouseClick();
                    audit.Record(route, sourceIp, deviceId, "pc_tap", $"({nx:0.00},{ny:0.00})", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, $"Clicked ({nx:0.00}, {ny:0.00})", sw.ElapsedMilliseconds);

                case "move_abs":
                    KeySender.MouseMoveNormalized(nx, ny);
                    return new DesktopInputResult(true, $"Moved cursor to ({nx:0.00}, {ny:0.00})", sw.ElapsedMilliseconds);

                case "move":
                case "nudge":
                    var cdx = Math.Clamp(dx, -400, 400);
                    var cdy = Math.Clamp(dy, -400, 400);
                    KeySender.MouseMove(cdx, cdy);
                    return new DesktopInputResult(true, $"Moved cursor ({cdx}, {cdy})", sw.ElapsedMilliseconds);

                case "click":
                    KeySender.MouseClick();
                    audit.Record(route, sourceIp, deviceId, "pc_click", "cursor", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, "Clicked at cursor", sw.ElapsedMilliseconds);

                case "double_click":
                    KeySender.MouseMoveNormalized(nx, ny);
                    PauseHoverIfLive();
                    KeySender.MouseClick();
                    KeySender.MouseClick();
                    audit.Record(route, sourceIp, deviceId, "pc_double_click", $"({nx:0.00},{ny:0.00})", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, $"Double-clicked ({nx:0.00}, {ny:0.00})", sw.ElapsedMilliseconds);

                case "double_click_here":
                    KeySender.MouseClick();
                    KeySender.MouseClick();
                    audit.Record(route, sourceIp, deviceId, "pc_double_click", "cursor", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, "Double-clicked at cursor", sw.ElapsedMilliseconds);

                case "right_click":
                    KeySender.MouseMoveNormalized(nx, ny);
                    PauseHoverIfLive();
                    KeySender.MouseRightClick();
                    audit.Record(route, sourceIp, deviceId, "pc_right_click", $"({nx:0.00},{ny:0.00})", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, $"Right-clicked ({nx:0.00}, {ny:0.00})", sw.ElapsedMilliseconds);

                case "right_click_here":
                    KeySender.MouseRightClick();
                    audit.Record(route, sourceIp, deviceId, "pc_right_click", "cursor", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, "Right-clicked at cursor", sw.ElapsedMilliseconds);

                case "mouse_down":
                    KeySender.MouseDown();
                    audit.Record(route, sourceIp, deviceId, "pc_mouse_down", "cursor", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, "Holding left mouse button", sw.ElapsedMilliseconds);

                case "mouse_up":
                    KeySender.MouseUp();
                    audit.Record(route, sourceIp, deviceId, "pc_mouse_up", "cursor", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, "Released left mouse button", sw.ElapsedMilliseconds);

                case "scroll":
                    if (explicitCoords)
                        KeySender.MouseMoveNormalized(nx, ny);
                    var clamped = Math.Clamp(scrollDelta, -600, 600);
                    KeySender.MouseScroll(clamped);
                    audit.Record(route, sourceIp, deviceId, "pc_scroll", $"delta={clamped}", "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, $"Scrolled ({clamped})", sw.ElapsedMilliseconds);

                case "type":
                    var t = text ?? "";
                    if (t.Length == 0 || t.Length > 500)
                        return new DesktopInputResult(false, "Text length must be 1..500 characters.", sw.ElapsedMilliseconds);
                    var typed = KeySender.TryTypeText(t, CancellationToken.None);
                    // Never record plaintext typed characters in the audit log (could contain passwords or private messages).
                    audit.Record(route, sourceIp, deviceId, "pc_type", $"<redacted len={t.Length}>", typed ? "OK" : "FAILED", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(typed, typed ? $"Typed {t.Length} character(s)." : "Typing refused by OS/UAC.", sw.ElapsedMilliseconds);

                case "key":
                    var spec = (keySpec ?? "").Trim();
                    if (spec.Length == 0 || spec.Length > 60)
                        return new DesktopInputResult(false, "Invalid key spec.", sw.ElapsedMilliseconds);
                    KeySender.SendKeys(spec);
                    audit.Record(route, sourceIp, deviceId, "pc_key", spec, "OK", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(true, $"Pressed '{spec}'.", sw.ElapsedMilliseconds);

                default:
                    audit.Record(route, sourceIp, deviceId, "pc_input", act, "DENIED_ACTION", sw.ElapsedMilliseconds);
                    return new DesktopInputResult(false, $"Unknown desktop input action '{act}'.", sw.ElapsedMilliseconds);
            }
        }
        catch (Exception ex)
        {
            audit.Record(route, sourceIp, deviceId, "pc_input", act, "ERROR", sw.ElapsedMilliseconds);
            return new DesktopInputResult(false, ex.Message, sw.ElapsedMilliseconds);
        }
    }
}
