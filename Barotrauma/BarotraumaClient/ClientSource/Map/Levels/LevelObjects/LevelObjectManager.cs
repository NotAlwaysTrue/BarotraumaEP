using Barotrauma.Extensions;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Barotrauma
{
    public interface ILevelRenderableObject
    {
        public Vector3 Position { get; }
    }

    public partial class LevelObjectManager
    {

        // Pre-initialized to the max size, so that we don't have to resize the lists at runtime. TODO: Could the capacity (of some collections?) be lower?
        private readonly List<ILevelRenderableObject> visibleObjectsBack = new List<ILevelRenderableObject>(MaxVisibleObjects);
        private readonly List<ILevelRenderableObject> visibleObjectsMid = new List<ILevelRenderableObject>(MaxVisibleObjects);
        private readonly List<ILevelRenderableObject> visibleObjectsFront = new List<ILevelRenderableObject>(MaxVisibleObjects);
        private readonly HashSet<ILevelRenderableObject> allVisibleObjects = new HashSet<ILevelRenderableObject>(MaxVisibleObjects);
        private LevelObject[] visibleLevelObjects = Array.Empty<LevelObject>();
        private ILevelRenderableObject[] publishedVisibleObjects = Array.Empty<ILevelRenderableObject>();

        private double NextRefreshTime;

        //Maximum number of visible objects drawn at once. Should be large enough to not have an effect during normal gameplay, 
        //but small enough to prevent wrecking performance when zooming out very far
        const int MaxVisibleObjects = 600;

        private Rectangle currentGridIndices;

        public bool ForceRefreshVisibleObjects;

        partial void RemoveProjSpecific()
        {
            visibleObjectsBack.Clear();
            visibleObjectsMid.Clear();
            visibleObjectsFront.Clear();
            Volatile.Write(ref visibleLevelObjects, Array.Empty<LevelObject>());
            Volatile.Write(ref publishedVisibleObjects, Array.Empty<ILevelRenderableObject>());
        }

        partial void UpdateProjSpecific(float deltaTime, Camera cam)
        {
            if (ThreadManager.IsClientSimulationThread)
            {
                foreach (LevelObject obj in Volatile.Read(ref visibleLevelObjects)) { obj.Update(deltaTime, cam); }
                return;
            }
            foreach (ILevelRenderableObject obj in visibleObjectsBack)
            {
                if (obj is LevelObject levelObj)
                {
                    levelObj.Update(deltaTime, cam);
                }
            }
            foreach (ILevelRenderableObject obj in visibleObjectsMid)
            {
                if (obj is LevelObject levelObj)
                {
                    levelObj.Update(deltaTime, cam);
                }
            }
            foreach (ILevelRenderableObject obj in visibleObjectsFront)
            {
                if (obj is LevelObject levelObj)
                {
                    levelObj.Update(deltaTime, cam);
                }
            }
        }
        
        /// <summary>
        /// Returns all visible objects, but not in order, because internally uses a HashSet.
        /// </summary>
        public IEnumerable<ILevelRenderableObject> GetAllVisibleObjects()
        {
            if (ThreadManager.IsClientSimulationThread) { return Volatile.Read(ref visibleLevelObjects); }
            if (GameMain.HasGameplaySimulation) { return Volatile.Read(ref publishedVisibleObjects); }
            allVisibleObjects.Clear();
            foreach (ILevelRenderableObject obj in visibleObjectsBack)
            {
                allVisibleObjects.Add(obj);
            }
            foreach (ILevelRenderableObject obj in visibleObjectsMid)
            {
                allVisibleObjects.Add(obj);
            }
            foreach (ILevelRenderableObject obj in visibleObjectsFront)
            {
                allVisibleObjects.Add(obj);
            }
            return allVisibleObjects;
        }

        /// <summary>
        /// Checks which level objects are in camera view and adds them to the visibleObjects lists
        /// </summary>
        private void RefreshVisibleObjects(Rectangle currentIndices, BackgroundCreatureManager backgroundCreatureManager, float zoom)
        {
            visibleObjectsBack.Clear();
            visibleObjectsMid.Clear();
            visibleObjectsFront.Clear();

            float minSizeToDraw = MathHelper.Lerp(10.0f, 5.0f, Math.Min(zoom * 20.0f, 1.0f));

            //start from the grid cell at the center of the view
            //(if objects needs to be culled, better to cull at the edges of the view)
            int midIndexX = (currentIndices.X + currentIndices.Width) / 2;
            int midIndexY = (currentIndices.Y + currentIndices.Height) / 2;
            CheckIndex(midIndexX, midIndexY);

            for (int x = currentIndices.X; x <= currentIndices.Width; x++)
            {
                for (int y = currentIndices.Y; y <= currentIndices.Height; y++)
                {
                    if (x != midIndexX || y != midIndexY) { CheckIndex(x, y); }
                }
            }

            void CheckIndex(int x, int y)
            {
                if (objectGrid[x, y] == null) { return; }
                foreach (LevelObject obj in objectGrid[x, y])
                {
                    if (!obj.CanBeVisible) { continue; }
                    if (obj.Prefab.HideWhenBroken && obj.Health <= 0.0f) { continue; }

                    if (zoom < 0.05f)
                    {
                        //hide if the sprite is very small when zoomed this far out
                        if ((obj.Sprite != null && Math.Min(obj.Sprite.size.X * zoom, obj.Sprite.size.Y * zoom) < 5.0f) ||
                            (obj.ActivePrefab?.DeformableSprite != null && Math.Min(obj.ActivePrefab.DeformableSprite.Sprite.size.X * zoom, obj.ActivePrefab.DeformableSprite.Sprite.size.Y * zoom) < minSizeToDraw))
                        {
                            continue;
                        }

                        float zCutoff = MathHelper.Lerp(5000.0f, 500.0f, (0.05f - zoom) * 20.0f);
                        if (obj.Position.Z > zCutoff)
                        {
                            continue;
                        }
                    }

                    var objectList =
                        obj.Position.Z >= 0 ?
                            visibleObjectsBack :
                            (obj.Position.Z < -1 ? visibleObjectsFront : visibleObjectsMid);
                    if (objectList.Count >= MaxVisibleObjects) { continue; }

                    int drawOrderIndex = 0;
                    for (int i = 0; i < objectList.Count; i++)
                    {
                        if (objectList[i] == obj)
                        {
                            drawOrderIndex = -1;
                            break;
                        }

                        if (objectList[i].Position.Z > obj.Position.Z)
                        {
                            break;
                        }
                        else
                        {
                            drawOrderIndex = i + 1;
                            if (drawOrderIndex >= MaxVisibleObjects) { break; }
                        }
                    }

                    if (drawOrderIndex >= 0 && drawOrderIndex < MaxVisibleObjects)
                    {
                        objectList.Insert(drawOrderIndex, obj);
                    }
                }
            }

            foreach (var backgroundCreature in backgroundCreatureManager.VisibleCreatures)
            {
                int drawOrderIndex = 0;
                for (int i = 0; i < visibleObjectsBack.Count; i++)
                {
                    if (visibleObjectsBack[i].Position.Z > backgroundCreature.Position.Z)
                    {
                        break;
                    }
                    else
                    {
                        drawOrderIndex = i + 1;
                        if (drawOrderIndex >= MaxVisibleObjects) { break; }
                    }
                }
                if (drawOrderIndex >= 0 && drawOrderIndex < MaxVisibleObjects)
                {
                    visibleObjectsBack.Insert(drawOrderIndex, backgroundCreature);
                }
            }

            //object grid is sorted in an ascending order
            //(so we prefer the objects in the foreground instead of ones in the background if some need to be culled)
            //rendering needs to be done in a descending order though to get the background objects to be drawn first -> reverse the lists
            visibleObjectsBack.Reverse();
            visibleObjectsMid.Reverse();
            visibleObjectsFront.Reverse();
            var visible = visibleObjectsBack.Concat(visibleObjectsMid).Concat(visibleObjectsFront).Distinct().ToArray();
            Volatile.Write(ref publishedVisibleObjects, visible);
            Volatile.Write(ref visibleLevelObjects, visible.OfType<LevelObject>().ToArray());

            currentGridIndices = currentIndices;
        }

        /// <summary>
        /// Draw the objects behind the level walls
        /// </summary>
        public void DrawObjectsBack(SpriteBatch spriteBatch, BackgroundCreatureManager backgroundCreatureManager, Camera cam)
        {
            DrawObjects(spriteBatch, cam, backgroundCreatureManager, visibleObjectsBack);
        }

        /// <summary>
        /// Draw the objects in front of the level walls, but behind characters
        /// </summary>
        public void DrawObjectsMid(SpriteBatch spriteBatch, BackgroundCreatureManager backgroundCreatureManager, Camera cam)
        {
            DrawObjects(spriteBatch, cam, backgroundCreatureManager, visibleObjectsMid);
        }

        /// <summary>
        /// Draw the objects in front of the level walls and characters
        /// </summary>
        public void DrawObjectsFront(SpriteBatch spriteBatch, BackgroundCreatureManager backgroundCreatureManager, Camera cam)
        {
            DrawObjects(spriteBatch, cam, backgroundCreatureManager, visibleObjectsFront);
        }

        internal bool RefreshForView(Rectangle view, float zoom, BackgroundCreatureManager backgroundCreatureManager)
        {
            Rectangle indices = Rectangle.Empty;
            indices.X = (int)Math.Floor(view.X / (float)GridSize);
            if (indices.X >= objectGrid.GetLength(0)) { return false; }
            indices.Y = (int)Math.Floor((view.Y - view.Height - Level.Loaded.BottomPos) / (float)GridSize);
            if (indices.Y >= objectGrid.GetLength(1)) { return false; }

            indices.Width = (int)Math.Floor(view.Right / (float)GridSize) + 1;
            if (indices.Width < 0) { return false; }
            indices.Height = (int)Math.Floor((view.Y - Level.Loaded.BottomPos) / (float)GridSize) + 1;
            if (indices.Height < 0) { return false; }

            indices.X = Math.Max(indices.X, 0);
            indices.Y = Math.Max(indices.Y, 0);
            indices.Width = Math.Min(indices.Width, objectGrid.GetLength(0) - 1);
            indices.Height = Math.Min(indices.Height, objectGrid.GetLength(1) - 1);

            if (ForceRefreshVisibleObjects || (currentGridIndices != indices && Timing.TotalTime > NextRefreshTime))
            {
                RefreshVisibleObjects(indices, backgroundCreatureManager, zoom);
                ForceRefreshVisibleObjects = false;
                if (zoom < 0.1f)
                {
                    //when zoomed very far out, refresh a little less often
                    NextRefreshTime = Timing.TotalTime + MathHelper.Lerp(1.0f, 0.0f, zoom * 10.0f);
                }
            }
            return true;
        }

        internal sealed class SceneryFrame
        {
            internal readonly List<LevelRenderer.WallSample> Walls = new();
            internal Color Flash, BackgroundColor, Ambient;
            internal Vector2 WaterOffset;
            internal LevelGenerationParams.BackdropFrame Backdrop;
            internal int LevelHeight;
            internal readonly List<ILevelRenderableObject> Back = new(), Mid = new(), Front = new();
            internal readonly Dictionary<LevelObject, Visual> Visuals = new();
            private readonly DeformableSprite.FrameDeformations deformations = new();

            internal void Capture(Level level, Rectangle view, float zoom)
            {
                LevelRenderer.CaptureVisibleWalls(level, view, Walls);
                Flash = level?.Renderer?.FlashColor ?? Color.TransparentBlack;
                WaterOffset = level?.Renderer?.WaterOffset ?? Vector2.Zero;
                Backdrop = level?.GenerationParams.CaptureBackdrop() ?? default;
                BackgroundColor = level?.BackgroundColor ?? Color.Black;
                Ambient = level?.GenerationParams.AmbientLightColor ?? Color.Black;
                LevelHeight = level?.Size.Y ?? 0;
                Back.Clear();
                Mid.Clear();
                Front.Clear();
                Visuals.Clear();
                deformations.BeginCapture();
                if (level?.LevelObjectManager is not { } manager || level.BackgroundCreatureManager == null ||
                    !manager.RefreshForView(view, zoom, level.BackgroundCreatureManager)) { return; }
                CaptureLayer(manager.visibleObjectsBack, Back);
                CaptureLayer(manager.visibleObjectsMid, Mid);
                CaptureLayer(manager.visibleObjectsFront, Front);

                void CaptureLayer(List<ILevelRenderableObject> source, List<ILevelRenderableObject> destination)
                {
                    destination.AddRange(source);
                    foreach (var entry in source)
                    {
                        if (entry is LevelObject obj) { Visuals[obj] = Visual.Capture(obj, level.BackgroundTextureColor, deformations); }
                    }
                }
            }
        }

        internal readonly record struct Visual(Vector3 Position, Sprite Sprite, DeformableSprite Deformable,
            float Rotation, Vector2 Scale, Vector2[,] Deformation, DeformableSprite.Deformation CapturedDeformation,
            Color Color, Color DeformedColor)
        {
            internal static Visual Capture(LevelObject obj, Color background, DeformableSprite.FrameDeformations deformations = null)
            {
                Color color = obj.Prefab.SpriteColor;
                var faded = color.Multiply(background);
                var deformation = obj.CurrentSpriteDeformation;
                return new(obj.Position, obj.Sprite, obj.ActivePrefab.DeformableSprite, obj.CurrentRotation,
                    obj.CurrentScale, deformations == null ? deformation : null, deformations?.Capture(deformation),
                    Color.Lerp(color, faded, obj.Position.Z / obj.Prefab.FadeOutDepth),
                    Color.Lerp(color, faded, obj.Position.Z / 5000.0f));
            }
        }

        private void DrawObjects(SpriteBatch spriteBatch, Camera cam, BackgroundCreatureManager backgroundCreatureManager, List<ILevelRenderableObject> objectList)
        {
            var scenery = WorldRenderPoses.Scenery;
            if (scenery != null)
            {
                objectList = objectList == visibleObjectsBack ? scenery.Back : objectList == visibleObjectsMid ? scenery.Mid : scenery.Front;
            }
            else if (!RefreshForView(cam.WorldView, cam.Zoom, backgroundCreatureManager)) { return; }
            float z = 0.0f;

            bool prevObjectHasDeformableSprite = false;
            foreach (ILevelRenderableObject obj2 in objectList)
            {              
                bool hasDeformableSprite = false;
                if (obj2 is LevelObject levelObject)
                {
                    var visual = scenery != null ? scenery.Visuals[levelObject] : Visual.Capture(levelObject, Level.Loaded.BackgroundTextureColor);
                    Vector2 pos = new Vector2(visual.Position.X, visual.Position.Y);
                    Vector2 parallax = (pos - cam.WorldViewCenter).FlipY() * visual.Position.Z * ParallaxStrength;
                    DeformableSprite deformable = visual.Deformable;
                    hasDeformableSprite = deformable != null;
                    if (hasDeformableSprite != prevObjectHasDeformableSprite)
                    {
                        spriteBatch.End();
                        spriteBatch.Begin(SpriteSortMode.Deferred,
                            BlendState.NonPremultiplied,
                            SamplerState.LinearWrap, DepthStencilState.DepthRead,
                            transformMatrix: cam.Transform);
                    }

                    Sprite activeSprite = visual.Sprite;
                    activeSprite?.Draw(
                        spriteBatch,
                        pos.FlipY() - parallax, visual.Color,
                        activeSprite.Origin,
                        visual.Rotation,
                        visual.Scale,
                        SpriteEffects.None,
                        z);

                    if (deformable != null)
                    {
                        var position = new Vector3(pos - parallax, z * 10.0f);
                        if (scenery != null)
                        {
                            deformable.DrawCaptured(cam, position, deformable.Origin, visual.Rotation,
                                visual.Scale, visual.DeformedColor, visual.CapturedDeformation);
                        }
                        else
                        {
                            if (visual.Deformation is { } deformation) { deformable.Deform(deformation); }
                            else { deformable.Reset(); }
                            deformable.Draw(cam, position, deformable.Origin, visual.Rotation, visual.Scale,
                                visual.DeformedColor);
                        }
                    }
                    prevObjectHasDeformableSprite = hasDeformableSprite;

                    if (GameMain.DebugDraw)
                    {
                        GUI.DrawRectangle(spriteBatch, new Vector2(levelObject.Position.X, -levelObject.Position.Y), new Vector2(10.0f, 10.0f), GUIStyle.Red, true);

                        if (levelObject.Triggers == null) { continue; }
                        foreach (LevelTrigger trigger in levelObject.Triggers)
                        {
                            if (trigger.PhysicsBody == null) continue;
                            GUI.DrawLine(spriteBatch, new Vector2(levelObject.Position.X, -levelObject.Position.Y), new Vector2(trigger.WorldPosition.X, -trigger.WorldPosition.Y), Color.Cyan, 0, 3);

                            Vector2 flowForce = trigger.GetWaterFlowVelocity();
                            if (flowForce.LengthSquared() > 1)
                            {
                                flowForce.Y = -flowForce.Y;
                                GUI.DrawLine(spriteBatch, new Vector2(trigger.WorldPosition.X, -trigger.WorldPosition.Y), new Vector2(trigger.WorldPosition.X, -trigger.WorldPosition.Y) + flowForce * 10, GUIStyle.Orange, 0, 5);
                            }
                            trigger.PhysicsBody.UpdateDrawPosition();
                            trigger.PhysicsBody.DebugDraw(spriteBatch, trigger.IsTriggered ? Color.Cyan : Color.DarkCyan);
                        }
                    }

                }
                else if (obj2 is BackgroundCreature backgroundCreature && cam.Zoom > 0.05f)
                {
                    hasDeformableSprite = backgroundCreature.Prefab.DeformableSprite != null;
                    if (hasDeformableSprite != prevObjectHasDeformableSprite)
                    {
                        spriteBatch.End();
                        spriteBatch.Begin(SpriteSortMode.Deferred,
                            BlendState.NonPremultiplied,
                            SamplerState.LinearWrap, DepthStencilState.DepthRead,
                            transformMatrix: cam.Transform);
                    }

                    backgroundCreature.Draw(spriteBatch, cam);
                }
                prevObjectHasDeformableSprite = hasDeformableSprite;


                z += 0.0001f;
            }
        }

        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            int objIndex = msg.ReadRangedInteger(0, objects.Count);
            objects[objIndex].ClientRead(msg);
        }
    }
}
