using System;
using System.Numerics;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace GposeCast.Services;

/// <summary>
/// Narrow Brio IPC boundary used by the Pose Browser.
/// </summary>
/// <remarks>
/// GPose Cast deliberately talks only to Brio's public IPC surface. The current Brio API is v3,
/// while the small v2 fallback keeps the provider usable with older supported Brio builds without
/// leaking version-specific labels or argument ordering into the rest of the plugin.
/// </remarks>
public sealed class BrioPoseProvider
{
    private const string BrioInternalName = "Brio";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICallGateSubscriber<(int, int)> apiVersionSubscriber;

    // Brio API v3 pose IPC.
    private readonly ICallGateSubscriber<IGameObject, string, bool> v3LoadPoseFromFile;
    private readonly ICallGateSubscriber<IGameObject, bool, string, bool> v3LoadPoseFromJson;
    private readonly ICallGateSubscriber<IGameObject, string?> v3GetPoseAsJson;
    private readonly ICallGateSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)> v3GetModelTransform;
    private readonly ICallGateSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool> v3SetModelTransform;

    // Legacy Brio API v2 pose IPC.
    private readonly ICallGateSubscriber<IGameObject, string, bool> v2LoadPoseFromFile;
    private readonly ICallGateSubscriber<IGameObject, string, bool, bool> v2LoadPoseFromJson;
    private readonly ICallGateSubscriber<IGameObject, string> v2GetPoseAsJson;
    private readonly ICallGateSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)> v2GetModelTransform;
    private readonly ICallGateSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool> v2SetModelTransform;

    private long lastVersionCheckTicks;
    private (int Major, int Minor)? cachedApiVersion;

    public BrioPoseProvider(IDalamudPluginInterface pluginInterface)
    {
        this.pluginInterface = pluginInterface;
        apiVersionSubscriber = pluginInterface.GetIpcSubscriber<(int, int)>("Brio.ApiVersion");

        v3LoadPoseFromFile = pluginInterface.GetIpcSubscriber<IGameObject, string, bool>("Brio.LoadPoseFromFile.V3");
        v3LoadPoseFromJson = pluginInterface.GetIpcSubscriber<IGameObject, bool, string, bool>("Brio.LoadPoseFromJson.V3");
        v3GetPoseAsJson = pluginInterface.GetIpcSubscriber<IGameObject, string?>("Brio.GetPoseAsJson.V3");
        v3GetModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)>("Brio.GetModelTransform.V3");
        v3SetModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool>("Brio.SetModelTransform.V3");

        v2LoadPoseFromFile = pluginInterface.GetIpcSubscriber<IGameObject, string, bool>("Brio.Actor.Pose.LoadFromFile");
        v2LoadPoseFromJson = pluginInterface.GetIpcSubscriber<IGameObject, string, bool, bool>("Brio.Actor.Pose.LoadFromJson");
        v2GetPoseAsJson = pluginInterface.GetIpcSubscriber<IGameObject, string>("Brio.Actor.Pose.GetPoseAsJson");
        v2GetModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)>("Brio.Actor.GetModelTransform");
        v2SetModelTransform = pluginInterface.GetIpcSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool>("Brio.Actor.SetModelTransform");
    }

    public bool IsAvailable => pluginInterface.InstalledPlugins.Any(plugin =>
        plugin.IsLoaded && string.Equals(plugin.InternalName, BrioInternalName, StringComparison.Ordinal));

    public bool TryGetApiVersion(out (int Major, int Minor) version)
    {
        version = default;
        if (!IsAvailable)
        {
            cachedApiVersion = null;
            lastVersionCheckTicks = 0;
            return false;
        }

        var now = Environment.TickCount64;
        if (cachedApiVersion is { } cached && now - lastVersionCheckTicks < 5_000)
        {
            version = cached;
            return true;
        }

        lastVersionCheckTicks = now;
        try
        {
            version = apiVersionSubscriber.InvokeFunc();
            cachedApiVersion = version;
            return true;
        }
        catch (Exception ex)
        {
            cachedApiVersion = null;
            Plugin.Log.Verbose(ex, "Gpose Cast: Brio is loaded but its API version could not be queried.");
            return false;
        }
    }

    /// <summary>Exports the actor's exact current Brio pose state as JSON for later restoration.</summary>
    public bool TryGetPoseAsJson(IGameObject actor, out string poseJson, out string error)
    {
        poseJson = string.Empty;
        if (!TryGetSupportedApiMajor(out var major, out error))
            return false;

        try
        {
            string? result = major switch
            {
                3 => v3GetPoseAsJson.InvokeFunc(actor),
                2 => v2GetPoseAsJson.InvokeFunc(actor),
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(result))
            {
                error = "Brio could not export the selected actor's current pose.";
                return false;
            }

            poseJson = result;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Brio failed to export the selected actor's current pose.";
            Plugin.Log.Warning(ex, "Gpose Cast: Brio pose export failed.");
            return false;
        }
    }

    /// <summary>Loads a standard .pose file onto the actor through Brio's public IPC.</summary>
    public bool TryLoadPoseFromFile(IGameObject actor, string path, out string error)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "No pose file was selected.";
            return false;
        }

        if (!TryGetSupportedApiMajor(out var major, out error))
            return false;

        try
        {
            var success = major switch
            {
                3 => v3LoadPoseFromFile.InvokeFunc(actor, path),
                2 => v2LoadPoseFromFile.InvokeFunc(actor, path),
                _ => false,
            };

            if (!success)
            {
                error = "Brio rejected the selected pose file.";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Brio failed while loading the selected pose file.";
            Plugin.Log.Warning(ex, $"Gpose Cast: Brio pose-file load failed for {path}.");
            return false;
        }
    }

    /// <summary>Loads a previously exported standard pose JSON string back onto the actor.</summary>
    public bool TryLoadPoseFromJson(IGameObject actor, string poseJson, out string error)
    {
        if (string.IsNullOrWhiteSpace(poseJson))
        {
            error = "The saved original pose is empty.";
            return false;
        }

        if (!TryGetSupportedApiMajor(out var major, out error))
            return false;

        try
        {
            // V3 deliberately places the legacy-format flag before the JSON payload at the IPC gate.
            // V2 uses the older actor, json, legacy ordering.
            var success = major switch
            {
                3 => v3LoadPoseFromJson.InvokeFunc(actor, false, poseJson),
                2 => v2LoadPoseFromJson.InvokeFunc(actor, poseJson, false),
                _ => false,
            };

            if (!success)
            {
                error = "Brio rejected the saved original pose.";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Brio failed while restoring the saved original pose.";
            Plugin.Log.Warning(ex, "Gpose Cast: Brio pose-JSON restore failed.");
            return false;
        }
    }

    /// <summary>
    /// Captures Brio's model transform separately from the skeletal pose. This lets Restore put an
    /// actor back exactly even when a browsed pose also changes root position/rotation/scale.
    /// </summary>
    public bool TryGetModelTransform(
        IGameObject actor,
        out Vector3? position,
        out Quaternion? rotation,
        out Vector3? scale,
        out string error)
    {
        position = null;
        rotation = null;
        scale = null;

        if (!TryGetSupportedApiMajor(out var major, out error))
            return false;

        try
        {
            var result = major switch
            {
                3 => v3GetModelTransform.InvokeFunc(actor),
                2 => v2GetModelTransform.InvokeFunc(actor),
                _ => default,
            };

            position = result.Item1;
            rotation = result.Item2;
            scale = result.Item3;

            if (!position.HasValue && !rotation.HasValue && !scale.HasValue)
            {
                error = "Brio could not read the selected actor's model transform.";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Brio failed to read the selected actor's model transform.";
            Plugin.Log.Warning(ex, "Gpose Cast: Brio model-transform export failed.");
            return false;
        }
    }

    /// <summary>Restores an absolute model transform captured at the start of a preview session.</summary>
    public bool TrySetModelTransform(
        IGameObject actor,
        Vector3? position,
        Quaternion? rotation,
        Vector3? scale,
        out string error)
    {
        if (!TryGetSupportedApiMajor(out var major, out error))
            return false;

        try
        {
            // V3 calls the final flag relativeMode and V2 calls it additive. false means absolute in both.
            var success = major switch
            {
                3 => v3SetModelTransform.InvokeFunc(actor, position, rotation, scale, false),
                2 => v2SetModelTransform.InvokeFunc(actor, position, rotation, scale, false),
                _ => false,
            };

            if (!success)
            {
                error = "Brio could not restore the actor's original model transform.";
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = "Brio failed while restoring the actor's original model transform.";
            Plugin.Log.Warning(ex, "Gpose Cast: Brio model-transform restore failed.");
            return false;
        }
    }

    private bool TryGetSupportedApiMajor(out int major, out string error)
    {
        major = 0;
        if (!IsAvailable)
        {
            error = "Brio is not loaded.";
            return false;
        }

        if (!TryGetApiVersion(out var version))
        {
            error = "Brio is loaded, but its API version could not be queried.";
            return false;
        }

        if (version.Major is not (2 or 3))
        {
            error = $"Brio API {version.Major}.{version.Minor} is not supported by this GPose Cast build.";
            return false;
        }

        major = version.Major;
        error = string.Empty;
        return true;
    }
}
