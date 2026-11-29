using System.Text.Json.Serialization;
using MimeKit;

namespace MailLabs;

/// <summary>
/// An address an account sends as. Every account has its own address as the first identity (built from DisplayName,
/// Email and the default signatures, never stored twice); aliases come after it, kept in <see cref="Account.Aliases"/>.
/// The account's SMTP server sends for all of them, so it must allow those From addresses.
/// </summary>
public sealed class Identity
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    /// <summary>From before the signature library (<see cref="Sig.Migrate"/>): kept for an older Mail Labs, no longer edited.</summary>
    public string Signature { get; set; } = "";
    /// <summary>The library signature (its Id) a new message from this address starts with; "" for none.</summary>
    public string SignatureNew { get; set; } = "";
    /// <summary>The same for replies and forwards.</summary>
    public string SignatureReply { get; set; } = "";
    /// <summary>Empty: answers come back to <see cref="Email"/>.</summary>
    public string ReplyTo { get; set; } = "";

    /// <summary>The account that sends it: what goes to <see cref="Outbox.Queue"/>. Set by <see cref="Account.Identities"/>.</summary>
    [JsonIgnore] public Account Account { get; internal set; } = null!;
    [JsonIgnore] public bool IsDefault { get; internal set; }

    public override string ToString() => Name.Length > 0 ? $"{Name} <{Email}>" : Email;

    /// <summary>Puts this identity on a message being written: From, and Reply-To when it has one.</summary>
    public void ApplyTo(MimeMessage m)
    {
        m.From.Clear();
        m.From.Add(new MailboxAddress(Name, Email));
        m.ReplyTo.Clear();
        if (ReplyTo.Length > 0 && InternetAddressList.TryParse(ReplyTo, out var r)) m.ReplyTo.AddRange(r.Mailboxes);
    }

    /// <summary>
    /// Who answers or forwards a message: the identity it was sent to (To, then Cc, Delivered-To, X-Original-To), looked
    /// for in <paramref name="current"/> first and then in the other accounts; else <paramref name="current"/>'s own address.
    /// </summary>
    public static Identity ForReply(IEnumerable<Account> accounts, Account current, MimeMessage original)
    {
        var mine = current.Identities.Concat(accounts.Where(a => a != current && a.Kind != "local").SelectMany(a => a.Identities)).ToList();
        var to = original.To.Mailboxes.Concat(original.Cc.Mailboxes).Select(x => x.Address)
            .Concat(new[] { "Delivered-To", "X-Original-To" }.SelectMany(h => original.Headers.Where(x => x.Field.Equals(h, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(h => InternetAddressList.TryParse(h.Value, out var l) ? l.Mailboxes.Select(x => x.Address) : []));
        foreach (var addr in to)
            if (mine.FirstOrDefault(i => i.Email.Equals(addr, StringComparison.OrdinalIgnoreCase)) is { } hit) return hit;
        return current.Identities[0];
    }
}

public sealed partial class Account
{
    /// <summary>Extra From addresses; the account's own address isn't among them (it is always <see cref="Identities"/>[0]).</summary>
    public List<Identity> Aliases { get; set; } = [];

    /// <summary>The account's own address first, then its aliases.</summary>
    [JsonIgnore]
    public IReadOnlyList<Identity> Identities
    {
        get
        {
            var all = new List<Identity> { new() { Name = DisplayName, Email = Email, Signature = Signature, SignatureNew = SignatureNew, SignatureReply = SignatureReply, Account = this, IsDefault = true } };
            foreach (var x in Aliases) { x.Account = this; all.Add(x); }
            return all;
        }
    }

    /// <summary>One of this account's addresses (its own or an alias): left out of Reply All.</summary>
    public bool Owns(string address) => Identities.Any(i => i.Email.Equals(address, StringComparison.OrdinalIgnoreCase));
}
