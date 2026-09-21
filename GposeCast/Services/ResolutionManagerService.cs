using System;
using System.Collections.Generic;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Session-scoped coordinator for temporary high-resolution GPose rendering.
///
/// Resolution Manager has two deliberately different paths:
/// - Display mode: interactive Borderless high resolution. Windows temporarily switches the monitor to
///   a driver-exposed mode (native, AMD VSR, NVIDIA DSR/DLDSR, etc.) so desktop, client, render surface,
///   Dalamud UI and mouse coordinates remain 1:1.
/// - Hi-Res Output: render-only toggle inspired by the proven KtisisPyon workflow. Windows and the HWND
///   stay at their original size while only FFXIV's Device render resolution is raised. The user takes the
///   ReShade/GShade screenshot and toggles again to restore the original render state.
///
/// The original monitor mode, FFXIV render resolution, screen mode, and native window placement are
/// captured once per session and restored together.
/// </summary>
public sealed class ResolutionManagerService : IDisposable
{
    public const int MinimumDimension = 320;
    public const int MaximumDimension = 5760;
    public const long MaximumPixelCount = 5760L * 3240L;

    private const int PhaseTimeoutTicks = 240;
    private const int RetryIntervalTicks = 8;
    private const long RefreshIntervalMilliseconds = 250;
    private const long DisplayModeRefreshIntervalMilliseconds = 5000;

    private enum ChangePhase
    {
        None,
        WaitingForDesktopMode,
        WaitingForRender,
        WaitingForWindow,
        WaitingForRestore,
    }

    private readonly FfxivResolutionBackend resolutionBackend;
    private readonly GameWindowService gameWindow;
    private readonly FfxivDisplayModeService displayModeService;
    private readonly MonitorDisplayModeService monitorDisplayModeService;
    private readonly Configuration configuration;
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IClientState clientState;
    private readonly IPluginLog log;
    private readonly List<ResolutionSize> availableDisplayResolutions = new();

    private ResolutionSize? pendingResolution;
    private bool pendingIsRestore;
    private ResolutionSize? activeRenderTarget;
    private ResolutionSize? activeWindowTarget;
    private MonitorDisplayMode? activeMonitorTarget;
    private ResolutionSessionPath activeSessionPath;
    private ChangePhase phase;
    private int phaseTicksRemaining;
    private int retryCountdown;
    private long lastRefreshTicks;
    private long lastDisplayModeRefreshTicks;
    private volatile bool resizeBuffersObserved;
    private GameWindowSnapshot? originalWindowSnapshot;
    private MonitorDisplayMode? originalMonitorMode;
    private bool startupRecoveryPending;

    public ResolutionSize? CurrentResolution { get; private set; }
    public ResolutionSize? CurrentWindowClientArea { get; private set; }
    public ResolutionSize? CurrentDesktopResolution { get; private set; }
    public FfxivDisplayMode CurrentDisplayMode { get; private set; } = FfxivDisplayMode.Unknown;

    public ResolutionSize? OriginalResolution { get; private set; }
    public ResolutionSize? OriginalWindowClientArea { get; private set; }
    public ResolutionSize? OriginalDesktopResolution => originalMonitorMode?.Resolution;
    public FfxivDisplayMode OriginalDisplayMode { get; private set; } = FfxivDisplayMode.Unknown;
    /// <summary>The backend chosen for the current temporary-resolution session.</summary>
    public ResolutionSessionPath SessionPath { get; private set; } = ResolutionSessionPath.None;

    public bool IsBusy => pendingResolution is not null || phase != ChangePhase.None;
    public bool CanRestore => OriginalResolution is not null;
    public string StatusMessage { get; private set; } = "Ready.";
    public bool StatusIsError { get; private set; }

    internal ResolutionManagerService(
        Configuration configuration,
        FfxivResolutionBackend resolutionBackend,
        GameWindowService gameWindow,
        FfxivDisplayModeService displayModeService,
        MonitorDisplayModeService monitorDisplayModeService,
        IDalamudPluginInterface pluginInterface,
        IClientState clientState,
        IPluginLog log)
    {
        this.configuration = configuration;
        this.resolutionBackend = resolutionBackend;
        this.gameWindow = gameWindow;
        this.displayModeService = displayModeService;
        this.monitorDisplayModeService = monitorDisplayModeService;
        this.pluginInterface = pluginInterface;
        this.clientState = clientState;
        this.log = log;
        pluginInterface.UiBuilder.ResizeBuffers += OnResizeBuffers;
        LoadPersistedRecoveryBaseline();
    }

    /// <summary>Returns whether Windows currently exposes this resolution on the FFXIV monitor.</summary>
    public bool IsDisplayModeAvailable(ResolutionSize target) => availableDisplayResolutions.Contains(target);

    /// <summary>
    /// Returns the path GPose Cast would use for the requested resolution without changing any state.
    /// Driver-exposed Borderless modes are preferred because the UI and mouse remain fully aligned.
    /// Otherwise GPose Cast falls back to the KtisisPyon-style render-only Hi-Res output.
    /// </summary>
    public ResolutionSessionPath GetPreferredPath(ResolutionSize target)
    {
        var baseMode = OriginalResolution is not null ? OriginalDisplayMode : CurrentDisplayMode;
        if (baseMode == FfxivDisplayMode.Borderless && IsDisplayModeAvailable(target))
            return ResolutionSessionPath.DisplayMode;

        return baseMode is FfxivDisplayMode.Borderless or FfxivDisplayMode.Windowed
            ? ResolutionSessionPath.HiResOutput
            : ResolutionSessionPath.None;
    }

    /// <summary>Queues the selected high-resolution target using the safest available path.</summary>
    public bool RequestApply(int width, int height)
    {
        var target = new ResolutionSize(width, height);
        if (!Validate(target, out var error))
        {
            SetError(error!);
            return false;
        }

        if (!clientState.IsGPosing)
        {
            SetError("Resolution Manager is only available while GPose is active.");
            return false;
        }

        if (!gameWindow.HasWindowHandle)
        {
            SetError("FFXIV's game window is not ready yet.");
            return false;
        }

        pendingResolution = target;
        pendingIsRestore = false;
        StatusMessage = $"Queued {target}.";
        StatusIsError = false;
        return true;
    }

    /// <summary>
    /// Toggles the selected Hi-Res output. If Resolution Manager already owns a temporary state,
    /// this restores the exact pre-toggle state; otherwise it applies the requested target using the preferred available path.
    /// </summary>
    public bool RequestToggle(int width, int height, string reason = "toggle")
    {
        if (IsBusy)
            return false;

        if (CanRestore)
            return RequestRestore(reason);

        return RequestApply(width, height);
    }

    public bool RequestRestore(string reason = "manual restore")
    {
        if (OriginalResolution is not { } original)
        {
            SetError("There is no saved pre-resize resolution to restore.");
            return false;
        }

        pendingResolution = original;
        pendingIsRestore = true;
        StatusMessage = $"Restore queued: {original}.";
        StatusIsError = false;
        log.Debug($"Gpose Cast: resolution restore queued ({reason}) to {original.Width}x{original.Height}.");
        return true;
    }

    public void Update()
    {
        // Crash/restart recovery takes priority over everything else. A persisted baseline can only belong
        // to an interrupted previous process/session, so restore it even if the plugin was reloaded in GPose.
        if (startupRecoveryPending && OriginalResolution is not null && !IsBusy && pendingResolution is null)
        {
            RequestRestore("startup recovery");
            startupRecoveryPending = false;
        }
        // Fail-safe invariant: a temporary resolution state must never remain owned while GPose is inactive.
        // This catches missed transition timing even when the explicit GPose-left transition is lost.
        else if (OriginalResolution is not null && !clientState.IsGPosing && !IsBusy && pendingResolution is null)
        {
            RequestRestore("GPose inactive safety net");
        }

        if (pendingResolution is { } pending && phase == ChangePhase.None)
        {
            var isRestore = pendingIsRestore;
            pendingResolution = null;
            pendingIsRestore = false;
            BeginChange(pending, isRestore);
        }

        switch (phase)
        {
            case ChangePhase.WaitingForDesktopMode:
                VerifyDesktopMode();
                break;
            case ChangePhase.WaitingForRender:
                VerifyRender();
                break;
            case ChangePhase.WaitingForWindow:
                VerifyWindow();
                break;
            case ChangePhase.WaitingForRestore:
                VerifyRestore();
                break;
        }

        var now = Environment.TickCount64;
        if (resizeBuffersObserved || now - lastRefreshTicks >= RefreshIntervalMilliseconds)
        {
            resizeBuffersObserved = false;
            RefreshCurrentState(force: true);
        }

        if (!IsBusy && clientState.IsGPosing && now - lastDisplayModeRefreshTicks >= DisplayModeRefreshIntervalMilliseconds)
            RefreshAvailableDisplayModes(force: true);
    }

    public void OnGposeEntered()
    {
        if (phase == ChangePhase.None && pendingResolution is null && OriginalResolution is null)
        {
            StatusMessage = "Ready.";
            StatusIsError = false;
        }

        RefreshCurrentState(force: true);
        RefreshAvailableDisplayModes(force: true);
    }

    public void OnGposeLeft()
    {
        if (OriginalResolution is not null)
        {
            log.Information("Gpose Cast: GPose ended while Resolution Manager owns a temporary display state; restoring immediately.");
            RequestRestore("GPose ended");
        }
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.ResizeBuffers -= OnResizeBuffers;

        if (OriginalResolution is not { } original)
            return;

        try
        {
            if (originalMonitorMode is { } monitorMode)
                _ = monitorDisplayModeService.TryApply(monitorMode, out _);

            if (OriginalDisplayMode != FfxivDisplayMode.Unknown)
                _ = displayModeService.TrySetMode(OriginalDisplayMode, out _);

            _ = resolutionBackend.TryRequestResolution(original, out var resolutionError);
            if (resolutionError is not null)
                log.Warning($"Gpose Cast: unload resolution restore request failed: {resolutionError}");

            if (originalWindowSnapshot is { } snapshot)
                _ = gameWindow.TryRestoreState(snapshot, out _);
            else if (OriginalWindowClientArea is { } originalWindow)
                _ = gameWindow.TryResizeClientArea(originalWindow, out _);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Gpose Cast: best-effort resolution restore failed during plugin unload.");
        }
    }

    private void BeginChange(ResolutionSize renderTarget, bool isRestore)
    {
        if (!ReadCurrentState(out var currentRender, out var currentWindow, out var displayMode, out var error))
        {
            SetError(error!);
            return;
        }

        if (isRestore)
        {
            activeRenderTarget = renderTarget;
            activeSessionPath = SessionPath;
            retryCountdown = 0;
            BeginRestore();
            return;
        }

        MonitorDisplayMode? currentMonitor = null;
        if (monitorDisplayModeService.TryCaptureCurrent(out var capturedMonitor, out _))
        {
            currentMonitor = capturedMonitor;
            CurrentDesktopResolution = capturedMonitor.Resolution;
        }

        var baseMode = OriginalResolution is not null ? OriginalDisplayMode : displayMode;
        var resolvedPath = ResolvePath(baseMode, renderTarget, currentMonitor, out var resolvedMonitorTarget, out error);
        if (resolvedPath == ResolutionSessionPath.None)
        {
            SetError(error ?? "Could not choose a safe resolution method for this resolution.");
            return;
        }

        if (OriginalResolution is not null && SessionPath != ResolutionSessionPath.None && SessionPath != resolvedPath)
        {
            SetError($"Restore the current {SessionPathLabel(SessionPath)} session before switching to {SessionPathLabel(resolvedPath)}.");
            return;
        }

        if (OriginalResolution is null)
        {
            if (!gameWindow.TryCaptureState(out var snapshot, out var snapshotError))
            {
                SetError(snapshotError ?? "Could not capture the original FFXIV window state.");
                return;
            }

            OriginalResolution = currentRender;
            OriginalWindowClientArea = currentWindow;
            OriginalDisplayMode = displayMode;
            originalWindowSnapshot = snapshot;
            originalMonitorMode = currentMonitor;
            SessionPath = resolvedPath;
            PersistRecoveryBaseline();

            var desktopText = currentMonitor is { } monitor
                ? $", desktop {monitor.Resolution} @ {monitor.RefreshRate} Hz"
                : string.Empty;
            log.Information($"Gpose Cast: saved pre-resize render {currentRender.Width}x{currentRender.Height}, window {currentWindow.Width}x{currentWindow.Height}, mode {displayMode}{desktopText}; resolution path {resolvedPath}.");
        }

        activeRenderTarget = renderTarget;
        activeSessionPath = resolvedPath;
        activeMonitorTarget = resolvedMonitorTarget;
        retryCountdown = 0;

        if (resolvedPath == ResolutionSessionPath.DisplayMode)
        {
            if (displayMode != FfxivDisplayMode.Borderless)
            {
                ResetActiveChange();
                SetError("Display-mode high resolution requires FFXIV to be Borderless Windowed. Restore the current resolution session first.");
                return;
            }

            if (activeMonitorTarget is not { } monitorTarget)
            {
                ResetActiveChange();
                SetError($"Windows does not expose {renderTarget} for the FFXIV monitor.");
                return;
            }

            if (currentMonitor is { } current && DisplayModeMatches(current, monitorTarget))
            {
                BeginRenderRequest();
                return;
            }

            if (!monitorDisplayModeService.TryApply(monitorTarget, out var displayError))
            {
                ResetActiveChange();
                SetError(displayError ?? $"Windows could not switch the FFXIV monitor to {renderTarget}.");
                return;
            }

            phase = ChangePhase.WaitingForDesktopMode;
            phaseTicksRemaining = PhaseTimeoutTicks;
            StatusMessage = $"Display mode: switching the FFXIV monitor to {monitorTarget.Resolution}...";
            StatusIsError = false;
            return;
        }

        BeginHiResOutput();
    }

    private ResolutionSessionPath ResolvePath(
        FfxivDisplayMode baseMode,
        ResolutionSize target,
        MonitorDisplayMode? currentMonitor,
        out MonitorDisplayMode? resolvedMonitorTarget,
        out string? error)
    {
        resolvedMonitorTarget = null;
        error = null;

        if (baseMode == FfxivDisplayMode.FullScreen)
        {
            error = "Hi-Res Output is not supported in Full Screen. Switch FFXIV to Borderless Windowed or Windowed first.";
            return ResolutionSessionPath.None;
        }

        // Prefer the clean interactive path whenever Windows/GPU exposes the target for Borderless.
        if (baseMode == FfxivDisplayMode.Borderless && currentMonitor is { } monitor)
        {
            var preferredRefresh = originalMonitorMode?.RefreshRate ?? monitor.RefreshRate;
            if (monitorDisplayModeService.TryResolveMode(
                    monitor.DeviceName,
                    target,
                    preferredRefresh,
                    out var targetMonitor,
                    out _))
            {
                resolvedMonitorTarget = targetMonitor;
                return ResolutionSessionPath.DisplayMode;
            }
        }

        // Fallback proven by KtisisPyon: leave the Windows desktop/window alone and temporarily
        // raise only FFXIV's render target. The user takes the ReShade/GShade shot and toggles back.
        return ResolutionSessionPath.HiResOutput;
    }

    private void BeginHiResOutput()
    {
        if (activeRenderTarget is not { } target)
        {
            ResetActiveChange();
            return;
        }

        // Crucially, do not touch the Windows display mode, FFXIV ScreenMode or HWND geometry here.
        // This mirrors the proven KtisisPyon-style Hi-Res toggle: the desktop/window stay put while
        // only FFXIV's render target changes. UI/input can therefore be mis-scaled until Restore.
        StatusMessage = $"Preparing temporary Hi-Res render {target}...";
        StatusIsError = false;
        BeginRenderRequest();
    }

    private void VerifyDesktopMode()
    {
        if (activeMonitorTarget is not { } monitorTarget)
        {
            ResetActiveChange();
            return;
        }

        if (monitorDisplayModeService.TryGetCurrent(monitorTarget.DeviceName, out var actualMode, out _))
        {
            CurrentDesktopResolution = actualMode.Resolution;
            if (DisplayModeMatches(actualMode, monitorTarget))
            {
                _ = gameWindow.TryFitToCurrentMonitor(out var client, out _);
                if (client.Width > 0)
                    CurrentWindowClientArea = client;

                BeginRenderRequest();
                return;
            }
        }

        ReassertOnInterval(() => _ = monitorDisplayModeService.TryApply(monitorTarget, out _));

        if (--phaseTicksRemaining > 0)
            return;

        var desktopText = CurrentDesktopResolution?.ToString() ?? "unknown";
        ResetActiveChange();
        SetError($"Windows did not settle at {monitorTarget.Resolution}. Current desktop: {desktopText}. Restore remains available.");
    }

    private void BeginRenderRequest()
    {
        if (activeRenderTarget is not { } target)
        {
            ResetActiveChange();
            return;
        }

        if (activeSessionPath == ResolutionSessionPath.DisplayMode)
        {
            _ = gameWindow.TryFitToCurrentMonitor(out var client, out _);
            if (client.Width > 0)
                CurrentWindowClientArea = client;
        }

        if (resolutionBackend.TryGetCurrentResolution(out var current, out _))
        {
            CurrentResolution = current;
            if (current == target)
            {
                if (activeSessionPath == ResolutionSessionPath.HiResOutput)
                    CompleteHiResOutputApply();
                else
                    StartWindowPhase();
                return;
            }
        }

        if (!resolutionBackend.TryRequestResolution(target, out var resolutionError))
        {
            ResetActiveChange();
            SetError(resolutionError ?? "FFXIV rejected the render-resolution request.");
            return;
        }

        phase = ChangePhase.WaitingForRender;
        phaseTicksRemaining = PhaseTimeoutTicks;
        StatusMessage = activeSessionPath switch
        {
            ResolutionSessionPath.DisplayMode => $"Desktop ready. Applying Borderless render {target}...",
            ResolutionSessionPath.HiResOutput => $"Hi-Res Output: applying temporary render {target}...",
            _ => $"Applying render {target}...",
        };
        StatusIsError = false;
    }

    private void VerifyRender()
    {
        if (activeRenderTarget is not { } target)
        {
            ResetActiveChange();
            return;
        }

        if (resolutionBackend.TryGetCurrentResolution(out var actual, out _))
        {
            CurrentResolution = actual;
            if (actual == target)
            {
                if (activeSessionPath == ResolutionSessionPath.HiResOutput)
                    CompleteHiResOutputApply();
                else
                    StartWindowPhase();
                return;
            }
        }

        ReassertOnInterval(() =>
        {
            if (activeSessionPath == ResolutionSessionPath.DisplayMode)
                _ = gameWindow.TryFitToCurrentMonitor(out _, out _);
            _ = resolutionBackend.TryRequestResolution(target, out _);
        });

        if (--phaseTicksRemaining > 0)
            return;

        var currentText = CurrentResolution is { } current ? current.ToString() : "unknown";
        ResetActiveChange();
        SetError($"FFXIV render did not settle at {target}. Current render: {currentText}.");
    }

    private void StartWindowPhase()
    {
        if (activeRenderTarget is not { } renderTarget)
        {
            ResetActiveChange();
            return;
        }

        activeWindowTarget = renderTarget;
        phase = ChangePhase.WaitingForWindow;
        phaseTicksRemaining = PhaseTimeoutTicks;
        retryCountdown = 0;
        StatusMessage = $"Render ready. Fitting Borderless window to {renderTarget} desktop...";
        StatusIsError = false;

        AttemptWindowTarget();
    }

    private void VerifyWindow()
    {
        if (activeWindowTarget is not { } windowTarget || activeRenderTarget is not { } renderTarget)
        {
            ResetActiveChange();
            return;
        }

        var renderOk = resolutionBackend.TryGetCurrentResolution(out var actualRender, out _)
            && actualRender == renderTarget;
        if (actualRender.Width > 0)
            CurrentResolution = actualRender;

        var windowOk = gameWindow.TryGetClientArea(out var actualWindow, out _)
            && actualWindow == windowTarget;
        if (actualWindow.Width > 0)
            CurrentWindowClientArea = actualWindow;

        var desktopOk = true;
        if (activeSessionPath == ResolutionSessionPath.DisplayMode && activeMonitorTarget is { } monitorTarget)
        {
            desktopOk = monitorDisplayModeService.TryGetCurrent(monitorTarget.DeviceName, out var actualDesktop, out _)
                && DisplayModeMatches(actualDesktop, monitorTarget);
            if (actualDesktop.Resolution.Width > 0)
                CurrentDesktopResolution = actualDesktop.Resolution;
        }

        var modeOk = true;

        if (renderOk && windowOk && desktopOk && modeOk)
        {
            CompleteApply(actualWindow);
            return;
        }

        ReassertOnInterval(() =>
        {
            if (!desktopOk && activeMonitorTarget is { } targetMode)
                _ = monitorDisplayModeService.TryApply(targetMode, out _);
            if (!renderOk)
                _ = resolutionBackend.TryRequestResolution(renderTarget, out _);
            if (!windowOk)
                AttemptWindowTarget();
        });

        if (--phaseTicksRemaining > 0)
            return;

        var renderText = CurrentResolution?.ToString() ?? "unknown";
        var windowText = CurrentWindowClientArea?.ToString() ?? "unknown";
        var desktopText = CurrentDesktopResolution?.ToString() ?? "unchanged";
        ResetActiveChange();
        SetError($"Could not prepare the requested high-resolution state. Desktop: {desktopText}; render: {renderText}; window: {windowText}. Restore is still available.");
    }


    private void CompleteHiResOutputApply()
    {
        if (activeRenderTarget is not { } renderTarget)
        {
            ResetActiveChange();
            return;
        }

        if (gameWindow.TryGetClientArea(out var client, out _))
            CurrentWindowClientArea = client;

        ResetActiveChange();
        StatusMessage = $"Hi-Res Output active: {renderTarget}. Reload/reselect ReShade if needed, take the shot, then toggle again to restore.";
        StatusIsError = false;
    }

    private void BeginRestore()
    {
        if (OriginalResolution is not { } originalRender)
        {
            ResetActiveChange();
            SetError("The original render resolution is no longer available.");
            return;
        }

        phase = ChangePhase.WaitingForRestore;
        phaseTicksRemaining = PhaseTimeoutTicks;
        retryCountdown = 0;
        var desktopSuffix = originalMonitorMode is { } monitor ? $", desktop {monitor.Resolution}" : string.Empty;
        StatusMessage = $"Restoring render {originalRender}{desktopSuffix} and {OriginalDisplayMode} mode...";
        StatusIsError = false;

        AttemptRestoreState();
    }

    private void VerifyRestore()
    {
        if (OriginalResolution is not { } originalRender)
        {
            ResetActiveChange();
            return;
        }

        var desktopOk = true;
        if (originalMonitorMode is { } originalMonitor)
        {
            desktopOk = monitorDisplayModeService.TryGetCurrent(originalMonitor.DeviceName, out var currentMonitor, out _)
                && DisplayModeMatches(currentMonitor, originalMonitor);
            if (currentMonitor.Resolution.Width > 0)
                CurrentDesktopResolution = currentMonitor.Resolution;
        }

        var renderOk = resolutionBackend.TryGetCurrentResolution(out var currentRender, out _)
            && currentRender == originalRender;
        if (currentRender.Width > 0)
            CurrentResolution = currentRender;

        var modeOk = displayModeService.TryGetMode(out var currentMode, out _)
            && currentMode == OriginalDisplayMode;
        CurrentDisplayMode = currentMode;

        var windowOk = true;
        if (OriginalWindowClientArea is { } originalWindow)
        {
            windowOk = gameWindow.TryGetClientArea(out var currentWindow, out _)
                && currentWindow == originalWindow;
            if (currentWindow.Width > 0)
                CurrentWindowClientArea = currentWindow;
        }

        if (desktopOk && renderOk && modeOk && windowOk)
        {
            var restoredWindow = CurrentWindowClientArea?.ToString() ?? "original";
            var restoredMode = OriginalDisplayMode;
            var desktopText = CurrentDesktopResolution is { } desktop ? $", desktop {desktop}" : string.Empty;
            ResetActiveChange();
            StatusMessage = $"Restored render {originalRender}, window {restoredWindow}{desktopText}, mode {restoredMode}.";
            StatusIsError = false;
            log.Information($"Gpose Cast: Resolution Manager restore verified: render {originalRender}, window {restoredWindow}{desktopText}, mode {restoredMode}.");
            ClearRestoreBaseline();
            RefreshAvailableDisplayModes(force: true);
            return;
        }

        ReassertOnInterval(AttemptRestoreState);

        if (--phaseTicksRemaining > 0)
            return;

        var renderText = CurrentResolution?.ToString() ?? "unknown";
        var windowText = CurrentWindowClientArea?.ToString() ?? "unknown";
        var desktopStatus = CurrentDesktopResolution?.ToString() ?? "unknown";
        var modeText = CurrentDisplayMode.ToString();
        ResetActiveChange();
        SetError($"Restore did not fully settle. Desktop: {desktopStatus}; render: {renderText}; window: {windowText}; mode: {modeText}. You can press Restore again.");
    }

    private void AttemptRestoreState()
    {
        var desktopReady = true;
        if (originalMonitorMode is { } originalMonitor)
        {
            desktopReady = monitorDisplayModeService.TryGetCurrent(originalMonitor.DeviceName, out var currentMonitor, out _)
                && DisplayModeMatches(currentMonitor, originalMonitor);
            if (currentMonitor.Resolution.Width > 0)
                CurrentDesktopResolution = currentMonitor.Resolution;

            if (!desktopReady)
            {
                _ = monitorDisplayModeService.TryApply(originalMonitor, out _);
                return;
            }
        }

        if (!desktopReady)
            return;

        if (OriginalDisplayMode != FfxivDisplayMode.Unknown)
            _ = displayModeService.TrySetMode(OriginalDisplayMode, out _);

        if (OriginalResolution is { } originalRender)
            _ = resolutionBackend.TryRequestResolution(originalRender, out _);

        if (originalWindowSnapshot is { } snapshot)
            _ = gameWindow.TryRestoreState(snapshot, out _);
        else if (OriginalWindowClientArea is { } originalWindow)
            _ = gameWindow.TryResizeClientArea(originalWindow, out _);
    }

    private void CompleteApply(ResolutionSize actualWindow)
    {
        if (activeRenderTarget is not { } renderTarget)
        {
            ResetActiveChange();
            return;
        }

        var completedPath = activeSessionPath;
        ResetActiveChange();
        StatusMessage = completedPath switch
        {
            ResolutionSessionPath.DisplayMode => $"Resolution active: {renderTarget}. Reload/reselect ReShade if needed.",
            _ => $"Active: render {renderTarget}, window {actualWindow}.",
        };
        StatusIsError = false;
    }

    private bool ReadCurrentState(out ResolutionSize render, out ResolutionSize window, out FfxivDisplayMode mode, out string? error)
    {
        render = default;
        window = default;
        mode = FfxivDisplayMode.Unknown;
        error = null;

        if (!resolutionBackend.TryGetCurrentResolution(out render, out var renderError))
        {
            error = renderError ?? "Could not read the current FFXIV render resolution.";
            return false;
        }

        if (!gameWindow.TryGetClientArea(out window, out var windowError))
        {
            error = windowError ?? "Could not read the current FFXIV window size.";
            return false;
        }

        if (!displayModeService.TryGetMode(out mode, out var modeError))
        {
            error = modeError ?? "Could not determine FFXIV's current display mode.";
            return false;
        }

        CurrentResolution = render;
        CurrentWindowClientArea = window;
        CurrentDisplayMode = mode;

        if (monitorDisplayModeService.TryCaptureCurrent(out var desktopMode, out _))
            CurrentDesktopResolution = desktopMode.Resolution;

        return true;
    }

    private void AttemptWindowTarget()
    {
        if (activeSessionPath != ResolutionSessionPath.DisplayMode)
            return;

        if (!gameWindow.TryFitToCurrentMonitor(out var actualWindow, out var borderlessError))
        {
            log.Warning($"Gpose Cast: Borderless monitor-fit attempt failed: {borderlessError}");
            return;
        }

        CurrentWindowClientArea = actualWindow;
    }

    private void ReassertOnInterval(Action action)
    {
        if (retryCountdown <= 0)
        {
            action();
            retryCountdown = RetryIntervalTicks;
        }
        else
        {
            retryCountdown--;
        }
    }

    private void RefreshCurrentState(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now - lastRefreshTicks < RefreshIntervalMilliseconds)
            return;

        lastRefreshTicks = now;
        if (resolutionBackend.TryGetCurrentResolution(out var currentRender, out _))
            CurrentResolution = currentRender;
        if (gameWindow.TryGetClientArea(out var currentWindow, out _))
            CurrentWindowClientArea = currentWindow;
        if (displayModeService.TryGetMode(out var mode, out _))
            CurrentDisplayMode = mode;
        if (monitorDisplayModeService.TryCaptureCurrent(out var desktopMode, out _))
            CurrentDesktopResolution = desktopMode.Resolution;
    }

    private void RefreshAvailableDisplayModes(bool force)
    {
        var now = Environment.TickCount64;
        if (!force && now - lastDisplayModeRefreshTicks < DisplayModeRefreshIntervalMilliseconds)
            return;

        lastDisplayModeRefreshTicks = now;
        if (!monitorDisplayModeService.TryGetAvailableResolutions(out var resolutions, out _))
            return;

        availableDisplayResolutions.Clear();
        availableDisplayResolutions.AddRange(resolutions);
    }

    private void ResetActiveChange()
    {
        activeRenderTarget = null;
        activeWindowTarget = null;
        activeMonitorTarget = null;
        activeSessionPath = ResolutionSessionPath.None;
        phase = ChangePhase.None;
        phaseTicksRemaining = 0;
        retryCountdown = 0;
    }

    private void PersistRecoveryBaseline()
    {
        if (OriginalResolution is not { } render)
            return;

        var window = OriginalWindowClientArea ?? render;
        var monitor = originalMonitorMode;
        configuration.PendingResolutionRecovery = new ResolutionRecoveryState
        {
            RenderWidth = render.Width,
            RenderHeight = render.Height,
            WindowWidth = window.Width,
            WindowHeight = window.Height,
            DisplayMode = (int)OriginalDisplayMode,
            MonitorDeviceName = monitor?.DeviceName ?? string.Empty,
            DesktopWidth = monitor?.Resolution.Width ?? 0,
            DesktopHeight = monitor?.Resolution.Height ?? 0,
            RefreshRate = monitor?.RefreshRate ?? 0,
            BitsPerPixel = monitor?.BitsPerPixel ?? 0,
            CapturePath = (int)SessionPath,
        };
        configuration.Save();
        log.Debug("Gpose Cast: persisted Resolution Manager recovery baseline before changing display state.");
    }

    private void LoadPersistedRecoveryBaseline()
    {
        var recovery = configuration.PendingResolutionRecovery;
        if (recovery is null || recovery.RenderWidth <= 0 || recovery.RenderHeight <= 0)
            return;

        OriginalResolution = new ResolutionSize(recovery.RenderWidth, recovery.RenderHeight);
        if (recovery.WindowWidth > 0 && recovery.WindowHeight > 0)
            OriginalWindowClientArea = new ResolutionSize(recovery.WindowWidth, recovery.WindowHeight);

        OriginalDisplayMode = Enum.IsDefined(typeof(FfxivDisplayMode), recovery.DisplayMode)
            ? (FfxivDisplayMode)recovery.DisplayMode
            : FfxivDisplayMode.Unknown;

        if (!string.IsNullOrWhiteSpace(recovery.MonitorDeviceName) && recovery.DesktopWidth > 0 && recovery.DesktopHeight > 0)
        {
            originalMonitorMode = new MonitorDisplayMode(
                recovery.MonitorDeviceName,
                new ResolutionSize(recovery.DesktopWidth, recovery.DesktopHeight),
                recovery.RefreshRate,
                recovery.BitsPerPixel);
        }

        SessionPath = Enum.IsDefined(typeof(ResolutionSessionPath), recovery.CapturePath)
            ? (ResolutionSessionPath)recovery.CapturePath
            : ResolutionSessionPath.None;

        startupRecoveryPending = true;
        StatusMessage = $"Recovery pending from an interrupted resolution session. Restoring {OriginalResolution} before new Resolution Manager work.";
        StatusIsError = false;
        log.Warning($"Gpose Cast: found an uncleared Resolution Manager recovery record. Original render {OriginalResolution}, desktop {OriginalDesktopResolution?.ToString() ?? "unknown"}, mode {OriginalDisplayMode}. Automatic recovery will run as soon as the game window/device are ready.");
    }

    private void ClearRestoreBaseline()
    {
        OriginalResolution = null;
        OriginalWindowClientArea = null;
        OriginalDisplayMode = FfxivDisplayMode.Unknown;
        originalWindowSnapshot = null;
        originalMonitorMode = null;
        SessionPath = ResolutionSessionPath.None;
        startupRecoveryPending = false;

        if (configuration.PendingResolutionRecovery is not null)
        {
            configuration.PendingResolutionRecovery = null;
            configuration.Save();
        }
    }

    private void OnResizeBuffers()
    {
        resizeBuffersObserved = true;
    }

    private static bool DisplayModeMatches(MonitorDisplayMode actual, MonitorDisplayMode expected)
    {
        if (!string.Equals(actual.DeviceName, expected.DeviceName, StringComparison.OrdinalIgnoreCase) ||
            actual.Resolution != expected.Resolution)
        {
            return false;
        }

        if (actual.RefreshRate <= 1 || expected.RefreshRate <= 1)
            return true;

        return Math.Abs((long)actual.RefreshRate - expected.RefreshRate) <= 1;
    }

    private static bool Validate(ResolutionSize resolution, out string? error)
    {
        if (resolution.Width < MinimumDimension || resolution.Height < MinimumDimension)
        {
            error = $"Width and height must both be at least {MinimumDimension}.";
            return false;
        }

        if (resolution.Width > MaximumDimension || resolution.Height > MaximumDimension)
        {
            error = $"Width and height cannot exceed {MaximumDimension}. 8K is intentionally blocked after instability testing; 6K is the current experimental ceiling.";
            return false;
        }

        if ((long)resolution.Width * resolution.Height > MaximumPixelCount)
        {
            error = $"The requested image contains more pixels than the 6K safety ceiling (5760 × 3240). Use a smaller resolution.";
            return false;
        }

        error = null;
        return true;
    }

    private static string SessionPathLabel(ResolutionSessionPath path) => path switch
    {
        ResolutionSessionPath.DisplayMode => "Display mode",
        ResolutionSessionPath.HiResOutput => "Hi-Res Output",
        _ => "resolution",
    };

    private void SetError(string message)
    {
        StatusMessage = message;
        StatusIsError = true;
        log.Warning($"Gpose Cast Resolution Manager: {message}");
    }
}
