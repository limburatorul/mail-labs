using System.Globalization;
using System.Text;

namespace MailLabs;

/// <summary>vCard (.vcf) and iCalendar (.ics), read and written — enough for address books and events from any app.</summary>
public static class Pim
{
    /// <summary>Content lines with folded continuations joined (RFC 5545/6350: a line starting with a space or tab continues the previous one).</summary>
    static IEnumerable<(string Name, Dictionary<string, string> Params, string Value)> Lines(string text)
    {
        foreach (var l in Unfold(text))
            if (Head(l) is { } h) yield return h;
    }

    static List<string> Unfold(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && lines.Count > 0) lines[^1] += raw[1..];
            else if (raw.Length > 0) lines.Add(raw.TrimEnd('\r'));
        }
        return lines;
    }

    /// <summary>A content line's name (without an Apple "item1." group), parameters and value; null without a colon.</summary>
    static (string Name, Dictionary<string, string> Params, string Value)? Head(string l)
    {
        int colon = IndexOutsideQuotes(l, ':');
        if (colon < 0) return null;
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
        return (name.ToUpperInvariant(), ps, l[(colon + 1)..]);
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

    /// <summary>The cards in a .vcf; those without an address are left out unless <paramref name="withoutEmail"/> (CardDAV keeps them). Groups never count.</summary>
    public static List<Contact> ReadVcf(string text, bool withoutEmail = false)
    {
        var list = new List<Contact>();
        Contact? cur = null;
        string n = "";
        bool group = false;
        foreach (var (name, _, value) in Lines(text))
        {
            switch (name)
            {
                case "BEGIN" when value.Equals("VCARD", StringComparison.OrdinalIgnoreCase): cur = new(); n = ""; group = false; break;
                case "END" when cur is not null:
                    if (cur.Name.Length == 0 && n.Length > 0)
                    {
                        var parts = n.Split(';');   // family;given;…
                        cur.Name = string.Join(' ', new[] { parts.ElementAtOrDefault(1), parts[0] }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    }
                    if ((cur.Email.Length > 0 || withoutEmail && cur.Name.Length + cur.Phone.Length > 0) && !group) list.Add(cur);
                    cur = null;
                    break;
                case "UID" when cur is not null: cur.Uid = value.Trim(); break;
                case "KIND" or "X-ADDRESSBOOKSERVER-KIND" when value.Trim().Equals("group", StringComparison.OrdinalIgnoreCase): group = true; break;
                case "FN" when cur is not null: cur.Name = Unescape(value).Trim(); break;
                case "N" when cur is not null: n = Unescape(value); break;
                case "EMAIL" when cur is not null && cur.Email.Length == 0: cur.Email = value.Trim(); break;
                case "TEL" when cur is not null && cur.Phone.Length == 0: cur.Phone = value.Replace("tel:", "").Trim(); break;
                case "NOTE" when cur is not null: cur.Notes = Unescape(value); break;
                case "ORG" when cur is not null: cur.Company = ReadOrg(value); break;
                case "ADR" when cur is not null && cur.Address.Length == 0: cur.Address = ReadAdr(value); break;
                case "BDAY" when cur is not null: cur.Birthday = ReadBday(value); break;
                case "CATEGORIES" when cur is not null: cur.Labels = ReadCategories(value); break;
            }
        }
        return list;
    }

    static string ReadCategories(string v) => ContactLabels.Join(System.Text.RegularExpressions.Regex.Split(v, @"(?<!\\),").Select(Unescape));
    static string ReadOrg(string v) => Unescape(SplitEscaped(v)[0]).Trim();
    /// <summary>ADR is "box;extended;street;city;region;code;country": the parts there are, one per line, city and code on one.</summary>
    static string ReadAdr(string v)
    {
        var p = SplitEscaped(v).Select(x => Unescape(x).Trim()).Concat(Enumerable.Repeat("", 7)).ToArray();
        var lines = new[] { p[0], p[1], p[2], string.Join(" ", new[] { p[5], p[3] }.Where(x => x.Length > 0)), p[4], p[6] };
        return string.Join("\n", lines.Where(x => x.Length > 0));
    }
    static string[] SplitEscaped(string v) => System.Text.RegularExpressions.Regex.Split(v, @"(?<!\\);");

    /// <summary>"1990-05-01", "19900501", "--0501", "--05-01" (and a time after it) → "1990-05-01" or "--05-01"; "" when unreadable.</summary>
    static string ReadBday(string v)
    {
        var d = v.Trim().Split('T')[0].Replace("-", "");
        if (v.Trim().StartsWith("--") && d.Length == 4) return "--" + d[..2] + "-" + d[2..];
        return d.Length == 8 && DateTime.TryParseExact(d, "yyyyMMdd", Inv, DateTimeStyles.None, out var b) ? b.ToString("yyyy-MM-dd", Inv) : "";
    }

    /// <summary>
    /// The picture in a vCard, when it is in the card itself (3.0's ENCODING=b, 4.0's data: URI); null for none or a
    /// link to a picture elsewhere, which is never fetched.
    /// </summary>
    public static byte[]? Photo(string vcard)
    {
        foreach (var (name, ps, value) in Lines(vcard))
        {
            if (name != "PHOTO") continue;
            var v = value.Trim();
            if (v.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = v.IndexOf(',');
                if (comma < 0 || !v[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) continue;
                v = v[(comma + 1)..];
            }
            else if (!(ps.TryGetValue("ENCODING", out var enc) && enc.ToUpperInvariant() is "B" or "BASE64")) continue;
            try { return Convert.FromBase64String(v); }
            catch (FormatException) { }   // a damaged card: initials instead
        }
        return null;
    }

    public static string WriteVcf(IEnumerable<Contact> contacts)
    {
        var sb = new StringBuilder();
        foreach (var c in contacts) Write(Card(c), sb);
        return sb.ToString();
    }

    /// <summary>
    /// A contact as a vCard: the card the server sent (<see cref="Contact.Raw"/>) with only the fields that changed
    /// rewritten, so photos, addresses, birthdays and extra numbers survive; a new 3.0 card when there is none.
    /// </summary>
    static Comp Card(Contact c)
    {
        var card = c.Raw.Length > 0 ? Parse(c.Raw).FirstOrDefault(x => x.Name == "VCARD") : null;
        if (card is null) { card = new("VCARD"); card.Props.Add("VERSION:3.0"); }
        string? oldName = card.Value("FN") is { } fn ? Unescape(fn).Trim() : null;
        if (oldName != c.Name)
        {
            card.Set("FN", "FN:" + Escape(c.Name));
            int space = c.Name.Trim().LastIndexOf(' ');   // family;given;…
            card.Set("N", "N:" + (space < 0 ? ";" + Escape(c.Name.Trim()) : Escape(c.Name.Trim()[(space + 1)..]) + ";" + Escape(c.Name.Trim()[..space])) + ";;;");
        }
        card.SetValue("EMAIL", c.Email, v => v.Trim(), v => v, "EMAIL;TYPE=INTERNET:");
        card.SetValue("TEL", c.Phone, v => v.Replace("tel:", "").Trim(), v => v, "TEL:");
        card.SetValue("NOTE", c.Notes, Unescape, Escape, "NOTE:");
        card.SetValue("ORG", c.Company, ReadOrg, Escape, "ORG:");
        card.SetValue("ADR", c.Address.Replace("\r", ""), ReadAdr, v => ";;" + Escape(v) + ";;;;", "ADR:");
        card.SetValue("BDAY", c.Birthday, ReadBday, v => v, "BDAY:");
        card.SetValue("CATEGORIES", c.Labels, ReadCategories, v => string.Join(",", ContactLabels.Split(v).Select(Escape)), "CATEGORIES:");
        if (c.Uid.Length > 0 && card.Value("UID") is null) card.Set("UID", "UID:" + c.Uid);
        return card;
    }

    // ---------- components: the BEGIN/END tree of an iCalendar or vCard, kept line for line ----------

    /// <summary>A component with its content lines (unfolded, as written) and the components inside it.</summary>
    sealed class Comp(string name)
    {
        public string Name { get; } = name;
        public List<string> Props { get; } = [];
        public List<Comp> Children { get; } = [];

        public int Find(string prop) => Props.FindIndex(l => Head(l)?.Name == prop);
        public string? Value(string prop) => Find(prop) is >= 0 and var i ? Head(Props[i])!.Value.Value : null;
        public (string Name, Dictionary<string, string> Params, string Value)? Line(string prop) => Find(prop) is >= 0 and var i ? Head(Props[i]) : null;
        public void Remove(string prop) => Props.RemoveAll(l => Head(l)?.Name == prop);
        /// <summary>The first line of that name becomes <paramref name="line"/> (or it is added); null removes every one.</summary>
        public void Set(string prop, string? line)
        {
            int i = Find(prop);
            if (line is null) Remove(prop);
            else if (i >= 0) Props[i] = line;
            else Props.Add(line);
        }

        /// <summary>
        /// The first line of that name gets a new value when it differs from what it reads as, keeping its parameters
        /// (TYPE=work, a tel: URI); an empty value removes the line, a missing one is added as <paramref name="added"/>.
        /// </summary>
        public void SetValue(string prop, string value, Func<string, string> read, Func<string, string> write, string added)
        {
            int i = Find(prop);
            if (i < 0) { if (value.Length > 0) Props.Add(added + write(value)); return; }
            var line = Props[i];
            string old = Head(line)!.Value.Value;
            if (read(old) == value) return;
            if (value.Length == 0) { Props.RemoveAt(i); return; }
            Props[i] = line[..(IndexOutsideQuotes(line, ':') + 1)] + (old.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? "tel:" : "") + write(value);
        }
    }

    static List<Comp> Parse(string text)
    {
        var top = new List<Comp>();
        var stack = new Stack<Comp>();
        foreach (var l in Unfold(text))
        {
            if (Head(l) is not { } h) continue;
            var (name, _, value) = h;
            if (name == "BEGIN")
            {
                var c = new Comp(value.Trim().ToUpperInvariant());
                if (stack.TryPeek(out var parent)) parent.Children.Add(c); else top.Add(c);
                stack.Push(c);
            }
            else if (name == "END") { if (stack.Count > 0) stack.Pop(); }
            else if (stack.TryPeek(out var cur)) cur.Props.Add(l);
        }
        return top;
    }

    static void Write(Comp c, StringBuilder sb)
    {
        sb.Append("BEGIN:").Append(c.Name).Append("\r\n");
        foreach (var l in c.Props) Fold(l, sb);
        foreach (var child in c.Children) Write(child, sb);
        sb.Append("END:").Append(c.Name).Append("\r\n");
    }

    /// <summary>Lines longer than 75 octets continue on the next line after a space (RFC 5545 3.1), never inside a character.</summary>
    static void Fold(string line, StringBuilder sb)
    {
        int octets = 0;
        for (int i = 0; i < line.Length; i++)
        {
            int len = char.IsHighSurrogate(line[i]) && i + 1 < line.Length ? 2 : 1;
            int bytes = Encoding.UTF8.GetByteCount(line.AsSpan(i, len));
            if (octets + bytes > 75) { sb.Append("\r\n "); octets = 1; }
            sb.Append(line, i, len);
            octets += bytes;
            i += len - 1;
        }
        sb.Append("\r\n");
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

    /// <summary>"UTC" for a time ending in Z, the TZID when this computer knows the zone, else "" (local or floating).</summary>
    static string ZoneOf(string value, Dictionary<string, string> ps) =>
        value.Trim().EndsWith('Z') ? "UTC" : ps.TryGetValue("TZID", out var tz) && FindZone(tz) is not null ? tz : "";

    static TimeZoneInfo? FindZone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return null; }
    }

    /// <summary>
    /// The events in an .ics. A repeating event keeps its RRULE and EXDATEs; occurrences changed on their own (a VEVENT
    /// with the same UID and a RECURRENCE-ID) come in its <see cref="CalEvent.Overrides"/>, not as events of their own.
    /// </summary>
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
                    case "DTSTART" when cur is not null && depth == 0: (cur.Start, cur.AllDay) = ParseTime(value, ps); cur.TimeZone = ZoneOf(value, ps); break;
                    case "RRULE" when cur is not null && depth == 0: cur.Rule = value.Trim(); break;
                    case "EXDATE" when cur is not null && depth == 0:
                        foreach (var d in value.Split(',', StringSplitOptions.RemoveEmptyEntries)) cur.ExDates.Add(ParseTime(d, ps).When);
                        break;
                    case "RECURRENCE-ID" when cur is not null && depth == 0: cur.OccurrenceStart = ParseTime(value, ps).When; break;
                    case "DTEND" when cur is not null && depth == 0: cur.End = ParseTime(value, ps).When; endSet = true; break;
                    case "DURATION" when cur is not null && depth == 0: duration = ParseDuration(value); break;
                    case "SEQUENCE" when cur is not null && depth == 0: cur.Sequence = int.TryParse(value.Trim(), out var q) ? q : 0; break;
                    case "ORGANIZER" when cur is not null && depth == 0: cur.Organizer = Mailto(value); break;
                    case "ATTENDEE" when cur is not null && depth == 0: cur.Attendees.Add(ReadAttendee(ps, value)); break;
                    // the first alarm before the start; one at a set time or after the end isn't shown
                    case "TRIGGER" when cur is not null && depth == 1 && cur.Alarm is null && !ps.ContainsKey("VALUE") && !(ps.TryGetValue("RELATED", out var rel) && rel.Equals("END", StringComparison.OrdinalIgnoreCase)):
                        cur.Alarm = Math.Max(0, (int)-ParseDuration(value.Trim()).TotalMinutes);
                        break;
                }
            }
            catch (FormatException) { }   // one malformed date doesn't lose the rest of the calendar
            catch (ArgumentOutOfRangeException) { }
        }
        var events = list.Where(e => e.OccurrenceStart is null).ToList();
        foreach (var o in list.Where(e => e.OccurrenceStart is not null))
        {
            if (events.FirstOrDefault(m => m.Uid == o.Uid && m.Repeats) is { } series) (series.Overrides ??= []).Add(o);
            else { o.OccurrenceStart = null; events.Add(o); }   // a changed occurrence without its series: an event on its own
        }
        return events;
    }

    static string Mailto(string v) => (v.Trim().StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? v.Trim()[7..] : v.Trim());
    static Attendee ReadAttendee(Dictionary<string, string> ps, string value) =>
        new(Mailto(value), ps.GetValueOrDefault("CN", ""), ps.TryGetValue("PARTSTAT", out var st) ? st.ToUpperInvariant() : "NEEDS-ACTION");

    /// <summary>An .ics's METHOD (RFC 5546: REQUEST an invitation, REPLY an answer, CANCEL, PUBLISH); "" for none.</summary>
    public static string Method(string text) =>
        Lines(text).FirstOrDefault(l => l.Name == "METHOD").Value?.Trim().ToUpperInvariant() ?? "";

    /// <summary>
    /// Events as one .ics (also the body of a CalDAV upload: one event with its changed occurrences). An event read
    /// from a server (<see cref="CalEvent.Raw"/>) keeps everything Mail Labs doesn't edit (alarms, attendees, its time
    /// zone), and only the fields that changed are rewritten.
    /// </summary>
    /// <summary>The tasks (VTODO) in an .ics: title, notes, due, done.</summary>
    public static List<TaskItem> ReadTodo(string text)
    {
        var list = new List<TaskItem>();
        TaskItem? cur = null;
        int depth = 0;
        foreach (var (name, ps, value) in Lines(text))
        {
            try
            {
                switch (name)
                {
                    case "BEGIN" when value.Equals("VTODO", StringComparison.OrdinalIgnoreCase): cur = new() { Uid = "" }; depth = 0; break;
                    case "BEGIN" when cur is not null: depth++; break;
                    case "END" when cur is not null && depth > 0: depth--; break;
                    case "END" when cur is not null && value.Equals("VTODO", StringComparison.OrdinalIgnoreCase):
                        if (cur.Uid.Length == 0) cur.Uid = Guid.NewGuid().ToString();
                        list.Add(cur);
                        cur = null;
                        break;
                    case "UID" when cur is not null && depth == 0: cur.Uid = value.Trim(); break;
                    case "SUMMARY" when cur is not null && depth == 0: cur.Title = Unescape(value); break;
                    case "DESCRIPTION" when cur is not null && depth == 0: cur.Notes = Unescape(value); break;
                    case "DUE" when cur is not null && depth == 0: cur.Due = ParseTime(value, ps).When; break;
                    case "STATUS" when cur is not null && depth == 0: cur.Done = value.Trim().Equals("COMPLETED", StringComparison.OrdinalIgnoreCase); break;
                    case "COMPLETED" when cur is not null && depth == 0: cur.Done = true; break;
                    case "PRIORITY" when cur is not null && depth == 0: cur.Priority = int.TryParse(value.Trim(), out var pr) && pr is >= 0 and <= 9 ? pr : 0; break;
                    case "RRULE" when cur is not null && depth == 0: cur.Rule = value.Trim(); break;
                }
            }
            catch (FormatException) { }   // a date that can't be read: the task without it
        }
        return list;
    }

    /// <summary>One task as an .ics with a VTODO: the one the server sent (<see cref="TaskItem.Raw"/>) with only what changed rewritten, so alarms and the rest survive.</summary>
    public static string WriteTodo(TaskItem t)
    {
        var cal = t.Raw.Length > 0 ? Parse(t.Raw).FirstOrDefault(c => c.Name == "VCALENDAR") : null;
        if (cal is null)
        {
            cal = new Comp("VCALENDAR");
            cal.Props.Add("VERSION:2.0");
            cal.Props.Add("PRODID:-//Protagonist Labs//Mail Labs//EN");
        }
        var todo = cal.Children.FirstOrDefault(c => c.Name == "VTODO");
        if (todo is null) { todo = new Comp("VTODO"); todo.Props.Add("UID:" + t.Uid); cal.Children.Add(todo); }
        todo.Set("DTSTAMP", "DTSTAMP:" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", Inv));
        todo.SetValue("SUMMARY", t.Title, Unescape, Escape, "SUMMARY:");
        todo.SetValue("DESCRIPTION", t.Notes, Unescape, Escape, "DESCRIPTION:");
        if ((todo.Line("DUE") is { } due ? Read(due)?.When : null) != t.Due)
            todo.Set("DUE", t.Due is { } d ? "DUE:" + Utc(d) : null);
        todo.Set("STATUS", "STATUS:" + (t.Done ? "COMPLETED" : "NEEDS-ACTION"));
        if (t.Done) { todo.Set("PERCENT-COMPLETE", "PERCENT-COMPLETE:100"); if (todo.Find("COMPLETED") < 0) todo.Props.Add("COMPLETED:" + Utc(DateTime.Now)); }
        else { todo.Remove("COMPLETED"); todo.Remove("PERCENT-COMPLETE"); }
        todo.SetValue("PRIORITY", t.Priority == 0 ? "" : t.Priority.ToString(Inv), v => v.Trim() == "0" ? "" : v.Trim(), v => v, "PRIORITY:");
        todo.SetValue("RRULE", t.Rule, v => v.Trim(), v => v, "RRULE:");
        var sb = new StringBuilder();
        Write(cal, sb);
        return sb.ToString();
    }

    /// <param name="method">RFC 5546 METHOD for an invitation sent by mail (REQUEST, REPLY, CANCEL); null for a calendar file.</param>
    public static string WriteIcs(IEnumerable<CalEvent> events, string? method = null)
    {
        var cal = new Comp("VCALENDAR");
        cal.Props.Add("VERSION:2.0");
        cal.Props.Add("PRODID:-//Protagonist Labs//Mail Labs//EN");
        if (method is not null) cal.Props.Add("METHOD:" + method);
        var zones = new Dictionary<string, Comp>(StringComparer.OrdinalIgnoreCase);
        var vevents = new List<Comp>();
        foreach (var e in events) vevents.AddRange(EventComps(e, zones));
        cal.Children.AddRange(zones.Values);
        cal.Children.AddRange(vevents);
        var sb = new StringBuilder();
        Write(cal, sb);
        return sb.ToString();
    }

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    enum Form { Utc, Floating, Zone }

    static List<Comp> EventComps(CalEvent e, Dictionary<string, Comp> zones)
    {
        var raw = e.Raw.Length > 0 ? Parse(e.Raw).FirstOrDefault(c => c.Name == "VCALENDAR")?.Children ?? [] : [];
        var own = new Dictionary<string, Comp>(StringComparer.OrdinalIgnoreCase);
        foreach (var z in raw.Where(c => c.Name == "VTIMEZONE")) if (z.Value("TZID") is { } id) own.TryAdd(id.Trim(), z);
        var rawEvents = raw.Where(c => c.Name == "VEVENT").ToList();
        var master = rawEvents.FirstOrDefault(c => c.Find("RECURRENCE-ID") < 0) ?? new Comp("VEVENT");
        // The series stays in the zone it was written in when its VTIMEZONE came with it. Otherwise a repeating event is
        // written in floating local time, so 9:00 stays 9:00 across summer time, and a single one in UTC.
        // ponytail: no VTIMEZONE is generated for this computer's zone; write one from TimeZoneInfo if a server needs TZID.
        string? tzid = master.Line("DTSTART") is { } ds && ds.Params.TryGetValue("TZID", out var t) && own.ContainsKey(t) && FindZone(t) is not null ? t : null;
        var form = tzid is not null ? Form.Zone : e.Repeats && e.TimeZone != "UTC" ? Form.Floating : Form.Utc;
        if (tzid is not null) zones.TryAdd(tzid, own[tzid]);

        Fill(master, e, null);
        var list = new List<Comp> { master };
        if (e.Overrides is null) list.AddRange(rawEvents.Where(c => c != master && c.Find("RECURRENCE-ID") >= 0));
        else
            foreach (var o in e.Overrides.Where(o => o.OccurrenceStart is not null))
            {
                var comp = rawEvents.FirstOrDefault(c => c.Line("RECURRENCE-ID") is { } r && Read(r)?.When == o.OccurrenceStart) ?? new Comp("VEVENT");
                Fill(comp, o, o.OccurrenceStart);
                list.Add(comp);
            }
        return list;

        void Fill(Comp v, CalEvent ev, DateTime? recurrenceId)
        {
            if (v.Find("UID") < 0) v.Props.Insert(0, "UID:" + e.Uid);
            v.Set("DTSTAMP", "DTSTAMP:" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", Inv));
            if (recurrenceId is { } rid && v.Find("RECURRENCE-ID") < 0) v.Props.Add("RECURRENCE-ID" + When(rid, e.AllDay));
            bool startSame = v.Line("DTSTART") is { } s && Read(s) == (ev.Start, ev.AllDay);
            if (!startSame) v.Set("DTSTART", "DTSTART" + When(ev.Start, ev.AllDay));
            bool endSame = startSame && (v.Line("DTEND") is { } en ? Read(en) == (ev.End, ev.AllDay)
                : v.Value("DURATION") is { } d && ev.Start + ParseDuration(d.Trim()) == ev.End);
            if (!endSame) { v.Remove("DURATION"); v.Set("DTEND", "DTEND" + When(ev.End, ev.AllDay)); }
            v.SetValue("SUMMARY", ev.Title, Unescape, Escape, "SUMMARY:");
            v.SetValue("LOCATION", ev.Location, Unescape, Escape, "LOCATION:");
            v.SetValue("DESCRIPTION", ev.Notes, Unescape, Escape, "DESCRIPTION:");
            if (recurrenceId is not null) return;
            if (ev.Sequence > 0) v.Set("SEQUENCE", "SEQUENCE:" + ev.Sequence.ToString(Inv));
            // the people: rewritten only when someone or an answer changed, so ROLE, RSVP and the rest stay otherwise
            var people = v.Props.Select(Head).Where(h => h?.Name == "ATTENDEE").Select(h => ReadAttendee(h!.Value.Params, h.Value.Value)).ToList();
            if (Mailto(v.Value("ORGANIZER") ?? "") != ev.Organizer || !people.SequenceEqual(ev.Attendees))
            {
                v.Remove("ORGANIZER"); v.Remove("ATTENDEE");
                if (ev.Organizer.Length > 0) v.Props.Add("ORGANIZER:mailto:" + ev.Organizer);
                foreach (var a in ev.Attendees)
                    v.Props.Add("ATTENDEE;" + (a.Name.Length > 0 ? "CN=\"" + a.Name.Replace("\"", "") + "\";" : "") + "PARTSTAT=" + a.Status + ";RSVP=TRUE:mailto:" + a.Email);
            }
            if (ev.Alarm is { } alarm && Alarm(v) != alarm)
            {
                v.Children.RemoveAll(c => c.Name == "VALARM");
                if (alarm >= 0)
                {
                    var al = new Comp("VALARM");
                    al.Props.Add("ACTION:DISPLAY");
                    al.Props.Add("DESCRIPTION:" + Escape(ev.Title));
                    al.Props.Add("TRIGGER:-PT" + alarm.ToString(Inv) + "M");
                    v.Children.Add(al);
                }
            }
            if (v.Value("RRULE")?.Trim() != ev.Rule) v.Set("RRULE", ev.Rule.Length > 0 ? "RRULE:" + Until(ev.Rule) : null);
            var old = v.Props.Select(Head).Where(h => h?.Name == "EXDATE")
                .SelectMany(h => h!.Value.Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Read((h.Value.Name, h.Value.Params, x))?.When)).ToHashSet();
            if (!old.SetEquals(ev.ExDates.Select(x => (DateTime?)x)))
            {
                v.Remove("EXDATE");
                foreach (var x in ev.ExDates.Distinct().Order()) v.Props.Add("EXDATE" + When(x, ev.AllDay));
            }
        }

        string When(DateTime local, bool allDay) => allDay ? ";VALUE=DATE:" + local.ToString("yyyyMMdd", Inv) : form switch
        {
            Form.Zone => ";TZID=" + tzid + ":" + Recurrence.Convert(local, TimeZoneInfo.Local, FindZone(tzid!)!).ToString("yyyyMMdd'T'HHmmss", Inv),
            Form.Floating => ":" + local.ToString("yyyyMMdd'T'HHmmss", Inv),
            _ => ":" + Utc(local),
        };

        // UNTIL takes the form DTSTART has (RFC 5545 3.3.10): a date, floating local time, or UTC
        string Until(string rule)
        {
            var parts = rule.Split(';').ToList();
            int i = parts.FindIndex(p => p.StartsWith("UNTIL=", StringComparison.OrdinalIgnoreCase));
            if (i < 0 || RRule.Parse(rule) is not { Until: { } u } r) return rule;
            var local = r.UntilIsDate ? u.Date.AddDays(1).AddSeconds(-1) : u.Kind == DateTimeKind.Utc ? DateTime.SpecifyKind(u.ToLocalTime(), DateTimeKind.Unspecified) : u;
            parts[i] = "UNTIL=" + (e.AllDay ? local.ToString("yyyyMMdd", Inv) : form == Form.Floating ? local.ToString("yyyyMMdd'T'HHmmss", Inv) : Utc(local));
            return string.Join(";", parts);
        }
    }

    /// <summary>The minutes before the start of a VEVENT's first alarm, -1 for none.</summary>
    static int Alarm(Comp v) => v.Children.Where(c => c.Name == "VALARM").Select(c => c.Value("TRIGGER")).FirstOrDefault(t => t is not null) is { } t
        ? Math.Max(0, (int)-ParseDuration(t.Trim()).TotalMinutes) : -1;

    static string Utc(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", Inv);

    static (DateTime When, bool DateOnly)? Read((string Name, Dictionary<string, string> Params, string Value) line)
    {
        try { return ParseTime(line.Value, line.Params); }
        catch (Exception x) when (x is FormatException or ArgumentOutOfRangeException) { return null; }
    }
}
