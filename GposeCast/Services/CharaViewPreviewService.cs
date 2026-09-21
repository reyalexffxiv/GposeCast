using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using GposeCast.Models;
using GposeCast.Integrations.Penumbra.PublicApi;
using GposeCast.Integrations.Penumbra.Events;

namespace GposeCast.Services;

/// <summary>
/// Visible preview frame coordinator. Native CharaView ownership lives in NativePreviewOwnerService;
/// body-pose state/hooks live in BodyPoseFrameController. This service keeps the frame order
/// explicit and coordinates appearance, local realization, pose, Penumbra lifecycle, and UI status.
/// </summary>
public sealed unsafe class CharaViewPreviewService : IDisposable
{
    private static readonly TimeSpan CreateRetryBackoff = TimeSpan.FromSeconds(1);

    private readonly ActorScannerService actorScanner;
    private readonly GposeStateService gposeState;
    private readonly PenumbraIntegrationService penumbraIntegration;
    private readonly ProviderPreviewAppearanceService providerAppearance;
    private readonly LocalPreviewAppearanceService localAppearance;
    private readonly PenumbraPreviewLifecycleService penumbraLifecycle;
    private readonly NativePreviewOwnerService nativeOwner;
    private readonly BodyPoseFrameController bodyPose;

    private ActorKey? requestedActorKey;
    private string requestedActorName = string.Empty;
    private string requestedActorDisplayName = string.Empty;
    private DalamudObjectKind requestedActorKind;
    private bool recreateOnNextUpdate;
    private DateTime nextCreateAttemptUtc = DateTime.MinValue;
    private bool disposed;

    public bool IsActive => nativeOwner.IsActive;
    public bool HasReferencePose => bodyPose.HasReferencePose;

    public string StatusMessage { get; private set; } = "Select a picked actor, then choose a pose.";
    public bool StatusIsError { get; private set; }

    public string RequestedActorDisplayName => string.IsNullOrWhiteSpace(requestedActorDisplayName)
        ? "selected actor"
        : requestedActorDisplayName;

    public CharaViewPreviewService(
        ActorScannerService actorScanner,
        GposeStateService gposeState,
        PenumbraIntegrationService penumbraIntegration,
        ProviderPreviewAppearanceService providerAppearance,
        LocalPreviewAppearanceService localAppearance,
        PenumbraPreviewLifecycleService penumbraLifecycle,
        NativePreviewOwnerService nativeOwner,
        BodyPoseFrameController bodyPose)
    {
        this.actorScanner = actorScanner;
        this.gposeState = gposeState;
        this.penumbraIntegration = penumbraIntegration;
        this.providerAppearance = providerAppearance;
        this.localAppearance = localAppearance;
        this.penumbraLifecycle = penumbraLifecycle;
        this.nativeOwner = nativeOwner;
        this.bodyPose = bodyPose;

        this.penumbraLifecycle.LocalCreatedCharacterBaseReady += OnLocalCreatedCharacterBaseReady;
        this.nativeOwner.StatusChanged += SetStatus;
        this.bodyPose.StatusChanged += SetStatus;

        Plugin.Log.Debug("[GposeCast] Private CharaView preview services initialized.");
    }

    public void RequestActor(ActorEntry? actor)
    {
        if (actor is null)
        {
            bodyPose.ClearForActorSelection("actor-selection-cleared");
            requestedActorKey = null;
            requestedActorName = string.Empty;
            requestedActorDisplayName = string.Empty;
            requestedActorKind = default;
            nextCreateAttemptUtc = DateTime.MinValue;
            return;
        }

        if (requestedActorKey is { } current && current.Equals(actor.Key) &&
            string.Equals(requestedActorName, actor.Name, StringComparison.Ordinal) &&
            requestedActorKind == actor.ObjectKind)
            return;

        bodyPose.ClearForActorSelection("actor-selection-changed");
        requestedActorKey = actor.Key;
        requestedActorName = actor.Name;
        requestedActorDisplayName = actor.DisplayName;
        requestedActorKind = actor.ObjectKind;
        nextCreateAttemptUtc = DateTime.MinValue;
    }

    public void RequestPose(string? path)
        => bodyPose.RequestPose(path, RequestedActorDisplayName);

    /// <summary>Runs the standalone CharaView lifecycle and frame coordination on Framework.Update.</summary>
    public void Update(bool poseBrowserVisible)
    {
        if (disposed || nativeOwner.OwnershipLost)
            return;

        if (!gposeState.IsInGpose)
        {
            ReleasePreview("gpose-not-active");
            return;
        }

        if (!poseBrowserVisible || requestedActorKey is null)
        {
            ReleasePreview(!poseBrowserVisible ? "pose-browser-hidden" : "actor-selection-cleared");
            if (!poseBrowserVisible)
                nextCreateAttemptUtc = DateTime.MinValue;
            if (requestedActorKey is null)
                SetStatus("Select a picked actor, then choose a pose.", false);
            return;
        }

        if (recreateOnNextUpdate)
        {
            recreateOnNextUpdate = false;
            SetStatus($"Creating a fresh private preview for {RequestedActorDisplayName}...", false);
            return;
        }

        var sourceObject = actorScanner.FindGameObject(requestedActorKey.Value, requestedActorName, requestedActorKind);
        if (sourceObject is null || sourceObject.Address == nint.Zero)
        {
            ReleasePreview("source-unavailable");
            SetStatus($"Could not resolve {RequestedActorDisplayName} in GPose.", true);
            return;
        }

        if (sourceObject.ObjectKind != DalamudObjectKind.Pc)
        {
            ReleasePreview("unsupported-source-kind");
            SetStatus("The private preview currently supports player characters only.", true);
            return;
        }

        if (nativeOwner.NeedsRetarget(requestedActorKey.Value))
        {
            Plugin.Log.Information(
                $"[GposeCast] [PreviewLifecycle] RETARGET_BOUNDARY oldActor=\"{nativeOwner.FormatBoundActor()}\" " +
                $"newActor=\"{RequestedActorDisplayName}\". Destroying the old owner before any new view is created.");
            ReleasePreview("actor-retarget");
            recreateOnNextUpdate = true;
            return;
        }

        var source = (Character*)sourceObject.Address;
        if (source == null)
            return;

        if (!nativeOwner.IsActive)
        {
            if (DateTime.UtcNow < nextCreateAttemptUtc)
                return;

            if (!TryCreateOwnedView(source))
            {
                nextCreateAttemptUtc = DateTime.UtcNow + CreateRetryBackoff;
                return;
            }

            nextCreateAttemptUtc = DateTime.MinValue;
            nativeOwner.BindActor(requestedActorKey.Value, RequestedActorDisplayName);
        }

        RenderOwnedView(source);
    }

    public bool TryGetTexture(out ImTextureID textureId, out int width, out int height)
        => nativeOwner.TryGetTexture(out textureId, out width, out height);

    public void RotateCamera(float yaw, float pitch) => nativeOwner.RotateCamera(yaw, pitch);
    public void ZoomCamera(float amount) => nativeOwner.ZoomCamera(amount);
    public void MovePreview(float deltaPixelsX, float deltaPixelsY) => nativeOwner.QueuePreviewMove(deltaPixelsX, deltaPixelsY);
    public void ResetView() => nativeOwner.QueueResetView();


    public void Release() => ReleasePreview("explicit-release");

    public void Dispose()
    {
        if (disposed)
            return;

        ReleasePreview("plugin-dispose");
        penumbraLifecycle.LocalCreatedCharacterBaseReady -= OnLocalCreatedCharacterBaseReady;
        nativeOwner.StatusChanged -= SetStatus;
        bodyPose.StatusChanged -= SetStatus;
        disposed = true;
    }

    private bool TryCreateOwnedView(Character* source)
    {
        if (!nativeOwner.PreflightCreate(source, RequestedActorDisplayName))
            return false;

        var appearanceSourceIndex = providerAppearance.ResolveAppearanceSourceIndex(
            source,
            out var appearanceSourceAddress,
            out var appearanceSourceResolution,
            out var appearanceSourceDetail,
            out _);

        PenumbraResourceMirrorSnapshot sourceResourceSnapshot = default;
        string appearanceResourceError = string.Empty;
        string renderResourceError = string.Empty;
        var renderSourceIndex = unchecked((int)(uint)source->GameObject.ObjectIndex);
        var sourceResourceIndex = -1;
        var sourceResourceRole = "none";

        var sourceResourceCaptured = appearanceSourceIndex >= 0 &&
            penumbraIntegration.TryCaptureEffectiveResourceMirror(appearanceSourceIndex, out sourceResourceSnapshot, out appearanceResourceError);

        if (sourceResourceCaptured)
        {
            sourceResourceIndex = appearanceSourceIndex;
            sourceResourceRole = "recorded-original-overworld-source";
        }
        else if (renderSourceIndex >= 0 && renderSourceIndex != appearanceSourceIndex &&
                 penumbraIntegration.TryCaptureEffectiveResourceMirror(renderSourceIndex, out sourceResourceSnapshot, out renderResourceError))
        {
            sourceResourceCaptured = true;
            sourceResourceIndex = renderSourceIndex;
            sourceResourceRole = "imported-gpose-render-source-fallback";
        }

        if (!sourceResourceCaptured)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [PreviewResources] SOURCE_CAPTURE_RESULT viewGeneration={nativeOwner.NextViewGeneration} success=False " +
                $"renderSourceGlobalObjectIndex={renderSourceIndex} appearanceSourceGlobalObjectIndex={appearanceSourceIndex} " +
                $"appearanceSourceAddress=0x{appearanceSourceAddress:X} resolution={appearanceSourceResolution} " +
                $"detail=\"{appearanceSourceDetail}\" appearanceError=\"{appearanceResourceError}\" " +
                $"renderFallbackError=\"{renderResourceError}\" continueWithEmptyPrivateCollection=True.");
        }
        else
        {
            Plugin.Log.Information(
                $"[GposeCast] [PreviewResources] SOURCE_CAPTURE_RESULT viewGeneration={nativeOwner.NextViewGeneration} success=True " +
                $"renderSourceGlobalObjectIndex={renderSourceIndex} appearanceSourceGlobalObjectIndex={appearanceSourceIndex} " +
                $"appearanceSourceAddress=0x{appearanceSourceAddress:X} resolution={appearanceSourceResolution} " +
                $"mirrorSourceGlobalObjectIndex={sourceResourceIndex} mirrorSourceRole={sourceResourceRole} " +
                $"sourceCollection={sourceResourceSnapshot.SourceCollectionId} sourceCollectionName=\"{sourceResourceSnapshot.SourceCollectionName}\" " +
                $"redirectCount={sourceResourceSnapshot.Redirects.Count} capturedMetaLength={sourceResourceSnapshot.MetaManipulations.Length} " +
                $"metaManipulationsAppliedPending=True. File paths are intentionally not logged.");
        }

        if (!nativeOwner.CreateAfterPreflight(
                source,
                RequestedActorDisplayName,
                sourceResourceSnapshot,
                sourceResourceCaptured,
                bodyPose.CalcBoneModelSpaceGuardAvailable,
                bodyPose.SetBoneModelSpaceGuardAvailable))
        {
            return false;
        }

        bodyPose.OnViewCreated();
        return true;
    }

    private void RenderOwnedView(Character* source)
    {
        var view = nativeOwner.BorrowViewForFrame();
        if (view == null || nativeOwner.OwnershipLost)
            return;

        var agent = AgentTryon.Instance();
        if (agent == null)
        {
            ReleasePreview("tryon-agent-disappeared");
            SetStatus("The private preview lost the FFXIV Try-On agent.", true);
            return;
        }

        if (agent->IsAgentActive())
        {
            ReleasePreview("native-tryon-opened");
            SetStatus("Private preview paused because the native FFXIV Try On window opened.", false);
            recreateOnNextUpdate = true;
            return;
        }

        nativeOwner.IncrementCreationFrame();

        var ownedCharacter = view->GetCharacter();
        if (!nativeOwner.TryValidateBorrowedCharacter(view, ownedCharacter, out var ownershipLossDetail))
        {
            HandleOwnershipLoss(ownershipLossDetail);
            return;
        }

        if (ownedCharacter == null)
        {
            HandleOwnershipLoss("validated private Character unexpectedly became null before frame processing");
            return;
        }

        nativeOwner.ObserveOwnedGeneration(view, ownedCharacter);
        providerAppearance.EnsureAppearance(
            nativeOwner.ViewGeneration,
            nativeOwner.OwnedViewAddress,
            RequestedActorDisplayName,
            source,
            ownedCharacter);

        // Exact frame order remains centralized here: suspend pose guards, repair provider state,
        // owner Update, local realization, body pose, owner Render, then post-render verification.
        bodyPose.BeforeOwnerUpdate();
        providerAppearance.ProcessPostDrawRepair(nativeOwner.ViewGeneration, ownedCharacter);
        nativeOwner.UpdateOwnedView(ownedCharacter);

        var refreshedCharacter = view->GetCharacter();
        if (!nativeOwner.TryValidateBorrowedCharacter(view, refreshedCharacter, out ownershipLossDetail))
        {
            HandleOwnershipLoss(ownershipLossDetail);
            return;
        }

        if (refreshedCharacter == null)
        {
            HandleOwnershipLoss("private Character became null after CharaView Update");
            return;
        }

        nativeOwner.ObserveOwnedGeneration(view, refreshedCharacter);
        ownedCharacter = refreshedCharacter;
        localAppearance.ProcessAfterOwnerUpdate(nativeOwner.ViewGeneration, nativeOwner.OwnedViewAddress, source, ownedCharacter);
        localAppearance.ProcessNativeEquipmentRealization(nativeOwner.ViewGeneration, ownedCharacter);
        localAppearance.ProcessNativeCustomizeHeightRealization(nativeOwner.ViewGeneration, ownedCharacter);
        bodyPose.SyncStatus(StatusIsError);
        bodyPose.ProcessAfterOwnerUpdate(
            view,
            ownedCharacter,
            nativeOwner.ViewGeneration,
            nativeOwner.CharacterGeneration);

        localAppearance.ArmCreationBoundaryBeforeRender(nativeOwner.ViewGeneration, view, ownedCharacter);

        // Native Try-On applies subject framing to the preview Character after the CharaView update.
        // Reapply the generation-scoped position here, immediately before Render, because Update can
        // rebuild the owned Character transform from the CharaView model state.
        nativeOwner.ApplyQueuedPreviewFraming(ownedCharacter);
        nativeOwner.RenderOwnedView();
        localAppearance.VerifyRealizedAppearanceAfterRender(nativeOwner.ViewGeneration, ownedCharacter);
        localAppearance.VerifyNativeEquipmentRealizationAfterRender(nativeOwner.ViewGeneration, ownedCharacter);
        localAppearance.VerifyNativeCustomizeHeightRealizationAfterRender(nativeOwner.ViewGeneration, ownedCharacter);
        nativeOwner.AdvanceFrameCounter();

        if (!nativeOwner.IsReady && view->State == 6 && nativeOwner.MarkReady())
            LogReady(view, ownedCharacter);

        if (!StatusIsError && bodyPose.RequestedPosePath is null)
            SetStatus($"Private preview ready for {RequestedActorDisplayName}.", false);
    }

    private void LogReady(CharaView* view, Character* ownedCharacter)
    {
        var manager = ClientObjectManager.Instance();
        var managerCharacter = manager != null && nativeOwner.OwnedClientObjectId <= ushort.MaxValue
            ? manager->GetObjectByIndex(checked((ushort)nativeOwner.OwnedClientObjectId))
            : null;

        Plugin.Log.Information(
            $"[GposeCast] [PreviewLifecycle] READY viewGeneration={nativeOwner.ViewGeneration} characterGeneration={nativeOwner.CharacterGeneration} " +
            $"slot={view->ClientObjectIndex} clientObjectId={nativeOwner.OwnedClientObjectId} " +
            $"globalObjectIndex={unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex)} " +
            $"managerMatches={managerCharacter == ownedCharacter} appearance=\"{providerAppearance.Status}\".");
    }

    private void OnLocalCreatedCharacterBaseReady(int callbackViewGeneration, int targetGlobalObjectIndex, nint drawObjectAddress)
        => localAppearance.OnCreatedCharacterBaseReady(
            nativeOwner.ViewGeneration,
            callbackViewGeneration,
            targetGlobalObjectIndex,
            drawObjectAddress);

    private void HandleOwnershipLoss(string detail)
    {
        bodyPose.ClearForOwnershipLoss();
        nativeOwner.LoseOwnershipWithoutNativeTouch(detail);
        providerAppearance.Reset();
        localAppearance.Reset();
    }

    private void ReleasePreview(string reason)
    {
        bodyPose.ClearForTeardown(reason);
        recreateOnNextUpdate = false;
        nativeOwner.Release(reason);
        ResetCollaboratorsAfterRelease();
    }

    private void ResetCollaboratorsAfterRelease()
    {
        providerAppearance.Reset();
        localAppearance.Reset();
        bodyPose.ResetForReleasedView();
    }

    private void SetStatus(string message, bool isError)
    {
        StatusMessage = message;
        StatusIsError = isError;
    }
}
