#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma.Items.Components;

namespace Barotrauma.Plugins;

[Flags]
internal enum Optimization
{
    None = 0,
    ItemSearch = 1,
    PowerGroups = 2,
    PoweredComponents = 4,
    HullFlow = 8,
    AfflictionContributions = 16,
    ItemSchedule = 32,
    TerminalInventory = 64,
    ButtonEnabled = 128,
    TextLayout = 256,
    HeldItems = 512,
    CleanupPickables = 1024,
    ItemStatTags = 2048,
    NearbyItemPosition = 16384,
    NearbyItemCandidates = 131072,
    All = ItemSearch | PowerGroups | PoweredComponents | HullFlow | AfflictionContributions |
          ItemSchedule | TerminalInventory | ButtonEnabled | TextLayout | HeldItems | CleanupPickables | ItemStatTags |
          NearbyItemPosition | NearbyItemCandidates
}

// This is a veto, not proof that a fast path is safe. Each caller still owns its
// lifetime, reentrancy and external component checks. Never retain a plugin MethodInfo here.
internal sealed record OptimizationState(long Revision, Optimization Blocked, object ItemSearchRevision)
{
    internal static readonly OptimizationState Unavailable = new(-1, Optimization.All, new object());
}

internal static partial class ModCompability
{
    internal static OptimizationState Optimizations =>
        HarmonyPatchTransactions.Active?.GetOptimizationState() ?? OptimizationState.Unavailable;

    internal static class Boundaries
    {
        private static readonly Dictionary<MethodBase, Optimization> methods = new();
        internal static readonly Optimization Unresolved;

        static Boundaries()
        {
            Optimization unresolved = Optimization.None;
            const Optimization nearby = Optimization.NearbyItemPosition;
            Add(nearby, typeof(StatusEffect), nameof(StatusEffect.AddNearbyTargets), "get_Range");
            Add(nearby, typeof(Entity), "get_WorldPosition", "get_Submarine");
            Add(nearby, typeof(Item), "get_Position");
            Add(nearby, typeof(MapEntity), "get_Position");
            Add(nearby, typeof(Submarine), "get_Position", "get_HiddenSubPosition");
            Add(nearby, typeof(SubmarineBody), "get_Position");
            Add(nearby, typeof(PhysicsBody), "get_Position", "get_SimPosition", "get_FarseerBody");
            Add(nearby, typeof(FarseerPhysics.Dynamics.Body), "get_Position");
            Add(nearby, typeof(FarseerPhysics.ConvertUnits), "ToDisplayUnits");
            const Optimization power = Optimization.PowerGroups | Optimization.PoweredComponents;
            Add(Optimization.ItemSearch, typeof(AIObjectiveGetItem), "FindTargetItem");
            Add(Optimization.ItemSearch, typeof(Submarine), nameof(Submarine.GetItems),
                nameof(Submarine.GetEntities), nameof(Submarine.IsEntityFoundOnThisSub), nameof(Submarine.FillItemSearch),
                "GetEntityListCore", "ScanItemSearch");
            Add(Optimization.ItemSearch, typeof(Entity), "get_" + nameof(Entity.Submarine), "set_" + nameof(Entity.Submarine));
            Add(Optimization.ItemSearch, typeof(Submarine), "get_" + nameof(Submarine.TeamID),
                "get_" + nameof(Submarine.Info), nameof(Submarine.InvalidateItemMembership));
            Add(Optimization.ItemSearch, typeof(SubmarineInfo), "get_" + nameof(SubmarineInfo.Type));
            Add(power, typeof(Powered), nameof(Powered.UpdatePower));
            Add(Optimization.PowerGroups, typeof(GridInfo), nameof(GridInfo.AddSrc));
            Add(Optimization.PowerGroups, typeof(Powered), nameof(Powered.MinMaxPowerOut),
                nameof(Powered.GetCurrentPowerConsumption), nameof(Powered.GetConnectionPowerOut), nameof(Powered.GridResolved));
            Add(Optimization.PoweredComponents, typeof(Item), nameof(Item.GetComponents),
                nameof(Item.GetPoweredComponentList), nameof(Item.AddComponent));
            Add(Optimization.CleanupPickables, typeof(Item), nameof(Item.GetComponents), "GetComponentsCore",
                nameof(Item.HasPickableForCleanup), nameof(Item.AddComponent));
            Add(Optimization.ItemStatTags, typeof(Item), nameof(Item.HasTag));
            Add(Optimization.HeldItems, typeof(Character), "get_" + nameof(Character.HeldItems),
                nameof(Character.GetHandSlots), nameof(Character.GetStatValue));
            Add(Optimization.HeldItems, typeof(Item), nameof(Item.IsInteractable));
            var iterator = typeof(Character).GetProperty(nameof(Character.HeldItems))?.GetMethod?
                .GetCustomAttribute<System.Runtime.CompilerServices.IteratorStateMachineAttribute>()?.StateMachineType;
            if (iterator == null) { unresolved |= Optimization.HeldItems; }
            else { Add(Optimization.HeldItems, iterator, "MoveNext"); }
            Add(Optimization.HullFlow, typeof(Ragdoll), nameof(Ragdoll.UpdateAll),
                nameof(Ragdoll.UpdateRagdoll), "UpdateHullFlowForces");
            Add(Optimization.HullFlow, typeof(MapEntity), "get_" + nameof(MapEntity.IsDisabled));
            Add(Optimization.HullFlow, typeof(Gap), "get_" + nameof(Gap.Open), "get_EffectiveOpen",
                "get_" + nameof(Gap.LerpedFlowForce), nameof(Gap.CanApplyFlowTo), nameof(Gap.HasCandidateFlow),
                nameof(Gap.UpdateFlow));
            Add(Optimization.HullFlow, typeof(HullFlowIndex), nameof(HullFlowIndex.Begin),
                nameof(HullFlowIndex.Candidates), nameof(HullFlowIndex.Invalidate));
            Add(Optimization.AfflictionContributions, typeof(Affliction), nameof(Affliction.GetResistance),
                nameof(Affliction.GetStatValue), nameof(Affliction.GetActiveEffect), "get_" + nameof(Affliction.Strength));
            Add(Optimization.AfflictionContributions, typeof(AfflictionPrefab), nameof(AfflictionPrefab.GetActiveEffect));
            Add(Optimization.ItemSchedule, typeof(MapEntity), nameof(MapEntity.UpdateAll));
            Add(Optimization.ItemSchedule, typeof(Item), nameof(Item.CanSkipInactiveUpdate),
                nameof(Item.UpdateOnSchedule), nameof(Item.Update), nameof(Item.AddComponent));
            Add(Optimization.TerminalInventory, typeof(Inventory), "get_" + nameof(Inventory.AllItems),
                nameof(Inventory.GetAllItems), nameof(Inventory.IsEmpty));
            Add(Optimization.TerminalInventory, typeof(Inventory.ItemSlot), nameof(Inventory.ItemSlot.Any),
                "get_" + nameof(Inventory.ItemSlot.Items));
            Add(Optimization.TerminalInventory, typeof(ButtonTerminal), "get_IsActivated");
#if CLIENT
            // GuiDispatch creates separate entry, dispatch and main-thread method bodies.
            foreach (Type control in new[] { typeof(GUIButton), typeof(GUIComponent) })
            {
                Add(Optimization.ButtonEnabled, control, "set_Enabled", "<DispatchGui>set_Enabled", "<GuiThread>set_Enabled");
            }
            Add(Optimization.ButtonEnabled, typeof(GUIButton), "CanLimitEnabledUpdate", nameof(GUIButton.TrackEnabledChildren));
            Add(Optimization.TextLayout, typeof(GUITextBlock), "set_Text", "<DispatchGui>set_Text",
                "<GuiThread>set_Text", nameof(GUITextBlock.SetTextPos), "get_Padding");
#endif
            Unresolved = unresolved;

            void Add(Optimization affected, Type type, params string[] names)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                           BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
                try
                {
                    var declared = type.GetMethods(flags);
                    foreach (string name in names)
                    {
                        bool found = false;
                        foreach (var method in declared)
                        {
                            if (method.Name != name) { continue; }
                            if (name == nameof(Submarine.GetEntities))
                            {
                                var parameters = method.GetParameters();
                                if (parameters.Length != 2 || !parameters[1].ParameterType.IsGenericType ||
                                    parameters[1].ParameterType.GetGenericTypeDefinition() != typeof(List<>)) { continue; }
                            }
                            methods[method] = methods.GetValueOrDefault(method) | affected;
                            found = true;
                        }
                        if (!found) { unresolved |= affected; }
                    }
                }
                catch (Exception e) when (e is TypeLoadException or NotSupportedException or MissingMemberException)
                {
                    unresolved |= affected;
                }
            }
        }

        internal static Optimization AffectedBy(MethodBase method)
        {
            if (method is not MethodInfo info) { return Optimization.None; }
            try
            {
                // QueryMethodPatcher routes closed component queries through a per-T slot.
                if (info.IsConstructedGenericMethod && !info.ContainsGenericParameters &&
                    info.DeclaringType == typeof(Item) && info.Name == nameof(Item.GetComponents))
                {
                    var component = info.GetGenericArguments()[0];
                    if (component == typeof(Pickable)) { return Optimization.CleanupPickables; }
                    if (component == typeof(Powered)) { return Optimization.PoweredComponents; }
                }
                // Reference-type instantiations can share a managed body. Match the definition,
                // while keeping GetEntities(IEnumerable<T>) independent from the List<T> overload.
                if (info.IsGenericMethod) { info = info.GetGenericMethodDefinition(); }
                if (methods.TryGetValue(info, out var affected)) { return affected; }
#if CLIENT
                // The raw text setter can remeasure and reposition its text. Patched
                // accessors or layout helpers can introduce writes to the padding.
                var type = info.DeclaringType;
                if (type == typeof(GUITextBlock) || type == typeof(GUIComponent) ||
                    type == typeof(RectTransform) || type == typeof(GUIFont) ||
                    type == typeof(ScalableFont) || type == typeof(RichString) ||
                    typeof(LocalizedString).IsAssignableFrom(type) ||
                    (type == typeof(ToolBox) && info.Name == nameof(ToolBox.WrapText)))
                {
                    return Optimization.TextLayout;
                }
#endif
                return info.IsVirtual ? methods.GetValueOrDefault(info.GetBaseDefinition()) : Optimization.None;
            }
            catch (Exception e) when (e is TypeLoadException or NotSupportedException or InvalidOperationException or MissingMemberException)
            {
                return Optimization.All;
            }
        }
    }
}
