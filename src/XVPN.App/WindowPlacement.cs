using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace XVPN.App;

internal static class WindowPlacement
{
    // Keep normal bounds in Win32 workspace coordinates, including when hidden or maximized.
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public int Length, Flags, ShowCommand;
        public System.Drawing.Point MinPosition, MaxPosition;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr window, ref Placement placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr window, ref Placement placement);

    private sealed record Bounds(int Left, int Top, int Right, int Bottom);

    internal static void Save(IntPtr window, string path)
    {
        var p = new Placement { Length = Marshal.SizeOf<Placement>() };
        if (window == IntPtr.Zero || !GetWindowPlacement(window, ref p)) return;
        try
        {
            var json = JsonSerializer.Serialize(new Bounds(p.Left, p.Top, p.Right, p.Bottom));
            File.WriteAllText(path, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool Restore(IntPtr window, string path)
    {
        Bounds? b;
        try
        {
            b = JsonSerializer.Deserialize<Bounds>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
        if (b == null || window == IntPtr.Zero) return false;
        var width = (long)b.Right - b.Left;
        var height = (long)b.Bottom - b.Top;
        if (width is < 100 or > 32768 || height is < 100 or > 32768) return false;

        // If a display was removed, keep the default placement on the primary screen.
        // Shift partially clipped windows back into the available work area.
        var rect = System.Drawing.Rectangle.FromLTRB(b.Left, b.Top, b.Right, b.Bottom);
        var best = System.Drawing.Rectangle.Empty;
        long bestArea = 0;
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var work = new System.Drawing.Rectangle(screen.Bounds.Location, screen.WorkingArea.Size);
            var overlap = System.Drawing.Rectangle.Intersect(rect, work);
            var area = (long)overlap.Width * overlap.Height;
            if (area <= bestArea) continue;
            best = work;
            bestArea = area;
        }
        if (bestArea == 0) return false;
        var w = Math.Min(rect.Width, best.Width);
        var h = Math.Min(rect.Height, best.Height);
        var left = Math.Clamp(b.Left, best.Left, best.Right - w);
        var top = Math.Clamp(b.Top, best.Top, best.Bottom - h);
        var placement = new Placement
        {
            Length = Marshal.SizeOf<Placement>(),
            ShowCommand = 4, // SW_SHOWNOACTIVATE
            Left = left, Top = top, Right = left + w, Bottom = top + h
        };
        return SetWindowPlacement(window, ref placement);
    }
}
