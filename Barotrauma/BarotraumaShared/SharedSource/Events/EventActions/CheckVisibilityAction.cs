#nullable enable
using Microsoft.Xna.Framework;
using System.Collections.Generic;
using System.Linq;

namespace Barotrauma
{
    /// <summary>
    /// Check whether a specific entity is visible from the perspective of another entity.
    /// </summary>
    class CheckVisibilityAction : BinaryOptionAction
    {
        [Serialize("", IsPropertySaveable.Yes, description: "Tag of the entity to do the visibility check from.")]
        public Identifier EntityTag { get; set; }

        [Serialize("", IsPropertySaveable.Yes, description: "Entities that also have this tag are excluded.")]
        public Identifier ExcludedEntityTag { get; set; }

        [Serialize("", IsPropertySaveable.Yes, description: "Tag of the entity to do the visibility check to.")]
        public Identifier TargetTag { get; set; }

        [Serialize(false, IsPropertySaveable.Yes, description: "Does the entity need to be facing the target? Only valid if the entity is a character.")]
        public bool CheckFacing { get; set; }

        [Serialize(1000.0f, IsPropertySaveable.Yes, description: "Maximum distance between the targets.")]
        public float MaxDistance { get; set; }

        [Serialize("", IsPropertySaveable.Yes, description: "Tag to apply to the entity who saw the target when the check succeeds.")]
        public Identifier ApplyTagToEntity { get; set; }

        [Serialize("", IsPropertySaveable.Yes, description: "Tag to apply to the entity that was seen when the check succeeds.")]
        public Identifier ApplyTagToTarget { get; set; }

        [Serialize(true, IsPropertySaveable.Yes, description: "If both the seeing entity and the target are the same, does it count as success?")]
        public bool AllowSameEntity { get; set; }

        public CheckVisibilityAction(ScriptedEvent parentEvent, ContentXElement element) : base(parentEvent, element) 
        {
        }

        protected override bool? DetermineSuccess()
        {
            var viewers = ParentEvent.GetTargets(EntityTag);
            int viewersChecked = 0;
            WorldPositionIndex<Entity>? targets = null;
            List<int>? matches = null;
            float radiusSquared = MaxDistance * MaxDistance;
            foreach (var viewer in viewers)
            {
                if (!ExcludedEntityTag.IsEmpty && ParentEvent.GetTargets(ExcludedEntityTag).Contains(viewer)) { continue; }

                if (targets == null)
                {
                    var candidates = ParentEvent.GetTargets(TargetTag);
                    // Most checks succeed early. Build only after several viewers have missed
                    // and there are enough remaining comparisons to reuse the snapshot.
                    viewersChecked++;
                    if (viewersChecked == 4 && float.IsFinite(radiusSquared)
                        && viewers.TryGetNonEnumeratedCount(out int viewerCount) && viewerCount >= 8
                        && candidates.TryGetNonEnumeratedCount(out int targetCount) && targetCount >= 16
                        && Plugins.ModCompability.CanCapturePositions())
                    {
                        targets = new();
                        targets.Capture(candidates, viewerCount - viewersChecked + 1);
                        matches = new();
                    }
                    else
                    {
                        foreach (var target in candidates)
                        {
                            if (!AllowSameEntity && viewer == target) { continue; }
                            if (Vector2.DistanceSquared(target.WorldPosition, viewer.WorldPosition) > MaxDistance * MaxDistance) { continue; }
                            if (TrySee(viewer, target)) { return true; }
                        }
                        continue;
                    }
                }

                targets.FindWithin(viewer.WorldPosition, radiusSquared, matches!);
                foreach (int index in matches!)
                {
                    var target = targets[index];
                    if (!AllowSameEntity && viewer == target) { continue; }
                    if (TrySee(viewer, target)) { return true; }
                }
            }
            return false;

            bool TrySee(Entity viewer, Entity target)
            {
                if (!ISpatialEntity.IsTargetVisible(target, viewer, seeThroughWindows: true, CheckFacing)) { return false; }
                if (!ApplyTagToEntity.IsEmpty) { ParentEvent.AddTarget(ApplyTagToEntity, viewer); }
                if (!ApplyTagToTarget.IsEmpty) { ParentEvent.AddTarget(ApplyTagToTarget, target); }
                return true;
            }
        }

        public override string ToDebugString()
        {
            return $"{ToolBox.GetDebugSymbol(HasBeenDetermined())} {nameof(CheckVisibilityAction)} -> (TargetTags: {EntityTag.ColorizeObject()}, {TargetTag.ColorizeObject()})";
        }
    }
}
