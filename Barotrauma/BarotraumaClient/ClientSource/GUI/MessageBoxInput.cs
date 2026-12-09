using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework;

namespace Barotrauma;

internal static class MessageBoxInput
{
    internal readonly record struct InputState(
        bool HasConversation, bool HasLocalConversation, bool HasEquipConfirmation, bool FadeDuringConversation,
        ImmutableArray<Rectangle> FocusableAreas)
    {
        internal bool BlocksPointer(Vector2 position)
        {
            if (FocusableAreas.IsDefault) { return false; }
            foreach (Rectangle area in FocusableAreas)
            {
                if (area.Contains(position)) { return true; }
            }
            return false;
        }
    }

    private sealed record InputPublication(WorldSnapshot<InputState> Snapshot);
    private static InputPublication inputPublication;

    // Scratch space belongs to the GUI thread. Only immutable copies are published.
    private static readonly List<Rectangle> focusableAreas = new();

    internal static void Publish()
    {
        GuiThreadOwnership.Check();
        bool hasConversation = false;
        bool hasLocalConversation = false;
        bool hasEquipConfirmation = false;
        focusableAreas.Clear();
        foreach (GUIComponent box in GUIMessageBox.MessageBoxes)
        {
            if (box == null) { continue; }
            object data = box.UserData;
            hasLocalConversation |= data is "ConversationAction";
            hasConversation |= IsConversation(data);
            hasEquipConfirmation |= data is "equipconfirmation";
            if (box.CanBeFocused) { focusableAreas.Add(box.MouseRect); }
        }

        var world = GameMain.WorldStamp.Capture();
        var previous = inputPublication?.Snapshot;
        var areas = previous?.Value.FocusableAreas ?? ImmutableArray<Rectangle>.Empty;
        if (!CollectionsMarshal.AsSpan(focusableAreas).SequenceEqual(areas.AsSpan()))
        {
            areas = focusableAreas.ToImmutableArray();
        }
        var snapshot = new WorldSnapshot<InputState>(world,
            new InputState(hasConversation, hasLocalConversation, hasEquipConfirmation,
                hasConversation && ConversationAction.FadeRequested, areas));
        if (snapshot != previous)
        {
            Volatile.Write(ref inputPublication, new InputPublication(snapshot));
        }
    }

    internal static InputState ReadLatest() => Volatile.Read(ref inputPublication)?.Snapshot.ReadCurrent() ?? default;

    internal static void Clear() => Volatile.Write(ref inputPublication, null);

    private static bool IsConversation(object data) =>
        data is "ConversationAction" or Pair<string, ushort> { First: "ConversationAction" };

    internal static bool HasConversation => ThreadManager.IsClientSimulationThread
        ? GameplaySimulation.CurrentMessageBoxInput.HasConversation
        : GUIMessageBox.MessageBoxes.Any(box => IsConversation(box?.UserData));

    internal static bool HasLocalConversation => ThreadManager.IsClientSimulationThread
        ? GameplaySimulation.CurrentMessageBoxInput.HasLocalConversation
        : GUIMessageBox.MessageBoxes.Any(box => box?.UserData is "ConversationAction");

    internal static bool HasEquipConfirmation => ThreadManager.IsClientSimulationThread
        ? GameplaySimulation.CurrentMessageBoxInput.HasEquipConfirmation
        : GUIMessageBox.MessageBoxes.Any(box => box?.UserData is "equipconfirmation");

    internal static bool BlocksPointer(Vector2 position) => ThreadManager.IsClientSimulationThread
        ? GameplaySimulation.CurrentMessageBoxInput.BlocksPointer(position)
        : GUIMessageBox.MessageBoxes.Any(box => box is { CanBeFocused: true } && box.MouseRect.Contains(position));
}
