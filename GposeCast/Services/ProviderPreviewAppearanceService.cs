using System;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using GposeCast.Integrations.Penumbra.Compatibility;
using GposeCast.Models;
using GposeCast.Sources;

namespace GposeCast.Services;

/// <summary>
/// Owns provider-backed private-preview appearance orchestration and its one-shot transfer and repair state.
/// CharaView remains the frame/lifecycle coordinator and the sole owner of native preview objects.
/// </summary>
public sealed unsafe class ProviderPreviewAppearanceService
{
    private readonly ActorScannerService actorScanner;
    private readonly ActorSourceAssociationService actorSourceAssociation;
    private readonly GlamourerIntegrationService glamourerIntegration;
    private readonly SyncProviderAppearanceService syncProviderAppearance;
    private readonly PenumbraSpecialPreviewBindingService penumbraSpecialBinding;
    private readonly LocalPreviewAppearanceService localAppearance;

    private int appearanceTransferViewGeneration = -1;
    private string appearanceStatus = "pending";
    private int targetObjectIndex = -1;
    private GlamourerCapturedState postDrawRepairState;
    private int postDrawRepairViewGeneration = -1;
    private bool postDrawRepairArmed;
    private bool postDrawRepairAttempted;

    public string Status => localAppearance.StatusIsAuthoritative ? localAppearance.Status : appearanceStatus;

    public ProviderPreviewAppearanceService(
        ActorScannerService actorScanner,
        ActorSourceAssociationService actorSourceAssociation,
        GlamourerIntegrationService glamourerIntegration,
        SyncProviderAppearanceService syncProviderAppearance,
        PenumbraSpecialPreviewBindingService penumbraSpecialBinding,
        LocalPreviewAppearanceService localAppearance)
    {
        this.actorScanner = actorScanner;
        this.actorSourceAssociation = actorSourceAssociation;
        this.glamourerIntegration = glamourerIntegration;
        this.syncProviderAppearance = syncProviderAppearance;
        this.penumbraSpecialBinding = penumbraSpecialBinding;
        this.localAppearance = localAppearance;
    }

    internal int ResolveAppearanceSourceIndex(
        Character* renderSource,
        out nint appearanceSourceAddress,
        out string resolution,
        out string detail,
        out ImportProvenanceStatus provenanceStatus)
    {
        appearanceSourceAddress = (nint)renderSource;
        resolution = "render-source";
        detail = string.Empty;
        provenanceStatus = ImportProvenanceStatus.NotApplicable;

        if (renderSource == null)
            return -1;

        var renderIndex = unchecked((int)(uint)renderSource->GameObject.ObjectIndex);
        var renderEntry = actorScanner.FindByAddress((nint)renderSource);
        if (renderEntry is null || !renderEntry.IsGposeActor)
            return renderIndex;

        var association = actorSourceAssociation.ResolveAppearanceSource(renderEntry);
        provenanceStatus = association.ProvenanceStatus;
        resolution = association.Resolution;
        detail = association.Detail;
        appearanceSourceAddress = association.AppearanceSource.Address;
        return unchecked((int)association.AppearanceSource.Key.ObjectIndex);
    }

    public void EnsureAppearance(
        int viewGeneration,
        nint ownedViewAddress,
        string requestedActorDisplayName,
        Character* source,
        Character* ownedCharacter)
    {
        if (source == null || ownedCharacter == null || appearanceTransferViewGeneration == viewGeneration)
            return;

        // One-shot per CharaView generation. Mark before IPC so exceptions cannot become a
        // per-frame ApplyState loop. No provider lock is taken; ApplyCapturedState uses key 0.
        appearanceTransferViewGeneration = viewGeneration;
        postDrawRepairState = default;
        postDrawRepairViewGeneration = -1;
        postDrawRepairArmed = false;
        postDrawRepairAttempted = false;

        var renderSourceGlobalObjectIndex = unchecked((int)(uint)source->GameObject.ObjectIndex);
        var sourceGlobalObjectIndex = ResolveAppearanceSourceIndex(
            source,
            out var appearanceSourceAddress,
            out var sourceResolution,
            out var sourceResolutionDetail,
            out var importProvenanceStatus);
        var targetGlobalObjectIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        targetObjectIndex = targetGlobalObjectIndex;

        Plugin.Log.Debug(
            $"[GposeCast] [AppearanceSource] RESOLVED viewGeneration={viewGeneration} requestedActor=\"{requestedActorDisplayName}\" " +
            $"renderSourceGlobalObjectIndex={renderSourceGlobalObjectIndex} renderSourceAddress=0x{(nint)source:X} " +
            $"appearanceSourceGlobalObjectIndex={sourceGlobalObjectIndex} appearanceSourceAddress=0x{appearanceSourceAddress:X} " +
            $"resolution={sourceResolution} detail=\"{sourceResolutionDetail}\". " +
            "The appearance source is read-only. Provider keys are never bypassed.");

        // The native GPose-fork bridge is eligible only when the selected
        // source is a GPose player and exactly one same-name live overworld player is visible.
        // The provider-side gate still requires PlayerSync to be handling that exact live address.
        ActorEntry? gposeForkSource = null;
        NativeForkAssociationEvidence? gposeForkEvidence = null;
        if (importProvenanceStatus == ImportProvenanceStatus.NotRecorded)
        {
            gposeForkSource = actorScanner.FindByAddress((nint)source);
            if (gposeForkSource is { IsGposeActor: true, IsPlayerCharacter: true })
                gposeForkEvidence = actorSourceAssociation.ResolveNativeForkEvidence(gposeForkSource);
        }

        // Resolve the trusted live-world PlayerSync state once for a native GPose fork so
        // Customize+ and Glamourer consume the same association evidence.
        SyncProviderGlamourerCapture? gposeForkSyncCapture = null;
        if (gposeForkSource is { IsGposeActor: true, IsPlayerCharacter: true })
        {
            gposeForkSyncCapture = syncProviderAppearance.CapturePlayerSyncGlamourerStateForGposeFork(
                gposeForkEvidence!.Value,
                viewGeneration);
        }

        // A newly created owned CharaView target can briefly exist before its native customization
        // is valid enough for Glamourer to serialize. This first read is advisory only and an
        // unreadable fresh target already follows the normal apply-without-revert path.
        var before = glamourerIntegration.ReadState(
            targetGlobalObjectIndex,
            expectedFreshPrivateTarget: true);
        var captured = sourceGlobalObjectIndex >= 0
            ? glamourerIntegration.CaptureState(sourceGlobalObjectIndex)
            : new GlamourerCapturedState(false, "SourceNotResolved", null, 0, null, "No valid appearance source index was resolved.");
        var localOnlyFallbackEligible = false;
        var localOnlyFallbackReason = string.Empty;

        if (!captured.Success && appearanceSourceAddress != nint.Zero)
        {
            var usedForkBridge = gposeForkSource is { IsGposeActor: true, IsPlayerCharacter: true };
            var syncCapture = usedForkBridge
                ? (gposeForkSyncCapture ?? syncProviderAppearance.CapturePlayerSyncGlamourerStateForGposeFork(
                    gposeForkEvidence!.Value,
                    viewGeneration))
                : syncProviderAppearance.CapturePlayerSyncGlamourerState(
                    appearanceSourceAddress,
                    requestedActorDisplayName,
                    sourceGlobalObjectIndex,
                    viewGeneration);

            // Preserve the local fallback if the strict fork bridge cannot prove a safe
            // received-state source. This legacy check still uses the GPose clone address and can
            // only enable the already-existing local realized-Human path; it never makes provider
            // state eligible by name.
            var legacyForkCapture = default(SyncProviderGlamourerCapture);
            var legacyForkCaptureAttempted = false;
            if (usedForkBridge && !syncCapture.Success &&
                !string.Equals(syncCapture.ResultCode, "ActorNotHandled", StringComparison.Ordinal))
            {
                legacyForkCaptureAttempted = true;
                legacyForkCapture = syncProviderAppearance.CapturePlayerSyncGlamourerState(
                    appearanceSourceAddress,
                    requestedActorDisplayName,
                    sourceGlobalObjectIndex,
                    viewGeneration);
            }

            Plugin.Log.Debug(
                $"[GposeCast] [Glamourer] FALLBACK_RESULT viewGeneration={viewGeneration} " +
                $"sourceGlobalObjectIndex={sourceGlobalObjectIndex} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
                $"publicSourceCode={captured.ResultCode} success={syncCapture.Success} code={syncCapture.ResultCode} " +
                $"stateLength={syncCapture.StateLength} stateFingerprint={syncCapture.StateFingerprint ?? "<none>"} " +
                $"candidateCount={syncCapture.CandidateCount} containerType={syncCapture.ContainerType} " +
                $"route={(usedForkBridge ? "gpose-fork-world" : "direct-source")} error=\"{syncCapture.Error}\". " +
                "No provider lock, source actor, file, collection, or persistent cache is modified.");

            if (syncCapture.Success && !string.IsNullOrEmpty(syncCapture.SerializedState))
            {
                captured = new GlamourerCapturedState(
                    true,
                    usedForkBridge ? "PlayerSyncReceivedCharacterDataFork" : "PlayerSyncReceivedCharacterData",
                    syncCapture.SerializedState,
                    syncCapture.StateLength,
                    syncCapture.StateFingerprint,
                    string.Empty);
            }
            else if (string.Equals(syncCapture.ResultCode, "ActorNotHandled", StringComparison.Ordinal) ||
                     (legacyForkCaptureAttempted && string.Equals(legacyForkCapture.ResultCode, "ActorNotHandled", StringComparison.Ordinal)))
            {
                localOnlyFallbackEligible = true;
                localOnlyFallbackReason = "ActorNotHandled";
            }
        }

        if (!captured.Success)
        {
            if (localOnlyFallbackEligible && ownedViewAddress != nint.Zero)
            {
                Plugin.Log.Debug(
                    $"[GposeCast] [LocalAppearance] BRANCH_SELECTED viewGeneration={viewGeneration} " +
                    $"renderSourceGlobalObjectIndex={renderSourceGlobalObjectIndex} sourceGlobalObjectIndex={sourceGlobalObjectIndex} " +
                    $"targetGlobalObjectIndex={targetGlobalObjectIndex} reason={localOnlyFallbackReason} " +
                    $"sourceResolution={sourceResolution} sourceDraw=0x{(nint)source->GameObject.DrawObject:X} targetDraw=0x{(nint)ownedCharacter->GameObject.DrawObject:X}. " +
                    "PlayerSync CharacterData is not consumed on this branch.");

                var localRevert = glamourerIntegration.RevertTargetState(targetGlobalObjectIndex);
                if (localRevert.Success)
                {
                    localAppearance.Queue(
                        viewGeneration,
                        (nint)source,
                        renderSourceGlobalObjectIndex,
                        targetGlobalObjectIndex,
                        localOnlyFallbackReason);

                    appearanceStatus = localAppearance.Status;
                    Plugin.Log.Debug(
                        $"[GposeCast] [LocalAppearance] FALLBACK_RESULT viewGeneration={viewGeneration} " +
                        $"renderSourceGlobalObjectIndex={renderSourceGlobalObjectIndex} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
                        $"success=True revertCode={localRevert.ResultCode} realizedTransferApplied=False postOwnerUpdateRealizedTransferPending=True " +
                        $"sourceAddress=0x{(nint)source:X} targetCharacter=0x{(nint)ownedCharacter:X} " +
                        $"privateCollection={penumbraSpecialBinding.OwnedCollectionId}. " +
                        "Only the already-rendered GPose source Human plus GPose Cast's private Penumbra file+meta context are used; PlayerSync CharacterData remains unused.");
                    return;
                }

                Plugin.Log.Warning(
                    $"[GposeCast] [LocalAppearance] FALLBACK_RESULT viewGeneration={viewGeneration} " +
                    $"renderSourceGlobalObjectIndex={renderSourceGlobalObjectIndex} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
                    $"success=False revertCode={localRevert.ResultCode} realizedTransferApplied=False error=\"{localRevert.Error}\". " +
                    "Local-only fallback was not allowed to continue with stale private-447 Glamourer state.");
            }

            Plugin.Log.Debug(
                $"[GposeCast] [Glamourer] REVERT_BEGIN viewGeneration={viewGeneration} sourceGlobalObjectIndex={sourceGlobalObjectIndex} " +
                $"sourceCode={captured.ResultCode} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
                $"targetBeforeSuccess={before.Success} targetBeforeFingerprint={before.StateFingerprint ?? "<none>"} " +
                $"targetDraw=0x{(nint)ownedCharacter->GameObject.DrawObject:X}. " +
                "Source ownership is unchanged; only the GPose Cast-owned private target is eligible for RevertState key 0.");

            var reverted = glamourerIntegration.RevertTargetState(targetGlobalObjectIndex);
            var fingerprintChanged = !string.Equals(reverted.BeforeFingerprint, reverted.AfterFingerprint, StringComparison.Ordinal);

            appearanceStatus = reverted.Success
                ? $"SOURCE_UNREADABLE ({captured.ResultCode}); TARGET_REVERTED ({reverted.ResultCode})"
                : $"SOURCE_UNREADABLE ({captured.ResultCode}); TARGET_REVERT_FAILED ({reverted.ResultCode})";

            Plugin.Log.Information(
                $"[GposeCast] [Glamourer] REVERT_RESULT viewGeneration={viewGeneration} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
                $"success={reverted.Success} code={reverted.ResultCode} beforeFingerprint={reverted.BeforeFingerprint ?? "<none>"} " +
                $"afterFingerprint={reverted.AfterFingerprint ?? "<none>"} fingerprintChanged={fingerprintChanged} error=\"{reverted.Error}\". " +
                "No UnlockState, provider-key bypass, Penumbra assignment/redraw, SetItem, or direct Character mutation was attempted.");

            Plugin.Log.Information(
                $"[GposeCast] [Glamourer] TRANSFER_RESULT viewGeneration={viewGeneration} sourceGlobalObjectIndex={sourceGlobalObjectIndex} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} applyAttempted=False targetRevertAttempted=True targetRevertSucceeded={reverted.Success} " +
                $"status=\"{appearanceStatus}\" sourceError=\"{captured.Error}\" revertError=\"{reverted.Error}\". " +
                "The source actor is never modified; only the GPose Cast-owned private target is reverted.");
            return;
        }

        // If Glamourer can already read a non-empty state on GPose Cast's private 447
        // and that state is not the captured source state, clear it through the maintained public
        // RevertState IPC before applying the new full state. This targets the observed stale-Card8
        // contamination only. Fresh/unreadable targets and already-exact targets apply directly.
        var targetBeforeMatchesSource = before.Success && before.HasState &&
                                        !string.IsNullOrEmpty(captured.StateFingerprint) &&
                                        string.Equals(before.StateFingerprint, captured.StateFingerprint, StringComparison.Ordinal);
        var targetKnownStale = before.Success && before.HasState && !targetBeforeMatchesSource;

        if (targetKnownStale)
        {
            var preclean = glamourerIntegration.RevertTargetState(targetGlobalObjectIndex);
            var revertChangedFingerprint = !string.Equals(preclean.BeforeFingerprint, preclean.AfterFingerprint, StringComparison.Ordinal);

            Plugin.Log.Information(
                $"[GposeCast] [Glamourer] REVERT_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} required=True beforeStateLength={before.StateLength} " +
                $"beforeFingerprint={before.StateFingerprint ?? "<none>"} sourceFingerprint={captured.StateFingerprint ?? "<none>"} " +
                $"success={preclean.Success} code={preclean.ResultCode} afterFingerprint={preclean.AfterFingerprint ?? "<none>"} " +
                $"fingerprintChanged={revertChangedFingerprint} error=\"{preclean.Error}\". " +
                "Only the GPose Cast-owned private target is reverted with key 0; source actors, provider locks, Penumbra, pose, and camera are untouched.");

            if (!preclean.Success)
            {
                appearanceStatus = $"REJECTED (known stale target pre-clean failed: {preclean.ResultCode})";
                Plugin.Log.Warning(
                    $"[GposeCast] [Glamourer] APPLY_BLOCKED viewGeneration={viewGeneration} " +
                    $"targetGlobalObjectIndex={targetGlobalObjectIndex} reason=KnownStaleTargetRevertFailed " +
                    $"sourceFingerprint={captured.StateFingerprint ?? "<none>"} staleFingerprint={before.StateFingerprint ?? "<none>"}. " +
                    "The transfer fails closed rather than layering a new full state over a known stale private-447 Glamourer state.");

                Plugin.Log.Information(
                    $"[GposeCast] [Glamourer] TRANSFER_RESULT viewGeneration={viewGeneration} sourceGlobalObjectIndex={sourceGlobalObjectIndex} " +
                    $"targetGlobalObjectIndex={targetGlobalObjectIndex} applyAttempted=False applySucceeded=False targetPrecleanAttempted=True " +
                    $"targetPrecleanSucceeded=False status=\"{appearanceStatus}\". " +
                    "No source mutation, provider-lock bypass, Penumbra mutation, pose mutation, or direct Character mutation was attempted.");
                return;
            }
        }
        else
        {
            Plugin.Log.Debug(
                $"[GposeCast] [Glamourer] DECISION viewGeneration={viewGeneration} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
                $"required=False targetBeforeSuccess={before.Success} targetBeforeHasState={before.HasState} " +
                $"targetBeforeMatchesSource={targetBeforeMatchesSource} beforeFingerprint={before.StateFingerprint ?? "<none>"} " +
                $"sourceFingerprint={captured.StateFingerprint ?? "<none>"}. " +
                "Fresh, unreadable, and already-exact targets apply without an extra revert.");
        }

        var applied = glamourerIntegration.ApplyCapturedState(captured, targetGlobalObjectIndex);
        var immediateMatch = !string.IsNullOrEmpty(captured.StateFingerprint) &&
                             string.Equals(captured.StateFingerprint, applied.TargetFingerprint, StringComparison.Ordinal);

        appearanceStatus = applied.Success
            ? immediateMatch
                ? $"SUPPORTED ({applied.ResultCode}, immediate state matched)"
                : $"SUPPORTED ({applied.ResultCode}, immediate fingerprint differs/unknown)"
            : $"REJECTED ({applied.ResultCode})";

        Plugin.Log.Information(
            $"[GposeCast] [Glamourer] APPLY_RESULT viewGeneration={viewGeneration} sourceGlobalObjectIndex={sourceGlobalObjectIndex} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} success={applied.Success} code={applied.ResultCode} " +
            $"sourceFingerprint={applied.SourceFingerprint ?? "<none>"} targetImmediateFingerprint={applied.TargetFingerprint ?? "<none>"} " +
            $"immediateMatch={immediateMatch} error=\"{applied.Error}\".");

        if (applied.Success)
        {
            localAppearance.QueueProviderBackedRealization(
                viewGeneration,
                (nint)source,
                renderSourceGlobalObjectIndex,
                targetGlobalObjectIndex);
        }

        if (applied.Success && captured.Success && !string.IsNullOrEmpty(captured.SerializedState) &&
            ownedCharacter->GameObject.DrawObject == null)
        {
            postDrawRepairState = captured;
            postDrawRepairViewGeneration = viewGeneration;
            postDrawRepairArmed = true;
            postDrawRepairAttempted = false;

            Plugin.Log.Debug(
                $"[GposeCast] [Glamourer] ARMED viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} sourceFingerprint={captured.StateFingerprint ?? "<none>"} " +
                $"sourceStateLength={captured.StateLength} initialTargetDraw=0x0. " +
                "The captured full Glamourer state is retained in memory only until the first private draw object appears; at most one repair apply is permitted for this view generation.");
        }

        Plugin.Log.Debug(
            $"[GposeCast] [Glamourer] TRANSFER_RESULT viewGeneration={viewGeneration} sourceGlobalObjectIndex={sourceGlobalObjectIndex} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} applyAttempted=True applySucceeded={applied.Success} " +
            $"status=\"{appearanceStatus}\". No Penumbra assignment/redraw, SetItem fallback, CharacterSetup/direct Human mutation, " +
            "external ClientObjectId rebind or provider-lock bypass was attempted by this state-transfer step.");
    }

    public void ProcessPostDrawRepair(int viewGeneration, Character* ownedCharacter)
    {
        if (ownedCharacter == null || !postDrawRepairArmed || postDrawRepairAttempted ||
            postDrawRepairViewGeneration != viewGeneration)
            return;

        var drawObject = (nint)ownedCharacter->GameObject.DrawObject;
        if (drawObject == nint.Zero)
            return;

        postDrawRepairAttempted = true;
        postDrawRepairArmed = false;

        var currentTargetIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        var expectedFingerprint = postDrawRepairState.StateFingerprint;

        if (currentTargetIndex != targetObjectIndex || !postDrawRepairState.Success ||
            string.IsNullOrEmpty(postDrawRepairState.SerializedState))
        {
            Plugin.Log.Warning(
                $"[GposeCast] [Glamourer] CHECK viewGeneration={viewGeneration} targetGlobalObjectIndex={currentTargetIndex} " +
                $"expectedTarget={targetObjectIndex} drawObject=0x{drawObject:X} sourceStateUsable={postDrawRepairState.Success && !string.IsNullOrEmpty(postDrawRepairState.SerializedState)} " +
                "reapplyAttempted=False result=SkippedInvalidOwnershipOrState. No retry will occur for this view generation.");
            postDrawRepairState = default;
            return;
        }

        var before = glamourerIntegration.ReadState(currentTargetIndex);
        var beforeMatches = before.Success && !string.IsNullOrEmpty(expectedFingerprint) &&
                            string.Equals(before.StateFingerprint, expectedFingerprint, StringComparison.Ordinal);

        if (beforeMatches)
        {
            Plugin.Log.Debug(
                $"[GposeCast] [Glamourer] CHECK viewGeneration={viewGeneration} targetGlobalObjectIndex={currentTargetIndex} " +
                $"drawObject=0x{drawObject:X} beforeSuccess={before.Success} beforeStateLength={before.StateLength} " +
                $"beforeFingerprint={before.StateFingerprint ?? "<none>"} sourceFingerprint={expectedFingerprint ?? "<none>"} " +
                "beforeMatches=True reapplyAttempted=False result=AlreadyExact. The one-shot repair gate is retired for this view generation.");
            postDrawRepairState = default;
            return;
        }

        var reapplied = glamourerIntegration.ApplyCapturedState(postDrawRepairState, currentTargetIndex);
        var afterMatches = reapplied.Success && !string.IsNullOrEmpty(expectedFingerprint) &&
                           string.Equals(reapplied.TargetFingerprint, expectedFingerprint, StringComparison.Ordinal);

        if (reapplied.Success)
        {
            appearanceStatus = afterMatches
                ? $"SUPPORTED ({reapplied.ResultCode}, post-draw state repaired)"
                : $"SUPPORTED ({reapplied.ResultCode}, post-draw repair fingerprint differs/unknown)";
        }

        Plugin.Log.Information(
            $"[GposeCast] [Glamourer] REAPPLY_RESULT viewGeneration={viewGeneration} targetGlobalObjectIndex={currentTargetIndex} " +
            $"drawObject=0x{drawObject:X} beforeSuccess={before.Success} beforeCode={before.ResultCode} beforeStateLength={before.StateLength} " +
            $"beforeFingerprint={before.StateFingerprint ?? "<none>"} sourceFingerprint={expectedFingerprint ?? "<none>"} beforeMatches=False " +
            $"reapplyAttempted=True success={reapplied.Success} code={reapplied.ResultCode} targetImmediateFingerprint={reapplied.TargetFingerprint ?? "<none>"} " +
            $"immediateMatch={afterMatches} error=\"{reapplied.Error}\". " +
            "This is the only permitted post-draw repair apply for the current view generation; source actors, Penumbra state, pose state, and provider locks are untouched.");

        postDrawRepairState = default;
    }

    public void Reset()
    {
        appearanceTransferViewGeneration = -1;
        appearanceStatus = "pending";
        targetObjectIndex = -1;
        postDrawRepairState = default;
        postDrawRepairViewGeneration = -1;
        postDrawRepairArmed = false;
        postDrawRepairAttempted = false;
    }
}
