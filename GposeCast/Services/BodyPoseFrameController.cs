using System;
using System.IO;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Owns private body-pose state and the exact-body render-window guards. It never allocates,
/// releases, or destroys CharaView/Character native objects; CharaViewPreviewService drives
/// every frame boundary explicitly.
/// </summary>
public sealed unsafe class BodyPoseFrameController : IDisposable
{
    private readonly PoseFileReader poseReader = new();
    private readonly CharaViewCalcBoneModelSpaceGuard calcBoneModelSpaceGuard = new();
    private readonly CharaViewSetBoneModelSpaceGuard setBoneModelSpaceGuard = new();
    private readonly CharaViewSyncModelSpaceGuard syncModelSpaceGuard = new();

    private string? requestedPosePath;
    private string? loadedPosePath;
    private PoseDocument? loadedPose;
    private string poseLoadError = string.Empty;
    private CharaViewPoseApplicator.ReferencePose? referencePose;
    private bool poseApplyPending;
    private int poseAppliedViewGeneration = -1;
    private int poseAppliedCharacterGeneration = -1;
    private nint poseAppliedSkeletonAddress;
    private bool poseHoldActive;
    private bool statusIsError;
    private nint referenceWaitSkeletonAddress;
    private int referenceWaitViewGeneration = -1;
    private int referenceWaitCharacterGeneration = -1;
    private int referenceWaitFrames;

    public event Action<string, bool>? StatusChanged;

    public bool HasReferencePose => referencePose is not null;
    public string? RequestedPosePath => requestedPosePath;
    public bool CalcBoneModelSpaceGuardAvailable => calcBoneModelSpaceGuard.IsAvailable;
    public bool SetBoneModelSpaceGuardAvailable => setBoneModelSpaceGuard.IsAvailable;
    public bool SyncModelSpaceGuardAvailable => syncModelSpaceGuard.IsAvailable;
    public bool StatusIsError => statusIsError;

    public void SyncStatus(bool isError)
        => statusIsError = isError;

    public void RequestPose(string? path, string actorDisplayName)
    {
        path = string.IsNullOrWhiteSpace(path) ? null : path;
        if (string.Equals(requestedPosePath, path, StringComparison.OrdinalIgnoreCase))
            return;

        calcBoneModelSpaceGuard.Clear("pose-selection-changed");
        setBoneModelSpaceGuard.Clear("pose-selection-changed");
        syncModelSpaceGuard.Clear("pose-selection-changed");
        requestedPosePath = path;
        loadedPosePath = null;
        loadedPose = null;
        poseLoadError = string.Empty;
        poseApplyPending = path is not null;
        poseHoldActive = false;
        ResetReferenceWaitState();

        if (path is null)
            SetStatus($"{actorDisplayName} ready; choose a pose.", false);
        else
            SetStatus($"Queued preview: {Path.GetFileNameWithoutExtension(path)}.", false);
    }

    public void ClearForActorSelection(string reason)
    {
        calcBoneModelSpaceGuard.Clear(reason);
        setBoneModelSpaceGuard.Clear(reason);
        syncModelSpaceGuard.Clear(reason);
        ResetReferenceWaitState();
    }

    public void OnViewCreated()
    {
        poseApplyPending = requestedPosePath is not null;
        referencePose = null;
        ResetReferenceWaitState();
        ResetPoseApplicationState();
    }

    public void BeforeOwnerUpdate()
    {
        calcBoneModelSpaceGuard.SuspendForOwnerUpdate();
        setBoneModelSpaceGuard.SuspendForOwnerUpdate();
        syncModelSpaceGuard.SuspendForOwnerUpdate();
    }

    public void ClearForTeardown(string reason)
    {
        calcBoneModelSpaceGuard.Clear($"teardown:{reason}");
        setBoneModelSpaceGuard.Clear($"teardown:{reason}");
        syncModelSpaceGuard.Clear($"teardown:{reason}");
        ResetReferenceWaitState();
    }

    public void ClearForOwnershipLoss()
    {
        calcBoneModelSpaceGuard.Clear("ownership-lost");
        setBoneModelSpaceGuard.Clear("ownership-lost");
        syncModelSpaceGuard.Clear("ownership-lost");
        ResetReferenceWaitState();
    }

    public void ResetForReleasedView()
    {
        referencePose = null;
        poseHoldActive = false;
        poseApplyPending = requestedPosePath is not null;
        ResetReferenceWaitState();
        ResetPoseApplicationState();
    }

    public void Dispose()
    {
        calcBoneModelSpaceGuard.Dispose();
        setBoneModelSpaceGuard.Dispose();
        syncModelSpaceGuard.Dispose();
    }

    private void SetStatus(string message, bool isError)
    {
        statusIsError = isError;
        StatusChanged?.Invoke(message, isError);
    }

    public void ProcessAfterOwnerUpdate(CharaView* view, Character* ownedCharacter, int viewGeneration, int ownedCharacterGeneration)
    {
        if (ownedCharacter == null)
            return;

        var characterBase = ownedCharacter->GameObject.GetCharacterBase();
        var skeleton = characterBase != null ? characterBase->Skeleton : null;

        // Wait for the owner and draw/skeleton to be fully usable. This is not a timing fence and
        // does not delay teardown; it only avoids writing an initializing skeleton.
        if (view->State != 6 || ownedCharacter->GameObject.DrawObject == null || skeleton == null)
        {
            calcBoneModelSpaceGuard.Clear("owned-body-skeleton-unavailable");
            setBoneModelSpaceGuard.Clear("owned-body-skeleton-unavailable");
            syncModelSpaceGuard.Clear("owned-body-skeleton-unavailable");
            if (poseApplyPending && requestedPosePath is not null && !StatusIsError)
                SetStatus($"Waiting for the private body skeleton before applying {Path.GetFileNameWithoutExtension(requestedPosePath)}...", false);
            return;
        }

        // A fresh/new pose gets one normal setup/application first. A successful first write arms
        // the frame-local hold. After every body ModelPose write, body LocalPose is rebuilt before Render. The CalcBoneModelSpace redirect, SetBoneModelSpace suppression, and SyncModelSpace suppression are armed only after this proven write/sync step.
        if (poseApplyPending && requestedPosePath is not null)
        {
            if (!EnsurePoseLoaded())
            {
                poseApplyPending = false;
                poseHoldActive = false;
                calcBoneModelSpaceGuard.Clear("pose-parse-failed");
                setBoneModelSpaceGuard.Clear("pose-parse-failed");
                syncModelSpaceGuard.Clear("pose-parse-failed");
                Plugin.Log.Warning(
                    $"[GposeCast] [BodyPose] APPLY_RESULT viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                    $"pose=\"{Path.GetFileName(requestedPosePath)}\" success=False stage=parse error=\"{poseLoadError}\". " +
                    "No skeleton write, face partial, pose guard, or frame-local hold ran.");
                SetStatus(poseLoadError, true);
                return;
            }

            if (referencePose is null || !referencePose.Matches(skeleton))
            {
                if (!CharaViewPoseApplicator.TryCaptureReference(
                        skeleton,
                        out referencePose,
                        out var referenceRetryable,
                        out var referenceError) || referencePose is null)
                {
                    poseHoldActive = false;
                    calcBoneModelSpaceGuard.Clear(referenceRetryable ? "reference-not-ready" : "reference-capture-failed");
                    setBoneModelSpaceGuard.Clear(referenceRetryable ? "reference-not-ready" : "reference-capture-failed");
                    syncModelSpaceGuard.Clear(referenceRetryable ? "reference-not-ready" : "reference-capture-failed");

                    if (referenceRetryable)
                    {
                        TrackReferenceWait(skeleton, viewGeneration, ownedCharacterGeneration, referenceError);
                        if (!StatusIsError)
                            SetStatus(
                                $"Waiting for the private body skeleton before applying {Path.GetFileNameWithoutExtension(requestedPosePath)}...",
                                false);
                        return;
                    }

                    poseApplyPending = false;
                    ResetReferenceWaitState();
                    Plugin.Log.Warning(
                        $"[GposeCast] [BodyPose] APPLY_RESULT viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                        $"pose=\"{Path.GetFileName(requestedPosePath)}\" success=False stage=reference-capture " +
                        $"skeleton=0x{(nint)skeleton:X} error=\"{referenceError}\". No pose write ran.");
                    SetStatus(referenceError, true);
                    return;
                }

                if (referenceWaitFrames > 0)
                {
                    Plugin.Log.Debug(
                        $"[GposeCast] [BodyPose] REFERENCE_READY viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                        $"skeleton=0x{(nint)skeleton:X} waitedFrames={referenceWaitFrames}. Reference capture recovered without a fixed delay.");
                }
                ResetReferenceWaitState();

                Plugin.Log.Debug(
                    $"[GposeCast] [BodyPose] REFERENCE_CAPTURED viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                    $"character=0x{(nint)ownedCharacter:X} globalObjectIndex={unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex)} " +
                    $"skeleton=0x{(nint)skeleton:X} partialCount={skeleton->PartialSkeletonCount}. Read-only capture; body partial 0 is the only writable partial.");
            }

            poseApplyPending = false;
            poseHoldActive = false;
            ResetPoseApplicationState();

            var bodyWriteSucceeded = CharaViewPoseApplicator.TryApplyBodyOnly(
                skeleton,
                loadedPose!,
                referencePose,
                out var appliedBones,
                out var applyError);

            var initialSyncError = string.Empty;
            var localSyncSucceeded = bodyWriteSucceeded && CharaViewPoseApplicator.TrySyncBodyLocalSpace(
                skeleton,
                loadedPose!,
                out initialSyncError);

            var applied = bodyWriteSucceeded && localSyncSucceeded;

            var calcGuardError = string.Empty;
            var calcGuardArmed = applied && calcBoneModelSpaceGuard.ArmBodyPose(
                skeleton,
                viewGeneration,
                ownedCharacterGeneration,
                out calcGuardError);

            var setGuardError = string.Empty;
            var setGuardArmed = applied && calcGuardArmed && setBoneModelSpaceGuard.ArmBodyPartial(
                skeleton,
                viewGeneration,
                ownedCharacterGeneration,
                out setGuardError);

            var syncGuardError = string.Empty;
            var syncGuardArmed = applied && calcGuardArmed && setGuardArmed && syncModelSpaceGuard.ArmBodyPose(
                skeleton,
                viewGeneration,
                ownedCharacterGeneration,
                out syncGuardError);

            if (applied && calcGuardArmed && setGuardArmed && syncGuardArmed)
            {
                poseAppliedViewGeneration = viewGeneration;
                poseAppliedCharacterGeneration = ownedCharacterGeneration;
                poseAppliedSkeletonAddress = (nint)skeleton;
                poseHoldActive = true;
            }
            else if (applied)
            {
                poseHoldActive = false;
                calcBoneModelSpaceGuard.Clear("initial-arm-failed");
                setBoneModelSpaceGuard.Clear("initial-arm-failed");
                syncModelSpaceGuard.Clear("initial-arm-failed");
            }

            var effectiveError = !applied
                ? (bodyWriteSucceeded ? initialSyncError : applyError)
                : !calcGuardArmed ? calcGuardError
                : !setGuardArmed ? setGuardError
                : !syncGuardArmed ? syncGuardError
                : string.Empty;
            Plugin.Log.Information(
                $"[GposeCast] [BodyPose] APPLY_RESULT viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                $"pose=\"{Path.GetFileName(requestedPosePath)}\" success={applied && calcGuardArmed && setGuardArmed && syncGuardArmed} " +
                $"appliedBodyBones={appliedBones} error=\"{effectiveError}\".");

            if (applied && calcGuardArmed && setGuardArmed && syncGuardArmed)
                SetStatus($"Holding {Path.GetFileNameWithoutExtension(requestedPosePath)} in the private preview.", false);
            else
                SetStatus(effectiveError, true);
            return;
        }

        if (!poseHoldActive || requestedPosePath is null || loadedPose is null || referencePose is null)
            return;

        if (poseAppliedViewGeneration != viewGeneration ||
            poseAppliedCharacterGeneration != ownedCharacterGeneration ||
            poseAppliedSkeletonAddress == nint.Zero ||
            (nint)skeleton != poseAppliedSkeletonAddress ||
            !referencePose.Matches(skeleton))
        {
            Plugin.Log.Warning(
                $"[GposeCast] [BodyPose] HOLD_RESET viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                $"skeleton=0x{(nint)skeleton:X} expectedSkeleton=0x{poseAppliedSkeletonAddress:X}. " +
                "The owned skeleton generation changed; frame-local writes stopped and the selected pose will be re-armed from a fresh reference.");
            poseHoldActive = false;
            calcBoneModelSpaceGuard.Clear("owned-skeleton-generation-changed");
            setBoneModelSpaceGuard.Clear("owned-skeleton-generation-changed");
            syncModelSpaceGuard.Clear("owned-skeleton-generation-changed");
            referencePose = null;
            poseApplyPending = true;
            ResetReferenceWaitState();
            ResetPoseApplicationState();
            return;
        }

        // Native owner Update replaces the one-shot transforms by the next framework frame,
        // so reapply immediately before Render.
        var bodyReapplied = CharaViewPoseApplicator.TryApplyBodyOnly(
            skeleton,
            loadedPose,
            referencePose,
            out _,
            out var reapplyError);

        var syncError = string.Empty;
        var localResynced = bodyReapplied && CharaViewPoseApplicator.TrySyncBodyLocalSpace(
            skeleton,
            loadedPose,
            out syncError);

        if (!bodyReapplied || !localResynced)
        {
            poseHoldActive = false;
            calcBoneModelSpaceGuard.Clear("frame-reapply-failed");
            setBoneModelSpaceGuard.Clear("frame-reapply-failed");
            syncModelSpaceGuard.Clear("frame-reapply-failed");
            var effectiveError = bodyReapplied ? syncError : reapplyError;
            Plugin.Log.Warning(
                $"[GposeCast] [BodyPose] HOLD_REAPPLY_FAILED viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                $"skeleton=0x{(nint)skeleton:X} pose=\"{Path.GetFileName(requestedPosePath)}\" bodyWriteSuccess={bodyReapplied} localSyncSuccess={localResynced} " +
                $"error=\"{effectiveError}\". Frame-local hold was disabled; no hook or fallback was attempted.");
            SetStatus(effectiveError, true);
            return;
        }

        if (!calcBoneModelSpaceGuard.ArmBodyPose(
                skeleton,
                viewGeneration,
                ownedCharacterGeneration,
                out var rearmError))
        {
            poseHoldActive = false;
            calcBoneModelSpaceGuard.Clear("frame-rearm-failed");
            setBoneModelSpaceGuard.Clear("frame-rearm-failed");
            syncModelSpaceGuard.Clear("frame-rearm-failed");
            Plugin.Log.Warning(
                $"[GposeCast] [BodyPose] REARM_FAILED viewGeneration={viewGeneration} " +
                $"characterGeneration={ownedCharacterGeneration} skeleton=0x{(nint)skeleton:X} error=\"{rearmError}\".");
            SetStatus(rearmError, true);
            return;
        }

        if (!setBoneModelSpaceGuard.ArmBodyPartial(
                skeleton,
                viewGeneration,
                ownedCharacterGeneration,
                out var setRearmError))
        {
            poseHoldActive = false;
            calcBoneModelSpaceGuard.Clear("frame-set-rearm-failed");
            setBoneModelSpaceGuard.Clear("frame-set-rearm-failed");
            syncModelSpaceGuard.Clear("frame-set-rearm-failed");
            Plugin.Log.Warning(
                $"[GposeCast] [BodyPose] REARM_FAILED viewGeneration={viewGeneration} " +
                $"characterGeneration={ownedCharacterGeneration} skeleton=0x{(nint)skeleton:X} error=\"{setRearmError}\".");
            SetStatus(setRearmError, true);
            return;
        }

        if (!syncModelSpaceGuard.ArmBodyPose(
                skeleton,
                viewGeneration,
                ownedCharacterGeneration,
                out var syncRearmError))
        {
            poseHoldActive = false;
            calcBoneModelSpaceGuard.Clear("frame-sync-rearm-failed");
            setBoneModelSpaceGuard.Clear("frame-sync-rearm-failed");
            syncModelSpaceGuard.Clear("frame-sync-rearm-failed");
            Plugin.Log.Warning(
                $"[GposeCast] [BodyPose] REARM_FAILED viewGeneration={viewGeneration} " +
                $"characterGeneration={ownedCharacterGeneration} skeleton=0x{(nint)skeleton:X} error=\"{syncRearmError}\".");
            SetStatus(syncRearmError, true);
            return;
        }

    }

    private bool EnsurePoseLoaded()
    {
        if (requestedPosePath is null)
        {
            poseLoadError = "No pose is selected.";
            return false;
        }

        if (loadedPose is not null && string.Equals(loadedPosePath, requestedPosePath, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!poseReader.TryRead(requestedPosePath, out var document, out var error))
        {
            loadedPosePath = null;
            loadedPose = null;
            poseLoadError = error;
            return false;
        }

        loadedPosePath = requestedPosePath;
        loadedPose = document;
        poseLoadError = string.Empty;
        Plugin.Log.Debug(
            $"[GposeCast] [BodyPose] Loaded {Path.GetFileName(requestedPosePath)} with {document.Bones.Count} readable bones.");
        return true;
    }

    private void TrackReferenceWait(Skeleton* skeleton, int viewGeneration, int characterGeneration, string reason)
    {
        var skeletonAddress = (nint)skeleton;
        var sameWait = referenceWaitSkeletonAddress == skeletonAddress &&
                       referenceWaitViewGeneration == viewGeneration &&
                       referenceWaitCharacterGeneration == characterGeneration;

        if (!sameWait)
        {
            referenceWaitSkeletonAddress = skeletonAddress;
            referenceWaitViewGeneration = viewGeneration;
            referenceWaitCharacterGeneration = characterGeneration;
            referenceWaitFrames = 0;
            Plugin.Log.Debug(
                $"[GposeCast] [BodyPose] REFERENCE_WAIT viewGeneration={viewGeneration} characterGeneration={characterGeneration} " +
                $"skeleton=0x{skeletonAddress:X} partialCount={skeleton->PartialSkeletonCount} reason=\"{reason}\". " +
                "The selected pose remains pending and reference capture will retry on the next framework frame.");
        }

        referenceWaitFrames++;
    }

    private void ResetReferenceWaitState()
    {
        referenceWaitSkeletonAddress = nint.Zero;
        referenceWaitViewGeneration = -1;
        referenceWaitCharacterGeneration = -1;
        referenceWaitFrames = 0;
    }

    private void ResetPoseApplicationState()
    {
        poseAppliedViewGeneration = -1;
        poseAppliedCharacterGeneration = -1;
        poseAppliedSkeletonAddress = nint.Zero;
    }
}
