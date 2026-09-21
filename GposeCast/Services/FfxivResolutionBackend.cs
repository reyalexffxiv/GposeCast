using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Small native boundary around FFXIV's graphics device resolution request fields.
/// Keeping all game-struct access here makes future ClientStructs changes local to one file.
/// </summary>
internal sealed unsafe class FfxivResolutionBackend
{
    private readonly IPluginLog log;

    public FfxivResolutionBackend(IPluginLog log)
    {
        this.log = log;
    }

    /// <summary>Reads the resolution currently reported by FFXIV's graphics device.</summary>
    public bool TryGetCurrentResolution(out ResolutionSize resolution, out string? error)
    {
        resolution = default;
        error = null;

        try
        {
            var device = Device.Instance();
            if (device == null)
            {
                error = "FFXIV graphics device is not ready.";
                return false;
            }

            if (device->Width == 0 || device->Height == 0)
            {
                error = "FFXIV reported an invalid render resolution.";
                return false;
            }

            resolution = new ResolutionSize((int)device->Width, (int)device->Height);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not read FFXIV render resolution: {ex.Message}";
            log.Warning(ex, "Gpose Cast: failed to read FFXIV render resolution.");
            return false;
        }
    }

    /// <summary>
    /// Requests a render-resolution change through the maintained FFXIVClientStructs Device fields.
    /// </summary>
    public bool TryRequestResolution(ResolutionSize resolution, out string? error)
    {
        error = null;

        try
        {
            var device = Device.Instance();
            if (device == null)
            {
                error = "FFXIV graphics device is not ready.";
                return false;
            }

            device->NewWidth = (uint)resolution.Width;
            device->NewHeight = (uint)resolution.Height;
            device->RequestResolutionChange = 1;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not request the FFXIV render resolution: {ex.Message}";
            log.Warning(ex, $"Gpose Cast: failed to request FFXIV render resolution {resolution.Width}x{resolution.Height}.");
            return false;
        }
    }
}
