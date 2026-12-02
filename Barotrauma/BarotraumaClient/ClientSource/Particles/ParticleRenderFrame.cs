using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System.Collections.Generic;

namespace Barotrauma.Particles;

internal readonly record struct ParticleRenderSample(
    Texture2D Texture, Rectangle Source, Vector2 Origin, Vector2 Offset,
    Vector2 PreviousPosition, Vector2 Position, float PreviousRotation, float Rotation,
    Vector2 Size, Color Color, float Depth, ParticleBlendState Blend,
    ParticlePrefab.DrawTargetType Target, ParticleDrawOrder Order, bool Inside);

internal sealed class ParticleRenderFrame
{
    internal List<ParticleRenderSample> Samples { get; } = new();

    internal void Draw(SpriteBatch batch, float alpha, bool inWater, bool? inSub, ParticleBlendState blend, bool? background = false)
    {
        var target = inWater ? ParticlePrefab.DrawTargetType.Water : ParticlePrefab.DrawTargetType.Air;
        foreach (ref readonly var sample in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Samples))
        {
            if (sample.Blend != blend || (sample.Target & target) == 0) { continue; }
            if (inSub.HasValue && sample.Order != ParticleDrawOrder.Foreground && sample.Inside != inSub.Value) { continue; }
            if (background.HasValue && (sample.Order == ParticleDrawOrder.Background) != background.Value) { continue; }
            if (sample.Texture.IsDisposed) { continue; }

            Vector2 position = Vector2.Lerp(sample.PreviousPosition, sample.Position, alpha);
            position.Y = -position.Y;
            float rotation = MathHelper.Lerp(sample.PreviousRotation, sample.Rotation, alpha);
            batch.Draw(sample.Texture, position + sample.Offset, sample.Source, sample.Color,
                rotation, sample.Origin, sample.Size, SpriteEffects.None, sample.Depth);
        }
    }
}
