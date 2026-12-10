using System;
using System.Buffers;
using System.Collections.Generic;

namespace Microsoft.Xna.Framework.Graphics
{
    /// <summary>
    /// One recorded frame of graphics work. Submission does not invoke any of
    /// the draw callbacks that produced the commands.
    /// </summary>
    public sealed class GraphicsCommandFrame : IDisposable
    {
        private readonly GraphicsDevice device;
        // Only the storage is recycled. The public frame remains single-use.
        internal sealed class Storage
        {
            internal readonly List<Action> Commands = new List<Action>();
            internal readonly List<Action> Releases = new List<Action>();
            internal readonly List<Action> Uploads = new List<Action>();
            internal readonly HashSet<GraphicsResource> Retired = new HashSet<GraphicsResource>();
            internal readonly Dictionary<(TextureCollection, int), Texture> Textures = new Dictionary<(TextureCollection, int), Texture>();
            internal readonly Dictionary<(SamplerStateCollection, int), SamplerState> Samplers = new Dictionary<(SamplerStateCollection, int), SamplerState>();
            internal readonly Dictionary<ConstantBuffer, byte[]> ConstantContents = new Dictionary<ConstantBuffer, byte[]>();
            internal VertexPositionColorTexture[] SpriteVertices;
            internal int SpriteVertexCount;
        }

        private readonly Storage storage;
        private bool consumed;

        internal Viewport Viewport;
        internal Rectangle Scissor;
        internal RenderTargetBinding[] Targets;
        internal BlendState Blend;
        internal Color BlendFactor;
        internal DepthStencilState DepthStencil;
        internal RasterizerState Rasterizer;
        internal IndexBuffer Indices;

        internal GraphicsCommandFrame(GraphicsDevice device)
        {
            this.device = device;
            storage = device.RentCommandStorage();
            Viewport = device.Viewport;
            Scissor = device.ScissorRectangle;
            Targets = device.GetRenderTargets();
            Blend = device.BlendState;
            BlendFactor = device.BlendFactor;
            DepthStencil = device.DepthStencilState;
            Rasterizer = device.RasterizerState;
            Indices = device.Indices;
        }

        internal void Record(Action submit) => storage.Commands.Add(submit);

        internal void RecordUpload(GraphicsResource resource, Action upload)
        {
            void Apply()
            {
                if (!resource.IsDisposed) { upload(); }
            }
            storage.Uploads.Add(Apply);
            Record(Apply);
        }

        internal void Retire(GraphicsResource resource) => storage.Retired.Add(resource);

        // SpriteBatch and geometry producers reuse their input arrays as soon as a
        // draw returns. Keep only the section that belongs to this command.
        internal T[] Copy<T>(T[] source, int start, int count) where T : struct
        {
            var copy = ArrayPool<T>.Shared.Rent(count);
            Array.Copy(source, start, copy, 0, count);
            storage.Releases.Add(() => ArrayPool<T>.Shared.Return(copy));
            return copy;
        }

        internal (VertexPositionColorTexture[] Vertices, int Offset) CaptureSpriteVertices(
            VertexPositionColorTexture[] source, int count)
        {
            // Sub-batches share a vertex slab, but their ranges do not move until
            // this frame has been submitted or discarded.
            var vertices = storage.SpriteVertices;
            if (vertices == null || vertices.Length - storage.SpriteVertexCount < count)
            {
                var slab = ArrayPool<VertexPositionColorTexture>.Shared.Rent(Math.Max(4096, count));
                storage.Releases.Add(() => ArrayPool<VertexPositionColorTexture>.Shared.Return(slab));
                storage.SpriteVertices = vertices = slab;
                storage.SpriteVertexCount = 0;
            }

            int offset = storage.SpriteVertexCount;
            Array.Copy(source, 0, vertices, offset, count);
            storage.SpriteVertexCount += count;
            return (vertices, offset);
        }

        internal byte[] CaptureChangedConstants(ConstantBuffer buffer, byte[] source)
        {
            if (storage.ConstantContents.TryGetValue(buffer, out var previous) &&
                source.AsSpan().SequenceEqual(previous.AsSpan(0, source.Length)))
            {
                return null;
            }

            var snapshot = Copy(source, 0, source.Length);
            storage.ConstantContents[buffer] = snapshot;
            return snapshot;
        }

        internal Texture ReadTexture(TextureCollection slots, int index, Texture current) =>
            storage.Textures.TryGetValue((slots, index), out var value) ? value : current;

        internal void RecordTexture(TextureCollection slots, int index, Texture current, Texture value)
        {
            if (ReferenceEquals(ReadTexture(slots, index, current), value)) { return; }
            storage.Textures[(slots, index)] = value;
            Record(() => slots[index] = value);
        }

        internal SamplerState ReadSampler(SamplerStateCollection slots, int index, SamplerState current) =>
            storage.Samplers.TryGetValue((slots, index), out var value) ? value : current;

        internal void RecordSampler(SamplerStateCollection slots, int index, SamplerState current, SamplerState value)
        {
            if (ReferenceEquals(ReadSampler(slots, index, current), value)) { return; }
            storage.Samplers[(slots, index)] = value;
            Record(() => slots[index] = value);
        }

        internal void RecordTargets(RenderTargetBinding[] bindings)
        {
            int count = bindings?.Length ?? 0;
            if (Targets.Length == count)
            {
                int i = 0;
                while (i < count && Targets[i].RenderTarget == bindings[i].RenderTarget &&
                       Targets[i].ArraySlice == bindings[i].ArraySlice) { i++; }
                if (i == count) { return; }
            }

            Targets = count == 0 ? Array.Empty<RenderTargetBinding>() : (RenderTargetBinding[])bindings.Clone();
            var snapshot = Targets;
            var target = count == 0 ? null : (IRenderTarget)snapshot[0].RenderTarget;
            Viewport = new Viewport(0, 0, target?.Width ?? device.PresentationParameters.BackBufferWidth,
                target?.Height ?? device.PresentationParameters.BackBufferHeight);
            Scissor = Viewport.Bounds;
            Record(() => device.SetRenderTargets(snapshot));
        }

        public void Submit()
        {
            device.CheckSubmissionThread();
            if (consumed || device.RecordingFrame != null)
                throw new InvalidOperationException("Graphics commands can only be submitted once after capture.");

            consumed = true;
            try
            {
                foreach (var submit in storage.Commands) { submit(); }
            }
            finally { Release(); }
        }

        public void Dispose()
        {
            if (consumed) { return; }
            device.CheckSubmissionThread();
            consumed = true;
            try
            {
                // Asset caches have already seen the upload on the producer side.
                // Keep that update even if the visual frame became obsolete.
                foreach (var upload in storage.Uploads) { upload(); }
            }
            finally { Release(); }
        }

        private void Release()
        {
            try
            {
                foreach (var resource in storage.Retired) { resource.Dispose(); }
            }
            finally
            {
                storage.Retired.Clear();
                storage.Uploads.Clear();
                storage.Commands.Clear();
                storage.Textures.Clear();
                storage.Samplers.Clear();
                storage.ConstantContents.Clear();
                storage.SpriteVertices = null;
                storage.SpriteVertexCount = 0;
                foreach (var release in storage.Releases) { release(); }
                storage.Releases.Clear();
                device.RecycleCommandStorage(storage);
            }
        }
    }
}
