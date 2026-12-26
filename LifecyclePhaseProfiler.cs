using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

namespace LoadTimeProfiler;

internal static class LifecyclePhaseProfiler
{
    private static readonly object Lock = new();
    private static readonly List<PhaseContext> ActivePhases = new();
    private static readonly Dictionary<ProfileSession, SessionAggregate> Sessions = new()
    {
        [ProfileSession.Startup] = new SessionAggregate(),
        [ProfileSession.Connection] = new SessionAggregate()
    };
    internal static void BeginTarget(MethodBase target, string label)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        ProfileSessionMask sessions = TimelineProfiler.GetActiveSessionMask();
        if (sessions == ProfileSessionMask.None)
        {
            return;
        }

        lock (Lock)
        {
            ActivePhases.Add(new PhaseContext(target, label, sessions, Stopwatch.GetTimestamp()));
        }
    }

    internal static void EndTarget(MethodBase target)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        long end = Stopwatch.GetTimestamp();
        lock (Lock)
        {
            for (int i = ActivePhases.Count - 1; i >= 0; i--)
            {
                PhaseContext context = ActivePhases[i];
                if (context.Target != target)
                {
                    continue;
                }

                ActivePhases.RemoveAt(i);
                double elapsed = TicksToMilliseconds(end - context.StartTimestamp);
                if ((context.Sessions & ProfileSessionMask.Startup) != 0)
                {
                    Sessions[ProfileSession.Startup].Add(context, elapsed);
                }

                if ((context.Sessions & ProfileSessionMask.Connection) != 0)
                {
                    Sessions[ProfileSession.Connection].Add(context, elapsed);
                }

                return;
            }
        }
    }

    internal static void ResetSession(ProfileSession session)
    {
        lock (Lock)
        {
            Sessions[session].Clear();
        }
    }

    internal static Dictionary<string, double> SnapshotSingleExecutionTimes(ProfileSession session)
    {
        lock (Lock)
        {
            return Sessions[session].SnapshotSingleExecutionTimes();
        }
    }

    internal static void AppendSessionReport(ProfileSession session, ProfileRows rows)
    {
        PhaseTiming[] phases;
        lock (Lock)
        {
            phases = Sessions[session].Snapshot();
        }

        rows.Ranking("World initialization", phases
            .Where(p => p.Label == "WorldGenerator.Initialize" || p.Label == "ObjectDB.UpdateRegisters" ||
                        p.Label.StartsWith("Minimap.", StringComparison.Ordinal))
            .Select(p => (p.Label == "ObjectDB.UpdateRegisters" ? $"{p.Label} ({p.Count} calls)" : p.Label, p.ElapsedMilliseconds)));

        rows.Table("lifecycle", "inclusiveSeconds", "count", "name");
        foreach (PhaseTiming phase in phases.OrderByDescending(value => value.ElapsedMilliseconds))
            rows.Row(phase.ElapsedMilliseconds, phase.Count, phase.Label);
    }

    private static double TicksToMilliseconds(long ticks)
    {
        return ticks * 1000d / Stopwatch.Frequency;
    }

    private sealed class PhaseContext
    {
        internal PhaseContext(MethodBase target, string label, ProfileSessionMask sessions, long startTimestamp)
        {
            Target = target;
            Label = label;
            Sessions = sessions;
            StartTimestamp = startTimestamp;
        }

        internal MethodBase Target { get; }
        internal string Label { get; }
        internal ProfileSessionMask Sessions { get; }
        internal long StartTimestamp { get; }
    }

    private sealed class SessionAggregate
    {
        private readonly Dictionary<string, MutableTiming> _timings = new(StringComparer.Ordinal);

        internal void Clear()
        {
            _timings.Clear();
        }

        internal void Add(PhaseContext context, double elapsedMilliseconds)
        {
            if (!_timings.TryGetValue(context.Label, out MutableTiming timing))
            {
                timing = new MutableTiming();
                _timings[context.Label] = timing;
            }

            timing.Count++;
            timing.ElapsedMilliseconds += elapsedMilliseconds;
        }

        internal PhaseTiming[] Snapshot()
        {
            return _timings
                .Select(pair => new PhaseTiming(
                    pair.Key,
                    pair.Value.Count,
                    pair.Value.ElapsedMilliseconds))
                .ToArray();
        }

        internal Dictionary<string, double> SnapshotSingleExecutionTimes()
        {
            return _timings
                .Where(pair => pair.Value.Count == 1)
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value.ElapsedMilliseconds,
                    StringComparer.Ordinal);
        }

    }

    private sealed class MutableTiming
    {
        internal int Count { get; set; }
        internal double ElapsedMilliseconds { get; set; }
    }

    private readonly struct PhaseTiming
    {
        internal PhaseTiming(
            string label,
            int count,
            double elapsedMilliseconds)
        {
            Label = label;
            Count = count;
            ElapsedMilliseconds = elapsedMilliseconds;
        }

        internal string Label { get; }
        internal int Count { get; }
        internal double ElapsedMilliseconds { get; }
    }
}
