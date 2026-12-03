#nullable enable

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Barotrauma.Plugins;

internal sealed class ImplGameThreads : IGameThreads, ITransientService
{
    private readonly CancellationTokenSource unloading = new();
    private readonly CancellationToken unloadToken;
    private int disposed;

    public Assembly PluginAssembly { get; }
    public PluginData PluginData { get; }

    public ImplGameThreads(PluginData data, Assembly assembly)
    {
        PluginAssembly = assembly;
        PluginData = data;
        unloadToken = unloading.Token;
        PluginLoader.AddTransientService(assembly, this);
    }

    public bool IsMainThread => Thread.CurrentThread == ThreadManager.Current?.MainThread;

    public bool IsSimulationThread =>
#if CLIENT
        ThreadManager.IsClientSimulationThread || (IsMainThread && !GameMain.HasGameplaySimulation);
#else
        IsMainThread;
#endif

    public Task RunOnMainThreadAsync(Action action, CancellationToken cancellationToken = default) =>
        ScheduleAsync(Wrap(action), PostMainThread, cancellationToken);

    public Task<T> RunOnMainThreadAsync<T>(Func<T> action, CancellationToken cancellationToken = default) =>
        ScheduleAsync(action, PostMainThread, cancellationToken);

    public Task RunOnSimulationThreadAsync(Action action, CancellationToken cancellationToken = default) =>
        ScheduleAsync(Wrap(action), (run, discard) => PostWorldWork(run, discard, onMainThread: false), cancellationToken);

    public Task RunWithWorldOnMainThreadAsync(Action action, CancellationToken cancellationToken = default) =>
        ScheduleAsync(Wrap(action), (run, discard) => PostWorldWork(run, discard, onMainThread: true), cancellationToken);

    private async Task<T> ScheduleAsync<T>(Func<T> action, Func<Action, Action, bool> post, CancellationToken callerToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int claimed = 0;

        using var callerRegistration = callerToken.Register(() => Cancel(callerToken));
        using var unloadRegistration = unloadToken.Register(() => Cancel(unloadToken));
        if (!completion.Task.IsCompleted && !post(Run, Discard))
        {
            Discard();
        }

        return await completion.Task.ConfigureAwait(false);

        void Cancel(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref claimed, 1, 0) == 0) { completion.TrySetCanceled(token); }
        }

        void Discard() => Cancel(new CancellationToken(canceled: true));

        void Run()
        {
            if (Interlocked.CompareExchange(ref claimed, 1, 0) != 0) { return; }
            try
            {
                completion.SetResult(action());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        }
    }

    private static Func<bool> Wrap(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return () =>
        {
            action();
            return true;
        };
    }

    private static bool PostMainThread(Action run, Action discard) =>
        ThreadManager.Current?.TryPostToMainThread(() =>
        {
            if (ThreadManager.Current?.Process.Stopping.IsCancellationRequested != false) { discard(); }
            else { run(); }
        }) == true;

    private static bool PostWorldWork(Action run, Action discard, bool onMainThread)
    {
#if CLIENT
        return GameMain.TryPostPluginWorldWork(run, discard, onMainThread);
#else
        var session = GameMain.GameSession;
        int? round = session?.RoundWorldRevision;
        var level = Level.Loaded;
        return PostMainThread(() =>
        {
            if (session != GameMain.GameSession || round != session?.RoundWorldRevision || level != Level.Loaded) { discard(); }
            else { run(); }
        }, discard);
#endif
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
        unloading.Cancel();
        unloading.Dispose();
    }
}
