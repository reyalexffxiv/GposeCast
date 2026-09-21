using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Dalamud.Plugin;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace GposeCast.Integrations.Penumbra.Compatibility;

/// <summary>
/// Owns the temporary Penumbra context for private preview actor 447. The service binds only the
/// exact Special/Card8 identifier and mirrors captured file/meta state into its owned collection.
/// </summary>
public sealed class PenumbraSpecialPreviewBindingService
{
    private const string PenumbraInternalName = "Penumbra";
    private const string TemporaryIdentity = "GposeCast";
    private const string TemporaryFilesTag = "GposeCastPreviewResources";
    private const int ExpectedTargetObjectIndex = 447;
    private const string ExpectedSpecialActor = "Card8";
    private const int MaxObjectGraphDepth = 5;
    private const int MaxGraphObjects = 256;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly CreateTemporaryCollection createTemporaryCollection;
    private readonly DeleteTemporaryCollection deleteTemporaryCollection;
    private readonly GetCollectionForObject getCollectionForObject;
    private readonly AddTemporaryMod addTemporaryMod;

    private Guid ownedCollectionId;
    private object? ownedIndividualCollections;
    private object? ownedIdentifierKey;
    private object? ownedCollectionObject;
    private int ownedTargetObjectIndex = -1;
    private int ownedViewGeneration = -1;

    private enum BindingDetachState
    {
        Detached,
        Uncertain,
    }

    public Guid OwnedCollectionId => ownedCollectionId;
    public bool IsBound => ownedCollectionId != Guid.Empty && ownedIdentifierKey is not null;

    public PenumbraSpecialPreviewBindingService(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        createTemporaryCollection = new CreateTemporaryCollection(pluginInterface);
        deleteTemporaryCollection = new DeleteTemporaryCollection(pluginInterface);
        getCollectionForObject = new GetCollectionForObject(pluginInterface);
        addTemporaryMod = new AddTemporaryMod(pluginInterface);

    }

    public bool TryBind(int targetObjectIndex, nint characterAddress, int viewGeneration, out string error)
    {
        error = string.Empty;

        if (targetObjectIndex != ExpectedTargetObjectIndex || characterAddress == nint.Zero)
        {
            error = $"Binding is restricted to exact actor {ExpectedTargetObjectIndex}; requested index={targetObjectIndex} address=0x{characterAddress:X}.";
            LogFailure(viewGeneration, targetObjectIndex, characterAddress, "target-guard", error);
            return false;
        }

        if (ownedCollectionId != Guid.Empty || ownedIdentifierKey is not null)
        {
            error = $"A GPose Cast Penumbra binding or pending cleanup state is already owned: collection={ownedCollectionId} target={ownedTargetObjectIndex} generation={ownedViewGeneration} bound={IsBound}.";
            LogFailure(viewGeneration, targetObjectIndex, characterAddress, "existing-binding", error);
            return false;
        }

        Guid collectionId = Guid.Empty;
        object? individualCollections = null;
        object? identifierKey = null;
        object? collectionObject = null;

        try
        {
            if (!TryFindPenumbraAssembly(out var penumbraAssembly, out var exposedName, out var assemblyError))
            {
                error = assemblyError;
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "assembly-not-found", error);
                return false;
            }

            if (!TryFindPluginInstance(penumbraAssembly, out var pluginInstance, out var instanceError))
            {
                error = instanceError;
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "plugin-instance-not-found", error);
                return false;
            }

            var services = GetMemberValue(pluginInstance, "_services");
            if (services is null)
            {
                error = "Loaded Penumbra plugin instance did not expose its _services field.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "service-manager-not-found", error);
                return false;
            }

            if (!TryResolveType("Penumbra.GameData.Actors.ActorManager", out var actorManagerType)
             || !TryResolveType("Penumbra.GameData.Interop.ObjectManager", out var objectManagerType)
             || !TryResolveType("Penumbra.Collections.Manager.TempCollectionManager", out var tempCollectionManagerType))
            {
                error = "One or more installed Penumbra internal types were not present: ActorManager, ObjectManager, TempCollectionManager.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "required-type-not-found", error);
                return false;
            }

            string actorServiceError = string.Empty;
            string objectServiceError = string.Empty;
            string tempServiceError = string.Empty;

            if (!TryGetService(services, actorManagerType, out var actorManager, out actorServiceError)
             || !TryGetService(services, objectManagerType, out var objectManager, out objectServiceError)
             || !TryGetService(services, tempCollectionManagerType, out var tempCollections, out tempServiceError))
            {
                error = string.Join(" | ", new[] { actorServiceError, objectServiceError, tempServiceError }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "required-service-not-found", error);
                return false;
            }

            if (!TryGetIndexedActor(objectManager, targetObjectIndex, out var actor, out var actorError))
            {
                error = actorError;
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "object-manager-index-failed", error);
                return false;
            }

            if (!TryCreateIdentifier(actorManager, actor, out var identifier, out var identifierError))
            {
                error = identifierError;
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "identifier-resolution-failed", error);
                return false;
            }

            var identifierType = GetMemberValue(identifier, "Type")?.ToString() ?? string.Empty;
            var specialActor = GetMemberValue(identifier, "Special")?.ToString() ?? string.Empty;
            var identifierValidValue = GetMemberValue(identifier, "IsValid");
            var identifierValid = identifierValidValue is bool valid && valid;
            if (!identifierValid
             || !string.Equals(identifierType, "Special", StringComparison.OrdinalIgnoreCase)
             || !string.Equals(specialActor, ExpectedSpecialActor, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Installed Penumbra identifier guard rejected target: type={identifierType} special={specialActor} valid={identifierValid}.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "identifier-guard", error);
                return false;
            }

            var createPermanent = identifier.GetType().GetMethod(
                "CreatePermanent",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                Type.EmptyTypes,
                modifiers: null);
            if (createPermanent is null)
            {
                error = $"ActorIdentifier runtime type {identifier.GetType().FullName} has no parameterless CreatePermanent().";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "create-permanent-not-found", error);
                return false;
            }

            identifierKey = createPermanent.Invoke(identifier, null);
            if (identifierKey is null)
            {
                error = "ActorIdentifier.CreatePermanent returned null.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "create-permanent-null", error);
                return false;
            }

            individualCollections = GetMemberValue(tempCollections, "Collections");
            if (individualCollections is null)
            {
                error = "TempCollectionManager.Collections was not reachable.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "individual-collections-not-found", error);
                return false;
            }

            var individuals = GetMemberValue(individualCollections, "_individuals") as IDictionary;
            if (individuals is null)
            {
                error = $"Temporary IndividualCollections {individualCollections.GetType().FullName} did not expose _individuals as IDictionary.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "individual-lookup-not-found", error);
                return false;
            }

            if (individuals.Contains(identifierKey))
            {
                error = "The exact Special/Card8 identifier already exists in Penumbra's temporary individual lookup. Refusing to replace another owner's binding.";
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "identifier-already-bound", error);
                return false;
            }

            var createCode = createTemporaryCollection.Invoke(
                TemporaryIdentity,
                $"GposeCastPreview_{Guid.NewGuid():N}",
                out collectionId);

            Plugin.Log.Debug(
                $"[GposeCast] [PenumbraBinding] CREATE_RESULT viewGeneration={viewGeneration} targetGlobalObjectIndex={targetObjectIndex} " +
                $"code={createCode} collection={collectionId} emptyCollection=True.");

            if (createCode != PenumbraApiEc.Success || collectionId == Guid.Empty)
            {
                error = $"CreateTemporaryCollection returned {createCode}.";
                if (collectionId != Guid.Empty)
                {
                    RetainCollectionOnlyState(collectionId, targetObjectIndex, viewGeneration);
                    ReleaseBinding("create-returned-failure");
                }
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "temporary-collection-create-failed", error);
                return false;
            }

            // Once Penumbra returns a successful collection GUID, GPose Cast owns cleanup of that
            // collection even if a later reflected lookup or Special/Card8 insertion fails.
            RetainCollectionOnlyState(collectionId, targetObjectIndex, viewGeneration);

            if (!TryGetTemporaryCollectionById(tempCollections, collectionId, out collectionObject, out var collectionLookupError))
            {
                error = collectionLookupError;
                ReleaseBinding("collection-lookup-failed");
                LogFailure(viewGeneration, targetObjectIndex, characterAddress, "temporary-collection-object-not-found", error);
                return false;
            }

            // Record the exact objects before insertion so an exception during insertion can still
            // distinguish absent, foreign-replaced, exact-owned, and uncertain dictionary state.
            ownedIndividualCollections = individualCollections;
            ownedIdentifierKey = identifierKey;
            ownedCollectionObject = collectionObject;

            // Special/Card8 is not accepted by Penumbra's user-facing individual-assignment path.
            // Insert only the exact temporary identifier into the private lookup; permanent/shared
            // collections, Penumbra configuration, and actor identity remain untouched.
            individuals.Add(identifierKey, collectionObject);

            if (!individuals.Contains(identifierKey))
                throw new InvalidOperationException("Temporary individual lookup did not retain the inserted Special/Card8 key.");

            var verifyCallSucceeded = TryQueryEffectiveCollection(targetObjectIndex, out var objectValid, out var individualSet,
                out var effectiveId, out var effectiveName, out var verifyError);
            var bindingMatches = verifyCallSucceeded && objectValid && effectiveId == collectionId;

            Plugin.Log.Debug(
                $"[GposeCast] [PenumbraBinding] BIND_RESULT viewGeneration={viewGeneration} targetGlobalObjectIndex={targetObjectIndex} " +
                $"character=0x{characterAddress:X} success=True identifierType=Special specialActor={ExpectedSpecialActor} " +
                $"collection={collectionId} dictionaryInserted=True assignmentsListTouched=False sharedCollectionMutation=False configMutation=False " +
                $"VERIFY callSucceeded={verifyCallSucceeded} objectValid={objectValid} individualSet={individualSet} " +
                $"effectiveCollection={effectiveId} effectiveName=\"{Sanitize(effectiveName)}\" bindingMatches={bindingMatches} verifyError=\"{Sanitize(verifyError)}\". " +
                "The effective collection query is advisory; ownership remains limited to this exact temporary binding.");

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            Plugin.Log.Warning(ex,
                $"[GposeCast] [PenumbraBinding] BIND_EXCEPTION viewGeneration={viewGeneration} targetGlobalObjectIndex={targetObjectIndex} collection={collectionId}.");

            ReleaseBinding("bind-exception");
            return false;
        }
    }


    public bool TryPopulateOwnedResourceMirror(
        IReadOnlyDictionary<string, string> redirects,
        string metaManipulations,
        int viewGeneration,
        out string error)
    {
        error = string.Empty;

        if (!IsBound || ownedCollectionId == Guid.Empty)
        {
            error = "No GPose Cast-owned Special/Card8 preview collection is bound.";
            Plugin.Log.Warning(
                $"[GposeCast] [PreviewResources] POPULATE_RESULT viewGeneration={viewGeneration} success=False " +
                $"collection={ownedCollectionId} redirectCount={(redirects?.Count ?? 0)} metaLength={(metaManipulations?.Length ?? 0)} error=\"{Sanitize(error)}\".");
            return false;
        }

        if ((redirects is null || redirects.Count == 0) && string.IsNullOrWhiteSpace(metaManipulations))
        {
            error = "The resolved source resource snapshot contains no file redirects or meta manipulations.";
            Plugin.Log.Warning(
                $"[GposeCast] [PreviewResources] POPULATE_RESULT viewGeneration={viewGeneration} success=False " +
                $"collection={ownedCollectionId} redirectCount=0 metaLength=0 error=\"{Sanitize(error)}\".");
            return false;
        }

        try
        {
            var copy = redirects is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(redirects, StringComparer.OrdinalIgnoreCase);
            var meta = metaManipulations ?? string.Empty;
            var code = addTemporaryMod.Invoke(
                TemporaryFilesTag,
                ownedCollectionId,
                copy,
                meta,
                0);

            var success = code == PenumbraApiEc.Success;

            Plugin.Log.Debug(
                $"[GposeCast] [PreviewResources] Populate collection={ownedCollectionId} redirectCount={copy.Count} " +
                $"metaApplied={!string.IsNullOrWhiteSpace(meta)} code={code}.");

            if (!success)
                error = $"AddTemporaryMod returned {code}.";

            return success;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            Plugin.Log.Warning(ex,
                $"[GposeCast] [PreviewResources] POPULATE_EXCEPTION viewGeneration={viewGeneration} collection={ownedCollectionId}.");
            return false;
        }
    }

    public void ReleaseBinding(string reason)
    {
        var collectionId = ownedCollectionId;
        var individualCollections = ownedIndividualCollections;
        var identifierKey = ownedIdentifierKey;
        var collectionObject = ownedCollectionObject;
        var targetObjectIndex = ownedTargetObjectIndex;
        var generation = ownedViewGeneration;

        if (collectionId == Guid.Empty && identifierKey is null)
            return;

        var removed = false;
        var detachState = BindingDetachState.Detached;
        var detachDetail = identifierKey is null ? "CollectionOnly" : "BindingStateIncomplete";

        if (identifierKey is not null)
        {
            if (individualCollections is null || collectionObject is null)
            {
                detachState = BindingDetachState.Uncertain;
            }
            else
            {
                detachState = TryDetachExactDictionaryBinding(
                    individualCollections,
                    identifierKey,
                    collectionObject,
                    generation,
                    targetObjectIndex,
                    reason,
                    out removed,
                    out detachDetail);
            }
        }

        if (detachState == BindingDetachState.Uncertain)
        {
            Plugin.Log.Warning(
                $"[GposeCast] [PenumbraBinding] RELEASE_RESULT reason={Sanitize(reason)} viewGeneration={generation} " +
                $"targetGlobalObjectIndex={targetObjectIndex} collection={collectionId} exactDictionaryBindingRemoved={removed} " +
                $"bindingState=Uncertain bindingDetail={detachDetail} deleteAttempted=False deleteCode={PenumbraApiEc.UnknownError} cleanupRetained=True. " +
                "The exact Special/Card8 binding could not be proven detached, so the collection is retained and deletion is not attempted.");
            return;
        }

        // Once the exact binding is proven absent, removed, or replaced by another owner, only the
        // GPose Cast-owned temporary collection remains ours to clean up. Retain that collection ID
        // until Penumbra confirms deletion or confirms that it was already absent.
        ClearOwnedBindingReferences();

        var deleteCode = PenumbraApiEc.UnknownError;
        var deleteAttempted = false;
        var deleteSucceeded = collectionId == Guid.Empty;

        if (collectionId != Guid.Empty)
        {
            try
            {
                deleteAttempted = true;
                deleteCode = deleteTemporaryCollection.Invoke(collectionId);
                deleteSucceeded = IsDeleteComplete(deleteCode);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex,
                    $"[GposeCast] [PenumbraBinding] DELETE_EXCEPTION reason={Sanitize(reason)} collection={collectionId}.");
            }
        }

        var cleanupRetained = !deleteSucceeded;
        var message =
            $"[GposeCast] [PenumbraBinding] RELEASE_RESULT reason={Sanitize(reason)} viewGeneration={generation} " +
            $"targetGlobalObjectIndex={targetObjectIndex} collection={collectionId} exactDictionaryBindingRemoved={removed} " +
            $"bindingState=Detached bindingDetail={detachDetail} deleteAttempted={deleteAttempted} deleteCode={deleteCode} " +
            $"cleanupRetained={cleanupRetained}. " +
            (cleanupRetained
                ? "The exact binding is detached, but GPose Cast retains collection ownership so cleanup can be retried."
                : "The exact Special/Card8 binding is detached and the GPose Cast-owned temporary collection cleanup is complete.");

        if (cleanupRetained)
            Plugin.Log.Warning(message);
        else
            Plugin.Log.Debug(message);

        if (deleteSucceeded)
            ResetOwnedState();
    }

    private bool TryQueryEffectiveCollection(int objectIndex, out bool valid, out bool individual, out Guid collectionId,
        out string collectionName, out string error)
    {
        valid = false;
        individual = false;
        collectionId = Guid.Empty;
        collectionName = string.Empty;
        error = string.Empty;

        try
        {
            var result = getCollectionForObject.Invoke(objectIndex);
            valid = result.ObjectValid;
            individual = result.IndividualSet;
            collectionId = result.EffectiveCollection.Id;
            collectionName = result.EffectiveCollection.Name ?? string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    private static bool TryGetTemporaryCollectionById(object tempCollections, Guid collectionId, out object collection, out string error)
    {
        collection = null!;
        error = string.Empty;

        var method = tempCollections.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m =>
            {
                if (m.Name != "CollectionById" || m.ReturnType != typeof(bool))
                    return false;
                var p = m.GetParameters();
                return p.Length == 2 && p[0].ParameterType == typeof(Guid) && p[1].ParameterType.IsByRef;
            });

        if (method is null)
        {
            error = $"TempCollectionManager {tempCollections.GetType().FullName} has no CollectionById(Guid, out collection) method.";
            return false;
        }

        var outType = method.GetParameters()[1].ParameterType.GetElementType();
        var args = new object?[] { collectionId, outType is null || !outType.IsValueType ? null : Activator.CreateInstance(outType) };

        try
        {
            var found = method.Invoke(tempCollections, args) is true;
            if (!found || args[1] is null)
            {
                error = $"TempCollectionManager.CollectionById did not return the newly created collection {collectionId}.";
                return false;
            }

            collection = args[1]!;
            return true;
        }
        catch (Exception ex)
        {
            error = $"TempCollectionManager.CollectionById failed: {ex.GetBaseException().GetType().Name}.";
            return false;
        }
    }

    private static BindingDetachState TryDetachExactDictionaryBinding(
        object individualCollections,
        object identifierKey,
        object collectionObject,
        int viewGeneration,
        int targetObjectIndex,
        string reason,
        out bool removed,
        out string detail)
    {
        removed = false;
        detail = string.Empty;

        try
        {
            var individuals = GetMemberValue(individualCollections, "_individuals") as IDictionary;
            if (individuals is null)
            {
                detail = "IndividualDictionaryUnavailable";
                return BindingDetachState.Uncertain;
            }

            if (!individuals.Contains(identifierKey))
            {
                detail = "IdentifierAlreadyAbsent";
                return BindingDetachState.Detached;
            }

            var current = individuals[identifierKey];
            if (!ReferenceEquals(current, collectionObject))
            {
                detail = "DictionaryValueChanged";
                Plugin.Log.Warning(
                    $"[GposeCast] [PenumbraBinding] RELEASE_GUARD reason={Sanitize(reason)} viewGeneration={viewGeneration} " +
                    $"targetGlobalObjectIndex={targetObjectIndex} action=NotRemoved detail={detail}. " +
                    "GPose Cast will not remove a Special binding whose value is no longer its exact temporary collection object; its own collection may still be deleted.");
                return BindingDetachState.Detached;
            }

            individuals.Remove(identifierKey);
            if (!individuals.Contains(identifierKey))
            {
                removed = true;
                detail = "ExactBindingRemoved";
                return BindingDetachState.Detached;
            }

            var remaining = individuals[identifierKey];
            if (!ReferenceEquals(remaining, collectionObject))
            {
                detail = "ReplacedAfterRemove";
                return BindingDetachState.Detached;
            }

            detail = "ExactBindingStillPresentAfterRemove";
            return BindingDetachState.Uncertain;
        }
        catch (Exception ex)
        {
            detail = ex.GetBaseException().GetType().Name;
            Plugin.Log.Warning(ex,
                $"[GposeCast] [PenumbraBinding] RELEASE_BINDING_EXCEPTION reason={Sanitize(reason)} viewGeneration={viewGeneration} targetGlobalObjectIndex={targetObjectIndex}.");
            return BindingDetachState.Uncertain;
        }
    }

    private static bool IsDeleteComplete(PenumbraApiEc code)
        => code is PenumbraApiEc.Success or PenumbraApiEc.NothingChanged;

    private void RetainCollectionOnlyState(Guid collectionId, int targetObjectIndex, int viewGeneration)
    {
        ownedCollectionId = collectionId;
        ownedIndividualCollections = null;
        ownedIdentifierKey = null;
        ownedCollectionObject = null;
        ownedTargetObjectIndex = targetObjectIndex;
        ownedViewGeneration = viewGeneration;
    }

    private void ClearOwnedBindingReferences()
    {
        ownedIndividualCollections = null;
        ownedIdentifierKey = null;
        ownedCollectionObject = null;
    }

    private void ResetOwnedState()
    {
        ownedCollectionId = Guid.Empty;
        ownedIndividualCollections = null;
        ownedIdentifierKey = null;
        ownedCollectionObject = null;
        ownedTargetObjectIndex = -1;
        ownedViewGeneration = -1;
    }

    private bool TryFindPenumbraAssembly(out Assembly assembly, out string exposedName, out string error)
    {
        assembly = null!;
        exposedName = string.Empty;
        error = string.Empty;

        foreach (var candidate in AppDomain.CurrentDomain.GetAssemblies())
        {
            IExposedPlugin? exposed;
            try { exposed = pluginInterface.GetPlugin(candidate); }
            catch { continue; }

            if (exposed is null || !exposed.IsLoaded)
                continue;
            if (!string.Equals(exposed.InternalName, PenumbraInternalName, StringComparison.OrdinalIgnoreCase)
             && !string.Equals(exposed.Name, PenumbraInternalName, StringComparison.OrdinalIgnoreCase))
                continue;

            assembly = candidate;
            exposedName = $"{exposed.Name}/{exposed.InternalName}";
            return true;
        }

        error = "No loaded assembly was mapped by Dalamud to Penumbra.";
        return false;
    }

    private bool TryFindPluginInstance(Assembly assembly, out object pluginInstance, out string error)
    {
        pluginInstance = null!;
        error = string.Empty;

        var exposedObjects = pluginInterface.InstalledPlugins
            .Where(p => p.IsLoaded &&
                (string.Equals(p.InternalName, PenumbraInternalName, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(p.Name, PenumbraInternalName, StringComparison.OrdinalIgnoreCase)))
            .Cast<object>()
            .ToList();

        foreach (var root in exposedObjects)
        {
            if (TryFindObjectInGraph(root, assembly, out pluginInstance))
                return true;
        }

        foreach (var type in GetLoadableTypes(assembly))
        {
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                object? value;
                try { value = field.GetValue(null); }
                catch { continue; }
                if (value is IDalamudPlugin && value.GetType().Assembly == assembly)
                {
                    pluginInstance = value;
                    return true;
                }
            }

            foreach (var property in type.GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (property.GetIndexParameters().Length != 0 || property.GetMethod is null)
                    continue;
                object? value;
                try { value = property.GetValue(null); }
                catch { continue; }
                if (value is IDalamudPlugin && value.GetType().Assembly == assembly)
                {
                    pluginInstance = value;
                    return true;
                }
            }
        }

        error = "Loaded Penumbra assembly was found, but its IDalamudPlugin instance was not reachable.";
        return false;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null).Cast<Type>(); }
        catch { return Array.Empty<Type>(); }
    }

    private static bool TryFindObjectInGraph(object root, Assembly targetAssembly, out object found)
    {
        found = null!;
        var queue = new Queue<(object Value, int Depth)>();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        queue.Enqueue((root, 0));

        while (queue.Count > 0 && visited.Count < MaxGraphObjects)
        {
            var (value, depth) = queue.Dequeue();
            if (!visited.Add(value))
                continue;

            var type = value.GetType();
            if (value is IDalamudPlugin && type.Assembly == targetAssembly)
            {
                found = value;
                return true;
            }

            if (depth >= MaxObjectGraphDepth || IsLeafType(type))
                continue;

            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                object? child;
                try { child = field.GetValue(value); }
                catch { continue; }
                if (child is null || IsLeafType(child.GetType()))
                    continue;
                queue.Enqueue((child, depth + 1));
            }
        }

        return false;
    }

    private static bool TryResolveType(string fullName, out Type type)
    {
        type = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a =>
            {
                try { return a.GetType(fullName, false, false); }
                catch { return null; }
            })
            .FirstOrDefault(t => t is not null)!;
        return type is not null;
    }

    private static bool TryGetService(object serviceManager, Type serviceType, out object service, out string error)
    {
        service = null!;
        error = string.Empty;

        var method = serviceManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "GetService" && m.IsGenericMethodDefinition
                              && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 0);
        if (method is null)
        {
            error = $"Service manager {serviceManager.GetType().FullName} has no parameterless generic GetService<T>().";
            return false;
        }

        try
        {
            service = method.MakeGenericMethod(serviceType).Invoke(serviceManager, null)!;
            if (service is null)
            {
                error = $"GetService<{serviceType.FullName}> returned null.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"GetService<{serviceType.FullName}> failed: {ex.GetBaseException().GetType().Name}.";
            return false;
        }
    }

    private static bool TryGetIndexedActor(object objectManager, int index, out object actor, out string error)
    {
        actor = null!;
        error = string.Empty;

        foreach (var property in objectManager.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var parameters = property.GetIndexParameters();
            if (parameters.Length != 1 || property.GetMethod is null)
                continue;
            if (!TryConvertIndex(index, parameters[0].ParameterType, out var converted))
                continue;

            try
            {
                var value = property.GetValue(objectManager, new[] { converted });
                if (value is null)
                    continue;
                actor = value;
                return true;
            }
            catch { }
        }

        error = $"No usable one-parameter indexer on {objectManager.GetType().FullName} returned actor {index}.";
        return false;
    }

    private static bool TryConvertIndex(int index, Type targetType, out object value)
    {
        value = null!;
        try
        {
            if (targetType == typeof(int)) { value = index; return true; }
            if (targetType == typeof(uint)) { value = checked((uint)index); return true; }
            if (targetType == typeof(short)) { value = checked((short)index); return true; }
            if (targetType == typeof(ushort)) { value = checked((ushort)index); return true; }
            if (targetType == typeof(long)) { value = (long)index; return true; }
            if (targetType == typeof(ulong)) { value = checked((ulong)index); return true; }
            if (targetType.IsEnum) { value = Enum.ToObject(targetType, index); return true; }

            foreach (var numericType in new[] { typeof(int), typeof(uint), typeof(ushort), typeof(short) })
            {
                var ctor = targetType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null, new[] { numericType }, modifiers: null);
                if (ctor is not null)
                {
                    var arg = Convert.ChangeType(index, numericType);
                    value = ctor.Invoke(new[] { arg });
                    return true;
                }

                var implicitOperator = targetType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(m => m.Name == "op_Implicit" && m.ReturnType == targetType
                                      && m.GetParameters() is [{ ParameterType: var parameterType }]
                                      && parameterType == numericType);
                if (implicitOperator is not null)
                {
                    var arg = Convert.ChangeType(index, numericType);
                    value = implicitOperator.Invoke(null, new[] { arg })!;
                    return value is not null;
                }
            }
        }
        catch { }

        return false;
    }

    private static bool TryCreateIdentifier(object actorManager, object actor, out object identifier, out string error)
    {
        identifier = null!;
        error = string.Empty;

        var method = actorManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m =>
            {
                if (m.Name != "FromObject")
                    return false;
                var p = m.GetParameters();
                return p.Length == 5 && p[0].ParameterType.IsInstanceOfType(actor) && p[1].ParameterType.IsByRef
                    && p[2].ParameterType == typeof(bool) && p[3].ParameterType == typeof(bool) && p[4].ParameterType == typeof(bool);
            });

        if (method is null)
        {
            error = $"No matching FromObject(actor, out owner, bool, bool, bool) overload accepted runtime actor type {actor.GetType().FullName}.";
            return false;
        }

        var ownerType = method.GetParameters()[1].ParameterType.GetElementType();
        var owner = ownerType is null ? null : Activator.CreateInstance(ownerType);
        var args = new object?[] { actor, owner, false, false, true };

        try
        {
            identifier = method.Invoke(actorManager, args)!;
            if (identifier is null)
            {
                error = "ActorManager.FromObject returned null.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"ActorManager.FromObject failed: {ex.GetBaseException().GetType().Name}.";
            return false;
        }
    }

    private static object? GetMemberValue(object? instance, string name)
    {
        if (instance is null)
            return null;

        var type = instance.GetType();
        for (var current = type; current is not null; current = current.BaseType)
        {
            var property = current.GetProperty(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (property is not null && property.GetIndexParameters().Length == 0)
            {
                try { return property.GetValue(instance); }
                catch { }
            }

            var field = current.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                     ?? current.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (field is not null)
            {
                try { return field.GetValue(instance); }
                catch { }
            }
        }

        return null;
    }

    private static bool IsLeafType(Type type)
        => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
        || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan)
        || type == typeof(Guid) || typeof(Delegate).IsAssignableFrom(type)
        || typeof(MemberInfo).IsAssignableFrom(type) || typeof(Type).IsAssignableFrom(type);

    private static string Sanitize(string value)
        => value.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'');

    private static void LogFailure(int viewGeneration, int targetObjectIndex, nint characterAddress, string stage, string detail)
    {
        Plugin.Log.Warning(
            $"[GposeCast] [PenumbraBinding] BIND_RESULT viewGeneration={viewGeneration} targetGlobalObjectIndex={targetObjectIndex} " +
            $"character=0x{characterAddress:X} success=False stage={Sanitize(stage)} detail=\"{Sanitize(detail)}\". " +
            "No shared Penumbra collection/configuration was modified. Any GPose Cast-owned temporary cleanup state is retained until cleanup is confirmed complete.");
    }
}
