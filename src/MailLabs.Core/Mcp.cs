using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MailLabs;

/// <summary>
/// <c>mail-labs --mcp</c>: a Model Context Protocol server on standard input and output, what an AI client (Claude
/// Desktop, Claude Code) starts. Each tool is a command (<see cref="Automation"/>) given to the running app over its
/// pipe, marked as an AI's: the app answers only while "AI access" is on in its settings, and asks the user before
/// anything is sent. Nothing listens on the network. JSON-RPC, one message per line.
/// </summary>
public static class Mcp
{
    static readonly JsonNode Selection = JsonNode.Parse("""
        {
          "search": { "type": "string", "description": "Text to search for, as in Mail Labs' search box" },
          "account": { "type": "string", "description": "Account name or address" },
          "folder": { "type": "string", "description": "Folder name or path (default: every folder but Spam and Trash)" },
          "unread": { "type": "boolean", "description": "Only unread messages" },
          "since": { "type": "string", "description": "yyyy-MM-dd, or a number of days such as 7d" },
          "limit": { "type": "integer", "description": "At most this many (default 50)" }
        }
        """)!;

    /// <summary>
    /// A tool, with the hints a client decides from whether to ask the user each time: without them every tool counts
    /// as one that may change or delete anything. <paramref name="readOnly"/>: changes nothing; otherwise it changes
    /// mail but never deletes it.
    /// </summary>
    static JsonObject Tool(string name, string description, bool readOnly, JsonObject properties, params string[] required) => new()
    {
        ["name"] = name, ["description"] = description,
        ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["destructiveHint"] = false, ["openWorldHint"] = name == "send_message" },
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]) },
    };

    static JsonObject Props(params (string Name, string Type, string Description)[] p)
    {
        var o = new JsonObject();
        foreach (var (n, t, d) in p) o[n] = new JsonObject { ["type"] = t, ["description"] = d };
        return o;
    }

    static readonly JsonArray Tools =
    [
        Tool("list_messages", "Lists messages, newest first, as JSON: id, date (UTC), account, folder, from, to, subject, unread, attachments.", true, Selection.DeepClone().AsObject()),
        Tool("read_message", "One message's headers and text.", true, Props(("id", "integer", "The message's id, from list_messages")), "id"),
        Tool("check_mail", "Checks the accounts for new mail now; says how many messages arrived.", true, Props(("account", "string", "Account name or address (default: all)"))),
        Tool("mark_messages", "Marks messages read, unread, starred or unstarred.", false,
            Props(("ids", "array", "Message ids"), ("as", "string", "read, unread, star or unstar")), "ids", "as"),
        Tool("send_message", "Sends a message. The user sees it in Mail Labs and must approve it; until then nothing is sent.", false,
            Props(("to", "string", "Addresses, comma-separated"), ("cc", "string", "Addresses, comma-separated"), ("bcc", "string", "Addresses, comma-separated"),
                ("subject", "string", "Subject"), ("body", "string", "Plain text"), ("from", "string", "Sender address (one of the user's identities; default: the first account)")),
            "to", "subject", "body"),
    ];

    /// <summary>A tool call as the command line it stands for; a FormatException for arguments it can't be.</summary>
    internal static List<string> Command(string tool, JsonObject a)
    {
        string? Text(string n) => a[n] is JsonValue v && v.TryGetValue<string>(out var s) ? s : a[n] is null ? null : throw new FormatException($"{n} must be text.");
        var args = new List<string>();
        void Add(string option, string? value) { if (value is { Length: > 0 }) args.AddRange(["--" + option, value]); }
        switch (tool)
        {
            case "list_messages":
                args.AddRange(["list", "--json", "--limit", (a["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? n : 50).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                foreach (var o in new[] { "search", "account", "folder", "since" }) Add(o, Text(o));
                if (a["unread"] is JsonValue u && u.TryGetValue<bool>(out var unread) && unread) args.Add("--unread");
                break;
            case "read_message":
                args.AddRange(["read", "--id", a["id"]?.ToString() ?? ""]);
                break;
            case "check_mail":
                args.Add("check");
                Add("account", Text("account"));
                break;
            case "mark_messages":
                args.Add("mark");
                foreach (var id in a["ids"] as JsonArray ?? throw new FormatException("ids must be a list.")) args.AddRange(["--id", id?.ToString() ?? ""]);
                args.Add("--" + (Text("as") is "read" or "unread" or "star" or "unstar" ? Text("as") : throw new FormatException("as is read, unread, star or unstar.")));
                break;
            case "send_message":
                args.AddRange(["send", "--timeout", "600"]);   // the user has ten minutes to approve it
                foreach (var o in new[] { "to", "cc", "bcc", "subject", "body", "from" }) Add(o, Text(o));
                break;
            default: throw new FormatException($"No such tool: {tool}");
        }
        return args;
    }

    public static int Serve()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = Console.OpenStandardOutput();
        while (input.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            JsonObject? reply;
            try { reply = Task.Run(() => Handle(JsonNode.Parse(line)!.AsObject())).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { reply = Error(null, -32700, "Parse error"); }
            if (reply is null) continue;   // a notification
            output.Write(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
            output.Flush();
        }
        return 0;
    }

    static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    internal static async Task<JsonObject?> Handle(JsonObject req)
    {
        var id = req["id"];
        var method = req["method"]?.GetValue<string>();
        if (id is null) return null;
        JsonNode result;
        switch (method)
        {
            case "initialize":
                result = new JsonObject
                {
                    ["protocolVersion"] = req["params"]?["protocolVersion"]?.DeepClone() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "mail-labs", ["version"] = Automation.Version },
                };
                break;
            case "ping": result = new JsonObject(); break;
            case "tools/list": result = new JsonObject { ["tools"] = Tools.DeepClone() }; break;
            case "tools/call":
                Automation.Result r;
                try
                {
                    var args = Command(req["params"]?["name"]?.GetValue<string>() ?? "", req["params"]?["arguments"] as JsonObject ?? []);
                    r = await Automation.Client([.. args], Environment.CurrentDirectory, mcp: true);
                }
                catch (FormatException e) { r = new(2, "", e.Message); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or JsonException) { r = new(2, "", e.Message); }
                var text = string.Join("\n", new[] { r.Out, r.Err }.Where(t => t.Length > 0));
                result = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.Length > 0 ? text : "No message matched." }),
                    ["isError"] = r.Code == 2,
                };
                break;
            default: return Error(id, -32601, "Method not found");
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
    }
}
