using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Configuration;

namespace LoadTimeProfiler;

internal static class ProfilerLog
{
    private const int MaximumRetainedLogs = 20;
    private const string BackupPrefix = "LogOutput_LTP_";
    private const string TimestampFormat = "yyyy-MM-dd_HH-mm-ss";
    private static readonly object Lock = new();
    private static StreamWriter? _writer;
    // Two fixed-width ASCII fields keep the latest totals visible without rewriting
    // earlier reports. Generation checks protect against delayed reconnect reports.
    private const int SlotWidth = 48;
    private static long _startupSlot, _connectionSlot;
    private static int _latestConnection;
#if DEBUG
    internal static bool VtmCompleted { get; private set; }
#endif

    internal static string FilePath { get; private set; } = Path.Combine(Paths.ConfigPath, "LoadTimeProfiler", "pending.log");

    internal static void BackupLogOutput()
    {
        var folder = new DirectoryInfo(Paths.BepInExRootPath);
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return;
        var previous = new FileInfo(Path.Combine(folder.FullName, "LogOutput.log"));
        if (!previous.Exists || (previous.Attributes & FileAttributes.ReparsePoint) != 0) return;

        // Chainloader may not have bound these keys yet. Read a private snapshot without saving it.
        var core = new ConfigFile(Paths.BepInExConfigPath, saveOnInit: false) { SaveOnConfigSet = false };
        if (!core.Bind("Logging.Disk", "Enabled", true).Value ||
            core.Bind("Logging.Disk", "AppendLog", false).Value) return;

        // Refuse a live writer and finish the copy before exposing it to retention.
        using FileStream source = previous.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length == 0) return;

        string path = CreateUniqueLogPath(folder.FullName, previous.LastWriteTime, BackupPrefix);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        FileStream destination = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (destination) source.CopyTo(destination);
            File.Move(temporary, path);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }

        // The BepInEx root is shared. Keep this copy even if the system clock went backwards.
        var older = folder.GetFiles(BackupPrefix + "*.log").Where(file =>
            file.FullName != path && (file.Attributes & FileAttributes.ReparsePoint) == 0 && IsBackupName(file.Name));
        RetainNewestLogs(older, MaximumRetainedLogs - 1);
    }

    private static bool IsBackupName(string name)
    {
        const string pattern = @"\A" + BackupPrefix + @"(.{19})(?:_(?:[2-9]|[1-9][0-9]+))?\.log\z";
        Match match = Regex.Match(name, pattern);
        return match.Success && DateTime.TryParseExact(match.Groups[1].Value, TimestampFormat,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    internal static void Initialize()
    {
        lock (Lock)
        {
            DisposeWriter();
            DateTime sessionStarted = DateTime.Now;
            string logDirectory = Path.Combine(Paths.ConfigPath, "LoadTimeProfiler");
            try
            {
                Directory.CreateDirectory(logDirectory);
#if DEBUG
                VtmCompleted = false;
                if (!LoadTimeProfilerPatcher.VtmProfile)
#endif
                    RetainNewestLogs(new DirectoryInfo(logDirectory).GetFiles("*.log"), MaximumRetainedLogs - 1);
                FilePath = CreateUniqueLogPath(logDirectory, sessionStarted);
                FileStream stream = new(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(stream, new UTF8Encoding(false))
                {
                    AutoFlush = true
                };

                _writer.WriteLine($"{LoadTimeProfilerPatcher.ModName} {LoadTimeProfilerPatcher.ModVersion}");
                _writer.WriteLine($"Session: {sessionStarted:yyyy-MM-dd HH:mm:ss zzz}");
                _writer.WriteLine();
                _latestConnection = 0;
                _startupSlot = ReserveTotal(_writer, LoadTimeProfilerPatcher.IsDedicatedServer ? "Server Startup" : "Start to Lobby");
                _connectionSlot = LoadTimeProfilerPatcher.IsDedicatedServer ? -1 : ReserveTotal(_writer, "Lobby to World (latest)");
                _writer.WriteLine();
                _writer.WriteLine("Stages include waits. Mod times overlap stages. Do not add them to the total.");
                bool detailed = LoadTimeProfilerPatcher.DetailedProfilingEnabled;
                _writer.WriteLine($"Mod lists show up to 10 entries of {(detailed ? "0.01" : "0.10")} s or more. Callbacks cover ObjectDB and ZNetScene Awake.");
                if (detailed)
                {
                    _writer.WriteLine("Report format: 2");
                    _writer.WriteLine("Build: Detailed");
                    _writer.WriteLine($"BepInEx: {typeof(BaseUnityPlugin).Assembly.GetName().Version}");
                }
                _writer.WriteLine();
            }
            catch (Exception ex)
            {
                DisposeWriter();
                LoadTimeProfilerPatcher.LogError($"Could not create profiler log '{FilePath}': {ex.Message}");
            }
        }
    }

    private static long ReserveTotal(StreamWriter writer, string label)
    {
        writer.Write(label.PadRight(26));
        writer.Flush();
        long offset = writer.BaseStream.Position;
        writer.WriteLine("--".PadRight(SlotWidth));
        return offset;
    }

    internal static void UpdateTotal(ProfileSession session, int generation, string value, bool completed)
    {
        lock (Lock)
        {
            if (_writer == null) return;
            bool connection = session == ProfileSession.Connection;
            long offset = connection ? _connectionSlot : _startupSlot;
            if (offset < 0 || (connection && generation < _latestConnection)) return;
            if (connection) _latestConnection = generation;
            try
            {
                byte[] field = Encoding.ASCII.GetBytes(value.PadRight(SlotWidth));
                _writer.BaseStream.Position = offset;
                _writer.BaseStream.Write(field, 0, SlotWidth);
                _writer.BaseStream.Seek(0, SeekOrigin.End);
                _writer.Flush();
#if DEBUG
                if (completed && LoadTimeProfilerPatcher.VtmProfile && connection != LoadTimeProfilerPatcher.IsDedicatedServer)
                    VtmCompleted = true;
#endif
            }
            catch (Exception ex)
            {
                LoadTimeProfilerPatcher.LogWarning($"Could not update loading totals: {ex.Message}");
                DisposeWriter();
            }
        }
    }

    private static string CreateUniqueLogPath(string directory, DateTime timestamp, string prefix = "")
    {
        string baseName = prefix + timestamp.ToString(TimestampFormat, CultureInfo.InvariantCulture);
        string path = Path.Combine(directory, baseName + ".log");
        for (int suffix = 2; File.Exists(path); suffix++)
        {
            path = Path.Combine(directory, baseName + "_" + suffix + ".log");
        }

        return path;
    }

    private static void RetainNewestLogs(IEnumerable<FileInfo> files, int maximumExistingLogs)
    {
        FileInfo[] logs = files
            .OrderBy(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.Name, StringComparer.Ordinal)
            .ToArray();
        int removeCount = Math.Max(0, logs.Length - maximumExistingLogs);
        for (int i = 0; i < removeCount; i++)
        {
            try
            {
                logs[i].Delete();
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    internal static void WriteLine(string text)
    {
        lock (Lock)
        {
            if (_writer == null)
            {
                return;
            }

            try
            {
                _writer.WriteLine(text);
            }
            catch (Exception ex)
            {
                LoadTimeProfilerPatcher.LogWarning($"Could not write profiler log: {ex.Message}");
                DisposeWriter();
            }
        }
    }

    internal static void WriteWarning(string text)
    {
        WriteLine(text);
        if (!LoadTimeProfilerPatcher.ProfilingEnabled)
        {
            LoadTimeProfilerPatcher.LogWarning(text);
        }
    }

    private static void DisposeWriter()
    {
        try
        {
            _writer?.Dispose();
        }
        catch
        {
        }

        _writer = null;
    }
}
