using System;
using System.Security.Cryptography;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using GposeCast.Integrations.Penumbra.Events;

namespace GposeCast.Services;

/// <summary>
/// Owns private-preview realization state and operations. CharaView remains
/// the sole native owner and calls this collaborator at the established frame boundaries.
/// </summary>
public sealed unsafe class LocalPreviewAppearanceService
{
    private const int PrivatePreviewObjectIndex = 447;

    private readonly PenumbraPreviewLifecycleService penumbraLifecycle;

    private bool localRealizedAppearancePending;
    private int localRealizedAppearanceViewGeneration = -1;
    private nint localRealizedAppearanceSourceAddress;
    private int localRealizedAppearanceSourceGlobalObjectIndex = -1;
    private int localRealizedAppearanceTargetGlobalObjectIndex = -1;
    private string localRealizedAppearanceReason = string.Empty;
    private bool localRealizedAppearanceStatusAuthoritative;
    private bool localRealizedAppearanceVerifyPending;
    private int localRealizedAppearanceVerifyViewGeneration = -1;
    private string localRealizedAppearanceExpectedCustomize = string.Empty;
    private string localRealizedAppearanceExpectedEquipment = string.Empty;
    private CustomizeData localRealizedAppearanceExpectedCustomizeData;
    private readonly EquipmentModelId[] localRealizedAppearanceExpectedEquipmentSlots = new EquipmentModelId[10];
    private bool localCreatedEquipmentRestoreApplied;
    private bool localNativeEquipmentRealizePending;
    private int localNativeEquipmentRealizeViewGeneration = -1;
    private uint localNativeEquipmentRealizeSlotMask;
    private bool localNativeEquipmentRealizeIssued;
    private bool localNativeEquipmentRealizeVerifyPending;
    private bool localNativeCustomizeHeightPending;
    private int localNativeCustomizeHeightViewGeneration = -1;
    private bool localNativeCustomizeHeightIssued;
    private bool localNativeCustomizeHeightVerifyPending;

    public string Status { get; private set; } = "pending";
    public bool StatusIsAuthoritative { get; private set; }

    public LocalPreviewAppearanceService(PenumbraPreviewLifecycleService penumbraLifecycle)
    {
        this.penumbraLifecycle = penumbraLifecycle;
    }

    public void Queue(
        int viewGeneration,
        nint sourceAddress,
        int renderSourceGlobalObjectIndex,
        int targetGlobalObjectIndex,
        string reason)
        => QueueRealizedTransfer(
            viewGeneration,
            sourceAddress,
            renderSourceGlobalObjectIndex,
            targetGlobalObjectIndex,
            reason,
            statusAuthoritative: true);

    public void QueueProviderBackedRealization(
        int viewGeneration,
        nint sourceAddress,
        int renderSourceGlobalObjectIndex,
        int targetGlobalObjectIndex)
    {
        QueueRealizedTransfer(
            viewGeneration,
            sourceAddress,
            renderSourceGlobalObjectIndex,
            targetGlobalObjectIndex,
            "ProviderStateApplied",
            statusAuthoritative: false);

        Plugin.Log.Debug(
            $"[GposeCast] [LocalAppearance] PROVIDER_REALIZATION_QUEUED viewGeneration={viewGeneration} " +
            $"renderSourceGlobalObjectIndex={renderSourceGlobalObjectIndex} targetGlobalObjectIndex={targetGlobalObjectIndex} " +
            $"sourceAddress=0x{sourceAddress:X}. " +
            "The provider remains authoritative; this only mirrors the already-realized source Human customize+equipment into private CharaView ModelData before first Render.");
    }

    private void QueueRealizedTransfer(
        int viewGeneration,
        nint sourceAddress,
        int renderSourceGlobalObjectIndex,
        int targetGlobalObjectIndex,
        string reason,
        bool statusAuthoritative)
    {
        localRealizedAppearancePending = true;
        localRealizedAppearanceViewGeneration = viewGeneration;
        localRealizedAppearanceSourceAddress = sourceAddress;
        localRealizedAppearanceSourceGlobalObjectIndex = renderSourceGlobalObjectIndex;
        localRealizedAppearanceTargetGlobalObjectIndex = targetGlobalObjectIndex;
        localRealizedAppearanceReason = reason;
        localRealizedAppearanceStatusAuthoritative = statusAuthoritative;

        if (statusAuthoritative)
        {
            Status = $"LOCAL_ONLY ({reason}; target reverted; realized Human customize+equipment transfer pending)";
            StatusIsAuthoritative = true;
        }
        else
        {
            StatusIsAuthoritative = false;
        }
    }

    public void ProcessAfterOwnerUpdate(int viewGeneration, nint ownedViewAddress, Character* source, Character* ownedCharacter)
    {
        if (!localRealizedAppearancePending)
            return;

        var pendingViewGeneration = localRealizedAppearanceViewGeneration;
        var pendingSourceAddress = localRealizedAppearanceSourceAddress;
        var pendingSourceGlobalObjectIndex = localRealizedAppearanceSourceGlobalObjectIndex;
        var pendingTargetGlobalObjectIndex = localRealizedAppearanceTargetGlobalObjectIndex;
        var pendingReason = localRealizedAppearanceReason;
        var pendingStatusAuthoritative = localRealizedAppearanceStatusAuthoritative;

        localRealizedAppearancePending = false;

        var currentTargetGlobalObjectIndex = ownedCharacter == null
            ? -1
            : unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);

        if (pendingViewGeneration != viewGeneration || ownedViewAddress == nint.Zero || source == null || ownedCharacter == null ||
            (nint)source != pendingSourceAddress || currentTargetGlobalObjectIndex != pendingTargetGlobalObjectIndex)
        {
            if (pendingStatusAuthoritative)
                Status = $"LOCAL_ONLY ({pendingReason}; realized ModelData transfer rejected)";
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] REALIZED_TRANSFER viewGeneration={viewGeneration} expectedViewGeneration={pendingViewGeneration} " +
                $"renderSourceGlobalObjectIndex={pendingSourceGlobalObjectIndex} targetGlobalObjectIndex={pendingTargetGlobalObjectIndex} " +
                $"success=False code=IdentityChanged sourceAddress=0x{(nint)source:X} expectedSourceAddress=0x{pendingSourceAddress:X} " +
                $"targetCharacter=0x{(nint)ownedCharacter:X} currentTargetGlobalObjectIndex={currentTargetGlobalObjectIndex}. " +
                "The local realized-appearance transfer failed closed before Render.");
            return;
        }

        var sourceCharacterBase = source->GameObject.GetCharacterBase();
        if (sourceCharacterBase == null || sourceCharacterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            var sourceModelType = sourceCharacterBase == null ? "None" : sourceCharacterBase->GetModelType().ToString();
            if (pendingStatusAuthoritative)
                Status = $"LOCAL_ONLY ({pendingReason}; realized Human unavailable)";
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] REALIZED_TRANSFER viewGeneration={viewGeneration} " +
                $"renderSourceGlobalObjectIndex={pendingSourceGlobalObjectIndex} targetGlobalObjectIndex={pendingTargetGlobalObjectIndex} " +
                $"success=False code=SourceNotHuman sourceModelType={sourceModelType} sourceDraw=0x{(nint)source->GameObject.DrawObject:X}. " +
                "No private ModelData appearance fields were changed.");
            return;
        }

        var activeView = (CharaView*)ownedViewAddress;
        var realizedHuman = (Human*)sourceCharacterBase;
        var targetDrawBefore = (nint)ownedCharacter->GameObject.DrawObject;

        EquipmentModelId* realizedEquipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(realizedHuman, realizedEquipment);

        var realizedCustomizeFingerprint = FingerprintNativeBytes(&realizedHuman->Customize, sizeof(CustomizeData));
        var realizedEquipmentFingerprint = FingerprintNativeBytes(realizedEquipment, 10 * sizeof(EquipmentModelId));
        var targetCustomizeBefore = FingerprintNativeBytes(&activeView->ModelData.CustomizeData, sizeof(CustomizeData));
        var targetEquipment = (EquipmentModelId*)((byte*)&activeView->ModelData + 0x20);
        var targetEquipmentBefore = FingerprintNativeBytes(targetEquipment, 10 * sizeof(EquipmentModelId));

        // CopyFromCharacter reproduces native Character.DrawData rather than the already-realized source Human.
        // Keep common initialization untouched, then replace only the customize and equipment regions that
        // must mirror the realized Human immediately before first Render. Weapons and glasses remain untouched.
        activeView->ModelData.CustomizeData = realizedHuman->Customize;
        for (var slot = 0; slot < 10; slot++)
            targetEquipment[slot] = realizedEquipment[slot];

        var targetCustomizeAfter = FingerprintNativeBytes(&activeView->ModelData.CustomizeData, sizeof(CustomizeData));
        var targetEquipmentAfter = FingerprintNativeBytes(targetEquipment, 10 * sizeof(EquipmentModelId));
        var customizeMatch = string.Equals(targetCustomizeAfter, realizedCustomizeFingerprint, StringComparison.Ordinal);
        var equipmentMatch = string.Equals(targetEquipmentAfter, realizedEquipmentFingerprint, StringComparison.Ordinal);

        localRealizedAppearanceVerifyPending = customizeMatch && equipmentMatch;
        localRealizedAppearanceVerifyViewGeneration = viewGeneration;
        localRealizedAppearanceExpectedCustomize = realizedCustomizeFingerprint;
        localRealizedAppearanceExpectedEquipment = realizedEquipmentFingerprint;
        localRealizedAppearanceExpectedCustomizeData = realizedHuman->Customize;
        for (var slot = 0; slot < 10; slot++)
            localRealizedAppearanceExpectedEquipmentSlots[slot] = realizedEquipment[slot];

        if (pendingStatusAuthoritative)
        {
            Status = customizeMatch && equipmentMatch
                ? $"LOCAL_ONLY ({pendingReason}; realized Human customize+equipment transferred to ModelData)"
                : $"LOCAL_ONLY ({pendingReason}; realized ModelData transfer verification failed)";
        }

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] REALIZED_TRANSFER viewGeneration={viewGeneration} reason={pendingReason} statusAuthoritative={pendingStatusAuthoritative} " +
            $"renderSourceGlobalObjectIndex={pendingSourceGlobalObjectIndex} targetGlobalObjectIndex={pendingTargetGlobalObjectIndex} " +
            $"success={customizeMatch && equipmentMatch} code={(customizeMatch && equipmentMatch ? "Success" : "PostWriteMismatch")} " +
            $"sourceAddress=0x{(nint)source:X} sourceDraw=0x{(nint)source->GameObject.DrawObject:X} targetCharacter=0x{(nint)ownedCharacter:X} targetDrawBefore=0x{targetDrawBefore:X} " +
            $"realizedCustomize={realizedCustomizeFingerprint} targetCustomizeBefore={targetCustomizeBefore} targetCustomizeAfter={targetCustomizeAfter} customizeMatch={customizeMatch} " +
            $"realizedEquipment={realizedEquipmentFingerprint} targetEquipmentBefore={targetEquipmentBefore} targetEquipmentAfter={targetEquipmentAfter} equipmentMatch={equipmentMatch} " +
            "weaponsChanged=False glassesChanged=False timing=AfterOwnerUpdateBeforeRender. PlayerSync CharacterData remains unused and the source Human is read-only.");
    }

    public void ArmCreationBoundaryBeforeRender(int viewGeneration, CharaView* view, Character* ownedCharacter)
    {
        if (!localRealizedAppearanceVerifyPending || localRealizedAppearanceVerifyViewGeneration != viewGeneration ||
            view == null || ownedCharacter == null)
            return;

        var targetGlobalObjectIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        penumbraLifecycle.ArmLocalAppearanceCreationBoundary(
            viewGeneration,
            targetGlobalObjectIndex);
    }

    public void OnCreatedCharacterBaseReady(int viewGeneration, int callbackViewGeneration, int targetGlobalObjectIndex, nint drawObjectAddress)
    {
        if (!localRealizedAppearanceVerifyPending ||
            localRealizedAppearanceVerifyViewGeneration != viewGeneration ||
            callbackViewGeneration != viewGeneration ||
            targetGlobalObjectIndex != PrivatePreviewObjectIndex ||
            drawObjectAddress == nint.Zero)
            return;

        var characterBase = (CharacterBase*)drawObjectAddress;
        if (characterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] CREATED_RESTORE_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=TargetNotHuman " +
                $"targetModelType={characterBase->GetModelType()} mutation=False.");
            return;
        }

        var human = (Human*)characterBase;
        EquipmentModelId* beforeEquipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, beforeEquipment);
        var beforeFingerprint = FingerprintNativeBytes(beforeEquipment, 10 * sizeof(EquipmentModelId));
        uint creationMismatchMask = 0;
        for (var slot = 0; slot < 10; slot++)
        {
            if (beforeEquipment[slot].Value != localRealizedAppearanceExpectedEquipmentSlots[slot].Value)
                creationMismatchMask |= 1u << slot;
        }

        // The 10-slot equipment array can be replaced while the private Human is constructed. Restore only
        // those typed Human equipment fields, exactly once, on private 447. No source actor, customize
        // byte, weapon, glasses, provider state, redraw, or shared Penumbra state is touched here.
        human->Head = localRealizedAppearanceExpectedEquipmentSlots[0];
        human->Top = localRealizedAppearanceExpectedEquipmentSlots[1];
        human->Arms = localRealizedAppearanceExpectedEquipmentSlots[2];
        human->Legs = localRealizedAppearanceExpectedEquipmentSlots[3];
        human->Feet = localRealizedAppearanceExpectedEquipmentSlots[4];
        human->Ear = localRealizedAppearanceExpectedEquipmentSlots[5];
        human->Neck = localRealizedAppearanceExpectedEquipmentSlots[6];
        human->Wrist = localRealizedAppearanceExpectedEquipmentSlots[7];
        human->RFinger = localRealizedAppearanceExpectedEquipmentSlots[8];
        human->LFinger = localRealizedAppearanceExpectedEquipmentSlots[9];

        EquipmentModelId* afterEquipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, afterEquipment);
        var afterFingerprint = FingerprintNativeBytes(afterEquipment, 10 * sizeof(EquipmentModelId));
        var equipmentMatch = string.Equals(afterFingerprint, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);
        localCreatedEquipmentRestoreApplied = equipmentMatch;
        localNativeEquipmentRealizeSlotMask = creationMismatchMask;
        localNativeEquipmentRealizeViewGeneration = viewGeneration;
        localNativeEquipmentRealizePending = equipmentMatch && creationMismatchMask != 0;
        localNativeEquipmentRealizeIssued = false;
        localNativeEquipmentRealizeVerifyPending = false;

        var fullSlotMatches = 0;
        for (var slot = 0; slot < 10; slot++)
        {
            if (afterEquipment[slot].Value == localRealizedAppearanceExpectedEquipmentSlots[slot].Value)
                fullSlotMatches++;
        }

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] CREATED_RESTORE_RESULT viewGeneration={viewGeneration} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} success={equipmentMatch} " +
            $"equipmentBefore={beforeFingerprint} equipmentAfter={afterFingerprint} expectedEquipment={localRealizedAppearanceExpectedEquipment} " +
            $"equipmentMatch={equipmentMatch} fullSlotMatches={fullSlotMatches}/10 creationMismatchMask=0x{creationMismatchMask:X8} " +
            $"nativeRealizePending={localNativeEquipmentRealizePending} " +
            "timing=InsideCreatedCharacterBaseAfterCreation oneShot=True customizeChanged=False weaponsChanged=False glassesChanged=False " +
            "penumbraRedraw=False providerMutation=False sourceMutation=False valuesLogged=False.");
    }

    public void ProcessNativeEquipmentRealization(int viewGeneration, Character* ownedCharacter)
    {
        if (!localNativeEquipmentRealizePending || ownedCharacter == null)
            return;

        if (localNativeEquipmentRealizeViewGeneration != viewGeneration)
        {
            localNativeEquipmentRealizePending = false;
            localNativeEquipmentRealizeVerifyPending = false;
            return;
        }

        var targetGlobalObjectIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        if (targetGlobalObjectIndex != PrivatePreviewObjectIndex)
        {
            localNativeEquipmentRealizePending = false;
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_REALIZE_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=UnexpectedTarget mutation=False.");
            return;
        }

        var characterBase = ownedCharacter->GameObject.GetCharacterBase();
        if (characterBase == null || characterBase->GetModelType() != CharacterBase.ModelType.Human)
            return;

        var human = (Human*)characterBase;
        EquipmentModelId* beforeEquipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, beforeEquipment);
        var beforeFingerprint = FingerprintNativeBytes(beforeEquipment, 10 * sizeof(EquipmentModelId));
        var slotNeedsUpdateBefore = human->SlotNeedsUpdateBitfield;

        var requestedCalls = 0;
        var returnedTrue = 0;
        var returnedFalse = 0;
        uint issuedMask = 0;
        var drawObjectStable = true;

        // Realize only the equipment slots that CharacterBase creation replaced. This runs one owner-update
        // later, outside Penumbra's CreatedCharacterBase callback, to avoid re-entering creation hooks.
        for (var slot = 0; slot < 10; slot++)
        {
            var slotBit = 1u << slot;
            if ((localNativeEquipmentRealizeSlotMask & slotBit) == 0)
                continue;

            var slotData = localRealizedAppearanceExpectedEquipmentSlots[slot];
            requestedCalls++;
            var result = characterBase->SetEquipmentSlotModel((uint)slot, &slotData);
            if (result)
                returnedTrue++;
            else
                returnedFalse++;
            issuedMask |= slotBit;

            var currentCharacterBase = ownedCharacter->GameObject.GetCharacterBase();
            if (currentCharacterBase != characterBase)
            {
                drawObjectStable = false;
                break;
            }
        }

        localNativeEquipmentRealizePending = false;
        localNativeEquipmentRealizeIssued = issuedMask != 0;
        localNativeEquipmentRealizeVerifyPending = localNativeEquipmentRealizeIssued && drawObjectStable;

        if (!drawObjectStable)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_REALIZE_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=DrawObjectChanged " +
                $"requestedMask=0x{localNativeEquipmentRealizeSlotMask:X8} issuedMask=0x{issuedMask:X8} requestedCalls={requestedCalls} " +
                $"returnedTrue={returnedTrue} returnedFalse={returnedFalse} equipmentBefore={beforeFingerprint} " +
                "timing=AfterOwnerUpdateBeforeRender nativeMethod=CharacterBase.SetEquipmentSlotModel sourceMutation=False providerMutation=False penumbraRedraw=False.");
            return;
        }

        human = (Human*)characterBase;
        EquipmentModelId* afterEquipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, afterEquipment);
        var afterFingerprint = FingerprintNativeBytes(afterEquipment, 10 * sizeof(EquipmentModelId));
        var fieldsMatchExpected = string.Equals(afterFingerprint, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);
        var slotNeedsUpdateAfter = human->SlotNeedsUpdateBitfield;

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] NATIVE_REALIZE_RESULT viewGeneration={viewGeneration} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} success={localNativeEquipmentRealizeIssued} " +
            $"requestedMask=0x{localNativeEquipmentRealizeSlotMask:X8} issuedMask=0x{issuedMask:X8} requestedCalls={requestedCalls} " +
            $"returnedTrue={returnedTrue} returnedFalse={returnedFalse} equipmentBefore={beforeFingerprint} equipmentAfter={afterFingerprint} " +
            $"expectedEquipment={localRealizedAppearanceExpectedEquipment} fieldsMatchExpected={fieldsMatchExpected} " +
            $"slotNeedsUpdateBefore=0x{slotNeedsUpdateBefore:X8} slotNeedsUpdateAfter=0x{slotNeedsUpdateAfter:X8} " +
            "timing=AfterOwnerUpdateBeforeRender nativeMethod=CharacterBase.SetEquipmentSlotModel oneShot=True " +
            "customizeChanged=False weaponsChanged=False glassesChanged=False sourceMutation=False providerMutation=False penumbraRedraw=False valuesLogged=False.");
    }

    public void VerifyNativeEquipmentRealizationAfterRender(int viewGeneration, Character* ownedCharacter)
    {
        if (!localNativeEquipmentRealizeVerifyPending || ownedCharacter == null)
            return;

        localNativeEquipmentRealizeVerifyPending = false;

        if (localNativeEquipmentRealizeViewGeneration != viewGeneration)
            return;

        var targetGlobalObjectIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        var characterBase = ownedCharacter->GameObject.GetCharacterBase();
        if (targetGlobalObjectIndex != PrivatePreviewObjectIndex ||
            characterBase == null ||
            characterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_REALIZE_VERIFY viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=TargetUnavailableAfterRender.");
            return;
        }

        var human = (Human*)characterBase;
        EquipmentModelId* equipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, equipment);
        var equipmentFingerprint = FingerprintNativeBytes(equipment, 10 * sizeof(EquipmentModelId));
        var equipmentMatch = string.Equals(equipmentFingerprint, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);

        var fullSlotMatches = 0;
        for (var slot = 0; slot < 10; slot++)
        {
            if (equipment[slot].Value == localRealizedAppearanceExpectedEquipmentSlots[slot].Value)
                fullSlotMatches++;
        }

        var expectedCustomizeForHeight = localRealizedAppearanceExpectedCustomizeData;
        var expectedCustomizeBytesForHeight = (byte*)&expectedCustomizeForHeight;
        var actualCustomizeBytesForHeight = (byte*)&human->Customize;
        uint customizeDiffMaskForHeight = 0;
        var customizeDiffCountForHeight = 0;
        for (var i = 0; i < sizeof(CustomizeData); i++)
        {
            if (expectedCustomizeBytesForHeight[i] == actualCustomizeBytesForHeight[i])
                continue;

            customizeDiffMaskForHeight |= 1u << i;
            customizeDiffCountForHeight++;
        }

        if (equipmentMatch && fullSlotMatches == 10 && customizeDiffMaskForHeight == (1u << 3) && customizeDiffCountForHeight == 1)
        {
            localNativeCustomizeHeightPending = true;
            localNativeCustomizeHeightViewGeneration = viewGeneration;
            localNativeCustomizeHeightIssued = false;
            localNativeCustomizeHeightVerifyPending = false;
        }

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] NATIVE_REALIZE_VERIFY viewGeneration={viewGeneration} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} success={equipmentMatch} " +
            $"equipment={equipmentFingerprint} expectedEquipment={localRealizedAppearanceExpectedEquipment} equipmentMatch={equipmentMatch} " +
            $"fullSlotMatches={fullSlotMatches}/10 slotNeedsUpdate=0x{human->SlotNeedsUpdateBitfield:X8} " +
            $"drawObject=0x{(nint)characterBase:X} nativeRealizeIssued={localNativeEquipmentRealizeIssued} " +
            $"heightOnlyPending={localNativeCustomizeHeightPending} " +
            "phase=PostNativeRealizeRender valuesLogged=False filePathsLogged=False.");
    }

    public void ProcessNativeCustomizeHeightRealization(int viewGeneration, Character* ownedCharacter)
    {
        if (!localNativeCustomizeHeightPending || ownedCharacter == null)
            return;

        if (localNativeCustomizeHeightViewGeneration != viewGeneration)
        {
            localNativeCustomizeHeightPending = false;
            localNativeCustomizeHeightVerifyPending = false;
            return;
        }

        var targetGlobalObjectIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        var drawBefore = (nint)ownedCharacter->GameObject.DrawObject;
        var characterBase = ownedCharacter->GameObject.GetCharacterBase();
        if (targetGlobalObjectIndex != PrivatePreviewObjectIndex ||
            characterBase == null ||
            characterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            localNativeCustomizeHeightPending = false;
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=TargetUnavailable draw=0x{drawBefore:X}.");
            return;
        }

        var human = (Human*)characterBase;
        var expectedCustomize = localRealizedAppearanceExpectedCustomizeData;
        var expectedBytes = (byte*)&expectedCustomize;
        var actualBytes = (byte*)&human->Customize;
        uint diffMaskBefore = 0;
        var diffCountBefore = 0;
        for (var i = 0; i < sizeof(CustomizeData); i++)
        {
            if (expectedBytes[i] == actualBytes[i])
                continue;

            diffMaskBefore |= 1u << i;
            diffCountBefore++;
        }

        const uint heightOnlyMask = 1u << 3;
        if (diffMaskBefore != heightOnlyMask || diffCountBefore != 1)
        {
            localNativeCustomizeHeightPending = false;
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=UnexpectedCustomizeDiff " +
                $"diffByteMask=0x{diffMaskBefore:X8} diffByteCount={diffCountBefore} expectedField=Height offset=0x03. " +
                "No customize value was changed.");
            return;
        }

        EquipmentModelId* equipmentBefore = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, equipmentBefore);
        var equipmentBeforeFingerprint = FingerprintNativeBytes(equipmentBefore, 10 * sizeof(EquipmentModelId));
        var equipmentMatchBefore = string.Equals(equipmentBeforeFingerprint, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);
        if (!equipmentMatchBefore)
        {
            localNativeCustomizeHeightPending = false;
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=EquipmentNoLongerStable " +
                $"equipmentBefore={equipmentBeforeFingerprint} expectedEquipment={localRealizedAppearanceExpectedEquipment}. " +
                "Height realization failed closed because the equipment result was no longer exact.");
            return;
        }

        Human.DrawData drawData = default;
        drawData.CustomizeData = human->Customize;
        drawData.CustomizeData.Height = expectedCustomize.Height;

        var updateResult = human->UpdateDrawData(&drawData, true);
        var drawAfter = (nint)ownedCharacter->GameObject.DrawObject;
        var drawStable = drawAfter != nint.Zero && drawAfter == drawBefore;

        localNativeCustomizeHeightPending = false;
        localNativeCustomizeHeightIssued = true;
        localNativeCustomizeHeightVerifyPending = drawStable;

        if (!drawStable)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=DrawObjectChanged " +
                $"updateResult={updateResult} drawBefore=0x{drawBefore:X} drawAfter=0x{drawAfter:X} " +
                "nativeMethod=Human.UpdateDrawData skipEquipmentArrays=True field=Height offset=0x03.");
            return;
        }

        characterBase = ownedCharacter->GameObject.GetCharacterBase();
        if (characterBase == null || characterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            localNativeCustomizeHeightVerifyPending = false;
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_RESULT viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=TargetUnavailableAfterUpdate.");
            return;
        }

        human = (Human*)characterBase;
        var customizeAfter = FingerprintNativeBytes(&human->Customize, sizeof(CustomizeData));
        var customizeMatchAfter = string.Equals(customizeAfter, localRealizedAppearanceExpectedCustomize, StringComparison.Ordinal);
        var heightMatchAfter = human->Customize.Height == expectedCustomize.Height;
        EquipmentModelId* equipmentAfter = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, equipmentAfter);
        var equipmentAfterFingerprint = FingerprintNativeBytes(equipmentAfter, 10 * sizeof(EquipmentModelId));
        var equipmentMatchAfter = string.Equals(equipmentAfterFingerprint, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_RESULT viewGeneration={viewGeneration} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} success={updateResult && customizeMatchAfter && equipmentMatchAfter} " +
            $"updateResult={updateResult} field=Height offset=0x03 diffByteMaskBefore=0x{diffMaskBefore:X8} diffByteCountBefore={diffCountBefore} " +
            $"customizeAfter={customizeAfter} expectedCustomize={localRealizedAppearanceExpectedCustomize} customizeMatchAfter={customizeMatchAfter} heightMatchAfter={heightMatchAfter} " +
            $"equipmentBefore={equipmentBeforeFingerprint} equipmentAfter={equipmentAfterFingerprint} expectedEquipment={localRealizedAppearanceExpectedEquipment} equipmentMatchAfter={equipmentMatchAfter} " +
            $"drawObjectStable={drawStable} slotNeedsUpdate=0x{human->SlotNeedsUpdateBitfield:X8} " +
            "timing=AfterEquipmentRealizeOnLaterOwnerUpdate nativeMethod=Human.UpdateDrawData skipEquipmentArrays=True oneShot=True " +
            "otherCustomizeChanged=False weaponsChanged=False glassesChanged=False sourceMutation=False providerMutation=False penumbraRedraw=False valuesLogged=False.");
    }

    public void VerifyNativeCustomizeHeightRealizationAfterRender(int viewGeneration, Character* ownedCharacter)
    {
        if (!localNativeCustomizeHeightVerifyPending || ownedCharacter == null)
            return;

        localNativeCustomizeHeightVerifyPending = false;
        if (localNativeCustomizeHeightViewGeneration != viewGeneration)
            return;

        var targetGlobalObjectIndex = unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex);
        var characterBase = ownedCharacter->GameObject.GetCharacterBase();
        if (targetGlobalObjectIndex != PrivatePreviewObjectIndex ||
            characterBase == null ||
            characterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_VERIFY viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={targetGlobalObjectIndex} success=False code=TargetUnavailableAfterRender.");
            return;
        }

        var human = (Human*)characterBase;
        var actualCustomize = FingerprintNativeBytes(&human->Customize, sizeof(CustomizeData));
        var customizeMatch = string.Equals(actualCustomize, localRealizedAppearanceExpectedCustomize, StringComparison.Ordinal);
        var heightMatch = human->Customize.Height == localRealizedAppearanceExpectedCustomizeData.Height;

        var expectedCustomize = localRealizedAppearanceExpectedCustomizeData;
        var expectedBytes = (byte*)&expectedCustomize;
        var actualBytes = (byte*)&human->Customize;
        uint customizeDiffByteMask = 0;
        var customizeDiffByteCount = 0;
        for (var i = 0; i < sizeof(CustomizeData); i++)
        {
            if (expectedBytes[i] == actualBytes[i])
                continue;

            customizeDiffByteMask |= 1u << i;
            customizeDiffByteCount++;
        }

        EquipmentModelId* equipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(human, equipment);
        var equipmentFingerprint = FingerprintNativeBytes(equipment, 10 * sizeof(EquipmentModelId));
        var equipmentMatch = string.Equals(equipmentFingerprint, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);
        var fullSlotMatches = 0;
        for (var slot = 0; slot < 10; slot++)
        {
            if (equipment[slot].Value == localRealizedAppearanceExpectedEquipmentSlots[slot].Value)
                fullSlotMatches++;
        }

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] NATIVE_HEIGHT_VERIFY viewGeneration={viewGeneration} " +
            $"targetGlobalObjectIndex={targetGlobalObjectIndex} success={customizeMatch && equipmentMatch} " +
            $"field=Height offset=0x03 customize={actualCustomize} expectedCustomize={localRealizedAppearanceExpectedCustomize} customizeMatch={customizeMatch} heightMatch={heightMatch} " +
            $"customizeDiffByteMask=0x{customizeDiffByteMask:X8} customizeDiffByteCount={customizeDiffByteCount} " +
            $"equipment={equipmentFingerprint} expectedEquipment={localRealizedAppearanceExpectedEquipment} equipmentMatch={equipmentMatch} fullSlotMatches={fullSlotMatches}/10 " +
            $"slotNeedsUpdate=0x{human->SlotNeedsUpdateBitfield:X8} drawObject=0x{(nint)characterBase:X} nativeHeightIssued={localNativeCustomizeHeightIssued} " +
            "phase=PostNativeHeightRender valuesLogged=False.");
    }

    public void VerifyRealizedAppearanceAfterRender(int viewGeneration, Character* ownedCharacter)
    {
        if (!localRealizedAppearanceVerifyPending || ownedCharacter == null)
            return;

        if (localRealizedAppearanceVerifyViewGeneration != viewGeneration)
        {
            localRealizedAppearanceVerifyPending = false;
            return;
        }

        var targetCharacterBase = ownedCharacter->GameObject.GetCharacterBase();
        if (targetCharacterBase == null)
            return;

        localRealizedAppearanceVerifyPending = false;

        if (targetCharacterBase->GetModelType() != CharacterBase.ModelType.Human)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [LocalAppearance] REALIZED_VERIFY viewGeneration={viewGeneration} " +
                $"targetGlobalObjectIndex={unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex)} success=False code=TargetNotHuman " +
                $"targetModelType={targetCharacterBase->GetModelType()}. No target Human fields were modified by this verifier.");
            return;
        }

        var targetHuman = (Human*)targetCharacterBase;
        EquipmentModelId* targetEquipment = stackalloc EquipmentModelId[10];
        FillRealizedHumanEquipment(targetHuman, targetEquipment);

        var actualCustomize = FingerprintNativeBytes(&targetHuman->Customize, sizeof(CustomizeData));
        var actualEquipment = FingerprintNativeBytes(targetEquipment, 10 * sizeof(EquipmentModelId));
        var customizeMatch = string.Equals(actualCustomize, localRealizedAppearanceExpectedCustomize, StringComparison.Ordinal);
        var equipmentMatch = string.Equals(actualEquipment, localRealizedAppearanceExpectedEquipment, StringComparison.Ordinal);

        var expectedCustomize = localRealizedAppearanceExpectedCustomizeData;
        var expectedCustomizeBytes = (byte*)&expectedCustomize;
        var actualCustomizeBytes = (byte*)&targetHuman->Customize;
        uint customizeDiffByteMask = 0;
        var customizeDiffByteCount = 0;
        for (var i = 0; i < sizeof(CustomizeData); i++)
        {
            if (expectedCustomizeBytes[i] == actualCustomizeBytes[i])
                continue;

            customizeDiffByteMask |= 1u << i;
            customizeDiffByteCount++;
        }

        var fullSlotMatches = 0;
        var idMismatches = 0;
        var variantMismatches = 0;
        var stain0Mismatches = 0;
        var stain1Mismatches = 0;

        for (var slot = 0; slot < 10; slot++)
        {
            var expected = localRealizedAppearanceExpectedEquipmentSlots[slot];
            var actual = targetEquipment[slot];
            var idMatch = actual.Id == expected.Id;
            var variantMatch = actual.Variant == expected.Variant;
            var stain0Match = actual.Stain0 == expected.Stain0;
            var stain1Match = actual.Stain1 == expected.Stain1;
            var fullMatch = actual.Value == expected.Value;

            if (fullMatch) fullSlotMatches++;
            if (!idMatch) idMismatches++;
            if (!variantMatch) variantMismatches++;
            if (!stain0Match) stain0Mismatches++;
            if (!stain1Match) stain1Mismatches++;

            if (!fullMatch)
            {
                Plugin.Log.Warning(
                    $"[GposeCast] [LocalAppearance] EQUIPMENT_SLOT_MISMATCH viewGeneration={viewGeneration} " +
                    $"targetGlobalObjectIndex={unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex)} slot={GetEquipmentSlotName(slot)} " +
                    $"idMatch={idMatch} variantMatch={variantMatch} stain0Match={stain0Match} stain1Match={stain1Match} " +
                    "phase=PostFirstRender readOnly=True valuesLogged=False.");
            }
        }

        if (equipmentMatch && fullSlotMatches == 10 && !localNativeEquipmentRealizePending &&
            customizeDiffByteMask == (1u << 3) && customizeDiffByteCount == 1)
        {
            localNativeCustomizeHeightPending = true;
            localNativeCustomizeHeightViewGeneration = viewGeneration;
            localNativeCustomizeHeightIssued = false;
            localNativeCustomizeHeightVerifyPending = false;
        }

        Plugin.Log.Information(
            $"[GposeCast] [LocalAppearance] REALIZED_VERIFY viewGeneration={viewGeneration} " +
            $"targetGlobalObjectIndex={unchecked((int)(uint)ownedCharacter->GameObject.ObjectIndex)} success={customizeMatch && equipmentMatch} " +
            $"targetCustomize={actualCustomize} expectedCustomize={localRealizedAppearanceExpectedCustomize} customizeMatch={customizeMatch} " +
            $"customizeDiffByteMask=0x{customizeDiffByteMask:X8} customizeDiffByteCount={customizeDiffByteCount} " +
            $"targetEquipment={actualEquipment} expectedEquipment={localRealizedAppearanceExpectedEquipment} equipmentMatch={equipmentMatch} " +
            $"fullSlotMatches={fullSlotMatches}/10 idMismatches={idMismatches} variantMismatches={variantMismatches} " +
            $"stain0Mismatches={stain0Mismatches} stain1Mismatches={stain1Mismatches} createdRestoreApplied={localCreatedEquipmentRestoreApplied} heightOnlyPending={localNativeCustomizeHeightPending} " +
            "phase=PostFirstRender verifierReadOnly=True valuesLogged=False.");
    }

    private static string GetEquipmentSlotName(int slot)
        => slot switch
        {
            0 => "Head",
            1 => "Top",
            2 => "Arms",
            3 => "Legs",
            4 => "Feet",
            5 => "Ear",
            6 => "Neck",
            7 => "Wrist",
            8 => "RFinger",
            9 => "LFinger",
            _ => $"Slot{slot}",
        };

    private static void FillRealizedHumanEquipment(Human* human, EquipmentModelId* equipment)
    {
        equipment[0] = human->Head;
        equipment[1] = human->Top;
        equipment[2] = human->Arms;
        equipment[3] = human->Legs;
        equipment[4] = human->Feet;
        equipment[5] = human->Ear;
        equipment[6] = human->Neck;
        equipment[7] = human->Wrist;
        equipment[8] = human->RFinger;
        equipment[9] = human->LFinger;
    }

    private static string FingerprintNativeBytes(void* address, int length)
    {
        if (address == null || length <= 0)
            return "<none>";

        var hash = SHA256.HashData(new ReadOnlySpan<byte>(address, length));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }


    public void Reset()
    {
        localRealizedAppearancePending = false;
        localRealizedAppearanceViewGeneration = -1;
        localRealizedAppearanceSourceAddress = nint.Zero;
        localRealizedAppearanceSourceGlobalObjectIndex = -1;
        localRealizedAppearanceTargetGlobalObjectIndex = -1;
        localRealizedAppearanceReason = string.Empty;
        localRealizedAppearanceStatusAuthoritative = false;
        localRealizedAppearanceVerifyPending = false;
        localRealizedAppearanceVerifyViewGeneration = -1;
        localRealizedAppearanceExpectedCustomize = string.Empty;
        localRealizedAppearanceExpectedEquipment = string.Empty;
        localRealizedAppearanceExpectedCustomizeData = default;
        Array.Clear(localRealizedAppearanceExpectedEquipmentSlots, 0, localRealizedAppearanceExpectedEquipmentSlots.Length);
        localCreatedEquipmentRestoreApplied = false;
        localNativeEquipmentRealizePending = false;
        localNativeEquipmentRealizeViewGeneration = -1;
        localNativeEquipmentRealizeSlotMask = 0;
        localNativeEquipmentRealizeIssued = false;
        localNativeEquipmentRealizeVerifyPending = false;
        localNativeCustomizeHeightPending = false;
        localNativeCustomizeHeightViewGeneration = -1;
        localNativeCustomizeHeightIssued = false;
        localNativeCustomizeHeightVerifyPending = false;
        Status = "pending";
        StatusIsAuthoritative = false;
    }
}
