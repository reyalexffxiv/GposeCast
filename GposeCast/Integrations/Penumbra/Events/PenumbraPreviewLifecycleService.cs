using System;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace GposeCast.Integrations.Penumbra.Events;

/// <summary>
/// Tracks the private preview's Penumbra character-base creation boundary. The callback is used by
/// the local appearance path to restore equipment that native Human construction can replace.
/// </summary>
public sealed unsafe class PenumbraPreviewLifecycleService : IDisposable
{
    private const int PreviewGlobalObjectIndex = 447;

    private readonly EventSubscriber<nint, Guid, nint, nint, nint> creatingCharacterBaseSubscriber;
    private readonly EventSubscriber<nint, Guid, nint> createdCharacterBaseSubscriber;

    private bool previewActive;
    private bool disposed;
    private int viewGeneration;
    private bool localCreationBoundaryArmed;
    private int localCreationBoundaryViewGeneration = -1;
    private int localCreationBoundaryTargetGlobalObjectIndex = -1;
    private bool localCreatedCharacterBasePending;

    public event Action<int, int, nint>? LocalCreatedCharacterBaseReady;

    public PenumbraPreviewLifecycleService(IDalamudPluginInterface pluginInterface)
    {
        // Constructed before the native preview owner, so these callbacks are registered before any
        // standalone CharaView Initialize call.
        creatingCharacterBaseSubscriber = CreatingCharacterBase.Subscriber(pluginInterface, OnCreatingCharacterBase);
        createdCharacterBaseSubscriber = CreatedCharacterBase.Subscriber(pluginInterface, OnCreatedCharacterBase);
    }

    public void BeginPreviewCreation(int generation)
    {
        ResetState();
        previewActive = true;
        viewGeneration = generation;
    }

    public void ArmLocalAppearanceCreationBoundary(int generation, int targetGlobalObjectIndex)
    {
        if (!previewActive || generation != viewGeneration || targetGlobalObjectIndex != PreviewGlobalObjectIndex)
            return;

        localCreationBoundaryArmed = true;
        localCreationBoundaryViewGeneration = generation;
        localCreationBoundaryTargetGlobalObjectIndex = targetGlobalObjectIndex;
    }

    public void CancelPreviewCreation(string reason)
    {
        _ = reason;
        ResetState();
    }

    public void CompletePreview(string reason)
    {
        _ = reason;
        ResetState();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        ResetState();
        creatingCharacterBaseSubscriber.Dispose();
        createdCharacterBaseSubscriber.Dispose();
        disposed = true;
    }

    private void OnCreatingCharacterBase(nint gameObjectAddress, Guid collectionId, nint modelId, nint customize, nint equipData)
    {
        _ = collectionId;
        _ = modelId;
        _ = customize;
        _ = equipData;

        if (!IsCurrentPreviewObject(gameObjectAddress, out var globalIndex))
            return;

        if (!localCreationBoundaryArmed ||
            localCreationBoundaryViewGeneration != viewGeneration ||
            localCreationBoundaryTargetGlobalObjectIndex != globalIndex)
            return;

        localCreationBoundaryArmed = false;
        if (customize == nint.Zero || equipData == nint.Zero)
            return;

        localCreatedCharacterBasePending = true;
    }

    private void OnCreatedCharacterBase(nint gameObjectAddress, Guid collectionId, nint drawObjectAddress)
    {
        _ = collectionId;

        if (!IsCurrentPreviewObject(gameObjectAddress, out var globalIndex) ||
            !localCreatedCharacterBasePending ||
            localCreationBoundaryViewGeneration != viewGeneration ||
            localCreationBoundaryTargetGlobalObjectIndex != globalIndex)
            return;

        localCreatedCharacterBasePending = false;

        try
        {
            LocalCreatedCharacterBaseReady?.Invoke(viewGeneration, globalIndex, drawObjectAddress);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[GposeCast] [LocalAppearance] CreatedCharacterBase callback failed.");
        }
    }

    private bool IsCurrentPreviewObject(nint gameObjectAddress, out int globalIndex)
    {
        if (!previewActive)
        {
            globalIndex = -1;
            return false;
        }

        globalIndex = TryGetGlobalObjectIndex(gameObjectAddress);
        return globalIndex == PreviewGlobalObjectIndex;
    }

    private static int TryGetGlobalObjectIndex(nint gameObjectAddress)
    {
        if (gameObjectAddress == nint.Zero)
            return -1;

        try
        {
            return unchecked((int)(uint)((GameObject*)gameObjectAddress)->ObjectIndex);
        }
        catch
        {
            return -1;
        }
    }

    private void ResetState()
    {
        previewActive = false;
        viewGeneration = 0;
        localCreationBoundaryArmed = false;
        localCreationBoundaryViewGeneration = -1;
        localCreationBoundaryTargetGlobalObjectIndex = -1;
        localCreatedCharacterBasePending = false;
    }
}
