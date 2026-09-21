using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Dalamud.Plugin;
using Glamourer.Api.Enums;
using Glamourer.Api.IpcSubscribers;

namespace GposeCast.Services;

/// <summary>
/// Narrow optional Glamourer IPC boundary used by the private CharaView appearance pipeline.
/// </summary>
/// <remarks>
/// GPose Cast remains usable when Glamourer is not loaded. Capture is read-only. The sync/apply
/// path copies a serialized appearance state from the selected actor to a GPose Cast-owned private
/// preview actor only. The selected/source actor is never modified by this service.
/// </remarks>
public sealed class GlamourerIntegrationService
{
    private const string GlamourerInternalName = "Glamourer";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ApiVersion apiVersion;
    private readonly GetStateBase64 getStateBase64;
    private readonly ApplyState applyState;
    private readonly RevertState revertState;
    private readonly SetItem setItem;

    public GlamourerIntegrationService(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        apiVersion = new ApiVersion(pluginInterface);
        getStateBase64 = new GetStateBase64(pluginInterface);
        applyState = new ApplyState(pluginInterface);
        revertState = new RevertState(pluginInterface);
        setItem = new SetItem(pluginInterface);
    }

    public bool IsAvailable => pluginInterface.InstalledPlugins.Any(plugin =>
        plugin.IsLoaded && string.Equals(plugin.InternalName, GlamourerInternalName, StringComparison.Ordinal));

    public bool TryGetApiVersion(out (int Major, int Minor) version, out string error)
    {
        version = default;
        if (!IsAvailable)
        {
            error = "Glamourer is not loaded.";
            return false;
        }

        try
        {
            version = apiVersion.Invoke();
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Glamourer is loaded, but its API version could not be queried.";
            Plugin.Log.Verbose(ex, "Gpose Cast: Glamourer API-version query failed.");
            return false;
        }
    }

    public GlamourerStateSnapshot ReadState(int objectIndex, bool expectedFreshPrivateTarget = false)
    {
        if (!IsAvailable)
            return new GlamourerStateSnapshot(false, false, "Unavailable", 0, null, "Glamourer is not loaded.");

        try
        {
            var (result, state) = getStateBase64.Invoke(objectIndex);
            var success = result == GlamourerApiEc.Success;
            var hasState = !string.IsNullOrEmpty(state);
            var length = state?.Length ?? 0;
            var fingerprint = hasState ? ComputeFingerprint(state!) : null;

            return new GlamourerStateSnapshot(
                success,
                hasState,
                result.ToString(),
                length,
                fingerprint,
                success ? string.Empty : $"Glamourer returned {result}.");
        }
        catch (Exception ex)
        {
            if (expectedFreshPrivateTarget && IsExpectedFreshTargetCustomizationUnavailable(ex))
            {
                Plugin.Log.Debug(
                    $"[GposeCast] [Glamourer] FRESH_TARGET_UNREADABLE objectIndex={objectIndex} " +
                    "reason=InvalidInitialCustomization. The owned private preview target has not exposed a readable Glamourer state yet.");
                return new GlamourerStateSnapshot(
                    false,
                    false,
                    "TargetNotReady",
                    0,
                    null,
                    "Fresh private preview customization is not readable yet.");
            }

            Plugin.Log.Warning(ex, $"Gpose Cast: Glamourer GetStateBase64 failed for object index {objectIndex}.");
            return new GlamourerStateSnapshot(false, false, "Exception", 0, null, ex.GetType().Name);
        }
    }

    private static bool IsExpectedFreshTargetCustomizationUnavailable(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current.Message.StartsWith(
                    "Invalid customization requested for Unknown ",
                    StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Captures the complete serialized Glamourer state while the source actor is known-good.
    /// The raw payload is kept only in memory and is never written to logs; only its length and
    /// a short SHA-256 fingerprint are exposed for state comparison.
    /// </summary>
    public GlamourerCapturedState CaptureState(int objectIndex)
    {
        if (!IsAvailable)
            return new GlamourerCapturedState(false, "Unavailable", null, 0, null, "Glamourer is not loaded.");

        try
        {
            var (result, state) = getStateBase64.Invoke(objectIndex);
            if (result != GlamourerApiEc.Success || string.IsNullOrEmpty(state))
            {
                return new GlamourerCapturedState(
                    false,
                    result.ToString(),
                    null,
                    state?.Length ?? 0,
                    null,
                    result == GlamourerApiEc.Success
                        ? "The source actor did not expose a serialized Glamourer state."
                        : $"Glamourer returned {result} while reading the source actor.");
            }

            return new GlamourerCapturedState(
                true,
                result.ToString(),
                state,
                state.Length,
                ComputeFingerprint(state),
                string.Empty);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Gpose Cast: Glamourer state capture failed for object index {objectIndex}.");
            return new GlamourerCapturedState(false, "Exception", null, 0, null, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Applies a previously captured complete Glamourer appearance state to a private preview actor.
    /// Key 0 intentionally avoids taking or replacing provider locks on the target.
    /// </summary>
    public GlamourerStateSyncResult ApplyCapturedState(GlamourerCapturedState captured, int targetObjectIndex)
    {
        if (!IsAvailable)
            return new GlamourerStateSyncResult(false, "Unavailable", captured.StateFingerprint, null, "Glamourer is not loaded.");

        var serializedState = captured.SerializedState;
        if (!captured.Success || string.IsNullOrEmpty(serializedState))
            return new GlamourerStateSyncResult(false, captured.ResultCode, captured.StateFingerprint, null, captured.Error);

        try
        {
            var applyResult = applyState.Invoke(serializedState, targetObjectIndex, 0u);
            if (applyResult != GlamourerApiEc.Success)
            {
                return new GlamourerStateSyncResult(
                    false,
                    applyResult.ToString(),
                    captured.StateFingerprint,
                    null,
                    $"Glamourer returned {applyResult} while applying the captured state to the private preview.");
            }

            // ApplyState can schedule a native redraw after IPC returns. The immediate state query is
            // only confirms that the state was accepted; CharaViewPreviewService still waits for the resulting
            // DrawObject generation to settle before rendering or posing it.
            var (targetResult, targetState) = getStateBase64.Invoke(targetObjectIndex);
            var targetFingerprint = targetResult == GlamourerApiEc.Success && !string.IsNullOrEmpty(targetState)
                ? ComputeFingerprint(targetState)
                : null;

            return new GlamourerStateSyncResult(
                true,
                applyResult.ToString(),
                captured.StateFingerprint,
                targetFingerprint,
                string.Empty);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Gpose Cast: captured Glamourer state apply failed for object {targetObjectIndex}.");
            return new GlamourerStateSyncResult(false, "Exception", captured.StateFingerprint, null, ex.GetType().Name);
        }
    }

    /// <summary>
    /// Reverts the private preview actor to its game/default state through Glamourer's maintained
    /// public RevertState IPC. Key 0 never unlocks or bypasses a provider-owned state.
    /// </summary>
    public GlamourerStateRevertResult RevertTargetState(int targetObjectIndex)
    {
        if (!IsAvailable)
            return new GlamourerStateRevertResult(false, "Unavailable", null, null, "Glamourer is not loaded.");

        var before = ReadState(targetObjectIndex);

        try
        {
            var result = revertState.Invoke(targetObjectIndex, 0u);
            var after = ReadState(targetObjectIndex);

            return new GlamourerStateRevertResult(
                result == GlamourerApiEc.Success,
                result.ToString(),
                before.StateFingerprint,
                after.StateFingerprint,
                result == GlamourerApiEc.Success
                    ? string.Empty
                    : $"Glamourer returned {result} while reverting the private preview state.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Gpose Cast: Glamourer RevertState failed for private preview object {targetObjectIndex}.");
            return new GlamourerStateRevertResult(
                false,
                "Exception",
                before.StateFingerprint,
                null,
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// Copies the selected world actor's complete serialized Glamourer appearance state to the
    /// private CharaView actor only.
    /// </summary>
    public GlamourerStateSyncResult SyncState(int sourceObjectIndex, int targetObjectIndex)
    {
        var captured = CaptureState(sourceObjectIndex);
        if (!captured.Success)
            return new GlamourerStateSyncResult(false, captured.ResultCode, captured.StateFingerprint, null, captured.Error);

        return ApplyCapturedState(captured, targetObjectIndex);
    }

    /// <summary>
    /// Realizes one observed armor/accessory model on GPose Cast's private preview actor
    /// through Glamourer's maintained SetItem IPC. This never reads the source actor's protected
    /// Glamourer state and never acquires a lock on the target.
    /// </summary>
    /// <remarks>
    /// Glamourer's item API accepts a CustomItemId as a raw ulong. For an observed armor model,
    /// GPose Cast only needs the primary model id and variant; Glamourer's own ResolveItem path
    /// identifies the appropriate equipment type from the API slot. Stains are supplied separately.
    /// A zero primary id is passed as item id 0, which Glamourer resolves to the slot's Nothing item.
    /// </remarks>
    public GlamourerObservedItemApplyResult ApplyObservedItem(
        int targetObjectIndex,
        ApiEquipSlot slot,
        ushort primaryModelId,
        byte variant,
        byte stain0,
        byte stain1)
    {
        if (!IsAvailable)
            return new GlamourerObservedItemApplyResult(
                false, "Unavailable", 0, "Glamourer is not loaded.");

        // Penumbra.GameData CustomItemId layout:
        // bits 0..15   primary model id
        // bits 32..39  variant
        // bit 48       custom-model flag
        //
        // The FullEquipType bits are intentionally left zero here. Glamourer's SetItem resolver
        // re-identifies custom armor from the supplied ApiEquipSlot + primary id + variant before
        // changing the target state, so GPose Cast does not need to duplicate Penumbra.GameData's
        // FullEquipType enum or depend on its implementation assembly.
        const ulong customModelFlag = 1UL << 48;
        var customItemId = primaryModelId == 0
            ? 0UL
            : (ulong)primaryModelId | ((ulong)variant << 32) | customModelFlag;

        try
        {
            IReadOnlyList<byte> stains = new List<byte> { stain0, stain1 };
            var result = setItem.Invoke(
                targetObjectIndex,
                slot,
                customItemId,
                stains,
                0u,
                ApplyFlag.Once);

            return new GlamourerObservedItemApplyResult(
                result == GlamourerApiEc.Success,
                result.ToString(),
                customItemId,
                result == GlamourerApiEc.Success
                    ? string.Empty
                    : $"Glamourer returned {result} while applying observed {slot} model to the private preview actor.");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(
                ex,
                $"Gpose Cast: Glamourer SetItem failed for private preview object {targetObjectIndex}, slot {slot}.");
            return new GlamourerObservedItemApplyResult(
                false,
                "Exception",
                customItemId,
                ex.GetType().Name);
        }
    }

    private static string ComputeFingerprint(string state)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(state));
        // Enough to compare two states without dumping a user's serialized
        // appearance payload into /xllog.
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }
}


public readonly record struct GlamourerCapturedState(
    bool Success,
    string ResultCode,
    string? SerializedState,
    int StateLength,
    string? StateFingerprint,
    string Error);

public readonly record struct GlamourerStateSyncResult(
    bool Success,
    string ResultCode,
    string? SourceFingerprint,
    string? TargetFingerprint,
    string Error);

public readonly record struct GlamourerObservedItemApplyResult(
    bool Success,
    string ResultCode,
    ulong CustomItemId,
    string Error);

public readonly record struct GlamourerStateRevertResult(
    bool Success,
    string ResultCode,
    string? BeforeFingerprint,
    string? AfterFingerprint,
    string Error);

public readonly record struct GlamourerStateSnapshot(
    bool Success,
    bool HasState,
    string ResultCode,
    int StateLength,
    string? StateFingerprint,
    string Error);
