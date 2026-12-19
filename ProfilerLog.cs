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
    private static readonly object Lock = new();
    private static StreamWriter? _writer;

    internal static string FilePath { get; private set; } = Path.Combine(Paths.ConfigPath, "LoadTimeProfiler", "pending.log");

    internal static void BackupLogOutput()
    {
        var previous = new FileInfo(Path.Combine(Paths.BepInExRootPath, "LogOutput.log"));
        if (!previous.Exists || (previous.Attributes & FileAttributes.ReparsePoint) != 0) return;

        // Chainloader may not have bound these keys yet. Read a private snapshot without saving it.
        var core = new ConfigFile(Paths.BepInExConfigPath, saveOnInit: false) { SaveOnConfigSet = false };
        if (!core.Bind("Logging.Disk", "Enabled", true).Value ||
            core.Bind("Logging.Disk", "AppendLog", false).Value) return;

        // Refuse a live writer and finish the copy before exposing it to retention.
        using FileStream source = previous.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length == 0) return;
        DirectoryInfo parent = Directory.CreateDirectory(Path.Combine(Paths.ConfigPath, "LoadTimeProfiler"));
        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return;
        DirectoryInfo folder = parent.CreateSubdirectory("LogOutput");
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return;

        string path = CreateUniqueLogPath(folder.FullName, previous.LastWriteTime, "LogOutput_");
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

        const string backupName = @"^LogOutput_[0-9]{4}-[0-9]{2}-[0-9]{2}_[0-9]{2}-[0-9]{2}-[0-9]{2}(?:_[0-9]+)?\.log$";
        var backups = folder.GetFiles("LogOutput_*.log").Where(file => Regex.IsMatch(file.Name, backupName));
        RetainNewestLogs(backups, MaximumRetainedLogs);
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
                RetainNewestLogs(new DirectoryInfo(logDirectory).GetFiles("*.log"), MaximumRetainedLogs - 1);
                FilePath = CreateUniqueLogPath(logDirectory, sessionStarted);
                FileStream stream = new(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(stream, new UTF8Encoding(false))
                {
                    AutoFlush = true
                };
            }
            catch (Exception ex)
            {
                DisposeWriter();
                LoadTimeProfilerPatcher.LogError($"Could not create profiler log '{FilePath}': {ex.Message}");
            }
        }
    }

    private static string CreateUniqueLogPath(string directory, DateTime timestamp, string prefix = "")
    {
        string baseName = prefix + timestamp.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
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
