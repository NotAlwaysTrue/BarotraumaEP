namespace Barotrauma
{
    /// <summary>
    /// Why <see cref="HullGapUpdateBatch"/> took or skipped the parallel path on one update step.
    /// Declared in every build because the partial method signatures use it; only DEBUG or EPPROBE builds record it.
    /// </summary>
    internal enum HullGapBatchDecision
    {
        /// <summary>Ran in parallel.</summary>
        Parallel,
        /// <summary>Fewer hulls or gaps than the threshold (32 hulls or 1536 gaps; 2 when the workload check is off).</summary>
        TooFewEntities,
        /// <summary>Not on the main thread, the worker pool is stopping, or the machine has one core.</summary>
        NoSimulationScope,
        /// <summary>A recent check found too little work; serial until the next check.</summary>
        WaitingToRecheck,
        /// <summary>Hulls: fewer active wave samples in total than the threshold.</summary>
        TooFewWaveSamples,
        /// <summary>Gaps: fewer gaps with pending flood propagation than the threshold.</summary>
        TooFewFloodSources,
        /// <summary>ModCompability does not allow this path (patches on the methods it would run).</summary>
        BlockedByModPatches,
        /// <summary>Hulls: one hull has fire or flora (<see cref="Hull.CanBatchWaterUpdate"/>). The blocker is that hull.</summary>
        HullNotBatchable,
        /// <summary>Gaps: one gap is not <see cref="Gap.CanUpdateInParallel"/>. The blocker is that gap.</summary>
        GapNotParallelSafe,
        /// <summary>The hull and gap graph could not be built (a Gap subclass, a gap linked to more than two entities or to a non-hull).</summary>
        UnsupportedTopology,
        /// <summary>Hulls: fewer than two jobs with enough work (any work when the workload check is off).</summary>
        TooFewJobs,
        /// <summary>Gaps: fewer than two connected groups.</summary>
        TooFewGroups,
        /// <summary>Gaps: fewer than two groups with enough flood work.</summary>
        NotEnoughFloodWork,
    }

#if DEBUG || EPPROBE
    internal sealed partial class HullGapUpdateBatch
    {
        /// <summary>Decisions of one path (hulls or gaps). Written and read on the main thread.</summary>
        internal sealed class DecisionStats
        {
            /// <summary>Times each <see cref="HullGapBatchDecision"/> was made, indexed by its value.</summary>
            public readonly long[] Counts = new long[System.Enum.GetValues(typeof(HullGapBatchDecision)).Length];
            public long Steps;
            public HullGapBatchDecision Last;
            /// <summary>ID of the hull or gap that blocked the last step, or <see cref="Entity.NullEntityID"/>.</summary>
            public ushort LastBlockerId;

            public void Record(HullGapBatchDecision decision, MapEntity blocker)
            {
                Counts[(int)decision]++;
                Steps++;
                Last = decision;
                LastBlockerId = blocker?.ID ?? Entity.NullEntityID;
            }

            public void Reset()
            {
                System.Array.Clear(Counts, 0, Counts.Length);
                Steps = 0;
                Last = default;
                LastBlockerId = Entity.NullEntityID;
            }

            public override string ToString()
            {
                var text = new System.Text.StringBuilder();
                text.Append($"steps {Steps}, last {Last}");
                if (LastBlockerId != Entity.NullEntityID) { text.Append($" (blocker ID {LastBlockerId})"); }
                for (int i = 0; i < Counts.Length; i++)
                {
                    if (Counts[i] > 0) { text.Append($", {(HullGapBatchDecision)i} {Counts[i]}"); }
                }
                return text.ToString();
            }
        }

        internal readonly DecisionStats HullDecisions = new DecisionStats();
        internal readonly DecisionStats GapDecisions = new DecisionStats();

        partial void RecordHullDecision(HullGapBatchDecision decision, MapEntity blocker) => HullDecisions.Record(decision, blocker);
        partial void RecordGapDecision(HullGapBatchDecision decision, MapEntity blocker) => GapDecisions.Record(decision, blocker);
    }
#endif
}
