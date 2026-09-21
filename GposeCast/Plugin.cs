using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GposeCast.Composition;
using GposeCast.Integrations.Penumbra.PublicApi;
using GposeCast.Integrations.Penumbra.Compatibility;
using GposeCast.Integrations.Penumbra.Events;
using GposeCast.Services;

namespace GposeCast;

/// <summary>
/// Dalamud plugin entry point and host-service boundary.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInteropProvider { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] internal static IKeyState KeyState { get; private set; } = null!;

    private readonly PluginComposition composition;

    /// <summary>Persisted configuration.</summary>
    public Configuration Configuration => composition.Configuration;

    /// <summary>Object-table scanner service.</summary>
    public ActorScannerService ActorScanner => composition.ActorScanner;

    /// <summary>Picked group service.</summary>
    public CastGroupService CastGroup => composition.CastGroup;

    /// <summary>Actor hide/restore service.</summary>
    public VisibilityService Visibility => composition.Visibility;

    /// <summary>CAST workflow coordinator for picked actors, isolation, and import consequences.</summary>
    public CastApplicationService CastApplication => composition.CastApplication;

    /// <summary>Overworld-to-GPose import service.</summary>
    public GposeImportService GposeImport => composition.GposeImport;

    /// <summary>GPose state tracker.</summary>
    public GposeStateService GposeState => composition.GposeState;

    /// <summary>Temporary high-resolution GPose resolution manager.</summary>
    public ResolutionManagerService ResolutionManager => composition.ResolutionManager;

    /// <summary>Configurable GPose-only hotkey that toggles the selected Resolution Manager target.</summary>
    public ResolutionHotkeyService ResolutionHotkey => composition.ResolutionHotkey;

    /// <summary>Cached standard .pose library used by the Pose Browser.</summary>
    public PoseCatalogService PoseCatalog => composition.PoseCatalog;

    /// <summary>Persisted favourites and successful-use history for the Pose Browser.</summary>
    public PoseLibraryStateService PoseLibraryState => composition.PoseLibraryState;

    /// <summary>Public Brio IPC boundary used by the Pose Browser.</summary>
    public BrioPoseProvider BrioPoses => composition.BrioPoses;

    /// <summary>Pose Browser actor/selection coordinator. Browsing is private; Apply is explicit.</summary>
    public PosePreviewSessionService PosePreview => composition.PosePreview;

    /// <summary>Public Glamourer IPC boundary used by the private preview appearance transfer.</summary>
    public GlamourerIntegrationService GlamourerPreview => composition.GlamourerPreview;

    /// <summary>Public Penumbra IPC boundary used for private-preview resource capture.</summary>
    public PenumbraIntegrationService PenumbraPreview => composition.PenumbraPreview;

    /// <summary>Provider-backed appearance acquisition for the private preview.</summary>
    internal SyncProviderAppearanceService SyncProviderAppearance => composition.SyncProviderAppearance;

    /// <summary>Private Special/Card8 collection binding plus resolved file+meta mirror for actor 447.</summary>
    internal PenumbraSpecialPreviewBindingService PenumbraSpecialBinding => composition.PenumbraSpecialBinding;

    /// <summary>Penumbra creation lifecycle boundary for private actor 447.</summary>
    internal PenumbraPreviewLifecycleService PenumbraLifecycle => composition.PenumbraLifecycle;

    /// <summary>Embedded FFXIV CharaView renderer used for private in-plugin pose previews.</summary>
    public CharaViewPreviewService PoseViewport => composition.PoseViewport;

    /// <summary>Dalamud window system for all plugin windows.</summary>
    public WindowSystem WindowSystem => composition.WindowSystem;

    /// <summary>
    /// Creates the explicit plugin composition and then activates UI/runtime callbacks.
    /// </summary>
    public Plugin()
    {
        composition = new PluginComposition(
            PluginInterface,
            CommandManager,
            ClientState,
            ObjectTable,
            ChatGui,
            Framework,
            GameConfig,
            KeyState,
            Log);

        try
        {
            // Two-phase initialization builds the service graph before windows receive the Plugin facade.
            composition.Activate(this);
        }
        catch
        {
            try
            {
                composition.Dispose();
            }
            catch (System.Exception rollbackError)
            {
                Log.Error(rollbackError, "Gpose Cast: startup rollback failed after composition activation error.");
            }

            throw;
        }
    }

    public void Dispose() => composition.Dispose();

    /// <summary>Toggles the configuration window.</summary>
    public void ToggleConfigUi() => composition.ToggleConfigUi();

    /// <summary>
    /// Toggles the main window. Gpose Cast intentionally refuses to open outside
    /// GPose because its actor import and isolation features are GPose-only.
    /// </summary>
    public void ToggleMainUi() => composition.ToggleMainUi();
}
