using System;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using GposeCast.Integrations.Penumbra.Compatibility;
using GposeCast.Integrations.Penumbra.Events;
using GposeCast.Integrations.Penumbra.PublicApi;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Sole native owner for GPose Cast's standalone CharaView. Borrowed Character/draw/skeleton
/// pointers may be inspected by the frame coordinator, but Release/Dtor authority stays here.
/// </summary>
public sealed unsafe class NativePreviewOwnerService
{
    public const uint RenderSlot = 7;
    public const ushort ExpectedClientObjectManagerIndex = 247;
    public const int MaxCharacterCreationFrames = 300;

    private const float PreviewMoveUnitsPerPixel = 0.006f;
    private const float PreviewMoveLimit = 3f;

    private readonly CustomizePlusPreviewApplicationService customizePlusApplication;
    private readonly PenumbraPreviewLifecycleService penumbraLifecycle;
    private readonly PenumbraSpecialPreviewBindingService penumbraSpecialBinding;

    private nint ownedViewAddress;
    private uint ownedClientObjectId = uint.MaxValue;
    private nint lastOwnedCharacterAddress;
    private int lastOwnedGlobalObjectIndex = -1;
    private nint lastOwnedDrawObject;
    private int viewGeneration;
    private int ownedCharacterGeneration;
    private int framesSinceCreate;
    private uint frameCounter = 1;
    private bool ready;
    private bool ownershipLost;
    private nint quarantinedUnpublishedViewAddress;
    private ActorKey? boundActorKey;
    private string boundActorDisplayName = string.Empty;

    private nint framingCharacterAddress;
    private bool framingBaselineCaptured;
    private float framingBaselineX;
    private float framingBaselineY;
    private float framingBaselineZ;
    private float framingOffsetX;
    private float framingOffsetY;
    private float queuedMovePixelsX;
    private float queuedMovePixelsY;
    private bool resetViewQueued;

    public event Action<string, bool>? StatusChanged;

    public bool IsActive => ownedViewAddress != nint.Zero && !ownershipLost;
    public bool IsReady => ready;
    public bool OwnershipLost => ownershipLost;
    public nint OwnedViewAddress => ownedViewAddress;
    public uint OwnedClientObjectId => ownedClientObjectId;
    public nint LastOwnedCharacterAddress => lastOwnedCharacterAddress;
    public int LastOwnedGlobalObjectIndex => lastOwnedGlobalObjectIndex;
    public nint LastOwnedDrawObject => lastOwnedDrawObject;
    public int ViewGeneration => viewGeneration;
    public int CharacterGeneration => ownedCharacterGeneration;
    public int FramesSinceCreate => framesSinceCreate;
    public uint FrameCounter => frameCounter;
    public int NextViewGeneration => viewGeneration + 1;
    public string BoundActorDisplayName => boundActorDisplayName;

    public NativePreviewOwnerService(
        CustomizePlusPreviewApplicationService customizePlusApplication,
        PenumbraPreviewLifecycleService penumbraLifecycle,
        PenumbraSpecialPreviewBindingService penumbraSpecialBinding)
    {
        this.customizePlusApplication = customizePlusApplication;
        this.penumbraLifecycle = penumbraLifecycle;
        this.penumbraSpecialBinding = penumbraSpecialBinding;
    }

    public bool NeedsRetarget(ActorKey requestedActorKey)
        => ownedViewAddress != nint.Zero && (boundActorKey is null || !boundActorKey.Value.Equals(requestedActorKey));

    public void BindActor(ActorKey actorKey, string displayName)
    {
        boundActorKey = actorKey;
        boundActorDisplayName = displayName;
    }

    public string FormatBoundActor()
        => string.IsNullOrWhiteSpace(boundActorDisplayName) ? "<unknown>" : boundActorDisplayName;

    public bool PreflightCreate(Character* source, string requestedActorDisplayName)
    {
        if (ownershipLost || quarantinedUnpublishedViewAddress != nint.Zero)
        {
            SetStatus("Private preview is disabled because native ownership could not be proven during an earlier creation attempt. Restart FFXIV before retrying.", true);
            return false;
        }

        var agent = AgentTryon.Instance();
        var objectManager = ClientObjectManager.Instance();
        var renderTargets = RenderTargetManager.Instance();
        if (agent == null || objectManager == null || renderTargets == null)
        {
            SetStatus("Private preview cannot start: Try-On/ClientObject/RenderTarget manager is unavailable.", true);
            return false;
        }

        if (agent->IsAgentActive())
        {
            SetStatus("Private preview paused: close the native FFXIV Try On window first.", false);
            return false;
        }

        var preExistingScreenCharacter = objectManager->GetObjectByIndex(ExpectedClientObjectManagerIndex);
        if (preExistingScreenCharacter != null)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [PreviewLifecycle] CREATE_BLOCKED slot={RenderSlot} " +
                $"clientObjectManagerIndex={ExpectedClientObjectManagerIndex} " +
                $"occupiedAddress=0x{(nint)preExistingScreenCharacter:X} " +
                $"occupiedGlobalObjectIndex={unchecked((int)(uint)preExistingScreenCharacter->GameObject.ObjectIndex)}. " +
                "The private preview will not initialize while its controlled screen entry is already occupied. This can be native UI or stale state from an interrupted prior session.");
            SetStatus("Private preview slot 7 is occupied. Close native preview UI; if the slot remains occupied, restart FFXIV before retrying.", true);
            return false;
        }

        Plugin.Log.Information(
            $"[GposeCast] [PreviewLifecycle] CREATE_PREFLIGHT actor=\"{requestedActorDisplayName}\" slot={RenderSlot} " +
            $"expectedClientObjectManagerIndex={ExpectedClientObjectManagerIndex} occupied=False " +
            $"source=0x{(nint)source:X} sourceGlobalObjectIndex={unchecked((int)(uint)source->GameObject.ObjectIndex)}. " +
            "The screen mapping is a controlled-build guard and is not derived from the inactive native Try-On view.");
        return true;
    }

    public bool CreateAfterPreflight(
        Character* source,
        string requestedActorDisplayName,
        PenumbraResourceMirrorSnapshot sourceResourceSnapshot,
        bool sourceResourceCaptured,
        bool calcBoneModelSpaceGuardAvailable,
        bool setBoneModelSpaceGuardAvailable)
    {
        var agent = AgentTryon.Instance();
        var objectManager = ClientObjectManager.Instance();
        if (agent == null || objectManager == null)
        {
            SetStatus("Private preview cannot start: Try-On/ClientObject manager disappeared after preflight.", true);
            return false;
        }

        var uiSpace = IMemorySpace.GetUISpace();
        if (uiSpace == null)
        {
            SetStatus("Private preview cannot start: FFXIV UI memory space is unavailable.", true);
            return false;
        }

        CharaView* view = null;
        var initialized = false;
        // Initialize can register shared screen state. Do not finalize an initialized view until
        // the expected slot, manager entry, and private Character all prove exact ownership.
        var nativeCleanupAuthorized = false;
        try
        {
            view = uiSpace->Create<CharaView>();
            if (view == null)
            {
                SetStatus("Could not allocate a standalone CharaView.", true);
                return false;
            }

            penumbraLifecycle.BeginPreviewCreation(viewGeneration + 1);

            view->Initialize(&agent->AgentInterface, RenderSlot, 0);
            initialized = true;

            var actualSlot = view->ClientObjectIndex;
            var actualId = view->ClientObjectId;

            if (actualSlot != RenderSlot || actualId != ExpectedClientObjectManagerIndex)
            {
                Plugin.Log.Error(
                    $"[GposeCast] [PreviewLifecycle] CREATE_IDENTITY_REJECT view=0x{(nint)view:X} " +
                    $"expectedSlot={RenderSlot} actualSlot={actualSlot} " +
                    $"expectedClientObjectManagerIndex={ExpectedClientObjectManagerIndex} actualClientObjectId={actualId}. " +
                    "The unpublished allocation will be quarantined because native cleanup is not authorized until exact screen identity is proven.");
                penumbraLifecycle.CancelPreviewCreation("slot-identity-reject");
                QuarantineUnpublishedView(view, "slot-identity-reject",
                    $"expectedSlot={RenderSlot} actualSlot={actualSlot} expectedClientObjectManagerIndex={ExpectedClientObjectManagerIndex} actualClientObjectId={actualId}");
                return false;
            }

            var initialViewCharacter = view->GetCharacter();
            var initialManagerCharacter = objectManager->GetObjectByIndex(checked((ushort)actualId));
            if (initialViewCharacter == null)
            {
                Plugin.Log.Error(
                    $"[GposeCast] [PenumbraBinding] CREATE_BIND_BLOCKED view=0x{(nint)view:X} slot={actualSlot} clientObjectId={actualId} detail=InitializeReturnedNoCharacter. " +
                    "The unpublished allocation will be quarantined because native Character ownership cannot be proven.");
                penumbraLifecycle.CancelPreviewCreation("special-bind-no-character");
                QuarantineUnpublishedView(view, "special-bind-no-character",
                    $"slot={actualSlot} clientObjectId={actualId} managerCharacter=0x{(nint)initialManagerCharacter:X} viewCharacter=0x0");
                return false;
            }

            if (initialManagerCharacter != initialViewCharacter)
            {
                Plugin.Log.Error(
                    $"[GposeCast] [PreviewLifecycle] CREATE_MANAGER_IDENTITY_REJECT view=0x{(nint)view:X} " +
                    $"slot={actualSlot} clientObjectId={actualId} viewCharacter=0x{(nint)initialViewCharacter:X} " +
                    $"managerCharacter=0x{(nint)initialManagerCharacter:X}. " +
                    "The just-created view was not published because the controlled ClientObjectManager slot did not affirm the same private Character. Native cleanup is suppressed and the allocation will be quarantined.");
                penumbraLifecycle.CancelPreviewCreation("manager-identity-reject");
                QuarantineUnpublishedView(view, "manager-identity-reject",
                    $"slot={actualSlot} clientObjectId={actualId} viewCharacter=0x{(nint)initialViewCharacter:X} managerCharacter=0x{(nint)initialManagerCharacter:X}");
                return false;
            }

            nativeCleanupAuthorized = true;

            var initialGlobalObjectIndex = unchecked((int)(uint)initialViewCharacter->GameObject.ObjectIndex);
            if (!penumbraSpecialBinding.TryBind(initialGlobalObjectIndex, (nint)initialViewCharacter, viewGeneration + 1, out var bindError))
            {
                Plugin.Log.Error(
                    $"[GposeCast] [PenumbraBinding] CREATE_BIND_BLOCKED view=0x{(nint)view:X} slot={actualSlot} clientObjectId={actualId} " +
                    $"globalObjectIndex={initialGlobalObjectIndex} error=\"{bindError}\". Finalizing the unpublished CharaView without running its resource-creation path.");
                penumbraLifecycle.CancelPreviewCreation("special-bind-failed");
                view->Release();
                view->Dtor(1);
                penumbraSpecialBinding.ReleaseBinding("special-bind-create-failed");
                SetStatus("Penumbra Special/Card8 context binding failed. Check /xllog.", true);
                return false;
            }

            if (sourceResourceCaptured)
            {
                if (penumbraSpecialBinding.TryPopulateOwnedResourceMirror(
                        sourceResourceSnapshot.Redirects,
                        sourceResourceSnapshot.MetaManipulations,
                        viewGeneration + 1,
                        out var populateError))
                {
                    // The temporary preview collection now owns the captured resource mirror.
                }
                else
                {
                    Plugin.Log.Warning(
                        $"[GposeCast] [PreviewResources] POPULATE_FALLBACK viewGeneration={viewGeneration + 1} " +
                        $"globalObjectIndex={initialGlobalObjectIndex} collection={penumbraSpecialBinding.OwnedCollectionId} " +
                        $"redirectCount={sourceResourceSnapshot.Redirects.Count} error=\"{populateError}\" " +
                        "continueWithBoundEmptyPrivateCollection=True.");
                }
            }
            else
            {
                Plugin.Log.Information(
                    $"[GposeCast] [PreviewResources] POPULATE_SKIPPED viewGeneration={viewGeneration + 1} " +
                    $"globalObjectIndex={initialGlobalObjectIndex} collection={penumbraSpecialBinding.OwnedCollectionId} " +
                    "reason=NoSourceResourceSnapshot continueWithBoundEmptyPrivateCollection=True.");
            }


            view->ModelData.CopyFromCharacter(source);

            ownedViewAddress = (nint)view;
            ownedClientObjectId = view->ClientObjectId;
            lastOwnedCharacterAddress = nint.Zero;
            lastOwnedGlobalObjectIndex = -1;
            lastOwnedDrawObject = nint.Zero;
            framesSinceCreate = 0;
            ready = false;
            ownershipLost = false;
            viewGeneration++;
            ownedCharacterGeneration = 0;
            frameCounter = 1;

            Plugin.Log.Information(
                $"[GposeCast] [PreviewLifecycle] VIEW_CREATED generation={viewGeneration} actor=\"{requestedActorDisplayName}\" " +
                $"view=0x{ownedViewAddress:X} slot={view->ClientObjectIndex} clientObjectId={ownedClientObjectId} state={view->State} " +
                $"initialViewCharacter=0x{(nint)initialViewCharacter:X} initialManagerCharacter=0x{(nint)initialManagerCharacter:X} " +
                $"ownership=StandaloneCharaView providerMutations=GlamourerPublicStateTransferPlusCustomizePlusExactPrivate447TemporaryProfile penumbraMutation=ExactTemporarySpecialLookupPlusResolvedFileRedirects penumbraTempCollection={penumbraSpecialBinding.OwnedCollectionId} sourceRedirectCount={sourceResourceSnapshot.Redirects?.Count ?? 0} externalRebind=False bodyPoseWrites=True facePoseWrites=False " +
                $"calcBoneModelSpaceGuardAvailable={calcBoneModelSpaceGuardAvailable} setBoneModelSpaceGuardAvailable={setBoneModelSpaceGuardAvailable} calcBoneModelSpaceGuardArmed=False setBoneModelSpaceGuardArmed=False syncModelSpaceGuard=False otherPoseGuardHooks=False explicitReleaseBeforeDtor=True.");

            SetStatus($"Loading private preview for {requestedActorDisplayName}...", false);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[GposeCast] [PreviewLifecycle] CREATE_FAILED.");
            penumbraLifecycle.CancelPreviewCreation("create-exception");

            if (view != null && ownedViewAddress == nint.Zero)
            {
                if (!initialized)
                {
                    try
                    {
                        view->Dtor(1);
                    }
                    catch { }
                }
                else if (nativeCleanupAuthorized)
                {
                    try
                    {
                        view->Release();
                        view->Dtor(1);
                    }
                    catch { }
                }
                else
                {
                    QuarantineUnpublishedView(view, "create-exception-before-ownership-proof",
                        "Initialize completed, but exact slot/manager/Character ownership had not been proven before the exception.");
                }
            }

            penumbraSpecialBinding.ReleaseBinding("create-exception");
            ResetPublishedState();
            if (!ownershipLost)
                SetStatus("Failed to create the standalone CharaView. Check /xllog.", true);
            return false;
        }
    }

    private void QuarantineUnpublishedView(CharaView* view, string reason, string detail)
    {
        quarantinedUnpublishedViewAddress = (nint)view;
        ownershipLost = true;
        Plugin.Log.Error(
            $"[GposeCast] [PreviewLifecycle] CREATE_NATIVE_CLEANUP_SUPPRESSED reason={reason} view=0x{quarantinedUnpublishedViewAddress:X} " +
            $"detail=\"{detail}\" policy=QuarantineUnpublishedAllocation. " +
            "GPose Cast will not call Release or deleting destructor because shared screen ownership is unproven. " +
            "Further private preview attempts are disabled for this plugin instance; restart FFXIV before retrying.");
        SetStatus("Private preview ownership could not be proven. Native cleanup was suppressed; restart FFXIV before using the preview again.", true);
    }

    public CharaView* BorrowViewForFrame()
        => IsActive ? (CharaView*)ownedViewAddress : null;

    public void UpdateOwnedView(Character* inputCharacter)
    {
        var view = BorrowViewForFrame();
        if (view != null)
            view->Update(frameCounter, inputCharacter);
    }

    public void RenderOwnedView()
    {
        var view = BorrowViewForFrame();
        if (view != null)
            view->Render(frameCounter);
    }

    public bool TryValidateBorrowedCharacter(CharaView* view, Character* viewCharacter, out string ownershipLossDetail)
    {
        ownershipLossDetail = string.Empty;
        if (view == null || (nint)view != ownedViewAddress)
        {
            ownershipLossDetail =
                $"borrowed CharaView identity changed: expectedView=0x{ownedViewAddress:X} actualView=0x{(nint)view:X}";
            return false;
        }

        if (view->ClientObjectIndex != RenderSlot || view->ClientObjectId != ownedClientObjectId)
        {
            ownershipLossDetail =
                $"view identity changed: expectedSlot={RenderSlot} actualSlot={view->ClientObjectIndex} " +
                $"expectedClientObjectId={ownedClientObjectId} actualClientObjectId={view->ClientObjectId}";
            return false;
        }

        var manager = ClientObjectManager.Instance();
        if (manager == null)
        {
            ownershipLossDetail = "ClientObjectManager is unavailable; private Character ownership cannot be proven";
            return false;
        }

        if (ownedClientObjectId > ushort.MaxValue)
        {
            ownershipLossDetail = $"owned ClientObjectId {ownedClientObjectId} is outside ClientObjectManager index range";
            return false;
        }

        var managerCharacter = manager->GetObjectByIndex(checked((ushort)ownedClientObjectId));
        if (viewCharacter == null)
        {
            ownershipLossDetail = managerCharacter == null
                ? $"private Character disappeared from both CharaView and ClientObjectManager; lastCharacter=0x{lastOwnedCharacterAddress:X}"
                : $"CharaView lost its private Character while the manager slot still points at 0x{(nint)managerCharacter:X}; lastCharacter=0x{lastOwnedCharacterAddress:X}";
            return false;
        }

        if (managerCharacter == null)
        {
            ownershipLossDetail =
                $"ClientObjectManager slot {ownedClientObjectId} is empty while CharaView still reports Character 0x{(nint)viewCharacter:X}";
            return false;
        }

        if (managerCharacter != viewCharacter)
        {
            ownershipLossDetail =
                $"screen slot points at a different Character: viewCharacter=0x{(nint)viewCharacter:X} managerCharacter=0x{(nint)managerCharacter:X}";
            return false;
        }

        return true;
    }

    public bool ObserveOwnedGeneration(CharaView* view, Character* character)
    {
        var characterAddress = (nint)character;
        var globalObjectIndex = unchecked((int)(uint)character->GameObject.ObjectIndex);
        var drawObject = (nint)character->GameObject.DrawObject;

        if (characterAddress != lastOwnedCharacterAddress)
        {
            ownedCharacterGeneration++;
            Plugin.Log.Information(
                $"[GposeCast] [PreviewLifecycle] OWNED_CHARACTER_GENERATION viewGeneration={viewGeneration} " +
                $"characterGeneration={ownedCharacterGeneration} oldCharacter=0x{lastOwnedCharacterAddress:X} newCharacter=0x{characterAddress:X} " +
                $"globalObjectIndex={globalObjectIndex} clientObjectId={ownedClientObjectId} state={view->State} drawObject=0x{drawObject:X}.");
            lastOwnedCharacterAddress = characterAddress;
            lastOwnedGlobalObjectIndex = globalObjectIndex;
            lastOwnedDrawObject = drawObject;
            CaptureFramingBaseline(character);
            return true;
        }

        if (drawObject != lastOwnedDrawObject)
        {
            Plugin.Log.Information(
                $"[GposeCast] [PreviewLifecycle] DRAW_GENERATION viewGeneration={viewGeneration} characterGeneration={ownedCharacterGeneration} " +
                $"character=0x{characterAddress:X} globalObjectIndex={globalObjectIndex} oldDraw=0x{lastOwnedDrawObject:X} newDraw=0x{drawObject:X} state={view->State}.");
            lastOwnedDrawObject = drawObject;
        }

        return false;
    }

    public void IncrementCreationFrame() => framesSinceCreate++;

    public bool MarkReady()
    {
        if (ready)
            return false;
        ready = true;
        return true;
    }

    public void AdvanceFrameCounter()
    {
        frameCounter++;
        if (frameCounter == 0)
            frameCounter = 1;
    }

    public bool TryGetTexture(out ImTextureID textureId, out int width, out int height)
    {
        textureId = default;
        width = 0;
        height = 0;

        if (!IsActive || !ready)
            return false;

        var renderTargets = RenderTargetManager.Instance();
        if (renderTargets == null)
            return false;

        var texture = renderTargets->GetCharaViewTexture(RenderSlot);
        if (texture == null || texture->D3D11ShaderResourceView == null)
            return false;

        textureId = new ImTextureID(texture->D3D11ShaderResourceView);
        width = checked((int)texture->ActualWidth);
        height = checked((int)texture->ActualHeight);
        return true;
    }

    public void RotateCamera(float yaw, float pitch)
    {
        var view = BorrowViewForFrame();
        if (view != null)
            view->SetCameraYawAndPitch(yaw, pitch);
    }

    public void ZoomCamera(float amount)
    {
        var view = BorrowViewForFrame();
        if (view != null)
            view->SetCameraDistance(amount);
    }

    public void QueuePreviewMove(float deltaPixelsX, float deltaPixelsY)
    {
        if (!float.IsFinite(deltaPixelsX) || !float.IsFinite(deltaPixelsY))
            return;

        queuedMovePixelsX += deltaPixelsX;
        queuedMovePixelsY += deltaPixelsY;
    }

    public void QueueResetView()
    {
        queuedMovePixelsX = 0f;
        queuedMovePixelsY = 0f;
        resetViewQueued = true;
    }

    public void ApplyQueuedPreviewFraming(Character* character)
    {
        if (!IsActive || character == null)
            return;

        var characterAddress = (nint)character;
        if (!framingBaselineCaptured || framingCharacterAddress != characterAddress)
            CaptureFramingBaseline(character);

        var view = BorrowViewForFrame();
        if (view == null)
            return;

        if (resetViewQueued)
        {
            resetViewQueued = false;
            queuedMovePixelsX = 0f;
            queuedMovePixelsY = 0f;
            framingOffsetX = 0f;
            framingOffsetY = 0f;

            view->ResetPositions();
            ApplyPreviewTransform(character, framingBaselineX, framingBaselineY, framingBaselineZ);
            return;
        }

        var hadQueuedMove = MathF.Abs(queuedMovePixelsX) > 0.001f || MathF.Abs(queuedMovePixelsY) > 0.001f;
        if (hadQueuedMove)
        {
            framingOffsetX = Math.Clamp(
                framingOffsetX + (queuedMovePixelsX * PreviewMoveUnitsPerPixel),
                -PreviewMoveLimit,
                PreviewMoveLimit);
            framingOffsetY = Math.Clamp(
                framingOffsetY - (queuedMovePixelsY * PreviewMoveUnitsPerPixel),
                -PreviewMoveLimit,
                PreviewMoveLimit);

            queuedMovePixelsX = 0f;
            queuedMovePixelsY = 0f;
        }

        if (MathF.Abs(framingOffsetX) <= 0.00001f && MathF.Abs(framingOffsetY) <= 0.00001f)
            return;

        ApplyPreviewTransform(
            character,
            framingBaselineX + framingOffsetX,
            framingBaselineY + framingOffsetY,
            framingBaselineZ);
    }

    private static void ApplyPreviewTransform(Character* character, float x, float y, float z)
    {
        var drawObject = character->GameObject.DrawObject;

        // Native Try-On framing was observed changing the preview GameObject position and the
        // render-side DrawObject position together. Standalone CharaView does not propagate the
        // former to the latter for us, so mirror the same private transform explicitly.
        character->GameObject.Position.X = x;
        character->GameObject.Position.Y = y;
        character->GameObject.Position.Z = z;

        if (drawObject != null)
        {
            drawObject->Object.Position.X = x;
            drawObject->Object.Position.Y = y;
            drawObject->Object.Position.Z = z;
            drawObject->Object.IsTransformChanged = true;
        }
    }

    private void CaptureFramingBaseline(Character* character)
    {
        framingCharacterAddress = (nint)character;
        framingBaselineCaptured = true;
        framingBaselineX = character->GameObject.Position.X;
        framingBaselineY = character->GameObject.Position.Y;
        framingBaselineZ = character->GameObject.Position.Z;
        framingOffsetX = 0f;
        framingOffsetY = 0f;
        queuedMovePixelsX = 0f;
        queuedMovePixelsY = 0f;
        resetViewQueued = false;
    }

    public void LoseOwnershipWithoutNativeTouch(string detail)
    {
        // Latch ownership loss before any collaborator cleanup. From this point forward the native
        // CharaView is permanently off-limits to GPose Cast for this plugin instance.
        ownershipLost = true;

        // Customize+ profile ownership is independent of the native CharaView pointer. Retire only
        // the exact GUID we own while deliberately avoiding any access to the unowned native view.
        // ReleaseOwnedProfile retains the GUID when deletion fails so a later explicit teardown can retry.
        customizePlusApplication.ReleaseOwnedProfile("viewport:ownership-lost");
        penumbraLifecycle.CompletePreview("ownership-lost");
        penumbraSpecialBinding.ReleaseBinding("ownership-lost");
        Plugin.Log.Error(
            $"[GposeCast] [PreviewLifecycle] OWNERSHIP_LOST viewGeneration={viewGeneration} detail=\"{detail}\". " +
            "Rendering stopped immediately. No native cleanup call will be made because the shared screen slot may now belong to FFXIV UI.");
        SetStatus("Lost exclusive ownership of private preview slot 7. Restart FFXIV before using the preview again.", true);
    }

    public void Release(string reason)
    {
        customizePlusApplication.ReleaseOwnedProfile($"viewport:{reason}");

        var viewAddress = ownedViewAddress;
        var view = (CharaView*)viewAddress;
        if (view == null)
        {
            penumbraLifecycle.CompletePreview(reason);
            penumbraSpecialBinding.ReleaseBinding($"no-view:{reason}");
            ResetPublishedState();
            return;
        }

        var clientObjectId = ownedClientObjectId;

        // Once frame validation has declared ownership lost, do not dereference the CharaView again.
        // The shared screen slot may already belong to native FFXIV UI state.
        if (ownershipLost)
        {
            penumbraLifecycle.CompletePreview($"native-touch-suppressed:{reason}");
            penumbraSpecialBinding.ReleaseBinding($"native-touch-suppressed:{reason}");
            Plugin.Log.Error(
                $"[GposeCast] [PreviewLifecycle] TEARDOWN_NATIVE_TOUCH_SUPPRESSED reason={reason} view=0x{viewAddress:X} " +
                $"expectedSlot={RenderSlot} expectedClientObjectId={clientObjectId} detail=OwnershipPreviouslyLost. " +
                "No CharaView fields were read and GPose Cast will not call Release, Dtor, or delete any Character. Restart the client before using the preview again.");
            ResetPublishedState();
            ownershipLost = true;
            SetStatus("Lost exclusive screen-slot ownership. Native cleanup was suppressed; restart FFXIV before using the preview again.", true);
            return;
        }

        var manager = ClientObjectManager.Instance();
        if (manager == null || clientObjectId > ushort.MaxValue)
        {
            penumbraLifecycle.CompletePreview($"native-touch-suppressed:{reason}");
            penumbraSpecialBinding.ReleaseBinding($"native-touch-suppressed:{reason}");
            Plugin.Log.Error(
                $"[GposeCast] [PreviewLifecycle] TEARDOWN_NATIVE_TOUCH_SUPPRESSED reason={reason} view=0x{viewAddress:X} " +
                $"expectedSlot={RenderSlot} expectedClientObjectId={clientObjectId} " +
                $"detail={(manager == null ? "ClientObjectManagerUnavailable" : "ClientObjectIdOutOfRange")}. " +
                "Ownership cannot be affirmatively proven; GPose Cast will not dereference or finalize the CharaView. Restart the client before using the preview again.");
            ResetPublishedState();
            ownershipLost = true;
            SetStatus("Could not prove exclusive screen-slot ownership. Native cleanup was suppressed; restart FFXIV before using the preview again.", true);
            return;
        }

        var managerCharacter = manager->GetObjectByIndex(checked((ushort)clientObjectId));
        if (managerCharacter == null)
        {
            penumbraLifecycle.CompletePreview($"native-touch-suppressed:{reason}");
            penumbraSpecialBinding.ReleaseBinding($"native-touch-suppressed:{reason}");
            Plugin.Log.Error(
                $"[GposeCast] [PreviewLifecycle] TEARDOWN_NATIVE_TOUCH_SUPPRESSED reason={reason} view=0x{viewAddress:X} " +
                $"expectedSlot={RenderSlot} expectedClientObjectId={clientObjectId} managerCharacter=0x0 " +
                $"lastOwnedCharacter=0x{lastOwnedCharacterAddress:X} detail=ManagerSlotEmpty. " +
                "Ownership cannot be affirmatively proven; GPose Cast will not dereference or finalize the CharaView. Restart the client before using the preview again.");
            ResetPublishedState();
            ownershipLost = true;
            SetStatus("The private screen slot disappeared before teardown. Native cleanup was suppressed; restart FFXIV before using the preview again.", true);
            return;
        }

        var actualSlot = view->ClientObjectIndex;
        var actualClientObjectId = view->ClientObjectId;
        if (actualSlot != RenderSlot || actualClientObjectId != clientObjectId)
        {
            penumbraLifecycle.CompletePreview($"native-touch-suppressed:{reason}");
            penumbraSpecialBinding.ReleaseBinding($"native-touch-suppressed:{reason}");
            Plugin.Log.Error(
                $"[GposeCast] [PreviewLifecycle] TEARDOWN_NATIVE_TOUCH_SUPPRESSED reason={reason} view=0x{viewAddress:X} " +
                $"expectedSlot={RenderSlot} actualSlot={actualSlot} expectedClientObjectId={clientObjectId} actualClientObjectId={actualClientObjectId} " +
                $"managerCharacter=0x{(nint)managerCharacter:X} detail=ViewIdentityChanged. " +
                "Ownership is no longer provable; GPose Cast will not call Release, Dtor, or delete any Character. Restart the client before using the preview again.");
            ResetPublishedState();
            ownershipLost = true;
            SetStatus("Lost exclusive screen-slot ownership. Native cleanup was suppressed; restart FFXIV before using the preview again.", true);
            return;
        }

        var expectedCharacter = view->GetCharacter();
        if (expectedCharacter == null || expectedCharacter != managerCharacter)
        {
            penumbraLifecycle.CompletePreview($"native-touch-suppressed:{reason}");
            penumbraSpecialBinding.ReleaseBinding($"native-touch-suppressed:{reason}");
            Plugin.Log.Error(
                $"[GposeCast] [PreviewLifecycle] TEARDOWN_NATIVE_TOUCH_SUPPRESSED reason={reason} view=0x{viewAddress:X} " +
                $"expectedSlot={RenderSlot} actualSlot={actualSlot} expectedClientObjectId={clientObjectId} actualClientObjectId={actualClientObjectId} " +
                $"viewCharacter=0x{(nint)expectedCharacter:X} managerCharacter=0x{(nint)managerCharacter:X} detail=CharacterIdentityNotExact. " +
                "Ownership is no longer provable; GPose Cast will not call Release, Dtor, or delete any Character. Restart the client before using the preview again.");
            ResetPublishedState();
            ownershipLost = true;
            SetStatus("Lost exclusive screen-slot ownership. Native cleanup was suppressed; restart FFXIV before using the preview again.", true);
            return;
        }

        var expectedCharacterAddress = (nint)expectedCharacter;
        var expectedGlobalIndex = unchecked((int)(uint)expectedCharacter->GameObject.ObjectIndex);
        var expectedDraw = (nint)expectedCharacter->GameObject.DrawObject;

        Plugin.Log.Information(
            $"[GposeCast] [PreviewLifecycle] TEARDOWN_BEGIN reason={reason} viewGeneration={viewGeneration} " +
            $"view=0x{viewAddress:X} slot={actualSlot} clientObjectId={clientObjectId} " +
            $"character=0x{expectedCharacterAddress:X} globalObjectIndex={expectedGlobalIndex} drawObject=0x{expectedDraw:X} " +
            $"managerCharacter=0x{(nint)managerCharacter:X} managerMatches=True " +
            "policy=ReleaseThenDeletingDestructor explicitReleaseCalled=True. Publishing the view unavailable before native finalization.");

        penumbraLifecycle.CompletePreview(reason);

        ownedViewAddress = nint.Zero;
        boundActorKey = null;
        ready = false;

        try
        {
            view->Release();

            Character* afterRelease = null;
            var objectManagerAfterRelease = ClientObjectManager.Instance();
            if (objectManagerAfterRelease != null && clientObjectId <= ushort.MaxValue)
                afterRelease = objectManagerAfterRelease->GetObjectByIndex(checked((ushort)clientObjectId));

            Plugin.Log.Information(
                $"[GposeCast] [PreviewLifecycle] RELEASE_RETURN reason={reason} viewGeneration={viewGeneration} " +
                $"clientObjectId={clientObjectId} slotAfterRelease=0x{(nint)afterRelease:X} slotCleared={afterRelease == null}. " +
                "Release is treated as CharaView finalization, not as a worker-completion fence.");

            view->Dtor(1);

            Character* remaining = null;
            var objectManagerAfter = ClientObjectManager.Instance();
            if (objectManagerAfter != null && clientObjectId <= ushort.MaxValue)
                remaining = objectManagerAfter->GetObjectByIndex(checked((ushort)clientObjectId));

            Plugin.Log.Information(
                $"[GposeCast] [PreviewLifecycle] DTOR_RETURN reason={reason} viewGeneration={viewGeneration} " +
                $"clientObjectId={clientObjectId} slotAfterDtor=0x{(nint)remaining:X} slotCleared={remaining == null}. " +
                "No independent Character deletion, timer, or worker-completion claim is made.");

            if (remaining != null)
            {
                Plugin.Log.Warning(
                    $"[GposeCast] [PreviewLifecycle] SLOT_NOT_CLEARED reason={reason} clientObjectId={clientObjectId} " +
                    $"remaining=0x{(nint)remaining:X} remainingGlobalObjectIndex={unchecked((int)(uint)remaining->GameObject.ObjectIndex)}. " +
                    "GPose Cast will not delete or mutate the remaining Character. Restart FFXIV before using the preview again.");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex,
                $"[GposeCast] [PreviewLifecycle] TEARDOWN_EXCEPTION reason={reason} viewGeneration={viewGeneration}. " +
                "No independent Character deletion will be attempted.");
            SetStatus("Standalone CharaView teardown threw an exception. Check /xllog and restart FFXIV before using the preview again.", true);
        }
        finally
        {
            penumbraSpecialBinding.ReleaseBinding($"owner-teardown-complete:{reason}");
            ResetPublishedState();
        }
    }

    private void ResetPublishedState()
    {
        ownedViewAddress = nint.Zero;
        ownedClientObjectId = uint.MaxValue;
        lastOwnedCharacterAddress = nint.Zero;
        lastOwnedGlobalObjectIndex = -1;
        lastOwnedDrawObject = nint.Zero;
        framesSinceCreate = 0;
        frameCounter = 1;
        ready = false;
        boundActorKey = null;
        boundActorDisplayName = string.Empty;
        framingCharacterAddress = nint.Zero;
        framingBaselineCaptured = false;
        framingBaselineX = 0f;
        framingBaselineY = 0f;
        framingBaselineZ = 0f;
        framingOffsetX = 0f;
        framingOffsetY = 0f;
        queuedMovePixelsX = 0f;
        queuedMovePixelsY = 0f;
        resetViewQueued = false;
    }

    private void SetStatus(string message, bool isError)
        => StatusChanged?.Invoke(message, isError);
}
