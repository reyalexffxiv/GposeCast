using System;
using System.IO;
using Dalamud.Game.ClientState.Objects.Enums;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Coordinates Pose Browser actor selection, private CharaView browsing, and explicit Apply.
/// </summary>
/// <remarks>
/// Browsing never modifies the selected world actor. Selecting a .pose only sends it to
/// <see cref="CharaViewPreviewService"/>. Brio is invoked only when the user presses Apply.
/// </remarks>
public sealed class PosePreviewSessionService
{
    private readonly BrioPoseProvider brio;
    private readonly ActorScannerService actorScanner;
    private readonly GposeStateService gposeState;
    private readonly CharaViewPreviewService viewport;
    private readonly PoseLibraryStateService libraryState;

    private ActorKey? selectedActorKey;
    private string selectedActorName = string.Empty;
    private string selectedActorDisplayName = string.Empty;
    private ObjectKind selectedActorKind;

    private ActorEntry? pendingSelectedActor;
    private bool actorSelectionChangeRequested;
    private string? pendingPreviewPath;
    private bool applyRequested;

    public bool HasSelectedActor => selectedActorKey.HasValue;
    public string SelectedActorDisplayName => HasSelectedActor
        ? (string.IsNullOrWhiteSpace(selectedActorDisplayName) ? "<unnamed>" : selectedActorDisplayName)
        : "No actor selected";

    public string? CurrentPosePath { get; private set; }
    public bool HasPendingPreview => pendingPreviewPath is not null;
    public bool HasAppliedCurrentPose { get; private set; }
    public bool CanApply => HasSelectedActor &&
                            !string.IsNullOrWhiteSpace(CurrentPosePath) &&
                            !HasPendingPreview &&
                            !actorSelectionChangeRequested &&
                            brio.IsAvailable;

    public string StatusMessage { get; private set; } = "Choose an actor from Cast > Picked, then select a pose.";
    public bool StatusIsError { get; private set; }

    public PosePreviewSessionService(
        BrioPoseProvider brio,
        ActorScannerService actorScanner,
        GposeStateService gposeState,
        CharaViewPreviewService viewport,
        PoseLibraryStateService libraryState)
    {
        this.brio = brio;
        this.actorScanner = actorScanner;
        this.gposeState = gposeState;
        this.viewport = viewport;
        this.libraryState = libraryState;
    }

    public bool IsActorSelected(ActorEntry actor) =>
        selectedActorKey is { } selected && selected.Equals(actor.Key);

    /// <summary>Queues an actor-picker change. No pose restoration is necessary because browsing is private.</summary>
    public void RequestActorSelection(ActorEntry? actor)
    {
        if (!SelectionChangeNeeded(actor))
            return;

        pendingSelectedActor = actor;
        actorSelectionChangeRequested = true;
        applyRequested = false;
        HasAppliedCurrentPose = false;
        SetStatus(actor is null ? "Clearing pose actor selection..." : $"Selecting {actor.DisplayName}...", false);
    }

    /// <summary>Queues a .pose selection for the private CharaView only.</summary>
    public void RequestPreview(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        pendingPreviewPath = path;
        applyRequested = false;
        HasAppliedCurrentPose = false;
        SetStatus($"Preview queued: {Path.GetFileNameWithoutExtension(path)}", false);
    }

    /// <summary>Updates transient preview/apply paths after the library renames a pose in place.</summary>
    public void NotifyPoseRenamed(string oldFullPath, string newFullPath)
    {
        if (string.IsNullOrWhiteSpace(oldFullPath) || string.IsNullOrWhiteSpace(newFullPath))
            return;

        if (pendingPreviewPath is not null &&
            string.Equals(pendingPreviewPath, oldFullPath, StringComparison.OrdinalIgnoreCase))
            pendingPreviewPath = newFullPath;

        if (CurrentPosePath is null ||
            !string.Equals(CurrentPosePath, oldFullPath, StringComparison.OrdinalIgnoreCase))
            return;

        CurrentPosePath = newFullPath;
        if (HasSelectedActor)
            viewport.RequestPose(newFullPath);
    }

    /// <summary>Queues applying the currently selected pose to the real GPose actor exactly once.</summary>
    public void RequestApply()
    {
        if (!CanApply)
            return;

        applyRequested = true;
        SetStatus("Applying selected pose to the GPose actor...", false);
    }

    /// <summary>Executes queued actor selection and Apply work on Framework.Update.</summary>
    public void Update()
    {
        if (!gposeState.IsInGpose)
        {
            ClearAll();
            return;
        }

        if (actorSelectionChangeRequested)
        {
            actorSelectionChangeRequested = false;
            ChangeSelectedActorNow(pendingSelectedActor);
            pendingSelectedActor = null;
        }

        if (pendingPreviewPath is { } path)
        {
            pendingPreviewPath = null;
            PreviewNow(path);
        }

        if (applyRequested)
        {
            applyRequested = false;
            ApplyNow();
        }
    }

    /// <summary>Clears transient picker/preview state when the disposable GPose scene ends.</summary>
    public void OnGposeLeft()
    {
        ClearAll();
        SetStatus("Pose Browser actor selection cleared with GPose.", false);
    }

    private void ChangeSelectedActorNow(ActorEntry? requestedActor)
    {
        if (requestedActor is null)
        {
            ClearSelectedActor();
            viewport.RequestActor(null);
            SetStatus("No pose actor selected. Pick an actor in Cast first.", false);
            return;
        }

        var resolved = actorScanner.ResolvePoseActor(requestedActor);
        if (resolved is null)
        {
            SetStatus($"{requestedActor.DisplayName} is no longer available in GPose.", true);
            return;
        }

        selectedActorKey = resolved.Key;
        selectedActorName = resolved.Name;
        selectedActorDisplayName = resolved.DisplayName;
        selectedActorKind = resolved.ObjectKind;
        viewport.RequestActor(resolved);

        // Keep the selected pose when switching actors. The private viewport can immediately show
        // the same pose on another member of the Cast without changing either world actor.
        if (!string.IsNullOrWhiteSpace(CurrentPosePath))
            viewport.RequestPose(CurrentPosePath);

        SetStatus($"Selected {SelectedActorDisplayName}. Choose a pose to preview.", false);
    }

    private void PreviewNow(string path)
    {
        if (!File.Exists(path))
        {
            SetStatus("The selected pose file no longer exists.", true);
            return;
        }

        if (!HasSelectedActor)
        {
            SetStatus("Choose an actor from Cast > Picked before selecting a pose.", true);
            return;
        }

        CurrentPosePath = path;
        viewport.RequestPose(path);
        SetStatus($"Previewing {Path.GetFileNameWithoutExtension(path)} in the private 3D view.", false);
    }

    private void ApplyNow()
    {
        if (selectedActorKey is not { } key || string.IsNullOrWhiteSpace(CurrentPosePath))
            return;

        if (!brio.IsAvailable)
        {
            SetStatus("Brio is not loaded. 3D browsing works, but Apply is unavailable in this build.", true);
            return;
        }

        var actor = actorScanner.FindGameObject(key, selectedActorName, selectedActorKind);
        if (actor is null)
        {
            SetStatus($"{SelectedActorDisplayName} is no longer available in GPose.", true);
            return;
        }

        if (!brio.TryLoadPoseFromFile(actor, CurrentPosePath, out var error))
        {
            HasAppliedCurrentPose = false;
            SetStatus(error, true);
            return;
        }

        HasAppliedCurrentPose = true;
        libraryState.RecordSuccessfulApply(CurrentPosePath);
        SetStatus($"Applied {Path.GetFileNameWithoutExtension(CurrentPosePath)} to {SelectedActorDisplayName}.", false);
    }

    private bool SelectionChangeNeeded(ActorEntry? actor)
    {
        if (actorSelectionChangeRequested)
        {
            if (actor is null && pendingSelectedActor is null)
                return false;
            if (actor is not null && pendingSelectedActor is not null && actor.Key.Equals(pendingSelectedActor.Key))
                return false;
        }

        if (actor is null)
            return HasSelectedActor;

        return selectedActorKey is not { } selected || !selected.Equals(actor.Key);
    }

    private void ClearSelectedActor()
    {
        selectedActorKey = null;
        selectedActorName = string.Empty;
        selectedActorDisplayName = string.Empty;
        selectedActorKind = default;
    }

    private void ClearAll()
    {
        pendingSelectedActor = null;
        actorSelectionChangeRequested = false;
        pendingPreviewPath = null;
        applyRequested = false;
        CurrentPosePath = null;
        HasAppliedCurrentPose = false;
        ClearSelectedActor();
        viewport.RequestActor(null);
        viewport.RequestPose(null);
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        StatusIsError = isError;
    }
}
