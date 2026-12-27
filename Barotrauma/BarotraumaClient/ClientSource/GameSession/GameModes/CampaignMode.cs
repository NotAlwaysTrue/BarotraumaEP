using Barotrauma.Extensions;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Barotrauma
{
    public abstract partial class CampaignMode : GameMode
    {
        public bool CrewDead
        {
            get; 
            protected set;
        }

        protected Color overlayColor;
        protected Sprite overlaySprite;

        private TransitionType prevCampaignUIAutoOpenType;

        protected GUIButton endRoundButton;

        public GUIButton ReadyCheckButton;
        public GUIButton EndRoundButton => endRoundButton;

        protected GUIFrame campaignUIContainer;
        public CampaignUI CampaignUI;

        public SlideshowPlayer SlideshowPlayer
        {
            get;
            protected set;
        }

        private CancellationTokenSource startRoundCancellationToken;

        [field: ThreadStatic]
        internal static bool IsLoadingRoundOnCurrentThread { get; private set; }

        public bool ForceMapUI
        {
            get;
            protected set;
        }

        private volatile bool showCampaignUI;
        private bool wasChatBoxOpen;
        private int campaignVisibilityRevision;
        private int closeCampaignUIRequested;
        private GUIMessageBox lowFuelWarning;
        private float pendingCampaignUIUpdateTime;
        public bool ShowCampaignUI
        {
            get { return showCampaignUI; }
            set
            {
                if (value == showCampaignUI) { return; }
                var chatBox = CrewManager?.ChatBox ?? GameMain.Client?.ChatBox;
                if (value)
                {
                    if (chatBox != null)
                    {
                        wasChatBoxOpen = chatBox.ToggleOpen;
                        chatBox.ToggleOpen = false;
                    }
                }
                else if (chatBox != null)
                {
                    chatBox.ToggleOpen = wasChatBoxOpen;
                }
                if (!value)
                {
                    switch (CampaignUI?.SelectedTab)
                    {
                        case InteractionType.PurchaseSub:
                            SubmarinePreview.Close();
                            break;
                        case InteractionType.MedicalClinic:
                            CampaignUI.MedicalClinic?.OnDeselected();
                            break;
                        case InteractionType.Store:
                            CampaignUI.Store?.OnDeselected();
                            break;
                    }
                }

                showCampaignUI = value;
                Interlocked.Increment(ref campaignVisibilityRevision);
            }
        }

        /// <summary>
        /// Gets the current personal wallet
        /// In singleplayer this is the campaign bank and in multiplayer this is the personal wallet
        /// </summary>
        public virtual Wallet Wallet => GetWallet();

        public override void ShowStartMessage()
        {
            foreach (Mission mission in Missions.OrderBy(m => m.Prefab.IsSideObjective).ToList())
            {
                mission.ShowMissionStartMessageIfNeeded();
            }
        }

        private static bool IsOwner(Client client) => client != null && client.IsOwner;

        /// <summary>
        /// There is a server-side implementation of the method in <see cref="MultiPlayerCampaign"/>
        /// </summary>
        public static bool AllowedToManageCampaign(ClientPermissions permissions)
        {
            //allow managing the round if the client has permissions, is the owner, the only client in the server,
            //or if no-one has management permissions
            if (GameMain.Client == null) { return true; }
            return
                GameMain.Client.HasPermission(permissions) ||
                GameMain.Client.HasPermission(ClientPermissions.ManageCampaign) ||
                GameMain.Client.IsServerOwner ||
                AnyOneAllowedToManageCampaign(permissions);
        }

        public static bool AllowedToManageWallets()
        {
            return AllowedToManageCampaign(ClientPermissions.ManageMoney);
        }

        public static bool AllowImmediateItemDelivery()
        {
            if (GameMain.Client == null) { return true; }
            return 
                GameMain.Client.ServerSettings.AllowImmediateItemDelivery ||
                GameMain.Client.HasPermission(ClientPermissions.ManageCampaign) ||
                GameMain.Client.IsServerOwner;
        }

        protected GUIButton CreateEndRoundButton()
        {
            int buttonWidth = (int)(450 * GUI.xScale * (GUI.IsUltrawide ? 3.0f : 1.0f));
            int buttonHeight = (int)(40 * GUI.yScale);
            var rectT = HUDLayoutSettings.ToRectTransform(new Rectangle((GameMain.GraphicsWidth / 2), HUDLayoutSettings.ButtonAreaTop.Center.Y, buttonWidth, buttonHeight), GUI.Canvas);
            rectT.Pivot = Pivot.Center;
            return new GUIButton(rectT, TextManager.Get("EndRound"), textAlignment: Alignment.Center, style: "EndRoundButton")
            {
                Pulse = true,
                TextBlock =
                {
                    Shadow = true,
                    AutoScaleHorizontal = true
                }
            };
        }


        protected override void DrawGameModeSpecific(SpriteBatch spriteBatch)
        {
            if (overlayColor.A > 0)
            {
                if (overlaySprite != null)
                {
                    GUI.DrawRectangle(spriteBatch, new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight), Color.Black * (overlayColor.A / 255.0f), isFilled: true);
                    float scale = Math.Max(GameMain.GraphicsWidth / overlaySprite.size.X, GameMain.GraphicsHeight / overlaySprite.size.Y);
                    overlaySprite.Draw(spriteBatch, new Vector2(GameMain.GraphicsWidth, GameMain.GraphicsHeight) / 2, overlayColor, overlaySprite.size / 2, scale: scale);
                }
                else
                {
                    GUI.DrawRectangle(spriteBatch, new Rectangle(0, 0, GameMain.GraphicsWidth, GameMain.GraphicsHeight), overlayColor, isFilled: true);
                }
            }

            SlideshowPlayer?.DrawManually(spriteBatch);

            if (GUI.DisableHUD || GUI.DisableUpperHUD || ForceMapUI ||
                CoroutineManager.IsCoroutineRunning("LevelTransition") ||
                GameMain.GameSession?.DisallowLeavingLocation == true)
            {
                endRoundButton.Visible = false;
                if (ReadyCheckButton != null) 
                { 
                    ReadyCheckButton.Visible = false;
                }
                return;
            }
            if (Submarine.MainSub == null || Level.Loaded == null) { return; }

            bool allowEndingRound = false;
            endRoundButton.Color = endRoundButton.Style.Color;
            endRoundButton.HoverColor = endRoundButton.Style.HoverColor;
            RichString overrideEndRoundButtonToolTip = string.Empty;
            var availableTransition = GetAvailableTransition(out _, out Submarine leavingSub);
            LocalizedString buttonText = "";
            switch (availableTransition)
            {
                case TransitionType.ProgressToNextLocation:
                case TransitionType.ProgressToNextEmptyLocation:
                    if (Level.Loaded.EndOutpost == null || !Level.Loaded.EndOutpost.DockedTo.Contains(leavingSub))
                    {
                        string textTag = availableTransition == TransitionType.ProgressToNextLocation ? "EnterLocation" : "EnterEmptyLocation";
                        buttonText = TextManager.GetWithVariable(textTag, "[locationname]", Level.Loaded.EndLocation?.DisplayName ?? "[ERROR]");
                        allowEndingRound = !ForceMapUI && !ShowCampaignUI;
                    }
                    break;
                case TransitionType.LeaveLocation:
                    buttonText = TextManager.GetWithVariable("LeaveLocation", "[locationname]", Level.Loaded.StartLocation?.DisplayName ?? "[ERROR]");
                    allowEndingRound = !ForceMapUI && !ShowCampaignUI;
                    break;
                case TransitionType.ReturnToPreviousLocation:
                case TransitionType.ReturnToPreviousEmptyLocation:
                    if (Level.Loaded.StartOutpost == null || !Level.Loaded.StartOutpost.DockedTo.Contains(leavingSub))
                    {
                        string textTag = availableTransition == TransitionType.ReturnToPreviousLocation ? "EnterLocation" : "EnterEmptyLocation";
                        buttonText = TextManager.GetWithVariable(textTag, "[locationname]", Level.Loaded.StartLocation?.DisplayName ?? "[ERROR]");
                        allowEndingRound = !ForceMapUI && !ShowCampaignUI;
                    }
                    break;
                case TransitionType.None:
                default:
                    bool inFriendlySub = Character.Controlled?.Submarine != null && Character.Controlled.IsOnFriendlyTeam(Character.Controlled.Submarine.TeamID);
                    if (Level.Loaded.Type == LevelData.LevelType.Outpost && !Level.Loaded.IsEndBiome &&
                        (inFriendlySub || (Character.Controlled?.CurrentHull?.OutpostModuleTags.Contains("airlock".ToIdentifier()) ?? false)))
                    {
                        if (Missions.Any(m => m is SalvageMission salvageMission && salvageMission.AnyTargetNeedsToBeRetrievedToSub))
                        {
                            overrideEndRoundButtonToolTip = TextManager.Get("SalvageTargetNotInSub");
                            endRoundButton.Color = GUIStyle.Red * 0.7f;
                            endRoundButton.HoverColor = GUIStyle.Red;
                        }
                        buttonText = TextManager.GetWithVariable("LeaveLocation", "[locationname]", Level.Loaded.StartLocation?.DisplayName ?? "[ERROR]");
                        allowEndingRound = !ForceMapUI && !ShowCampaignUI;
                    }
                    else
                    {
                        allowEndingRound = false;
                    }
                    break;
            }
            //don't show the end round button yet if there's more (tutorial) objectives to complete and the main sub is still connected to the outpost
            // = the button appears if you undock, making it possible to leave "manually"
            if (Level.IsLoadedOutpost && 
                (!ObjectiveManager.AllActiveObjectivesCompleted() && this is not MultiPlayerCampaign))
            {
                if (Submarine.MainSub != null && Submarine.MainSub.GetConnectedSubs().Contains(Level.Loaded.StartOutpost))
                {
                    allowEndingRound = false;
                }
            }
            if (ReadyCheckButton != null) 
            { 
                ReadyCheckButton.Visible = allowEndingRound && GameMain.GameSession != null && GameMain.GameSession.RoundDuration > 10.0f; 
            }

            endRoundButton.Visible = allowEndingRound && Character.Controlled is { IsIncapacitated: false };
            if (endRoundButton.Visible)
            {
                if (!AllowedToManageCampaign(ClientPermissions.ManageMap)) 
                { 
                    buttonText = TextManager.Get("map"); 
                }
                else if (prevCampaignUIAutoOpenType != availableTransition && 
                        availableTransition == TransitionType.ProgressToNextEmptyLocation)
                {
                    HintManager.OnAvailableTransition(availableTransition);
                    //opening the campaign map pauses the game and prevents HintManager from running -> update it manually to get the hint to show up immediately
                    HintManager.Update();
                    Map.SelectLocation(-1);
                    endRoundButton.OnClicked(EndRoundButton, null);
                    prevCampaignUIAutoOpenType = availableTransition;
                }
                endRoundButton.Text = ToolBox.LimitString(buttonText.Value, endRoundButton.Font, endRoundButton.Rect.Width - 5);
                if (overrideEndRoundButtonToolTip != string.Empty)
                {
                    endRoundButton.ToolTip = overrideEndRoundButtonToolTip;
                }
                else if (endRoundButton.Text != buttonText)
                {
                    endRoundButton.ToolTip = buttonText;
                }
                if (Character.Controlled?.CharacterHealth?.SuicideButton?.Visible ?? false)
                {
                    endRoundButton.RectTransform.ScreenSpaceOffset = new Point(0, Character.Controlled.CharacterHealth.SuicideButton.Rect.Height);
                }
                else if (GameMain.Client != null && GameMain.Client.IsFollowSubTickBoxVisible)
                {
                    endRoundButton.RectTransform.ScreenSpaceOffset = new Point(0, HUDLayoutSettings.Padding + GameMain.Client.FollowSubTickBox.Rect.Height);
                }
                else
                {
                    endRoundButton.RectTransform.ScreenSpaceOffset = Point.Zero;
                }
            }
            endRoundButton.DrawManually(spriteBatch);
            if (this is MultiPlayerCampaign && ReadyCheckButton != null)
            {
                ReadyCheckButton.RectTransform.ScreenSpaceOffset = endRoundButton.RectTransform.ScreenSpaceOffset;
                ReadyCheckButton.DrawManually(spriteBatch);
                if (ReadyCheck.ReadyCheckCooldown > DateTime.Now)
                {
                    float progress = (ReadyCheck.ReadyCheckCooldown - DateTime.Now).Seconds / 60.0f;
                    ReadyCheckButton.Color = ToolBox.GradientLerp(progress, Color.White, GUIStyle.Red);
                }
            }
        }

        public Task SelectSummaryScreen(RoundSummary roundSummary, LevelData newLevel, bool mirror, Action action)
        {
            var roundSummaryScreen = RoundSummaryScreen.Select(overlaySprite, roundSummary);

            GUI.ClearCursorWait();

            var roundCancellation = new CancellationTokenSource();
            startRoundCancellationToken = roundCancellation;
            var loadTask = ThreadManager.Instance.Process.RunBackground("Campaign round load", async stopping =>
            {
                using var registration = stopping.Register(roundCancellation.Cancel);
                await Task.Yield();
                Rand.ThreadId = Environment.CurrentManagedThreadId;
                try
                {
                    IsLoadingRoundOnCurrentThread = true;
                    GameMain.GameSession.StartRound(newLevel, mirrorLevel: mirror);
                }
                catch (Exception e)
                {
                    roundSummaryScreen.LoadException = e;
                }
                finally
                {
                    IsLoadingRoundOnCurrentThread = false;
                    Rand.ThreadId = 0;
                    startRoundCancellationToken = null;
                }
            }, roundCancellation.Token);
            TaskPool.Add("AsyncCampaignStartRound", loadTask, (t) =>
            {
                overlayColor = Color.Transparent;
                action?.Invoke();
            });

            return loadTask;
        }

        public void CancelStartRound()
        {
            startRoundCancellationToken?.Cancel();
        }

        public void ThrowIfStartRoundCancellationRequested()
        {
            if (startRoundCancellationToken != null && 
                startRoundCancellationToken.Token.IsCancellationRequested)
            {
                startRoundCancellationToken.Token.ThrowIfCancellationRequested();
                startRoundCancellationToken = null;
            }
        }

        partial void NPCInteractProjSpecific(Character npc, Character interactor)
        {
            if (npc == null || interactor == null) { return; }

            ShowNPCMenuInteractionProjSpecific(npc, interactor, npc.CampaignInteractionType);
        }

        partial void ShowNPCMenuInteractionProjSpecific(Character npc, Character interactor, InteractionType interactionType)
        {
            if (npc == null || interactor == null) { return; }
            if (interactionType is InteractionType.None or InteractionType.Talk or InteractionType.Examine) { return; }

            RunCampaignWorldUI(() => OpenNPCMenu(npc, interactor, interactionType));
        }

        private void OpenNPCMenu(Character npc, Character interactor, InteractionType interactionType)
        {
            if (npc.Removed || interactor.Removed || interactor.IsIncapacitated) { return; }
            if (interactionType == InteractionType.Upgrade && !UpgradeManager.CanUpgradeSub())
            {
                UpgradeManager.CreateUpgradeErrorMessage(TextManager.Get("Dialog.CantUpgrade").Value, IsSinglePlayer, npc);
                return;
            }
            if (this is MultiPlayerCampaign campaign) { campaign.InitCampaignUI(); }

            switch (interactionType)
            {
                case InteractionType.Crew when GameMain.NetworkMember != null:
                    CampaignUI.HRManagerUI.SendCrewState(false);
                    goto default;
                case InteractionType.MedicalClinic:
                    CampaignUI.MedicalClinic.RequestLatestPending();
                    goto default;
                default:
                    ShowCampaignUI = true;
                    CampaignUI.SelectTab(interactionType, npc);
                    CampaignUI.UpgradeStore?.RequestRefresh(refreshUpgrades: true);
                    break;
            }

            if (npc.AIController is HumanAIController humanAi && humanAi.IsInHostileFaction())
            {
                npc.Speak(TextManager.Get("dialoglowrepcampaigninteraction").Value, identifier: "dialoglowrepcampaigninteraction".ToIdentifier(), minDurationBetweenSimilar: 60.0f);
            }
        }

        protected override void AddToGUIUpdateListGameModeSpecific()
        {
            if (ShowCampaignUI || ForceMapUI)
            {
                campaignUIContainer?.AddToGUIUpdateList();
                if (CampaignUI?.UpgradeStore?.HoveredEntity != null)
                {
                    if (CampaignUI.SelectedTab != InteractionType.Upgrade) { return; }
                    CampaignUI?.UpgradeStore?.ItemInfoFrame.AddToGUIUpdateList(order: 1);
                }
            }
            CrewManager.AddToGUIUpdateList();
            endRoundButton.AddToGUIUpdateList();
            ReadyCheckButton?.AddToGUIUpdateList();
        }

        internal void RunCampaignWorldUI(Action action, Action discard = null)
        {
            discard ??= static () => { };
            // These actions can build widgets and read or mutate gameplay state.
            if (ThreadManager.IsClientSimulationThread || GameMain.HasGameplaySimulation)
            {
                if (!GameMain.TryPostWorldWork(Run, discard, onMainThread: true)) { discard(); }
            }
            else
            {
                Run();
            }

            void Run()
            {
                if (GameMain.GameSession is { IsRunning: true } session && session.Campaign == this &&
                    Screen.Selected == GameMain.GameScreen && CanUpdateCampaignInterface &&
                    (this is not MultiPlayerCampaign || GameMain.Client is { IsConnected: true, GameStarted: true }))
                {
                    action();
                }
                else
                {
                    discard();
                }
            }
        }

        protected void CloseCampaignInterface()
        {
            if (!ThreadManager.IsClientSimulationThread)
            {
                ShowCampaignUI = false;
                return;
            }
            if (!ShowCampaignUI || Interlocked.Exchange(ref closeCampaignUIRequested, 1) != 0) { return; }

            int visibilityRevision = Volatile.Read(ref campaignVisibilityRevision);
            var selectedTab = Volatile.Read(ref CampaignUI)?.SelectedTab;
            RunCampaignWorldUI(() =>
            {
                ClearRequest();
                if (campaignVisibilityRevision == visibilityRevision && CampaignUI?.SelectedTab == selectedTab)
                {
                    ShowCampaignUI = false;
                }
            }, ClearRequest);

            void ClearRequest() => Interlocked.Exchange(ref closeCampaignUIRequested, 0);
        }

        protected void TryEndRoundWithFuelCheck(Action onConfirm, Action onReturnToMapScreen) =>
            RunCampaignWorldUI(() => CheckFuelBeforeEndingRound(onConfirm, onReturnToMapScreen));

        private void CheckFuelBeforeEndingRound(Action onConfirm, Action onReturnToMapScreen)
        {
            if (Submarine.MainSub == null || lowFuelWarning != null && GUIMessageBox.MessageBoxes.Contains(lowFuelWarning)) { return; }

            Submarine.MainSub.CheckFuel();
            bool lowFuel = Submarine.MainSub.Info.LowFuel;
            if (PendingSubmarineSwitch != null)
            {
                lowFuel = TransferItemsOnSubSwitch ? (lowFuel && PendingSubmarineSwitch.LowFuel) : PendingSubmarineSwitch.LowFuel;
            }
            if (Level.IsLoadedFriendlyOutpost && lowFuel && CargoManager.PurchasedItems.None(i => i.Value.Any(pi => pi.ItemPrefab.Tags.Contains(Tags.ReactorFuel))))
            {
                var extraConfirmationBox = lowFuelWarning =
                    new GUIMessageBox(TextManager.Get("lowfuelheader"),
                    TextManager.Get("lowfuelwarning"),
                    new LocalizedString[2] { TextManager.Get("ok"), TextManager.Get("cancel") });
                extraConfirmationBox.UserData = "verificationprompt"; // Handles esc automatically
                var session = GameMain.GameSession;
                int revision = session.RoundWorldRevision;
                extraConfirmationBox.Buttons[0].OnClicked = (b, o) =>
                {
                    extraConfirmationBox.Close();
                    if (GameMain.GameSession == session && session.RoundWorldRevision == revision)
                    {
                        RunCampaignWorldUI(Confirm);
                    }
                    return true;
                };
                extraConfirmationBox.Buttons[1].OnClicked = extraConfirmationBox.Close;
            }
            else
            {
                Confirm();
            }

            void Confirm()
            {
                var availableTransition = GetAvailableTransition(out _, out _);

                if (!AllowedToManageCampaign(ClientPermissions.ManageMap))
                {
                    onReturnToMapScreen();
                }
                else if (Character.Controlled != null &&
                    availableTransition == TransitionType.ReturnToPreviousLocation)
                {
                    onConfirm();
                }
                else if (Character.Controlled != null &&
                    availableTransition == TransitionType.ProgressToNextLocation)
                {
                    onConfirm();
                }
                else
                {
                    onReturnToMapScreen();
                }
            }
        }

        /// <summary>
        /// If this fraction of the player sub's volume (excluding wet rooms) is flooded, the player is warned when leaving an outpost
        /// </summary>
        private const float FloodedSubWarningThreshold = 0.25f;

        /// <summary>
        /// Shows a confirmation prompt if the player sub is flooded or has monsters inside, otherwise calls onConfirm immediately.
        /// </summary>
        public static void TryLeaveOutpostWithSubmarineSafetyCheck(Action onConfirm)
        {
            if (!Level.IsLoadedOutpost || Submarine.MainSub == null)
            {
                onConfirm();
                return;
            }

            // GetHulls excludes connected subs of a different type, e.g. the outpost we're docked to
            float totalVolume = 0.0f, totalWaterVolume = 0.0f;
            HashSet<Submarine> playerSubs = new HashSet<Submarine>();
            foreach (Hull hull in Submarine.MainSub.GetHulls(alsoFromConnectedSubs: true))
            {
                if (hull.Submarine != null) { playerSubs.Add(hull.Submarine); }
                if (hull.IsWetRoom) { continue; }
                totalVolume += hull.Volume;
                totalWaterVolume += hull.WaterVolume;
            }
            bool isFlooded = totalVolume > 0.0f && totalWaterVolume / totalVolume >= FloodedSubWarningThreshold;

            bool hasMonstersInside = Character.CharacterList.Any(c =>
                !c.IsDead && !c.Removed &&
                !c.IsHuman && !c.IsPet &&
                c.Params.Group != "pest" &&
                !c.IsOnFriendlyTeam(CharacterTeamType.Team1) &&
                c.CurrentHull?.Submarine is Submarine sub && playerSubs.Contains(sub));

            if (!isFlooded && !hasMonstersInside)
            {
                onConfirm();
                return;
            }

            LocalizedString warningText = string.Empty;
            if (isFlooded)
            {
                warningText += TextManager.Get("leaveoutpostwarning.flooded") + "\n";
            }
            if (hasMonstersInside)
            {
                warningText += TextManager.Get("leaveoutpostwarning.monsters") + "\n";
            }
            warningText += "\n" + TextManager.Get("leaveoutpostwarning.confirm");

            var warningBox = new GUIMessageBox(TextManager.Get("warning"), warningText,
                [TextManager.Get("yes"), TextManager.Get("no")])
            {
                UserData = "verificationprompt"
            };
            warningBox.Buttons[0].OnClicked = (btn, userdata) =>
            {
                warningBox.Close();
                onConfirm();
                return true;
            };
            warningBox.Buttons[1].OnClicked = warningBox.Close;
        }

        protected virtual bool CanUpdateCampaignInterface =>
            Level.Loaded != null && !CoroutineManager.IsCoroutineRunning("LevelTransition");

        internal void UpdateCampaignInterface(float deltaTime)
        {
            if (!CanUpdateCampaignInterface) { return; }

            MedicalClinic?.Update(deltaTime);

            if (PlayerInput.KeyHit(Keys.Escape))
            {
                GUIMessageBox.RemoveMessageBoxes(mb => mb.UserData is RoundSummary);
            }
#if DEBUG
            if (GUI.KeyboardDispatcher.Subscriber == null &&
                PlayerInput.KeyHit(Keys.M) &&
                PlayerInput.IsCtrlDown())
            {
                if (GUIMessageBox.MessageBoxes.Any()) { GUIMessageBox.RemoveMessageBox(GUIMessageBox.MessageBoxes.Last()); }

                GUIFrame summaryFrame = GameMain.GameSession.RoundSummary.CreateSummaryFrame(GameMain.GameSession, "");
                GUIMessageBox.AddMessageBox(summaryFrame);
                GameMain.GameSession.RoundSummary.ContinueButton.OnClicked = (_, __) => { GUIMessageBox.RemoveMessageBox(summaryFrame); return true; };
            }
#endif
            if ((ShowCampaignUI || ForceMapUI) && CampaignUI is { } campaignUI)
            {
                UpdateOpenCampaignUI(campaignUI, deltaTime);
            }

            SlideshowPlayer?.UpdateManually(deltaTime);
            HandleCampaignDismissInput();

            if (!GUI.DisableHUD && !GUI.DisableUpperHUD)
            {
                endRoundButton.UpdateManually(deltaTime);
                ReadyCheckButton?.UpdateManually(deltaTime);
            }
        }

        private void UpdateOpenCampaignUI(CampaignUI campaignUI, float deltaTime)
        {
            var tab = campaignUI.SelectedTab;
            if (tab is not (InteractionType.Crew or InteractionType.Store or InteractionType.PurchaseSub or InteractionType.MedicalClinic))
            {
                campaignUI.Update(deltaTime);
                return;
            }

            // These tabs also enumerate live crew or inventory data. Accumulate time while the handoff is pending.
            bool updateAlreadyQueued = pendingCampaignUIUpdateTime > 0.0f;
            pendingCampaignUIUpdateTime += deltaTime;
            if (updateAlreadyQueued) { return; }

            RunCampaignWorldUI(() =>
            {
                float elapsed = pendingCampaignUIUpdateTime;
                pendingCampaignUIUpdateTime = 0.0f;
                if ((ShowCampaignUI || ForceMapUI) && CampaignUI == campaignUI && campaignUI.SelectedTab == tab)
                {
                    campaignUI.Update(elapsed);
                }
            }, () => pendingCampaignUIUpdateTime = 0.0f);
        }

        protected void HandleCampaignDismissInput()
        {
            if (!PlayerInput.SecondaryMouseButtonClicked() && !PlayerInput.KeyHit(Keys.Escape)) { return; }

            ShowCampaignUI = false;
            if (GUIMessageBox.VisibleBox is { UserData: RoundSummary { ContinueButton: { Visible: true } } } summaryBox)
            {
                GUIMessageBox.RemoveMessageBox(summaryBox);
            }
        }

        internal void CloseLowFuelWarning()
        {
            lowFuelWarning?.Close();
            lowFuelWarning = null;
        }

    }
}
