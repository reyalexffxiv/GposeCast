using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using StructsObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Common.Math;
using GposeCast.Models;
using GposeCast.Integrations.Ktisis;
using GposeCast.Sources;
using GposeCast.Structs;

namespace GposeCast.Services;

/// <summary>
/// Spawns an overworld player into the GPose actor table so Brio/Ktisis can see it.
/// </summary>
/// <remarks>
/// This follows the same broad strategy observed in KtisisPyon: allocate a
/// GPoseActorEvent, replace the finalize vtable slot to mark the import as a
/// temporary local GPose actor, dispatch the event, then wait for the expected object
/// table slot to become valid.
/// </remarks>
public sealed class GposeImportService : IDisposable
{
    private const ushort SpawnStart = 201;
    private const ushort SpawnEnd = 439;
    private const int VfSize = 9;
    private const int ImportTimeoutMilliseconds = 10000;

    private readonly IClientState clientState;
    private readonly IObjectTable objectTable;
    private readonly IFramework framework;
    private readonly ActorScannerService actorScanner;
    private readonly KtisisRefreshClient ktisisRefresh;
    private readonly ImportProvenanceRegistry importProvenance;
    private readonly object importLock = new();

    private CancellationTokenSource? activeImportCancellationSource;
    private string? activeImportCancellationReason;
    private volatile bool importInProgress;
    private long activeImportEventSequence;

    private unsafe nint* hookVfTable;
    private unsafe nint* eventVfTable;
    private nint finalizeOriginalPointer;
    private bool initialized;

    private static FinalizeDelegate? finalizeHookDelegate;
    private static FinalizeDelegate? finalizeOriginal;
    private static readonly ConcurrentDictionary<nint, long> NativeEventSequences = new();
    private static long nextNativeEventSequence;

#pragma warning disable CS0649 // Dalamud signature scanner assigns these fields at runtime.
    [Signature("48 8D 05 ?? ?? ?? ?? ?? ?? ?? 33 C0 0F 11 42 ?? 0F 11 42 ?? 0F 11 42 ?? 0F 11 42 ?? 0F 11 82 ?? ?? ?? ?? 4C 89 82", ScanType = ScanType.StaticAddress)]
    private unsafe nint* eventVfTableSig = null;

    [Signature("80 61 0C FC 48 8D 05 ?? ?? ?? ?? 4C 8B C9")]
    private GPoseActorEventCtorDelegate? gPoseActorEventCtor;

    [Signature("48 89 5C 24 ?? 48 89 54 24 ?? 57 48 83 EC 20 48 8B 02")]
    private DispatchEventDelegate? dispatchEvent;
#pragma warning restore CS0649

    /// <summary>Latest user-facing import status for the compact header.</summary>
    public string LastImportStatus { get; private set; } = "No import attempted yet.";

    /// <summary>True while one GPose import request is running.</summary>
    public bool IsImportInProgress => importInProgress;

    /// <summary>Raised when an import completes and the spawned GPose actor is found.</summary>
    public event Action<ActorEntry, bool>? ImportCompleted;

    /// <summary>Creates and initializes the import service.</summary>
    public GposeImportService(IClientState clientState, IObjectTable objectTable, IFramework framework, ActorScannerService actorScanner, KtisisRefreshClient ktisisRefresh, ImportProvenanceRegistry importProvenance)
    {
        this.clientState = clientState;
        this.objectTable = objectTable;
        this.framework = framework;
        this.actorScanner = actorScanner;
        this.ktisisRefresh = ktisisRefresh;
        this.importProvenance = importProvenance;

        TryInitializeSpawner();
    }

    /// <summary>Returns true when the actor can currently be imported into GPose.</summary>
    public bool CanImport(ActorEntry actor)
    {
        return clientState.IsGPosing
            && initialized
            && actor.IsOverworldActor
            && actor.IsPlayerCharacter
            && !actor.IsLocalPlayer
            && actor.Address != nint.Zero;
    }

    /// <summary>
    /// Starts an asynchronous GPose import for an overworld actor.
    /// </summary>
    public bool ImportOverworldActor(ActorEntry actor, bool addToPickedAfterImport = false)
    {
        if (!clientState.IsGPosing)
        {
            LastImportStatus = "Import refused: enter GPose first.";
            return false;
        }

        if (!initialized)
        {
            LastImportStatus = "Import refused: actor spawner is not initialized. Check /xllog for signature errors.";
            return false;
        }

        CancellationTokenSource cancellationSource;
        lock (importLock)
        {
            if (importInProgress)
            {
                LastImportStatus = "Import refused: another import is already running.";
                return false;
            }

            cancellationSource = new CancellationTokenSource(ImportTimeoutMilliseconds);
            activeImportCancellationSource = cancellationSource;
            activeImportCancellationReason = null;
            importInProgress = true;
        }

        var live = actorScanner.FindAnyCurrent(actor.Key, actor.Name, actor.ObjectKind) ?? actor;
        if (!CanImport(live))
        {
            FinishImport(cancellationSource);
            LastImportStatus = $"Cannot import {actor.DisplayName}: actor must be a loaded world player while in GPose.";
            Plugin.Log.Warning($"Gpose Cast: {LastImportStatus}");
            return false;
        }

        LastImportStatus = $"Requested GPose import for {live.DisplayName}...";
        _ = ImportOverworldActorAsync(live, addToPickedAfterImport, cancellationSource);
        return true;
    }

    /// <summary>Cancels a pending import if one is running.</summary>
    public void CancelPendingImport(string reason)
    {
        CancellationTokenSource? source;
        lock (importLock)
        {
            if (!importInProgress || activeImportCancellationSource is null)
                return;

            activeImportCancellationReason = reason;
            source = activeImportCancellationSource;
        }

        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The import completed at the same time as the cancel request. Nothing to do.
        }
    }

    /// <summary>Runs the import flow and marshals UI-facing updates back to the framework thread.</summary>
    private async Task ImportOverworldActorAsync(ActorEntry live, bool addToPickedAfterImport, CancellationTokenSource cancellationSource)
    {
        try
        {
            var importedActor = await CreateActorAsync(live, cancellationSource.Token);

            await framework.RunOnFrameworkThread(() =>
            {
                cancellationSource.Token.ThrowIfCancellationRequested();
                ktisisRefresh.RefreshActorList();

                var finalActor = actorScanner.FindByAddress(importedActor.Address) ?? importedActor;
                importProvenance.Record(finalActor, live);
                ImportCompleted?.Invoke(finalActor, addToPickedAfterImport);

                LastImportStatus = $"Imported {finalActor.DisplayName} into GPose at index {finalActor.Key.ObjectIndex}.";
                Plugin.Log.Information($"Gpose Cast: {LastImportStatus}");
            });
        }
        catch (OperationCanceledException)
        {
            var sequence = Interlocked.Read(ref activeImportEventSequence);
            var explicitReason = GetImportCancellationReason();
            var reason = explicitReason ?? (clientState.IsGPosing ? "request cancelled." : "GPose ended.");
            Plugin.Log.Information(
                $"[GposeCast] [ImportLifetime] MANAGED_CANCELLED sequence={sequence} explicitReason=\"{explicitReason ?? "<none>"}\" isGPosing={clientState.IsGPosing} nativeTrackedEvents={NativeEventSequences.Count}.");
            LastImportStatus = $"Import cancelled: {reason}";
            Plugin.Log.Information($"Gpose Cast: {LastImportStatus}");
        }
        catch (Exception ex)
        {
            var sequence = Interlocked.Read(ref activeImportEventSequence);
            Plugin.Log.Warning(
                $"[GposeCast] [ImportLifetime] MANAGED_FAILED sequence={sequence} exceptionType={ex.GetType().Name} nativeTrackedEvents={NativeEventSequences.Count}.");
            LastImportStatus = $"Import failed for {live.DisplayName}: {ex.Message}";
            Plugin.Log.Error(ex, $"Gpose Cast: failed to import {live.DisplayName} to GPose.");
        }
        finally
        {
            FinishImport(cancellationSource);
        }
    }

    /// <summary>Initializes signatures and creates a copied vtable with a custom finalize hook.</summary>
    private unsafe void TryInitializeSpawner()
    {
        try
        {
            Plugin.GameInteropProvider.InitializeFromAttributes(this);

            eventVfTable = eventVfTableSig;
            if (eventVfTable == null)
                throw new InvalidOperationException("GPoseActorEvent vtable signature was not found.");
            if (gPoseActorEventCtor == null)
                throw new InvalidOperationException("GPoseActorEvent constructor signature was not found.");
            if (dispatchEvent == null)
                throw new InvalidOperationException("Event dispatch signature was not found.");

            var copiedVTable = (nint*)Marshal.AllocHGlobal(sizeof(nint) * VfSize);
            for (var i = 0; i < VfSize; i++)
            {
                var original = eventVfTable[i];
                if (i == 2)
                {
                    finalizeOriginalPointer = original;
                    finalizeOriginal = Marshal.GetDelegateForFunctionPointer<FinalizeDelegate>(original);
                    finalizeHookDelegate ??= FinalizeHook;
                    copiedVTable[i] = Marshal.GetFunctionPointerForDelegate(finalizeHookDelegate);
                }
                else
                {
                    copiedVTable[i] = original;
                }
            }

            hookVfTable = copiedVTable;
            Plugin.Log.Information(
                $"[GposeCast] [ImportLifetime] VTABLE_ALLOCATED address=0x{(nint)hookVfTable:X} slots={VfSize} finalizeSlot=2.");
            initialized = true;
            LastImportStatus = "GPose import spawner initialized.";
            Plugin.Log.Information("Gpose Cast: GPose import spawner initialized.");
        }
        catch (Exception ex)
        {
            initialized = false;
            LastImportStatus = $"Import unavailable: {ex.Message}";
            Plugin.Log.Error(ex, "Gpose Cast: failed to initialize GPose import spawner.");
        }
    }

    /// <summary>Formats the source actor used for a GPose spawn event.</summary>
    private static string FormatSpawnSourceDebug(ActorEntry source)
    {
        var parent = string.IsNullOrWhiteSpace(source.ParentName)
            ? "<none>"
            : source.ParentName;
        var parentIndex = source.ParentKey is { } parentKey
            ? parentKey.ObjectIndex.ToString()
            : "<none>";

        return $"{source.DisplayName} [Kind={source.ObjectKind}, SubKind=0x{source.SubKind:X2}, Index={source.Key.ObjectIndex}, GameObjectId=0x{source.Key.GameObjectId:X}, EntityId=0x{source.Key.EntityId:X8}, Parent=\"{parent}\", ParentIndex={parentIndex}, Address=0x{source.Address:X}]";
    }

    /// <summary>Dispatches the event and waits for the expected GPose slot to become valid.</summary>
    private async Task<ActorEntry> CreateActorAsync(ActorEntry original, CancellationToken cancellationToken)
    {
        var pending = await framework.RunOnFrameworkThread(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!clientState.IsGPosing)
                throw new OperationCanceledException("GPose ended before import dispatch.", cancellationToken);

            // Re-resolve immediately before touching native state. The row that the user
            // clicked may have been rebuilt or unloaded between UI draw and dispatch.
            var live = actorScanner.FindAnyCurrent(original.Key, original.Name, original.ObjectKind);
            if (live is null || !CanImport(live))
                throw new InvalidOperationException($"Source actor '{original.DisplayName}' is no longer a loaded supported player actor.");

            if (!TryDispatch(live, out var spawnIndex, out var eventSequence))
                throw new InvalidOperationException($"GPose object table is full. The GPose import range uses slots {SpawnStart}-{SpawnEnd}.");

            Interlocked.Exchange(ref activeImportEventSequence, eventSequence);
            return new PendingImport(spawnIndex, nint.Zero, live.Name, live.DisplayName, eventSequence, RequireNameMatch: true, RequireDrawObject: true);
        });

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var imported = await framework.RunOnFrameworkThread(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!clientState.IsGPosing)
                    throw new OperationCanceledException("GPose ended while waiting for import.", cancellationToken);

                return TryGetSpawnedActor(pending);
            });

            if (imported is not null)
            {
                Plugin.Log.Information(
                    $"[GposeCast] [ImportLifetime] MANAGED_ACTOR_OBSERVED sequence={pending.EventSequence} objectIndex={imported.Key.ObjectIndex} address=0x{imported.Address:X}.");
                return imported;
            }

            await Task.Delay(25, cancellationToken);
        }
    }

    /// <summary>Finds the next free GPose actor slot and dispatches the spawn event.</summary>
    private bool TryDispatch(ActorEntry original, out uint index, out long eventSequence)
    {
        index = CalculateNextIndex();
        eventSequence = 0;
        if (index == ushort.MaxValue)
            return false;

        Plugin.Log.Information($"Gpose Cast: dispatching GPose Player spawn, expecting slot {index}. Source={FormatSpawnSourceDebug(original)}. Method=GPoseActorEvent.");
        eventSequence = DispatchSpawn(original);
        return true;
    }

    /// <summary>Allocates and dispatches the native GPose actor event.</summary>
    private unsafe long DispatchSpawn(ActorEntry original)
    {
        var player = (Character*)original.Address;
        if (player == null || !player->GameObject.IsCharacter())
            throw new InvalidOperationException($"Original actor '{original.DisplayName}' ({original.Key.ObjectIndex}) is invalid.");

        return DispatchSpawn(player);
    }

    /// <summary>Allocates and dispatches the native GPose actor event from a validated Character pointer.</summary>
    private unsafe long DispatchSpawn(Character* player)
    {
        if (hookVfTable == null || gPoseActorEventCtor == null || dispatchEvent == null)
            throw new InvalidOperationException("Actor spawner is not initialized.");

        if (player == null || !player->GameObject.IsCharacter())
            throw new InvalidOperationException("GPoseActorEvent source Character is invalid.");

        var defaultSpace = IMemorySpace.GetDefaultSpace();
        if (defaultSpace == null)
            throw new InvalidOperationException("FFXIV default memory space is unavailable.");

        var task = defaultSpace->Malloc<GPoseActorEvent>();
        if (task == null)
            throw new InvalidOperationException("Failed to allocate GPoseActorEvent.");

        // Parameters mirror the Ktisis spawn path used by the native GPose actor event.
        gPoseActorEventCtor(task, player, &player->GameObject.Position, 64U, 30, 0, 4294934523U, true);
        task->VTable = hookVfTable;

        var eventFramework = EventFramework.Instance();
        if (eventFramework == null)
            throw new InvalidOperationException("EventFramework is null.");

        // The native event handler is reached through the established EventFramework offset. Reject
        // non-canonical pointers before dispatch so patch-day signature drift fails closed.
        var eventFrameworkAddress = (nint)eventFramework;
        var handler = eventFrameworkAddress + 432 + 152;
        if (!IsPlausibleUserPointer(eventFrameworkAddress) || !IsPlausibleUserPointer(handler))
            throw new InvalidOperationException(
                $"Resolved GPose event handler pointer is not plausible: framework=0x{eventFrameworkAddress:X}, handler=0x{handler:X}.");

        var eventSequence = Interlocked.Increment(ref nextNativeEventSequence);
        NativeEventSequences[(nint)task] = eventSequence;

        Plugin.Log.Information(
            $"[GposeCast] [ImportLifetime] DISPATCH_ENTER sequence={eventSequence} event=0x{(nint)task:X} vtable=0x{(nint)hookVfTable:X} handler=0x{handler:X}.");

        try
        {
            dispatchEvent(handler, task);
        }
        catch
        {
            Plugin.Log.Warning(
                $"[GposeCast] [ImportLifetime] DISPATCH_THROW sequence={eventSequence} event=0x{(nint)task:X} nativeTrackedEvents={NativeEventSequences.Count}.");
            throw;
        }

        Plugin.Log.Information(
            $"[GposeCast] [ImportLifetime] DISPATCH_RETURN sequence={eventSequence} event=0x{(nint)task:X} nativeTrackedEvents={NativeEventSequences.Count}.");

        return eventSequence;
    }

    private static bool IsPlausibleUserPointer(nint address)
    {
        var value = unchecked((ulong)address);
        return value >= 0x10000UL && value < 0x0000800000000000UL;
    }

    /// <summary>Returns the spawned GPose actor only after the expected slot/address contains a matching player actor.</summary>
    private ActorEntry? TryGetSpawnedActor(PendingImport pending)
    {
        ActorEntry? entry = null;

        if (pending.Address != nint.Zero)
            entry = actorScanner.FindByAddress(pending.Address);

        if (entry is null)
        {
            var spawned = objectTable[(int)pending.ObjectIndex];
            entry = actorScanner.FromGameObject(spawned);
        }

        if (entry is null || entry.Address == nint.Zero)
            return null;

        if (!entry.IsGposeActor || !entry.IsPlayerCharacter)
            return null;

        if (pending.RequireNameMatch && !NamesMatch(pending.SourceName, entry.Name))
        {
            Plugin.Log.Warning($"Gpose Cast: GPose slot {pending.ObjectIndex} filled by unexpected actor '{entry.DisplayName}', waiting for '{pending.SourceName}'.");
            return null;
        }

        if (pending.RequireDrawObject)
        {
            TryEnableDrawIfReady(entry.Address);
            TryEnableCompanionDrawIfReady(entry.Address);

            if (!HasNativeDrawObject(entry))
                return null;
        }

        return entry.WithDisplayAlias(pending.DisplayAlias);
    }

    /// <summary>Best-effort check that a GPose clone has a draw object, so hiding the world actor will not make the shot vanish.</summary>
    private unsafe static bool HasNativeDrawObject(ActorEntry entry)
    {
        if (entry.Address == nint.Zero)
            return false;

        try
        {
            return *(nint*)((byte*)entry.Address + 0x100) != nint.Zero;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Best-effort mirror of Brio's DrawWhenReady: when the native object reports ready, enable drawing.</summary>
    private unsafe static bool TryEnableDrawIfReady(nint address)
    {
        if (address == nint.Zero)
            return false;

        try
        {
            var native = (StructsObject*)address;
            if (native == null)
                return false;

            if (!native->IsReadyToDraw())
                return false;

            native->EnableDraw();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Best-effort draw wake-up for a companion attached to the imported actor.</summary>
    private unsafe void TryEnableCompanionDrawIfReady(nint ownerAddress)
    {
        if (ownerAddress == nint.Zero)
            return;

        try
        {
            var owner = (Character*)ownerAddress;
            if (owner == null || owner->ChildObject == null)
                return;

            var companionAddress = (nint)owner->ChildObject;
            CreateObjectReferenceForSideEffects(companionAddress);
            TryEnableDrawIfReady(companionAddress);
        }
        catch (Exception ex)
        {
            Plugin.Log.Verbose(ex, "Gpose Cast: companion EnableDraw wake-up was unavailable or failed.");
        }
    }

    /// <summary>Creates a Dalamud object wrapper if the current object-table implementation exposes that helper.</summary>
    private void CreateObjectReferenceForSideEffects(nint address)
    {
        if (address == nint.Zero)
            return;

        try
        {
            var method = objectTable.GetType().GetMethod("CreateObjectReference", new[] { typeof(nint) });
            method?.Invoke(objectTable, new object[] { address });
        }
        catch (Exception ex)
        {
            Plugin.Log.Verbose(ex, "Gpose Cast: CreateObjectReference side-effect call was unavailable or failed.");
        }
    }

    /// <summary>Returns true when the spawned actor still appears to be the requested source actor.</summary>
    private static bool NamesMatch(string expectedName, string liveName)
    {
        return string.IsNullOrWhiteSpace(expectedName)
            || string.IsNullOrWhiteSpace(liveName)
            || string.Equals(expectedName, liveName, StringComparison.Ordinal);
    }

    /// <summary>Finds the first free GPose slot in the KtisisPyon spawn range.</summary>
    private ushort CalculateNextIndex()
    {
        for (ushort i = SpawnStart; i <= SpawnEnd; i++)
        {
            if (objectTable[i] == null)
                return i;
        }

        return ushort.MaxValue;
    }

    /// <summary>Marks an import as finished and clears the single-import guard.</summary>
    private void FinishImport(CancellationTokenSource cancellationSource)
    {
        var sequence = Interlocked.Read(ref activeImportEventSequence);
        var clearedActiveImport = false;

        lock (importLock)
        {
            if (ReferenceEquals(activeImportCancellationSource, cancellationSource))
            {
                activeImportCancellationSource = null;
                activeImportCancellationReason = null;
                importInProgress = false;
                Interlocked.Exchange(ref activeImportEventSequence, 0);
                clearedActiveImport = true;
            }
        }

        Plugin.Log.Information(
            $"[GposeCast] [ImportLifetime] FINISH_IMPORT sequence={sequence} clearedActiveImport={clearedActiveImport} nativeTrackedEvents={NativeEventSequences.Count}.");

        cancellationSource.Dispose();
    }

    /// <summary>Returns the current cancellation reason, if the active import was cancelled externally.</summary>
    private string? GetImportCancellationReason()
    {
        lock (importLock)
            return activeImportCancellationReason;
    }

    /// <summary>Small identity snapshot for an import request that has been dispatched.</summary>
    private readonly record struct PendingImport(uint ObjectIndex, nint Address, string SourceName, string DisplayAlias, long EventSequence, bool RequireNameMatch, bool RequireDrawObject);


    /// <summary>Marks the spawned actor as a local temporary GPose entity before finalization.</summary>
    private static unsafe void FinalizeHook(GPoseActorEvent* self, nint a2, nint a3)
    {
        var eventAddress = (nint)self;
        NativeEventSequences.TryGetValue(eventAddress, out var eventSequence);

        Plugin.Log.Information(
            $"[GposeCast] [ImportLifetime] FINALIZE_ENTER sequence={eventSequence} event=0x{eventAddress:X} character=0x{(nint)self->Character:X} nativeTrackedEvents={NativeEventSequences.Count}.");

        try
        {
            if (self->Character != null)
                self->EntityId = unchecked((ulong)-536870912L);

            finalizeOriginal?.Invoke(self, a2, a3);
        }
        finally
        {
            NativeEventSequences.TryRemove(eventAddress, out _);
            Plugin.Log.Information(
                $"[GposeCast] [ImportLifetime] FINALIZE_RETURN sequence={eventSequence} event=0x{eventAddress:X} nativeTrackedEvents={NativeEventSequences.Count}.");
        }
    }

    /// <summary>Frees the copied vtable allocated during initialization.</summary>
    public unsafe void Dispose()
    {
        var sequence = Interlocked.Read(ref activeImportEventSequence);
        Plugin.Log.Information(
            $"[GposeCast] [ImportLifetime] DISPOSE_STATE phase=before-cancel managedImportInProgress={importInProgress} activeManagedSequence={sequence} nativeTrackedEvents={NativeEventSequences.Count} vtable=0x{(nint)hookVfTable:X}.");

        CancelPendingImport("plugin unloading.");

        var managedImportActive = importInProgress;
        var nativeTrackedEvents = NativeEventSequences.Count;

        // Managed readiness can finish before the native GPoseActorEvent finalizes. If unload
        // overlaps either lifetime, remove the managed callback from the copied vtable and
        // leave the tiny allocation alive for any native event that still references it.
        if (hookVfTable != null && (managedImportActive || nativeTrackedEvents > 0))
        {
            var vtableAddress = (nint)hookVfTable;
            hookVfTable[2] = finalizeOriginalPointer;
            Thread.MemoryBarrier();

            NativeEventSequences.Clear();
            hookVfTable = null;

            Plugin.Log.Warning(
                $"[GposeCast] [ImportLifetime] DISPOSE_DECISION action=retire-vtable managedImportInProgress={managedImportActive} activeManagedSequence={Interlocked.Read(ref activeImportEventSequence)} nativeTrackedEvents={nativeTrackedEvents} vtable=0x{vtableAddress:X} finalizeSlotRestored=True retainedBytes={sizeof(nint) * VfSize}.");
            Plugin.Log.Warning(
                "Gpose Cast: retired the import vtable during unload while import/native event lifetime was still active. The finalize slot was restored to the original native function and the copied table is intentionally left allocated.");
            return;
        }

        if (hookVfTable != null)
        {
            var vtableAddress = (nint)hookVfTable;
            Plugin.Log.Information(
                $"[GposeCast] [ImportLifetime] DISPOSE_DECISION action=free-vtable managedImportInProgress=False nativeTrackedEvents=0 vtable=0x{vtableAddress:X}.");
            Marshal.FreeHGlobal(vtableAddress);
            hookVfTable = null;
            Plugin.Log.Information(
                $"[GposeCast] [ImportLifetime] VTABLE_FREED address=0x{vtableAddress:X} nativeTrackedEvents=0.");
        }
    }

    private unsafe delegate nint GPoseActorEventCtorDelegate(GPoseActorEvent* self, Character* target, Vector3* position, uint a4, int a5, int a6, uint a7, bool a8);
    private unsafe delegate nint DispatchEventDelegate(nint handler, GPoseActorEvent* task);
    private unsafe delegate void FinalizeDelegate(GPoseActorEvent* self, nint a2, nint a3);
}
