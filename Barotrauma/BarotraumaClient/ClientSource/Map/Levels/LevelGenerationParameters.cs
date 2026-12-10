using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
namespace Barotrauma;

public partial class LevelGenerationParams : PrefabWithUintIdentifier
{
    internal readonly record struct BackdropFrame(Sprite.TiledSample? Top, Sprite.TiledSample? Background,
        Sprite.TiledSample? Particles, int BackgroundSize, Color BackgroundColor, Color ParticleColor, float ParticleScale);

    internal BackdropFrame CaptureBackdrop()
    {
        var top = BackgroundTopSprite?.CaptureTiledSprite();
        return new(top, BackgroundSprite?.CaptureTiledSprite(), WaterParticles?.CaptureTiledSprite(),
            (int)(BackgroundTopSprite?.size.Y ?? 0f), BackgroundTextureColor, WaterParticleColor, WaterParticleScale);
    }

    /// <remarks>Doesn't call SpriteBatch.Begin and SpriteBatch.End; They must be called manually.</remarks>
    public void DrawBackgrounds(SpriteBatch spriteBatch, Camera cam) => DrawCapturedBackgrounds(spriteBatch, cam, CaptureBackdrop());

    [SnapshotDraw]
    internal static void DrawCapturedBackgrounds(SpriteBatch spriteBatch, Camera cam, BackdropFrame frame)
    {
        if (frame.Top is not { } top) { return; }

        Vector2 backgroundPos = cam.WorldViewCenter.FlipY() * 0.05f;
        int backgroundSize = frame.BackgroundSize;
        if (backgroundPos.Y >= backgroundSize) { return; }

        if (backgroundPos.Y < 0f)
        {
            var section = new Rectangle((int)backgroundPos.X, (int)backgroundPos.Y, backgroundSize, (int)Math.Min(-backgroundPos.Y, backgroundSize));
            Sprite.DrawTiledSample(top with { Source = section }, spriteBatch, Vector2.Zero,
                new Vector2(GameMain.GraphicsWidth, Math.Min(-backgroundPos.Y, GameMain.GraphicsHeight)),
                color: frame.BackgroundColor);
        }
        if (-backgroundPos.Y < GameMain.GraphicsHeight && frame.Background is { } background)
        {
            var section = new Rectangle((int)backgroundPos.X, (int)Math.Max(backgroundPos.Y, 0), backgroundSize, backgroundSize);
            Sprite.DrawTiledSample(background with { Source = section }, spriteBatch,
                backgroundPos.Y < 0f ? new Vector2(0f, (int)-backgroundPos.Y) : Vector2.Zero,
                new Vector2(GameMain.GraphicsWidth, (int)Math.Min(Math.Ceiling(backgroundSize - backgroundPos.Y), backgroundSize)),
                color: frame.BackgroundColor);
        }
    }

    /// <remarks>Doesn't call SpriteBatch.Begin and SpriteBatch.End; They must be called manually.</remarks>
    public void DrawWaterParticles(SpriteBatch spriteBatch, Camera cam, Vector2 offset) =>
        DrawCapturedWaterParticles(spriteBatch, cam, offset, CaptureBackdrop());

    [SnapshotDraw]
    internal static void DrawCapturedWaterParticles(SpriteBatch spriteBatch, Camera cam, Vector2 offset, BackdropFrame frame)
    {
        if (frame.Particles is not { Texture: { } texture } particles || cam.Zoom <= 0.05f) { return; }

        float textureScale = frame.ParticleScale;
        Vector2 textureSize = new Vector2(texture.Width, texture.Height);
        Vector2 origin = new Vector2(cam.WorldView.X, -cam.WorldView.Y);
        offset -= origin;

        // Draw 4 layers of particles.
        for (int i = 0; i < 4; i++)
        {
            float scale = 1f - i * 0.2f;
            float alpha = MathUtils.InverseLerp(0.05f, 0.1f, cam.Zoom * scale);
            if (alpha == 0f) { continue; }

            Vector2 newOffset = offset * scale;
            newOffset += cam.WorldView.Size.ToVector2() * (1f - scale) * 0.5f;
            newOffset -= new Vector2(256f * i);

            float newTextureScale = scale * textureScale;

            Vector2 newSize = textureSize * scale;
            while (newOffset.X <= -newSize.X) { newOffset.X += newSize.X; }
            while (newOffset.X > 0f) { newOffset.X -= newSize.X; }
            while (newOffset.Y <= -newSize.Y) { newOffset.Y += newSize.Y; }
            while (newOffset.Y > 0f) { newOffset.Y -= newSize.Y; }

            Sprite.DrawTiledSample(particles, spriteBatch, origin + newOffset, cam.WorldView.Size.ToVector2() - newOffset,
                color: frame.ParticleColor * alpha, textureScale: new Vector2(newTextureScale));
        }
    }

    public void UpdateWaterParticleOffset(ref Vector2 offset, Vector2 velocity, float deltaTime)
    {
        if (WaterParticles == null) { return; }
        Vector2 waterTextureSize = WaterParticles.size * WaterParticleScale;
        offset += velocity.FlipY() * WaterParticleScale * deltaTime;
        offset.X %= waterTextureSize.X;
        offset.Y %= waterTextureSize.Y;
    }
}
