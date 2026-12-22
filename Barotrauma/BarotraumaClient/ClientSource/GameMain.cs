using Barotrauma.IO;
using Barotrauma.Media;
using Barotrauma.Networking;
using Barotrauma.Particles;
using Barotrauma.Steam;
using Barotrauma.Transition;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Barotrauma.Extensions;
using System.Collections.Immutable;
using Barotrauma.Plugins;

namespace Barotrauma
{
    public class GameMain : Game
    {
        public static bool ShowFPS;
        public static bool ShowPerf;
        public static bool DebugDraw;
        /// <summary>
        /// Doesn't automatically enable los or bot AI or do anything like that. Probably not fully implemented.
        /// </summary>
        public static bool DevMode;

        public static bool GCHelperOverlay;

        public static bool IsSingleplayer => NetworkMember == null;
        public static bool IsMultiplayer => NetworkMember != null;

        public static PerformanceCounter PerformanceCounter;

        private static Stopwatch performanceCounterTimer;
        private static int updateCount = 0;
        private GameplaySimulation gameplaySimulation;
        // Handoffs temporarily detach gameplaySimulation while the main thread draws.
        private StepTrace borrowedTrace;
        internal static StepTrace DrawTrace => StepTrace.Enabled && Thread.CurrentThread == MainThread
            ? Instance?.gameplaySimulation?.Trace ?? Instance?.borrowedTrace : null;
        private Exception gameplaySimulationFailure;
        private readonly Queue<(Action Run, Action Discard, bool RequiresInputBoundary)> mainThreadWorldHandoffs = new();
        internal static bool HasGameplaySimulation => Instance?.gameplaySimulation != null;
        internal static bool CanPrepareWorldImage => Instance?.gameplaySimulation?.BetweenSimulationSteps == true;
        internal static bool IsGameplayStepRunning => Instance?.gameplaySimulation?.IsRunningStep == true;
        public static int CurrentUpdateRate
        {
            get; private set;
        }

        public static readonly Version Version = Assembly.GetEntryAssembly().GetName().Version;

        public readonly ImmutableArray<string> ConsoleArguments;

        public static GameScreen GameScreen;
        public static MainMenuScreen MainMenuScreen;

        public static CrashInfoScreen CrashInfoScreen;

        public static NetLobbyScreen NetLobbyScreen;
        public static ModDownloadScreen ModDownloadScreen;

        public static void ResetNetLobbyScreen()
        {
            NetLobbyScreen?.Release();
            NetLobbyScreen = new NetLobbyScreen();
            ModDownloadScreen?.Release();
            ModDownloadScreen = new ModDownloadScreen();
        }
        
        public static ServerListScreen ServerListScreen;

        public static SubEditorScreen SubEditorScreen;
        public static TestScreen TestScreen;
        public static ParticleEditorScreen ParticleEditorScreen;
        public static LevelEditorScreen LevelEditorScreen;
        public static SpriteEditorScreen SpriteEditorScreen;
        public static EventEditorScreen EventEditorScreen;
        public static CharacterEditor.CharacterEditorScreen CharacterEditorScreen;

        public static CampaignEndScreen CampaignEndScreen;

        public static Lights.LightManager LightManager;

        public static Sounds.SoundManager SoundManager;

        public static Thread MainThread { get; private set; }

        public static ContentPackage VanillaContent => ContentPackageManager.VanillaCorePackage;

        private static GameSession gameSession;
        public static GameSession GameSession
        {
            get { return gameSession; }
            set
            {
                if (gameSession == value) { return; }
                StopGameplaySimulation();
                if (gameSession?.GameMode != null && gameSession.GameMode != value?.GameMode)
                {
                    gameSession.GameMode.Remove();
                }
                gameSession = value;
            }
        }

        public static ParticleManager ParticleManager;

        private static World world;
        public static World World
        {
            get
            {
                if (world == null) { world = new World(new Vector2(0, -9.82f)); }
                return world;
            }
            set { world = value; }
        }

        public static LoadingScreen TitleScreen;
        private bool loadingScreenOpen;

        private ThreadManager.WorkScope initialLoading;

        public bool HasLoaded { get; private set; }

        private readonly GameTime fixedTime;

        internal Option<ConnectCommand> ConnectCommand = Option<ConnectCommand>.None();
        private string clientName;

        private static SpriteBatch spriteBatch;

        private Viewport defaultViewport;

        /// <summary>
        /// NOTE: Use very carefully. You need to ensure that you ALWAYS unsubscribe from this when you no longer need the subscriber!
        /// If you're subscribing to this from something else than a singleton or something that there's only ever one instance of, you're probably in dangerous territory.
        /// </summary>
        public event Action ResolutionChanged;

        public static bool IsExiting { get; private set; }

        public static bool IsFirstLaunch
        {
            get;
            private set;
        }

        public static GameMain Instance
        {
            get;
            private set;
        }

        public static GraphicsDeviceManager GraphicsDeviceManager
        {
            get;
            private set;
        }

        public static WindowMode WindowMode
        {
            get;
            private set;
        }

        public static int GraphicsWidth
        {
            get;
            private set;
        }

        public static int GraphicsHeight
        {
            get;
            private set;
        }

        public static bool WindowActive
        {
            get
            {
                try
                {
                    return Instance != null && !IsExiting && Instance.IsActive;
                }
                catch (NullReferenceException)
                {
                    return false;
                }
            }
        }

        public static GameClient Client;
        public static NetworkMember NetworkMember
        {
            get { return Client; }
        }

        public static RasterizerState ScissorTestEnable
        {
            get;
            private set;
        }

        public bool LoadingScreenOpen
        {
            get { return loadingScreenOpen; }
        }

        public bool Paused
        {
            get; private set;
        }

        private const GraphicsProfile GfxProfile = GraphicsProfile.Reach;

#if DEBUG
        public static bool FirstLoad = true;

        public static bool CancelQuickStart;
#endif

        public static ChatMode ActiveChatMode { get; set; } = ChatMode.Radio;

        private static bool contentLoaded;

        private static readonly Queue<Action> postContentLoadActions = new();

        public GameMain(string[] args)
        {
            Content.RootDirectory = "Content";
#if DEBUG && WINDOWS
            GraphicsAdapter.UseDebugLayers = true;
#endif
            GraphicsDeviceManager = new GraphicsDeviceManager(this)
            {
                IsFullScreen = false,
                GraphicsProfile = GfxProfile
            };
            GraphicsDeviceManager.ApplyChanges();

            Window.Title = "Barotrauma";

            Instance = this;

            if (!Directory.Exists(Content.RootDirectory))
            {
                throw new Exception("Content folder not found. If you are trying to compile the game from the source code and own a legal copy of the game, you can copy the Content folder from the game's files to BarotraumaShared/Content.");
            }

            GameSettings.Init();
            CreatureMetrics.Init();

            ConsoleArguments = args.ToImmutableArray();

            try
            {
                ConnectCommand = Barotrauma.Networking.ConnectCommand.Parse(ConsoleArguments);

                string clientNameFlagArg = args.FirstOrDefault(arg => arg.StartsWith("-username"));
                if (clientNameFlagArg != null)
                {
                    int nextIndex = args.IndexOf(clientNameFlagArg) + 1;
                    if (nextIndex < args.Length)
                    {
                        clientName = args[nextIndex];
                    }
                }
            }
            catch (IndexOutOfRangeException e)
            {
                DebugConsole.ThrowError($"Failed to parse console arguments ({string.Join(' ', ConsoleArguments)})", e);
                ConnectCommand = Option<ConnectCommand>.None();
            }

#if DEBUG
            if (ConsoleArguments.Contains("-multiclienttestmode"))
            {
                DebugConsole.NewMessage("Enabled MultiClientTestMode on the client");
                GameClient.MultiClientTestMode = true;
            }
#endif

            if (ConsoleArguments.Contains("-lenienthandshake"))
            {
                NetConfig.UseLenientHandshake = true;
            }

            GUI.KeyboardDispatcher = new EventInput.KeyboardDispatcher(Window);

            PerformanceCounter = new PerformanceCounter();

            IsFixedTimeStep = false;

            GameMain.ResetFrameTime();
            fixedTime = new GameTime();

            FarseerPhysics.Settings.AllowSleep = true;
            FarseerPhysics.Settings.ContinuousPhysics = false;
            FarseerPhysics.Settings.VelocityIterations = 1;
            FarseerPhysics.Settings.PositionIterations = 1;

            MainThread = Thread.CurrentThread;

            Window.FileDropped += OnFileDropped;

            ResolutionChanged += static () =>
            {
                PluginData.LoadedPluginData
                          .SelectMany(static d => d.OnResolutionChangedEvents.Values)
                          .ForEachMod(static e => e.Invoke());
            };
        }

        public static void ExecuteAfterContentFinishedLoading(Action action)
        {
            if (contentLoaded)
            {
                action();
                return;
            }
            postContentLoadActions.Enqueue(action);
        }

        public static void OnFileDropped(object sender, FileDropEventArgs args)
        {
            if (!(Screen.Selected is { } screen)) { return; }

            string filePath = args.FilePath;
            if (string.IsNullOrWhiteSpace(filePath)) { return; }

            string extension = Path.GetExtension(filePath).ToLower();

            System.IO.FileInfo info = new System.IO.FileInfo(args.FilePath);
            if (!info.Exists) { return; }

            screen.OnFileDropped(filePath, extension);
        }

        public void ApplyGraphicsSettings(bool recalculateFontsAndStyles = false)
        {
            StopGameplaySimulation();
            static void updateConfig()
            {
                var config = GameSettings.CurrentConfig;
                config.Graphics.Width = GraphicsWidth;
                config.Graphics.Height = GraphicsHeight;
                GameSettings.SetCurrentConfig(config);
            }

            int display = GameSettings.CurrentConfig.Graphics.Display;

            GraphicsWidth = GameSettings.CurrentConfig.Graphics.Width;
            GraphicsHeight = GameSettings.CurrentConfig.Graphics.Height;

            if (GraphicsWidth <= 0 || GraphicsHeight <= 0)
            {
                GraphicsWidth = GraphicsDevice.DisplayMode.Width;
                GraphicsHeight = GraphicsDevice.DisplayMode.Height;
                updateConfig();
            }

            switch (GameSettings.CurrentConfig.Graphics.DisplayMode)
            {
                case WindowMode.BorderlessWindowed:
                    GraphicsWidth = GraphicsDevice.DisplayMode.Width;
                    GraphicsHeight = GraphicsDevice.DisplayMode.Height;
                    updateConfig();
                    break;
                case WindowMode.Windowed:
                    GraphicsWidth = Math.Min(GraphicsDevice.DisplayMode.Width, GraphicsWidth);
                    GraphicsHeight = Math.Min(GraphicsDevice.DisplayMode.Height, GraphicsHeight);
                    updateConfig();
                    break;
            }
            GraphicsDeviceManager.GraphicsProfile = GfxProfile;
            GraphicsDeviceManager.PreferredBackBufferFormat = SurfaceFormat.Color;
            GraphicsDeviceManager.PreferMultiSampling = false;
            GraphicsDeviceManager.SynchronizeWithVerticalRetrace = GameSettings.CurrentConfig.Graphics.VSync;
            SetWindowMode(GameSettings.CurrentConfig.Graphics.DisplayMode, display);

            defaultViewport = new Viewport(0, 0, GraphicsWidth, GraphicsHeight);

            if (recalculateFontsAndStyles)
            {
                GUIStyle.RecalculateFonts();
                GUIStyle.RecalculateSizeRestrictions();
            }

            ResolutionChanged?.Invoke();
        }

        public void SetWindowMode(WindowMode windowMode, int display)
        {
            // We can't move the monitor while the window is fullscreen because of a restriction in SDL2, so as a workaround we switch to windowed mode first
            var prevDisplayMode = WindowMode;
            if (Window.TargetDisplay != display && prevDisplayMode != WindowMode.Windowed)
            {
                GraphicsDeviceManager.IsFullScreen = false;
                GraphicsDeviceManager.ApplyChanges();
            }
            Window.TargetDisplay = display;

            WindowMode = windowMode;
            GraphicsDeviceManager.HardwareModeSwitch = windowMode != WindowMode.BorderlessWindowed;
            GraphicsDeviceManager.IsFullScreen = windowMode == WindowMode.Fullscreen || windowMode == WindowMode.BorderlessWindowed;
            Window.IsBorderless = !GraphicsDeviceManager.HardwareModeSwitch;

            GraphicsDeviceManager.PreferredBackBufferWidth = GraphicsWidth;
            GraphicsDeviceManager.PreferredBackBufferHeight = GraphicsHeight;

            GraphicsDeviceManager.ApplyChanges();

            if (windowMode == WindowMode.BorderlessWindowed)
            {
                GraphicsWidth = GraphicsDevice.PresentationParameters.Bounds.Width;
                GraphicsHeight = GraphicsDevice.PresentationParameters.Bounds.Height;
                GraphicsDevice.Viewport = new Viewport(0,0,GraphicsWidth,GraphicsHeight);
                GraphicsDevice.ScissorRectangle = new Rectangle(0,0,GraphicsWidth,GraphicsHeight);
                GraphicsDeviceManager.PreferredBackBufferWidth = GraphicsWidth;
                GraphicsDeviceManager.PreferredBackBufferHeight = GraphicsHeight;

                GraphicsDeviceManager.ApplyChanges();
            }
        }

        public void ResetViewPort()
        {
            GraphicsDevice.Viewport = defaultViewport;
            GraphicsDevice.ScissorRectangle = defaultViewport.Bounds;
        }

        /// <summary>
        /// Allows the game to perform any initialization it needs to before starting to run.
        /// This is where it can query for any required services and load any non-graphic
        /// related content.  Calling base.Initialize will enumerate through any components
        /// and initialize them as well.
        /// </summary>
        protected override void Initialize()
        {
            base.Initialize();

            ApplyGraphicsSettings();

            ScissorTestEnable = new RasterizerState() { ScissorTestEnable = true };

            performanceCounterTimer = Stopwatch.StartNew();
            ResetIMEWorkaround();
        }

        /// <summary>
        /// LoadContent will be called once per game and is the place to load
        /// all of your content.
        /// </summary>
        protected override void LoadContent()
        {
            GraphicsWidth = GraphicsDevice.Viewport.Width;
            GraphicsHeight = GraphicsDevice.Viewport.Height;

            ApplyGraphicsSettings();

            ConvertUnits.SetDisplayUnitToSimUnitRatio(Physics.DisplayToSimRation);

            spriteBatch = new SpriteBatch(GraphicsDevice);
            TextureLoader.Init(GraphicsDevice);

            //do this here because we need it for the loading screen
            WaterRenderer.Instance = new WaterRenderer(base.GraphicsDevice);

            GraphicsQuad.Init(GraphicsDevice);

            GUI.Init();
            loadingScreenOpen = true;
            TitleScreen = new LoadingScreen(GraphicsDevice)
            {
                WaitForLanguageSelection = GameSettings.CurrentConfig.Language == LanguageIdentifier.None
            };

            initialLoading = ThreadManager.Instance.StartScopedThread("Load", Load, background: false);
        }

        internal void StopInitialLoading()
        {
            var work = initialLoading;
            initialLoading = null;
            work?.Dispose();
        }

        internal void StopBackgroundWork()
        {
            IsExiting = true;
            StopGameplaySimulation();
            while (mainThreadWorldHandoffs.TryDequeue(out var handoff)) { handoff.Discard(); }
            StopInitialLoading();
            TextureLoader.CancelAll();
            ThreadManager.Current?.Shutdown();
        }

        internal static void StopGameplaySimulation()
        {
            if (Instance is not { } game) { return; }
            if (game.gameplaySimulation is not { } simulation)
            {
                if (game.ownsBorrowedWorld && Thread.CurrentThread == MainThread) { game.stopBorrowedWorld = true; }
                return;
            }
            if (ThreadManager.IsClientSimulationThread)
            {
                throw new InvalidOperationException("A client world transition must be dispatched to the main thread.");
            }
            game.gameplaySimulation = null;
            simulation.Dispose();
            updateCount += simulation.TakeCompletedSteps();
        }

        internal static bool TryProcessGameplayHandoff(Action process) => ProcessHandoff(process, presentation: false);
        internal static bool TryCaptureWorldImage(Action draw) => ProcessHandoff(draw, presentation: true);

        internal static void ReloadGraphicsResource(Action reload)
        {
            if (GameplaySimulation.CurrentStep is { } step) { step.RunExclusive(reload); }
            else if (ThreadManager.Current is { } threads && Thread.CurrentThread != threads.MainThread)
            {
                threads.TryPostToMainThread(() => ReloadGraphicsResource(reload));
            }
            else if (Instance is { gameplaySimulation: not null } game) { game.WithInterfaceWorld(reload, submitReadyImage: false); }
            else { reload(); }
        }

        // UI input and callbacks must run once, even if a simulation step is in progress.
        // A step can itself request main-thread work before it can finish.
        private void WithInterfaceWorld(Action process, bool submitReadyImage = true)
        {
            while (true)
            {
                // Audio and HUD can wait for the simulation owner. Submit an
                // already recorded image before that wait consumes the overlap.
                if (submitReadyImage && IsGameplayStepRunning && GameScreen.HasPendingWorldImage && CanCaptureParallelDraw())
                {
                    GameScreen.SubmitReadyWorldImage();
                }

                if (ProcessHandoff(process, presentation: true, required: true)) { return; }
                CrossThread.ProcessTasks();
                ProcessMidStepHandoff();
            }
        }

        private bool ownsBorrowedWorld, stopBorrowedWorld;

        private static bool ProcessHandoff(Action process, bool presentation, bool required = false)
        {
            if (Instance is not { gameplaySimulation: { } simulation } game)
            {
                process();
                return true;
            }
            if (!(presentation ? simulation.TryBeginPresentation(required) : simulation.TryPauseAtHandoff())) { return false; }

            var previousSession = GameSession;
            int? previousRound = previousSession?.RoundWorldRevision;
            var previousLevel = Level.Loaded;
            var previousClient = Client;
            game.borrowedTrace = simulation.Trace;
            game.gameplaySimulation = null;
            game.ownsBorrowedWorld = true;
            game.stopBorrowedWorld = false;
            bool resume = false;
            try
            {
                process();
                if (required && Client?.AwaitingWorldOwnership != true)
                {
                    // Use the interface's existing lease if frame pacing skipped an idle window.
                    game.DrainMainThreadWorldHandoffs(betweenStepsOnly: true);
                }
                MessageBoxInput.Publish();
                resume = !game.stopBorrowedWorld && ReferenceEquals(previousSession, GameSession) &&
                    previousRound == GameSession?.RoundWorldRevision &&
                    ReferenceEquals(previousLevel, Level.Loaded) && ReferenceEquals(previousClient, Client) &&
                    !IsExiting && !game.loadingScreenOpen && !game.Paused && Screen.Selected == GameScreen &&
                    GameSession?.IsRunning == true && (Client == null || Client.CanRunIndependentWorld ||
                        (required && Client.AwaitingWorldOwnership));
            }
            finally
            {
                game.borrowedTrace = null;
                game.ownsBorrowedWorld = false;
                if (resume)
                {
                    game.gameplaySimulation = simulation;
                    if (presentation) { simulation.EndPresentation(resume: true); }
                    else { simulation.ResumeAfterHandoff(); }
                }
                else
                {
                    if (presentation) { simulation.EndPresentation(resume: false); }
                    simulation.Stop(flushCommands: false);
                    updateCount += simulation.TakeCompletedSteps();
                }
            }
            return true;
        }

        internal static bool DeferGameplayTransition(Action transition)
        {
            if (!HasGameplaySimulation && !ThreadManager.IsClientSimulationThread) { return false; }
            return ThreadManager.Instance.TryPostToMainThread(() =>
            {
                StopGameplaySimulation();
                transition();
            });
        }

        internal static bool TryQueueGameplayCommand(Action command)
        {
            if (Thread.CurrentThread != MainThread || Instance?.gameplaySimulation is not { } simulation)
            {
                return false;
            }
            var world = WorldStamp.Capture();
            simulation.PostCommand(() =>
            {
                if (world.IsCurrent) { command(); }
            });
            return true;
        }

        internal static void RunWorldUI(Action action) => GuiThreadOwnership.Post(action);

        internal readonly record struct WorldStamp(GameSession Session, int? Round, Level Level, GameClient Client)
        {
            internal static WorldStamp Capture() => new(GameSession, GameSession?.RoundWorldRevision,
                Barotrauma.Level.Loaded, GameMain.Client);
            internal bool IsCurrent => !IsExiting && this == Capture();
        }

        private readonly ConcurrentQueue<(WorldStamp? World, long Posted, Action Run)> interfaceWork = new();

        internal (int Count, long OldestTicks) PendingInterfaceNotifications() =>
            interfaceWork.TryPeek(out var head) ? (interfaceWork.Count, Stopwatch.GetTimestamp() - head.Posted) : default;

        internal static void PostInterfaceNotification(Action show, bool worldScoped = true)
        {
            if (!ThreadManager.IsClientSimulationThread && Thread.CurrentThread == MainThread &&
                !HasGameplaySimulation && Instance?.interfaceWork.IsEmpty != false)
            {
                show();
                return;
            }
            if (IsExiting || Instance == null)
            {
                DebugConsole.AddWarning("Could not enqueue an interface notification during shutdown.");
                return;
            }
            Instance.interfaceWork.Enqueue((worldScoped ? WorldStamp.Capture() : null, Stopwatch.GetTimestamp(), show));
        }

        private void ProcessInterfaceNotifications()
        {
            long start = Stopwatch.GetTimestamp();
            while (interfaceWork.TryDequeue(out var work))
            {
                if (work.World == null || work.World.Value.IsCurrent)
                {
                    PerformanceCounter.AddElapsedTicks("GUI:NotificationWait", Stopwatch.GetTimestamp() - work.Posted);
                    work.Run();
                }
                if (Stopwatch.GetTimestamp() - start >= Stopwatch.Frequency / 500) { break; }
            }
        }

        internal static bool TryPostWorldWork(Action action, Action discard, bool onMainThread) =>
            EnqueueWorldWork(action, discard, onMainThread, requiresInputBoundary: true);

        internal static bool TryPostGuiWorldWork(Action action, Action discard) =>
            EnqueueWorldWork(action, discard, onMainThread: true, requiresInputBoundary: false);

        private static bool EnqueueWorldWork(Action action, Action discard, bool onMainThread, bool requiresInputBoundary)
        {
            var world = WorldStamp.Capture();
            return ThreadManager.Current?.TryPostToMainThread(() =>
            {
                if (IsExiting || Instance is not { } game)
                {
                    discard();
                }
                else if (game.gameplaySimulation is not { } simulation)
                {
                    RunInRequestedWorld();
                }
                else if (onMainThread)
                {
                    game.mainThreadWorldHandoffs.Enqueue((RunInRequestedWorld, discard, requiresInputBoundary));
                }
                else
                {
                    simulation.PostCommand(RunInRequestedWorld, discard);
                }
            }) == true;

            void RunInRequestedWorld()
            {
                if (!world.IsCurrent)
                {
                    discard();
                }
                else
                {
                    action();
                }
            }
        }

        private void ProcessMidStepHandoff()
        {
            if (gameplaySimulation is not { NeedsExclusiveAccess: true } simulation) { return; }
            // A GUI query can immediately lead to another query in the same tick.
            // Service a short burst without waiting a render frame between them.
            long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
            do
            {
                bool guiQuery = simulation.IsGuiQuery;
                ProcessExclusiveRequest(simulation);
                if (!guiQuery) { break; }
            }
            while (gameplaySimulation == simulation && simulation.HasFollowupRequest(deadline));
        }

        private void ProcessExclusiveRequest(GameplaySimulation simulation)
        {
            var session = GameSession;
            var revision = session?.RoundWorldRevision;
            var level = Level.Loaded;
            var client = Client;
            borrowedTrace = simulation.Trace;
            gameplaySimulation = null;
            ownsBorrowedWorld = true;
            stopBorrowedWorld = false;
            bool completed = false;
            try
            {
                simulation.ProcessExclusiveWork();
                MessageBoxInput.Publish();
                completed = true;
            }
            finally
            {
                borrowedTrace = null;
                ownsBorrowedWorld = false;
                if (completed && !stopBorrowedWorld && !IsExiting && GameSession == session && session?.RoundWorldRevision == revision &&
                    level == Level.Loaded && client == Client && Screen.Selected == GameScreen)
                {
                    gameplaySimulation = simulation;
                    simulation.ResumeExclusiveStep();
                }
                else
                {
                    simulation.Stop(flushCommands: false);
                    updateCount += simulation.TakeCompletedSteps();
                }
            }
        }

        private void ProcessMainThreadWorldHandoffs()
        {
            if (!mainThreadWorldHandoffs.TryPeek(out var next) || Client?.AwaitingWorldOwnership == true) { return; }

            // GUI batches can use an idle slot without reserving the next simulation step.
            bool betweenStepsOnly = !next.RequiresInputBoundary;
            ProcessHandoff(() => DrainMainThreadWorldHandoffs(betweenStepsOnly), presentation: betweenStepsOnly);
        }

        private void DrainMainThreadWorldHandoffs(bool betweenStepsOnly)
        {
            // Keep FIFO order when GUI work shares the queue with input-ordered world commands.
            while (mainThreadWorldHandoffs.TryPeek(out var next) && (!betweenStepsOnly || !next.RequiresInputBoundary))
            {
                mainThreadWorldHandoffs.Dequeue().Run();
            }
        }

        private void Load(CancellationToken stopping)
        {
            static void log(string str)
            {
                if (GameSettings.CurrentConfig.VerboseLogging)
                {
                    DebugConsole.NewMessage(str, Color.Lime);
                }
            }
            
            log("LOADING COROUTINE");

            ContentPackageManager.LoadVanillaFileList();

            if (TitleScreen.WaitForLanguageSelection)
            {
                ContentPackageManager.VanillaCorePackage.LoadFilesOfType<TextFile>();
                TitleScreen.AvailableLanguages = TextManager.AvailableLanguages.OrderBy(l => l.Value != "english".ToIdentifier()).ThenBy(l => l.Value).ToArray();
                while (TitleScreen.WaitForLanguageSelection)
                {
                    if (stopping.WaitHandle.WaitOne((int)(Timing.Step * 1000)))
                    {
                        return;
                    }
                }
                LanguageIdentifier selectedLanguage = GameSettings.CurrentConfig.Language;
                //unload text files at this point - we only loaded for the purposes of the language selection screen,
                //they will be loaded "normally" with the rest of the files later
                ContentPackageManager.VanillaCorePackage.UnloadFilesOfType<TextFile>();
                //the selected language got unloaded, need to reselect it
                var config = GameSettings.CurrentConfig;
                config.Language = selectedLanguage;
                GameSettings.SetCurrentConfig(config);
                GameSettings.SaveCurrentConfig();
            }

            stopping.ThrowIfCancellationRequested();
            SoundManager = new Sounds.SoundManager();
            SoundManager.ApplySettings();

            if (GameSettings.CurrentConfig.EnableSplashScreen && !ConsoleArguments.Contains("-skipintro"))
            {
                var pendingSplashScreens = TitleScreen.PendingSplashScreens;
                float baseVolume = MathHelper.Clamp(GameSettings.CurrentConfig.Audio.SoundVolume * 2.0f, 0.0f, 1.0f);
                pendingSplashScreens.Enqueue(new LoadingScreen.PendingSplashScreen("Content/SplashScreens/Splash_UTG.webm", baseVolume * 0.5f));
                pendingSplashScreens.Enqueue(new LoadingScreen.PendingSplashScreen("Content/SplashScreens/Splash_FF.webm", baseVolume));
                pendingSplashScreens.Enqueue(new LoadingScreen.PendingSplashScreen("Content/SplashScreens/Splash_Daedalic.webm", baseVolume * 0.1f));
            }


            LegacySteamUgcTransition.Prepare();
            var contentPackageLoadRoutine = ContentPackageManager.Init();
            foreach (var progress in contentPackageLoadRoutine
                         .Select(p => p.Result).Successes())
            {
                const float min = 1f, max = 70f;
                if (IsExiting || stopping.IsCancellationRequested) { break; }
                TitleScreen.LoadState = MathHelper.Lerp(min, max, progress);
            }
            if (IsExiting || stopping.IsCancellationRequested) { return; }

            var corePackage = ContentPackageManager.EnabledPackages.Core;
            if (corePackage.EnableError.TryUnwrap(out var error))
            {
                if (error.ErrorsOrException.TryGet(out ImmutableArray<string> errorMessages))
                {
                    throw new Exception($"Error while loading the core content package \"{corePackage.Name}\": {errorMessages.First()}");
                }
                else if (error.ErrorsOrException.TryGet(out Exception exception))
                {
                    throw new Exception($"Error while loading the core content package \"{corePackage.Name}\": {exception.Message}", exception);
                }
            }

            TextManager.VerifyLanguageAvailable();

            if (!ThreadManager.Instance.TryPostToMainThread(() =>
                {
                    if (!IsExiting && !stopping.IsCancellationRequested) { FinishLoadingInterface(); }
                }) && !stopping.IsCancellationRequested)
            {
                throw new InvalidOperationException("Could not schedule client interface initialization.");
            }
        }

        private void FinishLoadingInterface()
        {
            SocialOverlay.Init();
            DebugConsole.Init();

            ContentPackageManager.LogEnabledRegularPackageErrors();

#if !DEBUG && !OSX
            GameAnalyticsManager.InitIfConsented();
#endif

            TaskPool.Add("InitRelayNetworkAccess", SteamManager.InitRelayNetworkAccess(), (t) => { });

            HintManager.Init();
            CoreEntityPrefab.InitCorePrefabs();
            GameModePreset.Init();

            SaveUtil.DeleteDownloadedSubs();
            SubmarineInfo.RefreshSavedSubs();

            TitleScreen.LoadState = 75.0f;

            GameScreen = new GameScreen(GraphicsDeviceManager.GraphicsDevice);

            ParticleManager = new ParticleManager(GameScreen.Cam);
            LightManager = new Lights.LightManager(base.GraphicsDevice);
            
            TitleScreen.LoadState = 80.0f;

            MainMenuScreen          = new MainMenuScreen(this);
            CrashInfoScreen = new CrashInfoScreen();
            ServerListScreen        = new ServerListScreen();

            TitleScreen.LoadState = 85.0f;

            if (SteamManager.IsInitialized)
            {
                Steamworks.SteamFriends.OnGameRichPresenceJoinRequested += OnInvitedToSteamGame;
                Steamworks.SteamFriends.OnGameLobbyJoinRequested += OnSteamLobbyJoinRequested;

                if (SteamManager.TryGetUnlockedAchievements(out List<Steamworks.Data.Achievement> achievements))
                {
                    //check the achievements too, so we don't consider people who've played the game before this "gamelaunchcount" stat was added as being 1st-time-players
                    //(people who have played previous versions, but not unlocked any achievements, will be incorrectly considered 1st-time-players, but that should be a small enough group to not skew the statistics)
                    if (!achievements.Any() && SteamManager.GetStatInt(AchievementStat.GameLaunchCount) <= 0)
                    {
                        IsFirstLaunch = true;
                        GameAnalyticsManager.AddDesignEvent("FirstLaunch");
                    }
                }
                SteamManager.IncrementStat(AchievementStat.GameLaunchCount, 1);
            }

            SubEditorScreen         = new SubEditorScreen();
            TestScreen              = new TestScreen();

            TitleScreen.LoadState = 90.0f;

            ParticleEditorScreen    = new ParticleEditorScreen();

            TitleScreen.LoadState = 95.0f;

            LevelEditorScreen       = new LevelEditorScreen();
            SpriteEditorScreen      = new SpriteEditorScreen();
            EventEditorScreen       = new EventEditorScreen();
            CharacterEditorScreen   = new CharacterEditor.CharacterEditorScreen();
            CampaignEndScreen       = new CampaignEndScreen();

#if DEBUG
            LevelGenerationParams.CheckValidity();
#endif

            if (CrashInfoScreen.ShouldShowCrashScreen())
            {
                CrashInfoScreen.Select();
            }
            else
            {
                MainMenuScreen.Select();
            }

            ContainerTagPrefab.CheckForContainerTagErrors();

            foreach (Identifier steamError in SteamManager.InitializationErrors)
            {
                new GUIMessageBox(TextManager.Get("Error"), TextManager.Get(steamError));
            }

            GameSettings.OnGameMainHasLoaded?.Invoke();

            TitleScreen.LoadState = 100.0f;
            HasLoaded = true;

            if (GameSettings.CurrentConfig.VerboseLogging) { DebugConsole.NewMessage("LOADING COROUTINE FINISHED", Color.Lime); }

            contentLoaded = true;
            while (postContentLoadActions.TryDequeue(out Action action))
            {
                action();
            }
        }

        /// <summary>
        /// UnloadContent will be called once per game and is the place to unload
        /// all content.
        /// </summary>
        protected override void UnloadContent()
        {
            StopBackgroundWork();
            CoroutineManager.StopCoroutines("Load");
            Video.Close();
            VoipCapture.Instance?.Dispose();
            SoundManager?.Dispose();
            MainThread = null;
        }

        private void OnInvitedToSteamGame(Steamworks.Friend friend, string connectCommand) => OnInvitedToSteamGame(connectCommand);

        private void OnInvitedToSteamGame(string connectCommand)
        {
            DebugConsole.NewMessage($"Invited to Steam game, connect command: {connectCommand}", Color.Lime);
            try
            {
                ConnectCommand = Barotrauma.Networking.ConnectCommand.Parse(ToolBox.SplitCommand(connectCommand));
            }
            catch (IndexOutOfRangeException e)
            {
#if DEBUG
                DebugConsole.ThrowError($"Failed to parse a Steam friend's connect invitation command ({connectCommand})", e);
#else
                DebugConsole.Log($"Failed to parse a Steam friend's connect invitation command ({connectCommand})\n" + e.StackTrace.CleanupStackTrace());
#endif
                ConnectCommand = Option<ConnectCommand>.None();
            }
        }

        private void OnSteamLobbyJoinRequested(Steamworks.Data.Lobby lobby, Steamworks.SteamId friendId)
        {
            SteamManager.JoinLobby(lobby.Id, true);
        }

        /// <summary>
        /// Allows the game to run logic such as updating the world,
        /// checking for collisions, gathering input, and playing audio.
        /// </summary>
        /// <param name="gameTime">Provides a snapshot of timing values.</param>
        protected override void Update(GameTime gameTime)
        {
            Timing.Accumulator += gameTime.ElapsedGameTime.TotalSeconds;
            if (Timing.Accumulator > Timing.AccumulatorMax)
            {
                //prevent spiral of death:
                //if the game's running too slowly then we have no choice but to skip a bunch of steps
                //otherwise it snowballs and becomes unplayable
                Timing.Accumulator = Timing.Step;
            }

            CrossThread.ProcessTasks();
            if (gameplaySimulationFailure is { } failure)
            {
                StopGameplaySimulation();
                throw new InvalidOperationException("The client simulation step failed.", failure);
            }
            ProcessMidStepHandoff();
            ProcessMainThreadWorldHandoffs();
            ProcessInterfaceNotifications();

            PlayerInput.UpdateVariable();
            gameplaySimulation?.SupplyInput(PlayerInput.ReadPlatformSample());

            if (SoundManager != null)
            {
                if (WindowActive || !GameSettings.CurrentConfig.Audio.MuteOnFocusLost)
                {
                    SoundManager.ListenerGain = SoundManager.CompressionDynamicRangeGain;
                }
                else
                {
                    SoundManager.ListenerGain = 0.0f;
                }
            }

            bool captureGameplayFrame = false;
            while (Timing.Accumulator >= Timing.Step)
            {
                if (gameplaySimulation == null)
                {
                    Timing.TotalTime += Timing.Step;
                    if (!Paused)
                    {
                        Timing.TotalTimeUnpaused += Timing.Step;
                    }
                }
                Stopwatch sw = new Stopwatch();
                sw.Start();

                foreach (var hook in PluginData.GetHooks<PluginOnPreUpdateDelegate>())
                {
                    hook((float)Timing.Step);
                }

                fixedTime.IsRunningSlowly = gameTime.IsRunningSlowly;
                TimeSpan addTime = new TimeSpan(0, 0, 0, 0, 16);
                fixedTime.ElapsedGameTime = addTime;
                fixedTime.TotalGameTime = fixedTime.TotalGameTime.Add(addTime);
                base.Update(fixedTime);

                PlayerInput.Update(Timing.Step);

                SocialOverlay.Instance?.Update();

                if (GCHelperOverlay)
                {
                    GCHelper.TryUpdateActive();
                }

                PluginLoader.CheckUnloadedPlugins();

                if (loadingScreenOpen)
                {
                    //reset accumulator if loading
                    // -> less choppy loading screens because the screen is rendered after each update
                    // -> no pause caused by leftover time in the accumulator when starting a new shift
                    ResetFrameTime();

                    if (!TitleScreen.PlayingSplashScreen)
                    {
                        SoundPlayer.Update((float)Timing.Step);
                        GUI.ClearUpdateList();
                        GUI.UpdateGUIMessageBoxesOnly((float)Timing.Step);
                    }

                    if (TitleScreen.LoadState >= 100.0f && !TitleScreen.PlayingSplashScreen &&
                        (!waitForKeyHit || ((PlayerInput.GetKeyboardState.GetPressedKeys().Length > 0 || PlayerInput.PrimaryMouseButtonClicked()) && WindowActive)))
                    {
                        loadingScreenOpen = false;
                    }

#if DEBUG
                    if (PlayerInput.KeyHit(Keys.LeftShift))
                    {
                        CancelQuickStart = !CancelQuickStart;
                    }

                    if (TitleScreen.LoadState >= 100.0f && !TitleScreen.PlayingSplashScreen &&
                        (GameSettings.CurrentConfig.AutomaticQuickStartEnabled ||
                         GameSettings.CurrentConfig.AutomaticCampaignLoadEnabled ||
                         GameSettings.CurrentConfig.TestScreenEnabled) && FirstLoad && !CancelQuickStart)
                    {
                        loadingScreenOpen = false;
                        FirstLoad = false;

                        if (GameSettings.CurrentConfig.TestScreenEnabled)
                        {
                            TestScreen.Select();
                        } 
                        else if (GameSettings.CurrentConfig.AutomaticQuickStartEnabled)
                        {
                            MainMenuScreen.QuickStart();
                        }
                        else if (GameSettings.CurrentConfig.AutomaticCampaignLoadEnabled)
                        {
                            var saveFiles = SaveUtil.GetSaveFiles(SaveUtil.SaveType.Singleplayer);
                            if (saveFiles.Count() > 0)
                            {
                                try
                                {
                                    SaveUtil.LoadGame(CampaignDataPath.CreateRegular(saveFiles.OrderBy(file => file.SaveTime).Last().FilePath));
                                }
                                catch (Exception e)
                                {
                                    DebugConsole.ThrowError("Loading save \"" + saveFiles.Last() + "\" failed", e);
                                    return;
                                }
                            }
                        }
                    }
#endif

                    Client?.Update((float)Timing.Step);
                }
                else if (HasLoaded)
                {
                    if (ConnectCommand.TryUnwrap(out var connectCommand))
                    {
                        StopGameplaySimulation();
                        DebugConsole.NewMessage($"Processing connect command: {connectCommand}...", Color.Lime);
                        if (Client != null)
                        {
                            Client.Quit();
                            Client = null;
                        }
                        MainMenuScreen.Select();

                        string clientNameString = clientName ?? MultiplayerPreferences.Instance.PlayerName.FallbackNullOrEmpty(SteamManager.GetUsername());

                        if (connectCommand.SteamLobbyIdOption.TryUnwrap(out var lobbyId))
                        {
                            DebugConsole.NewMessage($"Connecting to lobby ID {lobbyId}...", Color.Lime);
                            SteamManager.JoinLobby(lobbyId.Value, joinServer: true);
                        }
                        else if ((connectCommand.NameAndP2PEndpointsOption.TryUnwrap(out var nameAndEndpoint) && nameAndEndpoint is { ServerName: var serverName, Endpoints: var endpoints }))
                        {
                            Client = new GameClient(clientNameString,
                                endpoints.Cast<Endpoint>().ToImmutableArray(),
                                string.IsNullOrWhiteSpace(serverName) ? endpoints.First().StringRepresentation : serverName,
                                Option<int>.None());
                            DebugConsole.NewMessage($"Connecting to endpoint {endpoints.First().StringRepresentation}...", Color.Lime);
                        }
                        else if ((connectCommand.NameAndLidgrenEndpointOption.TryUnwrap(out var nameAndLidgrenEndpoint) && nameAndLidgrenEndpoint is { ServerName: var lidgrenServerName, Endpoint: var endpoint }))
                        {
                            Client = new GameClient(
                                clientNameString,
                                endpoint,
                                string.IsNullOrWhiteSpace(lidgrenServerName) ? endpoint.StringRepresentation : lidgrenServerName,
                                Option<int>.None());
                        }
                        else
                        {
                            DebugConsole.NewMessage($"Cannot connect: unrecognized connect command.", Color.Lime);
                        }

                        ConnectCommand = Option<ConnectCommand>.None();
                    }

                    if (gameplaySimulation != null)
                    {
                        WithInterfaceWorld(() => GameScreen.UpdateWorldAudio((float)Timing.Step));
                    }
                    else
                    {
                        SoundPlayer.Update((float)Timing.Step);
                    }

                    if ((PlayerInput.KeyDown(Keys.LeftControl) || PlayerInput.KeyDown(Keys.RightControl))
                        && (PlayerInput.KeyDown(Keys.LeftShift) || PlayerInput.KeyDown(Keys.RightShift))
                        && PlayerInput.KeyHit(Keys.Tab)
                        && SocialOverlay.Instance is { } socialOverlay)
                    {
                        socialOverlay.IsOpen = !socialOverlay.IsOpen;
                    }

                    if (PlayerInput.KeyHit(Keys.Escape) && WindowActive)
                    {
                        // Check if a text input is selected.
                        if (GUI.KeyboardDispatcher.Subscriber != null)
                        {
                            if (GUI.KeyboardDispatcher.Subscriber is GUITextBox textBox)
                            {
                                textBox.Deselect();
                            }
                            GUI.KeyboardDispatcher.Subscriber = null;
                        }
                        else if (SocialOverlay.Instance is { IsOpen: true })
                        {
                            SocialOverlay.Instance.IsOpen = false;
                        }
                        //if a verification prompt (are you sure you want to x) is open, close it
                        else if (GUIMessageBox.VisibleBox is GUIMessageBox { UserData: "verificationprompt" })
                        {
                            ((GUIMessageBox)GUIMessageBox.VisibleBox).Close();
                        }
                        else if (GUIMessageBox.VisibleBox?.UserData is RoundSummary { ContinueButton.Visible: true })
                        {
                            GUIMessageBox.RemoveMessageBox(GUIMessageBox.VisibleBox);
                        }
                        else if (ObjectiveManager.ContentRunning)
                        {
                            ObjectiveManager.CloseActiveContentGUI();
                        }
                        else if (GameSession.IsTabMenuOpen)
                        {
                            gameSession.ToggleTabMenu();
                        }
                        else if (GUIMessageBox.VisibleBox is GUIMessageBox { UserData: "bugreporter" })
                        {
                            ((GUIMessageBox)GUIMessageBox.VisibleBox).Close();
                        }
                        else if (CheckIfPluginHandledEscapeKey())
                        {
                            // Esc has been consumed, do nothing further with it
                        }
                        else if (GUI.PauseMenuOpen)
                        {
                            GUI.TogglePauseMenu();
                        }
                        else if (GameSession?.Campaign is { ShowCampaignUI: true, ForceMapUI: false })
                        {
                            GameSession.Campaign.ShowCampaignUI = false;
                        }
                        //open the pause menu if not controlling a character OR if the character has no UIs active that can be closed with ESC
                        else if ((Character.Controlled == null || !itemHudActive())
                            && CharacterHealth.OpenHealthWindow == null
                            && !CrewManager.IsCommandInterfaceOpen
                            && !(Screen.Selected is SubEditorScreen editor && !editor.WiringMode && Character.Controlled?.SelectedItem != null))
                        {
                            // Otherwise toggle pausing, unless another window/interface is open.
                            GUI.TogglePauseMenu();
                        }

                        static bool itemHudActive()
                        {
                            if (Character.Controlled?.SelectedItem == null) { return false; }
                            return
                                Character.Controlled.SelectedItem.ActiveHUDs.Any(ic => ic.GuiFrame != null) ||
                                ((Character.Controlled.ViewTarget as Item)?.Prefab?.FocusOnSelected ?? false);
                        }

                        static bool CheckIfPluginHandledEscapeKey()
                        {
                            foreach (var escKeyHook in PluginData.GetHooks<PluginHandleEscapeKeyDelegate>())
                            {
                                if (escKeyHook() == true) // a plugin consumed the esc key press
                                {
                                    return true;
                                }
                            }
                            return false;
                        }
                    }

#if DEBUG
                    if (NetworkMember == null)
                    {
                        if (PlayerInput.KeyHit(Keys.P) && !(GUI.KeyboardDispatcher.Subscriber is GUITextBox))
                        {
                            DebugConsole.Paused = !DebugConsole.Paused;
                        }
                    }
#endif

                    GUI.ClearUpdateList();
                    Paused =
                        (DebugConsole.IsOpen || DebugConsole.Paused ||
                            GUI.PauseMenuOpen || GUI.SettingsMenuOpen ||
                            (GameSession?.GameMode is TutorialMode && ObjectiveManager.ContentRunning)) &&
                        (NetworkMember == null || !NetworkMember.GameStarted);
                    if (GameSession?.GameMode != null && GameSession.GameMode.Paused)
                    {
                        Paused = true;
                        StopGameplaySimulation();
                        GameSession.GameMode.UpdateWhilePaused((float)Timing.Step);
                    }

#if !DEBUG
                    if (NetworkMember == null && !WindowActive && !Paused && true && GameSettings.CurrentConfig.PauseOnFocusLost &&
                        Screen.Selected != MainMenuScreen && Screen.Selected != ServerListScreen && Screen.Selected != NetLobbyScreen &&
                        Screen.Selected != SubEditorScreen && Screen.Selected != LevelEditorScreen)
                    {
                        GUI.TogglePauseMenu();
                        Paused = true;
                    }
#endif

                    bool awaitingNetworkWorld = Client?.AwaitingWorldOwnership == true;
                    bool runIndependentWorld = !awaitingNetworkWorld && !Paused && Screen.Selected == GameScreen &&
                        (Client == null || Client.CanRunIndependentWorld) && GameSession?.IsRunning == true &&
                        !CoroutineManager.IsCoroutineRunning("LevelTransition");
                    if (!runIndependentWorld && !awaitingNetworkWorld)
                    {
                        StopGameplaySimulation();
                    }

                    WithInterfaceWorld(() =>
                    {
                        Screen.Selected.AddToGUIUpdateList();
                        Client?.AddToGUIUpdateList();
                        SubmarinePreview.AddToGUIUpdateList();
                        FileSelection.AddToGUIUpdateList();
                        DebugConsole.AddToGUIUpdateList();
                        DebugConsole.Update((float)Timing.Step);
                    });

                    if (!Paused && !awaitingNetworkWorld)
                    {
                        if (runIndependentWorld && Screen.Selected == GameScreen)
                        {
                            if (gameplaySimulation == null)
                            {
                                MessageBoxInput.Publish();
                                GameScreen.CaptureParallelDrawData = CanCaptureParallelDraw();
                                GameScreen.CapturePresentation(new ClientSimulationTick(0, Stopwatch.GetTimestamp(), 0));
                                GameScreen.BeginPresentationCycle();
                                gameplaySimulation = new GameplaySimulation(GameScreen, PlayerInput.ReadPlatformSample(),
                                    error => gameplaySimulationFailure = error);
                            }
                        }
                        else
                        {
                            Screen.Selected.Update(Timing.Step);
                        }
                    }
                    else if (!awaitingNetworkWorld && ObjectiveManager.ContentRunning && GameSession?.GameMode is TutorialMode tutorialMode)
                    {
                        ObjectiveManager.VideoPlayer.Update();
                        tutorialMode.Update((float)Timing.Step);
                    }
                    else if (!awaitingNetworkWorld)
                    {
                        if (Screen.Selected.Cam == null)
                        {
                            DebugConsole.Paused = false;
                        }
                        else
                        {
                            Screen.Selected.Cam.MoveCamera((float)Timing.Step, allowMove: DebugConsole.Paused, allowZoom: DebugConsole.Paused);
                        }
                    }

                    Client?.Update((float)Timing.Step);

                    if (gameplaySimulation != null)
                    {
                        WithInterfaceWorld(() =>
                        {
                            GameScreen.UpdateWorldInterface((float)Timing.Step);
                            GUI.Update((float)Timing.Step);
                        });
                    }
                    else { GUI.Update((float)Timing.Step); }

#if DEBUG
                    if (DebugDraw && GUI.MouseOn != null && PlayerInput.IsCtrlDown() && PlayerInput.KeyHit(Keys.G))
                    {
                        List<GUIComponent> hierarchy = new List<GUIComponent>();
                        var currComponent = GUI.MouseOn;
                        while (currComponent != null)
                        {
                            hierarchy.Add(currComponent);
                            currComponent = currComponent.Parent;
                        }
                        DebugConsole.NewMessage("*********************");
                        foreach (var component in hierarchy)
                        {
                            if (component is { MouseRect: var mouseRect, Rect: var rect })
                            {
                                DebugConsole.NewMessage($"{component.GetType().Name} {component.Style?.Name ?? "[null]"} {rect.Bottom} {mouseRect.Bottom}", mouseRect!=rect ? Color.Lime : Color.Red);
                            }
                        }
                    }
#endif
                }

                CoroutineManager.Update(Paused, (float)Timing.Step);

                SteamManager.Update((float)Timing.Step);

                TaskPool.Update();

                SoundManager?.Update();

                Timing.Accumulator -= Timing.Step;

                updateCount += gameplaySimulation?.TakeCompletedSteps() ?? 1;

                foreach (var hook in PluginData.GetHooks<PluginOnPostUpdateDelegate>())
                {
                    hook((float)Timing.Step);
                }
                if (!loadingScreenOpen && HasLoaded && Screen.Selected == GameScreen)
                {
                    captureGameplayFrame = true;
                }
                sw.Stop();
                PerformanceCounter.AddElapsedTicks("Update", sw.ElapsedTicks);
                PerformanceCounter.UpdateTimeGraph.Update(sw.ElapsedTicks * 1000.0f / (float)Stopwatch.Frequency);
            }

            if (gameplaySimulation != null)
            {
                MessageBoxInput.Publish();
            }

            if (!Paused) 
            { 
                Timing.Alpha = Timing.Accumulator / Timing.Step;
            }

            // Keep the legacy update-side projection available to cursor and
            // interaction code outside the render frame's captured poses.
            if (gameplaySimulation == null && !loadingScreenOpen && HasLoaded && Screen.Selected == GameScreen)
            {
                GameScreen.RefreshGameplayProjection();
                if (captureGameplayFrame)
                {
                    GameScreen.CaptureParallelDrawData = CanCaptureParallelDraw();
                    GameScreen.CapturePresentation();
                    GameScreen.BeginPresentationCycle();
                }
            }

            if (performanceCounterTimer.ElapsedMilliseconds > 1000)
            {
                CurrentUpdateRate = (int)Math.Round(updateCount / (double)(performanceCounterTimer.ElapsedMilliseconds / 1000.0));
                performanceCounterTimer.Restart();
                updateCount = 0;
            }
        }

        public static void ResetFrameTime()
        {
            Timing.Accumulator = 0.0f;
        }

        private void FixRazerCortex()
        {
#if WINDOWS
            //Razer Cortex's overlay is broken.
            //For whatever reason, it messes up the blendstate and,
            //because MonoGame reasonably assumes that you don't need
            //to touch it if you're setting it to the exact same one
            //you were already using, it doesn't fix Razer's mess.
            //Therefore, we need to change the blendstate TWICE:
            //once to force MonoGame to change it, and then again to
            //use the blendstate we actually want.
            var oldBlendState = GraphicsDevice.BlendState;
            GraphicsDevice.BlendState = oldBlendState == BlendState.Opaque ? BlendState.NonPremultiplied : BlendState.Opaque;
            GraphicsDevice.BlendState = oldBlendState;
#endif
        }
        
        private static readonly ParallelPatchContract drawPatchContract = new(
            [typeof(GameMain).GetMethod(nameof(Draw), BindingFlags.Instance | BindingFlags.NonPublic),
             typeof(GameMain).GetMethod(nameof(EndDraw), BindingFlags.Instance | BindingFlags.NonPublic),
             typeof(Game).GetMethod("DoDraw", BindingFlags.Instance | BindingFlags.NonPublic),
             typeof(Game).GetMethod(nameof(BeginDraw), BindingFlags.Instance | BindingFlags.NonPublic),
             typeof(Game).GetMethod(nameof(EndDraw), BindingFlags.Instance | BindingFlags.NonPublic)],
            [typeof(GameScreen).GetMethod(nameof(GameScreen.Draw)), typeof(GUI).GetMethod(nameof(GUI.Draw), [typeof(Camera), typeof(SpriteBatch)])],
            []);
        private long drawHandoffRequested;
        internal static bool DrawingExclusiveWorld { get; private set; }
        private bool CanCaptureParallelDraw()
        {
            string reason = Screen.Selected != GameScreen ? "OtherScreen" :
                loadingScreenOpen ? "Loading" :
                DebugDraw ? "DebugDraw" :
                LightManager.DebugLos ? "DebugLos" :
                !PluginData.LoadedPluginData.IsEmpty ? "CodePlugins" :
                !drawPatchContract.CanRun() ? "DrawPatch" : null;
            if (reason == null) { return true; }
            DrawTrace?.RecordDrawVeto(reason);
            return false;
        }

        protected override void DrawFrame(GameTime gameTime)
        {
            if (gameplaySimulation == null)
            {
                drawHandoffRequested = 0;
                DrawingExclusiveWorld = HasLoaded && Screen.Selected == GameScreen && !CanCaptureParallelDraw();
                try { base.DrawFrame(gameTime); }
                finally { DrawingExclusiveWorld = false; }
                return;
            }
            // While the worker still owns the world, a draw with no pending
            // commands can only repeat the image already on the display.
            if (drawHandoffRequested == 0 && GameScreen.CaptureParallelDrawData &&
                gameplaySimulation.IsRunningStep && GameScreen.CanWaitForWorldImage &&
                Timing.FrameLimit <= 0 && !GameSettings.CurrentConfig.Graphics.VSync)
            {
                gameplaySimulation.WaitForPresentationOpportunity();
            }

            GameScreen.CaptureParallelDrawData = CanCaptureParallelDraw();
            if (drawHandoffRequested == 0 && GameScreen.CaptureParallelDrawData)
            {
                base.DrawFrame(gameTime);
                return;
            }

            DrawAtHandoff(gameTime);
        }

        private void DrawAtHandoff(GameTime gameTime)
        {
            // A code plugin can attach arbitrary GUI draw delegates without a
            // Harmony transaction. Cover dynamically added callbacks as well.
            if (drawHandoffRequested == 0) { drawHandoffRequested = Stopwatch.GetTimestamp(); }
            bool drew = ProcessHandoff(() =>
            {
                long start = Stopwatch.GetTimestamp();
                PerformanceCounter.AddElapsedTicks("Draw:CompatibilityWait", start - drawHandoffRequested);
                DrawTrace?.RecordDraw("CompatibilityWait", ticks: start - drawHandoffRequested);
                drawHandoffRequested = 0;
                DrawingExclusiveWorld = true;
                try { base.DrawFrame(gameTime); }
                finally
                {
                    DrawingExclusiveWorld = false;
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    PerformanceCounter.AddElapsedTicks("Draw:CompatibilityExclusive", elapsed);
                    DrawTrace?.RecordDraw("CompatibilityExclusive", ticks: elapsed);
                }
            }, presentation: true);
            if (!drew)
            {
                GameScreen?.BeginPresentationCycle();
                gameplaySimulation?.WaitForPresentationOpportunity();
            }
        }

        protected override void Draw(GameTime gameTime)
        {
            Stopwatch sw = new Stopwatch();
            sw.Start();
            
            FixRazerCortex();
            
            double deltaTime = gameTime.ElapsedGameTime.TotalSeconds;

            if (Timing.FrameLimit > 0)
            {
                double step = 1.0 / Timing.FrameLimit;
                while (!GameSettings.CurrentConfig.Graphics.VSync && sw.Elapsed.TotalSeconds + deltaTime < step)
                {
                    Thread.Sleep(1);
                }
            }

            PerformanceCounter.Update(sw.Elapsed.TotalSeconds + deltaTime);

            if (loadingScreenOpen)
            {
                TitleScreen.Draw(spriteBatch, base.GraphicsDevice, (float)deltaTime);
            }
            else if (HasLoaded)
            {
                Screen.Selected.Draw(deltaTime, base.GraphicsDevice, spriteBatch);
            }

            if (DebugDraw && GUI.MouseOn != null)
            {
                spriteBatch.Begin();
                if (PlayerInput.IsCtrlDown() && PlayerInput.KeyDown(Keys.G))
                {
                    List<GUIComponent> hierarchy = new List<GUIComponent>();
                    var currComponent = GUI.MouseOn;
                    while (currComponent != null)
                    {
                        hierarchy.Add(currComponent);
                        currComponent = currComponent.Parent;
                    }

                    Color[] colors = { Color.Lime, Color.Yellow, Color.Aqua, Color.Red };
                    for (int index = 0; index < hierarchy.Count; index++)
                    {
                        var component = hierarchy[index];
                        if (component is { MouseRect: var mouseRect, Rect: var rect })
                        {
                            if (mouseRect.IsEmpty) { mouseRect = rect; }
                            mouseRect.Location += (index%2,(index%4)/2);
                            GUI.DrawRectangle(spriteBatch, mouseRect, colors[index%4]);
                        }
                    }
                }
                else
                {
                    GUI.DrawRectangle(spriteBatch, GUI.MouseOn.MouseRect, Color.Lime);
                    GUI.DrawRectangle(spriteBatch, GUI.MouseOn.Rect, Color.Cyan);
                }
                spriteBatch.End();
            }

            sw.Stop();
            PerformanceCounter.AddElapsedTicks("Draw", sw.ElapsedTicks);
            PerformanceCounter.DrawTimeGraph.Update(sw.ElapsedTicks * 1000.0f / (float)Stopwatch.Frequency);
        }

        protected override void EndDraw()
        {
            GameScreen?.BeginPresentationCycle();
            base.EndDraw();
        }


        public static void QuitToMainMenu(bool save, bool showVerificationPrompt)
        {
            if (showVerificationPrompt)
            {
                string text = (Screen.Selected is CharacterEditor.CharacterEditorScreen || Screen.Selected is SubEditorScreen) ? "PauseMenuQuitVerificationEditor" : "PauseMenuQuitVerification";
                var msgBox = new GUIMessageBox("", TextManager.Get(text), new LocalizedString[] { TextManager.Get("Yes"), TextManager.Get("Cancel") })
                {
                    UserData = "verificationprompt"
                };
                msgBox.Buttons[0].OnClicked = (yesBtn, userdata) =>
                {
                    QuitToMainMenu(save);
                    return true;
                };
                msgBox.Buttons[0].OnClicked += msgBox.Close;
                msgBox.Buttons[1].OnClicked += msgBox.Close;
            }
        }

        public static void QuitToMainMenu(bool save)
        {
            if (DeferGameplayTransition(() => QuitToMainMenu(save))) { return; }
            CreatureMetrics.Save();
            if (save)
            {
                GUI.SetSavingIndicatorState(true);

                GameSession.Campaign?.HandleSaveAndQuit();
                if (GameSession.Submarine != null && !GameSession.Submarine.Removed)
                {
                    GameSession.SubmarineInfo = new SubmarineInfo(GameSession.Submarine);
                }
                GameSession.Campaign?.End();
                
                SaveUtil.SaveGame(GameSession.DataPath);
            }

            CleanUpReferencesToGameSession();

            if (Client != null)
            {
                Client.Quit();
                Client = null;
            }

            CoroutineManager.StopCoroutines("EndCinematic");

            if (GameSession != null && GameSession.IsRunning)
            {
                AchievementManager.OnRoundEnded(GameSession, roundInterrupted: true);                
                GameAnalyticsManager.AddProgressionEvent(GameAnalyticsManager.ProgressionStatus.Fail,
                    GameSession.GameMode?.Preset.Identifier.Value ?? "none",
                    GameSession.RoundDuration);
                string eventId = "QuitRound:" + (GameSession.GameMode?.Preset.Identifier.Value ?? "none") + ":";
                //disabled to reduce the amount of data we collect through GA
                /*GameAnalyticsManager.AddDesignEvent(eventId + "EventManager:CurrentIntensity", GameSession.EventManager.CurrentIntensity);
                foreach (var activeEvent in GameSession.EventManager.ActiveEvents)
                {
                    GameAnalyticsManager.AddDesignEvent(eventId + "EventManager:ActiveEvents:" + activeEvent.Prefab.Identifier);
                }*/
                GameSession.LogEndRoundStats(eventId);
                if (GameSession.GameMode is TutorialMode tutorialMode)
                {
                    tutorialMode.Tutorial?.Stop();
                }
            }
            GUIMessageBox.CloseAll();
            MainMenuScreen.Select();
            GameSession = null;
        }

        public static void CleanUpReferencesToGameSession()
        {
            StopGameplaySimulation();
            NetLobbyScreen?.Release();
            NetLobbyScreen = null;
            Reputation.OnAnyReputationValueChanged.ClearAll();
            LightManager.CleanUpReferences();
            ParticleManager.ClearParticles();

            Submarine.CleanUpStaticReferences();
            MapEntity.CleanUpStaticReferences();
            InteractionLabelManager.CleanUpStaticReferences();
            HintManager.CleanUpStaticReferences();
            AchievementManager.CleanUpStaticReferences();
            CharacterHUD.CleanUpStaticReferences();
            SpeechBubbleManager.ClearSpeechBubbles();
            AIObjectiveFindThieves.CleanUpStaticReferences();

            WaterRenderer.Instance.IndoorsVertices.Clear();
            WaterRenderer.Instance.PositionInIndoorsBuffer.Clear();
        }

        public void ShowBugReporter()
        {
            if (GUIMessageBox.VisibleBox != null && 
                GUIMessageBox.VisibleBox.UserData as string == "bugreporter")
            {
                return;
            }

            var msgBox = new GUIMessageBox(TextManager.Get("bugreportbutton"), "")
            {
                UserData = "bugreporter",
                DrawOnTop = true
            };
            var linkHolder = new GUILayoutGroup(new RectTransform(new Vector2(1.0f, 1.0f), msgBox.Content.RectTransform)) { Stretch = true, RelativeSpacing = 0.025f };
            linkHolder.RectTransform.MaxSize = new Point(int.MaxValue, linkHolder.Rect.Height);

#if !UNSTABLE
            new GUIButton(new RectTransform(new Vector2(1.0f, 1.0f), linkHolder.RectTransform), TextManager.Get("bugreportfeedbackform"), style: "MainMenuGUIButton", textAlignment: Alignment.Left)
            {
                UserData = "https://steamcommunity.com/app/602960/discussions/1/",
                OnClicked = (btn, userdata) =>
                {
                    if (!SteamManager.OverlayCustomUrl(userdata as string))
                    {
                        ShowOpenUriPrompt(userdata as string);
                    }
                    msgBox.Close();
                    return true;
                }
            };
#endif

            new GUIButton(new RectTransform(new Vector2(1.0f, 1.0f), linkHolder.RectTransform), TextManager.Get("bugreportgithubform"), style: "MainMenuGUIButton", textAlignment: Alignment.Left)
            {
                UserData = "https://github.com/FakeFishGames/Barotrauma/discussions/new?category=bug-reports",
                OnClicked = (btn, userdata) =>
                {
                    ShowOpenUriPrompt(userdata as string);
                    msgBox.Close();
                    return true;
                }
            };

            msgBox.InnerFrame.RectTransform.MinSize = new Point(0,
                msgBox.InnerFrame.Rect.Height + linkHolder.Rect.Height + msgBox.Content.AbsoluteSpacing * 2 + (int)(50 * GUI.Scale));
        }

        static bool waitForKeyHit = true;
        public CoroutineHandle ShowLoading(IEnumerable<CoroutineStatus> loader, bool waitKeyHit = true)
        {
            StopGameplaySimulation();
            waitForKeyHit = waitKeyHit;
            loadingScreenOpen = true;
            TitleScreen.LoadState = 0f;
            return CoroutineManager.StartCoroutine(CoroutineThread.Main, TitleScreen.DoLoading(loader));
        }

        protected override void OnExiting(object sender, EventArgs args)
        {
            IsExiting = true;
            StopInitialLoading();
            CreatureMetrics.Save();
            DebugConsole.NewMessage("Exiting...");
            Client?.Quit();
            StopBackgroundWork();
            SteamManager.ShutDown();

            try
            {
                SaveUtil.CleanUnnecessarySaveFiles();
            }
            catch (Exception e)
            {
                DebugConsole.ThrowError("Error while cleaning unnecessary save files", e);
            }

            if (GameAnalyticsManager.SendUserStatistics) { GameAnalyticsManager.ShutDown(); }
            if (GameSettings.CurrentConfig.SaveDebugConsoleLogs
                || GameSettings.CurrentConfig.VerboseLogging) { DebugConsole.SaveLogs(); }

            base.OnExiting(sender, args);
        }

        public static GUIMessageBox ShowOpenUriPrompt(string url, string promptTextTag = "openlinkinbrowserprompt", string promptExtensionTag = null)
        {
            LocalizedString text = TextManager.GetWithVariable(promptTextTag, "[link]", url);
            LocalizedString extensionText = TextManager.Get(promptExtensionTag);
            if (!extensionText.IsNullOrEmpty())
            {
                text += $"\n\n{extensionText}";
            }
            return ShowOpenUriPrompt(url, text);
        }

        public static GUIMessageBox ShowOpenUriPrompt(string url, LocalizedString promptText)
        {
            if (string.IsNullOrEmpty(url)) { return null; }
            if (GUIMessageBox.VisibleBox?.UserData as string == "verificationprompt") { return null; }

            var msgBox = new GUIMessageBox("", promptText, new LocalizedString[] { TextManager.Get("Yes"), TextManager.Get("No") })
            {
                UserData = "verificationprompt"
            };
            msgBox.Buttons[0].OnClicked = (btn, userdata) =>
            {
                try
                {
                    ToolBox.OpenFileWithShell(url);
                }
                catch (Exception e)
                {
                    DebugConsole.ThrowError($"Failed to open the url {url}", e);
                }
                msgBox.Close();
                return true;
            };
            msgBox.Buttons[1].OnClicked = msgBox.Close;
            return msgBox;
        }

        /*
         * On some systems, IME input is enabled by default, and being able to set the game to a state
         * where it doesn't accept IME input on game launch seems very inconsistent.
         * This function quickly cycles through IME input states and is called from couple different places
         * to ensure that IME input is disabled properly when it's not needed.
         */
        public static void ResetIMEWorkaround()
        {
            Rectangle rect = new Rectangle(0, 0, GraphicsWidth, GraphicsHeight);
            TextInput.SetTextInputRect(rect);
            TextInput.StartTextInput();
            TextInput.SetTextInputRect(rect);
            TextInput.StopTextInput();
        }
    }
}
