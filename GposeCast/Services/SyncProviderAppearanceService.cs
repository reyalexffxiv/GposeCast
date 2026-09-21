using System;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using GposeCast.Integrations.CustomizePlus;
using GposeCast.Integrations.SyncProviders;
using GposeCast.Models;
using GposeCast.Sources;

namespace GposeCast.Services;

/// <summary>
/// Acquires provider-backed appearance state for the private preview and applies the trusted
/// Customize+ payload when the source association satisfies the existing direct/fork gates.
/// </summary>
public sealed class SyncProviderAppearanceService
{
    private readonly PlayerSyncAppearanceAcquisitionService appearanceAcquisition;
    private readonly CustomizePlusPreviewApplicationService customizePlusApplication;

    internal SyncProviderAppearanceService(
        PlayerSyncAppearanceAcquisitionService appearanceAcquisition,
        CustomizePlusPreviewApplicationService customizePlusApplication)
    {
        this.appearanceAcquisition = appearanceAcquisition;
        this.customizePlusApplication = customizePlusApplication;
    }

    public SyncProviderGlamourerCapture CapturePlayerSyncGlamourerState(
        nint actorAddress,
        string actorName,
        int objectIndex,
        long viewGeneration)
    {
        var source = appearanceAcquisition.AcquireHandledSource(actorAddress, actorName);
        if (!source.Success)
            return SyncProviderGlamourerCapture.Fail(source.Code, source.Error);

        if (!IsDirectAssociationEligible(source.Association))
        {
            return SyncProviderGlamourerCapture.Fail(
                "DirectAssociationNotEligible",
                "PlayerSync handled the source address, but the selected pair did not satisfy the strict direct-source association gate " +
                $"(exactAddressMatched={source.Association.ExactAddressMatched}, " +
                $"nameOnlyFallback={source.Association.NameOnlyFallback}, " +
                $"conflictingNonzeroAddress={source.Association.ConflictingNonzeroAddress}, " +
                $"enumerationCompleted={source.Association.EnumerationCompleted}, " +
                $"enumerationFailed={source.Association.EnumerationFailed}).");
        }

        TryApplyCustomizePlus(
            source,
            viewGeneration,
            actorName,
            objectIndex,
            actorAddress,
            sourceContext: "handled-capture",
            handledAddressMatched: true,
            sameCharacterDataAsCapture: true,
            trustedGposeForkCharacterData: false);

        var glamourerSelection = appearanceAcquisition.AcquireGlamourerState(source, requireSemanticPlayer: false);
        return BuildGlamourerCapture(glamourerSelection);
    }

    /// <summary>
    /// Resolves a native GPose actor through exactly one same-name live overworld actor, then
    /// acquires PlayerSync state only through that live actor's exact handled address.
    /// </summary>
    public SyncProviderGlamourerCapture CapturePlayerSyncGlamourerStateForGposeFork(
        NativeForkAssociationEvidence forkEvidence,
        long viewGeneration)
    {
        var gposeActor = forkEvidence.GposeActor;
        if (!gposeActor.IsGposeActor || !gposeActor.IsPlayerCharacter || gposeActor.Address == nint.Zero)
            return SyncProviderGlamourerCapture.Fail("ForkSourceInvalid", "The selected source is not a usable GPose player actor.");

        var worldCandidates = forkEvidence.ExactNameOverworldCandidates
            .Where(candidate => candidate.IsOverworldActor &&
                                candidate.IsPlayerCharacter &&
                                candidate.Address != nint.Zero &&
                                string.Equals(candidate.Name, gposeActor.Name, StringComparison.Ordinal))
            .ToList();

        if (worldCandidates.Count != 1)
        {
            return SyncProviderGlamourerCapture.Fail(
                "ForkWorldCandidateNotUnique",
                $"Expected exactly one live overworld player with the selected GPose actor name, found {worldCandidates.Count}.");
        }

        var worldActor = worldCandidates[0];
        var source = appearanceAcquisition.AcquireForkWorldSource(worldActor, gposeActor.Name);
        if (!source.Success)
            return SyncProviderGlamourerCapture.Fail(source.Code, source.Error);

        TryApplyCustomizePlus(
            source,
            viewGeneration,
            gposeActor.Name,
            worldActor.Key.ObjectIndex,
            worldActor.Address,
            sourceContext: "gpose-fork-world",
            handledAddressMatched: true,
            sameCharacterDataAsCapture: false,
            trustedGposeForkCharacterData: true);

        var glamourerSelection = appearanceAcquisition.AcquireGlamourerState(source, requireSemanticPlayer: true);
        return BuildGlamourerCapture(glamourerSelection);
    }

    private void TryApplyCustomizePlus(
        PlayerSyncAppearanceSource source,
        long viewGeneration,
        string actorName,
        int objectIndex,
        nint actorAddress,
        string sourceContext,
        bool handledAddressMatched,
        bool sameCharacterDataAsCapture,
        bool trustedGposeForkCharacterData)
    {
        try
        {
            var selection = appearanceAcquisition.AcquireCustomizePlusPlayerPayload(source);
            if (!selection.SemanticSuccess || selection.PlayerPayload is null)
                return;

            customizePlusApplication.TryApply(new CustomizePlusPreviewApplicationRequest(
                selection.PlayerPayload,
                viewGeneration,
                actorName,
                objectIndex,
                actorAddress,
                source.Association,
                sourceContext,
                handledAddressMatched,
                sameCharacterDataAsCapture,
                trustedGposeForkCharacterData));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(
                ex,
                $"[GposeCast] [CustomizePlus] Failed to acquire/apply provider state for actor=\"{Sanitize(actorName)}\" " +
                $"objectIndex={objectIndex} sourceContext={sourceContext}. The Glamourer path will continue independently.");
        }
    }

    private static bool IsDirectAssociationEligible(ProviderAssociationEvidence association)
    {
        // The direct Glamourer path must meet the same pair-association evidence threshold as
        // direct Customize+ mutation. Native GPose forks intentionally use their separate exact-world-address gate.
        return association.ExactAddressMatched &&
               !association.NameOnlyFallback &&
               !association.ConflictingNonzeroAddress &&
               association.EnumerationCompleted &&
               !association.EnumerationFailed;
    }

    private static SyncProviderGlamourerCapture BuildGlamourerCapture(PlayerSyncGlamourerSelection selection)
    {
        if (!selection.Success)
        {
            return SyncProviderGlamourerCapture.Fail(
                selection.Code,
                selection.Error,
                selection.CandidateCount,
                selection.ContainerType);
        }

        var fingerprint = ComputeFingerprint(selection.State);
        return new SyncProviderGlamourerCapture(
            true,
            "Success",
            selection.State,
            selection.State.Length,
            fingerprint,
            selection.CandidateCount,
            selection.ContainerType,
            string.Empty);
    }

    private static string ComputeFingerprint(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }

    private static string Sanitize(string? text)
        => (text ?? string.Empty).Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');
}

public readonly record struct SyncProviderGlamourerCapture(
    bool Success,
    string ResultCode,
    string? SerializedState,
    int StateLength,
    string? StateFingerprint,
    int CandidateCount,
    string ContainerType,
    string Error)
{
    public static SyncProviderGlamourerCapture Fail(
        string code,
        string error,
        int candidateCount = 0,
        string containerType = "")
        => new(false, code, null, 0, null, candidateCount, containerType, error);
}
