// <summary>
// Registers WinUI-independent presentation services and their intended lifetimes. App-owned
// instances stay outside container ownership; navigation-scoped view models are transient.
// Usage:
//   var services = new ServiceCollection();
//   services.AddOpenClawTrayCore(context);
//   using var provider = services.BuildServiceProvider();
// </summary>

using OpenClaw.Shared.ExecApprovals;
using OpenClaw.Shared.Divisions;
using OpenClaw.Shared.Coding;
using OpenClaw.Shared.Study.Application;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Channels;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Media;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Persona;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Security.Approvals;
using OpenClaw.Shared.Security.Audit;
using OpenClaw.Shared.Security.Sentinel;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Mcp;
using OpenClaw.Shared.Tools.Reversal;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Specialists.Finance;
using OpenClaw.Shared.Browser;
using OpenClaw.Shared.Verification;
using OpenClaw.Shared.Background;
using OpenClaw.Shared.Cron.Autonomous;
using OpenClaw.Shared.Routines;
using OpenClaw.Shared.Specialists;
using OpenClaw.Shared.Watchdog;
using OpenClaw.Shared.ComputerUse.Actions;
using OpenClaw.Shared.ComputerUse.Engine;
using OpenClaw.Shared.ComputerUse.Events;
using OpenClaw.Shared.ComputerUse.Operators;
using OpenClaw.Shared.ComputerUse.Orchestration;
using OpenClaw.Shared.ComputerUse.Perception;
using OpenClaw.Shared.ComputerUse.Providers;
using OpenClaw.Shared.ComputerUse.Safety;
using OpenClaw.Shared.ComputerUse.Sessions;
using OpenClaw.Shared.ComputerUse.Tools;
using OpenClaw.Shared.ComputerUse.Verification;
using Microsoft.Extensions.DependencyInjection;
using OpenClawTray.Chat;
using OpenClawTray.Services;

namespace OpenClawTray.Presentation;

/// <summary>
/// The WinUI-free core of the App composition root. Registers the presentation-layer
/// infrastructure and the App-owned singletons that view models depend on.
/// </summary>
/// <remarks>
/// Ownership rules encoded here:
/// <list type="bullet">
/// <item>App-owned singletons (<see cref="IUiDispatcher"/>, <see cref="IAppCommands"/>,
/// <see cref="SettingsManager"/>) are registered as <b>pre-built instances</b>, so the
/// container never disposes them — App remains their sole owner (no double-dispose).</item>
/// <item><see cref="NavigationScopeManager"/> is a container-created singleton, so the
/// container disposes it when the root provider is disposed.</item>
/// <item>Page view models are transient and are resolved from a per-navigation scope,
/// so they are disposed when navigation moves away.</item>
/// </list>
/// WinUI-bound registrations (the dispatcher/page-activator/navigation adapters) are
/// added separately by App so this method stays unit-testable in a pure net10 project.
/// </remarks>
internal static class AppServiceRegistration
{
    /// <summary>Registers core presentation services using the App-owned instances in <paramref name="context"/>.</summary>
    public static IServiceCollection AddOpenClawTrayCore(this IServiceCollection services, AppServiceContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        // App-owned singletons: pre-built instances → container does not dispose them.
        services.AddSingleton(context.Dispatcher);
        services.AddSingleton(context.AppCommands);
        services.AddSingleton(context.Settings);
        services.AddSingleton(context.ExecApprovalsStore);
        services.AddSingleton(context.PermissionsRuntimeHost);
        if (context.LocalAiRuntime is not null)
            services.AddSingleton(context.LocalAiRuntime);
        if (context.LocalAiModelSwitcher is not null)
            services.AddSingleton(context.LocalAiModelSwitcher);
        if (context.DefaultModelGateway is not null)
            services.AddSingleton(context.DefaultModelGateway);
        if (context.ModelProviderGateway is not null)
            services.AddSingleton(context.ModelProviderGateway);
        // Settings facade over the App-owned SettingsManager. Container-owned so it can dispose
        // its Saved-event subscription during shutdown.
        services.AddSingleton<ISettingsStore, SettingsStore>();
        services.AddSingleton<SandboxStatusStore>();
        services.AddSingleton<IPermissionsPageRuntimeSource, PermissionsPageRuntimeSource>();
        services.AddSingleton<IHostHardwareProbe, CudaHostHardwareProbe>();

        // Container-owned navigation lifetime manager (disposed with the root provider).
        services.AddSingleton<NavigationScopeManager>();

        // Per-host-mount composer sessions borrow the dispatcher and settings store.
        services.AddSingleton<IChatComposerFactory, ChatComposerFactory>();

        // SPARK Master Database Infrastructure
        services.AddSingleton<OpenClaw.Shared.Data.ISparkDatabaseService, OpenClaw.Shared.Data.SparkDatabaseService>();
        services.AddSingleton<OpenClaw.Shared.Security.SparkCredentialVault>(_ => OpenClaw.Shared.Security.SparkCredentialVault.Default);

        // SPARK Division Infrastructure
        services.AddSingleton<IDivisionManager, DivisionManager>();
        services.AddSingleton<OpenClaw.Shared.VoiceMode.IVoiceModeDivisionService, OpenClaw.Shared.VoiceMode.VoiceModeDivisionService>();
        services.AddSingleton<OpenClaw.Shared.VoiceMode.IVoiceModeCredentialStore>(sp =>
            new OpenClaw.Shared.VoiceMode.VoiceModeCredentialStore(sp.GetRequiredService<OpenClaw.Shared.Security.SparkCredentialVault>()));
        services.AddSingleton<OpenClaw.Shared.VoiceMode.IVoiceModeConfigurationService>(sp =>
            new OpenClaw.Shared.VoiceMode.VoiceModeConfigurationService(
                sp.GetRequiredService<OpenClaw.Shared.VoiceMode.IVoiceModeCredentialStore>(),
                sp.GetService<OpenClaw.Shared.VoiceMode.IVoiceModeDivisionService>()));
        services.AddSingleton<OpenClaw.Shared.Session.ISparkConversationTurnSyncTarget, OpenClaw.Shared.Session.SqliteConversationTurnSyncTarget>();
        services.AddSingleton<OpenClaw.Shared.Session.SparkLiveSessionManager>();

        // SPARK Creative Mode Ecosystem
        services.AddSingleton<OpenClaw.Shared.Creative.ICreativeToolchainManager>(_ => new OpenClaw.Shared.Creative.CreativeToolchainManager());
        services.AddSingleton<OpenClaw.Shared.Creative.ICreativeProjectManager>(_ => OpenClaw.Shared.Creative.CreativeProjectManager.Instance);

        // SPARK Autonomous Personal AI Agent infrastructure
        services.AddSingleton<TopicMemoryStore>();
        services.AddSingleton<ISparkMemoryStore>(sp => new SparkMemoryStore(
            null,
            sp.GetService<OpenClaw.Shared.Data.ISparkDatabaseService>(),
            sp.GetService<TopicMemoryStore>()));
        services.AddSingleton<ISparkPersonaManager, SparkPersonaManager>();
        services.AddSingleton<ISparkChannelCredentialStore, SparkChannelCredentialStore>();
        services.AddSingleton<ISparkChannelManager, SparkChannelManager>();
        services.AddSingleton<ISparkModelRouter, SparkModelRouter>();
        services.AddSingleton<ISparkInferenceEngine, SparkInferenceEngine>();
        services.AddSingleton<ISparkBrowserWorker, PlaywrightBrowserWorker>();
        services.AddSingleton<OpenClaw.Shared.Browser.ExtensionBridgeServer>(sp =>
            new OpenClaw.Shared.Browser.ExtensionBridgeServer(
                port: 18792,
                vault: sp.GetService<OpenClaw.Shared.Security.SparkCredentialVault>()));
        services.AddSingleton<HmacApprovalGuard>();
        services.AddSingleton<ISparkToolRegistry>(sp =>
        {
            var sentinel = sp.GetService<ISentinelReviewer>();
            var browserWorker = sp.GetService<ISparkBrowserWorker>();
            var reversal = sp.GetService<ISparkReversalManager>();
            var hmacGuard = sp.GetService<HmacApprovalGuard>();
            var audit = sp.GetService<ISparkAuditLogger>();
            var db = sp.GetService<ISparkDatabaseService>();
            var registry = new SparkToolRegistry(sentinel, reversal, hmacGuard, audit, db);
            registry.RegisterStandardTools(
                filesystemBoundary: null,
                browserWorker: browserWorker,
                inferenceEngine: sp.GetService<ISparkInferenceEngine>());
            return registry;
        });
        services.AddSingleton<SparkAgentLoop>();
        services.AddSingleton<ISparkApprovalManager, SparkApprovalManager>();
        services.AddSingleton<ISparkAuditLogger, SparkAuditLogger>();
        services.AddSingleton<ISparkMediaProcessor, SparkMediaProcessor>();
        services.AddSingleton<ISparkMcpManager>(sp => new SparkMcpManager(
            sp.GetRequiredService<ISparkToolRegistry>(),
            sp.GetService<OpenClaw.Shared.Data.ISparkDatabaseService>(),
            sp.GetService<OpenClaw.Shared.Security.SparkCredentialVault>()));

        // Five-Division Services & Cross-Division Coordination
        services.AddSingleton<OpenClaw.Shared.Coding.Diagnostics.ILspDiagnosticsProvider, OpenClaw.Shared.Coding.Diagnostics.LspDiagnosticsProvider>();
        services.AddSingleton<ICodingDivisionService>(sp => new CodingDivisionService(
            memoryStore: sp.GetService<ISparkMemoryStore>(),
            inferenceEngine: sp.GetService<ISparkInferenceEngine>(),
            approvalManager: sp.GetService<ISparkApprovalManager>(),
            reversalManager: sp.GetService<ISparkReversalManager>(),
            lspProvider: sp.GetService<OpenClaw.Shared.Coding.Diagnostics.ILspDiagnosticsProvider>(),
            databaseService: sp.GetService<ISparkDatabaseService>(),
            toolRegistry: sp.GetService<ISparkToolRegistry>(),
            mcpManager: sp.GetService<ISparkMcpManager>(),
            browserWorker: sp.GetService<OpenClaw.Shared.Browser.ISparkBrowserWorker>()));
        services.AddSingleton<OpenClaw.Shared.Study.Contracts.IStudyDataStore>(sp => new OpenClaw.Shared.Study.Infrastructure.StudyDataStore(null, sp.GetService<OpenClaw.Shared.Data.ISparkDatabaseService>()));
        services.AddSingleton<OpenClaw.Shared.Study.Contracts.IStudyEmbeddingProvider>(sp => new OpenClaw.Shared.Study.Knowledge.StudyEmbeddingService(sp.GetService<OpenClaw.Shared.Security.SparkCredentialVault>()));
        services.AddSingleton<OpenClaw.Shared.Study.Contracts.IStudySearchService>(sp => new OpenClaw.Shared.Study.Knowledge.StudySearchService(
            sp.GetRequiredService<OpenClaw.Shared.Study.Contracts.IStudyDataStore>(),
            sp.GetService<OpenClaw.Shared.Data.ISparkDatabaseService>(),
            sp.GetService<OpenClaw.Shared.Study.Contracts.IStudyEmbeddingProvider>()));
        services.AddSingleton<OpenClaw.Shared.Study.Contracts.IStudyKnowledgeService, OpenClaw.Shared.Study.Knowledge.StudyKnowledgeService>();
        services.AddSingleton<OpenClaw.Shared.Study.Contracts.IStudyDocumentIngestionService>(sp => new OpenClaw.Shared.Study.Knowledge.StudyDocumentIngestionService(
            sp.GetRequiredService<OpenClaw.Shared.Study.Contracts.IStudyDataStore>(),
            sp.GetService<OpenClaw.Shared.Study.Contracts.IStudyEmbeddingProvider>(),
            sp.GetService<ISparkInferenceEngine>(),
            sp.GetService<OpenClaw.Shared.Audio.ISpeechToTextService>()));
        services.AddSingleton<IStudyDivisionService, StudyDivisionService>();
        services.AddSingleton<ISparkDivisionCoordinator, SparkDivisionCoordinator>();
        services.AddSingleton<OpenClaw.Shared.Security.Audit.ExecutionLineageTracker>(sp =>
            new OpenClaw.Shared.Security.Audit.ExecutionLineageTracker(sp.GetService<ISparkDatabaseService>()));
        services.AddSingleton<OpenClaw.Shared.CrossMode.IArtifactEnvelopeStore>(sp =>
            new OpenClaw.Shared.CrossMode.ArtifactEnvelopeStore(null, sp.GetService<ISparkDatabaseService>()));
        services.AddSingleton<OpenClaw.Shared.CrossMode.ISparkCrossModeBus>(sp => new OpenClaw.Shared.CrossMode.SparkCrossModeBus(
            sp.GetRequiredService<OpenClaw.Shared.CrossMode.IArtifactEnvelopeStore>(),
            sp.GetRequiredService<OpenClaw.Shared.Security.Audit.ExecutionLineageTracker>(),
            sp.GetService<HmacApprovalGuard>(),
            sp.GetService<ISparkApprovalManager>(),
            OpenClaw.Shared.CrossMode.DefaultCrossModeHandlers.CreateAll(
                workOrchestrator: sp.GetService<IAgentOrchestrator>(),
                codingService: sp.GetService<ICodingDivisionService>(),
                studyKnowledge: sp.GetService<OpenClaw.Shared.Study.Contracts.IStudyKnowledgeService>(),
                creativeManager: sp.GetService<OpenClaw.Shared.Creative.ICreativeProjectManager>(),
                inferenceEngine: sp.GetService<ISparkInferenceEngine>())));

        // SPARK Autonomous Orchestration, Sentinel, Specialists, Financial & Background Autonomy
        services.AddSingleton<ITaskStateManager>(sp => new SparkTaskStateManager(null, sp.GetService<ISparkDatabaseService>()));
        services.AddSingleton<ITaskDecomposer>(sp => new SparkTaskDecomposer(sp.GetService<ISparkInferenceEngine>()));
        services.AddSingleton<ITaskPlanner, SparkTaskPlanner>();
        services.AddSingleton<ISentinelReviewer, SentinelReviewer>();
        services.AddSingleton<ISpendingLimitsEngine, SpendingLimitsEngine>();
        services.AddSingleton<ISparkReversalManager, SparkReversalManager>();
        services.AddSingleton<IResultVerifier, SparkResultVerifier>();
        services.AddSingleton<IAgentOrchestrator, SparkAgentOrchestrator>();
        services.AddSingleton<ISparkAutonomousScheduler>(sp => new SparkAutonomousScheduler());
        services.AddSingleton<TurnWatchdogMonitor>();
        services.AddSingleton<AutonomousRoutineScheduler>(sp => new AutonomousRoutineScheduler(sp.GetService<ISparkDatabaseService>()));
        services.AddSingleton<OpenClaw.Shared.Channels.TelegramChannelAdapter>(sp => new OpenClaw.Shared.Channels.TelegramChannelAdapter(
            sp.GetRequiredService<OpenClaw.Shared.Channels.ISparkChannelCredentialStore>()));
        services.AddSingleton<OpenClaw.Shared.Channels.WhatsAppChannelAdapter>(sp => new OpenClaw.Shared.Channels.WhatsAppChannelAdapter(
            sp.GetRequiredService<OpenClaw.Shared.Channels.ISparkChannelCredentialStore>()));
        services.AddSingleton<OpenClaw.Shared.Channels.SparkChannelIntakeDispatcher>(sp => new OpenClaw.Shared.Channels.SparkChannelIntakeDispatcher(
            sp.GetRequiredService<OpenClaw.Shared.Channels.ISparkChannelManager>(),
            sp.GetRequiredService<IAgentOrchestrator>(),
            sp.GetService<OpenClaw.Shared.Security.SparkCredentialVault>()));
        services.AddSingleton<ISparkBackgroundWorker>(sp => new SparkBackgroundWorker(
            sp.GetRequiredService<ITaskStateManager>(),
            sp.GetRequiredService<IAgentOrchestrator>(),
            sp.GetRequiredService<ISparkAutonomousScheduler>(),
            sp.GetService<AutonomousRoutineScheduler>(),
            sp.GetService<TurnWatchdogMonitor>()));
        services.AddSingleton<StructuredMemoryJournal>();
        services.AddSingleton<TeamRoomService>(sp => new TeamRoomService(sp.GetService<ISparkDatabaseService>()));
        services.AddSingleton<OpenClaw.Shared.Tools.Connectors.EmailConnector>(sp => new OpenClaw.Shared.Tools.Connectors.EmailConnector(
            sp.GetService<OpenClaw.Shared.Security.SparkCredentialVault>()));
        services.AddSingleton<OpenClaw.Shared.Specialists.Email.SparkEmailAgent>(sp =>
            new OpenClaw.Shared.Specialists.Email.SparkEmailAgent(sp.GetRequiredService<OpenClaw.Shared.Tools.Connectors.EmailConnector>()));
        services.AddSingleton<OpenClaw.Shared.Specialists.Travel.SparkTravelAgent>(sp =>
            new OpenClaw.Shared.Specialists.Travel.SparkTravelAgent(sp.GetService<OpenClaw.Shared.Browser.ISparkBrowserWorker>()));
        services.AddSingleton<OpenClaw.Shared.Specialists.Shopping.SparkShoppingAgent>(sp =>
            new OpenClaw.Shared.Specialists.Shopping.SparkShoppingAgent(
                sp.GetRequiredService<ISpendingLimitsEngine>(),
                sp.GetService<OpenClaw.Shared.Browser.ISparkBrowserWorker>()));
        services.AddSingleton<SpecialistCoordinator>();

        // SPARK Computer Use Engine Infrastructure
        services.AddSingleton<IComputerUseEventHub, ComputerUseEventHub>();
        services.AddSingleton<IComputerUseSessionManager, ComputerUseSessionManager>();
        services.AddSingleton<IComputerUseActionParser, ComputerUseActionParser>();
        services.AddSingleton<IComputerUseSafetyGuard>(sp => new ComputerUseSafetyGuard(
            permitDesktopControl: false,
            logger: null,
            approvalManager: sp.GetService<ISparkApprovalManager>()));
        services.AddSingleton<IActionVerifier, ActionVerifier>();
        services.AddSingleton<IComputerUseOperator, DesktopOperator>();
        services.AddSingleton<IPerceptionEngine, PerceptionEngine>();
        services.AddSingleton<IComputerUseModelProvider>(sp => new ComputerUseModelProvider(
            sp.GetService<ISparkModelRouter>(),
            sp.GetService<ISparkInferenceEngine>()));
        services.AddSingleton<IComputerUseEngine, ComputerUseEngine>();
        services.AddSingleton<ComputerUseOrchestrator>();
        services.AddSingleton<ComputerUseTool>();

        // Transient page view models resolved per navigation scope.
        services.AddTransient<SettingsPageViewModel>();
        services.AddTransient<PermissionsPageViewModel>();
        services.AddTransient<SparkAutonomousAgentViewModel>();
        services.AddTransient<ComputerUseViewModel>();
        if (context.LocalAiRuntime is not null && context.LocalAiModelSwitcher is not null)
            services.AddTransient<LocalAiPageViewModel>();
        if (context.LocalAiRuntime is not null && context.DefaultModelGateway is not null &&
            context.ModelProviderGateway is not null)
            services.AddTransient<DefaultModelPageViewModel>();

        return services;
    }
}
