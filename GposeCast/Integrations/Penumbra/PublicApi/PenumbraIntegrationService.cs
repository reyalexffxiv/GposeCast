using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin;
using Penumbra.Api.IpcSubscribers;

namespace GposeCast.Integrations.Penumbra.PublicApi;

/// <summary>
/// Public Penumbra IPC used to capture the selected actor's effective resource redirects and meta
/// manipulations before the private preview is created.
/// </summary>
public sealed class PenumbraIntegrationService
{
    private const string PenumbraInternalName = "Penumbra";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly GetCollectionForObject getCollectionForObject;
    private readonly GetGameObjectResourcePaths getGameObjectResourcePaths;
    private readonly GetMetaManipulations getMetaManipulations;

    public PenumbraIntegrationService(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        getCollectionForObject = new GetCollectionForObject(pluginInterface);
        getGameObjectResourcePaths = new GetGameObjectResourcePaths(pluginInterface);
        getMetaManipulations = new GetMetaManipulations(pluginInterface);
    }

    public bool IsAvailable => pluginInterface.InstalledPlugins.Any(plugin =>
        plugin.IsLoaded && string.Equals(plugin.InternalName, PenumbraInternalName, StringComparison.Ordinal));

    public bool TryCaptureEffectiveResourceMirror(
        int sourceObjectIndex,
        out PenumbraResourceMirrorSnapshot snapshot,
        out string error)
    {
        snapshot = default;

        if (!IsAvailable)
        {
            error = "Penumbra is not loaded.";
            return false;
        }

        if ((uint)sourceObjectIndex > ushort.MaxValue)
        {
            error = $"Source object index {sourceObjectIndex} cannot be queried through Penumbra's resource-tree API.";
            return false;
        }

        Guid sourceCollectionId;
        string sourceCollectionName;
        try
        {
            var collection = getCollectionForObject.Invoke(sourceObjectIndex);
            if (!collection.ObjectValid || collection.EffectiveCollection.Id == Guid.Empty)
            {
                error = "The source actor has no valid effective Penumbra collection.";
                return false;
            }

            sourceCollectionId = collection.EffectiveCollection.Id;
            sourceCollectionName = collection.EffectiveCollection.Name ?? string.Empty;
        }
        catch (Exception ex)
        {
            error = $"Penumbra collection lookup failed for object index {sourceObjectIndex}.";
            Plugin.Log.Warning(ex, $"Gpose Cast: Penumbra collection lookup failed for object index {sourceObjectIndex}.");
            return false;
        }

        try
        {
            var resourceResult = getGameObjectResourcePaths.Invoke(checked((ushort)sourceObjectIndex));
            var groupedPaths = resourceResult.Length > 0 ? resourceResult[0] : null;
            if (groupedPaths is null || groupedPaths.Count == 0)
            {
                error = "Penumbra did not expose a resource tree for the source actor yet.";
                return false;
            }

            var redirects = FlattenResourceRedirects(groupedPaths);
            var metaManipulations = getMetaManipulations.Invoke(sourceObjectIndex) ?? string.Empty;
            if (redirects.Count == 0 && string.IsNullOrWhiteSpace(metaManipulations))
            {
                error = "The source actor exposed no modded resource redirects or meta manipulations to mirror.";
                return false;
            }

            snapshot = new PenumbraResourceMirrorSnapshot(
                sourceCollectionId,
                sourceCollectionName,
                redirects,
                metaManipulations);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Penumbra resource snapshot failed for object index {sourceObjectIndex}.";
            Plugin.Log.Warning(ex, $"Gpose Cast: Penumbra resource snapshot failed for object index {sourceObjectIndex}.");
            return false;
        }
    }

    /// <summary>
    /// Penumbra groups its resource tree by resolved path. The temporary-mod API consumes the
    /// inverse game-path to resolved-path mapping, excluding unmodified resources.
    /// </summary>
    private static Dictionary<string, string> FlattenResourceRedirects(Dictionary<string, HashSet<string>> groupedPaths)
    {
        var redirects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (resolvedPath, gamePaths) in groupedPaths)
        {
            if (string.IsNullOrWhiteSpace(resolvedPath) || gamePaths is null)
                continue;

            foreach (var gamePath in gamePaths)
            {
                if (string.IsNullOrWhiteSpace(gamePath) ||
                    string.Equals(gamePath, resolvedPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                redirects[gamePath] = resolvedPath;
            }
        }

        return redirects;
    }
}

public readonly record struct PenumbraResourceMirrorSnapshot(
    Guid SourceCollectionId,
    string SourceCollectionName,
    Dictionary<string, string> Redirects,
    string MetaManipulations);
