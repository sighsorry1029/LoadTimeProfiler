using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace LoadTimeProfiler;

// Each attempt is appended under one log lock.
internal sealed class ProfileRows
{
    private const double MinimumModMilliseconds = 100;
    private readonly StringBuilder _overview = new();

    internal ProfileRows(ProfileSession session, int generation)
    {
        _overview.Append('[').Append(session).Append(" #").Append(generation).AppendLine("]");
    }

    internal static string Time(double ms)
    {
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
        foreach (var item in entries.Where(e => e.Ms >= MinimumModMilliseconds).OrderByDescending(e => e.Ms)
                     .ThenBy(e => e.Name, StringComparer.Ordinal).Take(10))
        {
            if (first) _overview.AppendLine().Append('[').Append(title).AppendLine("]");
            first = false;
            Line($"{Time(item.Ms),14}   {item.Name}");
        }
    }

    internal void Write() => ProfilerLog.WriteLine(_overview.ToString());
}
