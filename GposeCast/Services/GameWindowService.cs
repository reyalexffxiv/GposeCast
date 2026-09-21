using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Windows-only game-window boundary used by Resolution Manager.
/// The HWND comes directly from Dalamud instead of being rediscovered by title/class name.
/// </summary>
internal sealed class GameWindowService
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint WmExitSizeMove = 0x0232;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private const int SwRestore = 9;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IPluginLog log;

    public GameWindowService(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.log = log;
    }

    public bool HasWindowHandle => pluginInterface.UiBuilder.WindowHandlePtr != nint.Zero;

    public bool TryGetClientArea(out ResolutionSize size, out string? error)
    {
        size = default;
        error = null;

        if (!TryGetHwnd(out var hwnd, out error))
            return false;

        if (!GetClientRect(hwnd, out var rect))
        {
            var win32 = new Win32Exception(Marshal.GetLastWin32Error());
            error = $"Windows could not read the FFXIV client area: {win32.Message}";
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            error = "Windows reported an invalid FFXIV client-area size.";
            return false;
        }

        size = new ResolutionSize(width, height);
        return true;
    }


    /// <summary>
    /// Fits an existing Borderless FFXIV window to the bounds of the monitor that currently owns it.
    /// This is used after a temporary Windows/VSR display-mode change so the Borderless HWND follows
    /// the new desktop surface without changing window style or turning into a normal oversized window.
    /// </summary>
    public bool TryFitToCurrentMonitor(out ResolutionSize clientArea, out string? error)
    {
        clientArea = default;
        error = null;

        if (!TryGetHwnd(out var hwnd, out error))
            return false;

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == nint.Zero)
        {
            error = "Windows could not determine which monitor contains FFXIV.";
            return false;
        }

        var info = new MonitorInfo
        {
            Size = (uint)Marshal.SizeOf<MonitorInfo>(),
        };

        if (!GetMonitorInfo(monitor, ref info))
        {
            var win32 = new Win32Exception(Marshal.GetLastWin32Error());
            error = $"Windows could not read the FFXIV monitor bounds: {win32.Message}";
            return false;
        }

        var width = info.Monitor.Right - info.Monitor.Left;
        var height = info.Monitor.Bottom - info.Monitor.Top;
        if (width <= 0 || height <= 0)
        {
            error = "Windows returned invalid monitor bounds for FFXIV.";
            return false;
        }

        if (!SetWindowPos(
                hwnd,
                nint.Zero,
                info.Monitor.Left,
                info.Monitor.Top,
                width,
                height,
                SwpNoActivate | SwpNoZOrder | SwpFrameChanged))
        {
            var win32 = new Win32Exception(Marshal.GetLastWin32Error());
            error = $"Windows could not fit the Borderless FFXIV window to its monitor: {win32.Message}";
            return false;
        }

        _ = SendMessage(hwnd, WmExitSizeMove, nint.Zero, nint.Zero);
        return TryGetClientArea(out clientArea, out error);
    }

    /// <summary>Captures the exact native window style and placement for lossless restoration.</summary>
    public bool TryCaptureState(out GameWindowSnapshot snapshot, out string? error)
    {
        snapshot = default;
        error = null;

        if (!TryGetHwnd(out var hwnd, out error))
            return false;

        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement))
        {
            var win32 = new Win32Exception(Marshal.GetLastWin32Error());
            error = $"Windows could not capture the FFXIV window placement: {win32.Message}";
            return false;
        }

        var style = unchecked((uint)GetWindowLongPtr(hwnd, GwlStyle).ToInt64());
        var exStyle = unchecked((uint)GetWindowLongPtr(hwnd, GwlExStyle).ToInt64());
        snapshot = new GameWindowSnapshot(style, exStyle, placement);
        return true;
    }

    /// <summary>Requests an exact client-area size for the game window.</summary>
    public bool TryResizeClientArea(ResolutionSize resolution, out string? error)
    {
        error = null;
        if (!TryGetHwnd(out var hwnd, out error))
            return false;

        try
        {
            var style = unchecked((uint)GetWindowLongPtr(hwnd, GwlStyle).ToInt64());
            var exStyle = unchecked((uint)GetWindowLongPtr(hwnd, GwlExStyle).ToInt64());

            var rect = new NativeRect(0, 0, resolution.Width, resolution.Height);
            AdjustForWindowChrome(hwnd, ref rect, style, exStyle);

            var outerWidth = rect.Right - rect.Left;
            var outerHeight = rect.Bottom - rect.Top;
            if (outerWidth <= 0 || outerHeight <= 0)
            {
                error = "Windows calculated an invalid game-window size.";
                return false;
            }

            _ = ShowWindow(hwnd, SwRestore);
            var flags = SwpNoActivate | SwpNoMove | SwpNoZOrder | SwpFrameChanged;
            if (!SetWindowPos(hwnd, nint.Zero, 0, 0, outerWidth, outerHeight, flags))
            {
                var win32 = new Win32Exception(Marshal.GetLastWin32Error());
                error = $"Windows could not resize the FFXIV window: {win32.Message}";
                return false;
            }

            _ = SendMessage(hwnd, WmExitSizeMove, nint.Zero, nint.Zero);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not resize the FFXIV window: {ex.Message}";
            log.Warning(ex, $"Gpose Cast: failed to resize the FFXIV window to {resolution.Width}x{resolution.Height}.");
            return false;
        }
    }

    /// <summary>Restores native styles and placement captured before Resolution Manager touched the HWND.</summary>
    public bool TryRestoreState(GameWindowSnapshot snapshot, out string? error)
    {
        error = null;
        if (!TryGetHwnd(out var hwnd, out error))
            return false;

        try
        {
            _ = ShowWindow(hwnd, SwRestore);
            _ = SetWindowLongPtr(hwnd, GwlStyle, (nint)unchecked((long)snapshot.Style));
            _ = SetWindowLongPtr(hwnd, GwlExStyle, (nint)unchecked((long)snapshot.ExStyle));

            var placement = snapshot.Placement;
            if (!SetWindowPlacement(hwnd, ref placement))
            {
                var win32 = new Win32Exception(Marshal.GetLastWin32Error());
                error = $"Windows could not restore the FFXIV window placement: {win32.Message}";
                return false;
            }

            if (!SetWindowPos(hwnd, nint.Zero, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize | SwpNoZOrder | SwpFrameChanged))
            {
                var win32 = new Win32Exception(Marshal.GetLastWin32Error());
                error = $"Windows could not finalize the restored FFXIV window style: {win32.Message}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not restore the FFXIV window state: {ex.Message}";
            log.Warning(ex, "Gpose Cast: failed to restore the original FFXIV window state.");
            return false;
        }
    }

    private bool TryGetHwnd(out nint hwnd, out string? error)
    {
        hwnd = nint.Zero;
        error = null;

        if (!OperatingSystem.IsWindows())
        {
            error = "Resolution Manager is only available on Windows.";
            return false;
        }

        hwnd = pluginInterface.UiBuilder.WindowHandlePtr;
        if (hwnd == nint.Zero)
        {
            error = "Dalamud has not exposed the FFXIV window handle yet.";
            return false;
        }

        return true;
    }

    private static void AdjustForWindowChrome(nint hwnd, ref NativeRect rect, uint style, uint exStyle)
    {
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            if (dpi != 0 && AdjustWindowRectExForDpi(ref rect, style, false, exStyle, dpi))
                return;
        }
        catch (EntryPointNotFoundException)
        {
            // Older Windows fallback.
        }

        if (!AdjustWindowRectEx(ref rect, style, false, exStyle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint newLong);


    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustWindowRectEx(ref NativeRect rect, uint style, [MarshalAs(UnmanagedType.Bool)] bool hasMenu, uint exStyle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustWindowRectExForDpi(ref NativeRect rect, uint style, [MarshalAs(UnmanagedType.Bool)] bool hasMenu, uint exStyle, uint dpi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(nint hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);


    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public NativeRect(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativePoint
    {
        public int X;
        public int Y;
    }
}

internal readonly record struct GameWindowSnapshot(uint Style, uint ExStyle, GameWindowService.WindowPlacement Placement);
