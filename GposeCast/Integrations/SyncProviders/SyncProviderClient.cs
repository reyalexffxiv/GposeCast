using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace GposeCast.Integrations.SyncProviders;

/// <summary>
/// Owns sync-provider IPC and installed-provider discovery. Association and trust policy stay with the caller.
/// </summary>
internal sealed class SyncProviderClient
{
    private const int MaxObjectGraphDepth = 5;
    private const int MaxGraphObjects = 256;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICallGateSubscriber<List<nint>> lightlessHandledAddresses;
    private readonly ICallGateSubscriber<List<nint>> playerSyncHandledAddresses;

    private readonly SyncProviderDefinition[] providers =
    [
        new(
            "Lightless",
            "LightlessSync.GetHandledAddresses",
            ["LightlessSync"],
            ["LightlessSync"],
            ["EnumeratePairs"]),
        new(
            "PlayerSync",
            "PlayerSync.GetHandledAddresses",
            ["MareSempiterne", "PlayerSync"],
            ["MareSynchronos", "PlayerSync"],
            ["GetOnlineUserPairs", "EnumeratePairs", "GetAllPairObjects", "_allClientPairs"]),
    ];

    public IReadOnlyList<SyncProviderDefinition> Providers => providers;
    public SyncProviderDefinition PlayerSync => providers.First(p => string.Equals(p.Name, "PlayerSync", StringComparison.Ordinal));

    public SyncProviderClient(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        lightlessHandledAddresses = pluginInterface.GetIpcSubscriber<List<nint>>("LightlessSync.GetHandledAddresses");
        playerSyncHandledAddresses = pluginInterface.GetIpcSubscriber<List<nint>>("PlayerSync.GetHandledAddresses");
    }

    public bool TryGetHandledAddresses(SyncProviderDefinition provider, out List<nint> addresses, out string error)
    {
        addresses = [];
        error = string.Empty;

        try
        {
            addresses = provider.Name == "Lightless"
                ? lightlessHandledAddresses.InvokeFunc() ?? []
                : playerSyncHandledAddresses.InvokeFunc() ?? [];
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            return false;
        }
    }

    public bool TryFindProviderAssembly(
        SyncProviderDefinition provider,
        out Assembly assembly,
        out string exposedName,
        out string error)
    {
        assembly = null!;
        exposedName = string.Empty;
        error = string.Empty;

        foreach (var candidate in AppDomain.CurrentDomain.GetAssemblies())
        {
            IExposedPlugin? exposed;
            try
            {
                exposed = pluginInterface.GetPlugin(candidate);
            }
            catch
            {
                continue;
            }

            if (exposed is null || !exposed.IsLoaded)
                continue;

            if (!provider.InternalNames.Any(name =>
                    string.Equals(exposed.InternalName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(exposed.Name, name, StringComparison.OrdinalIgnoreCase)))
                continue;

            assembly = candidate;
            exposedName = $"{exposed.Name}/{exposed.InternalName}";
            return true;
        }

        error = $"No loaded assembly mapped by Dalamud to expected plugin names [{string.Join(',', provider.InternalNames)}].";
        return false;
    }

    public bool TryFindPluginInstance(
        Assembly assembly,
        SyncProviderDefinition provider,
        out object pluginInstance,
        out string error)
    {
        pluginInstance = null!;
        error = string.Empty;

        var exposedObjects = pluginInterface.InstalledPlugins
            .Where(p => p.IsLoaded && provider.InternalNames.Any(name =>
                string.Equals(p.InternalName, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            .Cast<object>()
            .ToList();

        foreach (var root in exposedObjects)
        {
            if (TryFindObjectInGraph(root, assembly, out pluginInstance))
                return true;
        }

        // Some provider builds expose a static plugin singleton. Preserve this read-only fallback.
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

        error = "Loaded provider assembly found, but no IDalamudPlugin instance was reachable from the exposed plugin object or static singleton fields.";
        return false;
    }

    public bool TryGetServiceProvider(object pluginInstance, out IServiceProvider serviceProvider, out string error)
    {
        serviceProvider = null!;
        error = string.Empty;

        if (pluginInstance is IServiceProvider direct)
        {
            serviceProvider = direct;
            return true;
        }

        foreach (var candidate in new[]
        {
            GetMemberValue(pluginInstance, "Services"),
            GetMemberValue(GetMemberValue(pluginInstance, "_host"), "Services"),
            GetMemberValue(GetMemberValue(GetMemberValue(pluginInstance, "_lifecycle"), "_host"), "Services"),
        })
        {
            if (candidate is IServiceProvider provider)
            {
                serviceProvider = provider;
                return true;
            }
        }

        error = "Provider plugin instance was found, but its service provider was not reachable through Services/_host/_lifecycle._host.";
        return false;
    }

    public bool TryGetPairManager(
        SyncProviderDefinition provider,
        Assembly assembly,
        IServiceProvider serviceProvider,
        out object pairManager,
        out string pairNamespace,
        out string error)
    {
        pairManager = null!;
        pairNamespace = string.Empty;
        error = string.Empty;

        foreach (var ns in provider.NamespacePrefixes)
        {
            var type = assembly.GetType($"{ns}.PlayerData.Pairs.PairManager", false, false);
            if (type is null)
                continue;

            object? service;
            try { service = serviceProvider.GetService(type); }
            catch { service = null; }
            if (service is null)
                continue;

            pairManager = service;
            pairNamespace = ns;
            return true;
        }

        error = $"PairManager service was not resolved for namespaces [{string.Join(',', provider.NamespacePrefixes)}].";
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

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Cast<Type>();
        }
        catch
        {
            return [];
        }
    }

    private static bool IsLeafType(Type type)
        => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) ||
           type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) ||
           type == typeof(Guid) || type == typeof(IntPtr) || type == typeof(UIntPtr) || type.IsPointer;
}

internal sealed record SyncProviderDefinition(
    string Name,
    string HandledAddressesIpc,
    string[] InternalNames,
    string[] NamespacePrefixes,
    string[] PairAccessors);
