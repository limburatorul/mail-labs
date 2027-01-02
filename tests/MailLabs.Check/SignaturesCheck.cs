using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MailLabs;
using MimeKit;

/// <summary>
/// Checks for the signature library (Signatures.cs): moving the old one-per-account signatures in, which signature an
/// address starts with, the swap in place, what a draft and a template carry, the plain text, pictures on the way
/// out, Outlook's and Thunderbird's signatures. No network, nothing outside a temporary folder.
/// </summary>
static class SignaturesCheck
{
    const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    /// <summary>
    /// A signature as Outlook saves it (Word 15's HTML, cut to one table): the namespaces, the conditional comments
    /// with settings and VML, the style block, the classes, mso-* styles and &lt;o:p&gt;; the picture twice, as VML and,
    /// between downlevel-revealed markers, as the &lt;img&gt; that counts. Its files folder has the suffix a Romanian
    /// Office gives it, percent-encoded as Word writes it. Saved as Windows-1252, which the en dash and the é need.
    /// </summary>
    const string WordHtml = """
        <html xmlns:v="urn:schemas-microsoft-com:vml"
        xmlns:o="urn:schemas-microsoft-com:office:office"
        xmlns:w="urn:schemas-microsoft-com:office:word"
        xmlns:m="http://schemas.microsoft.com/office/2004/12/omml"
        xmlns="http://www.w3.org/TR/REC-html40">

        <head>
        <meta http-equiv=Content-Type content="text/html; charset=windows-1252">
        <meta name=ProgId content=Word.Document>
        <meta name=Generator content="Microsoft Word 15">
        <meta name=Originator content="Microsoft Word 15">
        <link rel=File-List href="Ana%20Pop_fi%C8%99iere/filelist.xml">
        <!--[if gte mso 9]><xml>
         <o:OfficeDocumentSettings>
          <o:AllowPNG/>
         </o:OfficeDocumentSettings>
        </xml><![endif]-->
        <link rel=themeData href="Ana%20Pop_fi%C8%99iere/themedata.thmx">
        <style>
        <!--
         /* Font Definitions */
         @font-face
        	{font-family:Calibri;
        	panose-1:2 15 5 2 2 2 4 3 2 4;
        	mso-font-charset:238;}
         /* Style Definitions */
         p.MsoNormal, li.MsoNormal, div.MsoNormal
        	{mso-style-unhide:no;
        	margin:0cm;
        	font-size:11.0pt;
        	font-family:"Calibri",sans-serif;
        	mso-fareast-language:EN-US;}
        a:link, span.MsoHyperlink
        	{mso-style-priority:99;
        	color:#0563C1;
        	text-decoration:underline;}
        @page WordSection1
        	{size:612.0pt 792.0pt;
        	margin:70.85pt 70.85pt 70.85pt 70.85pt;}
        div.WordSection1
        	{page:WordSection1;}
        -->
        </style>
        <!--[if gte mso 10]>
        <style>
         /* Style Definitions */
         table.MsoNormalTable
        	{mso-style-name:"Table Normal";
        	mso-padding-alt:0cm 5.4pt 0cm 5.4pt;}
        </style>
        <![endif]-->
        </head>

        <body lang=RO link="#0563C1" vlink="#954F72" style='tab-interval:36.0pt;
        word-wrap:break-word'>

        <div class=WordSection1>

        <table class=MsoNormalTable border=0 cellspacing=0 cellpadding=0
         style='border-collapse:collapse;mso-yfti-tbllook:1184;mso-padding-alt:0cm 0cm 0cm 0cm'>
         <tr style='mso-yfti-irow:0;mso-yfti-firstrow:yes;mso-yfti-lastrow:yes'>
          <td width=76 valign=top style='width:57.0pt;border:none;border-right:solid #0F8C8C 1.5pt;
          padding:0cm 8.0pt 0cm 0cm'>
          <p class=MsoNormal><span style='mso-no-proof:yes'><!--[if gte vml 1]><v:shapetype
           id="_x0000_t75" coordsize="21600,21600" o:spt="75" o:preferrelative="t"
           path="m@4@5l@4@11@9@11@9@5xe" filled="f" stroked="f">
           <v:stroke joinstyle="miter"/>
           <v:path o:extrusionok="f" gradientshapeok="t" o:connecttype="rect"/>
           <o:lock v:ext="edit" aspectratio="t"/>
          </v:shapetype><v:shape id="Picture_x0020_1" o:spid="_x0000_i1025" type="#_x0000_t75"
           alt="Northfield" style='width:48pt;height:48pt;visibility:visible;
           mso-wrap-style:square'>
           <v:imagedata src="Ana%20Pop_fi%C8%99iere/image001.png" o:title="Northfield"/>
          </v:shape><![endif]--><![if !vml]><img width=64 height=64
          src="Ana%20Pop_fi%C8%99iere/image001.png" alt=Northfield v:shapes="Picture_x0020_1"><![endif]></span><span
          style='mso-fareast-language:RO'><o:p></o:p></span></p>
          </td>
          <td valign=top style='border:none;padding:0cm 0cm 0cm 8.0pt'>
          <p class=MsoNormal><b><span style='font-size:12.0pt;font-family:"Segoe UI",sans-serif;
          color:#0F8C8C;mso-fareast-language:RO'>Renée Pop – Designer<o:p></o:p></span></b></p>
          <p class=MsoNormal style='margin-top:2.0pt'><span style='font-size:10.0pt;font-family:"Segoe UI",sans-serif;
          color:#595959;mso-fareast-language:RO'>Northfield Studio, a small design
          office<o:p></o:p></span></p>
          <p class=MsoNormal><span style='font-size:10.0pt;font-family:"Segoe UI",sans-serif;
          mso-fareast-language:RO'><a href="https://northfield.example/"><span
          style='color:#0563C1'>northfield.example</span></a><o:p></o:p></span></p>
          </td>
         </tr>
        </table>

        <p class=MsoNormal><o:p>&nbsp;</o:p></p>

        </div>

        </body>

        </html>
        """;

    static Settings Old()
    {
        var work = new Account { Id = "W", Kind = "imap", Name = "Work", Email = "ana@work.example", DisplayName = "Ana Pop", Signature = "<b>Ana</b><br>Work" };
        work.Aliases.Add(new Identity { Name = "Sales", Email = "sales@work.example", Signature = "Sales team" });
        work.Aliases.Add(new Identity { Name = "Ana Pop", Email = "ana.pop@work.example", Signature = "<b>Ana</b><br>Work" });
        return new Settings
        {
            Accounts =
            [
                work,
                new Account { Id = "H", Kind = "imap", Email = "ana@home.example", Signature = "<b>Ana</b><br>Work" },   // no name: its address stands for it
                new Account { Id = "N", Kind = "imap", Name = "No signature", Email = "none@home.example", Signature = "  " },
            ],
        };
    }

    public static void Run(Action<bool, string> check)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "maillabs-sig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try { Checks(check, tmp); FileChecks(check, tmp); }
        finally { try { Directory.Delete(tmp, true); } catch (IOException) { } }
    }

    static void Checks(Action<bool, string> check, string tmp)
    {
        // ---- the old signatures move into the library ----
        var s = Old();
        Sig.Migrate(s);
        var work = s.Accounts[0];
        var first = s.Signatures.FirstOrDefault();
        check(s.Signatures.Count == 2 && first is { Name: "Work", Html: "<b>Ana</b><br>Work" } && s.Signatures[1] is { Name: "sales@work.example", Html: "Sales team" } && s.SignaturesMigrated,
            "signatures: the old ones become library entries named after the account or the identity's address, the same text once");
        check(work.SignatureNew == first!.Id && work.SignatureReply == first.Id && work.Aliases[0].SignatureNew == s.Signatures[1].Id && work.Aliases[0].SignatureReply == s.Signatures[1].Id
            && work.Aliases[1].SignatureNew == first.Id && s.Accounts[1].SignatureNew == first.Id && s.Accounts[2] is { SignatureNew: "", SignatureReply: "" },
            "signatures: each account and identity gets its entry as both defaults; an empty one gets none");
        check(work.Signature == "<b>Ana</b><br>Work" && work.Aliases[0].Signature == "Sales team", "signatures: the old fields stay as they were, for an older Mail Labs");
        work.SignatureReply = "";
        Sig.Migrate(s);
        check(s.Signatures.Count == 2 && work.SignatureReply == "", "signatures: moved once: a default set to none later stays none");

        // settings.json from before the library, and from after it
        var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var before = JsonSerializer.Deserialize<Settings>("""{"Accounts":[{"Id":"A","Kind":"imap","Name":"Old","Email":"a@x.example","Signature":"Kind regards","Aliases":[{"Name":"B","Email":"b@x.example","Signature":"B"}]}],"Theme":"dark"}""", json)!;
        Sig.Migrate(before);
        var after = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(before, json), json)!;
        Sig.Migrate(after);
        check(before.Signatures.Count == 2 && after.Signatures.Count == 2 && after.Signatures[0].Id == before.Signatures[0].Id && after.Accounts[0].SignatureNew == before.Signatures[0].Id
            && after.Accounts[0].Aliases[0].SignatureReply == before.Signatures[1].Id && after.Accounts[0].Signature == "Kind regards" && after.Theme == "dark",
            "signatures: settings from before the library load and move over; saved and loaded again nothing is moved twice");

        // ---- which signature an address starts with ----
        var logo = Sig.Add(s, "Logo", $"<table><tr><td><img src=\"data:image/png;base64,{Png}\" width=\"32\"></td><td><b style=\"color:#0f8c8c\">Ana Pop</b></td></tr></table><div><a href=\"https://work.example\">work.example</a></div>");
        work.SignatureNew = logo.Id;
        work.SignatureReply = first.Id;
        work.Aliases[0].SignatureReply = "";
        var own = work.Identities[0];
        var sales = work.Identities[1];
        check(Sig.Default(s, own, reply: false) == logo && Sig.Default(s, own, reply: true) == first, "signatures: the account's own address has one for new messages and one for replies and forwards");
        check(Sig.Default(s, sales, reply: false) == s.Signatures[1] && Sig.Default(s, sales, reply: true) is null && Sig.Default(s, null, false) is null, "signatures: an identity has its own two; none is none");
        work.Aliases[1].SignatureNew = "gone";
        check(Sig.Default(s, work.Identities[2], reply: false) is null, "signatures: a default that is no longer in the library is none");
        check(Sig.UniqueName(s, "Work") == "Work (2)" && Sig.UniqueName(s, " Fresh ") == "Fresh" && Sig.ByName(s, "LOGO") == logo, "signatures: names are told apart with a number, and found whatever the case");

        // ---- the block in a message, swapped in place ----
        var theirs = $"<p>See you.</p><div id=\"{Sig.Marker}\" data-sig=\"zz\">Their signature</div>";   // mail written in another Mail Labs
        var reply = Sig.Start(first) + Sig.Quote("<div>On Monday, Dan wrote:</div><blockquote type=\"cite\">" + theirs + "</blockquote>");
        check(reply.StartsWith("<div><br></div><div><br></div><div id=\"ml-signature\"") && reply.IndexOf("Work", StringComparison.Ordinal) < reply.IndexOf("Dan wrote", StringComparison.Ordinal)
            && Sig.Current(reply) == first.Id, "signatures: a reply starts with the line to write on, a blank line, the signature, then the original under it");
        var written = reply.Replace("<div><br></div><div><br></div>", "<div>Hello Dan,</div><div>Thursday works.</div>");
        var swapped = Sig.Swap(written, logo);
        check(swapped.Contains("<div>Hello Dan,</div><div>Thursday works.</div><div id=\"ml-signature\" data-sig=\"" + logo.Id + "\">") && Count(swapped, "id=\"ml-signature\"") == 1
            && !swapped.Contains("<b>Ana</b><br>Work") && swapped.Contains("Their signature") && swapped.Contains("<blockquote type=\"cite\"><p>See you.</p>") && Sig.Current(swapped) == logo.Id
            && swapped.Length == written.Length - Sig.Block(first).Length + Sig.Block(logo).Length,
            "signatures: another one takes the block's place: no second signature, the text above and the original below untouched");
        var edited = written.Replace("<b>Ana</b><br>Work</div>", "<b>Ana</b><br>Work<div>mobile <div>0700</div></div>typed here</div>");
        var again = Sig.Swap(edited, s.Signatures[1]);
        check(!again.Contains("0700") && !again.Contains("typed here") && again.Contains("Sales team</div><div id=\"ml-quote\">") && again.Contains("Thursday works."),
            "signatures: a block that was written in is replaced whole, the divs typed inside it too");
        var none = Sig.Swap(again, null);
        check(Sig.Current(none) == "" && !none.Contains("Sales team") && Sig.Swap(none, logo) == swapped, "signatures: (none) leaves an empty block, so the next one lands in the same place");
        var deleted = Sig.Strip(written);
        check(Sig.Current(deleted) is null && Sig.Swap(deleted, logo).Contains("Thursday works.</div>" + Sig.Block(logo) + "<div id=\"ml-quote\">"), "signatures: with the block deleted by hand, a new one goes above the original");
        check(Sig.Swap("<div>Hi</div>", first) == "<div>Hi</div>" + Sig.Block(first), "signatures: and at the end of a message that quotes nothing");
        var legacy = "<br><br><br><div class=\"sig\">-- <br>Old one</div><br><div>On Monday</div>";   // a draft from before the library
        check(Sig.Current(legacy) == "" && Sig.Swap(legacy, first) == "<br><br><br>" + Sig.Block(first) + "<br><div>On Monday</div>", "signatures: a draft from before the library has its old block replaced too");
        check(Sig.SwapScript(written, logo).StartsWith("document.querySelector('#ed #ml-signature').outerHTML=") && Sig.SwapScript(legacy, logo).StartsWith("document.querySelector('#ed div.sig').outerHTML=")
            && Sig.SwapScript(deleted, logo).StartsWith("document.getElementById('ed').innerHTML=") && Sig.SwapScript(written, logo).Contains(JsonSerializer.Serialize(Sig.Block(logo))),
            "signatures: in the editor the block's element is replaced where it stands; with no block the text is set anew");

        // ---- a draft and a template don't get a second one ----
        var bb = new BodyBuilder();
        Html.SetBody(bb, Sig.Start(logo).Replace("<div><br></div><div><br></div>", "<div>Draft text</div>"));
        var draft = new MimeMessage { Body = bb.ToMessageBody() };
        var reopened = Html.WithDataImages(draft, Html.Quotable(draft));   // what the compose window loads for a draft
        check(Count(reopened, "id=\"ml-signature\"") == 1 && Sig.Current(reopened) == logo.Id && reopened.Contains("data:image/png;base64," + Png)
            && Count(Sig.Swap(reopened, first), "id=\"ml-signature\"") == 1 && Sig.Swap(reopened, first).Contains("<div>Draft text</div>"),
            "signatures: a draft comes back with its one block, its picture and which signature it is; swapping still leaves one");
        var template = Sig.Strip("<div>Hi {first name},</div>" + Sig.Block(logo) + "<div>PS</div>");
        check(template == "<div>Hi {first name},</div><div>PS</div>" && Sig.Strip(template) == template, "signatures: a template keeps the text without the signature block, so the message's own stays the only one");

        // ---- the plain text copy ----
        var text = Html.ToText(written.Replace(Sig.Block(first), Sig.Block(logo)));
        check(text.StartsWith("Hello Dan,\nThursday works.\n") && text.Contains("Ana Pop") && text.Contains("\nwork.example") && text.IndexOf("Ana Pop", StringComparison.Ordinal) < text.IndexOf("Dan wrote", StringComparison.Ordinal)
            && !text.Contains('<') && !text.Contains("base64"), $"signatures: the plain text has the signature's words above the original, no markup or picture data: \"{text.Replace("\n", "|")}\"");
        check(Html.ToText("<table><tr><td>Ana Pop</td><td>Designer</td></tr><tr><td>Phone</td><td>0700</td></tr></table>") == "Ana Pop Designer \nPhone 0700", "signatures: a table's columns don't run together in plain text");

        // ---- pictures ----
        var html = draft.HtmlBody!;
        var inline = draft.BodyParts.OfType<MimePart>().SingleOrDefault(p => p.ContentType.IsMimeType("image", "png"));
        check(inline is { ContentId.Length: > 0 } && html.Contains("src=\"cid:" + inline.ContentId + "\"") && !html.Contains("data:image")
            && draft.TextBody is { } dt && dt.Contains("Ana Pop") && !dt.Contains("base64"), "signatures: on the way out a signature's picture is an inline part the HTML points to by cid, not a data: URI");
        var big = "<div>x</div><img src=\"data:image/png;base64," + new string('A', (Sig.MaxPicture + 3000) * 4 / 3) + "\"><img src=\"data:image/png;base64," + Png + "\">";
        check(Sig.WithoutBigPictures(big, out bool dropped) == "<div>x</div><img src=\"data:image/png;base64," + Png + "\">" && dropped
            && Sig.WithoutBigPictures(logo.Html, out bool kept) == logo.Html && !kept, "signatures: a pasted picture over the limit is left out, the others stay");
        var pic = Path.Combine(tmp, "logo.png");
        File.WriteAllBytes(pic, Convert.FromBase64String(Png));
        File.WriteAllBytes(Path.Combine(tmp, "huge.png"), new byte[Sig.MaxPicture + 1]);
        File.WriteAllText(Path.Combine(tmp, "notes.txt"), "not a picture");
        check(Sig.DataUri(pic) == "data:image/png;base64," + Png && Sig.DataUri(Path.Combine(tmp, "huge.png")) is null && Sig.DataUri(Path.Combine(tmp, "notes.txt")) is null && Sig.DataUri(Path.Combine(tmp, "missing.png")) is null,
            "signatures: a picture file becomes a data: URI; too big, not a picture or missing is refused");

        // ---- Outlook's signatures ----
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var outlook = Path.Combine(tmp, "Signatures");
        var files = Path.Combine(outlook, "Ana Pop_fișiere");
        Directory.CreateDirectory(files);
        File.WriteAllBytes(Path.Combine(files, "image001.png"), Convert.FromBase64String(Png));
        File.WriteAllBytes(Path.Combine(outlook, "Ana Pop.htm"), Encoding.GetEncoding(1252).GetBytes(WordHtml));
        File.WriteAllBytes(Path.Combine(tmp, "outside.png"), Convert.FromBase64String(Png));
        File.WriteAllText(Path.Combine(outlook, "Short.htm"), "<html><head><meta charset=\"utf-8\"></head><body><p class=MsoNormal>Ștefan<o:p></o:p></p><img src=\"../outside.png\"><img src=\"https://work.example/logo.png\"></body></html>", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outlook, "Empty.htm"), "<html><body><p class=MsoNormal><o:p>&nbsp;</o:p></p></body></html>");
        File.WriteAllText(Path.Combine(outlook, "Ana Pop.txt"), "Renée Pop");
        var lib = new Settings();
        int added = Sig.ImportOutlook(lib, outlook);
        var word = lib.Signatures.FirstOrDefault(x => x.Name == "Ana Pop")?.Html ?? "";
        string[] gone = ["<!--", "-->", "[if", "endif", "mso-", "<o:p", "<v:", "v:shapes", "MsoNormal", "WordSection", "<style", "<head", "<body", "<html", "<meta", "<link", "xmlns", "class=", "lang=", "tab-interval", "\n", "\r", "Font Definitions"];
        check(added == 2 && lib.Signatures.Select(x => x.Name).SequenceEqual(["Ana Pop", "Short"]), $"outlook: every .htm with something in it becomes a library entry under its file's name ({added})");
        check(gone.All(g => !word.Contains(g, StringComparison.OrdinalIgnoreCase)), "outlook: Word's own things are gone: " + string.Join(" ", gone.Where(g => word.Contains(g, StringComparison.OrdinalIgnoreCase)).Select(g => g.Trim())));
        check(word.Contains("Renée Pop – Designer") && word.Contains("Northfield Studio, a small design office"), "outlook: the text is read in the file's own encoding, lines Word wrapped are one again");
        check(word.Contains("font-size:12.0pt;font-family:'Segoe UI',sans-serif;color:#0F8C8C") && word.Contains("<a href=\"https://northfield.example/\"><span style=\"color:#0563C1\">northfield.example</span></a>")
            && word.Contains("<table") && word.Contains("border-collapse:collapse") && word.Contains("border-right:solid #0F8C8C 1.5pt") && word.Contains("<b>"),
            "outlook: fonts, colours, the link and the table stay");
        check(Count(word, "<img") == 1 && word.Contains("src=\"data:image/png;base64," + Png + "\"") && word.Contains("width=64") && word.Contains("alt=Northfield"),
            "outlook: the picture is taken from the files folder the HTML names (its suffix is Office's language) and kept inside the signature");
        check(Count(word, "<p style=\"margin:0\">") == 4 && word.Contains("<p style=\"margin-top:2.0pt\">"), "outlook: paragraphs keep Word's close lines without its classes; one with its own margin keeps that");
        var shortOne = lib.Signatures[1].Html;
        check(shortOne.Contains("Ștefan") && !shortOne.Contains("outside") && Count(shortOne, "<img") == 1 && shortOne.Contains("https://work.example/logo.png"),
            "outlook: UTF-8 files are read as such; a picture outside the signatures folder is not taken, one on the web stays a link");
        check(Sig.ImportOutlook(lib, outlook) == 0 && lib.Signatures.Count == 2, "outlook: importing again adds nothing");
        lib.Signatures[0].Html += "<div>changed here</div>";
        check(Sig.ImportOutlook(lib, outlook) == 1 && lib.Signatures[2].Name == "Ana Pop (2)" && Sig.ImportOutlook(lib, Path.Combine(tmp, "nowhere")) == 0, "outlook: one edited here since comes in again beside it, numbered; no Outlook folder is nothing to import");

        // ---- pictures on the web (a signature generator's server) ----
        var hosted = "<table><tr><td><img width=96 src=\"https://cdn.example/a.png\"></td><td><img src=\"https://cdn.example/a.png\"><img src=\"https://other.example/b.png?x=1&amp;y=2\"><img src=\"https://cdn.example/page.png\"><img src=\"https://gone.example/c.png\"></td></tr></table>";
        var asked = new List<string>();
        var fetched = Sig.EmbedWebPictures(hosted, u =>
        {
            asked.Add(u.AbsoluteUri);
            return Task.FromResult<byte[]?>(u.Host == "gone.example" ? null : u.AbsolutePath == "/page.png" ? Encoding.UTF8.GetBytes("<html>not found</html>") : Convert.FromBase64String(Png));
        }).Result;
        check(Sig.WebPictureHosts(hosted).SequenceEqual(["cdn.example", "other.example", "gone.example"]) && Sig.WebPictureHosts(fetched).SequenceEqual(["cdn.example", "gone.example"])
            && Count(fetched, "src=\"data:image/png;base64," + Png + "\"") == 3 && fetched.Contains("width=96") && fetched.Contains("<table>")
            && fetched.Contains("https://cdn.example/page.png") && fetched.Contains("https://gone.example/c.png") && asked.Count == 4 && asked.Contains("https://other.example/b.png?x=1&y=2"),
            "web pictures: downloaded once each and kept inside; a page that isn't a picture or one that can't be had stays a link");

        // ---- pasted from Outlook (the clipboard's text/html) ----
        var clipDir = Path.Combine(tmp, "clip", "msohtmlclip1", "01");
        Directory.CreateDirectory(clipDir);
        File.WriteAllBytes(Path.Combine(clipDir, "clip_image001.png"), Convert.FromBase64String(Png));
        var clipUri = new Uri(Path.Combine(clipDir, "clip_image001.png")).AbsoluteUri;
        var clipboard = "Version:0.9\r\nStartHTML:00000097\r\n<html xmlns:v=\"urn:schemas-microsoft-com:vml\"><head><style>p.MsoNormal{margin:0cm;font-size:11.0pt}</style></head><body><!--StartFragment-->"
            + "<table class=MsoNormalTable border=0 cellspacing=0 cellpadding=0 style='border-collapse:collapse;mso-yfti-tbllook:1184'><tr><td width=80 valign=top style='border-right:solid #0F8C8C 1.5pt;mso-border-right-alt:solid'>"
            + "<p class=MsoNormal><!--[if gte vml 1]><v:shape id=\"Picture_x0020_1\" style='width:48pt'><v:imagedata src=\"" + clipUri + "\" o:title=\"\"/></v:shape><![endif]--><![if !vml]><img width=64 height=64 src=\"" + clipUri + "\" alt=Logo v:shapes=\"Picture_x0020_1\"><![endif]><o:p></o:p></p></td>"
            + "<td align=center><p class=MsoNormal align=center style='text-align:center'><b><span style='font-size:14.0pt;color:#0F8C8C;mso-ansi-language:RO'>Ana Pop</span></b> <a href=\"https://work.example\" onclick=\"alert(1)\">work</a> <a href=\"javascript:alert(2)\">x</a>"
            + "<img src=\"file:///C:/Windows/secret.png\"><img src=\"cid:image002.png@01DA\"><script>alert(3)</script><o:p></o:p></p></td></tr></table><!--EndFragment--></body></html>";
        var pasted = Sig.Pasted(clipboard, Path.Combine(tmp, "clip"));
        check(pasted.Contains("<table") && pasted.Contains("border-collapse:collapse") && pasted.Contains("border-right:solid #0F8C8C 1.5pt") && pasted.Contains("text-align:center") && pasted.Contains("align=center")
            && pasted.Contains("font-size:14.0pt;color:#0F8C8C") && pasted.Contains("width=80") && pasted.Contains("<b>"), "paste: a signature copied from Outlook keeps its table, alignment, font sizes and colours");
        check(Count(pasted, "<img") == 1 && pasted.Contains("src=\"data:image/png;base64," + Png + "\"") && pasted.Contains("width=64"), "paste: Office's picture (a temp file) comes inside, once; VML, cid: and files outside the temp folder don't");
        string[] unsafeBits = ["<script", "onclick", "javascript:", "alert(3)", "mso-", "<o:p", "<v:", "class=", "<style", "StartFragment", "Version:0.9", "file:"];
        check(unsafeBits.All(b => !pasted.Contains(b, StringComparison.OrdinalIgnoreCase)), "paste: no scripts, handlers, javascript: links, Word's leftovers or file links: " + string.Join(" ", unsafeBits.Where(b => pasted.Contains(b, StringComparison.OrdinalIgnoreCase))));
        var web = Sig.Pasted("<div style=\"color:#333\"><img src=\"https://work.example/logo.png\"><img src=\"data:image/png;base64," + Png + "\"><span onmouseover=\"x()\">Ana</span></div>");
        check(web.Contains("https://work.example/logo.png") && web.Contains("data:image/png;base64," + Png) && web.Contains("color:#333") && !web.Contains("onmouseover"), "paste: from Outlook on the web, pictures inside stay, ones on the web stay links (nothing is fetched)");
        var sent = new BodyBuilder();
        Html.SetBody(sent, pasted);
        var sentMsg = new MimeMessage { Body = sent.ToMessageBody() };
        check(sentMsg.BodyParts.OfType<MimePart>().SingleOrDefault(p => p.ContentType.IsMimeType("image", "png")) is { ContentId: { } pcid } && sentMsg.HtmlBody!.Contains("cid:" + pcid) && !sentMsg.HtmlBody.Contains("data:image"),
            "paste: on the way out the pasted picture is an inline part");

        // ---- Thunderbird's signatures ----
        var sigFile = Path.Combine(tmp, "sig.html");
        File.WriteAllText(sigFile, "<html><body><b>Sales</b> <img src=\"" + new Uri(pic).AbsoluteUri + "\"><script>alert(1)</script></body></html>");
        File.WriteAllText(Path.Combine(tmp, "sig.txt"), "Ana\r\nSupport <team>");
        var prefs = new Dictionary<string, string>
        {
            ["mail.accountmanager.accounts"] = "account1",
            ["mail.account.account1.server"] = "server1",
            ["mail.account.account1.identities"] = "id1,id2,id3,id4",
            ["mail.server.server1.type"] = "imap", ["mail.server.server1.hostname"] = "imap.work.example", ["mail.server.server1.userName"] = "ana@work.example", ["mail.server.server1.name"] = "Work",
            ["mail.identity.id1.useremail"] = "ana@work.example", ["mail.identity.id1.fullName"] = "Ana Pop",
            ["mail.identity.id1.htmlSigText"] = "Ana Pop\nWork & Co", ["mail.identity.id1.htmlSigFormat"] = "false",
            ["mail.identity.id2.useremail"] = "sales@work.example", ["mail.identity.id2.fullName"] = "Sales", ["mail.identity.id2.reply_to"] = "office@work.example",
            ["mail.identity.id2.attach_signature"] = "true", ["mail.identity.id2.sig_file"] = sigFile, ["mail.identity.id2.htmlSigText"] = "not this one",
            ["mail.identity.id3.useremail"] = "support@work.example", ["mail.identity.id3.attach_signature"] = "true", ["mail.identity.id3.sig_file-rel"] = "[ProfD]sig.txt",
            ["mail.identity.id4.useremail"] = "press@work.example", ["mail.identity.id4.htmlSigText"] = "<i>Press</i>", ["mail.identity.id4.htmlSigFormat"] = "true",
        };
        var tb = Import.Thunderbird(prefs, tmp).Single().Account;
        check(tb.Signature == "Ana Pop<br>Work &amp; Co" && tb.Aliases.Select(x => x.Email).SequenceEqual(["sales@work.example", "support@work.example", "press@work.example"])
            && tb.Aliases[0] is { Name: "Sales", ReplyTo: "office@work.example" } && tb.Aliases[0].Signature == "<b>Sales</b> <img src=\"data:image/png;base64," + Png + "\">"
            && tb.Aliases[1].Signature == "Ana<br>Support &lt;team&gt;" && tb.Aliases[2].Signature == "<i>Press</i>",
            "thunderbird: every identity comes with its signature: typed as text or HTML, or its file (sig_file), pictures brought inside, scripts dropped");
        var target = new Settings { SignaturesMigrated = true };
        target.Accounts.Add(tb);
        Sig.Adopt(target, tb, clear: true);
        check(target.Signatures.Select(x => x.Name).SequenceEqual(["Work", "sales@work.example", "support@work.example", "press@work.example"]) && tb.SignatureNew == target.Signatures[0].Id
            && tb.Aliases[2].SignatureReply == target.Signatures[3].Id && tb.Signature == "" && tb.Aliases.All(x => x.Signature == ""),
            "thunderbird: imported signatures go to the library as the defaults, not to the old fields");
    }

    /// <summary>Export and import between two Mail Labs: a round trip with a picture, a clash of names, files that aren't one.</summary>
    static void FileChecks(Action<bool, string> check, string tmp)
    {
        var from = new Settings();
        var logo = Sig.Add(from, "Work", $"<table><tr><td><img src=\"data:image/png;base64,{Png}\" width=\"40\"></td><td><b>Ana Pop</b></td></tr></table>");
        var brief = Sig.Add(from, "Short", "Ana");
        var there = new Account { Id = "X", Kind = "imap", Email = "ana@work.example", SignatureNew = logo.Id, SignatureReply = brief.Id };
        there.Aliases.Add(new Identity { Email = "sales@work.example", SignatureNew = brief.Id });
        from.Accounts.Add(there);
        var file = Path.Combine(tmp, "signatures.json");
        Sig.Export(from, file);
        var to = Old();   // other ids; its own choices (none for ana@home.example) stay as they are
        to.Accounts[0].SignatureReply = "kept";
        to.Accounts[0].Aliases[0].SignatureNew = "";
        var to0 = to;
        to = new Settings();
        check(Sig.Import(to0, file) == 2 && Sig.ByName(to0, "Work") is { } w && Sig.ByName(to0, "Short") is { } sh
            && to0.Accounts[0].SignatureNew == w.Id && to0.Accounts[0].SignatureReply == "kept" && to0.Accounts[0].Aliases[0].SignatureNew == sh.Id
            && to0.Accounts[1].SignatureNew == "" && to0.Accounts[0].Aliases[1].SignatureNew == "",
            "signatures file: an address with the same email starts with the same signatures, unless one is already chosen");
        check(Sig.Import(to, file) == 2 && to.Signatures.Select(x => (x.Name, x.Html)).SequenceEqual(from.Signatures.Select(x => (x.Name, x.Html))) && to.Signatures[0].Id != logo.Id,
            "signatures file: a round trip keeps names, layout and the picture exactly, under new ids");

        to.Signatures[1].Html = "Ana Pop, changed here";
        check(Sig.Import(to, file) == 1 && to.Signatures.Select(x => x.Name).SequenceEqual(["Work", "Short", "Short (2)"]) && to.Signatures[2].Html == "Ana",
            "signatures file: the same one again is skipped; the same name with other content is kept beside it, numbered");

        File.WriteAllText(file, JsonSerializer.Serialize(new { format = "mail-labs-signatures", version = 1, signatures = new[] { new { name = "Bad", html =
            "<script>alert(1)</script><b onclick=\"x()\">Hi</b><a href=\"javascript:x()\">l</a><img src=\"https://tracker.example/p.gif\"><img src=\"file:///C:/secret.png\">"
            + $"<img src=\"data:image/png;base64,{Png}\"><div style=\"background:url(https://tracker.example/b.png)\">x</div>" } } }));
        var bad = new Settings();
        check(Sig.Import(bad, file) == 1 && bad.Signatures[0].Html is var h && !h.Contains("script") && !h.Contains("onclick") && !h.Contains("javascript:") && !h.Contains("tracker.example")
            && !h.Contains("file:") && h.Contains("data:image/png") && h.Contains("<b >Hi</b>"), "signatures file: scripts, handlers, javascript: links and anything fetched or local are left out; pictures inside stay");

        // Every attribute that loads, in every way of writing it; the same attributes with a picture inside stay.
        string In(string html)
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new { format = "mail-labs-signatures", version = 1, signatures = new[] { new { name = "x", html } } }));
            var one = new Settings();
            return Sig.Import(one, file) == 1 ? one.Signatures[0].Html : "not read";
        }
        var data = "data:image/png;base64," + Png;
        foreach (var x in new[] { "<td background=\"https://t.example/b.png\">x</td>", "<td title=\">\" background='//t.example/b.png'>x</td>", "<table/background=https://t.example/b.png>", "<video poster = \"http://t.example/p.png\"></video>",
            "<video src=\"https://t.example/v.mp4\"></video>", $"<img src=\"{data}\" srcset=\"https://t.example/2x.png 2x\">", $"<img src=\"{data}\"srcset=\"{data} 1x, https://t.example/2x.png 2x\">",
            $"<img data-src=\"{data}\" src=\"https://t.example/p.gif\">", "<div style='background:url(\"https://t.example/b.png\")'>x</div>", "<div style=\"background:url(&quot;https://t.example/b.png&quot;)\">x</div>" })
            check(In(x) is var r && !r.Contains("t.example") && r != "not read", $"signatures file: no address left to load from in {x.Replace(data, "data:…")}: {In(x).Replace(data, "data:…")}");
        foreach (var x in new[] { "<svg><image href=\"https://t.example/p.png\"/></svg>", "<svg><image title=\">\" xlink:href='https://t.example/p.png'/></svg>", "<svg><use href=\"https://t.example/p.svg#a\"/></svg>", "<svg><filter><feImage href=\"https://t.example/p.png\"/></filter></svg>",
            "<div style=\"background:u&#114;l(https://t.example/b.png)\">x</div>", "<div style=\"background:&#x75rl&lpar;https://t.example/b.png)\">x</div>", "<div style=\"background:u\\72 l(https://t.example/b.png)\">x</div>",
            "<div style=\"background:\\75&#32;\\000072l(https://t.example/b.png)\">x</div>", "<div style=\"background:&#92;75 rl(https://t.example/b.png)\">x</div>", "<div style=\"background:&#1&#49;7;rl(https://t.example/b.png)\">x</div>",
            "<div style='background:image-set(\"https://t.example/b.png\" 1x)'>x</div>", "<div style='background:-webkit-image&#45;s\\65t(\"https://t.example/b.png\" 1x)'>x</div>" })
            // What a browser reads: entities, then CSS escapes. An address may stay as dead text, but not in a tag or function that loads it.
            check(In(x) is var r && r != "not read" && !Regex.IsMatch(Regex.Replace(System.Net.WebUtility.HtmlDecode(Regex.Replace(r.Replace("&lpar;", "("), "&#(x[0-9a-f]{1,6}|[0-9]+);?", "&#$1;")), @"\\([0-9a-fA-F]{1,6})\s?", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()),
                @"<(image|use|feimage)\b|url\(|image-set\(", RegexOptions.IgnoreCase), $"signatures file: nothing that loads in {x}: {In(x)}");
        foreach (var x in new[] { "<b>Ana &amp; Co &lt;ana@work.example&gt; &#8226; \\\\server\\share</b>", "<div style=\"color:rgb(1,2,3);font-family:&quot;Segoe UI&quot;\">&#39;x&#39;</div>", "<svg><path d=\"M0 0h9\" fill=\"#0f8c8c\"/></svg>" })
            check(In(x) == x, $"signatures file: ordinary text, colours and drawings stay as they are: {x}: {In(x)}");
        foreach (var x in new[] { $"<td background=\"{data}\">x</td>", $"<video poster='{data}'></video>", $"<div style='background:url(\"{data}\")'>x</div>", $"<div style=\"background:url( '{data}' )\">x</div>",
            $"<div style=\"background:url(&quot;{data}&quot;)\">x</div>", $"<div style=\"background:url({data})\">x</div>", "<a href=\"https://work.example/a/b?background=1\">work</a>" })
            check(In(x) == x, $"signatures file: unchanged, nothing in it is fetched: {x.Replace(data, "data:…")}: {In(x).Replace(data, "data:…")}");

        var none = new Settings();
        foreach (var junk in new[] { "not json", "{}", "[]", "{\"format\":\"other\",\"signatures\":[]}", "{\"format\":\"mail-labs-signatures\",\"signatures\":[{\"name\":1,\"html\":\"x\"}]}" })
        {
            File.WriteAllText(file, junk);
            check(Sig.Import(none, file) is null && none.Signatures.Count == 0, $"signatures file: {junk} isn't one, and nothing is added");
        }
        using (var big = File.Create(file)) big.SetLength(Sig.MaxFile + 1);
        check(Sig.Import(none, file) is null && Sig.Import(none, Path.Combine(tmp, "missing.json")) is null, "signatures file: one over the limit, or missing, isn't read");
    }

    /// <summary>The command line's part, where AutomationCheck has an account that could send (its old-style signature already moved to the library).</summary>
    public static void Cli(Action<bool, string> check, Settings s, Account work, string tmp, Func<string[], (int Code, string Out, string Err)> run)
    {
        var plain = Sig.Find(s, work.SignatureNew)!;
        var logo = Sig.Add(s, "With logo", $"<div>Ana Pop</div><img src=\"data:image/png;base64,{Png}\">");
        work.Aliases[0].SignatureNew = logo.Id;
        var (_, own) = Automation.Compose(Automation.Parse(["send", "--to", "x@y.example", "--body", "Hi"], tmp));
        var (_, alias) = Automation.Compose(Automation.Parse(["send", "--from", "sales@work.example", "--to", "x@y.example", "--body", "Hi"], tmp));
        check(own.HtmlBody!.Contains("Hi<br><br>" + Sig.Block(plain)) && Sig.Current(own.HtmlBody) == plain.Id
            && Sig.Current(alias.HtmlBody!) == logo.Id && alias.BodyParts.OfType<MimePart>().Single(p => p.ContentType.IsMimeType("image", "png")) is { ContentId: { } cid }
            && alias.HtmlBody!.Contains("cid:" + cid) && !alias.HtmlBody.Contains("data:image") && alias.TextBody!.Contains("Ana Pop"),
            "cli: send ends with the address's signature for new messages, in its block; its picture goes inline");
        var (_, named) = Automation.Compose(Automation.Parse(["send", "--to", "x@y.example", "--body", "Hi", "--signature", "with LOGO"], tmp));
        var (_, bare) = Automation.Compose(Automation.Parse(["send", "--from", "sales@work.example", "--to", "x@y.example", "--body", "Hi", "--no-signature"], tmp));
        check(Sig.Current(named.HtmlBody!) == logo.Id && !named.HtmlBody!.Contains(plain.Html) && Sig.Current(bare.HtmlBody!) is null && !bare.BodyParts.OfType<MimePart>().Any(p => p.ContentType.MediaType == "image"),
            "cli: send --signature \"<name>\" takes that one from the library, --no-signature none");
        check(run(["send", "--to", "x@y.example", "--signature", "nope"]) is { Code: 2 } unknown && unknown.Err.Contains("No such signature") && run(["send", "--to", "x@y.example", "--signature", "With logo", "--no-signature"]) is { Code: 2 },
            "cli: send with an unknown signature, or with --signature and --no-signature together, is exit 2");
        work.Aliases[0].SignatureNew = "";
        Sig.Remove(s, logo);
    }

    static int Count(string text, string what) => (text.Length - text.Replace(what, "").Length) / what.Length;
}
