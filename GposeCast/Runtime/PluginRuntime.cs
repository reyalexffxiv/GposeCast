using System;
using Dalamud.Plugin.Services;
using GposeCast.Services;
using GposeCast.Sources;
using GposeCast.Windows;

namespace GposeCast.Runtime;

/// <summary>
/// Owns the ordered framework-update workflow and GPose transition consequences.
/// </summary>
internal sealed class PluginRuntime
{
    private const long IsolationEnforceIntervalMilliseconds = 250;

    private readonly Configuration configuration;
    private readonly GposeStateService gposeState;
    private readonly ResolutionManagerService resolutionManager;
    private readonly ResolutionHotkeyService resolutionHotkey;
    private readonly PosePreviewSessionService posePreview;
    private readonly CharaViewPreviewService poseViewport;
    private readonly GposeImportService gposeImport;
    private readonly ImportProvenanceRegistry importProvenance;
    private readonly VisibilityService visibility;
    private readonly CastGroupService castGroup;
    private readonly ActorScannerService actorScanner;
    private readonly MainWindow mainWindow;
    private readonly IPluginLog log;

    private long lastIsolationEnforcementTicks;

    public PluginRuntime(
        Configuration configuration,
        GposeStateService gposeState,
        ResolutionManagerService resolutionManager,
        ResolutionHotkeyService resolutionHotkey,
        PosePreviewSessionService posePreview,
        CharaViewPreviewService poseViewport,
        GposeImportService gposeImport,
        ImportProvenanceRegistry importProvenance,
        VisibilityService visibility,
        CastGroupService castGroup,
        ActorScannerService actorScanner,
        MainWindow mainWindow,
        IPluginLog log)
    {
        this.configuration = configuration;
        this.gposeState = gposeState;
        this.resolutionManager = resolutionManager;
        this.resolutionHotkey = resolutionHotkey;
        this.posePreview = posePreview;
        this.poseViewport = poseViewport;
        this.gposeImport = gposeImport;
        this.importProvenance = importProvenance;
        this.visibility = visibility;
        this.castGroup = castGroup;
        this.actorScanner = actorScanner;
        this.mainWindow = mainWindow;
        this.log = log;
    }

    /// <summary>
    /// Handles GPose transitions and preserves the established update ordering.
    /// </summary>
    public void OnFrameworkUpdate(IFramework framework)
    {
        // Detect GPose transitions before Resolution Manager runs. If GPose ended while a temporary
        // display mode was active, this queues the restore and lets it begin on this same framework
        // tick instead of waiting for another tick that may never arrive during logout/shutdown.
        var transition = gposeState.UpdateAndCheckTransition();

        if (transition.Entered)
        {
            resolutionManager.OnGposeEntered();
            if (configuration.AutoOpenInGpose)
                mainWindow.IsOpen = true;
        }

        if (transition.Left)
        {
            log.Information("[GposeCast] [Teardown] GPose-left observed; clearing pose session and releasing private viewport now.");

            // The GPose clone is ending and Brio no longer accepts pose writes once this transition
            // is visible, so discard any temporary preview state with the clone lifecycle.
            posePreview.OnGposeLeft();
            log.Information("[GposeCast] [Teardown] step=pose-preview-cleared.");
            poseViewport.Release();
            log.Information("[GposeCast] [Teardown] step=pose-viewport-released.");
            resolutionManager.OnGposeLeft();
        }

        // Poll the user-configured Resolution toggle before processing queued resolution work so a
        // hotkey press can begin on this same framework tick. The hotkey is GPose-only and ignores
        // FFXIV text input.
        resolutionHotkey.Update();

        // Resolution requests are queued by ImGui/hotkey input and executed here so all native writes
        // stay on Dalamud's normal framework-update thread. This also performs GPose-exit restoration
        // and persisted recovery from interrupted sessions.
        resolutionManager.Update();

        // Pose browsing is private to CharaView. Closing/leaving the Pose Browser therefore has
        // no world-pose restore path: the real actor was never changed by preview in the first place.
        posePreview.Update();
        poseViewport.Update(mainWindow.IsOpen && mainWindow.IsPoseTabActive);

        if (transition.Left)
        {
            lastIsolationEnforcementTicks = 0;
            gposeImport.CancelPendingImport("GPose ended.");
            var clearedProvenanceRecords = importProvenance.ClearSession();
            log.Information(
                $"[GposeCast] [ImportProvenance] SESSION_CLEARED reason=gpose-left recordsCleared={clearedProvenanceRecords}.");
            visibility.StopIsolation();
            castGroup.Clear();
            mainWindow.IsOpen = false;
            return;
        }

        visibility.ProcessPendingIsolationWork();
        EnforceActiveIsolation();
    }

    /// <summary>
    /// Keeps isolation active even when the compact UI is closed or covered.
    /// </summary>
    private void EnforceActiveIsolation()
    {
        if (!gposeState.IsInGpose || !visibility.IsIsolationActive || !configuration.AutoHideNewArrivals || castGroup.PickedActors.Count == 0)
        {
            lastIsolationEnforcementTicks = 0;
            return;
        }

        var now = Environment.TickCount64;
        if (now - lastIsolationEnforcementTicks < IsolationEnforceIntervalMilliseconds)
            return;

        lastIsolationEnforcementTicks = now;

        var isolationCandidates = actorScanner.ScanIsolationCandidates(
            configuration.HideNpcs,
            configuration.HideMinionsAndPets,
            configuration.AllowExperimentalNonPlayerHiding);

        visibility.EnforceIsolation(isolationCandidates, castGroup.PickedActors);
    }
}
