using System.Buffers.Binary;
using System.IO;
using System.Text;
using MimeKit;

namespace MailLabs;

/// <summary>
/// Adaptive spam filter, the same family as Thunderbird's: a Bayesian token count trained by "Spam" / "Not spam",
/// combined with Robinson's chi-square method. Scores are 0..1; above the threshold the message goes to Spam.
/// </summary>
public static class Spam
{
    static readonly Dictionary<string, (int Good, int Bad)> tokens = new(StringComparer.Ordinal);
    static int goodMsgs, badMsgs;
    static bool loaded;
    static readonly Lock gate = new();

    public static (int Good, int Bad) Trained { get { Load(); return (goodMsgs, badMsgs); } }

    static void Load()
    {
        lock (gate)
        {
            if (loaded) return;
            foreach (var (t, g, b) in Store.Query("SELECT token, good, bad FROM bayes", r => (r.GetString(0), r.GetInt32(1), r.GetInt32(2)))) tokens[t] = (g, b);
            goodMsgs = int.TryParse(Store.Get("bayes.good"), out var g2) ? g2 : 0;
            badMsgs = int.TryParse(Store.Get("bayes.bad"), out var b2) ? b2 : 0;
            // No word is in more messages than were learned. Until 0.20.15 each Not spam also took one off the spam count, down to
            // 0, where the filter stops judging: the words still say how many there were at least.
            foreach (var (g, b) in tokens.Values) (goodMsgs, badMsgs) = (Math.Max(goodMsgs, g), Math.Max(badMsgs, b));
            loaded = true;
        }
    }

    public static HashSet<string> Tokenize(MimeMessage m) =>
        Tokenize(m.Subject ?? "", m.From.Mailboxes.FirstOrDefault()?.Address ?? "", Html.BodyText(m));

    public static HashSet<string> Tokenize(string subject, string from, string body)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in Words(subject)) { set.Add(w); set.Add("subject:" + w); }
        if (from.Contains('@')) set.Add("from:" + from[(from.IndexOf('@') + 1)..].ToLowerInvariant());
        foreach (var w in Words(body.Length > 50_000 ? body[..50_000] : body)) set.Add(w);
        return set;
    }

    static IEnumerable<string> Words(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Append(' '))
        {
            if (char.IsLetterOrDigit(ch) || ch is '\'' or '$' or '€') { sb.Append(char.ToLowerInvariant(ch)); continue; }
            if (sb.Length is >= 3 and <= 20 && !(sb.Length > 4 && sb.ToString().All(char.IsDigit))) yield return sb.ToString();
            sb.Clear();
        }
    }

    /// <summary>Robinson–Fisher combining over the 150 most telling tokens. 0.5 when nothing is known.</summary>
    public static double Score(IEnumerable<string> words, Func<string, (int Good, int Bad)?> lookup, int nGood, int nBad)
    {
        if (nGood == 0 || nBad == 0) return 0.5;   // needs both kinds before it can tell them apart
        var probs = new List<double>();
        foreach (var w in words)
        {
            if (lookup(w) is not { } c) continue;
            double g = Math.Min(1, (double)c.Good / nGood), b = Math.Min(1, (double)c.Bad / nBad);
            if (g + b == 0) continue;
            double p = b / (g + b), n = c.Good + c.Bad;
            double f = (0.5 + n * p) / (1 + n);   // Robinson's correction: rare words count less
            if (Math.Abs(f - 0.5) >= 0.1) probs.Add(Math.Clamp(f, 0.0001, 0.9999));
        }
        if (probs.Count == 0) return 0.5;
        probs = [.. probs.OrderByDescending(f => Math.Abs(f - 0.5)).Take(150)];
        double lnP = 0, lnQ = 0;
        foreach (var f in probs) { lnP += Math.Log(f); lnQ += Math.Log(1 - f); }
        double s = 1 - ChiQ(-2 * lnQ, 2 * probs.Count), h = 1 - ChiQ(-2 * lnP, 2 * probs.Count);
        return (s - h + 1) / 2;
    }

    /// <summary>P(χ² ≥ x) for an even number of degrees of freedom.</summary>
    static double ChiQ(double x, int df)
    {
        double m = x / 2, term = Math.Exp(-m), sum = term;
        for (int i = 1; i < df / 2; i++) { term *= m / i; sum += term; }
        return Math.Min(sum, 1);
    }

    public static double Score(MimeMessage m)
    {
        Load();
        lock (gate) return Score(Tokenize(m), w => tokens.TryGetValue(w, out var c) ? c : null, goodMsgs, badMsgs);
    }

    /// <summary>Learns one message. <paramref name="undo"/> takes back an earlier opposite verdict on it (Spam → Not spam).</summary>
    public static void Train(MimeMessage m, bool spam, bool undo = false) => Train(Tokenize(m), spam, undo);

    public static void Train(HashSet<string> words, bool spam, bool undo)
    {
        Load();
        lock (gate)
        {
            using var c = Store.Open();
            Store.Exec(c, "BEGIN IMMEDIATE");
            foreach (var w in words)
            {
                var (g, b) = tokens.GetValueOrDefault(w);
                if (spam) { b++; if (undo && g > 0) g--; } else { g++; if (undo && b > 0) b--; }
                tokens[w] = (g, b);
                Store.Exec(c, "INSERT OR REPLACE INTO bayes(token, good, bad) VALUES($1,$2,$3)", w, g, b);
            }
            if (spam) { badMsgs++; if (undo && goodMsgs > 0) goodMsgs--; } else { goodMsgs++; if (undo && badMsgs > 0) badMsgs--; }
            Store.Exec(c, "INSERT OR REPLACE INTO kv(key, value) VALUES('bayes.good', $1), ('bayes.bad', $2)", goodMsgs.ToString(), badMsgs.ToString());
            Store.Exec(c, "COMMIT");
        }
    }

    /// <summary>
    /// Reads Thunderbird's training.dat (big-endian: 0xFEEDFACE, good and junk message counts, then the good and the
    /// junk token lists, each a count followed by (count, length, UTF-8 bytes)), so its years of training carry over.
    /// </summary>
    public static (int Good, int Bad, Dictionary<string, (int Good, int Bad)> Tokens) ReadThunderbird(Stream s)
    {
        var r = new BinaryReader(s);
        uint U() => BinaryPrimitives.ReadUInt32BigEndian(r.ReadBytes(4));
        if (U() != 0xFEEDFACE) throw new InvalidDataException("Not a Thunderbird training file.");
        int good = (int)U(), bad = (int)U();
        var dict = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        for (int list = 0; list < 2; list++)
        {
            uint n = U();
            for (uint i = 0; i < n; i++)
            {
                int count = (int)U(), len = (int)U();
                if (len > 4096) throw new InvalidDataException("Damaged training file.");
                var w = Encoding.UTF8.GetString(r.ReadBytes(len));
                var (g, b) = dict.GetValueOrDefault(w);
                dict[w] = list == 0 ? (g + count, b) : (g, b + count);
            }
        }
        return (good, bad, dict);
    }

    public static void Merge(int good, int bad, Dictionary<string, (int Good, int Bad)> add)
    {
        Load();
        lock (gate)
        {
            using var c = Store.Open();
            Store.Exec(c, "BEGIN IMMEDIATE");
            foreach (var (w, (g, b)) in add)
            {
                var (g0, b0) = tokens.GetValueOrDefault(w);
                tokens[w] = (g0 + g, b0 + b);
                Store.Exec(c, "INSERT OR REPLACE INTO bayes(token, good, bad) VALUES($1,$2,$3)", w, g0 + g, b0 + b);
            }
            goodMsgs += good;
            badMsgs += bad;
            Store.Exec(c, "INSERT OR REPLACE INTO kv(key, value) VALUES('bayes.good', $1), ('bayes.bad', $2)", goodMsgs.ToString(), badMsgs.ToString());
            Store.Exec(c, "COMMIT");
        }
    }
}
