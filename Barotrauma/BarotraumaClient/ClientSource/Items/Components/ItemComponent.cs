using Barotrauma.Networking;
using Barotrauma.Sounds;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Xml.Linq;
using Barotrauma.Particles;

namespace Barotrauma.Items.Components
{
    enum SoundSelectionMode
    {
        Random,
        CharacterSpecific,
        ItemSpecific,
        All,
        Manual
    }

    class ItemSound
    {
        public readonly RoundSound RoundSound;
        public readonly ActionType Type;

        public float VolumeMultiplier
        {
            get { return RoundSound.Volume; }
        }
        
        public float Range
        {
            get { return RoundSound.Range; }
        }

        public readonly bool Loop;

        public readonly bool OnlyPlayInSameSub;

        public ItemSound(RoundSound sound, ActionType type, bool loop = false, bool onlyPlayInSameSub = false)
        {
            this.RoundSound = sound;
            this.Type = type;
            this.Loop = loop;
            this.OnlyPlayInSameSub = onlyPlayInSameSub;
        }
    }

    partial class ItemComponent : ISerializableEntity
    {
        public bool HasSounds
        {
            get { return sounds.Count > 0; }
        }

        public bool[] HasSoundsOfType { get { return hasSoundsOfType; }  }

        private readonly bool[] hasSoundsOfType;
        private readonly Dictionary<ActionType, List<ItemSound>> sounds;
        private Dictionary<ActionType, SoundSelectionMode> soundSelectionModes;

        /// <summary>
        /// Contains only the emitters that have an <see cref="ParticleEmitterProperties.ID"/> defined.
        /// </summary>
        protected Dictionary<Identifier, ParticleEmitter> particleEmittersById;

        protected bool TryAddParticleEmitterByID(ParticleEmitter particleEmitter)
        {
            Identifier id = particleEmitter.Prefab.Properties.ID;
            if (id.IsEmpty) { return false; }
            particleEmittersById ??= new Dictionary<Identifier, ParticleEmitter>();
            return particleEmittersById.TryAdd(id, particleEmitter);
        }

        public bool TryGetParticleEmitter(Identifier id, out ParticleEmitter particleEmitter)
        {
            particleEmitter = null;
            if (particleEmittersById == null) { return false; }
            if (id.IsEmpty) { return false; }
            return particleEmittersById.TryGetValue(id, out particleEmitter);
        }

        /// <summary>
        /// Starts the timer for  delayed client-side corrections (<see cref="StartDelayedCorrection(IReadMessage, float, bool)"/>) - in other words,
        /// the client will not attempt to read server updates for this component until the timer elapses.
        /// </summary>
        protected float correctionTimer;

        public float IsActiveTimer;

        public virtual bool RecreateGUIOnResolutionChange => false;

        public GUILayoutSettings DefaultLayout { get; protected set; }
        public GUILayoutSettings AlternativeLayout { get; protected set; }

        public class GUILayoutSettings
        {
            public Vector2? RelativeSize { get; private set; }
            public Point? AbsoluteSize { get; private set; }
            public Vector2? RelativeOffset { get; private set; }
            public Point? AbsoluteOffset { get; private set; }
            public Anchor? Anchor { get; private set; }
            public Pivot? Pivot { get; private set; }

            public static GUILayoutSettings Load(XElement element)
            {
                var layout = new GUILayoutSettings();
                var relativeSize = XMLExtensions.GetAttributeVector2(element, "relativesize", Vector2.Zero);
                var absoluteSize = XMLExtensions.GetAttributePoint(element, "absolutesize", new Point(-1000, -1000));
                var relativeOffset = XMLExtensions.GetAttributeVector2(element, "relativeoffset", Vector2.Zero);
                var absoluteOffset = XMLExtensions.GetAttributePoint(element, "absoluteoffset", new Point(-1000, -1000));
                if (relativeSize.Length() > 0)
                {
                    layout.RelativeSize = relativeSize;
                }
                if (absoluteSize.X > 0 && absoluteSize.Y > 0)
                {
                    layout.AbsoluteSize = absoluteSize;
                }
                if (relativeOffset.Length() > 0)
                {
                    layout.RelativeOffset = relativeOffset;
                }
                if (absoluteOffset.X > -1000 && absoluteOffset.Y > -1000)
                {
                    layout.AbsoluteOffset = absoluteOffset;
                }
                if (Enum.TryParse(XMLExtensions.GetAttributeString(element, "anchor", ""), out Anchor a))
                {
                    layout.Anchor = a;
                }
                if (Enum.TryParse(XMLExtensions.GetAttributeString(element, "pivot", ""), out Pivot p))
                {
                    layout.Pivot = p;
                }
                return layout;
            }

            public void ApplyTo(RectTransform target)
            {
                if (RelativeOffset.HasValue)
                {
                    target.RelativeOffset = RelativeOffset.Value;
                }
                else if (AbsoluteOffset.HasValue)
                {
                    target.AbsoluteOffset = AbsoluteOffset.Value;
                }
                if (RelativeSize.HasValue)
                {
                    target.RelativeSize = RelativeSize.Value;
                }
                else if (AbsoluteSize.HasValue)
                {
                    target.NonScaledSize = AbsoluteSize.Value;
                }
                if (Anchor.HasValue)
                {
                    target.Anchor = Anchor.Value;
                }
                if (Pivot.HasValue)
                {
                    target.Pivot = Pivot.Value;
                }
                else
                {
                    target.Pivot = RectTransform.MatchPivotToAnchor(target.Anchor);
                }
                target.RecalculateChildren(true, true);
            }
        }

        private GUIFrame guiFrame;
        private volatile bool guiRemoved;
        public GUIFrame GuiFrame
        {
            get
            {
                if (guiFrame == null && !guiRemoved && this is ItemContainer container)
                {
                    container.InitializeDeferredInventoryGui();
                    if (guiRemoved) { RemoveComponentGuiFrame(); }
                }
                return guiFrame;
            }
            set => guiFrame = value;
        }

        /// <summary>
        /// Overlay (just a non-interactable sprite) drawn when the item is selected, equipped or focused to via Controllers (e.g. when operating a turret via a periscope or a camera via a monitor).
        /// </summary>
        public Sprite HUDOverlay { get; set; }

        public float HUDOverlayAnimSpeed
        {
            get;
            set;
        }

        private GUIDragHandle guiFrameDragHandle;

        private bool guiFrameUpdatePending;

        [Serialize(false, IsPropertySaveable.No)]
        public bool AllowUIOverlap
        {
            get;
            set;
        }

        [Serialize(true, IsPropertySaveable.No)]
        public bool CloseByClickingOutsideGUIFrame
        {
            get;
            set;
        }

        private ItemComponent linkToUIComponent;
        [Serialize("", IsPropertySaveable.No)]
        public string LinkUIToComponent
        {
            get;
            set;
        }

        [Serialize(0, IsPropertySaveable.No)]
        public int HudPriority
        {
            get;
            private set;
        }

        [Serialize(0, IsPropertySaveable.No)]
        public int HudLayer
        {
            get;
            private set;
        }

        public virtual LocalizedString InventoryHotkeyTooltip
        {
            get;
            set;
        }

        private bool useAlternativeLayout;
        public bool UseAlternativeLayout
        {
            get { return useAlternativeLayout; }
            set
            {
                if (AlternativeLayout != null)
                {
                    if (value == useAlternativeLayout) { return; }
                    useAlternativeLayout = value;
                    if (GuiFrame == null) { return; }
                    if (useAlternativeLayout)
                    {
                        AlternativeLayout?.ApplyTo(GuiFrame.RectTransform);
                    }
                    else
                    {
                        DefaultLayout?.ApplyTo(GuiFrame.RectTransform);
                    }
                }
            }
        }

        private bool shouldMuffleLooping;
        private float lastMuffleCheckTime;
        private ItemSound loopingSound;
        private SoundChannel loopingSoundChannel;
        private readonly List<SoundChannel> playingOneshotSoundChannels = new List<SoundChannel>();
        public ItemComponent ReplacedBy;

        public ItemComponent GetReplacementOrThis()
        {
            if (ReplacedBy != null && ReplacedBy != this)
            {
                return ReplacedBy.GetReplacementOrThis();
            }
            return this;
        }

        public bool NeedsSoundUpdate()
        {
            if (hasSoundsOfType[(int)ActionType.Always]) { return true; }
            if (loopingSoundChannel != null && loopingSoundChannel.IsPlaying) { return true; }
            if (playingOneshotSoundChannels.Count > 0) { return true; }
            return false;
        }

        public void UpdateSounds()
        {
            if (loopingSound != null && loopingSoundChannel != null && loopingSoundChannel.IsPlaying)
            {
                if (Timing.TotalTime > lastMuffleCheckTime + 0.2f)
                {
                    shouldMuffleLooping =
                        !loopingSound.RoundSound.IgnoreMuffling &&
                        SoundPlayer.ShouldMuffleSound(Character.Controlled, item.WorldPosition, loopingSound.Range, Character.Controlled?.CurrentHull);
                    lastMuffleCheckTime = (float)Timing.TotalTime;
                }
                loopingSoundChannel.Muffled = shouldMuffleLooping;
                float targetGain = loopingSound.RoundSound.GetSoundVolume(this);
                float gainDiff = targetGain - loopingSoundChannel.Gain;
                loopingSoundChannel.Gain += Math.Abs(gainDiff) < 0.1f ? gainDiff : Math.Sign(gainDiff) * 0.1f;
                loopingSoundChannel.Position = new Vector3(item.WorldPosition, 0.0f);
                loopingSound.RoundSound.LastStreamSeekPos = loopingSoundChannel.StreamSeekPos;
            }
            for (int i = 0; i < playingOneshotSoundChannels.Count; i++)
            {
                if (!playingOneshotSoundChannels[i].IsPlaying)
                {
                    playingOneshotSoundChannels[i].Dispose();
                    playingOneshotSoundChannels[i] = null;
                }
            }
            playingOneshotSoundChannels.RemoveAll(ch => ch == null);
            foreach (SoundChannel channel in playingOneshotSoundChannels)
            {
                channel.Position = new Vector3(item.WorldPosition, 0.0f);
            }
        }

        public void PlaySound(ActionType type, Character user = null)
        {
            if (!hasSoundsOfType[(int)type]) { return; }
            if (GameMain.Client?.MidRoundSyncing ?? false) { return; }

            //above the top boundary of the level (in an inactive respawn shuttle?)
            if (item.Submarine != null && item.Submarine.IsAboveLevel) 
            {
                return; 
            }

            if (loopingSound != null)
            {
                if (Vector3.DistanceSquared(GameMain.SoundManager.ListenerPosition, new Vector3(item.WorldPosition, 0.0f)) > loopingSound.Range * loopingSound.Range ||
                    (loopingSound.RoundSound.GetSoundVolume(this)) <= 0.0001f)
                {
                    if (loopingSoundChannel != null)
                    {
                        loopingSoundChannel.FadeOutAndDispose(); 
                        loopingSoundChannel = null;
                        loopingSound = null;
                    }
                    return;
                }

                if (loopingSoundChannel != null && loopingSoundChannel.Sound != loopingSound.RoundSound.Sound)
                {
                    loopingSoundChannel.FadeOutAndDispose();
                    loopingSoundChannel = null;
                    loopingSound = null;
                }

                if (loopingSoundChannel == null || !loopingSoundChannel.IsPlaying)
                {
                    loopingSoundChannel = loopingSound.RoundSound.Sound.Play(
                        new Vector3(item.WorldPosition, 0.0f), 
                        0.01f,
                        loopingSound.RoundSound.GetRandomFrequencyMultiplier(),
                        SoundPlayer.ShouldMuffleSound(Character.Controlled, item.WorldPosition, loopingSound.Range, Character.Controlled?.CurrentHull));
                    if (loopingSoundChannel != null) 
                    { 
                        loopingSoundChannel.Looping = true;
                        item.CheckNeedsSoundUpdate(this);
                        loopingSoundChannel.Near = loopingSound.Range * 0.4f;
                        loopingSoundChannel.Far = loopingSound.Range;
                    }
                }

                // Looping sound with manual selection mode should be changed if value of ManuallySelectedSound has changed
                // Otherwise the sound won't change until the sound condition (such as being active) is disabled and re-enabled
                if (loopingSoundChannel != null && loopingSoundChannel.IsPlaying && soundSelectionModes[type] == SoundSelectionMode.Manual)
                {
                    var playingIndex = sounds[type].IndexOf(loopingSound);
                    var shouldBePlayingIndex = Math.Clamp(ManuallySelectedSound, 0, sounds[type].Count);
                    if (playingIndex != shouldBePlayingIndex)
                    {
                        loopingSoundChannel.FadeOutAndDispose();
                        loopingSoundChannel = null;
                        loopingSound = null;
                    }
                }
                return;
            }

            var matchingSounds = sounds[type];
            if (loopingSoundChannel == null || !loopingSoundChannel.IsPlaying)
            {
                SoundSelectionMode soundSelectionMode = soundSelectionModes[type];
                int index;
                if (soundSelectionMode == SoundSelectionMode.CharacterSpecific && user != null)
                {
                    index = user.ID % matchingSounds.Count;
                }
                else if (soundSelectionMode == SoundSelectionMode.ItemSpecific)
                {
                    index = item.ID % matchingSounds.Count;
                }
                else if (soundSelectionMode == SoundSelectionMode.All)
                {
                    foreach (ItemSound sound in matchingSounds)
                    {
                        PlaySound(sound, item.WorldPosition);
                    }
                    return;
                }
                else if (soundSelectionMode == SoundSelectionMode.Manual)
                {
                    index = Math.Clamp(ManuallySelectedSound, 0, matchingSounds.Count - 1);
                }
                else
                {
                    index = Rand.Int(matchingSounds.Count);
                }

                PlaySound(matchingSounds[index], item.WorldPosition);
                item.CheckNeedsSoundUpdate(this);
            }
        }
        private void PlaySound(ItemSound itemSound, Vector2 position)
        {
            if (Vector2.DistanceSquared(new Vector2(GameMain.SoundManager.ListenerPosition.X, GameMain.SoundManager.ListenerPosition.Y), position) > itemSound.Range * itemSound.Range)
            {
                return;
            }

            if (itemSound.OnlyPlayInSameSub && item.Submarine != null && Character.Controlled != null)
            {
                if (Character.Controlled.Submarine == null || !Character.Controlled.Submarine.IsEntityFoundOnThisSub(item, includingConnectedSubs: true)) { return; }
            }

            if (itemSound.Loop)
            {
                if (loopingSoundChannel != null && loopingSoundChannel.Sound != itemSound.RoundSound.Sound)
                {
                    loopingSoundChannel.FadeOutAndDispose(); loopingSoundChannel = null;
                }
                if (loopingSoundChannel == null || !loopingSoundChannel.IsPlaying)
                {
                    float volume = itemSound.RoundSound.GetSoundVolume(this);
                    if (volume <= 0.0001f) { return; }
                    loopingSound = itemSound;
                    loopingSoundChannel = SoundPlayer.PlaySound(loopingSound.RoundSound, position, volume: 0.01f, hullGuess: item.CurrentHull);
                    if (loopingSoundChannel != null)
                    {
                        loopingSoundChannel.Looping = true;
                        loopingSoundChannel.Near = loopingSound.Range * 0.4f;
                        loopingSoundChannel.Far = loopingSound.Range;
                        if (loopingSound.RoundSound.Stream)
                        {
                            loopingSoundChannel.StreamSeekPos = loopingSound.RoundSound.LastStreamSeekPos;
                        }
                    }
                }
            }
            else
            {
                float volume = itemSound.RoundSound.GetSoundVolume(this);
                if (volume <= 0.0001f) { return; }
                var channel = SoundPlayer.PlaySound(itemSound.RoundSound, position, volume, hullGuess: item.CurrentHull);
                if (channel != null) { playingOneshotSoundChannels.Add(channel); }
            }
        }

        public void StopLoopingSound()
        {
            if (loopingSound == null) { return; }
            if (loopingSoundChannel != null)
            {
                loopingSoundChannel.FadeOutAndDispose();
                loopingSoundChannel = null;
                loopingSound = null;
            }
        }

        public void StopSounds(ActionType type)
        {
            if (loopingSound == null || loopingSound.Type != type) { return; }
            StopLoopingSound();
        }


        public bool ShouldDrawHUD(Character character)
        {
            if (Character.Controlled?.SelectedItem != null)
            {
                Controller controller = item.GetComponent<Controller>();
                if (controller != null && controller.User == Character.Controlled && controller.HideAllItemComponentHUDs)
                {
                    return false;
                }
            }

            return ShouldDrawHUDComponentSpecific(character);
        }

        protected virtual bool ShouldDrawHUDComponentSpecific(Character character)
        {
            return true;
        }

        public ItemComponent GetLinkUIToComponent()
        {
            if (string.IsNullOrEmpty(LinkUIToComponent))
            {
                return null;
            }
            foreach (ItemComponent component in item.Components)
            {
                if (component.name.Equals(LinkUIToComponent, StringComparison.OrdinalIgnoreCase))
                {
                    linkToUIComponent = component;
                }
            }
            if (linkToUIComponent == null)
            {
                DebugConsole.ThrowError("Failed to link the component \"" + Name + "\" to \"" + LinkUIToComponent + "\" in the item \"" + item.Name + "\" - component with a matching name not found.");
            }
            return linkToUIComponent;
        }

        public virtual void DrawHUD(SpriteBatch spriteBatch, Character character)
        {
            if (HUDOverlay != null)
            {
                Vector2 screenSize = new Vector2(GameMain.GraphicsWidth, GameMain.GraphicsHeight);
                if (HUDOverlay is SpriteSheet spriteSheet)
                {
                    spriteSheet.Draw(spriteBatch,
                        spriteIndex: spriteSheet.GetAnimatedSpriteIndex(HUDOverlayAnimSpeed),
                        pos: screenSize / 2, color: Color.White, origin: HUDOverlay.Origin, rotate: 0, scale: screenSize / spriteSheet.FrameSize.ToVector2());
                }
                else
                {
                    HUDOverlay.Draw(spriteBatch,
                        pos: screenSize / 2, color: Color.White, origin: HUDOverlay.Origin, rotate: 0, scale: screenSize / HUDOverlay.size);
                }
            }
        }

        public virtual void AddToGUIUpdateList(int order = 0)
        {
            if (GuiPending) { return; }
            GuiFrame?.AddToGUIUpdateList(order: order);
        }

        public void UpdateHUD(Character character, float deltaTime, Camera cam)
        {
            if (!GuiPending) { UpdateHUDComponentSpecific(character, deltaTime, cam); }
            if (guiFrameUpdatePending && !PlayerInput.PrimaryMouseButtonHeld())
            {
                //send a guiframe position update once the player stops dragging the frame
                guiFrameUpdatePending = false;
                if (SerializableProperties.TryGetValue(nameof(GuiFrameOffset).ToIdentifier(), out var property))
                {
                    GameMain.Client?.CreateEntityEvent(Item, new Item.ChangePropertyEventData(property, this));
                }
            }
        }

        internal bool HasHUDFrame => ThreadManager.IsClientSimulationThread ? GuiFrameSource != null : GuiFrame != null;

        private readonly Action<float, Camera> routedUpdate, routedBrokenUpdate;

        internal bool RunMixedUpdate(float deltaTime, Camera cam, bool broken)
        {
            var update = broken ? routedBrokenUpdate : routedUpdate;
            if (update == null || GameplaySimulation.CurrentStep is not { } simulation ||
                update.Method.Module == typeof(ItemComponent).Module || !GameMode.CallsGui(update.Method)) { return false; }
            Run(simulation, update, deltaTime, cam);
            return true;

            static void Run(GameplaySimulation simulation, Action<float, Camera> update, float deltaTime, Camera cam) =>
                simulation.RunExclusive(() => update(deltaTime, cam), componentUpdate: true);
        }

        /// <summary>
        /// Controls where ordinary item component events are read on the client.
        /// External components default to the main thread with exclusive access to the world.
        /// Override with false only when the component's event and inventory handlers can run on the simulation thread.
        /// The value is captured when the component is attached to an item.
        /// </summary>
        public virtual bool RequiresMainThreadForClientEvents => GetType().Assembly != typeof(ItemComponent).Assembly;

        protected void RunHUDCommand(Action action)
        {
            if (ThreadManager.IsClientSimulationThread || !GameMain.HasGameplaySimulation && Thread.CurrentThread == GameMain.MainThread)
            {
                Apply();
            }
            else if (!GameMain.TryQueueGameplayCommand(Apply))
            {
                GameMain.TryPostWorldWork(Apply, static () => { }, onMainThread: false);
            }

            void Apply()
            {
                if (!item.Removed) { action(); }
            }
        }

        protected void RunHUDPresentation(Action action)
        {
            if (guiFrameDeferred)
            {
                // Must stay behind the queued frame creation, a plain main thread post could run before it.
                QueueDeferredGui(Apply);
            }
            else if (Thread.CurrentThread != GameMain.MainThread)
            {
                ThreadManager.Current?.TryPostToMainThread(Apply);
            }
            else
            {
                Apply();
            }

            void Apply()
            {
                if (!item.Removed) { action(); }
            }
        }

        internal virtual object CaptureHUDPresentation(Character character) => null;

        internal virtual void UpdateHUDSimulation(Character character, float deltaTime, Camera cam) { }

        public virtual void UpdateHUDComponentSpecific(Character character, float deltaTime, Camera cam) { }

        public virtual void UpdateEditing(float deltaTime) { }

        public virtual void CreateEditingHUD(SerializableEntityEditor editor)
        {
        }
        /// <summary>
        /// Returns a collection of items that should be highlighted when this item is equipped
        /// </summary>
        public virtual IEnumerable<Item> GetEquippedItemHighlights(Character character) => Enumerable.Empty<Item>();

        /// <summary>
        /// Allows this item component to be added to the action list if it's currently equipped
        /// </summary>
        public virtual bool ShouldAllowEquippedInteraction(Character character) => false;

        private bool LoadElemProjSpecific(ContentXElement subElement)
        {
            switch (subElement.Name.ToString().ToLowerInvariant())
            {
                case "guiframe":
                    if (subElement.GetAttribute("rect") != null)
                    {
                        DebugConsole.ThrowError($"Error in item config \"{item.ConfigFilePath}\" - GUIFrame defined as rect, use RectTransform instead.",
                            contentPackage: subElement.ContentPackage);
                        break;
                    }
                    GuiFrameSource = subElement;
                    if (!ThreadManager.IsClientSimulationThread || (this is not ItemContainer && !CanDeferGuiFrame))
                    {
                        ReloadGuiFrame();
                    }
                    else if (this is not ItemContainer)
                    {
                        guiFrameDeferred = true;
                        QueueDeferredGui(EnsureDeferredGuiFrame);
                    }
                    break;
                case "hudoverlayanimated":
                    HUDOverlay = new SpriteSheet(subElement);
                    HUDOverlayAnimSpeed = subElement.GetAttributeFloat("animspeed", 1.0f);
                    break;
                case "hudoverlay":
                    HUDOverlay = new Sprite(subElement);
                    break;
                case "alternativelayout":
                    AlternativeLayout = GUILayoutSettings.Load(subElement);
                    break;
                case "itemsound":
                case "sound":
                    //TODO: this validation stuff should probably go somewhere else
                    string filePath = subElement.GetAttributeStringUnrestricted("file", "");

                    if (filePath.IsNullOrEmpty()) { filePath = subElement.GetAttributeStringUnrestricted("sound", ""); }

                    if (filePath.IsNullOrEmpty())
                    {
                        DebugConsole.ThrowError(
                            $"Error when instantiating item \"{item.Name}\" - sound with no file path set",
                            contentPackage: subElement.ContentPackage);
                        break;
                    }

                    ActionType type;
                    string typeStr = subElement.GetAttributeString("type", "");
                    try
                    {
                        type = (ActionType)Enum.Parse(typeof(ActionType), typeStr, true);
                    }
                    catch (Exception e)
                    {
                        DebugConsole.ThrowError($"Invalid sound type \"{typeStr}\" in item \"{item.Prefab.Identifier}\"!", e,
                            contentPackage: subElement.ContentPackage);
                        break;
                    }
                    
                    RoundSound sound = RoundSound.Load(subElement);
                    if (sound == null) { break; }
                    ItemSound itemSound = new ItemSound(sound, type, 
                        subElement.GetAttributeBool("loop", false),
                        subElement.GetAttributeBool("onlyinsamesub", false));

                    if (soundSelectionModes == null)
                    {
                        soundSelectionModes = new Dictionary<ActionType, SoundSelectionMode>();
                    }
                    if (!soundSelectionModes.ContainsKey(type) || soundSelectionModes[type] == SoundSelectionMode.Random)
                    {
                        soundSelectionModes[type] = subElement.GetAttributeEnum("selectionmode", SoundSelectionMode.Random);
                    }

                    if (!sounds.TryGetValue(itemSound.Type, out List<ItemSound> soundList))
                    {
                        soundList = new List<ItemSound>();
                        sounds.Add(itemSound.Type, soundList);
                        hasSoundsOfType[(int)itemSound.Type] = true;
                    }

                    soundList.Add(itemSound);
                    break;
                default:
                    return false; //unknown element
            }
            return true; //element processed
        }

        protected XElement GuiFrameSource;

        /// <summary>
        /// Set when the component was created on the simulation thread: the GUIFrame is parented to GUI.Canvas, which can only be done on the main thread.
        /// The frame is created later on the main thread, and until then GuiFrame is null.
        /// </summary>
        private volatile bool guiFrameDeferred;

        /// <summary>
        /// Components whose code uses the GUI fields without null checks outside of <see cref="InitializeGUI"/> cannot have their GUI built later,
        /// and return false to keep creating the frame immediately (which fails on the simulation thread, and is reported when the component is loaded).
        /// </summary>
        protected virtual bool CanDeferGuiFrame => true;


        private readonly Queue<Action> deferredGui = new Queue<Action>();
        private int deferredGuiPending;
        private volatile bool deferredGuiFailed;

        /// <summary>
        /// True while the deferred GUI creation has not finished on the main thread, or if it failed: GuiFrame can exist while its contents are
        /// missing, so HUD code must not touch the component's GUI fields.
        /// </summary>
        internal bool GuiPending => deferredGuiFailed || Volatile.Read(ref deferredGuiPending) > 0;

        private void QueueDeferredGui(Action action)
        {
            bool alreadyPending;
            lock (deferredGui)
            {
                alreadyPending = deferredGuiPending > 0;
                deferredGui.Enqueue(action);
                deferredGuiPending++;
            }
            if (ThreadManager.IsClientSimulationThread)
            {
                GameMain.RunWorldUI(RunDeferredGui);
            }
            else if (!alreadyPending)
            {
                RunDeferredGui();
            }
            // Otherwise a main thread request joins the queue of a drain that is already scheduled, and runs after the earlier entries.
        }

        /// <summary>
        /// Runs the queued GUI creation in the order it was requested, so that the frame always exists before the contents and
        /// a main thread request cannot overtake an earlier request from the simulation thread.
        /// </summary>
        private void RunDeferredGui()
        {
            while (true)
            {
                Action action;
                lock (deferredGui)
                {
                    if (!deferredGui.TryDequeue(out action)) { return; }
                }
                try
                {
                    if (!item.Removed) { action(); }
                }
                catch (Exception e)
                {
                    deferredGuiFailed = true;
                    DebugConsole.ThrowError($"Failed to create the GUI of the component \"{GetType().Name}\" in the item \"{item.Name}\". The HUD of the component is disabled.", e);
                }
                finally
                {
                    lock (deferredGui) { deferredGuiPending--; }
                }
            }
        }

        /// <summary>
        /// Runs this component's pending deferred GUI creation right away (main thread only). Used when another component's deferred GUI code depends on this component's GUI.
        /// </summary>
        internal void FlushDeferredGui() => RunDeferredGui();

        private void EnsureDeferredGuiFrame()
        {
            if (guiFrameDeferred && guiFrame == null && !guiRemoved && GuiFrameSource != null)
            {
                ReloadGuiFrame();
            }
        }

        /// <summary>
        /// Runs the code that builds the component's GUI inside GuiFrame. If the GuiFrame creation was deferred,
        /// this is also deferred to the main thread, after the frame has been created. On the simulation thread it is posted to the main thread.
        /// </summary>
        protected void InitializeGUI(Action createGui)
        {
            if (!guiFrameDeferred)
            {
                if (ThreadManager.IsClientSimulationThread)
                {
                    // GUI components can't be constructed on the simulation thread, the update queue keeps this in order with the other GUI updates of the step.
                    GUI.ScheduleUpdate(() =>
                    {
                        if (item.Removed || guiFrame == null) { return; }
                        try
                        {
                            createGui();
                        }
                        catch (Exception e)
                        {
                            deferredGuiFailed = true;
                            DebugConsole.ThrowError($"Failed to create the GUI of the component \"{GetType().Name}\" in the item \"{item.Name}\". The HUD of the component is disabled.", e);
                        }
                    });
                    return;
                }
                createGui();
                return;
            }
            QueueDeferredGui(() =>
            {
                EnsureDeferredGuiFrame();
                if (guiFrame != null) { createGui(); }
            });
        }

        private void RemoveComponentGuiFrame()
        {
            guiRemoved = true;
            GUIFrame frame = guiFrame;
            if (frame == null) { return; }
            if (ThreadManager.IsClientSimulationThread)
            {
                ThreadManager.Current?.TryPostToMainThread(DetachFrame);
            }
            else
            {
                DetachFrame();
            }

            void DetachFrame()
            {
                GUI.RemoveFromUpdateList(frame, true);
                frame.RectTransform.Parent = null;
                if (ReferenceEquals(guiFrame, frame)) { guiFrame = null; }
            }
        }

        protected void ReleaseGuiFrame()
        {
            if (guiFrame != null)
            {
                guiFrame.RectTransform.Parent = null;
            }
        }

        protected void ReloadGuiFrame()
        {
            if (guiFrame != null)
            {
                ReleaseGuiFrame();
            }
            Color? color = null;
            if (GuiFrameSource.Attribute("color") != null)
            {
                color = GuiFrameSource.GetAttributeColor("color", Color.White);
            }
            string style = GuiFrameSource.GetAttribute("style") == null ? null : GuiFrameSource.GetAttributeString("style", "");
            GuiFrame = new GUIFrame(RectTransform.Load(GuiFrameSource, GUI.Canvas, Anchor.Center), style, color);
            GuiFrame.RectTransform.ScreenSpaceOffset = GuiFrameOffset;

            TryCreateDragHandle();

            DefaultLayout = GUILayoutSettings.Load(GuiFrameSource);
            if (GuiFrame != null)
            {
                GuiFrame.RectTransform.ParentChanged += OnGUIParentChanged;
            }
            GameMain.Instance.ResolutionChanged += OnResolutionChangedPrivate;
        }

        protected void TryCreateDragHandle()
        {
            if (GuiFrame != null && GuiFrameSource.GetAttributeBool("draggable", true))
            {
                bool hideDragIcons = GuiFrameSource.GetAttributeBool("hidedragicons", false);

                guiFrameDragHandle = new GUIDragHandle(new RectTransform(Vector2.One, GuiFrame.RectTransform, Anchor.Center),
                    GuiFrame.RectTransform, style: null)
                {
                    Enabled = !LockGuiFramePosition,
                    DragArea = HUDLayoutSettings.ItemHUDArea
                };

                int iconHeight = GUIStyle.ItemFrameMargin.Y / 4;
                var dragIcon = new GUIImage(new RectTransform(new Point(GuiFrame.Rect.Width, iconHeight), guiFrameDragHandle.RectTransform, Anchor.TopCenter) { AbsoluteOffset = new Point(0, iconHeight / 2) },
                    style: "GUIDragIndicatorHorizontal");
                dragIcon.RectTransform.MinSize = new Point(0, iconHeight);

                guiFrameDragHandle.ValidatePosition = (RectTransform rectT) =>
                {
                    var activeHuds = Character.Controlled?.SelectedItem?.ActiveHUDs ?? item.ActiveHUDs;
                    foreach (ItemComponent ic in activeHuds)
                    {
                        if (ic == this || ic.GuiFrame == null || !ic.CanBeSelected) { continue; }
                        if (ic.GuiFrame.Rect.Width > GameMain.GraphicsWidth * 0.9f && ic.GuiFrame.Rect.Height > GameMain.GraphicsHeight * 0.9f) 
                        { 
                            //a full-screen GUIFrame (or at least close to one) - this component is doing something weird,
                            //an ItemContainer with no GUIFrame definition that positions itself in some other GUIFrame, some kind of an overlay?
                            // -> allow intersecting
                            continue; 
                        }
                        if (dragIcon.Rect.Intersects(ic.GuiFrame.Rect))
                        {
                            GuiFrame.ImmediateFlash();
                            return false;
                        }
                    }
                    foreach (ItemComponent ic in activeHuds)
                    {
                        //refresh slots to ensure they're rendered at the correct position
                        (ic as ItemContainer)?.Inventory.CreateSlots();
                    }
                    GuiFrameOffset = GuiFrame.RectTransform.ScreenSpaceOffset;
                    guiFrameUpdatePending = true;
                    return true;
                };

                int buttonHeight = (int)(GUIStyle.ItemFrameMargin.Y * 0.4f);
                var settingsIcon = new GUIButton(new RectTransform(new Point(buttonHeight), guiFrameDragHandle.RectTransform, Anchor.TopLeft) { AbsoluteOffset = new Point(buttonHeight / 4), MinSize = new Point(buttonHeight) },
                    style: "GUIButtonSettings")
                {
                    OnClicked = (btn, userdata) =>
                    {
                        GUIContextMenu.CreateContextMenu(
                            new ContextMenuOption("item.resetuiposition", isEnabled: true, onSelected: () =>
                            {
                                foreach (var ic in item.Components)
                                {
                                    if (ic.GuiFrame != null && ic.GuiFrameOffset != Point.Zero)
                                    {
                                        ic.GuiFrameOffset = Point.Zero;
                                        ic.guiFrameUpdatePending = true;
                                    }
                                }
                                if (Character.Controlled?.SelectedItem != null && item != Character.Controlled.SelectedItem)
                                {
                                    Character.Controlled.SelectedItem.ForceHUDLayoutUpdate(ignoreLocking: true);
                                }
                                else
                                {
                                    item.ForceHUDLayoutUpdate(ignoreLocking: true);
                                }
                            }),
                            new ContextMenuOption(TextManager.Get(LockGuiFramePosition ? "item.unlockuiposition" : "item.lockuiposition"), isEnabled: true, onSelected: () =>
                            {
                                //ensure the offset is set to where the frame is now
                                //(it may have been repositioned by the overlap prevention logic, which doesn't set this offset)
                                GuiFrameOffset = GuiFrame.RectTransform.ScreenSpaceOffset;
                                LockGuiFramePosition = !LockGuiFramePosition;
                                guiFrameDragHandle.Enabled = !LockGuiFramePosition;
                                if (SerializableProperties.TryGetValue(nameof(LockGuiFramePosition).ToIdentifier(), out var property))
                                {
                                    GameMain.Client?.CreateEntityEvent(Item, new Item.ChangePropertyEventData(property, this));
                                }
                            }));
                        return true;
                    }
                };

                if (hideDragIcons)
                {
                    dragIcon.Visible = false;
                    settingsIcon.Visible = false;
                }
            }
        }

        /// <summary>
        /// Overload this method and implement. The method is automatically called when the resolution changes.
        /// </summary>
        protected virtual void CreateGUI() { }

        /// <summary>
        /// Starts a coroutine that will read the correct state of the component from the NetBuffer when correctionTimer reaches zero.
        /// Useful in cases where we a client is constantly adjusting some value, and we don't want state updates from the server to interfere with it 
        /// (e.g. setting the value back to what a client just set it to, when the client has already modified the value further).
        /// </summary>
        protected void StartDelayedCorrection(IReadMessage buffer, float sendingTime, bool waitForMidRoundSync = false)
        {
            if (delayedCorrectionCoroutine != null) { CoroutineManager.StopCoroutines(delayedCorrectionCoroutine); }

            delayedCorrectionCoroutine = CoroutineManager.StartCoroutine(CoroutineThread.Simulation, DoDelayedCorrection(buffer, sendingTime, waitForMidRoundSync));
        }

        private IEnumerable<CoroutineStatus> DoDelayedCorrection(IReadMessage buffer, float sendingTime, bool waitForMidRoundSync)
        {
            while (GameMain.Client != null && 
                (correctionTimer > 0.0f || (waitForMidRoundSync && GameMain.Client.MidRoundSyncing)))
            {
                correctionTimer -= CoroutineManager.DeltaTime;
                yield return CoroutineStatus.Running;
            }

            if (item.Removed || GameMain.Client == null)
            {
                yield return CoroutineStatus.Success;
            }

            ((IServerSerializable)this).ClientEventRead(buffer, sendingTime);

            correctionTimer = 0.0f;
            delayedCorrectionCoroutine = null;

            yield return CoroutineStatus.Success;
        }

        /// <summary>
        /// Launches when the parent of the GuiFrame is changed.
        /// </summary>
        protected void OnGUIParentChanged(RectTransform newParent)
        {
            if (newParent == null)
            {
                // Make sure to unregister. It doesn't matter if we haven't ever registered to the event.
                GameMain.Instance.ResolutionChanged -= OnResolutionChangedPrivate;
            }
        }

        protected virtual void OnResolutionChanged() { }

        private void OnResolutionChangedPrivate()
        {
            if (RecreateGUIOnResolutionChange)
            {
                ReloadGuiFrame();
                CreateGUI();
            }
            OnResolutionChanged();
            item.ForceHUDLayoutUpdate(ignoreLocking: true);
            if (GuiFrame != null && GuiFrame.GetChild<GUIDragHandle>() is GUIDragHandle dragHandle)
            {
                dragHandle.DragArea = HUDLayoutSettings.ItemHUDArea;
            }
        }

        public virtual void OnPlayerSkillsChanged() { }

        public virtual void AddTooltipInfo(ref LocalizedString name, ref LocalizedString description) { }
    }
}
