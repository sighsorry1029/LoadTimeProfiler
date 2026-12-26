using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LoadTimeProfiler;

// Each block is appended under one log lock. Late observations carry the same
// session and generation so readers can join them even after a reconnect.
internal sealed class ProfileRows
{
    private readonly StringBuilder _overview = new();
    private readonly StringBuilder _text = new();

    internal ProfileRows(ProfileSession session, int generation)
    {
        _overview.AppendLine().Append('[').Append(session).Append(" #").Append(generation).AppendLine("]");
    }

    internal static string Time(double ms)
    {
        if (LoadTimeProfilerPatcher.DetailedProfilingEnabled) return Seconds(ms) + " s";
        return ms > 0 && ms < 10 ? "<0.01 s" : (ms / 1000d).ToString("F2", CultureInfo.InvariantCulture) + " s";
    }

    internal void Line(string value) => _overview.AppendLine(value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' '));

    internal void Stage(string name, double ms, double total)
    {
        int share = total > 0 ? (int)Math.Round(ms * 100d / total, MidpointRounding.AwayFromZero) : 0;
        string percent = share == 0 && ms > 0 ? "<1" : share.ToString(CultureInfo.InvariantCulture);
        Line($"{Time(ms),14}   {percent,3}%   {name}");
    }

    internal void Ranking(string title, IEnumerable<(string Name, double Ms)> entries)
    {
        bool first = true;
        double minimum = LoadTimeProfilerPatcher.DetailedProfilingEnabled ? 10 : 100;
        foreach (var item in entries.Where(e => e.Ms >= minimum).OrderByDescending(e => e.Ms)
                     .ThenBy(e => e.Name, StringComparer.Ordinal).Take(10))
        {
            if (first) _overview.AppendLine().Append('[').Append(title).AppendLine("]");
            first = false;
            Line($"{Time(item.Ms),14}   {item.Name}");
        }
    }

    private void Section(string name) => _text.AppendLine().Append('[').Append(name).AppendLine("]");

    internal void Fields(string section, params (string Key, object? Value)[] fields)
    {
        Section(section);
        foreach (var field in fields)
        {
            if (field.Value == null) continue;
            _text.Append(field.Key).Append('\t');
            Cell(field.Value);
            _text.AppendLine();
        }
    }

    internal void Table(string section, params string[] columns)
    {
        Section(section);
        _text.AppendLine(string.Join("\t", columns));
    }

    internal void Row(params object?[] values)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (i != 0) _text.Append('\t');
            Cell(values[i]);
        }
        _text.AppendLine();
    }

    private static string Seconds(double ms) => (ms / 1000d).ToString("F6", CultureInfo.InvariantCulture);

    private void Cell(object? value)
    {
        switch (value)
        {
            case null: break;
            case double ms:
                if (!double.IsNaN(ms) && !double.IsInfinity(ms)) _text.Append(Seconds(ms));
                break;
            case bool flag: _text.Append(flag ? "true" : "false"); break;
            case string text:
                _text.Append(text.Replace("\\", "\\\\").Replace("\t", "\\t")
                    .Replace("\r", "\\r").Replace("\n", "\\n"));
                break;
            default: _text.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
        }
    }


    internal void Write()
    {
        _overview.Append(_text);
        ProfilerLog.WriteLine(_overview.ToString());
    }
}
