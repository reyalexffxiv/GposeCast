using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace GposeCast.Integrations.Ktisis;

/// <summary>
/// Best-effort Ktisis/KtisisPyon actor-list refresh boundary.
/// </summary>
public sealed class KtisisRefreshClient
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IPluginLog log;

    public KtisisRefreshClient(IDalamudPluginInterface pluginInterface, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.log = log;
    }

    public void RefreshActorList()
    {
        try
        {
            var refreshActors = pluginInterface.GetIpcSubscriber<bool>("Ktisis.RefreshActors");
            if (refreshActors.HasFunction)
                refreshActors.InvokeFunc();
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "Gpose Cast: Ktisis.RefreshActors IPC not available or failed.");
        }
    }
}
