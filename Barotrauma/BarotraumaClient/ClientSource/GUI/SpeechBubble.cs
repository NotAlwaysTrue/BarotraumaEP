using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Barotrauma;

public sealed class SpeechBubble
{
    public float LifeTime;
    public Vector2 PrevPosition;
    public Vector2 Position;
    public Vector2 DrawPosition;
    public float MoveUpAmount;
    public readonly RichString Text;
    public ImmutableArray<RichTextData>? RichTextData { get; private set; }
    internal readonly ImmutableArray<RichTextData>? DrawRichText;

    public readonly ISpatialEntity Entity;
    public readonly Submarine Submarine;
    public readonly Vector2 TextSize;

    public Color Color;
    public bool Moving;

    public SpeechBubble(ISpatialEntity targetEntity, float lifeTime, Color color, string text = "")
    {
        var richStr = RichString.Rich(text);
        Text = ToolBox.WrapText(richStr.SanitizedValue, GUI.IntScale(300), GUIStyle.SmallFont.GetFontForStr(text));
        TextSize = GUIStyle.SmallFont.MeasureString(Text);
        RichTextData = richStr.RichTextData;
        DrawRichText = RichTextData?.Select(run => new RichTextData
        {
            StartIndex = run.StartIndex, EndIndex = run.EndIndex, Color = run.Color,
            Metadata = run.Metadata, Alpha = run.Alpha
        }).ToImmutableArray();

        Entity = targetEntity;
        Position = GetDesiredPosition();
        Submarine = targetEntity.Submarine;
        LifeTime = lifeTime;
        Color = color;
    }

    public Vector2 GetDesiredPosition()
    {
        if (Entity is MapEntity mapEntity)
        {
            return mapEntity.Position + Vector2.UnitY * mapEntity.Rect.Height;
        }

        return Entity.Position + Vector2.UnitY * 100;
    }
}

public class SpeechBubbleManager
{
    public static IReadOnlyList<SpeechBubble> SpeechBubbles => speechBubbles;

    private static List<SpeechBubble> speechBubbles = [];

    public static void ShowSpeechBubble(SpeechBubble speechBubble)
    {
        if (GameMain.HasGameplaySimulation && !ThreadManager.IsClientSimulationThread)
        {
            GameMain.TryPostWorldWork(() => speechBubbles.Add(speechBubble), static () => { }, onMainThread: false);
            return;
        }
        speechBubbles.Add(speechBubble);
    }

    internal readonly record struct Sample(Vector2 Previous, Vector2 Position, Vector2 TextSize, string Text,
        ImmutableArray<RichTextData>? RichTextData, Color Color, float LifeTime);

    private static Sample Capture(SpeechBubble bubble, bool snapshot = false)
    {
        Vector2 offset = Vector2.UnitY * bubble.MoveUpAmount;
        return new(bubble.PrevPosition + offset + (bubble.Submarine?.PreviousDrawPosition ?? Vector2.Zero),
            bubble.Position + offset + (bubble.Submarine?.Position ?? Vector2.Zero), bubble.TextSize,
            bubble.Text.SanitizedValue, snapshot ? bubble.DrawRichText : bubble.RichTextData, bubble.Color, bubble.LifeTime);
    }

    internal static void Capture(List<Sample> samples)
    {
        samples.Clear();
        foreach (var bubble in speechBubbles) { samples.Add(Capture(bubble, snapshot: true)); }
    }

    public static void DrawSpeechBubbles(SpriteBatch spriteBatch, Camera cam)
    {
        spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.LinearWrap, DepthStencilState.None, null, null, cam.Transform);
        if (WorldRenderPoses.SpeechBubbles is { } samples)
        {
            foreach (var sample in samples) { DrawSample(sample, WorldRenderPoses.InterpolationAlpha); }
        }
        else
        {
            foreach (var bubble in speechBubbles) { DrawSample(Capture(bubble), (float)Timing.Alpha); }
        }
        spriteBatch.End();

        void DrawSample(Sample bubble, float interpolation)
        {
            Vector2 iconPos = Vector2.Lerp(bubble.Previous, bubble.Position, interpolation);

            float alpha = 1.0f;
            float mouseDist = Vector2.Distance(cam.WorldToScreen(iconPos), PlayerInput.MousePosition);
            //treat the size of the bubble from corner to corner as the
            float textSize = bubble.TextSize.Length();
            if (mouseDist < textSize)
            {
                alpha *= Math.Max(mouseDist / textSize, 0.5f);
            }

            iconPos.Y = -iconPos.Y;
            if (GUIStyle.SpeechBubbleIconSliced.Value is { } speechBubbleIconSliced)
            {
                Vector2 bubbleSize = bubble.TextSize + Vector2.One * GUI.IntScale(15);
                speechBubbleIconSliced.Draw(spriteBatch, new RectangleF(iconPos - bubbleSize / 2, bubbleSize), bubble.Color * Math.Min(bubble.LifeTime, 1.0f) * alpha);
            }
            GUI.DrawStringWithColors(spriteBatch, iconPos - bubble.TextSize / 2, bubble.Text, bubble.Color * Math.Min(bubble.LifeTime, 1.0f) * alpha, bubble.RichTextData, font: GUIStyle.SmallFont);
        }
    }


    public static void UpdateSpeechBubbles(float deltaTime)
    {
        for (int i = speechBubbles.Count - 1; i >= 0; i--)
        {
            var bubble = speechBubbles[i];
            bubble.LifeTime -= deltaTime;
            if (bubble.LifeTime <= 0 || bubble.Entity is Entity { Removed: true })
            {
                speechBubbles.RemoveAt(i);
                continue;
            }

            bubble.PrevPosition = bubble.Position;

            Vector2 desiredPos = bubble.GetDesiredPosition();
            Vector2 diff = desiredPos - bubble.Position;
            float dist = diff.Length();
            //how far the bubble needs to be from the desired position to start moving
            const float MoveThreshold = 100.0f;
            const float MaxSpeed = 1000.0f;
            if (dist < 1)
            {
                bubble.Moving = false;
            }
            else if (dist > MoveThreshold || bubble.Moving)
            {
                Vector2 moveAmount = diff / dist * MathHelper.Clamp(dist * 5, 0, MaxSpeed) * deltaTime;
                //slower vertical movement (don't want to interfere too much with the bubbles floating up
                //and the overlap prevention which works vertically)
                moveAmount.Y *= 0.1f;
                bubble.Position += moveAmount;
                bubble.Moving = true;
            }

            bubble.MoveUpAmount += deltaTime * 5.0f;
            //go through the newer bubbles, move this one out of the way if one is overlapping
            for (int j = i + 1; j < speechBubbles.Count; j++)
            {
                var otherBubble = speechBubbles[j];
                {
                    if (Math.Abs(bubble.Position.X - otherBubble.Position.X) < (bubble.TextSize.X + otherBubble.TextSize.X) / 2 &&
                        Math.Abs(bubble.Position.Y - otherBubble.Position.Y) < (bubble.TextSize.Y + otherBubble.TextSize.Y) / 2 + 10)
                    {
                        bubble.Position += Vector2.UnitY * deltaTime * 50.0f;
                    }
                }
            }
        }
    }

    public static void ClearSpeechBubbles()
    {
        speechBubbles.Clear();
    }
}
