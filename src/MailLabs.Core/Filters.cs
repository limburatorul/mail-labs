using System.Text.RegularExpressions;
using MimeKit;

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

    [GeneratedRegex(@"(AND|OR)\s+\(([^,]+),([^,]+),(""(?:[^""\\]|\\.)*""|[^)]*)\)", RegexOptions.IgnoreCase)] private static partial Regex Clause();
    [GeneratedRegex(@"^(\w+)=""(.*)""\s*$")] private static partial Regex Line();

    /// <summary>
    /// Thunderbird's filter file. Folder actions keep the folder's URI as "uri:…" for the importer to map to a folder here.
    /// Conditions on things Mail Labs doesn't have (priority, age, tags, custom headers) are left out, and so are rules
    /// that lose every condition that way.
    /// </summary>
    public static List<Rule> ParseThunderbird(string text)
    {
        var rules = new List<Rule>();
        Rule? cur = null;
        foreach (var raw in text.Split('\n'))
        {
            var mt = Line().Match(raw.TrimEnd('\r'));
            if (!mt.Success) continue;
            string key = mt.Groups[1].Value, val = mt.Groups[2].Value.Replace("\\\"", "\"").Replace("\\\\", "\\");
            switch (key)
            {
                case "name":
                    cur = new Rule { Name = val };
                    rules.Add(cur);
                    break;
                case "enabled" when cur is not null: cur.Enabled = val == "yes"; break;
                case "action" when cur is not null:
                    var kind = val switch
                    {
                        "Move to folder" => Act.Move, "Copy to folder" => Act.Copy, "Mark read" => Act.MarkRead, "Mark flagged" => Act.Flag,
                        "Delete" => Act.Delete, "AddTag" => Act.Tag, "JunkScore" => Act.Spam, "Stop execution" => Act.Stop, _ => (Act?)null,
                    };
                    if (kind is { } k) cur.Actions.Add(new RuleAction { Kind = k });
                    else cur.Actions.Add(new RuleAction { Kind = Act.Stop, Value = "unsupported" });   // placeholder, dropped below
                    break;
                case "actionValue" when cur is { Actions.Count: > 0 }:
                    var last = cur.Actions[^1];
                    if (last.Kind is Act.Move or Act.Copy) last.Value = "uri:" + val;
                    else if (last.Kind == Act.Spam && val == "0") last.Kind = Act.NotSpam;
                    else last.Value = val;
                    break;
                case "condition" when cur is not null:
                    if (val.Trim() == "ALL") break;
                    foreach (Match c in Clause().Matches(val))
                    {
                        cur.MatchAll = !c.Groups[1].Value.Equals("OR", StringComparison.OrdinalIgnoreCase);
                        var field = c.Groups[2].Value.Trim().ToLowerInvariant() switch
                        {
                            "from" => Field.From, "to" => Field.To, "cc" => Field.Cc, "to or cc" => Field.AnyRecipient,
                            "all addresses" => Field.AnyRecipient, "subject" => Field.Subject, "body" => Field.Body, "size" => Field.Size,
                            "has attachment status" => Field.HasAttachment, _ => (Field?)null,
                        };
                        var op = c.Groups[3].Value.Trim().ToLowerInvariant() switch
                        {
                            "contains" => Op.Contains, "doesn't contain" => Op.NotContains, "is" => Op.Is, "isn't" => Op.IsNot,
                            "begins with" => Op.StartsWith, "ends with" => Op.EndsWith, "is greater than" => Op.GreaterThan,
                            "is less than" => Op.LessThan, "matches" => Op.Regex, _ => (Op?)null,
                        };
                        if (field is null || op is null) continue;
                        var v = c.Groups[4].Value.Trim();
                        if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1].Replace("\\\"", "\"");
                        cur.Conds.Add(new Cond { Field = field.Value, Op = op.Value, Value = v });
                    }
                    if (cur.Conds.Count == 0) cur.Enabled = false;   // nothing left to test: keep it, switched off, so it is visible
                    break;
            }
        }
        foreach (var r in rules) r.Actions.RemoveAll(a => a is { Kind: Act.Stop, Value: "unsupported" });
        rules.RemoveAll(r => r.Actions.Count == 0);
        return rules;
    }
}
