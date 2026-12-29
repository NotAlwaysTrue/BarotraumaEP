using FarseerPhysics;
using FarseerPhysics.Dynamics;

#if CLIENT
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
#if DEBUG
using Microsoft.Xna.Framework.Input;
#endif
#endif

namespace Barotrauma
{
    public partial class GameScreen : Screen
    {
        public double GameTime { get; private set; }

#if CLIENT
        private readonly Camera cam;

        public override Camera Cam => WorldRenderPoses.Camera ?? cam;

        public GameScreen()
        {
            cam = new Camera();
            cam.Translate(new Vector2(-10.0f, 50.0f));
        }
#elif SERVER
        public override Camera Cam => Camera.Instance;
#endif

        public override void Select()
        {
#if CLIENT
            GameMain.StopGameplaySimulation();
#endif
            base.Select();

#if CLIENT
            ResetPresentation();
            ForceFadeToBlack = false;
            FadeToBlackSpeed = 1f;

            if (Character.Controlled != null)
            {
                cam.Position = Character.Controlled.WorldPosition;
                cam.UpdateTransform(true);
            }
            else if (Submarine.MainSub != null)
            {
                cam.Position = Submarine.MainSub.WorldPosition;
                cam.UpdateTransform(true);
            }
            GameMain.GameSession?.CrewManager?.ResetCrewListOpenState();
            ChatBox.ResetChatBoxOpenState();
#endif

            MapEntity.ClearHighlightedEntities();
        }

        public override void Deselect()
        {
#if CLIENT
            GameMain.StopGameplaySimulation();
#endif
            base.Deselect();
#if CLIENT
            ResetPresentation();
            var config = GameSettings.CurrentConfig;
            config.CrewMenuOpen = CrewManager.PreferCrewMenuOpen;
            config.ChatOpen = ChatBox.PreferChatBoxOpen;
            GameSettings.SetCurrentConfig(config);
            GameSettings.SaveCurrentConfig();
            GameMain.SoundManager.SetCategoryMuffle(Sounds.SoundManager.SoundCategoryDefault, false);
            GUI.ClearMessages();
#if !DEBUG
            if (GameMain.GameSession?.GameMode is TestGameMode)
            {
                DebugConsole.DeactivateCheats();
            }
#endif
#endif
        }

        /// <summary>
        /// Allows the game to run logic such as updating the world,
        /// checking for collisions, gathering input, and playing audio.
        /// </summary>
        public override void Update(double deltaTime)
        {
#if CLIENT
#if DEBUG
            if (GameMain.GameSession != null && !DebugConsole.IsOpen && GUI.KeyboardDispatcher.Subscriber == null)
            {
                if (GameMain.GameSession.Level != null && GameMain.GameSession.Submarine != null)
                {
                    Submarine closestSub = Submarine.FindClosest(cam.WorldViewCenter) ?? GameMain.GameSession.Submarine;

                    Vector2 targetMovement = Vector2.Zero;
                    if (PlayerInput.KeyDown(Keys.I)) { targetMovement.Y += 1.0f; }
                    if (PlayerInput.KeyDown(Keys.K)) { targetMovement.Y -= 1.0f; }
                    if (PlayerInput.KeyDown(Keys.J)) { targetMovement.X -= 1.0f; }
                    if (PlayerInput.KeyDown(Keys.L)) { targetMovement.X += 1.0f; }

                    if (targetMovement != Vector2.Zero)
                    {
                        closestSub.ApplyForce(targetMovement * closestSub.SubBody.Body.Mass * 100.0f);
                    }
                }
            }
#endif

            GameMain.LightManager?.Update((float)deltaTime);
#endif

            GameTime += deltaTime;

            foreach (PhysicsBody body in PhysicsBody.ActiveBodyList)
            {
                body.Update();
            }
            //update character (colliders) regardless if they're enabled or not, so that the draw position is updated
            //necessary to sync the character's position even if the character is ragdolled and the collider is disabled
            foreach (var character in Character.CharacterList)
            {
                if (character.AnimController.Collider is { Enabled: false } or { BodyType: not BodyType.Static })
                {
                    character.AnimController.Collider.Update();
                }
            }
            MapEntity.ClearHighlightedEntities();

            var trace = StepTrace.Current;
            long stageStart = 0, bytesAtStart = 0;

            void StartStage()
            {
                if (trace != null) { bytesAtStart = System.GC.GetAllocatedBytesForCurrentThread(); }
                stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
            }

            StepTrace.Phase EndStage(string name)
            {
                long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - stageStart;
                long bytes = trace == null ? 0 : System.GC.GetAllocatedBytesForCurrentThread() - bytesAtStart;
                GameMain.PerformanceCounter.AddElapsedTicks(name, ticks);
                return new StepTrace.Phase(ticks, bytes);
            }

            StartStage();

            GameMain.GameSession?.Update((float)deltaTime);

            var phase = EndStage("Update:GameSession");
            if (trace != null) { trace.Pending.Stages.GameSession = phase; }
            StartStage();

#if CLIENT
            GameMain.ParticleManager.Update((float)deltaTime); 
            
            phase = EndStage("Update:Particles");
            if (trace != null) { trace.Pending.Stages.Particles = phase; }
            StartStage();
#endif

            Level.Loaded?.Update((float)deltaTime, Cam);

            phase = EndStage("Update:Level");
            if (trace != null) { trace.Pending.Stages.Level = phase; }

#if CLIENT
            if (Character.Controlled is { } controlled)
            {
                if (controlled.SelectedItem is { } selected && controlled.CanInteractWith(selected))
                {
                    UpdateItemHUD(selected, controlled);
                }
                if (controlled.Inventory != null)
                {
                    foreach (Item item in controlled.Inventory.AllItems)
                    {
                        if (controlled.HasEquippedItem(item))
                        {
                            UpdateItemHUD(item, controlled);
                        }
                    }
                }
            }

            void UpdateItemHUD(Item item, Character controlled)
            {
                if (ThreadManager.IsClientSimulationThread)
                {
                    item.UpdateHUDSimulation(cam, controlled, (float)deltaTime);
                }
                else
                {
                    item.UpdateHUD(cam, controlled, (float)deltaTime);
                }
            }
#endif

            StartStage();
            Character.UpdateAll((float)deltaTime, Cam);

            phase = EndStage("Update:Character");
            if (trace != null) { trace.Pending.Stages.Characters = phase; }
            StartStage();

            StatusEffect.UpdateAll((float)deltaTime);

            phase = EndStage("Update:StatusEffects");
            if (trace != null) { trace.Pending.Stages.StatusEffects = phase; }
            StartStage();

#if CLIENT
            if (Character.Controlled != null && 
                Lights.LightManager.ViewTarget != null)
            {
                Vector2 targetPos = Lights.LightManager.ViewTarget.WorldPosition;
                if (Lights.LightManager.ViewTarget == Character.Controlled)
                {
                    //take the NetworkPositionErrorOffset into account, meaning the camera is positioned
                    //where we've smoothed out the draw position of the character after a positional correction,
                    //instead of where the character's collider actually is
                    targetPos += ConvertUnits.ToDisplayUnits(Character.Controlled.AnimController.Collider.NetworkPositionErrorOffset);
                    if (CharacterHealth.OpenHealthWindow != null || CrewManager.IsCommandInterfaceOpen || ConversationAction.IsDialogOpen)
                    {
                        Vector2 screenTargetPos = new Vector2(GameMain.GraphicsWidth, GameMain.GraphicsHeight) * 0.5f;
                        if (CharacterHealth.OpenHealthWindow != null)
                        {
                            screenTargetPos.X = GameMain.GraphicsWidth * (CharacterHealth.OpenHealthWindow.Alignment == Alignment.Left ? 0.6f : 0.4f);
                        }
                        else if (ConversationAction.IsDialogOpen)
                        {
                            screenTargetPos.Y = GameMain.GraphicsHeight * 0.4f;
                        }
                        Vector2 screenOffset = screenTargetPos - new Vector2(GameMain.GraphicsWidth / 2, GameMain.GraphicsHeight / 2);
                        screenOffset.Y = -screenOffset.Y;
                        targetPos -= screenOffset / cam.Zoom;
                    }
                }
                else if (Lights.LightManager.ViewTarget is Item item && item.GetComponent<Turret>() is { } turret)
                {
                    targetPos = turret.GetTransformedBarrelWorldPosition();
                }
                cam.TargetPos = targetPos;
            }

            cam.MoveCamera((float)deltaTime, allowZoom: GUI.MouseOn == null && !Inventory.IsMouseOnInventory);

            Character.Controlled?.UpdateLocalCursor(cam);
#endif

            foreach (Submarine sub in Submarine.Loaded)
            {
                sub.SetPrevTransform(sub.Position);
            }

            foreach (PhysicsBody body in PhysicsBody.ActiveBodyList)
            {
                body.SetPrevTransform(body.SimPosition, body.Rotation);
            }

            MapEntity.UpdateAll((float)deltaTime, Cam);

            phase = EndStage("Update:MapEntity");
            if (trace != null) { trace.Pending.Stages.MapEntities = phase; }
            StartStage();
            Character.UpdateAnimAll((float)deltaTime);

            Ragdoll.UpdateAll((float)deltaTime, Cam);

            phase = EndStage("Update:Ragdolls");
            if (trace != null) { trace.Pending.Stages.AnimationAndRagdolls = phase; }
            StartStage();

            foreach (Submarine sub in Submarine.Loaded)
            {
#if SERVER
                using var entityTiming = ServerEntityTimings.Measure(sub);
#endif
                sub.Update((float)deltaTime);
            }

            phase = EndStage("Update:Submarine");
            if (trace != null) { trace.Pending.Stages.Submarines = phase; }
            StartStage();

            try
            {
                GameMain.World.Step((float)Timing.Step);
            }
            catch (WorldLockedException e)
            {
                string errorMsg = "Attempted to modify the state of the physics simulation while a time step was running.";
                DebugConsole.ThrowError(errorMsg, e);
                GameAnalyticsManager.AddErrorEventOnce("GameScreen.Update:WorldLockedException" + e.Message, GameAnalyticsManager.ErrorSeverity.Critical, errorMsg);
            }

            Character.UpdateAnimAllAfterPhysicsStep();

            phase = EndStage("Update:Physics");
            if (trace != null) { trace.Pending.Stages.Physics = phase; }
            UpdateProjSpecific(deltaTime);
        }

        partial void UpdateProjSpecific(double deltaTime);
    }
}
