using Barotrauma.SpriteDeformations;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Xml.Linq;

namespace Barotrauma
{
    partial class DeformableSprite
    {
        private readonly record struct MeshKey(Texture2D Texture, Rectangle Source, int SubDivX, int SubDivY, bool Invert);

        private sealed class Mesh
        {
            public VertexBuffer Vertices, FlippedVertices;
            public IndexBuffer Indices;
            public Vector2 TopLeft, BottomRight, FlippedTopLeft, FlippedBottomRight;
            public int TriangleCount, References;

            public void Dispose()
            {
                Vertices?.Dispose();
                FlippedVertices?.Dispose();
                Indices?.Dispose();
            }
        }

        internal sealed record Deformation(Vector2[] Values, int Width, int Height);

        // The render thread owns the mesh cache and all GPU resources.
        private static readonly Dictionary<MeshKey, Mesh> meshes = new();
        internal static readonly Deformation NoDeformation = new(new Vector2[4], 2, 2);
        private Mesh mesh;
        private MeshKey meshKey;
        private Deformation deformation = NoDeformation;
        private int removed;

        private int subDivX, subDivY;
        
        private static Effect effect;
        public static Effect Effect
        {
            get
            {
                if (!IsRenderThread) { throw new InvalidOperationException("The deformation effect is owned by the render thread."); }
                return effect ??= EffectLoader.Load("Effects/deformshader");
            }
        }

        public Point Subdivisions => new Point(subDivX, subDivY);

        public bool Invert { get; set; }


        private static bool IsRenderThread => Thread.CurrentThread == GameMain.MainThread;

        partial void InitProjSpecific(XElement element, int? subdivisionsX, int? subdivisionsY, bool lazyLoad, bool invert)
        {
            Invert = invert;
            
            //use subdivisions configured in the xml if the arguments passed to the method are null
            Vector2 subdivisionsInXml = element.GetAttributeVector2("subdivisions", element.GetAttributeVector2("resolution", Vector2.One));
            subDivX = subdivisionsX ?? (int)subdivisionsInXml.X;
            subDivY = subdivisionsY ?? (int)subdivisionsInXml.Y;

            if (subDivX <= 0 || subDivY <= 0)
            {
                throw new ArgumentException("Deformable sprites must have one or more subdivisions on each axis.");
            }

            if (!lazyLoad) { EnsureLazyLoaded(); }
        }

        public void EnsureLazyLoaded()
        {
            if (IsRenderThread) { EnsureMesh(); }
        }

        private bool EnsureMesh()
        {
            if (Volatile.Read(ref removed) != 0 || Sprite.Texture is not { } texture || texture.IsDisposed) { return false; }
            var key = new MeshKey(texture, Sprite.SourceRect, subDivX, subDivY, Invert);
            if (mesh != null && meshKey == key) { return true; }

            ReleaseMesh();
            if (!meshes.TryGetValue(key, out Mesh resource))
            {
                resource = new Mesh();
                try
                {
                    CreateMesh(key, resource);
                    meshes.Add(key, resource);
                }
                catch
                {
                    resource.Dispose();
                    throw;
                }
            }
            meshKey = key;
            mesh = resource;
            mesh.References++;
            return true;
        }

        private static void CreateMesh(MeshKey key, Mesh resource)
        {
            Rectangle rect = key.Source;
            Vector2 textureSize = new(key.Texture.Width, key.Texture.Height);
            resource.TopLeft = rect.Location.ToVector2() / textureSize;
            resource.BottomRight = new Vector2(rect.Right, rect.Bottom) / textureSize;
            resource.FlippedTopLeft = new Vector2(rect.Right, rect.Top) / textureSize;
            resource.FlippedBottomRight = new Vector2(rect.Left, rect.Bottom) / textureSize;
            if (key.Invert)
            {
                (resource.FlippedTopLeft, resource.FlippedBottomRight) = (resource.FlippedBottomRight, resource.FlippedTopLeft);
            }

            GraphicsDevice graphics = key.Texture.GraphicsDevice;
            int columns = key.SubDivX + 1;
            int vertexCount = columns * (key.SubDivY + 1);
            resource.Vertices = new VertexBuffer(graphics, VertexPositionColorTexture.VertexDeclaration, vertexCount, BufferUsage.None);
            resource.FlippedVertices = new VertexBuffer(graphics, VertexPositionColorTexture.VertexDeclaration, vertexCount, BufferUsage.None);
            SetVertices(resource.Vertices, resource.TopLeft, resource.BottomRight);
            SetVertices(resource.FlippedVertices, resource.FlippedTopLeft, resource.FlippedBottomRight);

            resource.TriangleCount = key.SubDivX * key.SubDivY * 2;
            var indices = new ushort[resource.TriangleCount * 3];
            int offset = 0;
            for (int y = 0; y < key.SubDivY; y++)
            {
                for (int x = 0; x < key.SubDivX; x++)
                {
                    int topLeft = x + y * columns;
                    int bottomLeft = topLeft + columns;
                    indices[offset++] = (ushort)(topLeft + 1);
                    indices[offset++] = (ushort)(bottomLeft + 1);
                    indices[offset++] = (ushort)bottomLeft;
                    indices[offset++] = (ushort)topLeft;
                    indices[offset++] = (ushort)(topLeft + 1);
                    indices[offset++] = (ushort)bottomLeft;
                }
            }
            resource.Indices = new IndexBuffer(graphics, IndexElementSize.SixteenBits, indices.Length, BufferUsage.None);
            resource.Indices.SetData(indices);

            void SetVertices(VertexBuffer buffer, Vector2 topLeft, Vector2 bottomRight)
            {
                var vertices = new VertexPositionColorTexture[vertexCount];
                for (int y = 0; y <= key.SubDivY; y++)
                {
                    for (int x = 0; x <= key.SubDivX; x++)
                    {
                        var relative = new Vector2(x / (float)key.SubDivX, y / (float)key.SubDivY);
                        vertices[x + y * columns] = new VertexPositionColorTexture(
                            new Vector3(relative * rect.Size.ToVector2(), 0.0f),
                            Color.White, topLeft + (bottomRight - topLeft) * relative);
                    }
                }
                buffer.SetData(vertices);
            }
        }

        private void ReleaseMesh()
        {
            if (mesh == null) { return; }
            if (--mesh.References == 0)
            {
                meshes.Remove(meshKey);
                mesh.Dispose();
            }
            mesh = null;
            meshKey = default;
        }

        /// <summary>
        /// Deform the vertices of the sprite using an arbitrary function. The in-parameter of the function is the
        /// normalized position of the vertex (i.e. 0,0 = top-left corner of the sprite, 1,1 = bottom-right) and the output
        /// is the amount of deformation.
        /// </summary>
        public void Deform(Func<Vector2, Vector2> deformFunction)
        {
            var deformAmount = new Vector2[subDivX + 1, subDivY + 1];
            for (int x = 0; x <= subDivX; x++)
            {
                for (int y = 0; y <= subDivY; y++)
                {
                    deformAmount[x, y] = deformFunction(new Vector2(x / (float)subDivX, y / (float)subDivY));
                }
            }
            Deform(deformAmount);
        }

        public void Deform(Vector2[,] deform) => Volatile.Write(ref deformation, PackDeformation(deform));

        internal static Deformation PackDeformation(Vector2[,] deform) => PackDeformation(deform, null);

        private static Deformation PackDeformation(Vector2[,] deform, Deformation reusable)
        {
            int width = deform.GetLength(0);
            int height = deform.GetLength(1);
            var result = reusable != null && reusable.Width == width && reusable.Height == height
                ? reusable
                : new Deformation(new Vector2[width * height], width, height);
            var values = result.Values;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    values[x + y * width] = deform[x, y];
                }
            }
            return result;
        }

        // One pool per writable presentation slot. The producer can only reuse
        // its arrays when the slot no longer belongs to the renderer.
        internal sealed class FrameDeformations
        {
            private readonly List<Deformation> samples = new();
            private int count;

            internal void BeginCapture() => count = 0;

            internal Deformation Capture(Vector2[,] grid)
            {
                if (grid == null) { return NoDeformation; }
                if (count == samples.Count)
                {
                    samples.Add(PackDeformation(grid));
                }
                else
                {
                    samples[count] = PackDeformation(grid, samples[count]);
                }
                return samples[count++];
            }
        }

        public void Reset() => Volatile.Write(ref deformation, NoDeformation);

        public Matrix GetTransform(Vector3 pos, Vector2 origin, float rotate, Vector2 scale)
        {
            return  
                Matrix.CreateTranslation(-origin.X, -origin.Y, 0) *
                Matrix.CreateScale(scale.X, -scale.Y, 1.0f) *
                Matrix.CreateRotationZ(-rotate) *
                Matrix.CreateTranslation(pos);
        }

        public void Draw(Camera cam, Vector3 pos, Vector2 origin, float rotate, Vector2 scale, Color color, bool mirror = false, bool invert = false)
        {
            DrawCaptured(cam, pos, origin, rotate, scale, color,
                WorldRenderPoses.GetDeformation(this) ?? Volatile.Read(ref deformation), mirror, invert);
        }

        [SnapshotDraw]
        internal void DrawCaptured(Camera cam, Vector3 pos, Vector2 origin, float rotate, Vector2 scale, Color color,
            Deformation data, bool mirror = false, bool invert = false)
        {
            if (!IsRenderThread || !EnsureMesh()) { return; }

            Effect effect = Effect;
#if (LINUX || OSX)
            effect.Parameters["TextureSampler+xTexture"].SetValue(meshKey.Texture);
#else
            effect.Parameters["xTexture"].SetValue(meshKey.Texture);
#endif

            Matrix matrix = GetTransform(pos, origin, rotate, scale);
            effect.Parameters["xTransform"].SetValue(matrix * cam.ShaderTransform
                * Matrix.CreateOrthographic(cam.Resolution.X, cam.Resolution.Y, -1, 1) * 0.5f);
            effect.Parameters["tintColor"].SetValue(color.ToVector4());
            effect.Parameters["deformArray"].SetValue(data.Values);
            effect.Parameters["deformArrayWidth"].SetValue(data.Width);
            effect.Parameters["deformArrayHeight"].SetValue(data.Height);
            if (invert)
            {
                mirror = !mirror;
            }
            effect.Parameters["uvTopLeft"].SetValue(mirror ? mesh.FlippedTopLeft : mesh.TopLeft);
            effect.Parameters["uvBottomRight"].SetValue(mirror ? mesh.FlippedBottomRight : mesh.BottomRight);
            effect.GraphicsDevice.SetVertexBuffer(mirror ? mesh.FlippedVertices : mesh.Vertices);
            effect.GraphicsDevice.Indices = mesh.Indices;
            effect.CurrentTechnique.Passes[0].Apply();
            effect.GraphicsDevice.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, mesh.TriangleCount);
        }

        public void Remove()
        {
            if (Interlocked.Exchange(ref removed, 1) != 0) { return; }
            if (IsRenderThread)
            {
                Release();
            }
            else
            {
                ThreadManager.Current?.TryPostToMainThread(Release);
            }

            void Release()
            {
                ReleaseMesh();
                Sprite.Remove();
            }
        }

        #region Editing

        public GUIComponent CreateEditor(GUIComponent parent, List<SpriteDeformation> deformations, string parentDebugName)
        {
            var container = new GUILayoutGroup(new RectTransform(new Vector2(1.0f, 0.0f), parent.RectTransform))
            {
                AbsoluteSpacing = 5,
                CanBeFocused = true
            };

            new GUITextBlock(new RectTransform(new Point(container.Rect.Width, (int)(60 * GUI.Scale)), container.RectTransform) { IsFixedSize = true },
                "Sprite Deformations", textAlignment: Alignment.BottomCenter, font: GUIStyle.LargeFont);

            var resolutionField = GUI.CreatePointField(new Point(subDivX + 1, subDivY + 1), (int)(30 * GUI.Scale), "Resolution", container.RectTransform, 
                "How many vertices the deformable sprite has on the x and y axes. Larger values make the deformations look smoother, but are more performance intensive.");
            resolutionField.RectTransform.IsFixedSize = true;
            GUINumberInput xField = null, yField = null;

            foreach (GUIComponent child in resolutionField.GetAllChildren())
            {
                if (yField == null)
                {
                    yField = child as GUINumberInput;
                }
                else
                {
                    xField = child as GUINumberInput;
                    if (xField != null) break;
                }
            }
            xField.MinValueInt = 2;
            xField.MaxValueInt = SpriteDeformationParams.ShaderMaxResolution.X - 1;
            xField.OnValueChanged = (numberInput) => { ChangeResolution(); };
            yField.MinValueInt = 2;
            yField.MaxValueInt = SpriteDeformationParams.ShaderMaxResolution.Y - 1;
            yField.OnValueChanged = (numberInput) => { ChangeResolution(); };

            void ChangeResolution()
            {
                subDivX = xField.IntValue - 1;
                subDivY = yField.IntValue - 1;

                foreach (SpriteDeformation deformation in deformations)
                {
                    deformation.SetResolution(new Point(xField.IntValue, yField.IntValue));
                }
                Reset();
                EnsureLazyLoaded();
            }

            foreach (SpriteDeformation deformation in deformations)
            {
                var deformEditor = new SerializableEntityEditor(container.RectTransform, deformation.Params,
                    inGame: false, showName: true, titleFont: GUIStyle.SubHeadingFont);
                deformEditor.RectTransform.MinSize = new Point(deformEditor.Rect.Width, deformEditor.Rect.Height);
            }

            var deformationDD = new GUIDropDown(new RectTransform(new Point(container.Rect.Width, 30), container.RectTransform), "Add new sprite deformation");
            deformationDD.OnSelected = (selected, userdata) =>
            {
                deformations.Add(SpriteDeformation.Load((string)userdata, parentDebugName));
                deformationDD.Text = "Add new sprite deformation";
                return false;
            };

            foreach (string deformationType in SpriteDeformation.DeformationTypes)
            {
                deformationDD.AddItem(deformationType, deformationType);
            }

            container.RectTransform.Resize(new Point(
                container.Rect.Width, container.Children.Sum(c => c.Rect.Height + container.AbsoluteSpacing)), false);

            container.RectTransform.MinSize = new Point(0, container.Rect.Height);
            container.RectTransform.MaxSize = new Point(int.MaxValue, container.Rect.Height);
            container.RectTransform.IsFixedSize = true;
            container.Recalculate();

            return container;
        }

        #endregion
    }
}
