namespace GposeCast.Models;

/// <summary>Resolved backend currently owned by Resolution Manager.</summary>
public enum ResolutionSessionPath
{
    None = 0,

    /// <summary>
    /// A Windows display mode exposed by the active monitor/GPU driver. Borderless desktop, client,
    /// render surface, UI and mouse coordinates stay aligned while Hi-Res is active.
    /// </summary>
    DisplayMode = 1,

    /// <summary>
    /// KtisisPyon-style render-only Hi-Res output. Windows stays at the current desktop mode while only
    /// FFXIV's render target is temporarily raised, then the user toggles back after the screenshot.
    /// </summary>
    HiResOutput = 2,
}
