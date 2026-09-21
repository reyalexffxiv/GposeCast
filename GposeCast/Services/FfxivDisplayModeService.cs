using Dalamud.Game.Config;
using Dalamud.Plugin.Services;

namespace GposeCast.Services;

/// <summary>
/// Reads and temporarily changes FFXIV's display mode through Dalamud's maintained game-config API.
/// Numeric ScreenMode values are the values used by FFXIV.cfg:
/// 0 = Windowed, 1 = Full Screen, 2 = Borderless Windowed.
/// </summary>
internal sealed class FfxivDisplayModeService
{
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;

    public FfxivDisplayModeService(IGameConfig gameConfig, IPluginLog log)
    {
        this.gameConfig = gameConfig;
        this.log = log;
    }

    public bool TryGetMode(out FfxivDisplayMode mode, out string? error)
    {
        mode = FfxivDisplayMode.Unknown;
        error = null;

        try
        {
            if (!gameConfig.TryGet(SystemConfigOption.ScreenMode, out uint value))
            {
                error = "Dalamud could not read FFXIV's current screen mode.";
                return false;
            }

            mode = value switch
            {
                0 => FfxivDisplayMode.Windowed,
                1 => FfxivDisplayMode.FullScreen,
                2 => FfxivDisplayMode.Borderless,
                _ => FfxivDisplayMode.Unknown,
            };

            if (mode == FfxivDisplayMode.Unknown)
            {
                error = $"FFXIV reported an unknown screen mode value ({value}).";
                return false;
            }

            return true;
        }
        catch (System.Exception ex)
        {
            error = $"Could not read FFXIV's current screen mode: {ex.Message}";
            log.Warning(ex, "Gpose Cast: failed to read FFXIV ScreenMode.");
            return false;
        }
    }

    /// <summary>
    /// Requests a temporary ScreenMode change. Resolution Manager restores the original mode
    /// when the high-resolution session ends; it does not treat the temporary mode as a user preference.
    /// </summary>
    public bool TrySetMode(FfxivDisplayMode mode, out string? error)
    {
        error = null;

        if (mode is FfxivDisplayMode.Unknown)
        {
            error = "Cannot set an unknown FFXIV display mode.";
            return false;
        }

        try
        {
            gameConfig.Set(SystemConfigOption.ScreenMode, (uint)mode);
            return true;
        }
        catch (System.Exception ex)
        {
            error = $"Could not change FFXIV's screen mode: {ex.Message}";
            log.Warning(ex, $"Gpose Cast: failed to set FFXIV ScreenMode to {mode}.");
            return false;
        }
    }
}

public enum FfxivDisplayMode
{
    Unknown = -1,
    Windowed = 0,
    FullScreen = 1,
    Borderless = 2,
}
