using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma
{
    partial class AITarget
    {
        public static bool ShowAITargets;

        public void Draw(SpriteBatch spriteBatch)
        {
            if (!ShowAITargets) { return; }
            CaptureDebugSample().Draw(spriteBatch, Screen.Selected.Cam.Zoom);
        }

        internal DebugSample CaptureDebugSample()
        {
            bool isCharacter = Entity is Character;
            bool isItem = Entity is Item;
            float sight = sightRange > 0 && (isCharacter || Entity is Item item && (item.Submarine == null || item.Container == null))
                ? SightRange : 0;
            return new(WorldPosition.FlipY(), sectorRad,
                MathUtils.VectorToAngle(sectorDir.FlipY()) - sectorRad / 2,
                soundRange > 0 ? SoundRange : 0, sight,
                isCharacter ? Color.Yellow : isItem ? Color.Orange : Color.OrangeRed,
                isCharacter ? Color.CornflowerBlue : Color.CadetBlue);
        }

        internal readonly record struct DebugSample(Vector2 Position, float Sector, float Offset, float Sound, float Sight,
            Color SoundColor, Color SightColor)
        {
            [SnapshotDraw]
            internal void Draw(SpriteBatch spriteBatch, float zoom)
            {
                if (Sound > 0) { DrawRange(spriteBatch, Sound, SoundColor, 3, zoom); }
                if (Sight > 0) { DrawRange(spriteBatch, Sight, SightColor, 6, zoom); }
            }

            [SnapshotDraw]
            private void DrawRange(SpriteBatch spriteBatch, float radius, Color color, int centerRadius, float zoom)
            {
                float thickness = 1 / zoom;
                if (Sector < MathHelper.TwoPi)
                {
                    spriteBatch.DrawSector(Position, radius, Sector, 100, color, offset: Offset, thickness: thickness);
                }
                else
                {
                    spriteBatch.DrawCircle(Position, radius, 100, color, thickness: thickness);
                }
                spriteBatch.DrawCircle(Position, centerRadius, 8, color, thickness: 2 * thickness);
                GUI.DrawLine(spriteBatch, Position, Position + Vector2.UnitY * radius, color, width: (int)thickness + 1);
            }
        }
    }
}
