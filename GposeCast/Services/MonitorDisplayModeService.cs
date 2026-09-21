using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Dalamud.Plugin;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Windows display-mode boundary used for Borderless high-resolution capture.
///
/// In Borderless mode FFXIV's window is tied to the Windows desktop surface. If the game is rendered
/// above the desktop resolution while the physical client stays smaller, FFXIV/Dalamud input and UI
/// coordinates diverge. The stable solution is therefore to temporarily switch the monitor itself to
/// a driver-exposed mode (for example an AMD VSR / NVIDIA DSR 4K mode), keep FFXIV Borderless, and
/// restore the original display mode afterwards.
///
/// This service never writes display settings to the registry. Changes are dynamic only.
/// </summary>
internal sealed class MonitorDisplayModeService
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int EnumCurrentSettings = -1;
    private const uint CdsTest = 0x00000002;
    private const int DispChangeSuccessful = 0;
    private const uint DmPosition = 0x00000020;

    private readonly IDalamudPluginInterface pluginInterface;

    public MonitorDisplayModeService(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
    }

    public bool TryCaptureCurrent(out MonitorDisplayMode mode, out string? error)
    {
        mode = default;
        error = null;

        if (!TryGetGameMonitorDevice(out var deviceName, out error))
            return false;

        if (!TryReadCurrentMode(deviceName, out var nativeMode, out error))
            return false;

        mode = ToPublicMode(deviceName, nativeMode);
        return true;
    }

    public bool TryGetCurrent(string deviceName, out MonitorDisplayMode mode, out string? error)
    {
        mode = default;
        if (!TryReadCurrentMode(deviceName, out var nativeMode, out error))
            return false;

        mode = ToPublicMode(deviceName, nativeMode);
        return true;
    }

    /// <summary>
    /// Enumerates the distinct resolutions that Windows and the active GPU driver currently expose
    /// for the monitor containing FFXIV. This is vendor-neutral: native modes, AMD VSR, NVIDIA
    /// DSR/DLDSR, Intel supersampling modes, and similar driver features all appear through the same
    /// Windows display-mode API when they are available.
    /// </summary>
    public bool TryGetAvailableResolutions(out IReadOnlyList<ResolutionSize> resolutions, out string? error)
    {
        resolutions = Array.Empty<ResolutionSize>();
        error = null;

        if (!TryGetGameMonitorDevice(out var deviceName, out error))
            return false;

        var unique = new HashSet<ResolutionSize>();
        for (var index = 0; ; index++)
        {
            var mode = CreateDevMode();
            if (!EnumDisplaySettingsEx(deviceName, index, ref mode, 0))
                break;

            if (mode.PelsWidth == 0 || mode.PelsHeight == 0)
                continue;

            unique.Add(new ResolutionSize((int)mode.PelsWidth, (int)mode.PelsHeight));
        }

        if (unique.Count == 0)
        {
            error = $"Windows did not report any display modes for {deviceName}.";
            return false;
        }

        var sorted = new List<ResolutionSize>(unique);
        sorted.Sort(static (left, right) =>
        {
            var areaCompare = ((long)left.Width * left.Height).CompareTo((long)right.Width * right.Height);
            return areaCompare != 0 ? areaCompare : left.Width.CompareTo(right.Width);
        });

        resolutions = sorted;
        return true;
    }

    /// <summary>
    /// Resolves a driver-exposed mode for the requested resolution. We prefer the current refresh rate,
    /// then the closest available refresh rate. This means a VSR/DSR mode is used only if Windows and
    /// the active GPU driver already advertise it for this monitor.
    /// </summary>
    public bool TryResolveMode(
        string deviceName,
        ResolutionSize target,
        uint preferredRefreshRate,
        out MonitorDisplayMode selected,
        out string? error)
    {
        selected = default;
        error = null;

        var candidates = new List<DevMode>();
        for (var index = 0; ; index++)
        {
            var mode = CreateDevMode();
            if (!EnumDisplaySettingsEx(deviceName, index, ref mode, 0))
                break;

            if (mode.PelsWidth == (uint)target.Width && mode.PelsHeight == (uint)target.Height)
                candidates.Add(mode);
        }

        if (candidates.Count == 0)
        {
            error = $"Windows does not expose {target} for the monitor running FFXIV. Enable a driver virtual-resolution mode (AMD VSR / NVIDIA DSR) for an interactive high-resolution workspace.";
            return false;
        }

        DevMode best = candidates[0];
        var bestDistance = RefreshDistance(best.DisplayFrequency, preferredRefreshRate);
        for (var i = 1; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var distance = RefreshDistance(candidate.DisplayFrequency, preferredRefreshRate);
            if (distance < bestDistance || (distance == bestDistance && candidate.DisplayFrequency > best.DisplayFrequency))
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        // Position belongs to the multi-monitor topology, not to the temporary capture resolution.
        // Never ask ChangeDisplaySettingsEx to move the monitor.
        best.Fields &= ~DmPosition;

        var testResult = ChangeDisplaySettingsEx(deviceName, ref best, nint.Zero, CdsTest, nint.Zero);
        if (testResult != DispChangeSuccessful)
        {
            error = $"Windows rejected {target} for the FFXIV monitor during validation ({DescribeResult(testResult)}).";
            return false;
        }

        selected = ToPublicMode(deviceName, best);
        return true;
    }

    public bool TryApply(MonitorDisplayMode requested, out string? error)
    {
        error = null;

        if (!TryFindExactMode(requested, out var nativeMode, out error))
            return false;

        nativeMode.Fields &= ~DmPosition;
        var result = ChangeDisplaySettingsEx(requested.DeviceName, ref nativeMode, nint.Zero, 0, nint.Zero);
        if (result != DispChangeSuccessful)
        {
            error = $"Windows could not switch the FFXIV monitor to {requested.Resolution}: {DescribeResult(result)}.";
            return false;
        }

        return true;
    }

    private bool TryGetGameMonitorDevice(out string deviceName, out string? error)
    {
        deviceName = string.Empty;
        error = null;

        if (!OperatingSystem.IsWindows())
        {
            error = "Resolution Manager is only available on Windows.";
            return false;
        }

        var hwnd = pluginInterface.UiBuilder.WindowHandlePtr;
        if (hwnd == nint.Zero)
        {
            error = "Dalamud has not exposed the FFXIV window handle yet.";
            return false;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == nint.Zero)
        {
            error = "Windows could not determine which monitor contains FFXIV.";
            return false;
        }

        var info = new MonitorInfoEx
        {
            Size = (uint)Marshal.SizeOf<MonitorInfoEx>(),
            DeviceName = string.Empty,
        };

        if (!GetMonitorInfo(monitor, ref info))
        {
            var win32 = new Win32Exception(Marshal.GetLastWin32Error());
            error = $"Windows could not read the FFXIV monitor: {win32.Message}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(info.DeviceName))
        {
            error = "Windows returned an empty display-device name for the FFXIV monitor.";
            return false;
        }

        deviceName = info.DeviceName;
        return true;
    }

    private static bool TryReadCurrentMode(string deviceName, out DevMode mode, out string? error)
    {
        mode = CreateDevMode();
        error = null;

        if (EnumDisplaySettingsEx(deviceName, EnumCurrentSettings, ref mode, 0))
            return true;

        var win32 = new Win32Exception(Marshal.GetLastWin32Error());
        error = $"Windows could not read the current display mode for {deviceName}: {win32.Message}";
        return false;
    }

    private static bool TryFindExactMode(MonitorDisplayMode requested, out DevMode mode, out string? error)
    {
        mode = default;
        error = null;

        DevMode? resolutionFallback = null;
        for (var index = 0; ; index++)
        {
            var candidate = CreateDevMode();
            if (!EnumDisplaySettingsEx(requested.DeviceName, index, ref candidate, 0))
                break;

            if (candidate.PelsWidth != (uint)requested.Resolution.Width ||
                candidate.PelsHeight != (uint)requested.Resolution.Height)
            {
                continue;
            }

            resolutionFallback ??= candidate;

            var refreshMatches = requested.RefreshRate == 0 || candidate.DisplayFrequency == requested.RefreshRate;
            var bitsMatch = requested.BitsPerPixel == 0 || candidate.BitsPerPel == requested.BitsPerPixel;
            if (refreshMatches && bitsMatch)
            {
                mode = candidate;
                return true;
            }
        }

        if (resolutionFallback is { } fallback)
        {
            mode = fallback;
            return true;
        }

        error = $"The display mode {requested.Resolution} is no longer exposed for {requested.DeviceName}.";
        return false;
    }

    private static MonitorDisplayMode ToPublicMode(string deviceName, DevMode mode) => new(
        deviceName,
        new ResolutionSize((int)mode.PelsWidth, (int)mode.PelsHeight),
        mode.DisplayFrequency,
        mode.BitsPerPel);

    private static long RefreshDistance(uint actual, uint preferred)
    {
        if (preferred <= 1)
            return actual <= 1 ? 0 : actual;
        if (actual <= 1)
            return long.MaxValue / 4;
        return Math.Abs((long)actual - preferred);
    }

    private static string DescribeResult(int result) => result switch
    {
        0 => "success",
        1 => "restart required",
        -1 => "driver failed the mode change",
        -2 => "unsupported graphics mode",
        -3 => "unable to update settings",
        -4 => "invalid flags",
        -5 => "invalid parameters",
        -6 => "DualView conflict",
        _ => $"display error {result}",
    };

    private static DevMode CreateDevMode() => new()
    {
        Size = (ushort)Marshal.SizeOf<DevMode>(),
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx monitorInfo);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsEx(string deviceName, int modeNum, ref DevMode devMode, uint flags);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref DevMode devMode, nint hwnd, uint flags, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // DEVMODEW is 220 bytes. Explicit layout avoids marshaling ambiguity around its two native unions.
    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode, Size = 220)]
    private unsafe struct DevMode
    {
        [FieldOffset(0)] public fixed char DeviceName[32];
        [FieldOffset(64)] public ushort SpecVersion;
        [FieldOffset(66)] public ushort DriverVersion;
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(70)] public ushort DriverExtra;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(76)] public int PositionX;
        [FieldOffset(80)] public int PositionY;
        [FieldOffset(84)] public uint DisplayOrientation;
        [FieldOffset(88)] public uint DisplayFixedOutput;
        [FieldOffset(92)] public short Color;
        [FieldOffset(94)] public short Duplex;
        [FieldOffset(96)] public short YResolution;
        [FieldOffset(98)] public short TTOption;
        [FieldOffset(100)] public short Collate;
        [FieldOffset(102)] public fixed char FormName[32];
        [FieldOffset(166)] public ushort LogPixels;
        [FieldOffset(168)] public uint BitsPerPel;
        [FieldOffset(172)] public uint PelsWidth;
        [FieldOffset(176)] public uint PelsHeight;
        [FieldOffset(180)] public uint DisplayFlags;
        [FieldOffset(184)] public uint DisplayFrequency;
        [FieldOffset(188)] public uint ICMMethod;
        [FieldOffset(192)] public uint ICMIntent;
        [FieldOffset(196)] public uint MediaType;
        [FieldOffset(200)] public uint DitherType;
        [FieldOffset(204)] public uint Reserved1;
        [FieldOffset(208)] public uint Reserved2;
        [FieldOffset(212)] public uint PanningWidth;
        [FieldOffset(216)] public uint PanningHeight;
    }
}

internal readonly record struct MonitorDisplayMode(
    string DeviceName,
    ResolutionSize Resolution,
    uint RefreshRate,
    uint BitsPerPixel)
{
    public override string ToString() => RefreshRate > 1
        ? $"{Resolution} @ {RefreshRate} Hz"
        : Resolution.ToString();
}
