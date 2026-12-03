using System;
using System.Threading;
using System.Threading.Tasks;

namespace Barotrauma.Plugins;

/// <summary>Dispatches plugin work to the thread that owns the affected game state.</summary>
public interface IGameThreads : IPluginService
{
    bool IsMainThread { get; }

    /// <summary>True on the client simulation worker, or on the main thread when it owns the world.</summary>
    bool IsSimulationThread { get; }

    /// <summary>Runs GUI or graphics work on the main thread at an update boundary.</summary>
    /// <remarks>The client world can still advance on its simulation worker. Capture the data the callback needs before dispatching.</remarks>
    Task RunOnMainThreadAsync(Action action, CancellationToken cancellationToken = default);

    /// <summary>Runs GUI or graphics work on the main thread and returns the callback's result.</summary>
    Task<T> RunOnMainThreadAsync<T>(Func<T> action, CancellationToken cancellationToken = default);

    /// <summary>Runs a world mutation on the simulation owner before a step, or on the main thread when there is no separate worker.</summary>
    /// <remarks>Pending work is canceled if the world changes or the plugin unloads. Await completion asynchronously.</remarks>
    Task RunOnSimulationThreadAsync(Action action, CancellationToken cancellationToken = default);

    /// <summary>Runs a short callback on the main thread while it temporarily owns the game world.</summary>
    /// <remarks>Use this for work that must access both live world state and the GUI or graphics device.
    /// Pending work is canceled if the world changes or the plugin unloads.</remarks>
    Task RunWithWorldOnMainThreadAsync(Action action, CancellationToken cancellationToken = default);
}
