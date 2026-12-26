using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BepInEx.Logging;

namespace LoadTimeProfiler;

[Flags]
public enum LogGroups
{
    None = 0,
    [Description("Fatal + Error")] Errors = 1,
    [Description("Warning")] Warnings = 2,
    [Description("Message + Info")] Information = 4,
    [Description("Debug")] Debug = 8
}

internal sealed class LogPolicy
{
    internal const LogGroups DefaultGroups = LogGroups.Errors | LogGroups.Warnings;
    internal const LogGroups EveryGroup = LogGroups.Errors | LogGroups.Warnings | LogGroups.Information | LogGroups.Debug;
    private static readonly LogLevel[] SeverityMasks = CreateSeverityMasks();
    private readonly Dictionary<string, LogGroups> _mods;
    private readonly bool _failOpen;

    internal LogPolicy(Dictionary<string, LogGroups> mods, bool failOpen = false)
    {
        _failOpen = failOpen;
        _mods = new Dictionary<string, LogGroups>(mods, StringComparer.Ordinal);

        StringBuilder description = new();
        if (failOpen) description.Append("configuration unavailable: all logs pass; ");
        description.Append("default groups=").Append(DefaultGroups).Append("; Unity/unmapped=pass; mods=[");
        List<string> names = new(_mods.Keys);
        names.Sort(StringComparer.Ordinal);
        for (int i = 0; i < names.Count; i++)
        {
            if (i > 0) description.Append("; ");
            description.Append(names[i]).Append('=').Append(_mods[names[i]]);
        }

        Description = description.Append(']').ToString();
    }

    internal string Description { get; }

    internal LogGroups GetModGroups(string guid) => _failOpen ? EveryGroup :
        _mods.TryGetValue(guid, out LogGroups groups) ? groups : DefaultGroups;

    internal bool Allows(string? guid, LogLevel level)
    {
        if (_failOpen || guid == null) return true;
        LogGroups groups = GetModGroups(guid);
        if (groups == EveryGroup) return true;
        return (level & SeverityMasks[(int)groups]) != 0;
    }

    private static LogLevel[] CreateSeverityMasks()
    {
        LogLevel[] masks = new LogLevel[16];
        for (int index = 0; index < masks.Length; index++)
        {
            LogGroups groups = (LogGroups)index;
            if ((groups & LogGroups.Errors) != 0) masks[index] |= LogLevel.Fatal | LogLevel.Error;
            if ((groups & LogGroups.Warnings) != 0) masks[index] |= LogLevel.Warning;
            if ((groups & LogGroups.Information) != 0) masks[index] |= LogLevel.Message | LogLevel.Info;
            if ((groups & LogGroups.Debug) != 0) masks[index] |= LogLevel.Debug;
        }
        return masks;
    }

    internal bool HasSameValues(LogPolicy other)
    {
        if (_failOpen != other._failOpen || _mods.Count != other._mods.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, LogGroups> mod in _mods)
        {
            if (!other._mods.TryGetValue(mod.Key, out LogGroups groups) || groups != mod.Value)
            {
                return false;
            }
        }

        return true;
    }
}

public enum ProfilingMode
{
    Off,
    Basic,
    Standard,
    Detailed
}

[Flags]
public enum ExperimentalOptimizations
{
    None = 0,
    [Description("Harmony Batching")] HarmonyBatching = 1,
    [Description("Object Names")] ObjectNames = 2,
    [Description("Local Spawn")] LocalSpawn = 4,
    [Description("Local Terrain")] LocalTerrain = 8
}

internal sealed class ModSettings
{
    // Keep the combined value out of the enum so the UI shows just the four individual flags.
    internal const ExperimentalOptimizations AllOptimizations = ExperimentalOptimizations.HarmonyBatching |
        ExperimentalOptimizations.ObjectNames | ExperimentalOptimizations.LocalSpawn | ExperimentalOptimizations.LocalTerrain;
    internal const ExperimentalOptimizations DefaultOptimizations = AllOptimizations;

    internal ModSettings(LogPolicy logging, ProfilingMode profiling = ProfilingMode.Standard,
        ExperimentalOptimizations experimentalOptimizations = DefaultOptimizations,
        bool configAutoReloadEnabled = false, bool logFilteringEnabled = true,
        bool logOutputBackupEnabled = true, float timeoutProtectionSeconds = 120f, long revision = 0)
    {
        Logging = logging;
        Profiling = profiling;
        ExperimentalOptimizations = experimentalOptimizations;
        ConfigAutoReloadEnabled = configAutoReloadEnabled;
        LogFilteringEnabled = logFilteringEnabled;
        LogOutputBackupEnabled = logOutputBackupEnabled;
        TimeoutProtectionSeconds = timeoutProtectionSeconds;
        Revision = revision;
    }

    internal ProfilingMode Profiling { get; }
    internal bool ProfilingEnabled => Profiling != ProfilingMode.Off;
    internal bool DetailedProfilingEnabled => Profiling == ProfilingMode.Detailed;
    internal bool ModCallbackProfilingEnabled => Profiling is ProfilingMode.Standard or ProfilingMode.Detailed;
    internal ExperimentalOptimizations ExperimentalOptimizations { get; }
    internal bool ConfigAutoReloadEnabled { get; }
    internal bool LogFilteringEnabled { get; }
    internal bool LogOutputBackupEnabled { get; }
    internal float TimeoutProtectionSeconds { get; }
    internal LogPolicy Logging { get; }
    internal long Revision { get; }

    internal bool HasSameStartupValues(ModSettings other) =>
        Profiling == other.Profiling &&
        ExperimentalOptimizations == other.ExperimentalOptimizations &&
        ConfigAutoReloadEnabled == other.ConfigAutoReloadEnabled &&
        LogFilteringEnabled == other.LogFilteringEnabled &&
        LogOutputBackupEnabled == other.LogOutputBackupEnabled &&
        TimeoutProtectionSeconds == other.TimeoutProtectionSeconds;

    internal bool HasSameValues(ModSettings other) =>
        HasSameStartupValues(other) && Logging.HasSameValues(other.Logging);

    internal ModSettings WithRevision(long revision) =>
        new(Logging, Profiling, ExperimentalOptimizations, ConfigAutoReloadEnabled,
            LogFilteringEnabled, LogOutputBackupEnabled, TimeoutProtectionSeconds, revision);
}

internal sealed class ModConfiguration : IDisposable
{
    internal const int MaximumFileBytes = 256 * 1024;
    private const int PollMilliseconds = 500;
    private static readonly Encoding ConfigEncoding = new UTF8Encoding(false, true);

    private readonly string _configPath;
    private readonly Action<string> _warning;
    private readonly Action<string> _notice;
    private readonly object _publicationLock = new();
    private readonly Timer _timer;
    private ModSettings _snapshot = CreateFallback();
    private int _disposed;
    private readonly object _ioLock = new();
    private bool _startupCaptured;
    private string? _loadedText;
    private string? _candidateText;
    private string? _lastWarning;

    internal ModConfiguration(string configPath, Action<string> warning, Action<string> notice)
    {
        _configPath = Path.GetFullPath(configPath ?? throw new ArgumentNullException(nameof(configPath)));
        _warning = warning ?? throw new ArgumentNullException(nameof(warning));
        _notice = notice ?? throw new ArgumentNullException(nameof(notice));
        CreateDefaultFileIfMissing();
        ReloadNow();
        StartupSettings = Snapshot;
        _startupCaptured = true;
        _timer = new Timer(Poll, null, PollMilliseconds, PollMilliseconds);
    }

    internal ModSettings Snapshot => Volatile.Read(ref _snapshot);
    internal ModSettings StartupSettings { get; }

    // Explicit reload bypasses debounce. Parsing and validation finish before
    // publication; the initial startup settings remain fixed for this process.
    internal bool ReloadNow()
    {
        return TryReload(immediate: true);
    }

    internal object GetSettingValue(string section, string key)
    {
        if (section == null) throw new ArgumentNullException(nameof(section));
        if (key == null) throw new ArgumentNullException(nameof(key));
        ModSettings settings = Snapshot;
        if (section == "General")
        {
            if (key == "Profiling") return settings.Profiling;
            if (key == "ExperimentalOptimizations") return settings.ExperimentalOptimizations;
            if (key == "ConfigAutoReloadEnabled") return settings.ConfigAutoReloadEnabled;
            if (key == "LogFilteringEnabled") return settings.LogFilteringEnabled;
            if (key == "LogOutputBackupEnabled") return settings.LogOutputBackupEnabled;
            if (key == "TimeoutProtectionSeconds") return settings.TimeoutProtectionSeconds;
        }
        throw new ArgumentException("Unknown setting: " + section + "." + key + ".");
    }

    internal void SetSettingValue(string section, string key, object value)
    {
        object current = GetSettingValue(section, key);
        if (value == null || value.GetType() != current.GetType())
            throw new ArgumentException(section + "." + key + " requires a " + current.GetType().Name + " value.", nameof(value));
        string formatted;
        if (value is bool enabled) formatted = enabled ? "true" : "false";
        else if (value is ProfilingMode mode)
        {
            if (!Enum.IsDefined(typeof(ProfilingMode), mode)) throw new ArgumentOutOfRangeException(nameof(value));
            formatted = mode.ToString();
        }
        else if (value is ExperimentalOptimizations flags)
        {
            if ((flags & ~ModSettings.AllOptimizations) != 0) throw new ArgumentOutOfRangeException(nameof(value));
            formatted = flags.ToString();
        }
        else
        {
            float seconds = (float)value;
            if (!ValidSeconds(seconds))
                throw new ArgumentOutOfRangeException(nameof(value), "Invalid duration for " + key + ".");
            formatted = seconds.ToString("R", CultureInfo.InvariantCulture);
        }

        SaveEdit(text => EditSetting(text, section, key, formatted));
    }

    private static bool ValidSeconds(float seconds) => seconds >= 0f && !float.IsInfinity(seconds);

    internal LogGroups GetModLogGroups(string guid)
    {
        if (guid == null) throw new ArgumentNullException(nameof(guid));
        return Snapshot.Logging.GetModGroups(guid);
    }

    internal void SetModLogGroups(string guid, LogGroups groups)
    {
        if (!IsValidGuid(guid)) throw new ArgumentException("A mod GUID must be a non-empty, unambiguous configuration key.", nameof(guid));
        if ((groups & ~LogPolicy.EveryGroup) != 0)
            throw new ArgumentOutOfRangeException(nameof(groups), "Unsupported log group flags.");
        SaveEdit(document => EditSetting(document, "Logging.Mods", guid, groups.ToString()));
    }

    private static bool IsValidGuid(string? guid)
    {
        if (string.IsNullOrEmpty(guid) || char.IsWhiteSpace(guid![0]) || char.IsWhiteSpace(guid[guid.Length - 1]) ||
            guid[0] == '#' || guid[0] == ';') return false;
        foreach (char character in guid)
            if (char.IsControl(character) || character == '[' || character == ']' || character == '=' || character == '\uFEFF') return false;
        return true;
    }

    private void SaveEdit(Func<string, string> edit)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(ModConfiguration));
        string? temporary = null;
        bool restartRequired = false;
        Monitor.Enter(_ioLock);
        try
        {
            string original = ReadConfigText();
            string edited = edit(original);
            if (edited == original)
            {
                if (original != _loadedText) TryReload(immediate: true);
                return;
            }
            ModSettings parsed = Parse(edited, _loadedText == null ? null : Snapshot, out string warning);
            byte[] bytes = ConfigEncoding.GetBytes(edited);
            if (bytes.Length > MaximumFileBytes)
                throw new InvalidDataException("The edited configuration exceeds the 256 KiB limit.");
            temporary = _configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (FileStream destination = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                destination.Write(bytes, 0, bytes.Length);
                destination.Flush(flushToDisk: true);
            }

            lock (_publicationLock)
            {
                if (_disposed != 0) throw new ObjectDisposedException(nameof(ModConfiguration));
                ModSettings next = PreparePublication(parsed, out restartRequired);
                ReplaceIfUnchanged(temporary, original);
                temporary = null;
                Publish(edited, next);
            }

            NotifyRestart(restartRequired);
            if (warning.Length > 0) WarnOnce(warning);
            else _lastWarning = null;
        }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) { Notify(_warning, "Could not remove temporary configuration file: " + ex.Message); }
            }
            Monitor.Exit(_ioLock);
        }
    }

    private void ReplaceIfUnchanged(string temporary, string original)
    {
        const int unableToRemoveReplaced = unchecked((int)0x80070497); // Windows error 1175
        for (int attempt = 0; ; attempt++)
        {
            // Exclude in-place writers and recheck the original on every attempt.
            // A concurrent rename is still possible because File.Replace has no compare-and-swap.
            using (FileStream current = OpenConfigRead())
            {
                if (!string.Equals(original, ReadConfigText(current), StringComparison.Ordinal))
                    throw new IOException("Configuration changed on disk during the save; review the latest values and retry.");
                try
                {
                    File.Replace(temporary, _configPath, destinationBackupFileName: null);
                    return;
                }
                catch (IOException ex) when (ex.HResult == unableToRemoveReplaced && attempt < 2)
                {
                    // A rapid sequence of UI saves can leave the previous file briefly busy.
                }
            }
            Thread.Sleep(attempt == 0 ? 2 : 8);
        }
    }

    private static string EditSetting(string text, string section, string key, string value)
    {
        string activeSection = string.Empty;
        int insertAt = -1;
        int valueStart = -1, valueEnd = -1;
        for (int start = 0; start < text.Length;)
        {
            int end = GetLineEnd(text, start, out int next);
            string raw = text.Substring(start, end - start);
            string line = (start == 0 ? raw.TrimStart('\uFEFF') : raw).Trim();
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                // A malformed header ends the previous section in both reading and editing.
                activeSection = line.EndsWith("]", StringComparison.Ordinal) ? line.Substring(1, line.Length - 2) : string.Empty;
                if (activeSection == section)
                {
                    insertAt = section == "Logging.Mods" ? LogGroupHelpEnd(text, next) : next;
                    if (insertAt > next && insertAt < text.Length && (text[insertAt] == '\r' || text[insertAt] == '\n'))
                        GetLineEnd(text, insertAt, out insertAt);
                }
            }
            else if (activeSection == section && line.Length > 0 && line[0] != '#' && line[0] != ';')
            {
                int separator = raw.IndexOf('=');
                if (separator >= 0 && string.Equals(raw.Substring(0, separator).Trim(), key, StringComparison.Ordinal))
                {
                    int first = separator + 1, last = raw.Length;
                    while (first < last && char.IsWhiteSpace(raw[first])) first++;
                    while (last > first && char.IsWhiteSpace(raw[last - 1])) last--;
                    // Parsing uses the last valid assignment; repair the last occurrence
                    // so this edit takes effect without rewriting earlier duplicates.
                    valueStart = start + first;
                    valueEnd = start + last;
                }
            }
            start = next;
        }
        if (valueStart >= 0) return text.Substring(0, valueStart) + value + text.Substring(valueEnd);
        string newline = Newline(text);
        string assignment = key + " = " + value + newline;
        if (insertAt < 0)
            return text + (text.Length > 0 && text[text.Length - 1] != '\r' && text[text.Length - 1] != '\n' ? newline : string.Empty) +
                "[" + section + "]" + newline + assignment;
        return text.Insert(insertAt, (insertAt > 0 && text[insertAt - 1] != '\r' && text[insertAt - 1] != '\n' ? newline : string.Empty) + assignment);
    }

    private static string Newline(string text) => text.Contains("\r\n") ? "\r\n" :
        text.Contains("\n") ? "\n" : text.Contains("\r") ? "\r" : Environment.NewLine;

    internal void EnsureModEntries(Dictionary<string, string>? mods)
    {
        SaveEdit(text => AddMissingEntries(text, _loadedText == null ? CreateFallback(unreadable: false) : Snapshot,
            StartupSettings.LogFilteringEnabled ? mods : null));
    }

    private static string AddMissingEntries(string text, ModSettings settings, Dictionary<string, string>? mods)
    {
        string Flag(bool value) => value ? "true" : "false";
        var missingGeneral = new Dictionary<string, (string Value, string Help)>(StringComparer.Ordinal)
        {
            ["Profiling"] = (settings.Profiling.ToString(),
                "# Off, Basic (summary), Standard (adds mod callbacks), or Detailed (adds diagnostics and a 10-second observation). Restart required."),
            ["ExperimentalOptimizations"] = (settings.ExperimentalOptimizations.ToString(),
                "# Defaults to " + ModSettings.DefaultOptimizations + ". List the options to keep or use None. Restart required."),
            ["ConfigAutoReloadEnabled"] = (Flag(settings.ConfigAutoReloadEnabled),
                "# Reload other mods' BepInEx cfg files after local file edits. Restart required."),
            ["LogFilteringEnabled"] = (Flag(settings.LogFilteringEnabled),
                "# Filter plugin logs and list loaded plugins under [Logging.Mods]. Restart required."),
            ["LogOutputBackupEnabled"] = (Flag(settings.LogOutputBackupEnabled),
                "# Keep the last 20 backups of LogOutput.log in BepInEx/ on this client or server. Changes apply on the next launch."),
            ["TimeoutProtectionSeconds"] = (settings.TimeoutProtectionSeconds.ToString("R", CultureInfo.InvariantCulture),
                "# Set to 0 to disable the timeout floor. Longer original timeouts are retained.")
        };

        var newMods = new HashSet<string>(StringComparer.Ordinal);
        if (mods != null) newMods.UnionWith(mods.Keys.Where(IsValidGuid));

        // Check key presence, not validity. Invalid values and duplicate rows belong to the user.
        int generalEnd = -1, loggingEnd = -1;
        string section = string.Empty;
        for (int start = 0; start < text.Length;)
        {
            int end = GetLineEnd(text, start, out int next);
            string raw = text.Substring(start, end - start);
            string line = (start == 0 ? raw.TrimStart('\uFEFF') : raw).Trim();
            start = next;
            if (line.StartsWith("[", StringComparison.Ordinal)) section = line;
            if (section == "[General]") generalEnd = next;
            else if (section == "[Logging.Mods]") loggingEnd = next;
            else continue;

            if (line.Length == 0 || line[0] == '#' || line[0] == ';' || line[0] == '[') continue;
            int equals = line.IndexOf('=');
            if (equals <= 0) continue;
            string key = line.Substring(0, equals).Trim();
            if (section == "[General]") missingGeneral.Remove(key);
            else newMods.Remove(key);
            if (missingGeneral.Count == 0 && newMods.Count == 0) return text;
        }

        string newline = Newline(text);
        var general = new StringBuilder();
        foreach (var pair in missingGeneral)
            general.Append(pair.Value.Help).Append(newline).Append(pair.Key).Append(" = ").Append(pair.Value.Value).Append(newline);

        var logging = new StringBuilder();
        foreach (string guid in newMods.OrderBy(key => key, StringComparer.Ordinal))
        {
            string name = mods![guid].Replace('\r', ' ').Replace('\n', ' ').Trim();
            logging.Append("# Mod: ").Append(name).Append(newline).Append(guid).Append(" = ").Append(LogPolicy.DefaultGroups).Append(newline);
        }

        void Insert(int end, string header, StringBuilder additions)
        {
            if (additions.Length == 0) return;
            if (end < 0)
            {
                end = text.Length;
                additions.Insert(0, header + newline);
            }
            if (end > 0 && text[end - 1] != '\n' && text[end - 1] != '\r' && !(end == 1 && text[0] == '\uFEFF'))
                additions.Insert(0, newline);
            text = text.Insert(end, additions.ToString());
        }

        // Insert from the end so the other section's original offset stays valid.
        if (generalEnd < loggingEnd) Insert(loggingEnd, "[Logging.Mods]", logging);
        Insert(generalEnd, "[General]", general);
        if (generalEnd >= loggingEnd) Insert(loggingEnd, "[Logging.Mods]", logging);
        return text;
    }

    private static readonly string[] LogGroupHelp =
    {
        "# Available log groups",
        "# Errors = Fatal + Error",
        "# Warnings = Warning",
        "# Information = Message + Info",
        "# Debug = Debug",
        "# Default: " + LogPolicy.DefaultGroups,
        "# All groups: " + LogPolicy.EveryGroup,
        "# Use None alone to silence a mod's default logger.",
        "# Use the exact plugin GUID and separate groups with commas. Save to apply changes while filtering is active.",
        "# Unity and separate loggers pass through unchanged."
    };

    // A manual UI edit may insert a new rule just after the original guide.
    private static int LogGroupHelpEnd(string text, int start)
    {
        int cursor = start;
        bool found = false;
        while (cursor < text.Length)
        {
            int end = GetLineEnd(text, cursor, out int next);
            string line = text.Substring(cursor, end - cursor).Trim();
            if (!found && line.Length > 0)
            {
                if (line != LogGroupHelp[0]) return start;
                found = true;
            }
            if (found && Array.IndexOf(LogGroupHelp, line) < 0) break;
            cursor = next;
        }
        return found ? cursor : start;
    }

    private static int GetLineEnd(string text, int start, out int next)
    {
        int end = start;
        while (end < text.Length && text[end] != '\r' && text[end] != '\n') end++;
        next = end;
        if (next < text.Length && text[next++] == '\r' && next < text.Length && text[next] == '\n') next++;
        return end;
    }

    public void Dispose()
    {
        lock (_publicationLock)
        {
            if (_disposed != 0) return;
            Volatile.Write(ref _disposed, 1);
            _timer.Dispose();
        }
    }

    private static ModSettings CreateFallback(bool unreadable = true)
    {
        // An unreadable file may contain an explicit opt-out from optimizations or log backups.
        return new ModSettings(
            new LogPolicy(new Dictionary<string, LogGroups>(StringComparer.Ordinal), failOpen: unreadable),
            experimentalOptimizations: unreadable ? ExperimentalOptimizations.None : ModSettings.DefaultOptimizations,
            logOutputBackupEnabled: !unreadable);
    }

    private void Poll(object? state)
    {
        TryReload(immediate: false);
    }

    private bool TryReload(bool immediate)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !Monitor.TryEnter(_ioLock))
        {
            return false;
        }

        try
        {
            string text;
            try
            {
                text = ReadConfigText();
            }
            catch (Exception ex)
            {
                _candidateText = null;
                WarnOnce("Could not read configuration; retaining current settings: " + ex.Message);
                return false;
            }

            if (string.Equals(text, _loadedText, StringComparison.Ordinal))
            {
                _candidateText = null;
                return true;
            }

            if (!immediate)
            {
                if (!string.Equals(text, _candidateText, StringComparison.Ordinal))
                {
                    _candidateText = text;
                    return false;
                }
            }

            _candidateText = text;
            ModSettings parsed = Parse(text, _loadedText == null ? null : Snapshot, out string warning);

            bool restartRequired = false;
            lock (_publicationLock)
            {
                if (_disposed != 0) return false;
                ModSettings next = PreparePublication(parsed, out restartRequired);
                Publish(text, next);
            }

            NotifyRestart(restartRequired);
            if (warning.Length > 0) WarnOnce(warning);
            else _lastWarning = null;
            return true;
        }
        catch (Exception ex)
        {
            WarnOnce("Configuration reload failed; retaining current settings: " + ex.Message);
            return false;
        }
        finally
        {
            Monitor.Exit(_ioLock);
        }
    }

    private string ReadConfigText()
    {
        // Permit rename/replace saves, but retry while a writer holds the file.
        // Timer reloads also wait for two identical successful reads.
        using FileStream stream = OpenConfigRead();
        return ReadConfigText(stream);
    }

    private FileStream OpenConfigRead() => new(
        _configPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static string ReadConfigText(FileStream stream)
    {
        if (stream.Length > MaximumFileBytes)
        {
            throw new InvalidDataException("Configuration exceeds the 256 KiB limit.");
        }

        byte[] bytes = new byte[(int)stream.Length];
        int read = 0;
        while (read < bytes.Length)
        {
            int count = stream.Read(bytes, read, bytes.Length - read);
            if (count == 0) throw new EndOfStreamException("Configuration changed while being read.");
            read += count;
        }

        return ConfigEncoding.GetString(bytes);
    }

    private ModSettings PreparePublication(ModSettings parsed, out bool restartRequired)
    {
        ModSettings previous = _snapshot;
        restartRequired = false;
        if (previous.HasSameValues(parsed)) return previous;
        ModSettings next = parsed.WithRevision(previous.Revision + 1);
        restartRequired = _startupCaptured && !previous.HasSameStartupValues(next) && !StartupSettings.HasSameStartupValues(next);
        return next;
    }

    private void Publish(string text, ModSettings settings)
    {
        Volatile.Write(ref _snapshot, settings);
        _loadedText = text;
        _candidateText = null;
    }

    private void NotifyRestart(bool restartRequired)
    {
        if (restartRequired && Volatile.Read(ref _disposed) == 0)
            Notify(_notice, "General settings changed; restart required. " +
                "Logging settings are reloaded immediately.");
    }

    private void CreateDefaultFileIfMissing()
    {
        if (File.Exists(_configPath)) return;
        try
        {
            string? directory = Path.GetDirectoryName(_configPath);
            if (directory != null) Directory.CreateDirectory(directory);
            using FileStream stream = new(
                _configPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using StreamWriter writer = new(stream, ConfigEncoding);
            writer.WriteLine("# LoadTimeProfiler configuration. Missing settings use their current or default values.");
            writer.WriteLine("# Logging changes reload automatically. Other changes require a restart.");
            writer.WriteLine("# Invalid values keep that setting's current or default value; unknown entries are ignored.");
            writer.WriteLine("# Startup adds missing settings and new mod rules. Reload leaves this file unchanged.");
            writer.WriteLine();
            writer.Write(AddMissingEntries(string.Empty, CreateFallback(unreadable: false), null));
            writer.WriteLine();
            writer.WriteLine("[Logging.Mods]");
            foreach (string line in LogGroupHelp) writer.WriteLine(line);
            writer.WriteLine();
        }
        catch (IOException) when (File.Exists(_configPath))
        {
            // Another process may have created the file after the existence check.
        }
        catch (Exception ex)
        {
            WarnOnce("Could not create default configuration: " + ex.Message);
        }
    }

    private static ModSettings Parse(string text, ModSettings? previous, out string warning)
    {
        // A readable file is interpreted per entry. Only an unreadable initial file
        // uses fail-open logging; an invalid individual rule starts at normal defaults.
        previous ??= CreateFallback(unreadable: false);
        ProfilingMode profiling = previous.Profiling;
        ExperimentalOptimizations experiments = previous.ExperimentalOptimizations;
        bool autoReload = previous.ConfigAutoReloadEnabled;
        bool filtering = previous.LogFilteringEnabled;
        bool logOutputBackup = previous.LogOutputBackupEnabled;
        float timeout = previous.TimeoutProtectionSeconds;
        Dictionary<string, LogGroups> mods = new(StringComparer.Ordinal);
        int invalidCount = 0;
        int firstInvalidLine = 0;
        void Invalid(int line)
        {
            if (invalidCount++ == 0) firstInvalidLine = line;
        }
        string section = string.Empty;
        if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
        using StringReader reader = new(text);
        int lineNumber = 0;
        string? rawLine;
        while ((rawLine = reader.ReadLine()) != null)
        {
            lineNumber++;
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
            if (line[0] == '[')
            {
                section = line[line.Length - 1] == ']' ? line.Substring(1, line.Length - 2) : string.Empty;
                if (section.Length == 0) Invalid(lineNumber);
                continue;
            }

            if (section != "General" && section != "Logging.Mods") continue;
            int separator = line.IndexOf('=');
            if (separator <= 0)
            {
                Invalid(lineNumber);
                continue;
            }

            string key = line.Substring(0, separator).Trim();
            string value = line.Substring(separator + 1).Trim();
            if (key.Length == 0)
            {
                Invalid(lineNumber);
                continue;
            }

            if (section == "Logging.Mods")
            {
                if (!IsValidGuid(key))
                {
                    Invalid(lineNumber);
                    continue;
                }
                if (TryParseGroups(value, out LogGroups groups)) mods[key] = groups;
                else
                {
                    Invalid(lineNumber);
                    if (!mods.ContainsKey(key)) mods[key] = previous.Logging.GetModGroups(key);
                }
                continue;
            }

            if (key == "Profiling")
            {
                if (TryNamedValue(value, out ProfilingMode mode)) profiling = mode;
                else Invalid(lineNumber);
                continue;
            }
            if (key == "ExperimentalOptimizations")
            {
                if (TryParseOptimizations(value, out var options)) experiments = options;
                else Invalid(lineNumber);
                continue;
            }
            if (key == "TimeoutProtectionSeconds")
            {
                if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float seconds) ||
                    !ValidSeconds(seconds))
                    Invalid(lineNumber);
                else timeout = seconds;
                continue;
            }
            if (key != "ConfigAutoReloadEnabled" && key != "LogFilteringEnabled" && key != "LogOutputBackupEnabled") continue;
            if (!bool.TryParse(value, out bool enabled)) Invalid(lineNumber);
            else if (key == "LogFilteringEnabled") filtering = enabled;
            else if (key == "LogOutputBackupEnabled") logOutputBackup = enabled;
            else autoReload = enabled;
        }

        warning = invalidCount == 0 ? string.Empty : "Ignored " + invalidCount +
            " invalid configuration entr" + (invalidCount == 1 ? "y" : "ies") + " (first on line " + firstInvalidLine +
            "). Valid entries were applied; affected settings retain their current or default values.";
        return new ModSettings(new LogPolicy(mods), profiling, experiments, autoReload, filtering, logOutputBackup, timeout);
    }

    // Enum.TryParse alone also accepts integers and comma-separated combinations of non-flags.
    private static bool TryNamedValue<T>(string text, out T value) where T : struct, Enum =>
        Enum.TryParse(text, true, out value) && string.Equals(Enum.GetName(typeof(T), value), text, StringComparison.OrdinalIgnoreCase);

    private static bool TryParseOptimizations(string value, out ExperimentalOptimizations options)
    {
        options = ExperimentalOptimizations.None;
        if (value.Equals("None", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string item in value.Split(','))
        {
            if (!TryNamedValue(item.Trim(), out ExperimentalOptimizations flag) || flag == ExperimentalOptimizations.None)
                return false;
            options |= flag;
        }
        return true;
    }

    private static bool TryParseGroups(string value, out LogGroups groups)
    {
        groups = LogGroups.None;
        if (string.Equals(value, "None", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string item in value.Split(','))
        {
            string name = item.Trim();
            if (string.Equals(name, "Errors", StringComparison.OrdinalIgnoreCase)) groups |= LogGroups.Errors;
            else if (string.Equals(name, "Warnings", StringComparison.OrdinalIgnoreCase)) groups |= LogGroups.Warnings;
            else if (string.Equals(name, "Information", StringComparison.OrdinalIgnoreCase)) groups |= LogGroups.Information;
            else if (string.Equals(name, "Debug", StringComparison.OrdinalIgnoreCase)) groups |= LogGroups.Debug;
            else return false;
        }
        return true;
    }

    private void WarnOnce(string message)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.Equals(_lastWarning, message, StringComparison.Ordinal)) return;
        _lastWarning = message;
        Notify(_warning, message);
    }

    private static void Notify(Action<string> callback, string message)
    {
        try { callback(message); }
        catch
        {
            // Diagnostics must not disrupt startup, logging, or the reload timer.
        }
    }
}
