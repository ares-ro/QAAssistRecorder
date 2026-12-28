using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace QAAssistRecorder.Interop;

internal sealed record CaptureWindow(IntPtr Handle, string Title);

internal sealed record CaptureDisplay(string DeviceName, Int32Rect Bounds, bool IsPrimary, IntPtr Handle)
{
    public string Title => $"{DeviceName.Replace(@"\\.\DISPLAY", "화면 ")} · {Bounds.Width} × {Bounds.Height}{(IsPrimary ? " (기본)" : string.Empty)}";
}

internal static class CaptureTargets
{
    private const int CloakedWindowAttribute = 14;

    public static IReadOnlyList<CaptureWindow> GetWindows()
    {
        var windows = new List<CaptureWindow>();
        var shellWindow = GetShellWindow();

        bool completed = EnumWindows((windowHandle, parameter) =>
        {
            if (windowHandle == shellWindow || !IsWindowVisible(windowHandle) || IsIconic(windowHandle))
            {
                return true;
            }

            GetWindowThreadProcessId(windowHandle, out uint processId);
            if (processId == (uint)Environment.ProcessId)
            {
                return true;
            }

            if (DwmGetWindowAttribute(windowHandle, CloakedWindowAttribute, out int cloaked, sizeof(int)) >= 0 && cloaked != 0)
            {
                return true;
            }

            if (GetWindowDisplayAffinity(windowHandle, out uint affinity) && affinity != 0)
            {
                return true;
            }

            int titleLength = GetWindowTextLength(windowHandle);
            if (titleLength == 0)
            {
                return true;
            }

            var title = new StringBuilder(titleLength + 1);
            if (GetWindowText(windowHandle, title, title.Capacity) > 0 && IsWindow(windowHandle))
            {
                string windowTitle = title.ToString();
                if (!string.IsNullOrWhiteSpace(windowTitle))
                {
                    windows.Add(new CaptureWindow(windowHandle, windowTitle));
                }
            }

            return true;
        }, IntPtr.Zero);

        if (!completed)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return windows.OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private delegate bool EnumWindowsCallback(IntPtr windowHandle, IntPtr parameter);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr windowHandle, out uint processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr windowHandle);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr windowHandle, StringBuilder title, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr windowHandle, out uint affinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr windowHandle, int attribute, out int value, int size);

    public static IReadOnlyList<CaptureDisplay> GetDisplays()
    {
        var displays = new List<CaptureDisplay>();
        bool completed = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr monitor, IntPtr dc, ref NativeRectangle rectangle, IntPtr parameter) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), DeviceName = string.Empty };
                if (GetMonitorInfo(monitor, ref info))
                {
                    var bounds = info.Bounds;
                    displays.Add(new CaptureDisplay(info.DeviceName,
                        new Int32Rect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
                        (info.Flags & 1) != 0, monitor));
                }
                return true;
            }, IntPtr.Zero);

        if (!completed)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return displays.OrderByDescending(display => display.IsPrimary)
            .ThenBy(display => display.DeviceName, StringComparer.Ordinal).ToList();
    }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, ref NativeRectangle rectangle, IntPtr parameter);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRectangle Bounds;
        public NativeRectangle WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr parameter);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
