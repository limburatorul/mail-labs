using System.Globalization;
using System.Text;

namespace MailLabs;

/// <summary>vCard (.vcf) and iCalendar (.ics), read and written — enough for address books and events from any app.</summary>
public static class Pim
{
    /// <summary>Content lines with folded continuations joined (RFC 5545/6350: a line starting with a space or tab continues the previous one).</summary>
    static IEnumerable<(string Name, Dictionary<string, string> Params, string Value)> Lines(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && lines.Count > 0) lines[^1] += raw[1..];
            else if (raw.Length > 0) lines.Add(raw);
        }
        foreach (var l in lines)
        {
            int colon = IndexOutsideQuotes(l, ':');
            if (colon < 0) continue;
            var head = l[..colon].Split(';');
            var ps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in head.Skip(1))
            {
                int eq = p.IndexOf('=');
                if (eq > 0) ps[p[..eq]] = p[(eq + 1)..].Trim('"');
                else ps["TYPE"] = p;
            }
            var name = head[0];
            int dot = name.IndexOf('.');   // "item1.EMAIL" (Apple)
            if (dot >= 0) name = name[(dot + 1)..];
            yield return (name.ToUpperInvariant(), ps, l[(colon + 1)..]);
        }
    }

    static int IndexOutsideQuotes(string s, char c)
    {
        bool q = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '"') q = !q;
            else if (s[i] == c && !q) return i;
        }
        return -1;
    }

    static string Unescape(string v) => v.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");
    static string Escape(string v) => v.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r", "").Replace("\n", "\\n");

    public static List<Contact> ReadVcf(string text)
    {
        var list = new List<Contact>();
        Contact? cur = null;
        string n = "";
        foreach (var (name, _, value) in Lines(text))
        {
            switch (name)
            {
                case "BEGIN" when value.Equals("VCARD", StringComparison.OrdinalIgnoreCase): cur = new(); n = ""; break;
                case "END" when cur is not null:
                    if (cur.Name.Length == 0 && n.Length > 0)
                    {
                        var parts = n.Split(';');   // family;given;…
                        cur.Name = string.Join(' ', new[] { parts.ElementAtOrDefault(1), parts[0] }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    }
                    if (cur.Email.Length > 0) list.Add(cur);
                    cur = null;
                    break;
                case "FN" when cur is not null: cur.Name = Unescape(value).Trim(); break;
                case "N" when cur is not null: n = Unescape(value); break;
                case "EMAIL" when cur is not null && cur.Email.Length == 0: cur.Email = value.Trim(); break;
                case "TEL" when cur is not null && cur.Phone.Length == 0: cur.Phone = value.Replace("tel:", "").Trim(); break;
                case "NOTE" when cur is not null: cur.Notes = Unescape(value); break;
            }
        }
        return list;
    }

    public static string WriteVcf(IEnumerable<Contact> contacts)
    {
        var sb = new StringBuilder();
        foreach (var c in contacts)
        {
            sb.Append("BEGIN:VCARD\r\nVERSION:3.0\r\n");
            sb.Append("FN:").Append(Escape(c.Name)).Append("\r\n");
            sb.Append("N:;").Append(Escape(c.Name)).Append(";;;\r\n");
            sb.Append("EMAIL;TYPE=INTERNET:").Append(c.Email).Append("\r\n");
            if (c.Phone.Length > 0) sb.Append("TEL:").Append(Escape(c.Phone)).Append("\r\n");
            if (c.Notes.Length > 0) sb.Append("NOTE:").Append(Escape(c.Notes)).Append("\r\n");
            sb.Append("END:VCARD\r\n");
        }
        return sb.ToString();
    }

    static (DateTime When, bool DateOnly) ParseTime(string value, Dictionary<string, string> ps)
    {
        value = value.Trim();
        if (value.Length == 8 || ps.TryGetValue("VALUE", out var v) && v.Equals("DATE", StringComparison.OrdinalIgnoreCase))
            return (DateTime.ParseExact(value[..8], "yyyyMMdd", CultureInfo.InvariantCulture), true);
        bool utc = value.EndsWith('Z');
        var t = DateTime.ParseExact(value.TrimEnd('Z')[..15], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        if (utc) return (DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime(), false);
        if (ps.TryGetValue("TZID", out var tz))
        {
            try { return (TimeZoneInfo.ConvertTime(t, TimeZoneInfo.FindSystemTimeZoneById(tz), TimeZoneInfo.Local), false); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { }   // unknown zone name: read as local time
        }
        return (t, false);   // floating time: the same clock time wherever you are
    }

    static TimeSpan ParseDuration(string d)
    {
        // P1D, PT1H30M, P1W
        var ts = TimeSpan.Zero;
        var num = new StringBuilder();
        bool neg = d.StartsWith('-');
        foreach (var ch in d)
        {
            if (char.IsDigit(ch)) { num.Append(ch); continue; }
            if (num.Length == 0) continue;
            int n = int.Parse(num.ToString(), CultureInfo.InvariantCulture);
            ts += ch switch { 'W' => TimeSpan.FromDays(7 * n), 'D' => TimeSpan.FromDays(n), 'H' => TimeSpan.FromHours(n), 'M' => TimeSpan.FromMinutes(n), 'S' => TimeSpan.FromSeconds(n), _ => TimeSpan.Zero };
            num.Clear();
        }
        return neg ? -ts : ts;
    }

    // ponytail: only the first occurrence of a repeating event (RRULE is ignored); expand recurrences when someone needs weekly meetings.
    public static List<CalEvent> ReadIcs(string text)
    {
        var list = new List<CalEvent>();
        CalEvent? cur = null;
        bool endSet = false;
        TimeSpan? duration = null;
        int depth = 0;   // VALARM inside VEVENT has its own DESCRIPTION
        foreach (var (name, ps, value) in Lines(text))
        {
            try
            {
                switch (name)
                {
                    case "BEGIN" when value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase): cur = new(); endSet = false; duration = null; depth = 0; break;
                    case "BEGIN" when cur is not null: depth++; break;
                    case "END" when cur is not null && depth > 0: depth--; break;
                    case "END" when cur is not null && value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase):
                        if (!endSet) cur.End = cur.Start + (duration ?? (cur.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1)));
                        if (cur.Start != default) list.Add(cur);
                        cur = null;
                        break;
                    case "UID" when cur is not null && depth == 0: cur.Uid = value.Trim(); break;
                    case "SUMMARY" when cur is not null && depth == 0: cur.Title = Unescape(value); break;
                    case "LOCATION" when cur is not null && depth == 0: cur.Location = Unescape(value); break;
                    case "DESCRIPTION" when cur is not null && depth == 0: cur.Notes = Unescape(value); break;
                    case "DTSTART" when cur is not null && depth == 0: (cur.Start, cur.AllDay) = ParseTime(value, ps); break;
                    case "DTEND" when cur is not null && depth == 0: cur.End = ParseTime(value, ps).When; endSet = true; break;
                    case "DURATION" when cur is not null && depth == 0: duration = ParseDuration(value); break;
                }
            }
            catch (FormatException) { }   // one malformed date doesn't lose the rest of the calendar
            catch (ArgumentOutOfRangeException) { }
        }
        return list;
    }

    public static string WriteIcs(IEnumerable<CalEvent> events)
    {
        var sb = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Protagonist Labs//Mail Labs//EN\r\n");
        foreach (var e in events)
        {
            sb.Append("BEGIN:VEVENT\r\nUID:").Append(e.Uid).Append("\r\n");
            sb.Append("DTSTAMP:").Append(DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
            if (e.AllDay)
            {
                sb.Append("DTSTART;VALUE=DATE:").Append(e.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("DTEND;VALUE=DATE:").Append(e.End.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
            }
            else
            {
                sb.Append("DTSTART:").Append(e.Start.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("DTEND:").Append(e.End.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
            }
            sb.Append("SUMMARY:").Append(Escape(e.Title)).Append("\r\n");
            if (e.Location.Length > 0) sb.Append("LOCATION:").Append(Escape(e.Location)).Append("\r\n");
            if (e.Notes.Length > 0) sb.Append("DESCRIPTION:").Append(Escape(e.Notes)).Append("\r\n");
            sb.Append("END:VEVENT\r\n");
        }
        return sb.Append("END:VCALENDAR\r\n").ToString();
    }
}
