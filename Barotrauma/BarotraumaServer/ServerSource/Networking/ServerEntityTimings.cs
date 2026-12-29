using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;

namespace Barotrauma
{
    // The game thread switches windows only between simulation steps, after water jobs join.
    internal sealed class ServerEntityTimings
    {
        public static ServerEntityTimings Current { get; set; }

        internal readonly record struct Row(ushort Id, ulong CreationIndex, string Type, string Identifier,
            ushort? SubmarineId, int Calls, double TotalMicroseconds, double MaxMicroseconds);

        private sealed class Counter
        {
            public int Calls;
            public long Total, Max, BeforeWater;
        }

        // Jobs can insert different entities concurrently. Each entity has one writer at a time.
        // Temporary gaps may have freed their ID, and IDs can be reused within a single window.
        private readonly ConcurrentDictionary<Entity, Counter> counters = new(ReferenceEqualityComparer.Instance);

        public readonly struct Measurement : IDisposable
        {
            private readonly Counter counter;
            private readonly bool beforeWater;
            private readonly long start;

            internal Measurement(ServerEntityTimings owner, Entity entity, bool beforeWater)
            {
                counter = owner.counters.GetOrAdd(entity, static _ => new Counter());
                this.beforeWater = beforeWater;
                start = Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                if (counter == null) { return; }
                long elapsed = Stopwatch.GetTimestamp() - start;
                if (beforeWater)
                {
                    // Count the two batch phases as one Hull.Update, excluding queue time.
                    counter.BeforeWater = elapsed;
                    return;
                }
                elapsed += counter.BeforeWater;
                counter.BeforeWater = 0;
                counter.Calls++;
                counter.Total += elapsed;
                counter.Max = Math.Max(counter.Max, elapsed);
            }
        }

        public static Measurement Measure(Entity entity, bool beforeWater = false) =>
            Current is { } owner ? new Measurement(owner, entity, beforeWater) : default;

        public List<Row> Drain()
        {
            // Keep unscheduled entities and static objects out of the hot counter table.
            var rows = new List<Row>(Entity.EntityCount + counters.Count);
            foreach (var entity in Entity.GetEntities())
            {
                if (!counters.ContainsKey(entity)) { rows.Add(CreateRow(entity, null)); }
            }
            foreach (var (entity, counter) in counters)
            {
                rows.Add(CreateRow(entity, counter));
            }
            counters.Clear();
            return rows;
        }

        private static Row CreateRow(Entity entity, Counter counter)
        {
            double us = 1_000_000.0 / Stopwatch.Frequency;
            string identifier = entity switch
            {
                Character character => character.SpeciesName.Value,
                Submarine sub => sub.Info?.Name,
                Hull hull => hull.RoomName,
                MapEntity map => map.Prefab?.Identifier.Value,
                _ => null
            };
            return new Row(entity.ID, entity.CreationIndex, entity.GetType().Name,
                identifier ?? "", entity.Submarine?.ID, counter?.Calls ?? 0,
                (counter?.Total ?? 0) * us, (counter?.Max ?? 0) * us);
        }
    }
}
