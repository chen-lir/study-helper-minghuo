using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Minghuo.Windows;

public sealed class WindowTarget
{
    private readonly long processStart;
    public nint Handle { get; }
    public int ProcessId { get; }
    public string Title { get; }

    private WindowTarget(nint handle, int processId, long processStart, string title)
    {
        Handle = handle;
        ProcessId = processId;
        this.processStart = processStart;
        Title = title;
    }

    public static IReadOnlyList<WindowTarget> List()
    {
        var windows = new List<WindowTarget>();
        Native.EnumWindows((handle, _) =>
        {
            if (TryCreate(handle) is { } window && window.ProcessId != Environment.ProcessId)
                windows.Add(window);
            return true;
        }, 0);
        return windows.OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static WindowTarget? TryCreate(nint handle)
    {
        if (!CanCapture(handle))
            return null;
        var length = Math.Min(Native.GetWindowTextLength(handle), 512);
        if (length <= 0)
            return null;
        var title = new StringBuilder(length + 1);
        if (Native.GetWindowText(handle, title, title.Capacity) == 0 ||
            !TryProcess(handle, out var pid, out var started))
            return null;
        return new WindowTarget(handle, pid, started, title.ToString());
    }

    public bool IsCurrent() => CanCapture(Handle) && TryProcess(Handle, out var pid, out var started) &&
        pid == ProcessId && started == processStart;

    private static bool CanCapture(nint handle)
    {
        if (handle == 0 || handle == Native.GetShellWindow() || Native.GetAncestor(handle, 2) != handle ||
            !Native.IsWindowVisible(handle) || Native.IsIconic(handle) ||
            (Native.GetWindowLongPtr(handle, -20).ToInt64() & 0x80) != 0)
            return false;
        return Native.DwmGetWindowAttribute(handle, 14, out var cloaked, sizeof(int)) == 0 && cloaked == 0;
    }

    private static bool TryProcess(nint handle, out int pid, out long started)
    {
        Native.GetWindowThreadProcessId(handle, out pid);
        started = 0;
        if (pid <= 0)
            return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            started = process.StartTime.ToUniversalTime().Ticks;
            return !process.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static class Native
    {
        internal delegate bool EnumWindow(nint handle, nint parameter);
        [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumWindow callback, nint parameter);
        [DllImport("user32.dll")] internal static extern nint GetShellWindow();
        [DllImport("user32.dll")] internal static extern nint GetAncestor(nint handle, uint flags);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint handle);
        [DllImport("user32.dll")] internal static extern bool IsIconic(nint handle);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint handle, int index);
        [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW")] internal static extern int GetWindowTextLength(nint handle);
        [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(nint handle, StringBuilder text, int capacity);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint handle, out int pid);
        [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(nint handle, uint attribute, out int value, int size);
    }
}
