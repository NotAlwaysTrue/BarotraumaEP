using Microsoft.Xna.Framework.Graphics;

namespace Barotrauma.Items.Components
{
    partial class RemoteController : ItemComponent
    {
        internal Item HudTarget => currentTarget;

        internal override void UpdateHUDSimulation(Character character, float deltaTime, Camera cam)
        {
            if (ThreadManager.IsClientSimulationThread) { currentTarget?.UpdateHUDSimulation(cam, character, deltaTime); }
        }

        public override void DrawHUD(SpriteBatch spriteBatch, Character character)
        {
            base.DrawHUD(spriteBatch, character);
            WorldRenderPoses.GetRemoteHudTarget(this)?.DrawHUD(spriteBatch, Screen.Selected.Cam, character);
        }

        public override void UpdateHUDComponentSpecific(Character character, float deltaTime, Camera cam)
        {
            WorldRenderPoses.GetRemoteHudTarget(this)?.UpdateHUD(cam, character, deltaTime);
        }

        public override void AddToGUIUpdateList(int order = 0)
        {
            WorldRenderPoses.GetRemoteHudTarget(this)?.AddToGUIUpdateList(order: -1);
        }
    }
}
