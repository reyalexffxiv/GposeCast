using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace GposeCast.Services;

/// <summary>
/// Tracks GPose state transitions using Dalamud's client-state API.
/// </summary>
public sealed class GposeStateService
{
    private readonly IClientState clientState;
    private bool lastKnownState;

    /// <summary>Creates a GPose state tracker.</summary>
    public GposeStateService(IClientState clientState)
    {
        this.clientState = clientState;
        lastKnownState = IsInGpose;
    }

    /// <summary>
    /// Returns true only while both Dalamud and the game's native GPose state still agree that
    /// GPose is active. During exit the native state can fall first while IClientState.IsGPosing
    /// remains true for a short teardown window; treating that window as active can make preview
    /// code touch actors that FFXIV is already destroying.
    /// </summary>
    public bool IsInGpose
    {
        get
        {
            if (!clientState.IsGPosing)
                return false;

            try
            {
                return GameMain.IsInGPose();
            }
            catch
            {
                // Keep the maintained Dalamud state as the safe fallback if the native query is
                // temporarily unavailable on a future game/API transition.
                return clientState.IsGPosing;
            }
        }
    }

    /// <summary>
    /// Updates the cached GPose state and returns transition flags.
    /// </summary>
    public (bool Entered, bool Left) UpdateAndCheckTransition()
    {
        var current = IsInGpose;
        var entered = current && !lastKnownState;
        var left = !current && lastKnownState;
        lastKnownState = current;
        return (entered, left);
    }
}
