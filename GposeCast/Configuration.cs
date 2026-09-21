using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace GposeCast;

/// <summary>
/// Persistent plugin configuration saved by Dalamud.
/// </summary>
[Serializable]
public class Configuration : IPluginConfiguration
{
    /// <summary>Dalamud configuration schema version.</summary>
    public int Version { get; set; } = 8;

    /// <summary>Default state for the compact actor list's player filter.</summary>
    public bool PlayersOnly { get; set; } = true;

    /// <summary>Default state for showing unnamed objects in the compact actor list.</summary>
    public bool IncludeUnnamed { get; set; } = false;

    /// <summary>Safety option: never hide the local player during isolation.</summary>
    public bool KeepSelfVisible { get; set; } = true;

    /// <summary>Safety option reserved for future party-aware isolation rules.</summary>
    public bool KeepPartyVisible { get; set; } = true;

    /// <summary>Legacy field kept so old config files deserialize safely.</summary>
    public bool KeepNpcsVisible { get; set; } = true;

    /// <summary>Whether isolation should hide supported NPC/enemy-like character entries.</summary>
    public bool HideNpcs { get; set; } = false;

    /// <summary>Whether isolation should hide supported pets, minions, mounts, and ornaments.</summary>
    public bool HideMinionsAndPets { get; set; } = false;

    /// <summary>Allows optional non-player alpha writes for supported character-like objects.</summary>
    public bool AllowExperimentalNonPlayerHiding { get; set; } = false;

    /// <summary>Whether isolation should keep enforcing itself as actors load in.</summary>
    public bool AutoHideNewArrivals { get; set; } = true;

    /// <summary>Attempts to clear and keep suppressing lingering emote VFX, such as glowsticks, on non-picked players hidden during isolation.</summary>
    public bool ClearEmoteVfxOnIsolation { get; set; } = false;

    /// <summary>Whether the main window should open automatically when GPose starts.</summary>
    public bool AutoOpenInGpose { get; set; } = true;

    /// <summary>Root folder recursively scanned by the Pose Browser for standard .pose files.</summary>
    public string PoseLibraryPath { get; set; } = string.Empty;

    /// <summary>Favourite poses stored as paths relative to <see cref="PoseLibraryPath"/>.</summary>
    public List<string> FavoritePosePaths { get; set; } = new();

    /// <summary>Recently applied poses, newest first, stored relative to <see cref="PoseLibraryPath"/>.</summary>
    public List<string> RecentPosePaths { get; set; } = new();

    /// <summary>Selected high-resolution width used by Resolution Manager and its toggle hotkey.</summary>
    public int HiResWidth { get; set; } = 3840;

    /// <summary>Selected high-resolution height used by Resolution Manager and its toggle hotkey.</summary>
    public int HiResHeight { get; set; } = 2160;

    /// <summary>Main virtual-key code for the Resolution Manager toggle. Zero means unbound.</summary>
    public int HiResToggleKey { get; set; } = 0;

    /// <summary>Whether Ctrl is required for the Resolution Manager toggle.</summary>
    public bool HiResToggleCtrl { get; set; } = false;

    /// <summary>Whether Shift is required for the Resolution Manager toggle.</summary>
    public bool HiResToggleShift { get; set; } = false;

    /// <summary>Whether Alt is required for the Resolution Manager toggle.</summary>
    public bool HiResToggleAlt { get; set; } = false;


    /// <summary>
    /// Crash/restart safety record for a temporary Resolution Manager session.
    /// This is written before GPose Cast changes a Windows display mode and cleared only after
    /// the original state has been verified again. If FFXIV or Dalamud terminates unexpectedly,
    /// the next plugin load can recover the user's desktop/render state.
    /// </summary>
    public ResolutionRecoveryState? PendingResolutionRecovery { get; set; }

    /// <summary>Whether the compact main window should show the decorative camera peepo mascot.</summary>
    public bool ShowMascot { get; set; } = true;

    /// <summary>Legacy field kept so old config files deserialize safely. Gpose Cast now always closes the main window when GPose ends.</summary>
    public bool AutoCloseWhenLeavingGpose { get; set; } = true;

    /// <summary>
    /// Applies one-time safety migrations when loading older configuration files.
    /// </summary>
    public void MigrateIfNeeded()
    {
        var changed = false;

        if (Version < 2)
        {
            // Keep existing users on the stable players-only isolation path until they
            // explicitly opt into optional non-player hiding.
            HideNpcs = false;
            HideMinionsAndPets = false;
            AllowExperimentalNonPlayerHiding = false;
            Version = 2;
            changed = true;
        }

        if (Version < 5)
        {
            // Existing users keep emote-VFX scrubbing opt-in.
            ClearEmoteVfxOnIsolation = false;
            Version = 5;
            changed = true;
        }

        if (Version < 7)
        {
            FavoritePosePaths ??= new List<string>();
            RecentPosePaths ??= new List<string>();
            Version = 7;
            changed = true;
        }

        if (Version < 8)
        {
            Version = 8;
            changed = true;
        }

        if (Version != 8)
        {
            Version = 8;
            changed = true;
        }

        if (changed)
            Save();
    }

    /// <summary>Saves the current configuration using Dalamud's plugin config store.</summary>
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}


/// <summary>Persisted fail-safe baseline for Resolution Manager recovery after an interrupted session.</summary>
[Serializable]
public sealed class ResolutionRecoveryState
{
    public int RenderWidth { get; set; }
    public int RenderHeight { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public int DisplayMode { get; set; } = -1;
    public string MonitorDeviceName { get; set; } = string.Empty;
    public int DesktopWidth { get; set; }
    public int DesktopHeight { get; set; }
    public uint RefreshRate { get; set; }
    public uint BitsPerPixel { get; set; }
    /// <summary>Legacy persisted session-path field retained for interrupted-dev-build recovery compatibility.</summary>
    public int CapturePath { get; set; }
}
