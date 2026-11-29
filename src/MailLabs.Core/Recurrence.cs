using System.Globalization;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>
/// An RFC 5545 RRULE: FREQ DAILY / WEEKLY / MONTHLY / YEARLY with INTERVAL, COUNT, UNTIL, BYDAY (with ordinals: 2MO,
/// -1FR), BYMONTHDAY, BYMONTH, BYSETPOS and WKST. A rule with parts Mail Labs doesn't expand (BYWEEKNO, BYYEARDAY,
/// BYHOUR…, HOURLY and finer) is kept as it is and shows only its first occurrence.
/// </summary>
public sealed class RRule
{
    public string Freq { get; private set; } = "";
    public int Interval { get; private set; } = 1;
    public int? Count { get; private set; }
    /// <summary>Kind Utc for "…Z", Unspecified for a floating time or a date (<see cref="UntilIsDate"/>).</summary>
    public DateTime? Until { get; private set; }
    public bool UntilIsDate { get; private set; }
    public List<(int Ord, DayOfWeek Day)> ByDay { get; } = [];
    public List<int> ByMonthDay { get; } = [];
    public List<int> ByMonth { get; } = [];
    public List<int> BySetPos { get; } = [];
    public DayOfWeek WeekStart { get; private set; } = DayOfWeek.Monday;
    public bool Expandable { get; private set; } = true;

    static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
    public static string Code(DayOfWeek d) => DayCodes[(int)d];

    /// <summary>Null when it isn't a rule at all (no FREQ, a malformed number or day).</summary>
    public static RRule? Parse(string rule)
    {
        var r = new RRule();
        try
        {
            foreach (var part in rule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string key = part[..eq].ToUpperInvariant(), v = part[(eq + 1)..].ToUpperInvariant();
                switch (key)
                {
                    case "FREQ": r.Freq = v; break;
                    case "INTERVAL": r.Interval = Math.Max(1, Int(v)); break;
                    case "COUNT": r.Count = Math.Max(1, Int(v)); break;
                    case "UNTIL":
                        r.UntilIsDate = v.Length == 8;
                        r.Until = r.UntilIsDate ? DateTime.ParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture)
                            : DateTime.SpecifyKind(DateTime.ParseExact(v.TrimEnd('Z')[..15], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture), v.EndsWith('Z') ? DateTimeKind.Utc : DateTimeKind.Unspecified);
                        break;
                    case "BYDAY":
                        foreach (var d in v.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        {
                            int day = Array.IndexOf(DayCodes, d.Length >= 2 ? d[^2..] : d);
                            if (day < 0) return null;
                            int ord = d.Length > 2 ? Int(d[..^2]) : 0;
                            if (Math.Abs(ord) <= 53) r.ByDay.Add((ord, (DayOfWeek)day));
                        }
                        break;
                    case "BYMONTHDAY": r.ByMonthDay.AddRange(Ints(v).Where(n => n is >= -31 and <= 31 and not 0)); break;
                    case "BYMONTH": r.ByMonth.AddRange(Ints(v).Where(n => n is >= 1 and <= 12)); break;
                    case "BYSETPOS": r.BySetPos.AddRange(Ints(v).Where(n => n is >= -366 and <= 366 and not 0)); break;
                    case "WKST": if (Array.IndexOf(DayCodes, v) is >= 0 and var w) r.WeekStart = (DayOfWeek)w; break;
                    case "BYWEEKNO" or "BYYEARDAY" or "BYHOUR" or "BYMINUTE" or "BYSECOND": r.Expandable = false; break;
                }
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentOutOfRangeException) { return null; }
        if (r.Freq.Length == 0) return null;
        if (r.Freq is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) r.Expandable = false;
        return r;

        static int Int(string s) => int.Parse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        static IEnumerable<int> Ints(string s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Int).ToList();
    }

    /// <summary>
    /// The series' starts in its own wall-clock time, from <paramref name="start"/> (always the first, RFC 5545) up to
    /// <paramref name="end"/> (exclusive) or the rule's end. COUNT counts from the start, so the series is walked from there.
    /// </summary>
    internal IEnumerable<DateTime> Slots(DateTime start, DateTime end, DateTime? untilWall)
    {
        if (start >= end) yield break;
        yield return start;
        if (!Expandable) yield break;
        int n = 1;
        var time = start.TimeOfDay;
        var d0 = start.Date;
        for (long p = 0; ; p++)
        {
            var period = Period(d0, p);
            if (period is null || period.Value.Start > end) yield break;
            foreach (var d in period.Value.Dates)
            {
                var t = d + time;
                if (t <= start) continue;
                if (untilWall is { } u && t > u || Count is { } c && n >= c || t >= end) yield break;
                n++;
                yield return t;
            }
        }
    }

    /// <summary>Period p of the series (a day, week, month or year): where it starts and its dates, in order. Null past year 9000.</summary>
    (DateTime Start, List<DateTime> Dates)? Period(DateTime d0, long p)
    {
        try
        {
            long step = checked(p * Interval);
            DateTime ps;
            IEnumerable<DateTime> dates;
            switch (Freq)
            {
                case "DAILY":
                    ps = d0.AddDays(step);
                    dates = Matches(ps) ? [ps] : [];
                    break;
                case "WEEKLY":
                    ps = d0.AddDays(-(((int)d0.DayOfWeek - (int)WeekStart + 7) % 7)).AddDays(7 * step);
                    var week = ps;
                    dates = (ByDay.Count > 0 ? ByDay.Select(x => x.Day).Distinct() : [d0.DayOfWeek])
                        .Select(dw => week.AddDays(((int)dw - (int)WeekStart + 7) % 7))
                        .Where(d => ByMonth.Count == 0 || ByMonth.Contains(d.Month));
                    break;
                case "MONTHLY":
                    ps = new DateTime(d0.Year, d0.Month, 1).AddMonths(checked((int)step));
                    dates = ByMonth.Count > 0 && !ByMonth.Contains(ps.Month) ? [] : InMonth(ps, d0);
                    break;
                default:   // YEARLY
                    ps = new DateTime(d0.Year, 1, 1).AddYears(checked((int)step));
                    int y = ps.Year;
                    var jan1 = ps;
                    if (ByMonth.Count > 0) dates = ByMonth.Distinct().SelectMany(m => InMonth(new DateTime(y, m, 1), d0));
                    else if (ByDay.Count > 0 && ByMonthDay.Count == 0) dates = Picks(Enumerable.Range(0, DateTime.IsLeapYear(y) ? 366 : 365).Select(i => jan1.AddDays(i)).ToList());
                    else if (ByMonthDay.Count > 0) dates = Enumerable.Range(1, 12).SelectMany(m => InMonth(new DateTime(y, m, 1), d0));
                    else dates = d0.Day <= DateTime.DaysInMonth(y, d0.Month) ? [new DateTime(y, d0.Month, d0.Day)] : [];
                    break;
            }
            if (ps.Year > 9000) return null;
            var list = dates.Distinct().Order().ToList();
            if (BySetPos.Count > 0)
                list = BySetPos.Select(i => i > 0 ? i - 1 : list.Count + i).Where(i => i >= 0 && i < list.Count).Distinct().Order().Select(i => list[i]).ToList();
            return (ps, list);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or OverflowException) { return null; }
    }

    bool Matches(DateTime d) =>
        (ByMonth.Count == 0 || ByMonth.Contains(d.Month))
        && (ByMonthDay.Count == 0 || ByMonthDay.Any(n => n > 0 ? n == d.Day : DateTime.DaysInMonth(d.Year, d.Month) + 1 + n == d.Day))
        && (ByDay.Count == 0 || ByDay.Any(x => x.Day == d.DayOfWeek));

    /// <summary>The dates a month gives: its BYMONTHDAY and BYDAY (both: the days in both), or the start's day of the month.</summary>
    IEnumerable<DateTime> InMonth(DateTime first, DateTime d0)
    {
        int dim = DateTime.DaysInMonth(first.Year, first.Month);
        if (ByMonthDay.Count == 0 && ByDay.Count == 0) return d0.Day <= dim ? [first.AddDays(d0.Day - 1)] : [];
        var all = Enumerable.Range(0, dim).Select(i => first.AddDays(i)).ToList();
        IEnumerable<DateTime> days = all;
        if (ByMonthDay.Count > 0) days = days.Where(d => ByMonthDay.Any(n => (n > 0 ? n : dim + 1 + n) == d.Day));
        if (ByDay.Count > 0) days = days.Intersect(Picks(all));
        return days.ToList();
    }

    /// <summary>BYDAY over a month or a year: every such weekday, or the nth (2MO) / nth from the end (-1FR).</summary>
    List<DateTime> Picks(List<DateTime> span)
    {
        var picked = new List<DateTime>();
        foreach (var (ord, day) in ByDay)
        {
            var same = span.Where(d => d.DayOfWeek == day).ToList();
            int i = ord > 0 ? ord - 1 : same.Count + ord;
            if (ord == 0) picked.AddRange(same);
            else if (i >= 0 && i < same.Count) picked.Add(same[i]);
        }
        return picked;
    }
}

/// <summary>Repeating events turned into the occurrences a calendar shows.</summary>
public static class Recurrence
{
    /// <summary>
    /// The occurrences of an event that overlap [from, to), local time. A single event is itself; a repeating one gives a
    /// copy per occurrence (same <see cref="CalEvent.Id"/>, <see cref="CalEvent.OccurrenceStart"/> set), without its
    /// EXDATEs and with changed occurrences (RECURRENCE-ID) as they were changed. The series repeats in its own zone, so a
    /// weekly 9:00 stays 9:00 local across summer time, and a series set in UTC moves with it as other calendars show it.
    /// </summary>
    public static IEnumerable<CalEvent> Occurrences(CalEvent e, DateTime from, DateTime to)
    {
        var rule = e.Repeats ? RRule.Parse(e.Rule) : null;
        if (rule is null)
        {
            if (Overlaps(e.Start, e.End, from, to)) yield return e;
            yield break;
        }
        var zone = e.AllDay ? null : Zone(e.TimeZone);
        var length = e.End - e.Start;
        DateTime? untilWall = rule.Until is not { } u ? null
            : rule.UntilIsDate ? u.Date.AddDays(1).AddTicks(-1)
            : u.Kind == DateTimeKind.Utc ? Convert(u, TimeZoneInfo.Utc, zone ?? TimeZoneInfo.Local)
            : u;
        var overrides = (e.Overrides ?? []).Where(o => o.OccurrenceStart is not null).GroupBy(o => o.OccurrenceStart!.Value).ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<DateTime>();
        // a day of slack each side for the zone's offset, the exact test is on local times below
        foreach (var wall in rule.Slots(Wall(e.Start), Wall(to).AddDays(1), untilWall))
        {
            var slot = zone is null ? wall : Convert(wall, zone, TimeZoneInfo.Local);
            if (Excluded(slot)) continue;
            seen.Add(slot);
            var occ = overrides.TryGetValue(slot, out var o) ? Changed(o) : Instance(slot);
            if (Overlaps(occ.Start, occ.End, from, to)) yield return occ;
        }
        // an occurrence moved into the range from outside it
        foreach (var (slot, o) in overrides)
            if (!seen.Contains(slot) && !Excluded(slot) && Overlaps(o.Start, o.End, from, to)) yield return Changed(o);

        DateTime Wall(DateTime local) => zone is null ? local : Convert(local, TimeZoneInfo.Local, zone);
        bool Excluded(DateTime slot) => e.ExDates.Contains(slot) || e.AllDay && e.ExDates.Any(x => x.Date == slot.Date);
        CalEvent Instance(DateTime slot)
        {
            var c = e.Clone();
            c.OccurrenceStart = slot; c.Start = slot; c.End = slot + length; c.Overrides = null;
            return c;
        }
        CalEvent Changed(CalEvent o)
        {
            var c = e.Clone();
            c.OccurrenceStart = o.OccurrenceStart; c.Overrides = null;
            c.Title = o.Title; c.Start = o.Start; c.End = o.End; c.AllDay = o.AllDay; c.Location = o.Location; c.Notes = o.Notes;
            return c;
        }
    }

    static bool Overlaps(DateTime start, DateTime end, DateTime from, DateTime to) => start < to && (end > from || start >= from);

    /// <summary>The zone a series repeats in; null for local and floating time (and for a zone this computer doesn't know).</summary>
    internal static TimeZoneInfo? Zone(string tz)
    {
        if (tz.Length == 0) return null;
        if (tz == "UTC") return TimeZoneInfo.Utc;
        try { var z = TimeZoneInfo.FindSystemTimeZoneById(tz); return z.Id == TimeZoneInfo.Local.Id ? null : z; }
        catch (Exception x) when (x is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }

    /// <summary>A wall-clock time from one zone in another; a time skipped by the clocks going forward counts an hour later.</summary>
    internal static DateTime Convert(DateTime t, TimeZoneInfo from, TimeZoneInfo to)
    {
        t = DateTime.SpecifyKind(t, DateTimeKind.Unspecified);
        if (from.IsInvalidTime(t)) t = t.AddHours(1);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(t, from, to), DateTimeKind.Unspecified);
    }
}

public enum RepeatKind { None, Daily, Weekly, Monthly, Yearly, Custom }

/// <summary>
/// What the event editor offers: never, daily, weekly on some days, monthly on the same day or the same weekday, yearly;
/// every N; ending never, on a date, or after a number of times. Any other rule (from another calendar) is Custom and
/// is kept as it was.
/// </summary>
public sealed class Repeat
{
    public RepeatKind Kind { get; set; }
    public int Interval { get; set; } = 1;
    /// <summary>Weekly: the days; empty means the start's day.</summary>
    public List<DayOfWeek> Days { get; set; } = [];
    /// <summary>Monthly: "on the second Tuesday" (the start's weekday and week) instead of "on day 13".</summary>
    public bool OnWeekday { get; set; }
    /// <summary>Monthly on a weekday: the last one in the month ("the last Friday") rather than counting from the start.</summary>
    public bool Last { get; set; }
    /// <summary>The last day it may happen on; null with <see cref="Count"/> null: forever.</summary>
    public DateTime? Until { get; set; }
    public int? Count { get; set; }
    /// <summary>The rule as read, written back unchanged while the editor leaves a Custom rule alone.</summary>
    public string Original { get; private set; } = "";

    public static Repeat From(string rule, DateTime start)
    {
        if (string.IsNullOrWhiteSpace(rule)) return new();
        var custom = new Repeat { Kind = RepeatKind.Custom, Original = rule };
        if (RRule.Parse(rule) is not { Expandable: true, BySetPos.Count: 0 } r) return custom;
        var x = new Repeat
        {
            Interval = r.Interval, Count = r.Count, Original = rule,
            Until = r.Until is not { } u ? null : r.UntilIsDate ? u.Date : u.Kind == DateTimeKind.Utc ? u.ToLocalTime().Date : u.Date,
        };
        bool noMonth = r.ByMonth.Count == 0 || r.ByMonth is [var m] && m == start.Month;
        switch (r.Freq)
        {
            case "DAILY" when r.ByDay.Count == 0 && r.ByMonthDay.Count == 0 && r.ByMonth.Count == 0:
                x.Kind = RepeatKind.Daily; break;
            case "WEEKLY" when r.ByMonthDay.Count == 0 && r.ByMonth.Count == 0 && r.ByDay.All(d => d.Ord == 0):
                x.Kind = RepeatKind.Weekly;
                x.Days = r.ByDay.Count > 0 ? r.ByDay.Select(d => d.Day).Distinct().ToList() : [start.DayOfWeek];
                break;
            case "MONTHLY" when r.ByMonth.Count == 0 && r.ByDay.Count == 0 && (r.ByMonthDay.Count == 0 || r.ByMonthDay is [var md] && md == start.Day):
                x.Kind = RepeatKind.Monthly; break;
            case "MONTHLY" when r.ByMonth.Count == 0 && r.ByMonthDay.Count == 0 && r.ByDay is [var (ord, day)] && day == start.DayOfWeek
                               && (ord == Week(start) || ord == -1 && start.AddDays(7).Month != start.Month):
                x.Kind = RepeatKind.Monthly; x.OnWeekday = true; x.Last = ord == -1; break;
            case "YEARLY" when noMonth && r.ByDay.Count == 0 && (r.ByMonthDay.Count == 0 || r.ByMonthDay is [var yd] && yd == start.Day):
                x.Kind = RepeatKind.Yearly; break;
            default: return custom;
        }
        return x;
    }

    /// <summary>Which week of its month a day is in (1-4), or -1 for the fifth (not every month has one).</summary>
    public static int Week(DateTime d) => (d.Day - 1) / 7 + 1 is 5 ? -1 : (d.Day - 1) / 7 + 1;

    /// <summary>The RRULE for <see cref="CalEvent.Rule"/>; "" for None.</summary>
    public string ToRule(DateTime start, bool allDay)
    {
        if (Kind == RepeatKind.None) return "";
        if (Kind == RepeatKind.Custom) return Original;
        var s = "FREQ=" + Kind.ToString().ToUpperInvariant();
        if (Interval > 1) s += ";INTERVAL=" + Interval.ToString(CultureInfo.InvariantCulture);
        if (Kind == RepeatKind.Weekly) s += ";BYDAY=" + string.Join(",", MondayFirst(Days.Count > 0 ? Days : [start.DayOfWeek]).Select(RRule.Code));
        if (Kind == RepeatKind.Monthly && OnWeekday) s += ";BYDAY=" + (Last ? -1 : Week(start)).ToString(CultureInfo.InvariantCulture) + RRule.Code(start.DayOfWeek);
        if (Count is { } n) s += ";COUNT=" + Math.Max(1, n).ToString(CultureInfo.InvariantCulture);
        else if (Until is { } u)
            s += ";UNTIL=" + (allDay ? u.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : DateTime.SpecifyKind(u.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Local).ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
        return s;
    }

    static IEnumerable<DayOfWeek> MondayFirst(IEnumerable<DayOfWeek> days) => days.Distinct().OrderBy(d => ((int)d + 6) % 7);

    /// <summary>"Every 2 weeks on Mon, Wed", "Every month on the last Friday, 10 times", in the app's language.</summary>
    public string Describe(DateTime start)
    {
        var culture = CultureInfo.GetCultureInfo(TextLanguage);
        var names = culture.DateTimeFormat;
        string every = Kind switch
        {
            RepeatKind.Daily => Interval == 1 ? T("Every day") : N(Interval, "Every {0} day", "Every {0} days"),
            RepeatKind.Weekly => Interval == 1 ? T("Every week") : N(Interval, "Every {0} week", "Every {0} weeks"),
            RepeatKind.Monthly => Interval == 1 ? T("Every month") : N(Interval, "Every {0} month", "Every {0} months"),
            RepeatKind.Yearly => Interval == 1 ? T("Every year") : N(Interval, "Every {0} year", "Every {0} years"),
            RepeatKind.Custom => T("Custom repeat"),
            _ => "",
        };
        if (Kind is RepeatKind.None or RepeatKind.Custom) return every;
        string s = Kind switch
        {
            RepeatKind.Weekly => T("{0} on {1}", every, string.Join(", ", MondayFirst(Days.Count > 0 ? Days : [start.DayOfWeek]).Select(d => names.AbbreviatedDayNames[(int)d]))),
            RepeatKind.Monthly when OnWeekday => T("{0} on the {1} {2}", every, Ordinal(Last ? -1 : Week(start)), names.DayNames[(int)start.DayOfWeek]),
            RepeatKind.Monthly => T("{0} on day {1}", every, start.Day),
            RepeatKind.Yearly => T("{0} on {1}", every, start.ToString(names.MonthDayPattern, culture)),
            _ => every,
        };
        if (Count is { } n) return T("{0}, {1}", s, N(n, "{0} time", "{0} times"));
        if (Until is { } u) return T("{0}, until {1}", s, u.ToString("d", culture));
        return s;
    }

    static string Ordinal(int week) => week switch { 1 => T("first"), 2 => T("second"), 3 => T("third"), 4 => T("fourth"), _ => T("last") };

    public static string Summary(string rule, DateTime start) => From(rule, start).Describe(start);
}
