using System.Runtime.InteropServices;
using System.Windows;

namespace Minghuo.App;

internal static class MonitorPlacement
{
    internal sealed record Display(string Name, Rect WorkArea, bool Primary);

    internal static Display Resolve(IEnumerable<Display> displays, string? name) =>
        displays.FirstOrDefault(display => display.Name == name) ?? displays.First(display => display.Primary);

    internal static Point Dock(Rect area, Size size, bool right, double ratio) =>
        new(right ? Math.Max(area.Left, area.Right - size.Width) : area.Left,
            area.Top + Math.Max(0, area.Height - size.Height) * Math.Clamp(ratio, 0, 1));

    internal static Display? Find(string? name)
    {
        var displays = new List<Display>();
        EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
        {
            if (Read(handle) is { } display)
                displays.Add(display);
            return true;
        }, 0);
        return displays.Any(display => display.Primary) ? Resolve(displays, name) : null;
    }

    internal static Display? Current(nint window) => Read(MonitorFromWindow(window, 2));

    private static Display? Read(nint handle)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfo(handle, ref info)
            ? new Display(info.Device, info.Work.Bounds, (info.Flags & 1) != 0)
            : null;
    }

    internal static Rect? Bounds(nint window) =>
        GetWindowRect(window, out var rect) ? rect.Bounds : null;

    internal static void Move(nint window, Point point)
    {
        const uint preserveSizeOrderAndFocus = 0x0001 | 0x0004 | 0x0010;
        SetWindowPos(window, 0, (int)Math.Round(point.X), (int)Math.Round(point.Y), 0, 0, preserveSizeOrderAndFocus);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect Bounds => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
