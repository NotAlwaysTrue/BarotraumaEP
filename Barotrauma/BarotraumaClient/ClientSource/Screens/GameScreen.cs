using Barotrauma.Extensions;
using Barotrauma.Lights;
using Barotrauma.Particles;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Barotrauma
{
    public partial class GameScreen : Screen
    {
        private RenderTarget2D renderTargetBackground;
        private RenderTarget2D renderTarget;
        private RenderTarget2D renderTargetWater;
        private RenderTarget2D renderTargetFinal;

        private RenderTarget2D renderTargetDamageable;
        private RenderTarget2D completedImage;
        private PresentationStamp? completedImageStamp;

        public readonly Effect DamageEffect;
        private readonly Texture2D damageStencil;
        private readonly Texture2D distortTexture;        

        private float fadeToBlackState;
        private readonly Camera renderCamera = new(presentationOnly: true);
        private (PresentationFrame Frame, float Alpha, bool LosPrepared)? mapDrawState;

        private sealed class PresentationFrame
        {
            internal WaterRenderFrame Water { get; } = new();
            internal PositionIndicatorFrame Indicators { get; } = new();
            internal WorldRenderPoses Poses { get; } = new();
            internal Camera.RenderState Camera;
            internal ClientSimulationTick? Tick;
            internal PresentationStamp Stamp;
            internal bool HasDrawData;
            internal WorldEffects Effects;
            internal Vector2? ListenerTarget;
            internal readonly CharacterHealth.WindowView[] HealthWindows = new CharacterHealth.WindowView[4];
            internal CharacterHealth.WindowIntent HealthWindowIntent;
            internal Character SelectedHealthTarget;

            internal float InterpolationAlpha()
            {
                if (Tick is not { } tick) { return (float)Timing.Alpha; }
                double elapsed = (Stopwatch.GetTimestamp() - tick.Deadline) / (double)Stopwatch.Frequency;
                return (float)Math.Clamp(elapsed / ClientSimulationTick.StepSeconds, 0.0, 1.0);
            }
        }

        private readonly record struct PresentationStamp(GameMain.WorldStamp World, long ResourceRevision)
        {
            internal bool IsCurrent(PresentationResources owner) =>
                World.IsCurrent && ResourceRevision == owner.Revision;
        }

        private readonly record struct WorldEffects(
            bool ControlledCharacter, LosMode LosMode, float LosAlpha,
            float ObstructVision, Vector2 Cursor,
            float DamageOverlay, float Blur, float Distortion, float RadialDistortion,
            float CharacterChromaticAberration, float LevelChromaticAberration,
            float Grain, Color GrainColor, float FadeToBlack, bool ChromaticAberrationEnabled, bool RadialDistortionEnabled);

        private PresentationFrameBuffer<PresentationFrame> presentationFrames = NewPresentation();

        private static PresentationFrameBuffer<PresentationFrame> NewPresentation() =>
            new(static () => new PresentationFrame());

        // Only the main thread advances the consumer slot. All consumers in this
        // presentation cycle share that slot and its interpolation instant.
        private float presentationAlpha;
        internal volatile bool CaptureParallelDrawData = true;
        private readonly PresentationResources resources = new();

        // A frame whose capture began before the release may still reference the resource.
        internal static void RetireResource(GraphicsResource resource)
        {
            if (resource == null || GameMain.IsExiting) { return; }
            if (ThreadManager.Current is { } threads && Thread.CurrentThread != threads.MainThread)
            {
                threads.TryPostToMainThread(() => RetireResource(resource));
                return;
            }
            if (GameMain.GameScreen is { } screen && (Screen.Selected == screen || screen.resources.Drawing))
            {
                screen.resources.Retire(resource);
                if (Screen.Selected != screen) { screen.resources.ReleaseThrough(screen.resources.Revision); }
            }
            else
            {
                resource.Dispose();
            }
        }

        internal void BeginPresentationCycle()
        {
            Volatile.Read(ref presentationFrames).BeginReadCycle();
            if (Screen.Selected != this) { DiscardPendingWorldImage(); }
            if (resources.HasRetired && Screen.Selected != this && !GameMain.HasGameplaySimulation)
            {
                ResetPresentation();
            }
        }

        private PresentationFrame ReadPresentation(bool requireDrawData = true)
        {
            if (GameMain.DrawingExclusiveWorld)
            {
                presentationAlpha = (float)Timing.Alpha;
                return null;
            }
            var presentation = Volatile.Read(ref presentationFrames).ReadForCycle(out bool firstRead, out bool consumed);
            if (firstRead)
            {
                if (presentation != null)
                {
                    GameMain.DrawTrace?.RecordDraw(consumed ? "Consumed" : "Reread", presentation.Tick?.Number);
                }
                presentationAlpha = presentation?.InterpolationAlpha() ?? (float)Timing.Alpha;
                if (presentation != null) { resources.ReleaseThrough(presentation.Stamp.ResourceRevision); }
                if (presentation?.Tick is { } tick)
                {
                    GameMain.PerformanceCounter?.AddElapsedTicks("Draw:PresentationAge", Math.Max(0L, Stopwatch.GetTimestamp() - tick.Deadline));
                }
            }
            return presentation != null && presentation.Stamp.IsCurrent(resources) &&
                (presentation.HasDrawData || !requireDrawData) ? presentation : null;
        }

        private void ResetPresentation()
        {
            DiscardPendingWorldImage();
            WaterRenderer.Instance?.InvalidateGeometry();
            Volatile.Write(ref presentationFrames, NewPresentation());
            completedImageStamp = null;
            RetireResource(completedImage);
            completedImage = null;
            lastImageTime = 0;
            lastIdleSubmissionStep = -1;
            resources.ReleaseThrough(resources.Revision);
        }

        [SimulationThread]
        internal void CapturePresentation(ClientSimulationTick? tick = null)
        {
            long start = Stopwatch.GetTimestamp();
            var frames = Volatile.Read(ref presentationFrames);
            var frame = frames.Writable;
            frame.Stamp = new PresentationStamp(GameMain.WorldStamp.Capture(), resources.Revision);
            frame.Tick = tick;
            frame.HasDrawData = CaptureParallelDrawData;
            Rectangle view = cam.GetSimulationView();
            frame.Camera = cam.CaptureRenderState();
            Character controlled = Character.Controlled;
            frame.HealthWindowIntent = CharacterHealth.PendingWindow;
            var selected = controlled?.SelectedCharacter;
            frame.SelectedHealthTarget = selected?.Inventory != null && controlled.Params.CanInteract &&
                !controlled.IsIncapacitated && controlled.Stun <= 0.0f ? selected : null;
            if (ThreadManager.IsClientSimulationThread)
            {
                controlled?.CharacterHealth.UpdateScreenEffects((float)Timing.Step);
                frame.SelectedHealthTarget?.CharacterHealth.UpdateScreenEffects((float)Timing.Step);
            }
            frame.HealthWindows[0] = CharacterHealth.WindowView.Capture(controlled, controlled);
            frame.HealthWindows[1] = CharacterHealth.WindowView.Capture(selected, controlled);
            frame.HealthWindows[2] = CharacterHealth.WindowView.Capture(controlled?.FocusedCharacter, controlled);
            var requested = frame.HealthWindowIntent is { } intent && intent.World.IsCurrent ? intent.Target : CharacterHealth.OpenHealthWindow;
            frame.HealthWindows[3] = CharacterHealth.WindowView.Capture(requested?.Character, controlled);
            frame.ListenerTarget = (controlled?.ViewTarget ?? controlled)?.WorldPosition;
            if (!frame.HasDrawData)
            {
                Publish(full: false);
                return;
            }
            frame.Effects = CaptureWorldEffects();
            Submarine.CullEntitiesInView(view);
            frame.Poses.Capture();
            if (controlled == null) { frame.Indicators.Capture(frame.Poses.Characters); }
            frame.Poses.CaptureInteractionHud(tick.HasValue);
            using (new WorldRenderPoses.DrawScope(frame.Poses, 1.0f))
            {
                UpdateCharacterVisibility(frame.Poses.Characters, view, updateDrawPositions: false);
            }
            frame.Poses.CaptureCharacterVisuals();
            frame.Poses.CaptureDeformations();
            frame.Poses.CaptureLights(GameMain.LightManager.Lights);
            frame.Poses.CaptureLos(view);
            frame.Poses.CaptureBackgroundCreatures(Level.Loaded?.BackgroundCreatureManager);
            frame.Poses.CaptureScenery(Level.Loaded, view, cam.Zoom);
            GameMain.ParticleManager.CaptureRenderFrame(frame.Poses.Particles);
            Hull.CaptureWaterFrame(frame.Water, WaterRenderer.Instance.WavePos, frame.Camera.InterpolationBounds());
            Publish(full: true);

            void Publish(bool full)
            {
                bool replaced = frames.Publish();
                long elapsed = Stopwatch.GetTimestamp() - start;
                if (StepTrace.Current is { } trace)
                {
                    trace.Pending.FullPresentation = full;
                    trace.Pending.PresentationTicks = elapsed;
                    trace.Pending.ReplacedUnread = replaced;
                }
                GameMain.PerformanceCounter?.AddElapsedTicks(
                    full ? "Simulation:CapturePresentation" : "Simulation:CaptureLightPresentation", elapsed);
            }
        }

        internal void RefreshGameplayProjection()
        {
            bool simulationThread = ThreadManager.IsClientSimulationThread;
            cam.UpdateTransform(interpolate: true, updateListener: !simulationThread);
            foreach (Submarine submarine in Submarine.Loaded)
            {
                submarine.UpdateTransform();
            }
            foreach (PhysicsBody body in PhysicsBody.ActiveBodyList)
            {
                body.UpdateDrawPosition();
            }
            foreach (Character character in Character.CharacterList)
            {
                foreach (Limb limb in character.AnimController.Limbs)
                {
                    if (!limb.body.Enabled || !limb.body.PhysEnabled)
                    {
                        limb.body.UpdateDrawPosition();
                    }
                }
            }
        }

        internal void UpdateWorldAudio(float deltaTime)
        {
            var presentation = ReadPresentation(requireDrawData: false);
            if (presentation == null && GameMain.HasGameplaySimulation) { return; }
            float alpha = presentationAlpha;
            Camera camera = PrepareRenderCamera(presentation, alpha);
            using var poses = new WorldRenderPoses.DrawScope(presentation is { HasDrawData: true } ? presentation.Poses : null, alpha, camera);
            Vector2 position = presentation?.ListenerTarget ?? camera.WorldViewCenter;
            GameMain.SoundManager.ListenerPosition = new Vector3(position, -100.0f / camera.Zoom);
            SoundPlayer.Update(deltaTime);
        }

        internal void UpdateWorldInterface(float deltaTime)
        {
            var presentation = ReadPresentation(requireDrawData: false);
            if (presentation == null && GameMain.HasGameplaySimulation) { return; }
            float alpha = presentationAlpha;
            Camera camera = PrepareRenderCamera(presentation, alpha);
            using var poses = new WorldRenderPoses.DrawScope(presentation is { HasDrawData: true } ? presentation.Poses : null, alpha, camera);
            Character controlled = WorldRenderPoses.RenderControlledCharacter;
            if (controlled != null && WorldRenderPoses.TryGetItemHud(controlled, out Item selected, out _, out var equipped))
            {
                selected?.UpdateHUD(camera, controlled, deltaTime);
                foreach (Item item in equipped) { item.UpdateHUD(camera, controlled, deltaTime); }
            }
            else if (controlled != null && !GameMain.HasGameplaySimulation)
            {
                if (controlled.SelectedItem is { } item && controlled.CanInteractWith(item)) { item.UpdateHUD(camera, controlled, deltaTime); }
                if (controlled.Inventory != null)
                {
                    foreach (Item held in controlled.Inventory.AllItems)
                    {
                        if (controlled.HasEquippedItem(held)) { held.UpdateHUD(camera, controlled, deltaTime); }
                    }
                }
            }
            if (presentation != null)
            {
                CharacterHealth.ApplyWindowIntent(presentation.HealthWindows, controlled, presentation.HealthWindowIntent);
                controlled?.CharacterHealth.UpdateHUD(deltaTime);
                if (!CharacterHUD.IsCampaignInterfaceOpen)
                {
                    presentation.SelectedHealthTarget?.CharacterHealth.UpdateHUD(deltaTime);
                }
            }
            else if (Character.Controlled is { } character)
            {
                // The health HUD cannot run on the simulation thread.
                character.CharacterHealth.UpdateHUD(deltaTime);
                if (character.SelectedCharacter is { Inventory: not null } selectedCharacter && character.Params.CanInteract &&
                    !character.IsIncapacitated && character.Stun <= 0.0f && !CharacterHUD.IsCampaignInterfaceOpen)
                {
                    selectedCharacter.CharacterHealth.UpdateHUD(deltaTime);
                }
            }
            if (GameMain.GameSession is not { } session) { return; }
            session.CrewManager?.UpdateInterface(deltaTime);
            session.UpdateInterface(deltaTime);
        }

        private WorldEffects CaptureWorldEffects()
        {
            Character controlled = Character.Controlled;
            float obstructVision = controlled != null && (controlled.ViewTarget == controlled || controlled.ViewTarget == null)
                ? controlled.ObstructVisionAmount
                : 0.0f;
            LightManager lights = GameMain.LightManager;
            LosMode losMode = lights.LosEnabled && LightManager.ViewTarget != null ? lights.LosMode : LosMode.None;
            var graphics = GameSettings.CurrentConfig.Graphics;
            return new WorldEffects(controlled != null, losMode, lights.LosAlpha, obstructVision,
                controlled?.CursorWorldPosition ?? Vector2.Zero,
                controlled?.CharacterHealth?.DamageOverlayTimer ?? 0.0f,
                controlled?.BlurStrength ?? 0.0f, controlled?.DistortStrength ?? 0.0f,
                controlled?.RadialDistortStrength ?? 0.0f,
                controlled?.ChromaticAberrationStrength ?? 0.0f,
                Level.Loaded?.Renderer?.ChromaticAberrationStrength ?? 0.0f,
                controlled?.GrainStrength ?? 0.0f, controlled?.GrainColor ?? Color.Transparent, fadeToBlackState,
                graphics.ChromaticAberration, graphics.RadialDistortion);
        }

        private Camera PrepareRenderCamera(PresentationFrame presentation, float alpha)
        {
            if (presentation == null) { return cam; }
            renderCamera.ApplyRenderState(presentation.Camera, alpha);
            return renderCamera;
        }

        public Effect PostProcessEffect { get; private set; }
        public Effect GradientEffect { get; private set; }
        public Effect GrainEffect { get; private set; }
        public Effect ThresholdTintEffect { get; private set; }
        public Effect BlueprintEffect { get; set; }
        public Effect MonochromeEffect { get; private set; }

        public bool ForceFadeToBlack { get; set; }
        public float FadeToBlackSpeed { get; set; }

        /// <param name="Origin">Vector in the range of 0-1 (0,0 being the top-left corner of the screen)</param>
        /// <param name="Strength">Strength of the distortion effect. Positive values distort inwards, negative outwards.</param>
        /// <param name="Radius">Radius of the distortion effect. Roughly corresponds to pixels (although not precisely, because the bounds of the distortion aren't well-defined).</param>
        public record struct PositionalDistortion(Vector2 Origin, float Strength, float Radius);

        private readonly List<PositionalDistortion> positionalDistortions = new();

        const int MaxPositionalDistortions = 10;

        public GameScreen(GraphicsDevice graphics)
        {
            cam = new Camera();
            cam.Translate(new Vector2(-10.0f, 50.0f));

            CreateRenderTargets(graphics);
            GameMain.Instance.ResolutionChanged += () =>
            {
                GameMain.StopGameplaySimulation();
                CreateRenderTargets(graphics);
                ResetPresentation();
            };

            //var blurEffect = LoadEffect("Effects/blurshader");
            DamageEffect = EffectLoader.Load("Effects/damageshader");
            PostProcessEffect = EffectLoader.Load("Effects/postprocess");
            GradientEffect = EffectLoader.Load("Effects/gradientshader");
            GrainEffect = EffectLoader.Load("Effects/grainshader");
            ThresholdTintEffect = EffectLoader.Load("Effects/thresholdtint");
            BlueprintEffect = EffectLoader.Load("Effects/blueprintshader");

            damageStencil = TextureLoader.FromFile("Content/Map/walldamage.png");
            DamageEffect.Parameters["xStencil"].SetValue(damageStencil);
            DamageEffect.Parameters["aMultiplier"].SetValue(50.0f);
            DamageEffect.Parameters["cMultiplier"].SetValue(200.0f);

            distortTexture = TextureLoader.FromFile("Content/Effects/distortnormals.png");
            PostProcessEffect.Parameters["xDistortTexture"].SetValue(distortTexture);

            MonochromeEffect = EffectLoader.Load("Effects/monochromeshader");
        }

        /// <summary>
        /// Creates a "positional distortion effect" (like a black hole sucking things in). Note that this must be called each frame for the effect to persist.
        /// </summary>
        public void AddPositionalDistortion(Vector2 origin, float strength, float radius)
        {
            float margin = radius / GameMain.GraphicsWidth * 10; //magic number found by experimentation
            if (origin.X + margin < 0 || origin.X - margin > 1) { return; }
            if (origin.Y + margin < 0 || origin.Y - margin > 1) { return; }

            //if we've reached the maximum number of positional distortions,
            //make this distortion replace the least noticeable (smallest/least strong) distortion
            //or if the new one is the least noticeable, don't add it
            if (positionalDistortions.Count >= MaxPositionalDistortions)
            {
                var smallestExistingDistortion = positionalDistortions.MinBy(p => GetDistortionPriority(p.Strength, p.Radius));
                if (GetDistortionPriority(strength, radius) > GetDistortionPriority(smallestExistingDistortion.Strength, smallestExistingDistortion.Radius))
                {
                    positionalDistortions.Remove(smallestExistingDistortion);
                }
                else
                {
                    return;
                }
            }

            positionalDistortions.Add(new PositionalDistortion(origin, strength, radius));

            static float GetDistortionPriority(float strength, float radius)
            {
                return Math.Abs(strength) * radius;
            }
        }

        private void CreateRenderTargets(GraphicsDevice graphics)
        {
            RetireResource(completedImage);
            completedImage = null;
            completedImageStamp = null;
            RetireResource(renderTarget);
            RetireResource(renderTargetBackground);
            RetireResource(renderTargetWater);
            RetireResource(renderTargetFinal);
            RetireResource(renderTargetDamageable);
            renderTarget = new RenderTarget2D(graphics, GameMain.GraphicsWidth, GameMain.GraphicsHeight, false, SurfaceFormat.Color, DepthFormat.None, 0, RenderTargetUsage.PreserveContents);
            renderTargetBackground = new RenderTarget2D(graphics, GameMain.GraphicsWidth, GameMain.GraphicsHeight);
            renderTargetWater = new RenderTarget2D(graphics, GameMain.GraphicsWidth, GameMain.GraphicsHeight);
            renderTargetFinal = new RenderTarget2D(graphics, GameMain.GraphicsWidth, GameMain.GraphicsHeight, false, SurfaceFormat.Color, DepthFormat.None);
            renderTargetDamageable = new RenderTarget2D(graphics, GameMain.GraphicsWidth, GameMain.GraphicsHeight, false, SurfaceFormat.Color, DepthFormat.None);
        }

        public override void AddToGUIUpdateList()
        {
            if (GameMain.HasGameplaySimulation && !WorldRenderPoses.HasFrame)
            {
                var frame = ReadPresentation();
                if (frame == null) { return; }
                using var poses = new WorldRenderPoses.DrawScope(frame.Poses, presentationAlpha);
                AddGameplayToGUIUpdateList();
                return;
            }
            AddGameplayToGUIUpdateList();
        }

        private static void AddGameplayToGUIUpdateList()
        {
            Character controlled = WorldRenderPoses.RenderControlledCharacter;
            if (WorldRenderPoses.TryGetItemHud(controlled, out Item selected, out Item secondary, out var equipped))
            {
                selected?.AddToGUIUpdateList();
                secondary?.AddToGUIUpdateList();
                foreach (Item item in equipped) { item.AddToGUIUpdateList(); }
            }
            else if (controlled != null)
            {
                if (controlled.SelectedItem is { } selectedItem && controlled.CanInteractWith(selectedItem))
                {
                    selectedItem.AddToGUIUpdateList();
                }
                if (controlled.SelectedSecondaryItem is { } selectedSecondaryItem && controlled.CanInteractWith(selectedSecondaryItem))
                {
                    selectedSecondaryItem.AddToGUIUpdateList();
                }
                if (controlled.Inventory != null)
                {
                    foreach (Item item in controlled.Inventory.AllItems)
                    {
                        if (controlled.HasEquippedItem(item))
                        {
                            item.AddToGUIUpdateList();
                        }
                    }
                }
            }
            GameMain.GameSession?.AddToGUIUpdateList();
            if (WorldRenderPoses.HasFrame)
            {
                foreach (Character character in WorldRenderPoses.RenderCharacters) { character.AddToGUIUpdateList(); }
            }
            else
            {
                Character.AddAllToGUIUpdateList();
            }
        }
        
        private sealed record PendingWorldImage(GraphicsCommandFrame Commands, PresentationStamp Stamp,
            PresentationFrameBuffer<PresentationFrame> Generation, long CapturedAt, long? StepDeadline, long? Step);

        private PendingWorldImage pendingWorldImage;
        private long lastIdleSubmissionStep = -1;
        private long worldCommandCaptureTicks;
        private long worldCommandSubmissionTicks;

        private static readonly long simulationStepTicks = Stopwatch.Frequency / ClientSimulationTick.Rate;
        private static readonly long submissionGuardTicks = Stopwatch.Frequency / 1000;

        internal bool HasPendingWorldImage => pendingWorldImage != null;
        internal bool CanWaitForWorldImage => pendingWorldImage == null &&
            lastDrawnWorldImage == CompletedWorldImages && completedImageStamp is { } stamp && stamp.IsCurrent(resources);

        internal void SubmitReadyWorldImage()
        {
            if (pendingWorldImage is not { } frame) { return; }
            using var drawScope = resources.BeginDraw();
            TrySubmitWorldImage(frame);
        }

        private void DiscardPendingWorldImage()
        {
            var pending = pendingWorldImage;
            pendingWorldImage = null;
            pending?.Commands.Dispose();
        }

        // The world owner builds the command snapshot at a safe point. If the
        // producer has not started its next step, keep displaying the prior image.
        // The graphics thread can submit the whole new image during that step.
        private void PresentWorld(double deltaTime, GraphicsDevice graphics, SpriteBatch spriteBatch)
        {
            if (pendingWorldImage is { } previous)
            {
                if (previous.Generation != presentationFrames || !previous.Stamp.IsCurrent(resources))
                {
                    DiscardPendingWorldImage();
                }
                else
                {
                    TrySubmitWorldImage(previous);
                    DrawCompletedImage(graphics, spriteBatch);
                    return;
                }
            }

            var generation = presentationFrames;
            var frame = GameMain.CanPrepareWorldImage ? ReadPresentation() : null;
            if (frame != null)
            {
                long start = Stopwatch.GetTimestamp();
                Camera camera = PrepareRenderCamera(frame, presentationAlpha);
                GameMain.LightManager.DrawCapturedObstruction(graphics, spriteBatch, camera, frame.Effects.Cursor,
                    frame.Poses.CapturedLos, frame.Effects.ObstructVision);
                GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:LOS", Stopwatch.GetTimestamp() - start);
                WaterRenderer.Instance.PrepareGeometry(frame.Water, camera, presentationAlpha);

                string skipped = "HandoffBusy";
                GameMain.TryCaptureWorldImage(() =>
                {
                    if (generation != presentationFrames) { skipped = "GenerationChanged"; return; }
                    if (generation.HasUnreadPublication) { skipped = "NewPublication"; return; }
                    if (!frame.Stamp.IsCurrent(resources)) { skipped = "StampExpired"; return; }
                    long captureStart = Stopwatch.GetTimestamp();
                    completedImage ??= new RenderTarget2D(graphics, GameMain.GraphicsWidth, GameMain.GraphicsHeight,
                        false, graphics.PresentationParameters.BackBufferFormat, graphics.PresentationParameters.DepthStencilFormat,
                        graphics.PresentationParameters.MultiSampleCount, RenderTargetUsage.PreserveContents);
                    var commands = graphics.CaptureDrawCommands(() =>
                    {
                        using var target = graphics.CapturePresentationTarget(completedImage);
                        long hudStart = QueueWorldDraw(deltaTime, graphics, spriteBatch, frame, losPrepared: true);
                        SubmitWorldHud(spriteBatch, hudStart);
                    });
                    long now = Stopwatch.GetTimestamp();
                    worldCommandCaptureTicks = now - start;
                    pendingWorldImage = new PendingWorldImage(commands, frame.Stamp, generation, now, frame.Tick?.Deadline, frame.Tick?.Number);
                    GameMain.DrawTrace?.RecordDraw("WorldImageExclusive", frame.Tick?.Number, now - captureStart);
                    GameMain.PerformanceCounter.AddElapsedTicks("Draw:WorldImageExclusive", now - captureStart);
                });

                if (pendingWorldImage is { } current) { TrySubmitWorldImage(current, allowIdleSubmission: true); }
                else { GameMain.DrawTrace?.RecordDraw(skipped, frame.Tick?.Number, Stopwatch.GetTimestamp() - start); }
            }

            DrawCompletedImage(graphics, spriteBatch);
        }

        [SnapshotDraw]
        private void TrySubmitWorldImage(PendingWorldImage frame, bool allowIdleSubmission = false)
        {
            if (frame.Generation != presentationFrames || !frame.Stamp.IsCurrent(resources))
            {
                DiscardPendingWorldImage();
                return;
            }

            bool simulationWasRunning = GameMain.IsGameplayStepRunning;
            long start = Stopwatch.GetTimestamp();
            bool submitInIdleWindow = !simulationWasRunning && allowIdleSubmission && worldCommandSubmissionTicks > 0 &&
                frame.StepDeadline is { } deadline && deadline != lastIdleSubmissionStep &&
                deadline + simulationStepTicks - start >=
                    worldCommandCaptureTicks + worldCommandSubmissionTicks + submissionGuardTicks;
            if (!simulationWasRunning && !submitInIdleWindow && start - frame.CapturedAt < simulationStepTicks)
            {
                return;
            }

            if (submitInIdleWindow)
            {
                // Keep one capture's worth of time for the frame that will
                // be submitted alongside the next simulation step.
                lastIdleSubmissionStep = frame.StepDeadline.Value;
            }

            pendingWorldImage = null;
            var previousImage = completedImageStamp;
            completedImageStamp = null;
            frame.Commands.Submit();
            long now = Stopwatch.GetTimestamp();
            worldCommandSubmissionTicks = now - start;
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:WorldCommandSubmission", worldCommandSubmissionTicks);
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:WorldCommandWait", start - frame.CapturedAt);
            GameMain.DrawTrace?.RecordDraw("WorldCommandWait", frame.Step, start - frame.CapturedAt);
            GameMain.DrawTrace?.RecordDraw("WorldCommandSubmission", frame.Step, worldCommandSubmissionTicks);
            if (!frame.Stamp.IsCurrent(resources) || frame.Generation != presentationFrames) { return; }

            if (simulationWasRunning && GameMain.IsGameplayStepRunning)
            {
                CompletedWorldImagesDuringSimulation++;
            }
            if (submitInIdleWindow) { CompletedWorldImagesInIdleWindow++; }

            completedImageStamp = frame.Stamp;
            if (previousImage != completedImageStamp) { lastImageTime = 0; }
            if (lastImageTime != 0)
            {
                GameMain.PerformanceCounter.AddElapsedTicks("Draw:WorldImageInterval", now - lastImageTime);
                GameMain.DrawTrace?.RecordDraw("WorldImageInterval", frame.Step, now - lastImageTime);
            }
            lastImageTime = now;
            CompletedWorldImages++;
        }

        [SnapshotDraw]
        private void DrawCompletedImage(GraphicsDevice graphics, SpriteBatch spriteBatch)
        {
            if (completedImageStamp is { } stamp && stamp.IsCurrent(resources) && Screen.Selected == this)
            {
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
                spriteBatch.Draw(completedImage, graphics.Viewport.Bounds, Color.White);
                spriteBatch.End();
                lastDrawnWorldImage = CompletedWorldImages;
            }
            else
            {
                graphics.Clear(Color.Black);
                if (GUIMessageBox.MessageBoxes.Count > 0)
                {
                    GameMain.TryCaptureWorldImage(() =>
                    {
                        spriteBatch.Begin(SpriteSortMode.Deferred, null, GUI.SamplerState, null, GameMain.ScissorTestEnable);
                        GUI.DrawWithoutWorld(spriteBatch);
                        spriteBatch.End();
                    });
                }
            }
        }

        private long lastImageTime;
        private long lastDrawnWorldImage;
        internal long CompletedWorldImages { get; private set; }
        internal long CompletedWorldImagesDuringSimulation { get; private set; }
        internal long CompletedWorldImagesInIdleWindow { get; private set; }

        public override void Draw(double deltaTime, GraphicsDevice graphics, SpriteBatch spriteBatch)
        {
            using var resourceScope = resources.BeginDraw();
            if (GameMain.HasGameplaySimulation)
            {
                PresentWorld(deltaTime, graphics, spriteBatch);
                return;
            }
            DiscardPendingWorldImage();
            long hudStart = QueueWorldDraw(deltaTime, graphics, spriteBatch, ReadPresentation());
            SubmitWorldHud(spriteBatch, hudStart);
        }

        private long QueueWorldDraw(double deltaTime, GraphicsDevice graphics, SpriteBatch spriteBatch,
            PresentationFrame presentation, bool losPrepared = false)
        {
            float alpha = presentationAlpha;
            Camera cam = PrepareRenderCamera(presentation, alpha);
            using var drawPoses = new WorldRenderPoses.DrawScope(presentation?.Poses, alpha, cam);
            if (presentation == null)
            {
                cam.UpdateTransform(true);
                Submarine.CullEntities(cam);
                UpdateCharacterVisibility(Character.CharacterList, cam.WorldView, updateDrawPositions: true);
            }
            var characters = presentation?.Poses.Characters ?? Character.CharacterList;

            Stopwatch sw = new Stopwatch();
            sw.Start();

            var previousMapState = mapDrawState;
            mapDrawState = (presentation, alpha, losPrepared);
            try
            {
                DrawMap(graphics, spriteBatch, deltaTime);
            }
            finally
            {
                mapDrawState = previousMapState;
            }

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map", sw.ElapsedTicks);
            long hudStart = Stopwatch.GetTimestamp();

            spriteBatch.Begin(SpriteSortMode.Deferred, null, GUI.SamplerState, null, GameMain.ScissorTestEnable);
            Character controlled = WorldRenderPoses.RenderControlledCharacter;
            if (controlled != null && cam != null) { controlled.DrawHUD(spriteBatch, cam); }

            if (GameMain.GameSession != null) { GameMain.GameSession.Draw(spriteBatch); }

            if (controlled == null && !GUI.DisableHUD)
            {
                DrawPositionIndicators(spriteBatch, characters, cam);
            }

            if (!GUI.DisableHUD)
            {
                foreach (Character c in characters)
                {
                    c.DrawGUIMessages(spriteBatch, cam);
                }
            }

            GUI.Draw(cam, spriteBatch);
            return hudStart;
        }

        private static void SubmitWorldHud(SpriteBatch spriteBatch, long hudStart)
        {
            spriteBatch.End();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:HUD", Stopwatch.GetTimestamp() - hudStart);
        }

        // Retained for diagnostics clients compiled against the previous renderer.
        public static int SkippedDrawPasses { get; private set; }

        private static void UpdateCharacterVisibility(IReadOnlyList<Character> characters, Rectangle view, bool updateDrawPositions)
        {
            foreach (Character character in characters)
            {
                if (updateDrawPositions)
                {
                    character.AnimController.Limbs.ForEach(limb => limb.body.UpdateDrawPosition());
                }
                bool wasVisible = character.IsVisible;
                character.DoVisibilityCheckInView(view);
                if (wasVisible == character.IsVisible) { continue; }
                foreach (Limb limb in character.AnimController.Limbs)
                {
                    if (character.IsVisible) { limb.EnableLights(); }
                    else { limb.DisableLights(); }
                }
            }
        }
        
        private readonly PositionIndicatorFrame liveIndicators = new();

        private void DrawPositionIndicators(SpriteBatch spriteBatch, IReadOnlyList<Character> characters, Camera cam)
        {
            var indicators = ReadPresentation()?.Indicators;
            if (indicators == null)
            {
                liveIndicators.Capture(characters);
                indicators = liveIndicators;
            }
            indicators.Draw(spriteBatch, cam);
        }
        
        // Keep the render passes in DrawMap so existing Harmony transpilers can match their IL.
        public void DrawMap(GraphicsDevice graphics, SpriteBatch spriteBatch, double deltaTime)
        {
            using var resourceScope = resources.BeginDraw();
            if (GameMain.HasGameplaySimulation && !mapDrawState.HasValue)
            {
                GameMain.TryCaptureWorldImage(() =>
                {
                    if (ReadPresentation() != null && !presentationFrames.HasUnreadPublication)
                    {
                        DrawMap(graphics, spriteBatch, deltaTime);
                    }
                });
                return;
            }
            var state = mapDrawState;
            var presentation = state.HasValue
                ? state.Value.Frame
                : ReadPresentation();
            if (presentation == null && GameMain.HasGameplaySimulation) { return; }
            float alpha = state?.Alpha ?? presentationAlpha;
            Camera cam = state.HasValue ? Cam : PrepareRenderCamera(presentation, alpha);
            using var drawPoses = new WorldRenderPoses.DrawScope(presentation?.Poses, alpha, cam);

            if (presentation == null)
            {
                foreach (Submarine sub in Submarine.Loaded)
                {
                    sub.UpdateTransform();
                }
            }

            var water = presentation?.Water;
            var characters = presentation?.Poses.Characters ?? Character.CharacterList;
            WorldEffects effects = presentation is { } captured
                ? captured.Effects
                : GameMain.HasGameplaySimulation ? default : CaptureWorldEffects();
            if (presentation == null) { GameMain.ParticleManager.UpdateTransforms(); }

            void DrawParticles(bool inWater, bool? inSub, ParticleBlendState blend)
            {
                GameMain.ParticleManager.Draw(spriteBatch, inWater, inSub, blend);
            }

            Stopwatch sw = new Stopwatch();
            sw.Start();

            GameMain.LightManager.ObstructVisionAmount = effects.ObstructVision;
            if (state?.LosPrepared != true)
            {
                GameMain.LightManager.UpdateObstructVision(graphics, spriteBatch, cam, effects.Cursor);
                GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:LOS", sw.ElapsedTicks);
            }
            sw.Restart();


            static bool IsBackground(MapEntity e, bool outpost) =>
                e is Structure s && (e.SpriteDepth >= 0.9f || s.Prefab.BackgroundSprite != null) &&
                (e.Submarine is { Info.OutpostGenerationParams.DrawBehindSubs: true }) == outpost;

            void DrawBackLayer(IReadOnlyList<MapEntity> layer, Predicate<MapEntity> filter)
            {
                if (layer == null) { Submarine.DrawBack(spriteBatch, false, filter); return; }
                for (int i = 0; i < layer.Count; i++) { layer[i].Draw(spriteBatch, false, true); }
            }
            var map = presentation?.Poses.Map;
            //------------------------------------------------------------------------
            graphics.SetRenderTarget(renderTarget);
            graphics.Clear(Color.Transparent);
            //Draw background structures and wall background sprites 
            //(= the background texture that's revealed when a wall is destroyed) into the background render target
            //These will be visible through the LOS effect.
            spriteBatch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            DrawBackLayer(map?.Backgrounds, static e => IsBackground(e, false));
            spriteBatch.End();

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:BackStructures", sw.ElapsedTicks);
            sw.Restart();

            graphics.SetRenderTarget(renderTargetDamageable);
            graphics.Clear(Color.Transparent);

            DamageEffect.CurrentTechnique = DamageEffect.Techniques["StencilShader"];
            //reset so any parameters left over from previous usages of the shader don't persist
            ResetDamageEffect();
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearWrap, effect: DamageEffect, transformMatrix: cam.Transform);
            Submarine.DrawDamageable(spriteBatch, DamageEffect, false);
            spriteBatch.End();
            //reset so parameters set in DrawDamageable don't persist
            ResetDamageEffect();

            void ResetDamageEffect()
            {
                DamageEffect.Parameters["aCutoff"].SetValue(0.0f);
                DamageEffect.Parameters["cCutoff"].SetValue(0.0f);
                Submarine.DamageEffectCutoff = 0.0f;
                DamageEffect.CurrentTechnique.Passes[0].Apply();
            }

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:FrontDamageable", sw.ElapsedTicks);
            sw.Restart();

            graphics.SetRenderTarget(null);
            GameMain.LightManager.RenderLightMap(graphics, spriteBatch, cam, renderTargetDamageable);

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:Lighting", sw.ElapsedTicks);
            sw.Restart();

            //------------------------------------------------------------------------
            graphics.SetRenderTarget(renderTargetBackground);
            if (Level.Loaded != null)
            {
                Level.Loaded.DrawBack(graphics, spriteBatch, cam);
            }
            else if (GameMain.GameSession?.GameMode is TestGameMode testMode)
            {
                graphics.Clear(testMode.BackgroundParams.BackgroundColor);

                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearWrap);
                testMode.BackgroundParams.DrawBackgrounds(spriteBatch, cam);
                spriteBatch.End();

                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearWrap, DepthStencilState.DepthRead, null, null, cam.Transform);
                testMode.BackgroundParams.DrawWaterParticles(spriteBatch, cam, testMode.WaterParticleOffset);
                spriteBatch.End();
            }
            else
            {
                graphics.Clear(new Color(11, 18, 26, 255));
            }

            spriteBatch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            DrawBackLayer(map?.OutpostBackgrounds, static e => IsBackground(e, true));
            spriteBatch.End();

            //draw alpha blended particles that are in water and behind subs
#if LINUX || OSX
			spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
#else
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
#endif
            DrawParticles(true, false, ParticleBlendState.AlphaBlend);
			spriteBatch.End();
            
            //draw additive particles that are in water and behind subs
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            DrawParticles(true, false, ParticleBlendState.Additive);
            spriteBatch.End();
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None);
            spriteBatch.Draw(renderTarget, new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight), Color.White);
            spriteBatch.End();

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:BackLevel", sw.ElapsedTicks);
            sw.Restart();

            //----------------------------------------------------------------------------

            //Start drawing to the normal render target (stuff that can't be seen through the LOS effect)
            graphics.SetRenderTarget(renderTarget);

            graphics.BlendState = BlendState.NonPremultiplied;
            graphics.SamplerStates[0] = SamplerState.LinearWrap;
            GraphicsQuad.UseBasicEffect(renderTargetBackground);
            GraphicsQuad.Render();

            //Draw the rest of the structures, characters and front structures
            spriteBatch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            DrawBackLayer(map?.Interior, static e => e is not Structure || e.SpriteDepth < 0.9f);
            Submarine.DrawPaintedColors(spriteBatch, false, depth: 0.8f);
            DrawCharacters(deformed: false, firstPass: true);
            spriteBatch.End();

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:BackCharactersItems", sw.ElapsedTicks);
            sw.Restart();

            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            DrawCharacters(deformed: true, firstPass: true);
            DrawCharacters(deformed: true, firstPass: false);
            DrawCharacters(deformed: false, firstPass: false);
            spriteBatch.End();

            void DrawCharacters(bool deformed, bool firstPass)
            {
                //backwards order to render the most recently spawned characters in front (characters spawned later have a larger sprite depth)
                for (int i = characters.Count - 1; i >= 0; i--)
                {
                    Character c = characters[i];
                    if (presentation != null)
                    {
                        if (!presentation.Poses.DrawCharacterInPass(c, deformed, firstPass)) { continue; }
                    }
                    else if (!c.IsVisible || c.Params.DrawLast == firstPass ||
                        deformed != c.AnimController.Limbs.Any(l => l.DeformSprite != null))
                    {
                        continue;
                    }
                    c.Draw(spriteBatch, Cam);
                }
            }

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:DeformableCharacters", sw.ElapsedTicks);
            sw.Restart();

            Level.Loaded?.DrawFront(spriteBatch, cam);

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:FrontLevel", sw.ElapsedTicks);
            sw.Restart();

            //draw the rendertarget and particles that are only supposed to be drawn in water into renderTargetWater
            graphics.SetRenderTarget(renderTargetWater);

            graphics.BlendState = BlendState.Opaque;
            graphics.SamplerStates[0] = SamplerState.LinearWrap;
            GraphicsQuad.UseBasicEffect(renderTarget);
            GraphicsQuad.Render();

            //draw alpha blended particles that are inside a sub
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.DepthRead, transformMatrix: cam.Transform);
            DrawParticles(true, true, ParticleBlendState.AlphaBlend);
			spriteBatch.End();

			graphics.SetRenderTarget(renderTarget);

			//draw alpha blended particles that are not in water
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.DepthRead, transformMatrix: cam.Transform);
            DrawParticles(false, null, ParticleBlendState.AlphaBlend);
			spriteBatch.End();

			//draw additive particles that are not in water
			spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            DrawParticles(false, null, ParticleBlendState.Additive);
			spriteBatch.End();
            
            graphics.DepthStencilState = DepthStencilState.DepthRead;
            graphics.SetRenderTarget(renderTargetFinal);
                        
            WaterRenderer.Instance.DrawWaterFrame(spriteBatch, renderTargetWater, cam, water, alpha);
            WaterRenderer.Instance.RenderAir(graphics, cam, renderTarget, Cam.ShaderTransform);
            graphics.DepthStencilState = DepthStencilState.None;

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:FrontParticles", sw.ElapsedTicks);
            sw.Restart();

            GraphicsQuad.UseBasicEffect(renderTargetDamageable);
            GraphicsQuad.Render();

            spriteBatch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            Submarine.DrawFront(spriteBatch, false, null);
            spriteBatch.End();

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:FrontStructuresItems", sw.ElapsedTicks);
            sw.Restart();

            //draw additive particles that are inside a sub
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, depthStencilState: DepthStencilState.Default, transformMatrix: cam.Transform);
            DrawParticles(true, true, ParticleBlendState.Additive);
            foreach (var discharger in WorldRenderPoses.ElectricalDischargers)
            {
                discharger.DrawElectricity(spriteBatch);
            }
            spriteBatch.End();
			if (GameMain.LightManager.LightingEnabled)
			{
                graphics.DepthStencilState = DepthStencilState.None;
                graphics.SamplerStates[0] = SamplerState.LinearWrap;
                graphics.BlendState = CustomBlendStates.Multiplicative;
                GraphicsQuad.UseBasicEffect(GameMain.LightManager.LightMap);
                GraphicsQuad.Render();
            }

			spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearWrap, depthStencilState: DepthStencilState.None, transformMatrix: cam.Transform);
            foreach (Character c in characters)
            {
                c.DrawFront(spriteBatch, cam);
            }

            GameMain.LightManager.DebugDrawVertices(spriteBatch);

            Level.Loaded?.DrawDebugOverlay(spriteBatch, cam);            
            if (GameMain.DebugDraw)
            {
                if (presentation != null)
                {
                    foreach (var target in presentation.Poses.DebugTargets) { target.Draw(spriteBatch, cam.Zoom); }
                }
                else
                {
                    MapEntity.MapEntityList.ForEach(me => me.AiTarget?.Draw(spriteBatch));
                    foreach (Character c in characters) { c.AiTarget?.Draw(spriteBatch); }
                }
                if (GameMain.GameSession?.EventManager != null)
                {
                    GameMain.GameSession.EventManager.DebugDraw(spriteBatch);
                }
            }
            spriteBatch.End();

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:FrontMisc", sw.ElapsedTicks);
            sw.Restart();

            DrawMapComposition(graphics, spriteBatch, effects, cam.Zoom, water?.WavePosition ?? WaterRenderer.Instance.WavePos,
                GameMain.LightManager.LosEffect, GameMain.LightManager.LosTexture, GameMain.LightManager.AmbientLight);

            SpeechBubbleManager.DrawSpeechBubbles(spriteBatch, cam);

            if (effects.FadeToBlack > 0.0f)
            {
                spriteBatch.Begin(SpriteSortMode.Deferred);
                GUI.DrawRectangle(spriteBatch, new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight), Color.Lerp(Color.TransparentBlack, Color.Black, effects.FadeToBlack), isFilled: true);
                spriteBatch.End();
            }

            if (GameMain.LightManager.DebugLos)
            {
                GameMain.LightManager.DebugDrawLos(spriteBatch, cam);
            }

            sw.Stop();
            GameMain.PerformanceCounter.AddElapsedTicks("Draw:Map:PostProcess", sw.ElapsedTicks);
            sw.Restart();
        }

        // The render graph owns the textures and the distortions collected by its draw passes.
        // Colors and optical effects come from the same world frame as the geometry.
        [SnapshotDraw]
        private void DrawMapComposition(GraphicsDevice graphics, SpriteBatch spriteBatch,
            WorldEffects effects, float cameraZoom, Vector2 wavePosition, Effect losEffect, Texture2D losTexture, Color ambientLight)
        {
            if (effects.LosMode != LosMode.None)
            {
                losEffect.CurrentTechnique = losEffect.Techniques["LosShader"];

                losEffect.Parameters["blurDistance"].SetValue(0.005f);
                losEffect.Parameters["xTexture"].SetValue(renderTargetBackground);
                losEffect.Parameters["xLosTexture"].SetValue(losTexture);
                losEffect.Parameters["xLosAlpha"].SetValue(effects.LosAlpha);

                Color losColor;
                if (effects.LosMode == LosMode.Transparent)
                {
                    //convert the los color to HLS and make sure the luminance of the color is always the same
                    //as the luminance of the ambient light color
                    float r = Math.Min(effects.DamageOverlay * 0.5f, 0.5f);
                    Vector3 ambientLightHls = ambientLight.RgbToHLS();
                    Vector3 losColorHls = Color.Lerp(ambientLight, Color.Red, r).RgbToHLS();
                    losColorHls.Y = ambientLightHls.Y;
                    losColor = ToolBox.HLSToRGB(losColorHls);
                }
                else
                {
                    losColor = Color.Black;
                }

                losEffect.Parameters["xColor"].SetValue(losColor.ToVector4());

                graphics.BlendState = BlendState.NonPremultiplied;
                graphics.SamplerStates[0] = SamplerState.PointClamp;
                graphics.SamplerStates[1] = SamplerState.PointClamp;
                losEffect.CurrentTechnique.Passes[0].Apply();
                GraphicsQuad.Render();
                graphics.SamplerStates[0] = SamplerState.LinearWrap;
                graphics.SamplerStates[1] = SamplerState.LinearWrap;
            }

            if (effects.ControlledCharacter)
            {
                Rectangle screenRect = new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight);
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, effect: GrainEffect);
                GUI.DrawRectangle(spriteBatch, screenRect, Color.White, isFilled: true);
                GrainEffect.Parameters["seed"].SetValue(Random.Shared.NextSingle());
                GrainEffect.Parameters["intensity"].SetValue(effects.Grain);
                GrainEffect.Parameters["grainColor"].SetValue(effects.GrainColor.ToVector4());
                spriteBatch.End();
            }

            graphics.SetRenderTarget(null);

            float BlurStrength = effects.Blur * 0.005f;
            float DistortStrength = effects.Distortion;
            Vector3 chromaticAberrationStrength = effects.ChromaticAberrationEnabled ?
                new Vector3(-0.02f, -0.01f, 0.0f) : Vector3.Zero;

            Vector3 aberrationScale = new Vector3(-0.03f, -0.015f, 0.0f);
            chromaticAberrationStrength += aberrationScale * effects.LevelChromaticAberration;
            if (effects.ControlledCharacter && effects.RadialDistortionEnabled)
            {
                chromaticAberrationStrength -= Vector3.One * effects.RadialDistortion;
            }
            chromaticAberrationStrength += aberrationScale * effects.CharacterChromaticAberration;

            string postProcessTechnique = "";
            if (BlurStrength > 0.0f)
            {
                postProcessTechnique += "Blur";
                PostProcessEffect.Parameters["blurDistance"].SetValue(BlurStrength);
            }
            if (chromaticAberrationStrength != Vector3.Zero)
            {
                postProcessTechnique += "ChromaticAberration";
                PostProcessEffect.Parameters["chromaticAberrationStrength"].SetValue(chromaticAberrationStrength);
            }
            if (DistortStrength > 0.0f)
            {
                postProcessTechnique += "Distort";
                PostProcessEffect.Parameters["distortScale"].SetValue(Vector2.One * DistortStrength);
                PostProcessEffect.Parameters["distortUvOffset"].SetValue(wavePosition * 0.001f);
            }

            graphics.BlendState = BlendState.Opaque;
            graphics.SamplerStates[0] = SamplerState.LinearClamp;
            graphics.DepthStencilState = DepthStencilState.None;

            if (positionalDistortions.Any())
            {
                foreach ((Vector2 origin, float strength, float radius) in positionalDistortions)
                {
                    graphics.SetRenderTarget(renderTarget);
                    graphics.Clear(Color.Transparent);
                    PostProcessEffect.Parameters["MatrixTransform"].SetValue(Matrix.Identity);
                    PostProcessEffect.Parameters["xTexture"].SetValue(renderTargetFinal);
                    PostProcessEffect.CurrentTechnique = PostProcessEffect.Techniques["PositionalDistortion"];

                    PostProcessEffect.Parameters["positionalDistortionStrength"].SetValue(strength);
                    PostProcessEffect.Parameters["positionalDistortionOrigin"].SetValue(origin);
                    PostProcessEffect.Parameters["positionalDistortionRadius"].SetValue(radius / 1000.0f * cameraZoom);
                    PostProcessEffect.Parameters["positionalDistortionAspectRatio"].SetValue(GameMain.GraphicsWidth / (float)GameMain.GraphicsHeight);
                    PostProcessEffect.CurrentTechnique.Passes[0].Apply();

                    //draw this distortion into renderTarget
                    GraphicsQuad.Render();

                    //draw rendertarget (now with the distortion rendered on it) back in renderTargetFinal
                    graphics.SetRenderTarget(renderTargetFinal);
                    GraphicsQuad.UseBasicEffect(renderTarget);
                    GraphicsQuad.Render();
                }
                graphics.SetRenderTarget(null);
                positionalDistortions.Clear();
            }

            if (string.IsNullOrEmpty(postProcessTechnique))
            {
                GraphicsQuad.UseBasicEffect(renderTargetFinal);
            }
            else
            {
                PostProcessEffect.Parameters["MatrixTransform"].SetValue(Matrix.Identity);
                PostProcessEffect.Parameters["xTexture"].SetValue(renderTargetFinal);
                PostProcessEffect.CurrentTechnique = PostProcessEffect.Techniques[postProcessTechnique];
                PostProcessEffect.CurrentTechnique.Passes[0].Apply();
            }
            GraphicsQuad.Render();
        }

        partial void UpdateProjSpecific(double deltaTime)
        {
            if (ConversationAction.FadeScreenToBlack || ForceFadeToBlack)
            {
                fadeToBlackState = Math.Min(fadeToBlackState + (float)deltaTime * FadeToBlackSpeed, 1.0f);
            }
            else
            {
                fadeToBlackState = Math.Max(fadeToBlackState - (float)deltaTime * FadeToBlackSpeed, 0.0f);
            }

            if (!PlayerInput.PrimaryMouseButtonHeld())
            {
                Inventory.DraggingSlot = null;
                Inventory.DraggingItems.Clear();
            }

            SpeechBubbleManager.UpdateSpeechBubbles((float)deltaTime);
        }
    }
}
