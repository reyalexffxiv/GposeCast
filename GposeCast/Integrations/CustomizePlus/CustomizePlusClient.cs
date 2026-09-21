using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace GposeCast.Integrations.CustomizePlus;

/// <summary>
/// Owns Customize+ IPC and installed-shape compatibility inspection. Eligibility and temporary-profile ownership stay with the preview workflow.
/// </summary>
internal sealed class CustomizePlusClient
{
    private const int MaxObjectGraphDepth = 5;
    private const int MaxGraphObjects = 256;
    private const string InternalName = "CustomizePlus";
    public const int ExpectedBreakingApi = 6;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICallGateSubscriber<(int, int)> apiVersion;
    private readonly ICallGateSubscriber<bool> isValid;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> getActiveProfileId;
    private readonly ICallGateSubscriber<ushort, string, (int, Guid?)> setTemporaryProfile;
    private readonly ICallGateSubscriber<Guid, int> deleteTemporaryProfileByUniqueId;

    public CustomizePlusClient(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        apiVersion = pluginInterface.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        isValid = pluginInterface.GetIpcSubscriber<bool>("CustomizePlus.General.IsValid");
        getActiveProfileId = pluginInterface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        setTemporaryProfile = pluginInterface.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter");
        deleteTemporaryProfileByUniqueId = pluginInterface.GetIpcSubscriber<Guid, int>("CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId");
    }

    public CustomizePlusApiStatus ReadApiStatus()
    {
        var installed = pluginInterface.InstalledPlugins
            .FirstOrDefault(p => p.IsLoaded && string.Equals(p.InternalName, InternalName, StringComparison.Ordinal));
        var loaded = installed is not null;
        var installedVersion = installed?.Version.ToString() ?? "<unavailable>";

        var versionInvokeSuccess = false;
        var breaking = -1;
        var feature = -1;
        var versionErrorType = string.Empty;
        if (loaded)
        {
            try
            {
                (breaking, feature) = apiVersion.InvokeFunc();
                versionInvokeSuccess = true;
            }
            catch (Exception ex)
            {
                versionErrorType = ex.GetType().FullName ?? ex.GetType().Name;
            }
        }

        var validInvokeSuccess = false;
        var valid = false;
        var validErrorType = string.Empty;
        if (loaded)
        {
            try
            {
                valid = isValid.InvokeFunc();
                validInvokeSuccess = true;
            }
            catch (Exception ex)
            {
                validErrorType = ex.GetType().FullName ?? ex.GetType().Name;
            }
        }

        return new CustomizePlusApiStatus(
            loaded,
            installedVersion,
            versionInvokeSuccess,
            breaking,
            feature,
            versionErrorType,
            validInvokeSuccess,
            valid,
            validErrorType);
    }

    public bool TryValidateApiForMutation(out string version, out string error)
    {
        version = string.Empty;
        error = string.Empty;

        var installed = pluginInterface.InstalledPlugins
            .FirstOrDefault(p => p.IsLoaded && string.Equals(p.InternalName, InternalName, StringComparison.Ordinal));
        if (installed is null)
        {
            error = "CustomizePlusNotLoaded";
            return false;
        }

        version = installed.Version.ToString();

        try
        {
            var api = apiVersion.InvokeFunc();
            if (api.Item1 != ExpectedBreakingApi)
            {
                error = $"UnsupportedBreakingApi({api.Item1})";
                return false;
            }

            if (!isValid.InvokeFunc())
            {
                error = "CustomizePlusApiInvalid";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().GetType().FullName ?? ex.GetType().FullName ?? ex.GetType().Name;
            return false;
        }
    }

    public CustomizePlusProfileIpcResult GetActiveProfileId(ushort objectIndex)
    {
        try
        {
            var result = getActiveProfileId.InvokeFunc(objectIndex);
            return new CustomizePlusProfileIpcResult(true, result.Item1, result.Item2, string.Empty);
        }
        catch (Exception ex)
        {
            return new CustomizePlusProfileIpcResult(
                false,
                -1,
                null,
                ex.GetType().FullName ?? ex.GetType().Name);
        }
    }

    public CustomizePlusProfileIpcResult SetTemporaryProfile(ushort objectIndex, string profileJson)
    {
        try
        {
            var result = setTemporaryProfile.InvokeFunc(objectIndex, profileJson);
            return new CustomizePlusProfileIpcResult(true, result.Item1, result.Item2, string.Empty);
        }
        catch (Exception ex)
        {
            return new CustomizePlusProfileIpcResult(
                false,
                -1,
                null,
                ex.GetBaseException().GetType().FullName ?? ex.GetType().FullName ?? ex.GetType().Name);
        }
    }

    public CustomizePlusDeleteIpcResult DeleteTemporaryProfileByUniqueId(Guid profileId)
    {
        try
        {
            return new CustomizePlusDeleteIpcResult(true, deleteTemporaryProfileByUniqueId.InvokeFunc(profileId), string.Empty);
        }
        catch (Exception ex)
        {
            return new CustomizePlusDeleteIpcResult(
                false,
                -1,
                ex.GetBaseException().GetType().FullName ?? ex.GetType().FullName ?? ex.GetType().Name);
        }
    }

    public bool TryInspectPrivateTarget(
        ushort objectIndex,
        out CustomizePlusTargetInspection inspection,
        out string error)
    {
        inspection = CustomizePlusTargetInspection.Empty;
        error = string.Empty;

        if (!TryFindAssembly(out var assembly, out var assemblyError))
        {
            error = assemblyError;
            return false;
        }

        if (!TryFindPluginInstance(assembly, out var pluginInstance, out var instanceError))
        {
            error = instanceError;
            return false;
        }

        var gameObjectServiceType = assembly.GetType("CustomizePlus.Game.Services.GameObjectService", false, false);
        if (gameObjectServiceType is null ||
            !TryResolveService(pluginInstance, gameObjectServiceType, out var gameObjectService, out _))
        {
            error = "GameObjectServiceNotResolved";
            return false;
        }

        var actorObjectManager = GetMemberValue(gameObjectService, "_objectManager") ?? GetMemberValue(gameObjectService, "ObjectManager");
        if (actorObjectManager is null)
        {
            var actorObjectManagerType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Penumbra.GameData.Interop.ActorObjectManager", false, false))
                .FirstOrDefault(t => t is not null);
            if (actorObjectManagerType is null ||
                !TryResolveService(pluginInstance, actorObjectManagerType, out actorObjectManager, out _))
            {
                error = "ActorObjectManagerNotResolved";
                return false;
            }
        }

        if (!TryFindIdentifierGroupForObjectIndex(
                actorObjectManager,
                objectIndex,
                out var identifier,
                out var identifierGroupObjectCount))
        {
            error = "Private447IdentifierNotFound";
            return false;
        }

        var identifierType = ReadEnumMemberName(identifier, "Type");
        var specialActor = ReadEnumMemberName(identifier, "Special");
        var identifierValid = ReadBoolMemberValue(identifier, "IsValid");

        var method = gameObjectServiceType.GetMethod(
            "GetTrueActorForSpecialTypeActor",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (method is null)
        {
            error = "SpecialResolverNotFound";
            return false;
        }

        object? tuple;
        try
        {
            tuple = method.Invoke(gameObjectService, new[] { identifier });
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().GetType().Name;
            return false;
        }

        if (tuple is null)
        {
            error = "SpecialResolverReturnedNull";
            return false;
        }

        var resolved = GetMemberValue(tuple, "Item1");
        if (resolved is null)
        {
            error = "ResolvedIdentifierUnreadable";
            return false;
        }

        var resolvedIdentifierType = ReadEnumMemberName(resolved, "Type");
        var resolvedSpecialActor = ReadEnumMemberName(resolved, "Special");
        var resolvedIdentifierValid = ReadBoolMemberValue(resolved, "IsValid");
        var resolutionChangedIdentity = !Equals(identifier, resolved);

        var profileManagerType = assembly.GetType("CustomizePlus.Profiles.ProfileManager", false, false);
        if (profileManagerType is null ||
            !TryResolveService(pluginInstance, profileManagerType, out var profileManager, out _))
        {
            error = "ProfileManagerNotResolved";
            return false;
        }

        if (!TryFindTemporaryProfilesForSpecialCard8(profileManager, out var temporaryIds, out var profileError))
        {
            error = profileError;
            return false;
        }

        inspection = new CustomizePlusTargetInspection(
            identifierType,
            specialActor,
            identifierValid,
            resolvedIdentifierType,
            resolvedSpecialActor,
            resolvedIdentifierValid,
            resolutionChangedIdentity,
            identifierGroupObjectCount,
            temporaryIds);
        return true;
    }

    public CustomizePlusIdentityInspection InspectInstalledIdentity(ushort objectIndex)
    {
        var success = false;
        var stage = "start";
        var assemblyName = string.Empty;
        var assemblyVersion = string.Empty;
        var serviceResolution = string.Empty;
        var objectManagerResolution = string.Empty;
        var identifierType = string.Empty;
        var specialActor = string.Empty;
        var identifierValid = false;
        var resolvedIdentifierType = string.Empty;
        var resolvedSpecialActor = string.Empty;
        var resolvedIdentifierValid = false;
        var specialResult = string.Empty;
        var resolutionChangedIdentity = false;
        var detail = string.Empty;

        try
        {
            stage = "assembly";
            if (!TryFindAssembly(out var assembly, out var assemblyError))
            {
                detail = assemblyError;
                return Result();
            }
            assemblyName = assembly.GetName().Name ?? string.Empty;
            assemblyVersion = assembly.GetName().Version?.ToString() ?? string.Empty;

            stage = "plugin-instance";
            if (!TryFindPluginInstance(assembly, out var pluginInstance, out var instanceError))
            {
                detail = instanceError;
                return Result();
            }

            stage = "service-type";
            var gameObjectServiceType = assembly.GetType("CustomizePlus.Game.Services.GameObjectService", false, false);
            if (gameObjectServiceType is null)
            {
                detail = "Installed Customize+ GameObjectService type was not resolved.";
                return Result();
            }

            stage = "game-object-service";
            if (!TryResolveService(pluginInstance, gameObjectServiceType, out var gameObjectService, out serviceResolution))
            {
                detail = "Installed Customize+ GameObjectService was not reachable through its ServiceManager or bounded object graph.";
                return Result();
            }

            stage = "actor-object-manager";
            var actorObjectManager = GetMemberValue(gameObjectService, "_objectManager") ?? GetMemberValue(gameObjectService, "ObjectManager");
            if (actorObjectManager is not null)
            {
                objectManagerResolution = "GameObjectService._objectManager";
            }
            else
            {
                var actorObjectManagerType = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetType("Penumbra.GameData.Interop.ActorObjectManager", false, false))
                    .FirstOrDefault(t => t is not null);
                if (actorObjectManagerType is null ||
                    !TryResolveService(pluginInstance, actorObjectManagerType, out actorObjectManager, out objectManagerResolution))
                {
                    detail = "Customize+ ActorObjectManager was not reachable from GameObjectService or its ServiceManager.";
                    return Result();
                }
            }

            stage = "target-identifier";
            if (!TryFindIdentifierForObjectIndex(actorObjectManager, objectIndex, out var identifier))
            {
                detail = "Customize+ ActorObjectManager did not expose an identifier group containing private object index 447.";
                return Result();
            }

            identifierType = ReadEnumMemberName(identifier, "Type");
            specialActor = ReadEnumMemberName(identifier, "Special");
            identifierValid = ReadBoolMemberValue(identifier, "IsValid");

            stage = "true-special-resolution";
            var method = gameObjectServiceType.GetMethod(
                "GetTrueActorForSpecialTypeActor",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (method is null)
            {
                detail = "GetTrueActorForSpecialTypeActor was not found on the installed Customize+ GameObjectService.";
                return Result();
            }

            var tuple = method.Invoke(gameObjectService, new[] { identifier });
            if (tuple is null)
            {
                detail = "GetTrueActorForSpecialTypeActor returned null.";
                return Result();
            }

            var resolved = GetMemberValue(tuple, "Item1");
            var result = GetMemberValue(tuple, "Item2");
            if (resolved is null || result is null)
            {
                detail = "GetTrueActorForSpecialTypeActor result tuple could not be read.";
                return Result();
            }

            resolvedIdentifierType = ReadEnumMemberName(resolved, "Type");
            resolvedSpecialActor = ReadEnumMemberName(resolved, "Special");
            resolvedIdentifierValid = ReadBoolMemberValue(resolved, "IsValid");
            specialResult = result.GetType().IsEnum ? Enum.GetName(result.GetType(), result) ?? "<unnamed>" : result.ToString() ?? string.Empty;
            resolutionChangedIdentity = !Equals(identifier, resolved);
            success = true;
            stage = "complete";
            return Result();
        }
        catch (Exception ex)
        {
            detail = ex.GetBaseException().GetType().FullName ?? ex.GetType().FullName ?? ex.GetType().Name;
            stage = $"{stage}-exception";
            return Result();
        }

        CustomizePlusIdentityInspection Result() => new(
            success,
            stage,
            assemblyName,
            assemblyVersion,
            serviceResolution,
            objectManagerResolution,
            identifierType,
            specialActor,
            identifierValid,
            resolvedIdentifierType,
            resolvedSpecialActor,
            resolvedIdentifierValid,
            specialResult,
            resolutionChangedIdentity,
            detail);
    }

    private bool TryFindAssembly(out Assembly assembly, out string error)
    {
        assembly = null!;
        error = string.Empty;

        foreach (var candidate in AppDomain.CurrentDomain.GetAssemblies())
        {
            IExposedPlugin? exposed;
            try { exposed = pluginInterface.GetPlugin(candidate); }
            catch { continue; }
            if (exposed is null || !exposed.IsLoaded)
                continue;
            if (!string.Equals(exposed.InternalName, InternalName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(exposed.Name, "Customize+", StringComparison.OrdinalIgnoreCase))
                continue;
            assembly = candidate;
            return true;
        }

        error = "No loaded assembly was mapped by Dalamud to Customize+.";
        return false;
    }

    private bool TryFindPluginInstance(Assembly assembly, out object pluginInstance, out string error)
    {
        pluginInstance = null!;
        error = string.Empty;

        var exposedObjects = pluginInterface.InstalledPlugins
            .Where(p => p.IsLoaded && string.Equals(p.InternalName, InternalName, StringComparison.OrdinalIgnoreCase))
            .Cast<object>();
        foreach (var root in exposedObjects)
        {
            if (TryFindObjectInGraph(root, assembly, out pluginInstance))
                return true;
        }

        error = "Customize+ assembly was loaded, but its IDalamudPlugin instance was not reachable from the exposed plugin object graph.";
        return false;
    }

    private static bool TryResolveService(
        object pluginInstance,
        Type serviceType,
        out object service,
        out string resolution)
    {
        service = null!;
        resolution = string.Empty;

        var serviceManager = GetMemberValue(pluginInstance, "_services") ?? GetMemberValue(pluginInstance, "Services");
        if (serviceManager is not null)
        {
            if (serviceType.IsInstanceOfType(serviceManager))
            {
                service = serviceManager;
                resolution = "ServiceManagerDirect";
                return true;
            }

            if (serviceManager is IServiceProvider directProvider)
            {
                try
                {
                    var candidate = directProvider.GetService(serviceType);
                    if (candidate is not null)
                    {
                        service = candidate;
                        resolution = "ServiceManagerIServiceProvider";
                        return true;
                    }
                }
                catch { }
            }

            foreach (var method in serviceManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (!string.Equals(method.Name, "GetService", StringComparison.Ordinal) &&
                    !string.Equals(method.Name, "GetRequiredService", StringComparison.Ordinal))
                    continue;

                try
                {
                    object? candidate = null;
                    var parameters = method.GetParameters();
                    if (method.IsGenericMethodDefinition && method.GetGenericArguments().Length == 1 && parameters.Length == 0)
                    {
                        candidate = method.MakeGenericMethod(serviceType).Invoke(serviceManager, null);
                    }
                    else if (!method.IsGenericMethod && parameters.Length == 1 && parameters[0].ParameterType == typeof(Type))
                    {
                        candidate = method.Invoke(serviceManager, new object[] { serviceType });
                    }

                    if (candidate is not null && serviceType.IsInstanceOfType(candidate))
                    {
                        service = candidate;
                        resolution = $"ServiceManager.{method.Name}";
                        return true;
                    }
                }
                catch { }
            }

            if (TryFindServiceThroughProviderGraph(serviceManager, serviceType, out service))
            {
                resolution = "ServiceManagerProviderGraph";
                return true;
            }

            if (TryFindAssignableObjectInGraph(serviceManager, serviceType, out service))
            {
                resolution = "ServiceManagerObjectGraph";
                return true;
            }
        }

        if (TryFindServiceThroughProviderGraph(pluginInstance, serviceType, out service))
        {
            resolution = "PluginProviderGraph";
            return true;
        }

        if (TryFindAssignableObjectInGraph(pluginInstance, serviceType, out service))
        {
            resolution = "PluginObjectGraph";
            return true;
        }

        return false;
    }

    private static bool TryFindServiceThroughProviderGraph(object root, Type serviceType, out object service)
    {
        service = null!;
        var queue = new Queue<(object Value, int Depth)>();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        queue.Enqueue((root, 0));

        while (queue.Count > 0 && visited.Count < MaxGraphObjects)
        {
            var (value, depth) = queue.Dequeue();
            if (!visited.Add(value))
                continue;

            if (value is IServiceProvider provider)
            {
                try
                {
                    var candidate = provider.GetService(serviceType);
                    if (candidate is not null && serviceType.IsInstanceOfType(candidate))
                    {
                        service = candidate;
                        return true;
                    }
                }
                catch { }
            }

            if (depth >= MaxObjectGraphDepth || IsLeafType(value.GetType()))
                continue;

            foreach (var field in value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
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

    private static bool TryFindAssignableObjectInGraph(object root, Type targetType, out object found)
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

            if (targetType.IsInstanceOfType(value))
            {
                found = value;
                return true;
            }

            if (depth >= MaxObjectGraphDepth || IsLeafType(value.GetType()))
                continue;

            foreach (var field in value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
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

    private static bool TryFindIdentifierGroupForObjectIndex(
        object actorObjectManager,
        ushort objectIndex,
        out object identifier,
        out int groupObjectCount)
    {
        identifier = null!;
        groupObjectCount = -1;

        if (actorObjectManager is not IEnumerable groups)
            return false;

        foreach (var group in groups)
        {
            if (group is null)
                continue;

            var key = GetMemberValue(group, "Key");
            var value = GetMemberValue(group, "Value");
            var objects = GetMemberValue(value, "Objects") as IEnumerable;
            if (key is null || objects is null)
                continue;

            var count = 0;
            var found = false;
            foreach (var actor in objects)
            {
                if (actor is null)
                    continue;

                count++;
                var index = GetMemberValue(actor, "Index");
                var raw = GetMemberValue(index, "Index") ?? index;
                if (TryConvertInt32(raw, out var parsed) && parsed == objectIndex)
                    found = true;
            }

            if (!found)
                continue;

            identifier = key;
            groupObjectCount = count;
            return true;
        }

        return false;
    }

    private static bool TryFindIdentifierForObjectIndex(object actorObjectManager, ushort objectIndex, out object identifier)
    {
        identifier = null!;
        if (actorObjectManager is not IEnumerable groups)
            return false;

        foreach (var group in groups)
        {
            if (group is null)
                continue;

            var key = GetMemberValue(group, "Key");
            var value = GetMemberValue(group, "Value");
            var objects = GetMemberValue(value, "Objects") as IEnumerable;
            if (key is null || objects is null)
                continue;

            foreach (var actor in objects)
            {
                if (actor is null)
                    continue;

                var index = GetMemberValue(actor, "Index");
                var raw = GetMemberValue(index, "Index") ?? index;
                if (TryConvertInt32(raw, out var parsed) && parsed == objectIndex)
                {
                    identifier = key;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryFindTemporaryProfilesForSpecialCard8(
        object profileManager,
        out List<Guid> profileIds,
        out string error)
    {
        profileIds = [];
        error = string.Empty;

        var profiles = GetMemberValue(profileManager, "Profiles") as IEnumerable;
        if (profiles is null)
        {
            error = "ProfileListUnreadable";
            return false;
        }

        try
        {
            foreach (var profile in profiles)
            {
                if (profile is null || !ReadBoolMemberValue(profile, "IsTemporary"))
                    continue;

                var characters = GetMemberValue(profile, "Characters") as IEnumerable;
                if (characters is null)
                    continue;

                var targetsCard8 = false;
                foreach (var character in characters)
                {
                    if (character is null)
                        continue;

                    if (string.Equals(ReadEnumMemberName(character, "Type"), "Special", StringComparison.Ordinal) &&
                        string.Equals(ReadEnumMemberName(character, "Special"), "Card8", StringComparison.Ordinal))
                    {
                        targetsCard8 = true;
                        break;
                    }
                }

                if (!targetsCard8)
                    continue;

                var uniqueId = GetMemberValue(profile, "UniqueId");
                if (uniqueId is not Guid guid || guid == Guid.Empty)
                {
                    error = "TemporaryProfileGuidUnreadable";
                    return false;
                }

                profileIds.Add(guid);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().GetType().Name;
            profileIds.Clear();
            return false;
        }
    }

    private static bool TryConvertInt32(object? value, out int parsed)
    {
        parsed = 0;
        if (value is null)
            return false;
        try
        {
            parsed = Convert.ToInt32(value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadEnumMemberName(object target, string memberName)
    {
        var value = GetMemberValue(target, memberName);
        if (value is null)
            return string.Empty;
        var type = value.GetType();
        return type.IsEnum ? Enum.GetName(type, value) ?? "<unnamed>" : value.ToString() ?? string.Empty;
    }

    private static bool ReadBoolMemberValue(object target, string memberName)
    {
        var value = GetMemberValue(target, memberName);
        return value is bool flag && flag;
    }

    private static object? GetMemberValue(object? value, string memberName)
    {
        if (value is null)
            return null;

        var type = value.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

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

    private static bool IsLeafType(Type type)
        => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) ||
           type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) ||
           type == typeof(Guid) || type == typeof(IntPtr) || type == typeof(UIntPtr) || type.IsPointer;
}

internal readonly record struct CustomizePlusApiStatus(
    bool Loaded,
    string InstalledVersion,
    bool VersionInvokeSuccess,
    int Breaking,
    int Feature,
    string VersionErrorType,
    bool ValidInvokeSuccess,
    bool IsValid,
    string ValidErrorType)
{
    public bool BreakingSupported => VersionInvokeSuccess && Breaking == CustomizePlusClient.ExpectedBreakingApi;
}

internal readonly record struct CustomizePlusProfileIpcResult(
    bool InvokeSuccess,
    int ResultCode,
    Guid? ProfileId,
    string ErrorType);

internal readonly record struct CustomizePlusDeleteIpcResult(
    bool InvokeSuccess,
    int ResultCode,
    string ErrorType);

internal sealed record CustomizePlusTargetInspection(
    string IdentifierType,
    string SpecialActor,
    bool IdentifierValid,
    string ResolvedIdentifierType,
    string ResolvedSpecialActor,
    bool ResolvedIdentifierValid,
    bool ResolutionChangedIdentity,
    int IdentifierGroupObjectCount,
    List<Guid> TemporaryProfileIds)
{
    public static CustomizePlusTargetInspection Empty { get; } =
        new(string.Empty, string.Empty, false, string.Empty, string.Empty, false, false, -1, []);
}

internal readonly record struct CustomizePlusIdentityInspection(
    bool Success,
    string Stage,
    string AssemblyName,
    string AssemblyVersion,
    string ServiceResolution,
    string ObjectManagerResolution,
    string IdentifierType,
    string SpecialActor,
    bool IdentifierValid,
    string ResolvedIdentifierType,
    string ResolvedSpecialActor,
    bool ResolvedIdentifierValid,
    string SpecialResult,
    bool ResolutionChangedIdentity,
    string Detail);
