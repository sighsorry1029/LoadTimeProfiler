using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx;

namespace LoadTimeProfiler;

internal enum ProfileSession
{
    Startup,
    Connection
}

[Flags]
internal enum ProfileSessionMask
{
    None = 0,
    Startup = 1,
    Connection = 2
}

internal static class TimelineProfiler
{
    private static readonly object Lock = new();
    private static readonly SessionState Startup = new(ProfileSession.Startup, "Start to Lobby");
    private static readonly SessionState Connection = new(ProfileSession.Connection, "Lobby to World");
    private static double _patcherStartMilliseconds;
    private static ModSettings? _patcherStartSettings;

    internal static void CapturePatcherStart()
    {
        lock (Lock)
        {
            if (_patcherStartMilliseconds <= 0d)
            {
                _patcherStartMilliseconds = NowMilliseconds();
                if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
                    _patcherStartSettings = LoadTimeProfilerPatcher.Configuration?.Snapshot;
            }
        }
    }

    internal static void BeginStartup(bool dedicatedServer)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
            LifecyclePhaseProfiler.ResetSession(ProfileSession.Startup);
        ChainloaderProfiler.ResetSession();
        if (dedicatedServer)
        {
            DeepLobbyAttributionProfiler.ResetSession();
        }

        double started;
        lock (Lock)
        {
            double now = NowMilliseconds();
            started = _patcherStartMilliseconds > 0d ? _patcherStartMilliseconds : now;
            Startup.Begin(started, dedicatedServer ? "Server Startup" : "Start to Lobby", _patcherStartSettings);
            Startup.AddMilestone("LoadTimeProfiler.Patcher.Patch", started);
            Startup.AddMilestone("LoadTimeProfiler.Patcher initialized", now);
        }
        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
            Observation.Begin(ProfileSession.Startup, Startup.Generation, started);
    }

    internal static bool BeginConnection(string label, bool restartActive)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled) return false;
        if (restartActive) CancelConnection("superseded by " + label);
        if (IsActive(ProfileSession.Connection)) return false;

        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
            LifecyclePhaseProfiler.ResetSession(ProfileSession.Connection);
        DeepLobbyAttributionProfiler.ResetSession();
        double now = NowMilliseconds();
        int generation;
        lock (Lock)
        {
            if (Connection.Active) return false;
            Connection.Begin(now);
            generation = Connection.Generation;
            Connection.AddMilestone(label, now);
        }
        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled)
            Observation.Begin(ProfileSession.Connection, generation, now);
        LoadingWorkProfiler.Begin(ProfileSession.Connection, now);
        return true;
    }

    internal static void MarkStartup(string label)
    {
        Mark(Startup, label);
    }

    internal static void MarkConnection(string label)
    {
        Mark(Connection, label);
    }

    internal static bool IsActive(ProfileSession session)
    {
        lock (Lock)
        {
            return GetState(session).Active;
        }
    }

    internal static ProfileSessionMask GetActiveSessionMask()
    {
        lock (Lock)
        {
            ProfileSessionMask mask = ProfileSessionMask.None;
            if (Startup.Active)
            {
                mask |= ProfileSessionMask.Startup;
            }

            if (Connection.Active)
            {
                mask |= ProfileSessionMask.Connection;
            }

            return mask;
        }
    }

    internal static double GetElapsedSincePatcherStart()
    {
        lock (Lock)
        {
            return _patcherStartMilliseconds <= 0d
                ? 0d
                : Math.Max(0d, NowMilliseconds() - _patcherStartMilliseconds);
        }
    }

    internal static void CompleteStartup(string label)
    {
        Finish(Startup, label, "completed");
    }

    internal static void AbortStartup(string label)
    {
        Finish(Startup, label, "aborted");
    }

    internal static void CompleteConnection(string label)
    {
        Finish(
            Connection,
            label,
            "completed",
            deferReport: true);
    }

    internal static void AbortConnection(string label)
    {
        MarkConnectionFailureDecision(label);
        Finish(Connection, label, "failed");
    }

    internal static void CancelConnection(string label)
    {
        bool failureWasAlreadyDecided;
        lock (Lock)
        {
            failureWasAlreadyDecided = Connection.HasFailureDecision;
        }

        Finish(
            Connection,
            label,
            failureWasAlreadyDecided ? "failed" : "cancelled");
    }

    internal static void MarkConnectionFailureDecision(string reason)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        lock (Lock)
        {
            if (Connection.Active)
            {
                Connection.MarkFailureDecision(NowMilliseconds(), reason);
            }
        }
    }

    internal static void MarkConnectionLogoutCandidate(string observation)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        lock (Lock)
        {
            if (Connection.Active)
            {
                Connection.MarkLogoutCandidate(
                    NowMilliseconds(),
                    observation);
            }
        }
    }

    internal static void ConfirmConnectionFailureDecision(string reason)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        lock (Lock)
        {
            if (Connection.Active)
            {
                Connection.ConfirmFailureDecision(
                    NowMilliseconds(),
                    reason);
            }
        }
    }

    private static void Mark(SessionState state, string label)
    {
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            return;
        }

        lock (Lock)
        {
            if (state.Active)
            {
                state.AddMilestoneOnce(label, NowMilliseconds());
            }
        }
    }

    private static void Finish(
        SessionState state,
        string label,
        string result,
        bool deferReport = false)
    {
        SessionSnapshot snapshot;
        double now;
        lock (Lock)
        {
            if (!state.Active)
            {
                return;
            }

            now = NowMilliseconds();
            state.AddMilestone(label, now);
            snapshot = state.Complete(now, result);
        }

        Action? writeWork = LoadTimeProfilerPatcher.DetailedProfilingEnabled
            ? Observation.Finish(snapshot.Session, snapshot.Generation, result, now)
            : null;
        if (snapshot.Work != null)
        {
            if (snapshot.Role == "dedicated" && result == "completed" &&
                snapshot.Work.ObserveReady(() => WriteReportSafely(snapshot)))
                return;
            snapshot.Work.Stop();
        }

        if (deferReport &&
            TryDeferReport(snapshot))
        {
            return;
        }

        WriteReportSafely(snapshot);
        writeWork?.Invoke();
    }

    private static bool TryDeferReport(
        SessionSnapshot snapshot)
    {
        try
        {
            ThreadingHelper? helper = ThreadingHelper.Instance;
            if (helper == null)
            {
                return false;
            }

            // A two-stage queue guarantees that report work cannot run in the
            // same ThreadingHelper.Update that first observes this request.
            // The helper is BepInEx-owned and DontDestroyOnLoad, so the report
            // is not tied to the current Game/scene object's lifetime.
            helper.StartSyncInvoke(
                () => QueueDeferredReportSecondStage(snapshot));
            return true;
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteLine(
                "Could not defer the completed connection report: " +
                ex.Message);
            return false;
        }
    }

    private static void QueueDeferredReportSecondStage(
        SessionSnapshot snapshot)
    {
        try
        {
            ThreadingHelper? helper = ThreadingHelper.Instance;
            if (helper == null)
            {
                WriteReportSafely(snapshot);
                return;
            }

            helper.StartSyncInvoke(
                () => WriteReportSafely(snapshot));
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteLine(
                "Could not queue the second deferred report stage: " +
                ex.Message);
            WriteReportSafely(snapshot);
        }
    }

    private static void WriteReportSafely(
        SessionSnapshot snapshot)
    {
        try
        {
            WriteReport(snapshot);
        }
        catch (Exception ex)
        {
            ProfilerLog.WriteLine(
                "Could not assemble " +
                snapshot.Name +
                " report: " +
                ex);
            LoadTimeProfilerPatcher.LogError(
                "Could not assemble " +
                snapshot.Name +
                " report: " +
                ex.Message);
        }
    }

    private static void WriteReport(SessionSnapshot snapshot)
    {
        bool reportDataCurrent = IsReportDataCurrent(snapshot);
        var rows = new ProfileRows(snapshot.Session, snapshot.Generation);
        string time = FormatTiming(snapshot.TotalMilliseconds);
        string status = snapshot.Result == "completed" ? "" : "    " + snapshot.Result;
        rows.Line($"{snapshot.Name}    {time}    {snapshot.Role}{status}");
        if (!string.IsNullOrEmpty(snapshot.FailureReason)) rows.Line("Reason: " + snapshot.FailureReason);
        if (snapshot.Result == "failed" && snapshot.FailureDecisionMilliseconds is double detected)
            rows.Line($"Failure detected after {FormatTiming(detected)}. Return took {FormatTiming(Math.Max(0d, snapshot.TotalMilliseconds - detected))}.");
        if (!reportDataCurrent) rows.Line("A newer session started before the mod breakdown was available.");
        AppendStages(rows, snapshot);
        bool detailed = LoadTimeProfilerPatcher.DetailedProfilingEnabled;
        if (detailed) AppendDetailedSummary(rows, snapshot, reportDataCurrent);
        if (reportDataCurrent)
        {
            if (snapshot.Session == ProfileSession.Startup)
                ChainloaderProfiler.AppendStartupReport(rows);

            if (detailed) LifecyclePhaseProfiler.AppendSessionReport(snapshot.Session, rows);
            if (snapshot.Session == ProfileSession.Connection || LoadTimeProfilerPatcher.IsDedicatedServer)
                DeepLobbyAttributionProfiler.AppendReport(rows);
        }

        if (detailed) AppendConfiguration(rows, snapshot, reportDataCurrent);
        snapshot.Work?.AppendReport(rows);
        rows.Write();
        ProfilerLog.UpdateTotal(snapshot.Session, snapshot.Generation, time + status, snapshot.Result == "completed");
        LoadTimeProfilerPatcher.LogInfo($"{snapshot.Name} profile {snapshot.Result}: {time}. See {ProfilerLog.FilePath}.");
    }

    private static void AppendDetailedSummary(ProfileRows rows, SessionSnapshot snapshot, bool reportDataCurrent)
    {
        var lifecycleExecutionTimes = reportDataCurrent
            ? LifecyclePhaseProfiler.SnapshotSingleExecutionTimes(snapshot.Session)
            : new Dictionary<string, double>();
        string entry = snapshot.Milestones.Length > 0 ? snapshot.Milestones[0].Label : "unknown";
        string role = snapshot.Role;
        string game = "unknown";
        try
        {
            game = global::Version.GetVersionString(false);
        }
        catch (Exception) { /* Metadata can be unavailable during a failed transition. */ }
        double? decision = snapshot.Result == "failed"
            ? snapshot.FailureDecisionMilliseconds ?? snapshot.TotalMilliseconds
            : snapshot.FailureDecisionMilliseconds;
        rows.Fields("summary", ("profile", snapshot.Name), ("result", snapshot.Result), ("totalSeconds", snapshot.TotalMilliseconds),
            ("entry", entry), ("role", role), ("game", game), ("profiler", LoadTimeProfilerPatcher.ModVersion),
            ("mode", "Detailed"), ("detailsCurrent", reportDataCurrent),
            ("localizationConfigured", LoadTimeProfilerPatcher.LocalizationCacheEnabled),
            ("coalescingConfigured", LoadTimeProfilerPatcher.ConfigWriteCoalescingEnabled),
            ("observationSeconds", Observation.DurationSeconds),
            ("configChanged", snapshot.StartSettings?.Revision != snapshot.EndSettings?.Revision),
            ("failureDecisionSeconds", decision), ("failure", snapshot.FailureReason),
            ("afterDecisionSeconds", decision.HasValue ? Math.Max(0d, snapshot.TotalMilliseconds - decision.Value) : (double?)null));

        AppendMilestones(rows, snapshot.Milestones, lifecycleExecutionTimes);
    }

    private static void AppendConfiguration(ProfileRows rows, SessionSnapshot snapshot, bool reportDataCurrent)
    {
        string? startPolicy = snapshot.StartSettings?.Logging.Description;
        string? endPolicy = snapshot.EndSettings?.Logging.Description;
        if (startPolicy != endPolicy)
        {
            rows.Table("logging", "phase", "policy");
            rows.Row("start", startPolicy);
            rows.Row("end", endPolicy);
        }

        if (reportDataCurrent && snapshot.Session == ProfileSession.Startup)
        {
            rows.Table("pluginVersion", "guid", "version");
            foreach (var info in BepInEx.Bootstrap.Chainloader.PluginInfos.Values
                         .Where(p => p?.Metadata != null).OrderBy(p => p.Metadata.GUID, StringComparer.Ordinal))
                rows.Row(info.Metadata.GUID, info.Metadata.Version?.ToString());
        }
    }

    private static bool IsReportDataCurrent(
        SessionSnapshot snapshot)
    {
        lock (Lock)
        {
            return GetState(snapshot.Session).Generation ==
                   snapshot.Generation;
        }
    }

    private static void AppendStages(ProfileRows rows, SessionSnapshot snapshot)
    {
        var stages = new List<(string Name, double Ms)>();
        var points = snapshot.Milestones;
        for (int i = 1; i < points.Length; i++)
        {
            double ms = points[i].ElapsedMilliseconds - points[i - 1].ElapsedMilliseconds;
            if (ms >= 10) stages.Add((StageName(points[i - 1].Label, points[i].Label), ms));
        }

        rows.Line("");
        rows.Line("[Stages]");
        double other = snapshot.TotalMilliseconds;
        foreach (var stage in stages.OrderByDescending(s => s.Ms).Take(5))
        {
            rows.Stage(stage.Name, stage.Ms, snapshot.TotalMilliseconds);
            other -= stage.Ms;
        }
        if (other >= 0.000001 || stages.Count == 0)
            rows.Stage("Other", Math.Max(0, other), snapshot.TotalMilliseconds);
    }

    // These are intervals between milestones, including any waits. Avoid assigning
    // the whole interval to the method or mod that happened to start it.
    private static string StageName(string from, string to) => (from, to) switch
    {
        ("LoadTimeProfiler.Patcher.Patch", "LoadTimeProfiler.Patcher initialized") => "Profiler initialization",
        ("LoadTimeProfiler.Patcher initialized", "BepInEx.Chainloader.Start") => "Preparing the plugin loader",
        ("FejdStartup.SetupObjectDB", "FejdStartup.Start complete") => "Object database setup to menu ready",
        ("FejdStartup.SetupGui", "FejdStartup.SetupObjectDB") => "Main menu interface setup",
        ("Game.SpawnPlayer", "Game.SpawnPlayer returned") => "Player spawn",
        ("ZNetScene.Awake", "ObjectDB.Awake") => "Network scene setup",
        ("ZoneSystem.Start", "DungeonDB.Start") => "Zone setup to dungeon initialization",
        ("BepInEx.Chainloader.Start", "BepInEx.Chainloader.Start complete") => "BepInEx plugin loading",
        ("BepInEx.Chainloader.Start complete", "FejdStartup.Awake") => "Waiting for main menu initialization",
        ("FejdStartup.Awake", "FejdStartup.Start") => "Main menu initialization",
        ("Game.RequestRespawn", "Game.SpawnPlayer") => "Waiting for player spawn",
        ("DungeonDB.Start", "ZNet.Start") => "Dungeon setup to network startup",
        ("ZNet.Start", "Game.RequestRespawn") => "Network startup to spawn request",
        ("ZNet.Awake", "ZNetScene.Awake") => "Network initialization",
        ("ObjectDB.Awake", "Game.Start") => "Object database setup to game start",
        ("FejdStartup.TransitionToMainScene", "FejdStartup.LoadMainScene") => "World transition",
        _ => from + " to " + to
    };

    private static void AppendMilestones(ProfileRows rows, Milestone[] milestones,
        IReadOnlyDictionary<string, double> lifecycleExecutionTimes)
    {
        rows.Table("milestone", "atSeconds", "toNextSeconds", "executionSeconds", "remainingSeconds", "name");
        for (int i = 0; i < milestones.Length; i++)
        {
            Milestone current = milestones[i];
            double? interval = i + 1 < milestones.Length
                ? Math.Max(0d, milestones[i + 1].ElapsedMilliseconds - current.ElapsedMilliseconds)
                : (double?)null;
            double? execution = null;
            if (interval.HasValue && lifecycleExecutionTimes.TryGetValue(current.Label, out double elapsed) &&
                elapsed <= interval.Value)
                execution = Math.Max(0d, elapsed);
            rows.Row(current.ElapsedMilliseconds, interval, execution, interval - execution, current.Label);
        }
    }


    private static SessionState GetState(ProfileSession session)
    {
        return session == ProfileSession.Startup ? Startup : Connection;
    }

    private static double NowMilliseconds()
    {
        return Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency;
    }

    internal static string FormatTiming(double milliseconds) => ProfileRows.Time(milliseconds);

    private sealed class SessionState
    {
        private readonly List<Milestone> _milestones = new();
        private readonly HashSet<string> _seenMilestones = new(StringComparer.Ordinal);
        private double? _failureDecisionMilliseconds;
        private string? _failureReason;
        private double? _logoutCandidateMilliseconds;
        private string? _logoutCandidateObservation;
        private ModSettings? _startSettings;

        internal SessionState(ProfileSession session, string name)
        {
            Session = session;
            Name = name;
        }

        internal ProfileSession Session { get; }
        internal string Name { get; private set; }
        internal bool Active { get; private set; }
        internal bool HasFailureDecision => _failureDecisionMilliseconds.HasValue;
        internal int Generation { get; private set; }
        private double StartMilliseconds { get; set; }

        internal void Begin(double startMilliseconds, string? name = null, ModSettings? startSettings = null)
        {
            if (!string.IsNullOrEmpty(name))
            {
                Name = name!;
            }

            Generation++;
            Active = true;
            StartMilliseconds = startMilliseconds;
            _milestones.Clear();
            _seenMilestones.Clear();
            _failureDecisionMilliseconds = null;
            _failureReason = null;
            _logoutCandidateMilliseconds = null;
            _logoutCandidateObservation = null;
            _startSettings = LoadTimeProfilerPatcher.DetailedProfilingEnabled
                ? startSettings ?? LoadTimeProfilerPatcher.Configuration?.Snapshot
                : null;
        }

        internal void AddMilestoneOnce(string label, double absoluteMilliseconds)
        {
            if (_seenMilestones.Add(label))
            {
                AddMilestone(label, absoluteMilliseconds);
            }
        }

        internal void AddMilestone(string label, double absoluteMilliseconds)
        {
            _seenMilestones.Add(label);
            _milestones.Add(new Milestone(label, Math.Max(0d, absoluteMilliseconds - StartMilliseconds)));
        }

        internal void MarkFailureDecision(
            double absoluteMilliseconds,
            string reason)
        {
            if (_failureDecisionMilliseconds.HasValue)
            {
                return;
            }

            _failureDecisionMilliseconds = Math.Max(
                0d,
                absoluteMilliseconds - StartMilliseconds);
            _failureReason = reason;
            AddMilestone(
                "Connection failure decided: " + reason,
                absoluteMilliseconds);
        }

        internal void MarkLogoutCandidate(
            double absoluteMilliseconds,
            string observation)
        {
            if (_logoutCandidateMilliseconds.HasValue)
            {
                return;
            }

            _logoutCandidateMilliseconds = Math.Max(
                0d,
                absoluteMilliseconds - StartMilliseconds);
            _logoutCandidateObservation = observation;
        }

        internal void ConfirmFailureDecision(
            double absoluteMilliseconds,
            string reason)
        {
            if (_failureDecisionMilliseconds.HasValue)
            {
                return;
            }

            _failureDecisionMilliseconds =
                _logoutCandidateMilliseconds ??
                Math.Max(0d, absoluteMilliseconds - StartMilliseconds);
            _failureReason = _logoutCandidateObservation == null
                ? reason
                : reason + " (logout first observed as " +
                  _logoutCandidateObservation + ")";
            AddMilestone(
                "Connection failure confirmed: " + reason,
                absoluteMilliseconds);
        }

        internal SessionSnapshot Complete(double absoluteMilliseconds, string result)
        {
            Active = false;
            double total = Math.Max(0d, absoluteMilliseconds - StartMilliseconds);
            return new SessionSnapshot(
                Session,
                Name,
                result,
                total,
                Generation,
                _milestones.ToArray(),
                _failureDecisionMilliseconds,
                _failureReason,
                _startSettings,
                LoadTimeProfilerPatcher.DetailedProfilingEnabled ? LoadTimeProfilerPatcher.Configuration?.Snapshot : null);
        }
    }

    private readonly struct SessionSnapshot
    {
        internal SessionSnapshot(
            ProfileSession session,
            string name,
            string result,
            double totalMilliseconds,
            int generation,
            Milestone[] milestones,
            double? failureDecisionMilliseconds,
            string? failureReason,
            ModSettings? startSettings,
            ModSettings? endSettings)
        {
            Session = session;
            Role = CaptureRole(session);
            Work = LoadingWorkProfiler.For(session);
            Name = name;
            Result = result;
            TotalMilliseconds = totalMilliseconds;
            Generation = generation;
            Milestones = milestones;
            FailureDecisionMilliseconds = failureDecisionMilliseconds;
            FailureReason = failureReason;
            StartSettings = startSettings;
            EndSettings = endSettings;
        }

        internal ProfileSession Session { get; }
        internal LoadingWorkProfiler? Work { get; }
        internal string Name { get; }
        // Reports can be deferred until after logout or a new connection.
        private static string CaptureRole(ProfileSession session)
        {
            if (LoadTimeProfilerPatcher.IsDedicatedServer) return "dedicated";
            try
            {
                if (session == ProfileSession.Connection && ZNet.instance != null)
                    return ZNet.instance.IsServer() ? "host" : "remote";
            }
            catch (Exception) { /* A failed connection can lose its network instance. */ }
            return "client";
        }

        internal string Role { get; }
        internal string Result { get; }
        internal double TotalMilliseconds { get; }
        internal int Generation { get; }
        internal Milestone[] Milestones { get; }
        internal double? FailureDecisionMilliseconds { get; }
        internal string? FailureReason { get; }
        internal ModSettings? StartSettings { get; }
        internal ModSettings? EndSettings { get; }
    }

    private readonly struct Milestone
    {
        internal Milestone(string label, double elapsedMilliseconds)
        {
            Label = label;
            ElapsedMilliseconds = elapsedMilliseconds;
        }

        internal string Label { get; }
        internal double ElapsedMilliseconds { get; }
    }
}
