using System;
using System.Text;
using System.Text.Json;
using GposeCast.Integrations.CustomizePlus;
using GposeCast.Sources;

namespace GposeCast.Services;

public sealed class CustomizePlusPreviewApplicationService
{
    private const ushort PrivatePreviewObjectIndex = 447;

    private readonly CustomizePlusClient customizePlus;

    private Guid? ownedTemporaryProfileId;
    private long ownedViewGeneration = -1;
    private long applyAttemptedViewGeneration = -1;

    internal CustomizePlusPreviewApplicationService(CustomizePlusClient customizePlus)
    {
        this.customizePlus = customizePlus;
    }

    internal void TryApply(CustomizePlusPreviewApplicationRequest request)
    {
        var handledCaptureEligible =
            string.Equals(request.SourceContext, "handled-capture", StringComparison.Ordinal) &&
            request.HandledAddressMatched &&
            request.Association.ExactAddressMatched &&
            !request.Association.NameOnlyFallback &&
            !request.Association.ConflictingNonzeroAddress &&
            request.Association.EnumerationCompleted &&
            !request.Association.EnumerationFailed &&
            request.SameCharacterDataAsProviderCapture;

        var gposeForkEligible =
            request.TrustedGposeForkCharacterData &&
            string.Equals(request.SourceContext, "gpose-fork-world", StringComparison.Ordinal) &&
            request.HandledAddressMatched &&
            request.Association.ExactAddressMatched &&
            !request.Association.NameOnlyFallback &&
            !request.Association.EnumerationFailed;

        if (!handledCaptureEligible && !gposeForkEligible)
        {
            Plugin.Log.Information(
                $"[GposeCast] [CustomizePlus] APPLY_SKIPPED viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
                $"sourceObjectIndex={request.ObjectIndex} sourceAddress=0x{request.ActorAddress:X} reason=SourceAssociationNotEligible " +
                $"sourceContext={Sanitize(request.SourceContext)} handledAddressMatched={request.HandledAddressMatched} " +
                $"exactAddressMatched={request.Association.ExactAddressMatched} nameOnlyFallback={request.Association.NameOnlyFallback} " +
                $"conflictingNonzeroAddress={request.Association.ConflictingNonzeroAddress} associationEnumerationCompleted={request.Association.EnumerationCompleted} " +
                $"sameCharacterDataAsProviderCapture={request.SameCharacterDataAsProviderCapture} trustedGposeForkCharacterData={request.TrustedGposeForkCharacterData}. " +
                "No Customize+ mutation was attempted.");
            return;
        }

        if (applyAttemptedViewGeneration == request.ViewGeneration)
            return;

        // Mark before any mutation-capable IPC so an exception cannot create a repeated setter loop.
        applyAttemptedViewGeneration = request.ViewGeneration;

        // A failed cleanup keeps ownership. Never allow a second GPose Cast profile to coexist with it.
        if (ownedTemporaryProfileId.HasValue)
        {
            ReleaseOwnedProfile("stale-before-r12c0-apply");
            if (ownedTemporaryProfileId.HasValue)
            {
                Plugin.Log.Warning(
                    $"[GposeCast] [CustomizePlus] APPLY_SKIPPED viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
                    "reason=OwnedProfileCleanupPending. A previous GPose Cast temporary profile could not be retired safely.");
                return;
            }
        }

        if (!customizePlus.TryValidateApiForMutation(out var apiVersion, out var apiError))
        {
            Plugin.Log.Information(
                $"[GposeCast] [CustomizePlus] APPLY_SKIPPED viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
                $"reason=ApiGateFailed api={Sanitize(apiVersion)} errorType={Sanitize(apiError)}. No Customize+ mutation was attempted.");
            return;
        }

        if (!TryDecodePlayerSyncPayload(
                request.PlayerPayload,
                out var profileJson,
                out var decodedByteCount,
                out var decodedJsonLength,
                out var boneCount,
                out var decodeError))
        {
            Plugin.Log.Information(
                $"[GposeCast] [CustomizePlus] DECODE_GATE viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
                $"sourceObjectIndex={request.ObjectIndex} sourceAddress=0x{request.ActorAddress:X} success=False encodedLength={request.PlayerPayload.Length} " +
                $"decodedByteCount={decodedByteCount} decodedJsonLength={decodedJsonLength} boneCount={boneCount} " +
                $"error={Sanitize(decodeError)}. No decoded JSON or bone names are logged.");
            return;
        }

        Plugin.Log.Information(
            $"[GposeCast] [CustomizePlus] DECODE_GATE viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
            $"sourceObjectIndex={request.ObjectIndex} sourceAddress=0x{request.ActorAddress:X} success=True encodedLength={request.PlayerPayload.Length} " +
            $"decodedByteCount={decodedByteCount} decodedJsonLength={decodedJsonLength} boneCount={boneCount} " +
            "format=PlayerSyncBase64Utf8IpcCharacterProfile. No decoded JSON or bone names are logged.");

        if (!customizePlus.TryInspectPrivateTarget(PrivatePreviewObjectIndex, out var target, out var targetError))
        {
            Plugin.Log.Information(
                $"[GposeCast] [CustomizePlus] APPLY_SKIPPED viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
                $"reason=TargetInspectionFailed error={Sanitize(targetError)}. No Customize+ mutation was attempted.");
            return;
        }

        var targetEligible =
            target.IdentifierValid &&
            string.Equals(target.IdentifierType, "Special", StringComparison.Ordinal) &&
            string.Equals(target.SpecialActor, "Card8", StringComparison.Ordinal) &&
            target.ResolvedIdentifierValid &&
            string.Equals(target.ResolvedIdentifierType, "Special", StringComparison.Ordinal) &&
            string.Equals(target.ResolvedSpecialActor, "Card8", StringComparison.Ordinal) &&
            !target.ResolutionChangedIdentity &&
            target.IdentifierGroupObjectCount == 1;

        Plugin.Log.Information(
            $"[GposeCast] [CustomizePlus] TARGET_GATE viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
            $"targetGlobalObjectIndex={PrivatePreviewObjectIndex} success={targetEligible} identifierType={Sanitize(target.IdentifierType)} " +
            $"specialActor={Sanitize(target.SpecialActor)} identifierValid={target.IdentifierValid} " +
            $"resolvedIdentifierType={Sanitize(target.ResolvedIdentifierType)} resolvedSpecialActor={Sanitize(target.ResolvedSpecialActor)} " +
            $"resolvedIdentifierValid={target.ResolvedIdentifierValid} resolutionChangedIdentity={target.ResolutionChangedIdentity} " +
            $"identifierGroupObjectCount={target.IdentifierGroupObjectCount} temporaryProfileCount={target.TemporaryProfileIds.Count}. " +
            "The target must remain an isolated Special/Card8 identity before any mutation.");

        if (!targetEligible)
            return;

        if (target.TemporaryProfileIds.Count != 0)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [CustomizePlus] APPLY_SKIPPED viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
                $"reason=ForeignTemporaryProfileCollision targetGlobalObjectIndex={PrivatePreviewObjectIndex} " +
                $"temporaryProfileCount={target.TemporaryProfileIds.Count}. GPose Cast will not replace an existing Customize+ temporary profile.");
            return;
        }

        var setResult = customizePlus.SetTemporaryProfile(PrivatePreviewObjectIndex, profileJson);
        var returnedProfileId = setResult.ProfileId;
        var setterSucceeded = setResult.InvokeSuccess &&
                              setResult.ResultCode == 0 &&
                              returnedProfileId.HasValue &&
                              returnedProfileId.Value != Guid.Empty;

        if (setterSucceeded)
        {
            // Publish the exact token before verification so any later failure can still clean it safely.
            ownedTemporaryProfileId = returnedProfileId;
            ownedViewGeneration = request.ViewGeneration;
        }

        var verifySucceeded = false;
        var verifyOwnedGuidMatch = false;
        var verifyTemporaryProfileCount = -1;
        var verifyError = string.Empty;

        if (customizePlus.TryInspectPrivateTarget(PrivatePreviewObjectIndex, out var after, out var afterError))
        {
            verifyTemporaryProfileCount = after.TemporaryProfileIds.Count;
            verifyOwnedGuidMatch =
                returnedProfileId.HasValue &&
                after.TemporaryProfileIds.Count == 1 &&
                after.TemporaryProfileIds[0] == returnedProfileId.Value;
            verifySucceeded =
                setterSucceeded &&
                after.IdentifierGroupObjectCount == 1 &&
                !after.ResolutionChangedIdentity &&
                verifyOwnedGuidMatch;
        }
        else
        {
            verifyError = afterError;
        }

        Plugin.Log.Information(
            $"[GposeCast] [CustomizePlus] APPLY_RESULT viewGeneration={request.ViewGeneration} actor=\"{Sanitize(request.ActorName)}\" " +
            $"sourceObjectIndex={request.ObjectIndex} targetGlobalObjectIndex={PrivatePreviewObjectIndex} invokeSuccess={setResult.InvokeSuccess} resultCode={setResult.ResultCode} " +
            $"returnedOwnershipGuidPresent={returnedProfileId.HasValue && returnedProfileId.Value != Guid.Empty} " +
            $"setterSucceeded={setterSucceeded} verifySucceeded={verifySucceeded} verifyOwnedGuidMatch={verifyOwnedGuidMatch} " +
            $"verifyTemporaryProfileCount={verifyTemporaryProfileCount} errorType={Sanitize(setResult.ErrorType)} verifyError={Sanitize(verifyError)}. " +
            "The temporary profile is source-derived, in-memory only, and owned by its returned GUID.");

        if (!verifySucceeded && ownedTemporaryProfileId.HasValue)
            ReleaseOwnedProfile("r12c0-post-apply-verification-failed");
    }

    public void ReleaseOwnedProfile(string reason)
    {
        if (ownedTemporaryProfileId is not Guid profileId || profileId == Guid.Empty)
            return;

        var deleteResult = customizePlus.DeleteTemporaryProfileByUniqueId(profileId);
        var ownershipReleased =
            deleteResult.InvokeSuccess &&
            (deleteResult.ResultCode == 0 || deleteResult.ResultCode == 1 || deleteResult.ResultCode == 3);

        Plugin.Log.Information(
            $"[GposeCast] [CustomizePlus] CLEANUP_RESULT reason={Sanitize(reason)} targetGlobalObjectIndex={PrivatePreviewObjectIndex} " +
            $"ownedViewGeneration={ownedViewGeneration} invokeSuccess={deleteResult.InvokeSuccess} resultCode={deleteResult.ResultCode} " +
            $"ownershipReleased={ownershipReleased} errorType={Sanitize(deleteResult.ErrorType)} cleanupMode=DeleteTemporaryProfileByUniqueId. " +
            "Only the GPose Cast-owned temporary profile GUID is addressed; DeleteTemporaryProfileOnCharacter is never used.");

        if (!ownershipReleased)
            return;

        ownedTemporaryProfileId = null;
        ownedViewGeneration = -1;
    }

    private static bool TryDecodePlayerSyncPayload(
        string encodedPayload,
        out string profileJson,
        out int decodedByteCount,
        out int decodedJsonLength,
        out int boneCount,
        out string error)
    {
        profileJson = string.Empty;
        decodedByteCount = -1;
        decodedJsonLength = -1;
        boneCount = -1;
        error = string.Empty;

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(encodedPayload);
            decodedByteCount = bytes.Length;
        }
        catch (Exception ex)
        {
            error = $"Base64:{ex.GetType().Name}";
            return false;
        }

        try
        {
            profileJson = new UTF8Encoding(false, true).GetString(bytes);
            decodedJsonLength = profileJson.Length;
        }
        catch (Exception ex)
        {
            error = $"Utf8:{ex.GetType().Name}";
            profileJson = string.Empty;
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(profileJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "JsonRootNotObject";
                profileJson = string.Empty;
                return false;
            }

            if (!document.RootElement.TryGetProperty("Bones", out var bones) || bones.ValueKind != JsonValueKind.Object)
            {
                error = "BonesMissingOrNotObject";
                profileJson = string.Empty;
                return false;
            }

            boneCount = 0;
            foreach (var bone in bones.EnumerateObject())
            {
                boneCount++;
                if (bone.Value.ValueKind != JsonValueKind.Object)
                {
                    error = "BoneValueNotObject";
                    profileJson = string.Empty;
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Json:{ex.GetType().Name}";
            profileJson = string.Empty;
            return false;
        }
    }

    private static string Sanitize(string? text)
        => (text ?? string.Empty).Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');
}

internal readonly record struct CustomizePlusPreviewApplicationRequest(
    string PlayerPayload,
    long ViewGeneration,
    string ActorName,
    int ObjectIndex,
    nint ActorAddress,
    ProviderAssociationEvidence Association,
    string SourceContext,
    bool HandledAddressMatched,
    bool SameCharacterDataAsProviderCapture,
    bool TrustedGposeForkCharacterData);
