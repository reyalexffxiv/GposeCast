using System;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GposeCast.Runtime;
using GposeCast.Integrations.Ktisis;
using GposeCast.Integrations.SyncProviders;
using GposeCast.Sources;
using GposeCast.Integrations.CustomizePlus;
using GposeCast.Integrations.Penumbra.PublicApi;
using GposeCast.Integrations.Penumbra.Compatibility;
using GposeCast.Integrations.Penumbra.Events;
using GposeCast.Services;
using GposeCast.Windows;

namespace GposeCast.Composition;

/// <summary>
/// Constructs and owns the plugin service graph, windows, and host callback registrations.
/// </summary>
internal sealed class PluginComposition : IDisposable
{
    private const string CommandName = "/gposecast";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IChatGui chatGui;
    private readonly IFramework framework;
    private readonly IPluginLog log;

    private ConfigWindow? configWindow;
    private MainWindow? mainWindow;
    private PluginRuntime? runtime;

    private bool commandRegistered;
    private bool drawSubscribed;
    private bool openConfigSubscribed;
    private bool openMainSubscribed;
    private bool frameworkSubscribed;
    private bool gposeUiHideDisabled;
    private bool disposed;

    public Configuration Configuration { get; private set; } = null!;
    public ActorScannerService ActorScanner { get; private set; } = null!;
    public CastGroupService CastGroup { get; private set; } = null!;
    public VisibilityService Visibility { get; private set; } = null!;
    public CastApplicationService CastApplication { get; private set; } = null!;
    public GposeImportService GposeImport { get; private set; } = null!;
    internal ImportProvenanceRegistry ImportProvenance { get; private set; } = null!;
    public KtisisRefreshClient KtisisRefresh { get; private set; } = null!;
    public GposeStateService GposeState { get; private set; } = null!;
    public ResolutionManagerService ResolutionManager { get; private set; } = null!;
    public ResolutionHotkeyService ResolutionHotkey { get; private set; } = null!;
    public PoseCatalogService PoseCatalog { get; private set; } = null!;
    public PoseLibraryStateService PoseLibraryState { get; private set; } = null!;
    public BrioPoseProvider BrioPoses { get; private set; } = null!;
    public PosePreviewSessionService PosePreview { get; private set; } = null!;
    public GlamourerIntegrationService GlamourerPreview { get; private set; } = null!;
    public PenumbraIntegrationService PenumbraPreview { get; private set; } = null!;
    public SyncProviderAppearanceService SyncProviderAppearance { get; private set; } = null!;
    public PenumbraSpecialPreviewBindingService PenumbraSpecialBinding { get; private set; } = null!;
    public PenumbraPreviewLifecycleService PenumbraLifecycle { get; private set; } = null!;
    public BodyPoseFrameController BodyPoseFrame { get; private set; } = null!;
    public CharaViewPreviewService PoseViewport { get; private set; } = null!;
    public WindowSystem WindowSystem { get; } = new("GposeCast");

    public PluginComposition(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IClientState clientState,
        IObjectTable objectTable,
        IChatGui chatGui,
        IFramework framework,
        IGameConfig gameConfig,
        IKeyState keyState,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.chatGui = chatGui;
        this.framework = framework;
        this.log = log;

        try
        {
            // Construct the service graph in dependency order before any UI or framework callbacks are exposed.
            Configuration = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
            Configuration.MigrateIfNeeded();

            GposeState = new GposeStateService(clientState);

            var resolutionBackend = new FfxivResolutionBackend(log);
            var gameWindow = new GameWindowService(pluginInterface, log);
            var displayModeService = new FfxivDisplayModeService(gameConfig, log);
            var monitorDisplayModeService = new MonitorDisplayModeService(pluginInterface);
            ResolutionManager = new ResolutionManagerService(
                Configuration,
                resolutionBackend,
                gameWindow,
                displayModeService,
                monitorDisplayModeService,
                pluginInterface,
                clientState,
                log);

            ResolutionHotkey = new ResolutionHotkeyService(ResolutionManager, Configuration, keyState, clientState);
            PoseCatalog = new PoseCatalogService(Configuration);
            PoseLibraryState = new PoseLibraryStateService(Configuration, PoseCatalog);
            BrioPoses = new BrioPoseProvider(pluginInterface);
            ActorScanner = new ActorScannerService(objectTable, clientState);
            KtisisRefresh = new KtisisRefreshClient(pluginInterface, log);
            ImportProvenance = new ImportProvenanceRegistry();
            var actorSourceAssociation = new ActorSourceAssociationService(ActorScanner, ImportProvenance);
            GposeImport = new GposeImportService(clientState, objectTable, framework, ActorScanner, KtisisRefresh, ImportProvenance);

            GlamourerPreview = new GlamourerIntegrationService(pluginInterface);
            PenumbraPreview = new PenumbraIntegrationService(pluginInterface);
            var syncProviders = new SyncProviderClient(pluginInterface);
            var customizePlus = new CustomizePlusClient(pluginInterface);
            var playerSyncAppearance = new PlayerSyncAppearanceAcquisitionService(syncProviders);
            var customizePlusApplication = new CustomizePlusPreviewApplicationService(customizePlus);
            SyncProviderAppearance = new SyncProviderAppearanceService(
                playerSyncAppearance,
                customizePlusApplication);
            PenumbraSpecialBinding = new PenumbraSpecialPreviewBindingService(pluginInterface);
            PenumbraLifecycle = new PenumbraPreviewLifecycleService(pluginInterface);
            var localPreviewAppearance = new LocalPreviewAppearanceService(PenumbraLifecycle);
            var providerPreviewAppearance = new ProviderPreviewAppearanceService(
                ActorScanner,
                actorSourceAssociation,
                GlamourerPreview,
                SyncProviderAppearance,
                PenumbraSpecialBinding,
                localPreviewAppearance);
            var nativePreviewOwner = new NativePreviewOwnerService(
                customizePlusApplication,
                PenumbraLifecycle,
                PenumbraSpecialBinding);
            BodyPoseFrame = new BodyPoseFrameController();
            PoseViewport = new CharaViewPreviewService(
                ActorScanner,
                GposeState,
                PenumbraPreview,
                providerPreviewAppearance,
                localPreviewAppearance,
                PenumbraLifecycle,
                nativePreviewOwner,
                BodyPoseFrame);
            PosePreview = new PosePreviewSessionService(BrioPoses, ActorScanner, GposeState, PoseViewport, PoseLibraryState);
            CastGroup = new CastGroupService();
            Visibility = new VisibilityService(ActorScanner, Configuration);
            CastApplication = new CastApplicationService(ActorScanner, CastGroup, Visibility, GposeImport, Configuration);
        }
        catch
        {
            DisposeConstructedServicesAfterStartupFailure();
            throw;
        }
    }

    /// <summary>
    /// Creates windows after the service graph exists, then registers host callbacks.
    /// This second phase avoids exposing a half-built composition through Plugin.
    /// </summary>
    public void Activate(Plugin plugin)
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(PluginComposition));
        if (mainWindow is not null || configWindow is not null)
            throw new InvalidOperationException("GPose Cast composition is already active.");

        configWindow = new ConfigWindow(plugin);
        mainWindow = new MainWindow(plugin);
        runtime = new PluginRuntime(
            Configuration,
            GposeState,
            ResolutionManager,
            ResolutionHotkey,
            PosePreview,
            PoseViewport,
            GposeImport,
            ImportProvenance,
            Visibility,
            CastGroup,
            ActorScanner,
            mainWindow,
            log);

        WindowSystem.AddWindow(configWindow);
        WindowSystem.AddWindow(mainWindow);

        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open Gpose Cast while in GPose. The plugin is designed to work only inside GPose.",
        });
        commandRegistered = true;

        // GPose hides normal Dalamud windows unless this flag is set. Brio uses the
        // same UI-builder behavior for its GPose workspace.
        pluginInterface.UiBuilder.DisableGposeUiHide = true;
        gposeUiHideDisabled = true;

        pluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        drawSubscribed = true;
        pluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        openConfigSubscribed = true;
        pluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        openMainSubscribed = true;
        framework.Update += runtime.OnFrameworkUpdate;
        frameworkSubscribed = true;

        if (Configuration.AutoOpenInGpose && GposeState.IsInGpose)
            mainWindow.IsOpen = true;

        var version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown";
        log.Information($"[GposeCast] VERSION={version} initialized.");
    }

    public void ToggleConfigUi() => configWindow?.Toggle();

    public void ToggleMainUi()
    {
        if (!GposeState.IsInGpose)
        {
            chatGui.PrintError("Cannot open Gpose Cast outside of GPose.");
            return;
        }

        mainWindow?.Toggle();
    }

    private void OnCommand(string command, string args) => ToggleMainUi();

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;

        // Unregister host callbacks first, then release owned runtime state. Each cleanup step is
        // isolated so one integration or native teardown failure cannot prevent the remaining cleanup.
        if (drawSubscribed)
            RunCleanupStep("unsubscribe UI draw", () => pluginInterface.UiBuilder.Draw -= WindowSystem.Draw);
        if (openConfigSubscribed)
            RunCleanupStep("unsubscribe config UI", () => pluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi);
        if (openMainSubscribed)
            RunCleanupStep("unsubscribe main UI", () => pluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi);
        if (frameworkSubscribed && runtime is not null)
            RunCleanupStep("unsubscribe framework update", () => framework.Update -= runtime.OnFrameworkUpdate);

        if (gposeUiHideDisabled)
            RunCleanupStep("restore GPose UI hide", () => pluginInterface.UiBuilder.DisableGposeUiHide = false);

        RunCleanupStep("dispose pose viewport", () => PoseViewport?.Dispose());
        RunCleanupStep("dispose body-pose controller", () => BodyPoseFrame?.Dispose());
        RunCleanupStep("dispose Penumbra lifecycle", () => PenumbraLifecycle?.Dispose());
        RunCleanupStep("restore hidden actors", () => Visibility?.RestoreAll());
        RunCleanupStep("clear cast group", () => CastGroup?.Clear());
        RunCleanupStep("dispose GPose import service", () => GposeImport?.Dispose());
        RunCleanupStep("dispose resolution manager", () => ResolutionManager?.Dispose());

        RunCleanupStep("remove windows", WindowSystem.RemoveAllWindows);
        RunCleanupStep("dispose config window", () => configWindow?.Dispose());
        RunCleanupStep("dispose main window", () => mainWindow?.Dispose());
        RunCleanupStep("dispose cast application", () => CastApplication?.Dispose());

        if (commandRegistered)
            RunCleanupStep("remove slash command", () => commandManager.RemoveHandler(CommandName));
    }

    private void DisposeConstructedServicesAfterStartupFailure()
    {
        // Only services that own subscriptions, hooks, or native allocations need rollback here.
        // This path runs before commands, windows, or Framework.Update are exposed to the user.
        RunCleanupStep("startup rollback: cast application", () => CastApplication?.Dispose());
        RunCleanupStep("startup rollback: pose viewport", () => PoseViewport?.Dispose());
        RunCleanupStep("startup rollback: body-pose controller", () => BodyPoseFrame?.Dispose());
        RunCleanupStep("startup rollback: Penumbra lifecycle", () => PenumbraLifecycle?.Dispose());
        RunCleanupStep("startup rollback: GPose import service", () => GposeImport?.Dispose());
        RunCleanupStep("startup rollback: resolution manager", () => ResolutionManager?.Dispose());
    }

    private void RunCleanupStep(string operation, Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch (Exception ex)
        {
            log.Warning(ex, $"[GposeCast] Cleanup step failed: {operation}.");
        }
    }
}
