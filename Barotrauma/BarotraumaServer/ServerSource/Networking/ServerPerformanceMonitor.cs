using Barotrauma.Networking;
using System;
using System.Diagnostics;
using System.IO;
using System.Net;

namespace Barotrauma
{
    internal sealed class ServerPerformanceMonitor : IDisposable
    {
        private readonly ServerPerformanceHttpServer http;
        public ServerPerformanceSnapshot LatestSnapshot { get; private set; }
        private readonly Process process = Process.GetCurrentProcess();
        private readonly long startedAt = Stopwatch.GetTimestamp();
        private readonly Guid monitorId = Guid.NewGuid();
        private long sampleSequence;
        private long previousSample;
        private TimeSpan? previousCpu;
        private double initialUptime;
        private long previousSent, previousReceived;
        private long previousAllocated = GC.GetTotalAllocatedBytes();
        private TimeSpan previousPause = GC.GetTotalPauseDuration();
        private long previousGcIndex = GC.GetGCMemoryInfo().Index;
        private int[] previousCollections = ReadCollections();

        private static int[] ReadCollections() => new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };

        private ServerPerformanceMonitor(ServerPerformanceHttpServer http)
        {
            this.http = http;
            previousSample = startedAt;
            previousSent = GameMain.Server?.ServerPeer?.SentBytes ?? 0;
            previousReceived = GameMain.Server?.ServerPeer?.ReceivedBytes ?? 0;
            try
            {
                previousCpu = process.TotalProcessorTime;
                initialUptime = Math.Max(0, (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalSeconds);
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception || error is InvalidOperationException || error is NotSupportedException)
            {
            }
        }

        public static ServerPerformanceMonitor Start(string configurationPath = null)
        {
            string path = configurationPath ?? Path.Combine(AppContext.BaseDirectory, PerformanceHttpSettings.FileName);
            string prefix = "";
            ServerPerformanceHttpServer http = null;
            try
            {
                var settings = PerformanceHttpSettings.LoadOrCreate(path);
                if (!settings.TryGetPrefix(out prefix, out string error))
                {
                    DebugConsole.AddWarning("Performance HTTP disabled: " + error);
                    return new ServerPerformanceMonitor(null);
                }
                bool enabled = settings.Enabled;
                if (enabled && settings.EnsureToken())
                {
                    settings.SaveFile(path);
                }
                http = new ServerPerformanceHttpServer(prefix, settings.Token,
                    tokenEnabled: settings.TokenEnabled, enableManagement: settings.EnableManagement,
                    recordingDirectory: Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), ServerPerformanceRecording.DirectoryName),
                    serverName: GameMain.Server?.ServerSettings.ServerName, enabled: enabled);
                var monitor = new ServerPerformanceMonitor(http);
                if (!enabled)
                {
                    DebugConsole.NewMessage($"Performance HTTP rejecting requests at {prefix} because the panel is disabled.");
                    return monitor;
                }
                string tokenMessage = settings.TokenEnabled ? $" Access token is in {PerformanceHttpSettings.FileName}." : "";
                DebugConsole.NewMessage($"Performance HTTP listening at {prefix}.{tokenMessage}");
                return monitor;
            }
            catch (HttpListenerException error) when (OperatingSystem.IsWindows() && error.NativeErrorCode == 5)
            {
                http?.Dispose();
                DebugConsole.AddWarning($"Performance HTTP disabled: access denied. Reserve the URL for the server account from an elevated terminal: netsh http add urlacl url={prefix} user=<server-account>");
            }
            catch (Exception error)
            {
                http?.Dispose();
                // XML parse errors may contain credentials: do not print exception contents.
                DebugConsole.AddWarning($"Performance HTTP disabled ({error.GetType().Name}). Check {PerformanceHttpSettings.FileName}, the HttpContent directory, file permissions and whether its port is already in use.");
            }
            return new ServerPerformanceMonitor(null);
        }

        public void ProcessManagementRequests() => http?.ProcessManagementRequests();

        // Called by the game thread independently of the game's resettable frame stopwatch.
        public void PublishIfDue()
        {
            long now = Stopwatch.GetTimestamp();
            double seconds = (now - previousSample) / (double)Stopwatch.Frequency;
            if (seconds < 1)
            {
                return;
            }
            previousSample = now;
            // Read GC counters near the interval boundary, before gathering process and game data.
            TimeSpan pause = GC.GetTotalPauseDuration();
            long allocated = GC.GetTotalAllocatedBytes();
            var collections = ReadCollections();
            var gc = GC.GetGCMemoryInfo();
            double? latestGcLongestPause = null;
            if (gc.Index != previousGcIndex && gc.Index != 0)
            {
                // Only the latest completed collection has individual pause durations available.
                foreach (var duration in gc.PauseDurations)
                {
                    latestGcLongestPause = Math.Max(latestGcLongestPause ?? 0, duration.TotalMilliseconds);
                }
            }
            previousGcIndex = gc.Index;
            double? cpuCores = null;
            long? workingSet = null;
            try
            {
                process.Refresh();
                TimeSpan cpu = process.TotalProcessorTime;
                if (previousCpu.HasValue)
                {
                    cpuCores = Math.Max(0, (cpu - previousCpu.Value).TotalSeconds / seconds);
                }
                previousCpu = cpu;
                workingSet = process.WorkingSet64;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception || error is InvalidOperationException || error is NotSupportedException)
            {
                previousCpu = null;
            }
            var window = GameMain.PerformanceCounter.Drain(seconds);
            var server = GameMain.Server;
            var session = GameMain.GameSession;
            var peer = server?.ServerPeer;
            long sent = peer?.SentBytes ?? 0;
            long received = peer?.ReceivedBytes ?? 0;
            var collectionRates = new double[collections.Length];
            for (int i = 0; i < collections.Length; i++)
            {
                collectionRates[i] = Math.Max(0, collections[i] - previousCollections[i]) / seconds;
            }
            LatestSnapshot = new ServerPerformanceSnapshot(
                DateTimeOffset.UtcNow,
                initialUptime + (now - startedAt) / (double)Stopwatch.Frequency,
                server?.ServerSettings.ServerName ?? "",
                server?.ConnectedClients.Count ?? 0,
                server?.GameStarted ?? false,
                session?.GameMode?.Paused ?? false,
                server?.GameStarted == true ? session?.RoundDuration ?? 0 : 0,
                Timing.FixedUpdateRate,
                server?.ServerSettings.TickRate ?? 0,
                window.UpdatesPerSecond,
                cpuCores,
                cpuCores * 100 / Environment.ProcessorCount,
                workingSet,
                GC.GetTotalMemory(false),
                collections,
                window.Modules,
                RoundStatus: server?.RoundStatus ?? "loading",
                UploadBytesPerSecond: peer == null ? null : Math.Max(0, sent - previousSent) / seconds,
                DownloadBytesPerSecond: peer == null ? null : Math.Max(0, received - previousReceived) / seconds,
                GcCollectionsPerSecond: collectionRates,
                GcPauseMilliseconds: (pause - previousPause).TotalMilliseconds,
                AllocatedBytesPerSecond: Math.Max(0, allocated - previousAllocated) / seconds,
                MonitorId: monitorId,
                SampleSequence: ++sampleSequence,
                SampleSeconds: seconds,
                LatestGcLongestPauseMilliseconds: latestGcLongestPause);
            previousSent = sent;
            previousReceived = received;
            previousCollections = collections;
            previousPause = pause;
            previousAllocated = allocated;
            if (http?.EntityTimingsRequested == true && server?.GameStarted == true)
            {
                if (ServerEntityTimings.Current is { } timings)
                {
                    http.PublishEntityTimings(LatestSnapshot, timings.Drain());
                }
                else
                {
                    ServerEntityTimings.Current = new ServerEntityTimings();
                }
            }
            else
            {
                ServerEntityTimings.Current = null;
                http?.ClearEntityTimings();
            }
            http?.Publish(LatestSnapshot);
        }

        public void Dispose()
        {
            ServerEntityTimings.Current = null;
            http?.Dispose();
            process.Dispose();
        }
    }
}
