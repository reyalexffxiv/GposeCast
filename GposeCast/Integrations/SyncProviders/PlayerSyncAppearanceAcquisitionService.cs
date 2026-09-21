using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GposeCast.Models;
using GposeCast.Sources;

namespace GposeCast.Integrations.SyncProviders;

internal sealed class PlayerSyncAppearanceAcquisitionService
{
    private readonly SyncProviderClient syncProviders;

    public PlayerSyncAppearanceAcquisitionService(SyncProviderClient syncProviders)
    {
        this.syncProviders = syncProviders;
    }

    public PlayerSyncAppearanceSource AcquireHandledSource(nint actorAddress, string actorName)
    {
        var provider = syncProviders.PlayerSync;

        if (actorAddress == nint.Zero)
            return PlayerSyncAppearanceSource.Fail("InvalidActor", "The appearance-source address was null.");

        if (!syncProviders.TryGetHandledAddresses(provider, out var handledAddresses, out var handledError))
            return PlayerSyncAppearanceSource.Fail("HandledAddressesFailed", handledError);

        if (!handledAddresses.Contains(actorAddress))
            return PlayerSyncAppearanceSource.Fail("ActorNotHandled", "PlayerSync does not currently report the source actor as handled.");

        if (!TryResolveProvider(provider, out _, out var pairManager, out var resolutionCode, out var resolutionError))
            return PlayerSyncAppearanceSource.Fail(resolutionCode, resolutionError);

        if (!TryFindMatchingPairForCapture(
                provider, pairManager, actorAddress, actorName,
                out var pairObject, out _, out var association, out var pairError))
        {
            return PlayerSyncAppearanceSource.Fail("PairNotFound", pairError);
        }

        var characterData = GetMemberValue(pairObject, "LastReceivedCharacterData");
        if (characterData is null)
        {
            var handler = GetPairHandler(pairObject);
            if (handler is not null)
            {
                characterData = GetMemberValue(handler, "LastReceivedCharacterData");
            }
        }

        if (characterData is null)
        {
            return PlayerSyncAppearanceSource.Fail(
                "CharacterDataNull",
                "Matching PlayerSync pair was found but LastReceivedCharacterData was null.");
        }

        return PlayerSyncAppearanceSource.SuccessResult(characterData, association);
    }

    public PlayerSyncAppearanceSource AcquireForkWorldSource(ActorEntry worldActor, string actorName)
    {
        var provider = syncProviders.PlayerSync;

        if (worldActor.Address == nint.Zero)
            return PlayerSyncAppearanceSource.Fail("InvalidActor", "The live overworld actor address was null.");

        if (!syncProviders.TryGetHandledAddresses(provider, out var handledAddresses, out var handledError))
            return PlayerSyncAppearanceSource.Fail("HandledAddressesFailed", handledError);

        if (!handledAddresses.Contains(worldActor.Address))
            return PlayerSyncAppearanceSource.Fail(
                "ActorNotHandled",
                "PlayerSync does not currently report the uniquely resolved live overworld actor as handled.");

        if (!TryResolveProvider(provider, out _, out var pairManager, out var resolutionCode, out var resolutionError))
            return PlayerSyncAppearanceSource.Fail(resolutionCode, resolutionError);

        if (!TryFindPairByExactAddress(
                provider, pairManager, worldActor.Address,
                out var pairObject, out _, out var pairAddress, out var handlerAddress, out var pairError))
        {
            return PlayerSyncAppearanceSource.Fail("ForkExactAddressPairNotFound", pairError);
        }

        var handler = GetPairHandler(pairObject);
        var pairNameMatch = string.Equals(ReadName(pairObject), actorName, StringComparison.Ordinal);
        var handlerNameMatch = handler is not null && string.Equals(ReadName(handler), actorName, StringComparison.Ordinal);
        if (!pairNameMatch && !handlerNameMatch)
        {
            return PlayerSyncAppearanceSource.Fail(
                "ForkPairNameMismatch",
                "The PlayerSync pair matched the live world address but did not match the selected actor name.");
        }

        var characterData = GetMemberValue(pairObject, "LastReceivedCharacterData");
        if (characterData is null && handler is not null)
        {
            characterData = GetMemberValue(handler, "LastReceivedCharacterData");
        }

        if (characterData is null)
        {
            return PlayerSyncAppearanceSource.Fail(
                "CharacterDataNull",
                "The exact-address PlayerSync pair was resolved but LastReceivedCharacterData was null.");
        }

        var association = new ProviderAssociationEvidence(
            ExactAddressMatched: true,
            NameOnlyFallback: false,
            ConflictingNonzeroAddress:
                (pairAddress != nint.Zero && pairAddress != worldActor.Address) ||
                (handlerAddress != nint.Zero && handlerAddress != worldActor.Address),
            ExactAddressCandidateCount: -1,
            PossibleNameCandidateCount: -1,
            ConflictingNameCandidateCount: -1,
            CandidatesExamined: 1,
            EnumerationCompleted: false,
            EnumerationTruncated: false,
            EnumerationFailed: false,
            EnumerationFailureType: string.Empty,
            PairAddress: pairAddress,
            HandlerAddress: handlerAddress);

        return PlayerSyncAppearanceSource.SuccessResult(characterData, association);
    }

    public PlayerSyncGlamourerSelection AcquireGlamourerState(
        PlayerSyncAppearanceSource source,
        bool requireSemanticPlayer)
    {
        if (!source.Success || source.CharacterData is null)
            return PlayerSyncGlamourerSelection.Fail("CharacterDataNull", "No acquired PlayerSync CharacterData was available.");

        var glamourerData = GetMemberValue(source.CharacterData, "GlamourerData");
        if (glamourerData is null)
            return PlayerSyncGlamourerSelection.Fail("GlamourerDataNull", "PlayerSync CharacterData did not expose GlamourerData.");

        var payloads = ExtractNonEmptyStringValues(glamourerData);
        var containerType = glamourerData.GetType().FullName ?? glamourerData.GetType().Name;
        string state;
        var matchingPlayerKeyCount = -1;

        if (requireSemanticPlayer)
        {
            if (!TryExtractEnumKeyedStringValue(glamourerData, "Player", out var playerState, out matchingPlayerKeyCount) ||
                matchingPlayerKeyCount != 1 || string.IsNullOrWhiteSpace(playerState))
            {
                return PlayerSyncGlamourerSelection.Fail(
                    payloads.Count == 0 ? "NoSerializedState" : "SemanticPlayerStateUnavailable",
                    payloads.Count == 0
                        ? "No non-empty GlamourerData state was available for the resolved live world actor."
                        : $"Exactly one non-empty ObjectKind.Player GlamourerData entry was required, matchingKeyCount={matchingPlayerKeyCount}.",
                    payloads.Count,
                    containerType);
            }

            state = playerState;
        }
        else if (payloads.Count == 1)
        {
            state = payloads[0];
        }
        else if (payloads.Count > 1)
        {
            if (TryExtractEnumKeyedStringValue(glamourerData, "Player", out var playerState, out matchingPlayerKeyCount) &&
                 matchingPlayerKeyCount == 1)
            {
                state = playerState;
            }
            else
            {
                return PlayerSyncGlamourerSelection.Fail(
                    "AmbiguousSerializedState",
                    $"Multiple non-empty GlamourerData values were present ({payloads.Count}), but exactly one ObjectKind.Player entry could not be selected safely.",
                    payloads.Count,
                    containerType);
            }
        }
        else
        {
            return PlayerSyncGlamourerSelection.Fail(
                payloads.Count == 0 ? "NoSerializedState" : "AmbiguousSerializedState",
                payloads.Count == 0
                    ? "No non-empty GlamourerData state was available for this source actor."
                    : $"Multiple non-empty GlamourerData values were present ({payloads.Count}), but exactly one ObjectKind.Player entry could not be selected safely.",
                payloads.Count,
                containerType);
        }

        return new PlayerSyncGlamourerSelection(
            true,
            "Success",
            string.Empty,
            state,
            payloads.Count,
            containerType);
    }

    public PlayerSyncCustomizePlusSelection AcquireCustomizePlusPlayerPayload(PlayerSyncAppearanceSource source)
    {
        if (!source.Success || source.CharacterData is null)
            return PlayerSyncCustomizePlusSelection.Fail("CharacterDataNull");

        var member = ReadMember(source.CharacterData, "CustomizePlusData");
        if (!member.Present)
            return PlayerSyncCustomizePlusSelection.Fail("MemberMissing");
        if (!member.Readable)
            return PlayerSyncCustomizePlusSelection.Fail("MemberUnreadable");
        if (member.Value is null)
            return PlayerSyncCustomizePlusSelection.Fail("MemberNull");

        var data = member.Value;
        if (data is not IDictionary && (data is not IEnumerable || data is string))
            return PlayerSyncCustomizePlusSelection.Fail("UnsupportedContainer");

        var entriesExamined = 0;
        var unreadableEntries = 0;
        var playerKeys = 0;
        var usablePlayerValues = 0;
        var playerNullValues = 0;
        var playerEmptyStrings = 0;
        var playerNonStrings = 0;
        string? selectedPlayerPayload = null;

        try
        {
            foreach (var entry in EnumerateKeyValues(data))
            {
                if (entriesExamined >= 256)
                    return PlayerSyncCustomizePlusSelection.Fail("EnumerationIncomplete");

                entriesExamined++;
                if (!entry.Readable)
                {
                    unreadableEntries++;
                    continue;
                }

                var playerKey = entry.Key is not null &&
                                entry.Key.GetType().IsEnum &&
                                string.Equals(
                                    Enum.GetName(entry.Key.GetType(), entry.Key),
                                    "Player",
                                    StringComparison.Ordinal);
                if (!playerKey)
                    continue;

                playerKeys++;
                switch (entry.Value)
                {
                    case null:
                        playerNullValues++;
                        break;
                    case string text when string.IsNullOrWhiteSpace(text):
                        playerEmptyStrings++;
                        break;
                    case string text:
                        usablePlayerValues++;
                        selectedPlayerPayload ??= text;
                        break;
                    default:
                        playerNonStrings++;
                        break;
                }
            }
        }
        catch
        {
            return PlayerSyncCustomizePlusSelection.Fail("EnumerationFailed");
        }

        if (unreadableEntries > 0)
            return PlayerSyncCustomizePlusSelection.Fail("EntryUnreadable");
        if (playerKeys == 0)
            return PlayerSyncCustomizePlusSelection.Fail("PlayerKeyMissing");
        if (playerKeys > 1)
            return PlayerSyncCustomizePlusSelection.Fail("PlayerKeyAmbiguous");
        if (usablePlayerValues == 1 && selectedPlayerPayload is not null)
            return PlayerSyncCustomizePlusSelection.Success(selectedPlayerPayload);
        if (playerNullValues > 0)
            return PlayerSyncCustomizePlusSelection.Fail("PlayerValueNull");
        if (playerEmptyStrings > 0)
            return PlayerSyncCustomizePlusSelection.Fail("PlayerValueEmpty");
        if (playerNonStrings > 0)
            return PlayerSyncCustomizePlusSelection.Fail("PlayerValueNonString");

        return PlayerSyncCustomizePlusSelection.Fail("PlayerValueUnsupported");
    }

    private bool TryResolveProvider(
        SyncProviderDefinition provider,
        out Assembly assembly,
        out object pairManager,
        out string code,
        out string error)
    {
        assembly = null!;
        pairManager = null!;
        code = string.Empty;
        error = string.Empty;

        if (!syncProviders.TryFindProviderAssembly(provider, out assembly, out _, out error))
        {
            code = "AssemblyNotFound";
            return false;
        }

        if (!syncProviders.TryFindPluginInstance(assembly, provider, out var pluginInstance, out error))
        {
            code = "PluginInstanceNotFound";
            return false;
        }

        if (!syncProviders.TryGetServiceProvider(pluginInstance, out var serviceProvider, out error))
        {
            code = "ServiceProviderNotFound";
            return false;
        }

        if (!syncProviders.TryGetPairManager(provider, assembly, serviceProvider, out pairManager, out _, out error))
        {
            code = "PairManagerNotFound";
            return false;
        }

        return true;
    }

    private static bool TryFindMatchingPairForCapture(
        SyncProviderDefinition provider,
        object pairManager,
        nint actorAddress,
        string actorName,
        out object pairObject,
        out string accessorUsed,
        out ProviderAssociationEvidence association,
        out string error)
    {
        const int maxCandidatesAfterSelection = 256;

        pairObject = null!;
        accessorUsed = string.Empty;
        association = default;
        error = string.Empty;

        foreach (var accessor in provider.PairAccessors)
        {
            var result = accessor == "_allClientPairs"
                ? GetMemberValue(pairManager, accessor)
                : InvokeNoArg(pairManager, accessor);
            if (result is null)
                continue;

            var finiteCollection = result as ICollection;
            var reportedCount = -1;
            var enumerateToCompletion = false;
            if (finiteCollection is not null)
            {
                try
                {
                    reportedCount = finiteCollection.Count;
                    enumerateToCompletion = true;
                }
                catch
                {
                    // If Count cannot be read reliably, retain the bounded-enumeration fail-closed path.
                }
            }

            object? selected = null;
            var selectedPairAddress = nint.Zero;
            var selectedHandlerAddress = nint.Zero;
            var selectedExactAddress = false;
            var selectedNameMatch = false;
            var selectedConflict = false;
            var exactAddressCandidates = 0;
            var nameCandidates = 0;
            var conflictingNameCandidates = 0;
            var examined = 0;
            var afterSelection = 0;
            var completed = true;
            var truncated = false;
            var failed = false;
            var failureType = string.Empty;

            try
            {
                foreach (var pair in EnumerateValues(result))
                {
                    examined++;
                    var handler = GetPairHandler(pair);
                    var pairAddress = ReadAddressShallow(pair);
                    var handlerAddress = handler is null ? nint.Zero : ReadAddressShallow(handler);
                    var exactAddress =
                        (pairAddress != nint.Zero && pairAddress == actorAddress) ||
                        (handlerAddress != nint.Zero && handlerAddress == actorAddress);
                    var nameMatch =
                        string.Equals(ReadName(pair), actorName, StringComparison.Ordinal) ||
                        (handler is not null && string.Equals(ReadName(handler), actorName, StringComparison.Ordinal));
                    var conflictingAddress =
                        (pairAddress != nint.Zero && pairAddress != actorAddress) ||
                        (handlerAddress != nint.Zero && handlerAddress != actorAddress);

                    if (exactAddress)
                        exactAddressCandidates++;
                    if (nameMatch)
                        nameCandidates++;
                    if (nameMatch && conflictingAddress && !exactAddress)
                        conflictingNameCandidates++;

                    if (selected is null && PairMatches(pair, actorAddress, actorName))
                    {
                        selected = pair;
                        selectedPairAddress = pairAddress;
                        selectedHandlerAddress = handlerAddress;
                        selectedExactAddress = exactAddress;
                        selectedNameMatch = nameMatch;
                        selectedConflict = conflictingAddress;
                    }

                    if (!enumerateToCompletion && selected is not null && ++afterSelection >= maxCandidatesAfterSelection)
                    {
                        completed = false;
                        truncated = true;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                completed = false;
                failed = true;
                failureType = ex.GetType().FullName ?? ex.GetType().Name;
            }

            if (selected is null)
            {
                if (failed)
                {
                    error = $"Pair enumeration failed before a match was resolved ({Sanitize(failureType)}).";
                    return false;
                }

                continue;
            }

            pairObject = selected;
            accessorUsed = accessor;
            association = new ProviderAssociationEvidence(
                selectedExactAddress,
                selectedNameMatch && !selectedExactAddress,
                selectedConflict,
                exactAddressCandidates,
                nameCandidates,
                conflictingNameCandidates,
                examined,
                completed,
                truncated,
                failed,
                failureType,
                selectedPairAddress,
                selectedHandlerAddress);

            Plugin.Log.Debug(
                $"[GposeCast] [ProviderAssociation] ENUMERATION_RESULT actor=\"{Sanitize(actorName)}\" " +
                $"accessor={Sanitize(accessor)} resultType={Sanitize(result.GetType().FullName ?? result.GetType().Name)} " +
                $"reportedCount={reportedCount} finiteCountTrusted={enumerateToCompletion} exactAddressCandidates={exactAddressCandidates} nameCandidates={nameCandidates} " +
                $"conflictingNameCandidates={conflictingNameCandidates} candidatesExamined={examined} " +
                $"enumerationCompleted={completed} enumerationTruncated={truncated} enumerationFailed={failed} " +
                $"failureType={Sanitize(failureType)} pairAddress=0x{selectedPairAddress:X} handlerAddress=0x{selectedHandlerAddress:X}.");
            return true;
        }

        error = "PairManager was resolved, but no pair matched the actor address or name through the supported accessor order.";
        return false;
    }

    private static bool TryFindPairByExactAddress(
        SyncProviderDefinition provider,
        object pairManager,
        nint actorAddress,
        out object pairObject,
        out string accessorUsed,
        out nint pairAddress,
        out nint handlerAddress,
        out string error)
    {
        pairObject = null!;
        accessorUsed = string.Empty;
        pairAddress = nint.Zero;
        handlerAddress = nint.Zero;
        error = string.Empty;

        if (actorAddress == nint.Zero)
        {
            error = "Exact-address lookup was given a null actor address.";
            return false;
        }

        foreach (var accessor in provider.PairAccessors)
        {
            object? result;
            try
            {
                result = accessor == "_allClientPairs"
                    ? GetMemberValue(pairManager, accessor)
                    : InvokeNoArg(pairManager, accessor);
            }
            catch (Exception ex)
            {
                error = $"Pair accessor {Sanitize(accessor)} failed ({Sanitize(ex.GetType().FullName ?? ex.GetType().Name)}).";
                return false;
            }

            if (result is null)
                continue;

            try
            {
                foreach (var pair in EnumerateValues(result))
                {
                    var handler = GetPairHandler(pair);
                    var candidatePairAddress = ReadAddressShallow(pair);
                    var candidateHandlerAddress = handler is null ? nint.Zero : ReadAddressShallow(handler);
                    if (candidatePairAddress != actorAddress && candidateHandlerAddress != actorAddress)
                        continue;

                    pairObject = pair;
                    accessorUsed = accessor;
                    pairAddress = candidatePairAddress;
                    handlerAddress = candidateHandlerAddress;
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = $"Exact-address pair enumeration failed ({Sanitize(ex.GetType().FullName ?? ex.GetType().Name)}).";
                return false;
            }
        }

        error = "No PlayerSync pair or handler matched the exact live overworld actor address.";
        return false;
    }

    private static bool PairMatches(object pair, nint actorAddress, string actorName)
    {
        var pairAddress = ReadAddress(pair);
        if (pairAddress != nint.Zero && pairAddress == actorAddress)
            return true;

        var name = ReadName(pair);
        return !string.IsNullOrWhiteSpace(name) && string.Equals(name, actorName, StringComparison.Ordinal);
    }

    private static nint ReadAddress(object value)
    {
        foreach (var member in new[] { "PlayerCharacter", "Address" })
        {
            var raw = GetMemberValue(value, member);
            if (raw is nint ptr)
                return ptr;
            if (raw is IntPtr iptr)
                return iptr;
        }

        foreach (var member in new[] { "CachedPlayer", "Handler" })
        {
            var child = GetMemberValue(value, member);
            if (child is null || ReferenceEquals(child, value))
                continue;
            var nested = ReadAddressShallow(child);
            if (nested != nint.Zero)
                return nested;
        }

        return nint.Zero;
    }

    private static nint ReadAddressShallow(object value)
    {
        foreach (var member in new[] { "PlayerCharacter", "Address" })
        {
            var raw = GetMemberValue(value, member);
            if (raw is nint ptr)
                return ptr;
            if (raw is IntPtr iptr)
                return iptr;
        }
        return nint.Zero;
    }

    private static string? ReadName(object value)
    {
        if (GetMemberValue(value, "PlayerName") is string name)
            return name;

        try
        {
            return value.GetType().GetMethod(
                "GetPlayerName",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null)?.Invoke(value, null) as string;
        }
        catch
        {
            return null;
        }
    }

    private static object? GetPairHandler(object pair)
    {
        // Current PlayerSync/MareSempiterne Pair exposes its live PairHandler as CachedPlayer.
        // Keep Handler as a compatibility fallback for other provider/fork shapes.
        return GetMemberValue(pair, "CachedPlayer") ?? GetMemberValue(pair, "Handler");
    }

    private static List<string> ExtractNonEmptyStringValues(object value)
    {
        var ret = new List<string>();

        if (value is string direct)
        {
            AddStringCandidate(ret, direct);
            return ret;
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
                AddStringCandidate(ret, entry.Value);

            return ret.Distinct(StringComparer.Ordinal).ToList();
        }

        if (value is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                if (item is null)
                    continue;

                if (item is DictionaryEntry entry)
                {
                    AddStringCandidate(ret, entry.Value);
                    continue;
                }

                var nestedValue = GetMemberValue(item, "Value");
                AddStringCandidate(ret, nestedValue ?? item);
            }
        }

        return ret.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void AddStringCandidate(List<string> values, object? candidate)
    {
        if (candidate is string text && !string.IsNullOrWhiteSpace(text))
            values.Add(text);
    }

    private static bool TryExtractEnumKeyedStringValue(
        object value,
        string expectedEnumKey,
        out string selectedValue,
        out int matchingKeyCount)
    {
        var foundValue = string.Empty;
        var matchCount = 0;

        void Consider(object? key, object? candidate)
        {
            if (key is null || candidate is not string text || string.IsNullOrWhiteSpace(text))
                return;

            var keyType = key.GetType();
            if (!keyType.IsEnum || !string.Equals(key.ToString(), expectedEnumKey, StringComparison.Ordinal))
                return;

            matchCount++;
            if (matchCount == 1)
                foundValue = text;
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
                Consider(entry.Key, entry.Value);
        }
        else if (value is IEnumerable enumerable and not string)
        {
            foreach (var item in enumerable)
            {
                if (item is null)
                    continue;

                if (item is DictionaryEntry entry)
                {
                    Consider(entry.Key, entry.Value);
                    continue;
                }

                Consider(GetMemberValue(item, "Key"), GetMemberValue(item, "Value"));
            }
        }

        selectedValue = foundValue;
        matchingKeyCount = matchCount;
        return matchCount == 1;
    }

    private static IEnumerable<KeyValueInspection> EnumerateKeyValues(object value)
    {
        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
                yield return new KeyValueInspection(true, entry.Key, entry.Value);
            yield break;
        }

        if (value is not IEnumerable enumerable || value is string)
            yield break;

        foreach (var item in enumerable)
        {
            if (item is null)
            {
                yield return new KeyValueInspection(false, null, null);
                continue;
            }

            if (item is DictionaryEntry entry)
            {
                yield return new KeyValueInspection(true, entry.Key, entry.Value);
                continue;
            }

            var key = ReadMember(item, "Key");
            var entryValue = ReadMember(item, "Value");
            yield return new KeyValueInspection(
                key.Present && key.Readable && entryValue.Present && entryValue.Readable,
                key.Value,
                entryValue.Value);
        }
    }

    private static MemberInspection ReadMember(object value, string memberName)
    {
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        for (Type? current = value.GetType(); current is not null; current = current.BaseType)
        {
            try
            {
                var property = current.GetProperties(flags | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(p => string.Equals(p.Name, memberName, StringComparison.Ordinal) &&
                                         p.GetIndexParameters().Length == 0 && p.GetMethod is not null);
                if (property is not null)
                {
                    try { return new MemberInspection(true, true, property.GetValue(value)); }
                    catch { return new MemberInspection(true, false, null); }
                }

                foreach (var fieldName in new[] { memberName, $"<{memberName}>k__BackingField" })
                {
                    var field = current.GetField(fieldName, flags | BindingFlags.DeclaredOnly);
                    if (field is null)
                        continue;
                    try { return new MemberInspection(true, true, field.GetValue(value)); }
                    catch { return new MemberInspection(true, false, null); }
                }
            }
            catch (Exception)
            {
                return new MemberInspection(true, false, null);
            }
        }

        return new MemberInspection(false, false, null);
    }

    private static object? InvokeNoArg(object value, string methodName)
    {
        try
        {
            return value.GetType().GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null)?.Invoke(value, null);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<object> EnumerateValues(object value)
    {
        if (value is IDictionary dictionary)
        {
            foreach (var item in dictionary.Values)
                if (item is not null)
                    yield return item;
            yield break;
        }

        if (value is not IEnumerable enumerable || value is string)
            yield break;

        foreach (var item in enumerable)
        {
            if (item is null)
                continue;
            if (item is DictionaryEntry entry)
            {
                if (entry.Value is not null)
                    yield return entry.Value;
                continue;
            }

            var valueProperty = item.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public);
            if (valueProperty is not null && valueProperty.GetIndexParameters().Length == 0)
            {
                object? nested;
                try { nested = valueProperty.GetValue(item); }
                catch { nested = null; }
                if (nested is not null)
                {
                    yield return nested;
                    continue;
                }
            }

            yield return item;
        }
    }

    private static object? GetMemberValue(object? value, string memberName)
    {
        if (value is null)
            return null;

        var type = value.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        // Avoid Type.GetProperty(name, ...) because provider types can hide/inherit members with
        // the same name, which can throw AmbiguousMatchException. Prefer the most-derived exact
        // match and invoke its getter explicitly.
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            PropertyInfo? property = null;
            try
            {
                property = current
                    .GetProperties(flags | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(p => string.Equals(p.Name, memberName, StringComparison.Ordinal) &&
                                         p.GetIndexParameters().Length == 0 &&
                                         p.GetMethod is not null);
            }
            catch { }

            if (property is not null)
            {
                try
                {
                    return property.GetValue(value);
                }
                catch { }
            }

            foreach (var fieldName in new[] { memberName, $"<{memberName}>k__BackingField" })
            {
                try
                {
                    var field = current.GetField(fieldName, flags | BindingFlags.DeclaredOnly);
                    if (field is not null)
                        return field.GetValue(value);
                }
                catch { }
            }
        }

        return null;
    }

    private static string Sanitize(string? text)
        => (text ?? string.Empty).Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');

    private readonly record struct MemberInspection(bool Present, bool Readable, object? Value);
    private readonly record struct KeyValueInspection(bool Readable, object? Key, object? Value);
}

internal sealed record PlayerSyncAppearanceSource(
    bool Success,
    string Code,
    string Error,
    object? CharacterData,
    ProviderAssociationEvidence Association)
{
    public static PlayerSyncAppearanceSource SuccessResult(object characterData, ProviderAssociationEvidence association)
        => new(true, "Success", string.Empty, characterData, association);

    public static PlayerSyncAppearanceSource Fail(string code, string error)
        => new(false, code, error, null, default);
}

internal readonly record struct PlayerSyncGlamourerSelection(
    bool Success,
    string Code,
    string Error,
    string State,
    int CandidateCount,
    string ContainerType)
{
    public static PlayerSyncGlamourerSelection Fail(
        string code,
        string error,
        int candidateCount = -1,
        string containerType = "")
        => new(false, code, error, string.Empty, candidateCount, containerType);
}

internal readonly record struct PlayerSyncCustomizePlusSelection(
    bool SemanticSuccess,
    string ResultCode,
    string? PlayerPayload)
{
    public static PlayerSyncCustomizePlusSelection Success(string payload)
        => new(true, "Success", payload);

    public static PlayerSyncCustomizePlusSelection Fail(string code)
        => new(false, code, null);
}
