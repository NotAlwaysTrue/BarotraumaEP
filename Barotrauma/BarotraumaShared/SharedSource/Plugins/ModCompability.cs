#nullable enable

using HarmonyLib;

namespace Barotrauma.Plugins;

internal static partial class ModCompability
{
    private static readonly ParallelPatchContract hulls = new(
        originalEntries: [AccessTools.DeclaredMethod(typeof(Hull), nameof(Hull.Update), [typeof(float), typeof(Camera)])],
        reordered:
        [
            AccessTools.DeclaredMethod(typeof(Hull), nameof(Hull.UpdateBeforeWater)),
            AccessTools.PropertyGetter(typeof(Hull), nameof(Hull.CanBatchWaterUpdate)),
            AccessTools.PropertyGetter(typeof(Hull), nameof(Hull.ActiveWaveSamples))
        ],
        workers: [AccessTools.DeclaredMethod(typeof(Hull), nameof(Hull.UpdateWater))]);

    private static readonly ParallelPatchContract gaps = new(
        originalEntries:
        [
            AccessTools.DeclaredMethod(typeof(Gap), nameof(Gap.Update), [typeof(float), typeof(Camera)]),
#if CLIENT
            AccessTools.DeclaredMethod(typeof(Gap), nameof(Gap.UpdateWaterAndAir))
#endif
        ],
        reordered:
        [
#if CLIENT
            AccessTools.DeclaredMethod(typeof(Gap), nameof(Gap.EmitParticles)),
#endif
            AccessTools.DeclaredMethod(typeof(Gap), nameof(Gap.ResetWaterFlowThisFrame)),
            AccessTools.PropertyGetter(typeof(Gap), nameof(Gap.CanUpdateInParallel)),
            AccessTools.PropertyGetter(typeof(Gap), nameof(Gap.UpdatesUntilExteriorFlood)),
            AccessTools.PropertyGetter(typeof(Gap), nameof(Gap.HasPendingFloodPropagation)),
            AccessTools.PropertyGetter(typeof(Submarine), nameof(Submarine.AtDamageDepth))
        ],
        workers:
        [
#if CLIENT
            AccessTools.DeclaredMethod(typeof(Gap), nameof(Gap.UpdateFlow)),
            AccessTools.PropertyGetter(typeof(Gap), nameof(Gap.FlowTargetHull)),
            AccessTools.PropertyGetter(typeof(Hull), nameof(Hull.WaterVolume))
#else
            AccessTools.DeclaredMethod(typeof(Gap), nameof(Gap.UpdateWaterAndAir))
#endif
        ]);

    internal static bool CanRunHullUpdatesInParallel() => hulls.CanRun();

    internal static bool CanRunGapUpdatesInParallel() => gaps.CanRun();
}
