using Barotrauma.Items.Components;
using Barotrauma.Lights;
using Barotrauma.Particles;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Barotrauma;

internal sealed class WorldRenderPoses
{
    private readonly Dictionary<PhysicsBody, BodyPose> bodies = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Submarine, SubmarinePose> submarines = new(ReferenceEqualityComparer.Instance);
    private readonly List<MapEntity> visibleEntities = new();
    internal MapRenderFrame Map { get; } = new();
    internal static MapRenderFrame CurrentMap => currentFrame?.Map;
    private readonly List<Character> characters = new();
    private readonly List<Hull> hulls = new();
    private readonly List<Gap> gaps = new();
    private readonly List<MapEntity> highlightedEntities = new();
    private readonly List<IDrawableComponent> lightMapComponents = new();
    private readonly List<ElectricalDischarger> electricalDischargers = new();
    private readonly List<ElectricalDischarger.Node> electricityNodes = new();
    private readonly Dictionary<ElectricalDischarger, ElectricalDischarger.RenderState> discharges = new();
    private readonly List<LightSource> lights = new();
    private readonly LevelObjectManager.SceneryFrame scenery = new();
    internal static LevelObjectManager.SceneryFrame Scenery => currentFrame?.scenery;
    internal void CaptureScenery(Level level, Rectangle view, float zoom) => scenery.Capture(level, view, zoom);
    private readonly HullLightFrame hullLights = new();
    internal sealed class LosFrame
    {
        internal readonly LosGeometryBatch Geometry = new();
        internal Vector2? TargetPosition;
        internal bool HasGeometry;
        internal long Revision;
    }
    private readonly LosFrame los = new();
    internal LosFrame CapturedLos => los;
    internal static LosFrame Los => currentFrame?.los;
    internal void CaptureLos(Rectangle view)
    {
        los.Revision++;
        var target = LightManager.ViewTarget;
        los.TargetPosition = target?.WorldPosition;
        los.HasGeometry = target != null && GameMain.LightManager.LosEnabled && GameMain.LightManager.LosMode != LosMode.None;
        if (los.HasGeometry)
        {
            using var scope = new DrawScope(this, 1.0f);
            LightManager.BuildLosGeometry(los.Geometry, target, view, allowPatchedMethods: false);
        }
    }
    internal static HullLightFrame HullLights => currentFrame?.hullLights;
    private readonly List<SpeechBubbleManager.Sample> speechBubbles = new();
    internal static IReadOnlyList<SpeechBubbleManager.Sample> SpeechBubbles => currentFrame?.speechBubbles;
    private readonly List<BackgroundCreature> backgroundCreatures = new();
    private readonly Dictionary<BackgroundCreature, BackgroundCreature.RenderState> backgroundCreatureStates = new();
    private readonly Dictionary<Character, CharacterRenderState> characterStates = new(ReferenceEqualityComparer.Instance);
    private readonly List<Character.MessageSample> characterMessages = new();
    private readonly List<Limb.Appearance> appearanceStorage = new();
    private readonly List<Ragdoll.DrawState> ragdollStorage = new();
    private readonly Dictionary<Ragdoll, Ragdoll.DrawState> ragdolls = new();
    internal static Ragdoll.DrawState GetRagdoll(Ragdoll ragdoll) => currentFrame?.ragdolls.GetValueOrDefault(ragdoll);
    private readonly Dictionary<Limb, Limb.Appearance> appearances = new();
    internal static Limb.Appearance GetAppearance(Limb limb) => currentFrame?.appearances.GetValueOrDefault(limb);
    private readonly List<AITarget.DebugSample> debugTargets = new();
    private readonly List<CharacterHUD.WorldInteractionIcon> interactionIcons = new();
    private readonly Dictionary<DeformableSprite, DeformableSprite.Deformation> deformations = new();
    private readonly Dictionary<Item, Item.HudState> itemHudStates = new();
    private readonly Dictionary<ItemComponent, object> componentHudStates = new();
    private readonly Dictionary<RemoteController, Item> remoteHudTargets = new();
    private readonly List<ItemComponent> hudComponents = new();
    private readonly List<Item> equippedHudItems = new();
    private readonly List<Item> brokenItems = new();
    private readonly List<(Order Order, float? FadeOutTime)> activeOrders = new();
    private readonly List<Character.ObjectiveEntity> objectiveEntities = new();
    private Item selectedHudItem;
    private Item secondaryHudItem;
    private Character controlledCharacter;
    private bool hasInteractionHud;
    private CrewManager.ReportAvailability crewReports;
    internal ParticleRenderFrame Particles { get; } = new();

    [ThreadStatic] private static WorldRenderPoses currentFrame;
    [ThreadStatic] private static float currentAlpha;
    [ThreadStatic] private static Camera currentCamera;

    internal readonly record struct BodyPose(Submarine Submarine, Vector2 PreviousPosition, Vector2 Position,
        Vector2 PositionError, float PreviousRotation, float Rotation, float RotationError);

    private readonly record struct SubmarinePose(Vector2 PreviousPosition, Vector2 Position);

    private readonly record struct CharacterRenderState(bool IsVisible, bool DrawLast, bool Deformed, float SpaceHerpesStrength,
        PhysicsBody Anchor, int MessageStart, int MessageCount, bool Enabled, bool OnlySevered);

    internal void Capture()
    {
        appearances.Clear();
        ragdolls.Clear();
        submarines.Clear();
        bodies.Clear();
        visibleEntities.Clear();
        visibleEntities.AddRange(Submarine.SimulationVisibleEntities ?? MapEntity.MapEntityList);
        Map.Capture(visibleEntities);
        characters.Clear();
        characters.AddRange(Character.CharacterList);
        controlledCharacter = Character.Controlled;
        hulls.Clear();
        hulls.AddRange(Hull.HullList);
        hullLights.Capture();
        gaps.Clear();
        gaps.AddRange(Gap.GapList);
        highlightedEntities.Clear();
        highlightedEntities.AddRange(MapEntity.HighlightedEntities);
        lightMapComponents.Clear();
        lightMapComponents.AddRange(ItemComponent.DrawInLightMap);
        electricalDischargers.Clear();
        electricalDischargers.AddRange(ElectricalDischarger.List);
        electricityNodes.Clear();
        discharges.Clear();
        foreach (var discharger in electricalDischargers)
        {
            discharges[discharger] = discharger.CaptureElectricity(electricityNodes);
        }
        characterStates.Clear();
        characterMessages.Clear();
        debugTargets.Clear();
        if (GameMain.DebugDraw && AITarget.ShowAITargets)
        {
            foreach (var entity in MapEntity.MapEntityList)
            {
                if (entity.AiTarget is { } target) { debugTargets.Add(target.CaptureDebugSample()); }
            }
            foreach (var character in characters)
            {
                if (character.AiTarget is { } target) { debugTargets.Add(target.CaptureDebugSample()); }
            }
        }
        SpeechBubbleManager.Capture(speechBubbles);

        foreach (Submarine submarine in Submarine.Loaded)
        {
            CaptureSubmarine(submarine);
        }
        foreach (PhysicsBody body in PhysicsBody.ActiveBodyList)
        {
            CaptureBody(body);
        }
        foreach (MapEntity entity in visibleEntities)
        {
            if (entity is Item { body: { Enabled: true } body })
            {
                CaptureBody(body);
            }
        }
        foreach (Character character in characters)
        {
            CaptureBody(character.AnimController.Collider);
            foreach (Limb limb in character.AnimController.Limbs)
            {
                CaptureBody(limb.body);
            }
        }
    }

    internal void CaptureLights(IEnumerable<LightSource> sources)
    {
        lights.Clear();
        lights.AddRange(sources);
        foreach (LightSource light in lights)
        {
            if (light.Enabled) { CaptureBody(light.ParentBody); }
        }
    }

    private void CaptureBody(PhysicsBody body)
    {
        if (body == null) { return; }
        ref BodyPose pose = ref CollectionsMarshal.GetValueRefOrAddDefault(bodies, body, out bool alreadyCaptured);
        if (alreadyCaptured) { return; }
        pose = body.CaptureRenderPose();
        if (pose.Submarine != null && !submarines.ContainsKey(pose.Submarine))
        {
            CaptureSubmarine(pose.Submarine);
        }
    }

    internal static IReadOnlyList<MapEntity> VisibleEntities => currentFrame?.visibleEntities;
    internal static bool HasFrame => currentFrame != null;
    internal static ParticleRenderFrame RenderParticles => currentFrame?.Particles;
    internal static float InterpolationAlpha => currentAlpha;
    internal static IReadOnlyList<BackgroundCreature> BackgroundCreatures => currentFrame?.backgroundCreatures;

    private readonly DeformableSprite.FrameDeformations backgroundDeformations = new();

    internal void CaptureBackgroundCreatures(BackgroundCreatureManager manager)
    {
        backgroundCreatures.Clear();
        backgroundCreatureStates.Clear();
        backgroundDeformations.BeginCapture();
        if (manager == null) { return; }

        backgroundCreatures.AddRange(manager.VisibleCreatures);
        foreach (BackgroundCreature creature in backgroundCreatures)
        {
            backgroundCreatureStates[creature] = creature.CaptureRenderState(backgroundDeformations);
        }
    }

    internal static bool TryGetBackgroundCreature(BackgroundCreature creature, out BackgroundCreature.RenderState state)
    {
        state = default;
        if (currentFrame == null || !currentFrame.backgroundCreatureStates.TryGetValue(creature, out var snapshot))
        {
            return false;
        }
        state = snapshot with { Position = Vector2.Lerp(snapshot.PreviousPosition, snapshot.Position, currentAlpha) };
        return true;
    }
    internal static Character RenderControlledCharacter =>
        currentFrame != null ? currentFrame.controlledCharacter : Character.Controlled;
    internal static IReadOnlyList<Character> RenderCharacters => currentFrame?.characters ?? Character.CharacterList;
    internal static IReadOnlyList<Hull> RenderHulls => currentFrame?.hulls ?? Hull.HullList;
    internal static IReadOnlyList<Gap> RenderGaps => currentFrame?.gaps ?? Gap.GapList;
    internal static IReadOnlyList<LightSource> RenderLights => currentFrame?.lights;
    internal static IEnumerable<MapEntity> HighlightedEntities =>
        (IEnumerable<MapEntity>)currentFrame?.highlightedEntities ?? MapEntity.HighlightedEntities;
    internal static IReadOnlyCollection<IDrawableComponent> LightMapComponents =>
        (IReadOnlyCollection<IDrawableComponent>)currentFrame?.lightMapComponents ?? ItemComponent.DrawInLightMap;
    internal static IEnumerable<ElectricalDischarger> ElectricalDischargers =>
        (IEnumerable<ElectricalDischarger>)currentFrame?.electricalDischargers ?? ElectricalDischarger.List;

    internal static ReadOnlySpan<ElectricalDischarger.Node> GetElectricity(ElectricalDischarger source,
        out ElectricalDischarger.RenderState state)
    {
        if (!currentFrame.discharges.TryGetValue(source, out state)) { return default; }
        return CollectionsMarshal.AsSpan(currentFrame.electricityNodes).Slice(state.Start, state.Count);
    }

    internal static IEnumerable<CharacterHUD.WorldInteractionIcon> InteractionIcons =>
        currentFrame?.hasInteractionHud == true ? currentFrame.interactionIcons : null;

    internal static IReadOnlyList<(Order Order, float? FadeOutTime)> ActiveOrders =>
        currentFrame?.hasInteractionHud == true ? currentFrame.activeOrders : null;

    internal static IReadOnlyList<Character.ObjectiveEntity> ObjectiveEntities =>
        currentFrame?.hasInteractionHud == true ? currentFrame.objectiveEntities : null;

    internal static IReadOnlyList<Item> BrokenItems =>
        currentFrame?.hasInteractionHud == true ? currentFrame.brokenItems : null;

    internal static CrewManager.ReportAvailability? CrewReports =>
        currentFrame?.hasInteractionHud == true ? currentFrame.crewReports : null;

    internal void CaptureInteractionHud(bool separateSimulation)
    {
        interactionIcons.Clear();
        equippedHudItems.Clear();
        itemHudStates.Clear();
        componentHudStates.Clear();
        remoteHudTargets.Clear();
        brokenItems.Clear();
        activeOrders.Clear();
        objectiveEntities.Clear();
        selectedHudItem = null;
        secondaryHudItem = null;
        crewReports = default;
        hasInteractionHud = separateSimulation;
        if (!separateSimulation || controlledCharacter is not { } controlled) { return; }
        crewReports = CrewManager.CaptureReportAvailability(controlled, characters);
        brokenItems.AddRange(CharacterHUD.BrokenItems);

        if (controlled.SelectedItem is { } item && controlled.CanInteractWith(item))
        {
            selectedHudItem = item;
        }
        if (controlled.SelectedSecondaryItem is { } secondary && controlled.CanInteractWith(secondary))
        {
            secondaryHudItem = secondary;
        }
        if (controlled.Inventory is { } inventory)
        {
            foreach (Item equipped in inventory.AllItems)
            {
                if (controlled.HasEquippedItem(equipped)) { equippedHudItems.Add(equipped); }
            }
        }
        CaptureItemHud(selectedHudItem);
        foreach (Item equipped in equippedHudItems) { CaptureItemHud(equipped); }

        if (GameMain.GameSession?.CrewManager is { } crew)
        {
            foreach (CrewManager.ActiveOrder active in crew.ActiveOrders)
            {
                activeOrders.Add((active.Order, active.FadeOutTime));
            }
        }
        objectiveEntities.AddRange(controlled.ActiveObjectiveEntities);

        interactionIcons.AddRange(CharacterHUD.CollectWorldInteractionIcons(controlled));
        foreach (var icon in interactionIcons)
        {
            if (icon.Target is Item { body: { Enabled: true } body })
            {
                CaptureBody(body);
            }
        }

        void CaptureItemHud(Item item)
        {
            if (item == null || itemHudStates.ContainsKey(item)) { return; }
            item.CollectHUDComponents(controlled, hudComponents);
            ItemComponent[] components = hudComponents.ToArray();
            itemHudStates.Add(item, new Item.HudState(components, item.FindOtherHudUser(controlled)));
            foreach (ItemComponent component in components)
            {
                if (!componentHudStates.ContainsKey(component) && component.CaptureHUDPresentation(controlled) is { } state)
                {
                    componentHudStates.Add(component, state);
                }
                if (component is not RemoteController remote || remote.HudTarget is not { } target) { continue; }
                remoteHudTargets[remote] = target;
                CaptureItemHud(target);
            }
        }
    }

    internal static T GetComponentHudState<T>(ItemComponent component) where T : class =>
        currentFrame?.componentHudStates.GetValueOrDefault(component) as T;

    internal static bool TryGetHudState(Item item, out Item.HudState state) =>
        currentFrame.itemHudStates.TryGetValue(item, out state);

    internal static bool IsSelectedHudItem(Item item, Character character) =>
        HasSimulationSnapshot ? currentFrame.selectedHudItem == item : character.SelectedItem == item;

    internal static Item GetRemoteHudTarget(RemoteController remote) =>
        HasSimulationSnapshot ? currentFrame.remoteHudTargets.GetValueOrDefault(remote) : remote.HudTarget;

    internal static bool TryGetItemHud(Character character, out Item item, out Item secondary, out IReadOnlyList<Item> equipped)
    {
        if (currentFrame?.hasInteractionHud == true && ReferenceEquals(currentFrame.controlledCharacter, character))
        {
            item = currentFrame.selectedHudItem;
            secondary = currentFrame.secondaryHudItem;
            equipped = currentFrame.equippedHudItems;
            return true;
        }

        item = secondary = null;
        equipped = null;
        return false;
    }

    internal static Camera Camera => currentCamera;

    internal IReadOnlyList<Character> Characters => characters;
    internal IReadOnlyList<AITarget.DebugSample> DebugTargets => debugTargets;

    internal static bool HasSimulationSnapshot => currentFrame?.hasInteractionHud == true;

    internal static DeformableSprite.Deformation GetDeformation(DeformableSprite sprite) =>
        currentFrame != null && currentFrame.deformations.TryGetValue(sprite, out var deformation) ? deformation : null;

    internal void CaptureDeformations()
    {
        deformations.Clear();
        if (!hasInteractionHud) { return; }
        foreach (Character character in characters)
        {
            if (!character.IsVisible) { continue; }
            foreach (Limb limb in character.AnimController.Limbs)
            {
                limb.CaptureDeformations(deformations);
            }
        }
    }

    internal void CaptureCharacterVisuals()
    {
        int count = 0;
        foreach (Character character in characters)
        {
            bool visible = character.IsVisible;
            float spaceHerpesStrength = visible && character.Enabled
                ? ReadSpaceHerpesStrength(character)
                : 0.0f;
            bool deformed = false;
            if (visible)
            {
                int index = ragdolls.Count;
                if (index == ragdollStorage.Count) { ragdollStorage.Add(new()); }
                var ragdoll = character.AnimController;
                var drawState = ragdollStorage[index];
                drawState.Capture(ragdoll);
                ragdolls.Add(ragdoll, drawState);
                foreach (var limb in character.AnimController.Limbs)
                {
                    if (count == appearanceStorage.Count) { appearanceStorage.Add(new()); }
                    var appearance = appearanceStorage[count++];
                    appearance.Capture(limb);
                    appearances[limb] = appearance;
                    deformed |= appearance.Deformed != null;
                }
            }
            int start = characterMessages.Count;
            character.CaptureGUIMessages(characterMessages);
            characterStates[character] = new CharacterRenderState(visible, visible && character.Params.DrawLast,
                deformed, spaceHerpesStrength, character.AnimController.MainLimb?.body, start, characterMessages.Count - start,
                character.Enabled, character.InvisibleTimer > 0);
        }
        if (count < appearanceStorage.Count) { appearanceStorage.RemoveRange(count, appearanceStorage.Count - count); }
        if (ragdolls.Count < ragdollStorage.Count) { ragdollStorage.RemoveRange(ragdolls.Count, ragdollStorage.Count - ragdolls.Count); }
    }

    internal bool DrawCharacterInPass(Character character, bool deformed, bool firstPass) =>
        characterStates.TryGetValue(character, out var state) && state.IsVisible &&
        state.DrawLast != firstPass && state.Deformed == deformed;

    internal static bool CanDrawCharacter(Character character, out bool onlySevered)
    {
        var state = currentFrame.characterStates.GetValueOrDefault(character);
        onlySevered = state.OnlySevered;
        return state.Enabled;
    }

    internal static ReadOnlySpan<Character.MessageSample> GetCharacterMessages(Character character, out Vector2 anchor)
    {
        var state = currentFrame.characterStates.GetValueOrDefault(character);
        anchor = Vector2.Zero;
        if (state.MessageCount == 0) { return default; }
        if (state.Anchor != null) { TryBodyPosition(state.Anchor, out anchor); }
        return CollectionsMarshal.AsSpan(currentFrame.characterMessages).Slice(state.MessageStart, state.MessageCount);
    }

    internal static bool TryCharacterVisibility(Character character, out bool visible)
    {
        if (currentFrame != null && currentFrame.characterStates.TryGetValue(character, out var state))
        {
            visible = state.IsVisible;
            return true;
        }
        visible = default;
        return false;
    }

    internal static float GetSpaceHerpesStrength(Character character)
    {
        if (currentFrame != null)
        {
            return currentFrame.characterStates.GetValueOrDefault(character).SpaceHerpesStrength;
        }

        // The live state belongs to the drawing thread only in single-threaded paths.
        return GameMain.HasGameplaySimulation ? 0.0f : ReadSpaceHerpesStrength(character);
    }

    private static float ReadSpaceHerpesStrength(Character character) =>
        character.CharacterHealth?.GetAfflictionStrengthByType(AfflictionPrefab.SpaceHerpesType) ?? 0.0f;

    private void CaptureSubmarine(Submarine submarine) =>
        submarines[submarine] = new SubmarinePose(submarine.PreviousDrawPosition, submarine.Position);

    internal static bool HasBody(PhysicsBody body) => currentFrame?.bodies.ContainsKey(body) == true;

    internal static bool TryBodyPosition(PhysicsBody body, out Vector2 position)
    {
        if (TryGetBody(body, out BodyPose pose))
        {
            position = ProjectPosition(pose);
            return true;
        }
        position = default;
        return false;
    }

    internal static bool TryBodyRotation(PhysicsBody body, out float rotation)
    {
        if (TryGetBody(body, out BodyPose pose))
        {
            rotation = ProjectRotation(pose);
            return true;
        }
        rotation = default;
        return false;
    }

    internal static bool TryBodyTransform(PhysicsBody body, out Vector2 position, out float rotation)
    {
        if (TryGetBody(body, out BodyPose pose))
        {
            position = ProjectPosition(pose);
            rotation = ProjectRotation(pose);
            return true;
        }
        position = default;
        rotation = default;
        return false;
    }

    internal static bool TrySubmarinePosition(Submarine submarine, out Vector2 position)
    {
        if (currentFrame != null && currentFrame.submarines.TryGetValue(submarine, out SubmarinePose pose))
        {
            position = Interpolate(pose.PreviousPosition, pose.Position);
            return true;
        }
        position = default;
        return false;
    }

    private static bool TryGetBody(PhysicsBody body, out BodyPose pose)
    {
        pose = default;
        return currentFrame != null && currentFrame.bodies.TryGetValue(body, out pose);
    }

    private static Vector2 Interpolate(Vector2 previous, Vector2 current) =>
        current * currentAlpha + previous * (1.0f - currentAlpha);

    private static Vector2 ProjectPosition(BodyPose pose)
    {
        Vector2 position = ConvertUnits.ToDisplayUnits(Interpolate(pose.PreviousPosition, pose.Position) + pose.PositionError);
        if (pose.Submarine != null && TrySubmarinePosition(pose.Submarine, out Vector2 submarinePosition))
        {
            position += submarinePosition;
        }
        return position;
    }

    private static float ProjectRotation(BodyPose pose) =>
        Timing.InterpolateRotationAt(pose.PreviousRotation, pose.Rotation, currentAlpha) + pose.RotationError;

    internal readonly ref struct DrawScope
    {
        private readonly WorldRenderPoses previousFrame;
        private readonly float previousAlpha;
        private readonly Camera previousCamera;

        internal DrawScope(WorldRenderPoses poses, float alpha, Camera camera = null)
        {
            previousFrame = currentFrame;
            previousAlpha = currentAlpha;
            previousCamera = currentCamera;
            currentFrame = poses;
            currentAlpha = alpha;
            currentCamera = camera;
        }

        public void Dispose()
        {
            currentFrame = previousFrame;
            currentAlpha = previousAlpha;
            currentCamera = previousCamera;
        }
    }
}
