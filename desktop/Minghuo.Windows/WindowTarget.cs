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
    public string ProcessName { get; }

    private WindowTarget(nint handle, int processId, long processStart, string title, string processName)
    {
        Handle = handle;
        ProcessId = processId;
        this.processStart = processStart;
        Title = title;
        ProcessName = processName;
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
        if (!TryProcess(handle, out var pid, out var started, out var processName) ||
            ReadTitle(handle) is not string title)
            return null;
        var target = new WindowTarget(handle, pid, started, title, processName);
        return target.HasSameIdentity() ? target : null;
    }

    public bool HasSameIdentity() => TryProcess(Handle, out var pid, out var started, out _) &&
        pid == ProcessId && started == processStart;

    public bool IsCurrent() => CanCapture(Handle) && HasSameIdentity();

    public string? ReadCurrentTitle()
    {
        if (!HasSameIdentity())
            return null;
        var title = ReadTitle(Handle);
        return HasSameIdentity() ? title : null;
    }

    private static string? ReadTitle(nint handle)
    {
        var length = Native.GetWindowTextLength(handle);
        if (length is <= 0 or > 512)
            return null;
        var title = new StringBuilder(length + 1);
        return Native.GetWindowText(handle, title, title.Capacity) > 0 ? title.ToString() : null;
    }

    private static bool CanCapture(nint handle)
    {
        if (handle == 0 || handle == Native.GetShellWindow() || Native.GetAncestor(handle, 2) != handle ||
            !Native.IsWindowVisible(handle) || Native.IsIconic(handle) ||
            (Native.GetWindowLongPtr(handle, -20).ToInt64() & 0x80) != 0)
            return false;
        return Native.DwmGetWindowAttribute(handle, 14, out var cloaked, sizeof(int)) == 0 && cloaked == 0;
    }

    private static bool TryProcess(nint handle, out int pid, out long started, out string name)
    {
        Native.GetWindowThreadProcessId(handle, out pid);
        started = 0;
        name = "";
        if (pid <= 0)
            return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            started = process.StartTime.ToUniversalTime().Ticks;
            name = process.ProcessName;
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
