using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx;

namespace LoadTimeProfiler;

/// <summary>Optional reports from mods. Cache the delegates and capture CurrentSession before starting work.</summary>
public static class WorkTiming
{
    /// <summary>Only active Debug measurements return a token. It expires on completion or reconnect.</summary>
#if DEBUG
    public static long CurrentSession => Observation.CurrentSession;
#else
    public static long CurrentSession => 0;
#endif

    /// <summary>
    /// Report one completed operation or active slice in milliseconds. Use stable, non-sensitive
    /// labels such as "reference", "hit", "miss" or "unchanged". The phase is when the report
    /// arrived. Split work at yields to exclude waits. Returns false for stale or invalid reports.
    /// </summary>
    public static bool Record(long session, string plugin, string operation, double elapsedMilliseconds, string outcome)
    {
#if DEBUG
        return session != 0 && Observation.Record(session, plugin, operation, elapsedMilliseconds, outcome);
#else
        return false;
#endif
    }
}

#if DEBUG
// Keep observation outside the original totals. No frame hooks survive the bounded coroutine.
internal static class Observation
{
    internal const int DurationSeconds = 10;
    private const int MaximumGroups = 512;
    private static readonly object Gate = new();
    private static volatile Run? _startup;
    private static volatile Run? _connection;
    private static long _nextToken;

    internal static long CurrentSession => (_connection ?? _startup)?.Token ?? 0L;

    private sealed class Run
    {
        internal readonly ProfileSession Session;
        internal readonly int Generation;
        internal readonly long Token;
        internal readonly double Start;
        internal double? End;
        internal double? Ready;
        internal double? MaxFrame;
        internal int Frames;
        internal int Dropped;
        internal readonly Dictionary<(string Plugin, string Operation, string Outcome, bool After), Timing> Work = new();

        internal Run(ProfileSession session, int generation, long token, double start)
        {
            Session = session;
            Generation = generation;
            Token = token;
            Start = start;
        }
    }

    private sealed class Timing
    {
        internal int Count;
        internal double First, Total, Maximum;
    }

    private static double Now() => Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;

    private static Run? Active(ProfileSession session) =>
        session == ProfileSession.Connection ? _connection : _startup;

    internal static void Begin(ProfileSession session, int generation, double startMilliseconds)
    {
        Run? prior;
        lock (Gate)
        {
            prior = Active(session);
            var run = new Run(session, generation, ++_nextToken, startMilliseconds);
            if (session == ProfileSession.Connection) _connection = run;
            else _startup = run;
        }
        if (prior != null) Publish(prior, "superseded", Now());
    }

    internal static bool Record(long session, string plugin, string operation, double elapsed, string outcome)
    {
        if (!(elapsed >= 0d && elapsed <= double.MaxValue) || !Label(plugin) || !Label(operation) || !Label(outcome))
            return false;

        lock (Gate)
        {
            var run = _connection?.Token == session ? _connection : _startup;
            if (run == null || run.Token != session) return false;
            var key = (plugin, operation, outcome, run.End.HasValue);
            if (!run.Work.TryGetValue(key, out var timing))
            {
                if (run.Work.Count >= MaximumGroups)
                {
                    run.Dropped++;
                    return false;
                }
                run.Work.Add(key, timing = new Timing());
            }
            if (double.IsInfinity(timing.Total + elapsed)) return false;
            if (timing.Count++ == 0) timing.First = elapsed;
            timing.Total += elapsed;
            timing.Maximum = Math.Max(timing.Maximum, elapsed);
            return true;
        }
    }

    private static bool Label(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return false;
        foreach (char c in value)
            if (char.IsControl(c) || c == '\u2028' || c == '\u2029') return false;
        return true;
    }

    // Seal synchronous samples immediately, then let the caller print them below
    // the session overview. Observed sessions publish when their coroutine ends.
    internal static Action? Finish(ProfileSession session, int generation, string result, double endMilliseconds)
    {
        Run? run;
        bool observe = result == "completed" &&
                       (session == ProfileSession.Connection || LoadTimeProfilerPatcher.IsDedicatedServer);
        lock (Gate)
        {
            run = Active(session);
            if (run == null || run.Generation != generation || run.End.HasValue) return null;
            if (!observe)
            {
                Detach(run);
                return () => Publish(run, result, endMilliseconds);
            }
            run.End = endMilliseconds;
        }

        try
        {
            var helper = ThreadingHelper.Instance;
            if (helper == null || helper.StartCoroutine(Watch(run, endMilliseconds)) == null)
                Close(run, "helper unavailable");
        }
        catch (Exception ex)
        {
            Close(run, "observation unavailable (" + ex.GetType().Name + ")");
        }
        return null;
    }

    private static IEnumerator Watch(Run run, double end)
    {
        const double limit = DurationSeconds * 1000d;
        // Sample immediately at SpawnPlayer return, then once per frame only until ready.
        // The first partial frame is excluded from frame-gap statistics.
        double? previousFrame = null;
        bool first = true;
        while (ReferenceEquals(Active(run.Session), run))
        {
            double now = Now();
            bool client = run.Session == ProfileSession.Connection;
            if (client && !run.Ready.HasValue && now - end <= limit)
            {
                try
                {
                    Player? player = Player.m_localPlayer;
                    if (player != null && Heightmap.FindHeightmap(player.transform.position) != null)
                        run.Ready = Math.Max(0d, now - run.Start);
                }
                catch (Exception ex)
                {
                    Close(run, "readiness unavailable (" + ex.GetType().Name + ")");
                    yield break;
                }
            }

            if (!first)
            {
                if (previousFrame.HasValue)
                {
                    run.MaxFrame = Math.Max(run.MaxFrame ?? 0d, now - previousFrame.Value);
                    run.Frames++;
                }
                previousFrame = now;
            }

            // Keep log I/O out of SpawnPlayer even if the initial sample is ready.
            if (!first && now - end >= limit)
            {
                Close(run, client && !run.Ready.HasValue ? "readiness timeout" : "completed");
                yield break;
            }
            first = false;
            yield return null;
        }
    }

    internal static void CancelConnection(string reason)
    {
        var run = _connection;
        if (run?.End != null) Close(run, reason);
    }

    internal static void Shutdown()
    {
        Close(_connection, "shutdown");
        Close(_startup, "shutdown");
    }

    private static void Close(Run? run, string status)
    {
        if (run == null) return;
        lock (Gate)
        {
            if (!ReferenceEquals(Active(run.Session), run)) return;
            Detach(run);
        }
        Publish(run, status, Now());
    }

    private static void Detach(Run run)
    {
        if (run.Session == ProfileSession.Connection) _connection = null;
        else _startup = null;
    }

    private static void Publish(Run run, string status, double now)
    {
        if (!run.End.HasValue && run.Work.Count == 0) return;
        try
        {
            var rows = new ProfileRows(run.Session, run.Generation);
            if (run.End is double end)
            {
                double observed = Math.Max(0d, now - end);
                double? extra = run.Ready - (end - run.Start);
                rows.Fields("observation", ("status", status), ("readySeconds", run.Ready), ("afterSpawnSeconds", extra),
                    ("observedSeconds", observed), ("frames", run.Frames), ("maxFrameSeconds", run.MaxFrame));
            }

            if (run.Work.Count > 0)
            {
                rows.Table("work", "totalSeconds", "count", "firstSeconds", "maxSeconds", "phase", "plugin", "operation", "outcome");
                foreach (var entry in run.Work.OrderByDescending(item => item.Value.Total))
                {
                    var key = entry.Key;
                    Timing timing = entry.Value;
                    rows.Row(timing.Total, timing.Count, timing.First, timing.Maximum, key.After ? "after" : "loading",
                        key.Plugin, key.Operation, key.Outcome);
                }
            }
            if (run.Dropped > 0)
            {
                rows.Table("workDropped", "count");
                rows.Row(run.Dropped);
            }
            rows.Write();
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteWarning("Could not write additional measurements: " + ex.Message);
        }
    }
}
#endif
