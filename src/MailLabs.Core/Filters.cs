using System.Text.RegularExpressions;
using MimeKit;
using static MailLabs.Strings;

namespace MailLabs;

/// <summary>Message filters: does a rule match a message, and Thunderbird's msgFilterRules.dat read into rules.</summary>
public static partial class Filters
{
    static string Text(Field f, MimeMessage m) => f switch
    {
        Field.From => NewMsg.Addrs(m.From),
        Field.To => NewMsg.Addrs(m.To),
        Field.Cc => NewMsg.Addrs(m.Cc),
        Field.AnyRecipient => NewMsg.Addrs(m.To) + ", " + NewMsg.Addrs(m.Cc),
        Field.Subject => m.Subject ?? "",
        Field.Body => Html.BodyText(m),
        Field.AnyText => (m.Subject ?? "") + "\n" + NewMsg.Addrs(m.From) + "\n" + Html.BodyText(m),
        _ => "",
    };

    const StringComparison ic = StringComparison.OrdinalIgnoreCase;
    /// <summary>Yes/no fields (has attachments, unread, starred): "is" and "contains" mean yes, "isn't" and "doesn't contain" no.</summary>
    static bool Yes(Op op) => op is not (Op.IsNot or Op.NotContains);
    static bool SizeMatches(Cond c, long size)
    {
        long kb = long.TryParse(c.Value, out var v) ? v : 0;
        return c.Op == Op.LessThan ? size / 1024 < kb : size / 1024 > kb;
    }

    static bool Compare(Op op, string t, string v) => op switch
    {
        Op.Contains => t.Contains(v, ic),
        Op.NotContains => !t.Contains(v, ic),
        Op.Is => t.Trim().Equals(v.Trim(), ic),
        Op.IsNot => !t.Trim().Equals(v.Trim(), ic),
        Op.StartsWith => t.TrimStart().StartsWith(v, ic),
        Op.EndsWith => t.TrimEnd().EndsWith(v, ic),
        Op.Regex => SafeRegex(t, v),
        _ => false,
    };

    public static bool Matches(Cond c, MimeMessage m, long size)
    {
        if (c.Field == Field.HasAttachment) return m.Attachments.Any() == Yes(c.Op);
        if (c.Field == Field.Size) return SizeMatches(c, size);
        return Addresses(c.Field, m) is { } a ? CompareAddresses(c.Op, Text(c.Field, m), a, c.Value) : Compare(c.Op, Text(c.Field, m), c.Value);
    }

    static IEnumerable<string>? Addresses(Field f, MimeMessage m) => f switch
    {
        Field.From => m.From.Mailboxes.Select(a => a.Address),
        Field.To => m.To.Mailboxes.Select(a => a.Address),
        Field.Cc => m.Cc.Mailboxes.Select(a => a.Address),
        Field.AnyRecipient => m.To.Mailboxes.Concat(m.Cc.Mailboxes).Select(a => a.Address),
        _ => null,
    };

    /// <summary>
    /// Address fields read as "Name &lt;address&gt;, ...": "ends with @shop.com" or "is ana@x.com" means one of the addresses,
    /// not that whole text, which ends in "&gt;". Contains and regex still see the names too.
    /// </summary>
    static bool CompareAddresses(Op op, string text, IEnumerable<string> addresses, string v) => op switch
    {
        Op.Is or Op.StartsWith or Op.EndsWith => Compare(op, text, v) || addresses.Any(a => Compare(op, a, v)),
        Op.IsNot => Compare(op, text, v) && addresses.All(a => Compare(op, a, v)),
        _ => Compare(op, text, v),
    };

    /// <summary>The addresses in a stored "Name &lt;a@x&gt;, b@y" list.</summary>
    internal static IEnumerable<string> AddressesIn(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.LastIndexOf('<') is var i and >= 0 && p.EndsWith('>') ? p[(i + 1)..^1] : p);

    /// <summary>
    /// The same test on a list row, without the body (Body means the preview): colour rules run on every row the list
    /// shows, so they can't open messages. Tags are compared as the stored keywords ($label1…).
    /// </summary>
    public static bool Matches(Cond c, Msg m)
    {
        switch (c.Field)
        {
            case Field.HasAttachment: return m.HasAttachments == Yes(c.Op);
            case Field.Unread: return !m.Flags.HasFlag(MF.Seen) == Yes(c.Op);
            case Field.Flagged: return m.Flags.HasFlag(MF.Flagged) == Yes(c.Op);
            case Field.Size: return SizeMatches(c, m.Size);
            case Field.Tags when c.Op is Op.Is or Op.IsNot: return m.TagList.Contains(c.Value.Trim(), StringComparer.OrdinalIgnoreCase) == (c.Op == Op.Is);
        }
        var t = c.Field switch
        {
            Field.From => m.FromName.Length > 0 ? $"{m.FromName} <{m.FromAddr}>" : m.FromAddr,
            Field.To => m.To,
            Field.Cc => m.Cc,
            Field.AnyRecipient => m.To + ", " + m.Cc,
            Field.Subject => m.Subject,
            Field.Body => m.Preview,
            Field.AnyText => m.Subject + "\n" + m.FromName + " " + m.FromAddr + "\n" + m.Preview,
            Field.Tags => m.Tags,
            _ => "",
        };
        return c.Field switch
        {
            Field.From => CompareAddresses(c.Op, t, [m.FromAddr], c.Value),
            Field.To or Field.Cc or Field.AnyRecipient => CompareAddresses(c.Op, t, AddressesIn(t), c.Value),
            _ => Compare(c.Op, t, c.Value),
        };
    }

    static bool SafeRegex(string text, string pattern)
    {
        try { return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
        catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException) { return false; }   // a bad pattern the user typed matches nothing
    }

    public static bool Matches(Rule r, MimeMessage m, long size) =>
        r.Conds.Count == 0 || (r.MatchAll ? r.Conds.All(c => Matches(c, m, size)) : r.Conds.Any(c => Matches(c, m, size)));

    /// <summary>The actions to take for a message: every enabled matching rule in order, until one says Stop.</summary>
    public static List<RuleAction> Plan(IEnumerable<Rule> rules, string accountId, MimeMessage m, long size, List<string>? matched = null)
    {
        var acts = new List<RuleAction>();
        foreach (var r in rules)
        {
            if (!r.Enabled || (r.AccountId is { } a && a != accountId) || !Matches(r, m, size)) continue;
            matched?.Add(r.Name);
            acts.AddRange(r.Actions.Where(x => x.Kind != Act.Stop));
            if (r.Actions.Any(x => x.Kind == Act.Stop)) break;
        }
        return acts;
    }

    [GeneratedRegex(@"\s*(AND|OR)\s+\(([^,()]+),([^,()]+),(""(?:[^""\\]|\\.)*""|[^)]*)\)")] private static partial Regex Clause();
    [GeneratedRegex(@"^(\w+)=""(.*)""\s*$")] private static partial Regex Line();
    [GeneratedRegex(@"\\([""\\])")] private static partial Regex Escaped();

    /// <summary>
    /// Thunderbird's filter file (msgFilterRules.dat). A filter comes over whole or not at all: one that tests or does
    /// something Mail Labs can't (priority, age, tags, custom headers; forward, reply…) goes to <paramref name="skipped"/>
    /// as "name: why", so no rule here does something else than the filter it came from.
    /// Folder actions keep the folder's URI as "uri:…" for <see cref="Import.MapFilterFolders"/>.
    /// </summary>
    public static List<Rule> ParseThunderbird(string text, List<string>? skipped = null)
    {
        var rules = new List<Rule>();
        Rule? cur = null;
        string? why = null;      // why the filter being read can't come over
        bool hasCondition = false;
        void End()
        {
            if (cur is not null)
            {
                // Thunderbird always writes a condition and an action, and a value for the actions that need one.
                if (!hasCondition || cur.Actions.Count == 0 || cur.Actions.Any(a => a.Kind is Act.Move or Act.Copy or Act.Tag && a.Value.Length == 0)) why ??= T("it couldn't be read");
                if (why is null) rules.Add(cur); else skipped?.Add($"{cur.Name}: {why}");
            }
            (cur, why, hasCondition) = (null, null, false);
        }
        foreach (var raw in text.Split('\n'))
        {
            if (raw.Length > 4000) { why ??= T("it couldn't be read"); continue; }   // no filter Thunderbird wrote has a line this long
            var mt = Line().Match(raw.TrimEnd('\r'));
            if (!mt.Success) continue;
            string key = mt.Groups[1].Value, val = Escaped().Replace(mt.Groups[2].Value, "$1");
            switch (key)
            {
                case "name":
                    End();
                    cur = new Rule { Name = val.Length > 200 ? val[..200] : val };
                    break;
                case "enabled" when cur is not null: cur.Enabled = val == "yes"; break;
                // When it runs, as bits: 1 on new mail, 32 on new mail after the junk check; 16 by hand, 64 after sending, 128 on archiving, 256 on a timer.
                case "type" when cur is not null:
                    if (int.TryParse(val, out var type) && (type & 33) == 0) why ??= T("in Thunderbird it doesn't run on new mail");
                    break;
                case "action" when cur is not null:
                    var kind = val switch
                    {
                        "Move to folder" => Act.Move, "Copy to folder" => Act.Copy, "Mark read" => Act.MarkRead, "Mark flagged" => Act.Flag,
                        "Delete" => Act.Delete, "AddTag" => Act.Tag, "JunkScore" => Act.Spam, "Stop execution" => Act.Stop, _ => (Act?)null,
                    };
                    if (kind is { } k) cur.Actions.Add(new RuleAction { Kind = k });
                    else why ??= T("action not available here: {0}", val);
                    break;
                case "actionValue" when cur is { Actions.Count: > 0 } && why is null:
                    var last = cur.Actions[^1];
                    if (last.Kind is Act.Move or Act.Copy) last.Value = "uri:" + val;
                    else if (last.Kind == Act.Spam && val != "100") why = T("action not available here: {0}", "JunkScore " + val);   // 0 is "not junk"
                    // The tag action here picks one of the five standard tags.
                    else if (last.Kind == Act.Tag) { if (Tags.Standard.FirstOrDefault(t => t.Key.Equals(val, ic)).Key is { } tag) last.Value = tag; else why = T("the tag isn't here: {0}", val); }
                    break;
                case "condition" when cur is not null:
                    hasCondition = true;
                    if (val.Trim() == "ALL") break;   // every message: a rule with no conditions
                    var clauses = Clause().Matches(val);
                    // Anything the clauses leave over (nested groups, a broken line), or "all of" mixed with "any of", can't be said here.
                    if (clauses.Count == 0 || Clause().Replace(val, "").Trim().Length > 0 || clauses.Select(c => c.Groups[1].Value.ToUpperInvariant()).Distinct().Count() > 1)
                    {
                        why ??= T("condition not available here: {0}", val);
                        break;
                    }
                    cur.MatchAll = !clauses[0].Groups[1].Value.Equals("OR", ic);
                    foreach (Match c in clauses)
                    {
                        // "all addresses" (it includes From) and what a filter here can't see are left out: status, date, age, priority, tag, junk, custom headers.
                        var field = c.Groups[2].Value.Trim().ToLowerInvariant() switch
                        {
                            "from" => Field.From, "to" => Field.To, "cc" => Field.Cc, "to or cc" => Field.AnyRecipient,
                            "subject" => Field.Subject, "body" => Field.Body, "size" => Field.Size,
                            "has attachment status" => Field.HasAttachment, _ => (Field?)null,
                        };
                        var op = c.Groups[3].Value.Trim().ToLowerInvariant() switch
                        {
                            "contains" => Op.Contains, "doesn't contain" => Op.NotContains, "is" => Op.Is, "isn't" => Op.IsNot,
                            "begins with" => Op.StartsWith, "ends with" => Op.EndsWith, "is greater than" => Op.GreaterThan,
                            "is less than" => Op.LessThan, _ => (Op?)null,
                        };
                        var v = c.Groups[4].Value.Trim();
                        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = Escaped().Replace(v[1..^1], "$1");
                        // Each field takes only the tests that mean the same here: a size is over or under so many KB, attachments are there or not, text is compared as text.
                        bool fits = field switch
                        {
                            null => false,
                            Field.Size => op is Op.GreaterThan or Op.LessThan && long.TryParse(v, out _),
                            Field.HasAttachment => op is Op.Is or Op.IsNot,
                            _ => op is not (null or Op.GreaterThan or Op.LessThan) && v.Length > 0,
                        };
                        if (!fits) { why ??= T("condition not available here: {0}", c.Value.Trim()); break; }
                        cur.Conds.Add(new Cond { Field = field!.Value, Op = op!.Value, Value = field == Field.HasAttachment ? "" : v });
                    }
                    break;
            }
        }
        End();
        return rules;
    }
}
