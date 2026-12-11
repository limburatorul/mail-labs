using System.Text;
using MailLabs;

/// <summary>Repeating events, iCalendar/vCard round trips and CalDAV/CardDAV sync's parsing and bookkeeping; canned server answers, no network.</summary>
static class DavCheck
{
    public static void Run(Action<bool, string> check)
    {
        Recurring(check);
        Summaries(check);
        Ics(check);
        Vcard(check);
        Xml(check);
        Bookkeeping(check);
        Migration(check);
    }

    /// <summary>A cache from before sync (one event per UID, one contact per address) is moved to the new tables with its data; a second start changes nothing.</summary>
    static void Migration(Action<bool, string> check)
    {
        string current;
        using (var c = Store.Open()) current = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(c.ConnectionString).DataSource;
        var old = Path.Combine(Path.GetTempPath(), "maillabs-check-old-" + Guid.NewGuid().ToString("N") + ".db");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old))
        {
            c.Open();
            Store.Exec(c, """
                CREATE TABLE contacts(id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    phone TEXT NOT NULL DEFAULT '', notes TEXT NOT NULL DEFAULT '', uses INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE events(id INTEGER PRIMARY KEY, uid TEXT NOT NULL UNIQUE, title TEXT NOT NULL, start INTEGER NOT NULL,
                    end INTEGER NOT NULL, allday INTEGER NOT NULL, location TEXT NOT NULL, notes TEXT NOT NULL);
                CREATE INDEX events_start ON events(start);
                INSERT INTO contacts(name, email, uses) VALUES('Old Friend', 'old@example.com', 7);
                """);
            Store.Exec(c, "INSERT INTO events(uid, title, start, end, allday, location, notes) VALUES('old-1', 'Old event', $1, $2, 0, '', '')", D(2026, 5, 1, 9).Ticks, D(2026, 5, 1, 10).Ticks);
        }
        try
        {
            Store.Init(old);
            Store.Init(old);
            check(Store.Contacts("old@") is [{ Name: "Old Friend", Uses: 7, Book: "local" }] && Store.Events(D(2026, 5, 1), D(2026, 5, 2)) is [{ Title: "Old event", Calendar: "local" }],
                "store: an older cache keeps its contacts and events when it gets calendars and address books, and a second start leaves it alone");
        }
        finally
        {
            Store.Init(current);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(old); } catch (IOException) { }
        }
    }

    static DateTime D(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0);

    static List<DateTime> Starts(CalEvent e, DateTime from, DateTime to) => Recurrence.Occurrences(e, from, to).Select(o => o.Start).Order().ToList();

    static CalEvent Series(DateTime start, string rule, int minutes = 60) => new() { Title = "S", Start = start, End = start.AddMinutes(minutes), Rule = rule };

    static void Recurring(Action<bool, string> check)
    {
        var year = (D(2026, 1, 1), D(2027, 1, 1));

        var weekly = Starts(Series(D(2026, 1, 5, 9), "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE;COUNT=6"), year.Item1, year.Item2);
        check(weekly.SequenceEqual([D(2026, 1, 5, 9), D(2026, 1, 7, 9), D(2026, 1, 19, 9), D(2026, 1, 21, 9), D(2026, 2, 2, 9), D(2026, 2, 4, 9)]),
            "rrule: every 2 weeks on Mon and Wed, 6 times");

        var lastFriday = Starts(Series(D(2026, 1, 30, 18), "FREQ=MONTHLY;BYDAY=-1FR;COUNT=4"), year.Item1, year.Item2);
        check(lastFriday.SequenceEqual([D(2026, 1, 30, 18), D(2026, 2, 27, 18), D(2026, 3, 27, 18), D(2026, 4, 24, 18)]), "rrule: monthly on the last Friday (-1FR)");

        var secondTuesday = Starts(Series(D(2026, 1, 13, 10), "FREQ=MONTHLY;BYDAY=2TU;COUNT=3"), year.Item1, year.Item2);
        check(secondTuesday.SequenceEqual([D(2026, 1, 13, 10), D(2026, 2, 10, 10), D(2026, 3, 10, 10)]), "rrule: monthly on the second Tuesday (2TU)");

        var leap = Starts(new CalEvent { Start = D(2024, 2, 29), End = D(2024, 3, 1), AllDay = true, Rule = "FREQ=YEARLY" }, D(2024, 1, 1), D(2033, 1, 1));
        check(leap.SequenceEqual([D(2024, 2, 29), D(2028, 2, 29), D(2032, 2, 29)]), "rrule: yearly on 29 February skips the years without one");

        var thanksgiving = Starts(Series(D(2026, 11, 26, 12), "FREQ=YEARLY;BYMONTH=11;BYDAY=4TH"), D(2026, 1, 1), D(2029, 1, 1));
        check(thanksgiving.SequenceEqual([D(2026, 11, 26, 12), D(2027, 11, 25, 12), D(2028, 11, 23, 12)]), "rrule: yearly on the fourth Thursday of November");

        var monthDays = Starts(Series(D(2026, 1, 1, 8), "FREQ=MONTHLY;BYMONTHDAY=1,-1;COUNT=4"), year.Item1, year.Item2);
        check(monthDays.SequenceEqual([D(2026, 1, 1, 8), D(2026, 1, 31, 8), D(2026, 2, 1, 8), D(2026, 2, 28, 8)]), "rrule: BYMONTHDAY with the last day of the month (-1)");

        var untilDate = Starts(new CalEvent { Start = D(2026, 1, 5), End = D(2026, 1, 6), AllDay = true, Rule = "FREQ=DAILY;UNTIL=20260110" }, year.Item1, year.Item2);
        check(untilDate.Count == 6 && untilDate[^1] == D(2026, 1, 10), "rrule: UNTIL a date includes that day");

        var until = DateTime.SpecifyKind(D(2026, 1, 19, 9), DateTimeKind.Local).ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'");
        var untilUtc = Starts(Series(D(2026, 1, 5, 9), "FREQ=WEEKLY;UNTIL=" + until), year.Item1, year.Item2);
        check(untilUtc.SequenceEqual([D(2026, 1, 5, 9), D(2026, 1, 12, 9), D(2026, 1, 19, 9)]), "rrule: UNTIL in UTC includes an occurrence exactly then");

        var skipped = Series(D(2026, 1, 5, 9), "FREQ=DAILY;COUNT=5");
        skipped.ExDates.Add(D(2026, 1, 7, 9));
        var withEx = Starts(skipped, year.Item1, year.Item2);
        check(withEx.Count == 4 && !withEx.Contains(D(2026, 1, 7, 9)), "rrule: EXDATE leaves one occurrence out (COUNT still counts it)");

        var inRange = Starts(Series(D(2026, 1, 5, 9), "FREQ=DAILY"), D(2026, 3, 1), D(2026, 3, 8));
        check(inRange.Count == 7 && inRange[0] == D(2026, 3, 1, 9), "rrule: an endless series gives only the range asked for");

        var local = Starts(Series(D(2026, 3, 20, 9), "FREQ=WEEKLY;COUNT=4"), year.Item1, year.Item2);
        check(local.Count == 4 && local.All(t => t.Hour == 9), "rrule: a local weekly 9:00 stays 9:00 across the change to summer time");

        TimeZoneInfo? ny = null;
        try { ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); } catch (TimeZoneNotFoundException) { }
        if (ny is not null)
        {
            var nyStart = TimeZoneInfo.ConvertTime(D(2026, 3, 1, 9), ny, TimeZoneInfo.Local);
            var nyWeekly = Series(nyStart, "FREQ=WEEKLY;COUNT=4");
            nyWeekly.TimeZone = "America/New_York";
            var there = Recurrence.Occurrences(nyWeekly, year.Item1, year.Item2).Select(o => TimeZoneInfo.ConvertTime(o.Start, TimeZoneInfo.Local, ny)).ToList();
            check(there.Count == 4 && there.All(t => t.Hour == 9), "rrule: a series set in New York stays 9:00 there across its summer time change (8 March)");
        }

        var moved = Series(D(2026, 1, 5, 9), "FREQ=WEEKLY;COUNT=4");
        moved.Overrides = [
            new CalEvent { OccurrenceStart = D(2026, 1, 12, 9), Title = "Moved", Start = D(2026, 1, 12, 15), End = D(2026, 1, 12, 16) },
            new CalEvent { OccurrenceStart = D(2026, 1, 26, 9), Title = "Earlier", Start = D(2026, 1, 10, 9), End = D(2026, 1, 10, 10) },
        ];
        var occ = Recurrence.Occurrences(moved, year.Item1, year.Item2).OrderBy(o => o.OccurrenceStart).ToList();
        check(occ.Count == 4 && occ[1] is { Title: "Moved", Start.Hour: 15 } && occ[1].OccurrenceStart == D(2026, 1, 12, 9) && occ.All(o => o.IsOccurrence),
            "rrule: a changed occurrence (RECURRENCE-ID) shows as changed and knows its place in the series");
        check(Recurrence.Occurrences(moved, D(2026, 1, 10), D(2026, 1, 11)).Single().Title == "Earlier", "rrule: an occurrence moved into the range from outside it shows");
        check(Starts(Series(D(2026, 1, 5, 9), "FREQ=HOURLY;COUNT=3"), year.Item1, year.Item2).Count == 1 && RRule.Parse("BYDAY=XX;FREQ=DAILY") is null,
            "rrule: a rule Mail Labs doesn't expand shows its first occurrence; a broken one isn't a rule");
    }

    static void Summaries(Action<bool, string> check)
    {
        var monday = D(2026, 1, 5, 9);
        check(Repeat.Summary("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE", monday) == "Every 2 weeks on Mon, Wed", "repeat: \"Every 2 weeks on Mon, Wed\"");
        check(Repeat.Summary("FREQ=MONTHLY;BYDAY=-1FR", D(2026, 1, 30)) == "Every month on the last Friday", "repeat: \"Every month on the last Friday\"");
        check(Repeat.Summary("FREQ=DAILY;COUNT=10", monday) == "Every day, 10 times", "repeat: \"Every day, 10 times\"");
        check(Repeat.Summary("FREQ=YEARLY", D(2026, 3, 5)) == "Every year on March 5", "repeat: \"Every year on March 5\"");
        check(Repeat.Summary("FREQ=MONTHLY;INTERVAL=3", D(2026, 1, 15)) == "Every 3 months on day 15", "repeat: \"Every 3 months on day 15\"");
        check(Repeat.Summary("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", monday) == "Custom repeat", "repeat: a rule the editor can't show is Custom");

        var built = new Repeat { Kind = RepeatKind.Weekly, Interval = 2, Days = [DayOfWeek.Wednesday, DayOfWeek.Monday], Count = 6 }.ToRule(monday, false);
        check(built == "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE;COUNT=6", "repeat: the editor's choices become an RRULE (" + built + ")");
        var back = Repeat.From(built, monday);
        check(back is { Kind: RepeatKind.Weekly, Interval: 2, Count: 6 } && back.Days.Order().SequenceEqual([DayOfWeek.Monday, DayOfWeek.Wednesday]), "repeat: and the RRULE back into the editor");
        check(new Repeat { Kind = RepeatKind.Monthly, OnWeekday = true }.ToRule(D(2026, 1, 30), false) == "FREQ=MONTHLY;BYDAY=-1FR"
           && new Repeat { Kind = RepeatKind.Monthly, OnWeekday = true }.ToRule(D(2026, 1, 13), false) == "FREQ=MONTHLY;BYDAY=2TU",
            "repeat: monthly on the same weekday (a fifth one counts as the last)");
        check(new Repeat { Kind = RepeatKind.Daily, Until = D(2026, 2, 1) }.ToRule(monday, true) == "FREQ=DAILY;UNTIL=20260201"
           && Repeat.From("FREQ=DAILY;UNTIL=20260201", monday).Until == D(2026, 2, 1), "repeat: ending on a date");
        var custom = "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1";
        check(Repeat.From(custom, monday).ToRule(monday, false) == custom, "repeat: a Custom rule is written back as it was");
    }

    const string Standup = """
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Other//EN
        BEGIN:VTIMEZONE
        TZID:Europe/Berlin
        BEGIN:STANDARD
        DTSTART:19701025T030000
        TZOFFSETFROM:+0200
        TZOFFSETTO:+0100
        RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU
        END:STANDARD
        BEGIN:DAYLIGHT
        DTSTART:19700329T020000
        TZOFFSETFROM:+0100
        TZOFFSETTO:+0200
        RRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU
        END:DAYLIGHT
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:standup-1
        DTSTAMP:20260101T000000Z
        DTSTART;TZID=Europe/Berlin:20260105T093000
        DTEND;TZID=Europe/Berlin:20260105T094500
        RRULE:FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR
        EXDATE;TZID=Europe/Berlin:20260106T093000
        SUMMARY:Standup
        ATTENDEE;CN=Ana:mailto:ana@example.com
        X-CUSTOM:keep me
        BEGIN:VALARM
        ACTION:DISPLAY
        DESCRIPTION:Standup
        TRIGGER:-PT5M
        END:VALARM
        END:VEVENT
        BEGIN:VEVENT
        UID:standup-1
        RECURRENCE-ID;TZID=Europe/Berlin:20260107T093000
        DTSTART;TZID=Europe/Berlin:20260107T110000
        DTEND;TZID=Europe/Berlin:20260107T111500
        SUMMARY:Standup (late)
        END:VEVENT
        END:VCALENDAR
        """;

    static void Ics(Action<bool, string> check)
    {
        var series = Series(D(2026, 1, 5, 9), "FREQ=WEEKLY;BYDAY=MO,TH;UNTIL=" + DateTime.SpecifyKind(D(2026, 3, 1), DateTimeKind.Local).ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'"));
        series.Title = "Gym";
        series.ExDates.Add(D(2026, 1, 8, 9));
        series.Overrides = [new CalEvent { OccurrenceStart = D(2026, 1, 12, 9), Title = "Gym (late)", Start = D(2026, 1, 12, 19), End = D(2026, 1, 12, 20) }];
        var text = Pim.WriteIcs([series]);
        var read = Pim.ReadIcs(text);
        var r = read.Single();
        var range = (D(2026, 1, 1), D(2026, 4, 1));
        check(text.Contains("RRULE:FREQ=WEEKLY;BYDAY=MO,TH;UNTIL=") && text.Contains("EXDATE:20260108T090000") && text.Contains("RECURRENCE-ID:20260112T090000"),
            "ics: RRULE, EXDATE and the changed occurrence are written (floating local time, so 9:00 stays 9:00)");
        check(r.Repeats && r.ExDates.SequenceEqual(series.ExDates) && r.Overrides is [{ Title: "Gym (late)" }] && Starts(r, range.Item1, range.Item2).SequenceEqual(Starts(series, range.Item1, range.Item2)),
            "ics: round trip keeps the rule, EXDATE and override: the same occurrences");

        var standup = Pim.ReadIcs(Standup).Single();
        var week = Recurrence.Occurrences(standup, D(2026, 1, 5), D(2026, 1, 10)).OrderBy(o => o.Start).ToList();
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        DateTime Local(DateTime b) => TimeZoneInfo.ConvertTime(b, berlin, TimeZoneInfo.Local);
        check(standup.TimeZone == "Europe/Berlin" && week.Count == 4 && week.All(o => o.Start.Date != D(2026, 1, 6)) && week.Single(o => o.Title == "Standup (late)").Start == Local(D(2026, 1, 7, 11)),
            "ics: a TZID series from another app: weekdays, EXDATE, and the late occurrence, in local time");

        standup.Raw = Standup;
        standup.Title = "Daily standup";
        var merged = Pim.WriteIcs([standup]);
        check(merged.Contains("ATTENDEE;CN=Ana:mailto:ana@example.com") && merged.Contains("X-CUSTOM:keep me") && merged.Contains("TRIGGER:-PT5M") && merged.Contains("BEGIN:VTIMEZONE")
           && merged.Contains("DTSTART;TZID=Europe/Berlin:20260105T093000") && merged.Contains("SUMMARY:Daily standup") && merged.Contains("SUMMARY:Standup (late)")
           && merged.Contains("EXDATE;TZID=Europe/Berlin:20260106T093000"),
            "ics: editing a server's event rewrites only what changed: attendees, alarm, unknown fields, its zone survive");
        standup.Start = standup.Start.AddHours(1);
        standup.End = standup.End.AddHours(1);
        var later = Pim.WriteIcs([standup]);
        check(later.Contains("DTSTART;TZID=Europe/Berlin:20260105T103000") && later.Contains("DTEND;TZID=Europe/Berlin:20260105T104500"), "ics: a moved series is written in its own zone");
        check(later.Split("\r\n").All(l => Encoding.UTF8.GetByteCount(l) <= 75), "ics: lines folded at 75 octets");
    }

    const string AnaCard = """
        BEGIN:VCARD
        VERSION:3.0
        PRODID:-//Apple Inc.//iOS 18//EN
        N:Popescu;Ana;;;
        FN:Ana Popescu
        item1.EMAIL;type=INTERNET;type=WORK;type=pref:ana@work.example
        EMAIL;type=INTERNET;type=HOME:ana@home.example
        TEL;VALUE=uri;TYPE=cell:tel:+40700000000
        ADR;TYPE=HOME:;;Strada Lungă 1;Brașov;;500000;România
        BDAY:1990-04-01
        item1.X-ABLabel:_$!<Other>!$_
        PHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHR8eHRocHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL=
        UID:ana-uid-1
        END:VCARD
        """;

    static void Vcard(Action<bool, string> check)
    {
        var ana = Pim.ReadVcf(AnaCard).Single();
        check(ana is { Name: "Ana Popescu", Email: "ana@work.example", Phone: "+40700000000", Uid: "ana-uid-1" }, "vcard: first address and number, tel: URI, UID");
        ana.Raw = AnaCard;
        ana.Name = "Ana Ionescu";
        ana.Phone = "+40711";
        var text = Pim.WriteVcf([ana]);
        var unfolded = text.Replace("\r\n ", "");
        check(unfolded.Contains("item1.EMAIL;type=INTERNET;type=WORK;type=pref:ana@work.example") && unfolded.Contains("EMAIL;type=INTERNET;type=HOME:ana@home.example")
           && unfolded.Contains("ADR;TYPE=HOME:;;Strada Lungă 1;Brașov;;500000;România") && unfolded.Contains("BDAY:1990-04-01") && unfolded.Contains("item1.X-ABLabel:")
           && unfolded.Contains("PHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQ") && unfolded.Contains("PRODID:-//Apple") && unfolded.Contains("UID:ana-uid-1"),
            "vcard: round trip keeps the fields Mail Labs doesn't edit (second address, address, birthday, photo, labels)");
        check(unfolded.Contains("FN:Ana Ionescu") && unfolded.Contains("N:Ionescu;Ana;;;") && unfolded.Contains("TEL;VALUE=uri;TYPE=cell:tel:+40711"),
            "vcard: changed name and number rewritten in place, the number's type and tel: form kept");
        check(text.Split("\r\n").All(l => Encoding.UTF8.GetByteCount(l) <= 75) && Pim.ReadVcf(text).Single() is { Name: "Ana Ionescu", Phone: "+40711" },
            "vcard: long lines folded (never inside a letter) and read back");
        check(Pim.ReadVcf("BEGIN:VCARD\r\nFN:Bob\r\nTEL:123\r\nEND:VCARD\r\nBEGIN:VCARD\r\nFN:Family\r\nX-ADDRESSBOOKSERVER-KIND:group\r\nEND:VCARD\r\n", withoutEmail: true) is [{ Name: "Bob" }],
            "vcard: a CardDAV card without an address is kept; a group isn't a contact");
        check(Pim.Photo(AnaCard) is [0xFF, 0xD8, ..] && Pim.Photo("BEGIN:VCARD\r\nPHOTO:data:image/png;base64,iVBORw0K\r\nEND:VCARD\r\n") is [0x89, 0x50, ..]
              && Pim.Photo("BEGIN:VCARD\r\nPHOTO;VALUE=uri:https://example.com/me.jpg\r\nEND:VCARD\r\n") is null,
            "vcard: a photo in the card (3.0 base64, 4.0 data: URI) is read; a link to one elsewhere is never followed");
        var fresh = Pim.WriteVcf([new Contact { Name = "New Person", Email = "new@example.com", Uid = "u-2" }]);
        check(fresh.Contains("VERSION:3.0") && fresh.Contains("UID:u-2") && fresh.Contains("EMAIL;TYPE=INTERNET:new@example.com"), "vcard: a new card has VERSION and UID");
    }

    const string PrincipalXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
          <d:response>
            <d:href>/</d:href>
            <d:propstat><d:prop><d:current-user-principal><d:href>/principals/users/ana/</d:href></d:current-user-principal></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
            <d:propstat><d:prop><cal:calendar-home-set/><d:resourcetype/></d:prop><d:status>HTTP/1.1 404 Not Found</d:status></d:propstat>
          </d:response>
        </d:multistatus>
        """;

    const string HomeXml = """
        <multistatus xmlns="DAV:"><response><href>/principals/users/ana/</href><propstat><prop>
          <calendar-home-set xmlns="urn:ietf:params:xml:ns:caldav"><href xmlns="DAV:">https://p07-caldav.example.com:443/123/calendars/</href></calendar-home-set>
        </prop><status>HTTP/1.1 200 OK</status></propstat></response></multistatus>
        """;

    const string ListXml = """
        <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:cs="http://calendarserver.org/ns/" xmlns:a="http://apple.com/ns/ical/">
          <d:response><d:href>/123/calendars/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/123/calendars/work/</d:href><d:propstat><d:prop>
            <d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Work</d:displayname><a:calendar-color>#FF2968FF</a:calendar-color>
            <c:supported-calendar-component-set><c:comp name="VEVENT"/><c:comp name="VTODO"/></c:supported-calendar-component-set>
            <d:current-user-privilege-set><d:privilege><d:read/></d:privilege><d:privilege><d:write/></d:privilege></d:current-user-privilege-set>
            <cs:getctag>ctag-1</cs:getctag><d:sync-token>https://example.com/ns/sync/7</d:sync-token>
          </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/123/calendars/todo/</d:href><d:propstat><d:prop>
            <d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Reminders</d:displayname>
            <c:supported-calendar-component-set><c:comp name="VTODO"/></c:supported-calendar-component-set>
          </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/123/calendars/holidays%20ro/</d:href><d:propstat><d:prop>
            <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
            <d:current-user-privilege-set><d:privilege><d:read/></d:privilege><d:privilege><d:read-current-user-privilege-set/></d:privilege></d:current-user-privilege-set>
          </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
          <d:propstat><d:prop><d:displayname/></d:prop><d:status>HTTP/1.1 404 Not Found</d:status></d:propstat></d:response>
          <d:response><d:href>/123/calendars/inbox/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/><c:schedule-inbox/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        </d:multistatus>
        """;

    const string SyncXml = """
        <d:multistatus xmlns:d="DAV:">
          <d:response><d:href>/123/calendars/work/a%40b.ics</d:href><d:propstat><d:prop><d:getetag>"e1"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>https://p07-caldav.example.com/123/calendars/work/new.ics</d:href><d:propstat><d:prop><d:getetag>e2</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/123/calendars/work/gone.ics</d:href><d:status>HTTP/1.1 404 Not Found</d:status></d:response>
          <d:response><d:href>/123/calendars/work/</d:href><d:status>HTTP/1.1 507 Insufficient Storage</d:status></d:response>
          <d:sync-token>https://example.com/ns/sync/9</d:sync-token>
        </d:multistatus>
        """;

    const string MultigetXml = """
        <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
          <d:response><d:href>/123/calendars/work/a%40b.ics</d:href><d:propstat><d:prop><d:getetag>"e1"</d:getetag>
            <c:calendar-data><![CDATA[BEGIN:VCALENDAR
        BEGIN:VEVENT
        UID:a@b
        DTSTART:20260105T080000Z
        SUMMARY:From the server
        END:VEVENT
        END:VCALENDAR
        ]]></c:calendar-data></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/123/calendars/work/x.ics</d:href><d:status>HTTP/1.1 404 Not Found</d:status></d:response>
        </d:multistatus>
        """;

    static void Xml(Action<bool, string> check)
    {
        var server = new Uri("https://dav.example.com/");
        var (principal, home, _) = Dav.Discovery(PrincipalXml, server, card: false);
        check(principal?.AbsoluteUri == "https://dav.example.com/principals/users/ana/" && home is null, "dav: current-user-principal read; a 404 propstat isn't a home");
        var (_, home2, _) = Dav.Discovery(HomeXml, principal!, card: false);
        check(home2?.AbsoluteUri == "https://p07-caldav.example.com/123/calendars/", "dav: calendar-home-set on another host");

        var cols = Dav.Collections(ListXml, home2!, card: false);
        var work = cols.FirstOrDefault(c => c.Name == "Work");
        var holidays = cols.FirstOrDefault(c => c.Url.EndsWith("holidays%20ro/"));
        check(cols.Count == 3 && cols.Any(c => c.Components == "VTODO") && work is { Color: "#FF2968", ReadOnly: false, CTag: "ctag-1", Token: "https://example.com/ns/sync/7", Components: "VEVENT,VTODO" }
           && work.Url == "https://p07-caldav.example.com/123/calendars/work/",
            "dav: calendars listed with name, colour (#RRGGBBAA → #RRGGBB), components, ctag and sync-token; a tasks-only list kept (its tasks sync), the home and the inbox left out");
        check(holidays is { ReadOnly: true, Name: "holidays ro" }, "dav: a calendar without write privilege is read-only; without a name it takes its path's");
        check(Dav.Collections(ListXml, home2!, card: true).Count == 0, "dav: no address books in a calendar home");

        var (changed, deleted, token, truncated) = Dav.Changes(SyncXml, new Uri(work!.Url));
        check(changed.SequenceEqual([("/123/calendars/work/a@b.ics", "\"e1\""), ("/123/calendars/work/new.ics", "\"e2\"")]) && deleted.SequenceEqual(["/123/calendars/work/gone.ics"])
           && token == "https://example.com/ns/sync/9" && truncated,
            "dav: sync-collection: changed hrefs (escaped or full URLs, compared unescaped), deleted ones (404), the new token, truncation (507)");

        var (found, missing) = Dav.Resources(MultigetXml, new Uri(work.Url), card: false);
        check(found is [{ Href: "/123/calendars/work/a@b.ics", ETag: "\"e1\"" }] && Pim.ReadIcs(found[0].Data).Single().Title == "From the server" && missing.SequenceEqual(["/123/calendars/work/x.ics"]),
            "dav: multiget gives each resource's data and version, and what is gone");
        check(Dav.ETags("""<d:multistatus xmlns:d="DAV:"><d:response><d:href>/b/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype><d:getetag>"x"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response><d:response><d:href>/b/1.vcf</d:href><d:propstat><d:prop><d:getetag>"v1"</d:getetag><d:resourcetype/></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>""", new Uri("https://h/b/"))
               .SequenceEqual([("/b/1.vcf", "\"v1\"")]), "dav: an etag listing leaves the collection itself out");
        check(Dav.SyncBody("a<b") .Contains("<d:sync-token>a&lt;b</d:sync-token>") && Dav.MultigetBody(true, ["/a@b/1 2.vcf"]).Contains("<d:href>/a%40b/1%202.vcf</d:href>"),
            "dav: tokens and hrefs are escaped in requests");
        bool refused;
        try { Dav.Multistatus("""<!DOCTYPE x [<!ENTITY e "boom">]><d:multistatus xmlns:d="DAV:">&e;</d:multistatus>"""); refused = false; }
        catch (System.Xml.XmlException) { refused = true; }
        check(refused, "dav: an answer with a DTD is refused");

        check(DavSync.ServiceUrl(new DavAccount { Url = "ana@icloud.com" }, card: true)?.Host == "contacts.icloud.com"
           && DavSync.ServiceUrl(new DavAccount { Url = "Ana@posteo.de" }, card: false)?.AbsoluteUri == "https://posteo.de:8443/calendars/ana/default"
           && DavSync.ServiceUrl(new DavAccount { Url = "cloud.example.com" }, card: true)?.AbsoluteUri == "https://cloud.example.com/"
           && DavSync.ServiceUrl(new DavAccount { Url = "me@example.org" }, card: false)?.Host == "example.org",
            "dav: an address finds its provider's servers, or its domain; a bare host gets https");
        check(DavPresets.IsGoogle("ana@gmail.com") && DavPresets.IsGoogle("https://apidata.googleusercontent.com/caldav/v2/") && !DavPresets.IsGoogle("https://caldav.fastmail.com"),
            "dav: Google is recognised (it needs OAuth)");
    }

    static void Bookkeeping(Action<bool, string> check)
    {
        int pings = 0;
        void Ping() => pings++;
        Store.DavDirty += Ping;
        try
        {
            // repeating events in the cache
            var gym = Series(D(2026, 6, 1, 18), "FREQ=WEEKLY;COUNT=4");
            gym.Title = "Gym check";
            Store.SaveEvent(gym);
            check(pings == 0 && Store.Event(gym.Id) is { Dirty: false, Calendar: "local" }, "store: an event on this computer isn't waiting for any server");
            var june = Store.Occurrences(D(2026, 6, 1), D(2026, 7, 1)).Where(o => o.Id == gym.Id).ToList();
            check(june.Count == 4 && june.All(o => o.IsOccurrence), "store: Occurrences gives each occurrence of a series in the range");
            Store.DeleteOccurrence(june[1]);
            var third = june[2];
            third.Title = "Gym, longer"; third.End = third.End.AddHours(1);
            Store.SaveOccurrence(third);
            var after = Store.Occurrences(D(2026, 6, 1), D(2026, 7, 1)).Where(o => o.Id == gym.Id).ToList();
            check(after.Count == 3 && after.All(o => o.OccurrenceStart != june[1].OccurrenceStart) && after.Single(o => o.Title == "Gym, longer").End - third.Start == TimeSpan.FromHours(2)
               && Store.Event(gym.Id) is { ExDates.Count: 1, Overrides.Count: 1 }, "store: delete one occurrence (EXDATE), change one (override)");
            var first = after[0];
            first.Title = "Gym!"; first.Start = first.Start.AddHours(1); first.End = first.End.AddHours(1);
            Store.SaveSeries(first);
            var moved = Store.Occurrences(D(2026, 6, 1), D(2026, 7, 1)).Where(o => o.Id == gym.Id).ToList();
            check(moved.Count == 3 && moved.Where(o => o.Title != "Gym, longer").All(o => o.Title == "Gym!" && o.Start.Hour == 19) && moved.Any(o => o.Title == "Gym, longer"),
                "store: change the whole series from one occurrence: title and time for all, the skipped and changed ones move along");
            Store.DeleteEvent(gym.Id);
            check(Store.Occurrences(D(2026, 6, 1), D(2026, 7, 1)).All(o => o.Id != gym.Id), "store: delete the series");

            // a calendar on a server
            var ev = new CalEvent { Title = "On the server", Start = D(2026, 6, 2, 10), End = D(2026, 6, 2, 11), Calendar = "cal-check" };
            Store.SaveEvent(ev);
            var row = Store.DavRows(Store.DavKind.Events, "cal-check").Single();
            check(pings == 1 && row.Dirty == 1 && row.Href == "" && Store.Event(ev.Id)!.Dirty, "sync: a new event in a server calendar waits for upload, and sync is told");
            Store.SaveEvent(ev);   // changed again while the first upload is on its way
            Store.DavUploaded(Store.DavKind.Events, ev.Id, row.Dirty, "/cal/check.ics", "\"v1\"", Pim.WriteIcs([ev]));
            check(Store.Event(ev.Id) is { Dirty: true, Href: "/cal/check.ics", ETag: "\"v1\"" }, "sync: an edit made during the upload still waits after it");
            Store.DavUploaded(Store.DavKind.Events, ev.Id, Store.DavRows(Store.DavKind.Events, "cal-check").Single().Dirty, "/cal/check.ics", "\"v2\"", Pim.WriteIcs([ev]));
            check(Store.Event(ev.Id) is { Dirty: false, ETag: "\"v2\"" }, "sync: uploaded: nothing waits");

            var server = Pim.ReadIcs(Pim.WriteIcs([ev])).Single();
            server.Title = "Renamed on the server";
            Store.PutServerEvent("cal-check", "/cal/check.ics", "\"v3\"", "", server);
            check(Store.Event(ev.Id)?.Title == "Renamed on the server", "sync: a change from the server is taken");
            var mine = Store.Event(ev.Id)!;
            mine.Title = "Renamed here";
            Store.SaveEvent(mine);
            server.Title = "Renamed there again";
            Store.PutServerEvent("cal-check", "/cal/check.ics", "\"v4\"", "", server);
            check(Store.Event(ev.Id) is { Title: "Renamed here", Dirty: true, ETag: "\"v3\"" }, "sync: a download doesn't overwrite a change waiting to go up (its upload finds the clash)");
            Store.KeepOnThisComputer(Store.Event(ev.Id)!);
            Store.DavDiscard(Store.DavKind.Events, ev.Id);
            check(Store.Events(D(2026, 6, 2), D(2026, 6, 3)).Any(e => e is { Calendar: "local", Title: "Renamed here" }) && Store.Event(ev.Id) is { Dirty: false, ETag: "" },
                "sync: on a clash the server wins and the local version is kept on this computer");

            Store.DeleteEvent(ev.Id);
            check(Store.DavDeleted("cal-check").SequenceEqual([("/cal/check.ics", "")]), "sync: deleting a server event queues a DELETE (its version forgotten after the clash, so no If-Match)");
            Store.DavUndelete("cal-check", "/cal/check.ics");

            var moving = new CalEvent { Title = "Moving", Start = D(2026, 6, 3, 10), End = D(2026, 6, 3, 11), Calendar = "cal-check" };
            Store.SaveEvent(moving);
            Store.DavUploaded(Store.DavKind.Events, moving.Id, 1, "/cal/moving.ics", "\"m1\"", "");
            moving = Store.Event(moving.Id)!;
            moving.Calendar = "local";
            Store.SaveEvent(moving);
            check(Store.DavDeleted("cal-check").Any(d => d.Href == "/cal/moving.ics") && Store.Event(moving.Id) is { Calendar: "local", Href: "", Dirty: false },
                "sync: an event moved to another calendar leaves the old one on the server");

            var edited = new CalEvent { Title = "Edited, gone there", Start = D(2026, 6, 4, 10), End = D(2026, 6, 4, 11), Calendar = "cal-check" };
            Store.SaveEvent(edited);
            Store.DavUploaded(Store.DavKind.Events, edited.Id, 1, "/cal/edited.ics", "\"x1\"", "");
            Store.SaveEvent(Store.Event(edited.Id)!);
            Store.DavRemove(Store.DavKind.Events, "cal-check", "/cal/edited.ics");
            check(Store.Event(edited.Id) is { Calendar: "local" }, "sync: deleted on the server but changed here: kept on this computer");

            // an address book on a server
            var before = pings;
            var bob = new Contact { Name = "Bob Check", Email = "bob.check@example.com", Book = "book-check" };
            Store.SaveContact(bob);
            check(pings > before && bob.Uid.Length > 0 && Store.Contacts("bob.check", "book-check").Single().Dirty, "sync: a new contact in a server address book waits for upload, with a UID");
            Store.Collect([new MimeKit.MailboxAddress("Bob", "bob.check@example.com")]);
            check(Store.Contacts("bob.check").Count == 1 && Store.Contacts("bob.check").Single().Uses == 1, "contacts: writing to someone in a synced address book counts there, no second copy");
            Store.DavUploaded(Store.DavKind.Contacts, bob.Id, 1, "/book/bob.vcf", "\"b1\"", Pim.WriteVcf([bob]));
            Store.PutServerContact("book-check", "/book/bob.vcf", "\"b2\"", AnaCard, Pim.ReadVcf(AnaCard).Single());
            check(Store.Contacts("", "book-check").Single(c => c.Id == bob.Id) is { Name: "Ana Popescu", Dirty: false, Uses: 1 } k && k.Raw == AnaCard,
                "sync: a contact from the server keeps its card as sent (for the fields Mail Labs doesn't show)");
            check(Avatars.Photo("Ana@Work.example") is { } pic && File.ReadAllBytes(pic) is [0xFF, 0xD8, ..], "avatars: a synced contact's card photo is the sender's picture, whatever the address's case");
            Store.PutServerContact("book-check", "/book/phone-only.vcf", "\"p1\"", "", new Contact { Name = "Phone Only", Phone = "123" });
            Store.PutServerContact("book-check", "/book/dup.vcf", "\"d1\"", "", new Contact { Name = "Same Address", Email = "ana@work.example" });
            check(Store.Contacts("", "book-check").Count == 3, "contacts: a server's address book may have cards without an address or with one already elsewhere");
            Store.DeleteContact(bob.Id);
            check(Store.DavDeleted("book-check").Any(d => d.Href == "/book/bob.vcf"), "sync: deleting a server contact queues a DELETE");
            Store.SaveContact(new Contact { Name = "Local One", Email = "local.one@example.com" });
            Store.SaveContact(new Contact { Name = "", Email = "LOCAL.ONE@example.com", Phone = "555" });
            check(Store.Contacts("local.one", "local") is [{ Name: "Local One", Phone: "555", Dirty: false }], "contacts: on this computer one contact per address, as before");
        }
        finally { Store.DavDirty -= Ping; }
    }
}
