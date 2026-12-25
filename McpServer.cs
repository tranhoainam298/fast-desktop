using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FastDesktop;

/// <summary>Local stdio protocol bridge only. Native desktop access is owned by the daemon.</summary>
public sealed class McpServer
{
    internal const string Version = "2.4.0-preview.1";
    private const string LegacyVersion = "2024-11-05";
    private const string ModernVersion = "2026-07-28";
    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    private const string CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    private const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";
    private const int MaxFrameBytes = 1024 * 1024;
    private const int MaxPending = 16;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Work(JsonNode Id, string Key, string Tool, JsonObject Args, bool Modern, CancellationTokenSource Cancellation, long EnqueuedAt);
    private readonly ConcurrentDictionary<string, Work> _pending = new();
    private readonly Channel<Work> _queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(MaxPending)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly object _writerLock = new();
    private bool _legacyInitialized, _legacyReady;

    public void Run()
    {
        using var input = new BufferedStream(Console.OpenStandardInput(), 8192);
        using var writer = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true };
        void Reply(JsonObject message)
        {
            lock (_writerLock) writer.WriteLine(message.ToJsonString());
        }

        // Read on the foreground thread while a single worker serializes tool calls.
        // Cancellation notifications can therefore interrupt queued or running requests.
        var worker = Task.Run(async () =>
        {
            await foreach (var work in _queue.Reader.ReadAllAsync())
            {
                try
                {
                    if (work.Cancellation.IsCancellationRequested) continue;
                    int remaining = (int)Math.Max(0, 8000 - Stopwatch.GetElapsedTime(work.EnqueuedAt).TotalMilliseconds);
                    string content = remaining == 0
                        ? JsonSerializer.Serialize(new { status = "NOT_EXECUTED", errorCode = "QUEUE_TIMEOUT", message = "Tool expired before dispatch." })
                        : DispatchThroughDaemon(work.Tool, work.Args, work.Cancellation.Token, remaining);
                    bool isError;
                    try
                    {
                        JsonNode? result = JsonNode.Parse(content);
                        isError = result switch
                        {
                            JsonArray => false,
                            JsonObject obj => obj["error"] != null || obj["ErrorCode"] != null || obj["errorCode"] != null ||
                                (obj["success"] is JsonValue success && success.TryGetValue<bool>(out var ok) && !ok) ||
                                (ReadString(obj["Status"] ?? obj["status"]) is string status &&
                                 status is not ("DISPATCHED" or "VERIFIED" or "OK")),
                            _ => true
                        };
                        if (result is not (JsonObject or JsonArray))
                            content = JsonSerializer.Serialize(new { errorCode = "INVALID_DAEMON_RESPONSE" });
                    }
                    catch (JsonException)
                    {
                        content = JsonSerializer.Serialize(new { errorCode = "INVALID_DAEMON_RESPONSE" });
                        isError = true;
                    }
                    lock (_writerLock)
                    {
                        if (!work.Cancellation.IsCancellationRequested)
                            Reply(Result(work.Id, new JsonObject
                            {
                                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = content }),
                                ["isError"] = isError
                            }, work.Modern));
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("FastDesktop: tool bridge failure ({0})", ex.GetType().Name);
                    lock (_writerLock)
                        if (!work.Cancellation.IsCancellationRequested)
                            Reply(Error(work.Id, -32603, "Tool bridge failed; do not retry an uncertain action automatically."));
                }
                finally
                {
                    // Cancel and disposal synchronized with notification handling.
                    lock (_writerLock)
                    {
                        _pending.TryRemove(work.Key, out _);
                        work.Cancellation.Dispose();
                    }
                }
            }
        });

        try
        {
            while (true)
            {
                string? line;
                try { line = ReadFrame(input); }
                catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
                {
                    Reply(Error(null, -32700, "Invalid or oversized UTF-8 message frame; connection closed."));
                    break;
                }
                if (line == null) break;
                ProcessFrame(line, Reply);
            }
        }
        catch (IOException)
        {
            Console.Error.WriteLine("FastDesktop: stdio disconnected.");
        }
        finally
        {
            lock (_writerLock)
                foreach (Work work in _pending.Values) work.Cancellation.Cancel();
            _queue.Writer.TryComplete();
            // SendToDaemon has bounded IO and observes cancellation. Do not leave tool workers alive.
            worker.GetAwaiter().GetResult();
        }
    }

    private static string? ReadFrame(Stream input)
    {
        using var bytes = new MemoryStream();
        while (true)
        {
            int b = input.ReadByte();
            if (b == -1)
            {
                if (bytes.Length == 0) return null;
                throw new InvalidDataException("EOF before newline.");
            }
            if (b == '\n')
            {
                var data = bytes.ToArray();
                int len = data.Length;
                if (len > 0 && data[len - 1] == '\r') len--;
                return Utf8.GetString(data, 0, len);
            }
            // Count every byte, including CR, not just decoded chars.
            if (bytes.Length >= MaxFrameBytes) throw new InvalidDataException("Frame too large.");
            bytes.WriteByte((byte)b);
        }
    }

    private static string? ReadString(JsonNode? value) =>
        value is JsonValue val && val.TryGetValue<string>(out var text) ? text : null;

    private static bool IsId(JsonNode? id) => id is JsonValue value &&
        (value.TryGetValue<string>(out _) || value.TryGetValue<long>(out _));

    private static string IdKey(JsonNode id)
    {
        if (id is JsonValue value && value.TryGetValue<long>(out var number))
            return "n:" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return "s:" + id.GetValue<string>();
    }

    private static JsonObject Error(JsonNode? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data != null) error["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }

    private static JsonObject Info() => new() { ["name"] = "fast-desktop", ["version"] = Version };
    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject { ["listChanged"] = false } };
    private static JsonObject Result(JsonNode id, JsonObject result, bool modern, bool cacheable = false)
    {
        if (modern)
        {
            result["resultType"] = "complete";
            result["_meta"] = new JsonObject { [ServerInfoKey] = Info() };
            if (cacheable)
            {
                result["ttlMs"] = 0;
                result["cacheScope"] = "private";
            }
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
    }

    private void ProcessFrame(string line, Action<JsonObject> reply)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(line, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            reply(Error(null, -32700, "Parse error."));
            return;
        }

        JsonNode? id = null;
        try
        {
            if (parsed is not JsonObject req)
            {
                reply(Error(null, -32600, "Invalid request (expected single object)."));
                return;
            }
            bool hasId = req.ContainsKey("id");
            id = req["id"];
            string? method = ReadString(req["method"]);
            if (ReadString(req["jsonrpc"]) != "2.0" || string.IsNullOrEmpty(method) || (hasId && !IsId(id)))
            {
                reply(Error(null, -32600, "Invalid JSON-RPC request."));
                return;
            }

            // Valid notifications never produce a response or start desktop actions.
            if (!hasId)
            {
                if (method == "notifications/initialized" && _legacyInitialized) _legacyReady = true;
                else if (method == "notifications/cancelled" && req["params"] is JsonObject cancel &&
                         IsId(cancel["requestId"]))
                {
                    lock (_writerLock)
                        if (_pending.TryGetValue(IdKey(cancel["requestId"]!), out var running))
                            running.Cancellation.Cancel();
                }
                return;
            }

            if (req.ContainsKey("params") && req["params"] is not JsonObject)
            {
                reply(Error(id, -32602, "params must be an object."));
                return;
            }
            var parameters = req["params"] as JsonObject ?? new JsonObject();
            string key = IdKey(id!);
            if (_pending.ContainsKey(key))
            {
                reply(Error(id, -32600, "Request ID already in flight."));
                return;
            }

            bool modern = method == "server/discover" ||
                (parameters["_meta"] is JsonObject metaCandidate &&
                 (metaCandidate.ContainsKey(VersionKey) || metaCandidate.ContainsKey(CapabilitiesKey)));
            if (modern)
            {
                var meta = parameters["_meta"] as JsonObject;
                string? requested = ReadString(meta?[VersionKey]);
                if (requested == null || meta?[CapabilitiesKey] is not JsonObject)
                {
                    reply(Error(id, -32602, "Modern MCP requires per-request protocolVersion and clientCapabilities."));
                    return;
                }
                if (requested != ModernVersion)
                {
                    reply(Error(id, -32022, "Unsupported protocol version", new JsonObject
                    {
                        ["supported"] = new JsonArray(ModernVersion, LegacyVersion), ["requested"] = requested
                    }));
                    return;
                }
                if (method == "server/discover")
                {
                    reply(Result(id!, new JsonObject
                    {
                        ["supportedVersions"] = new JsonArray(ModernVersion, LegacyVersion),
                        ["capabilities"] = Capabilities(),
                        ["instructions"] = "Local stdio only. Desktop actions require the authorized resident daemon. Do not retry an uncertain action automatically."
                    }, modern: true, cacheable: true));
                    return;
                }
            }
            else if (method == "initialize")
            {
                if (_legacyInitialized)
                {
                    reply(Error(id, -32600, "Already initialized."));
                    return;
                }
                if (ReadString(parameters["protocolVersion"]) == null || parameters["capabilities"] is not JsonObject ||
                    parameters["clientInfo"] is not JsonObject clientInfo ||
                    ReadString(clientInfo["name"]) == null || ReadString(clientInfo["version"]) == null)
                {
                    reply(Error(id, -32602, "initialize requires protocolVersion, capabilities and clientInfo."));
                    return;
                }
                _legacyInitialized = true;
                // Legacy negotiation returns another supported version if the requested revision is not supported.
                reply(Result(id!, new JsonObject
                {
                    ["protocolVersion"] = LegacyVersion, ["capabilities"] = Capabilities(), ["serverInfo"] = Info()
                }, modern: false));
                return;
            }
            if (!modern && method == "ping")
            {
                reply(Result(id!, new JsonObject(), modern: false));
                return;
            }
            if (method is not ("tools/list" or "tools/call"))
            {
                reply(Error(id, -32601, "Method not found."));
                return;
            }
            if (!modern && !_legacyReady)
            {
                reply(Error(id, -32600, "Complete initialize and notifications/initialized before using tools."));
                return;
            }
            if (method == "tools/list")
            {
                if (parameters.ContainsKey("cursor"))
                {
                    reply(Error(id, -32602, "Invalid cursor; all tools fit in one page."));
                    return;
                }
                reply(Result(id!, new JsonObject { ["tools"] = GetToolsDefinition() }, modern, cacheable: true));
                return;
            }

            string? tool = ReadString(parameters["name"]);
            if (tool == null || (parameters.ContainsKey("arguments") && parameters["arguments"] is not JsonObject))
            {
                reply(Error(id, -32602, "tools/call requires a name and object arguments."));
                return;
            }
            var args = parameters["arguments"] as JsonObject ?? new JsonObject();
            if (!tool.StartsWith("fast_desktop_", StringComparison.Ordinal) ||
                !GetToolsDefinition().Any(t => ReadString(t?["name"]) == tool))
            {
                reply(Error(id, -32602, "Unknown tool."));
                return;
            }
            string? validation = ValidateActionArguments(tool["fast_desktop_".Length..], args, allowFocusAlias: false);
            if (validation != null)
            {
                reply(Error(id, -32602, validation));
                return;
            }
            var work = new Work(id!.DeepClone(), key, tool, (JsonObject)args.DeepClone(), modern, new CancellationTokenSource(), Stopwatch.GetTimestamp());
            bool added = _pending.Count < MaxPending && _pending.TryAdd(key, work);
            if (!added || !_queue.Writer.TryWrite(work))
            {
                if (added) _pending.TryRemove(key, out _);
                work.Cancellation.Dispose();
                reply(Error(id, -32603, "Tool queue full or closed."));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or JsonException)
        {
            reply(Error(IsId(id) ? id : null, -32602, "Invalid request parameters."));
        }
    }

    private static string? ValidateSchemaValue(string key, JsonNode? value, JsonObject schema)
    {
        if (value == null) return $"Argument '{key}' cannot be null.";
        string? type = ReadString(schema["type"]);
        switch (type)
        {
            case "string":
                string? s = ReadString(value);
                if (s == null) return $"Argument '{key}' must be a string.";
                int minLen = schema["minLength"]?.GetValue<int>() ?? 0;
                int maxLen = schema["maxLength"]?.GetValue<int>() ?? 4096;
                if (s.Length < minLen || s.Length > maxLen || (minLen > 0 && string.IsNullOrWhiteSpace(s)))
                    return $"Argument '{key}' has invalid string length.";
                if (schema["enum"] is JsonArray choices && !choices.Any(v => ReadString(v) == s))
                    return $"Argument '{key}' has invalid value.";
                break;
            case "integer":
                if (value is not JsonValue i || !i.TryGetValue<int>(out int integer))
                    return $"Argument '{key}' must be a 32-bit integer.";
                if ((schema["minimum"] != null && integer < schema["minimum"]!.GetValue<int>()) ||
                    (schema["maximum"] != null && integer > schema["maximum"]!.GetValue<int>()))
                    return $"Argument '{key}' is out of range.";
                break;
            case "number":
                if (value is not JsonValue n || !n.TryGetValue<double>(out double number) || !double.IsFinite(number))
                    return $"Argument '{key}' must be a finite number.";
                if ((schema["minimum"] != null && number < schema["minimum"]!.GetValue<double>()) ||
                    (schema["maximum"] != null && number > schema["maximum"]!.GetValue<double>()))
                    return $"Argument '{key}' is out of range.";
                break;
            case "boolean":
                if (value is not JsonValue b || !b.TryGetValue<bool>(out _))
                    return $"Argument '{key}' must be a boolean.";
                break;
            case "array":
                if (value is not JsonArray a || a.Count < (schema["minItems"]?.GetValue<int>() ?? 0) ||
                    a.Count > (schema["maxItems"]?.GetValue<int>() ?? 50))
                    return $"Argument '{key}' has invalid array size.";
                break;
            default: return $"Argument '{key}' uses an unsupported type.";
        }
        return null;
    }

    // A single validation contract is enforced at the MCP bridge AND action dispatch (CLI / pipe / batch).
    internal static string? ValidateActionArguments(string action, JsonObject args, bool allowBatch = true, bool allowFocusAlias = true)
    {
        if (action == "sleep")
        {
            return args.Count == 1 && args["ms"] is JsonValue val && val.TryGetValue<int>(out int ms) && ms is >= 0 and <= 5000
                ? null : "Sleep requires integer ms in 0..5000.";
        }
        if (action == "batch" && !allowBatch) return "Nested batches are unsupported.";
        if (action == "inspect_window" && !allowBatch) return "Inspect windows in standalone calls to bound result size.";
        var tool = GetToolsDefinition().OfType<JsonObject>()
            .FirstOrDefault(t => ReadString(t["name"]) == "fast_desktop_" + action);
        if (tool == null) return "Unknown action.";
        var schema = tool["inputSchema"]!.AsObject();
        var properties = schema["properties"]!.AsObject();
        // Historical direct daemon / batch focus target alias.
        if (allowFocusAlias && action == "focus" && !args.ContainsKey("query") && args.ContainsKey("target"))
        {
            args = (JsonObject)args.DeepClone();
            args["query"] = args["target"]?.DeepClone();
            args.Remove("target");
        }
        foreach (var required in schema["required"]!.AsArray())
        {
            string name = required!.GetValue<string>();
            if (!args.ContainsKey(name)) return $"Missing required argument '{name}'.";
        }
        foreach (var (key, value) in args)
        {
            if (properties[key] is not JsonObject rule) return $"Unknown argument '{key}'.";
            string? error = ValidateSchemaValue(key, value, rule);
            if (error != null) return error;
        }
        // Static URL safety can be checked before any earlier batch action runs.
        // Native navigation independently validates the URI again at dispatch.
        if (action == "navigate")
        {
            string url = args["url"]!.GetValue<string>();
            if (url.Any(char.IsControl) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsoluteUri.Length > 4096)
                return "Use an absolute HTTP(S) URL without credentials or controls.";
        }
        if (action == "inspect_window" && args["window"]!.GetValue<string>().Trim().Equals("fullscreen", StringComparison.OrdinalIgnoreCase))
            return "Inspect requires an explicit window title or class, not fullscreen.";
        if (action == "scroll")
        {
            if ((args["deltaX"]?.GetValue<int>() ?? 0) == 0 && (args["deltaY"]?.GetValue<int>() ?? 0) == 0)
                return "Scroll requires a nonzero wheel delta.";
        }
        if (action == "batch")
        {
            if (!TryGetBatchCommands(args["actions"]!.AsArray(), out _, out var error))
                return "Invalid batch: " + error;
        }
        return null;
    }

    internal static bool TryGetBatchCommands(JsonArray items, out List<(string Action, JsonObject Args)> commands, out string? error)
    {
        commands = new();
        error = null;
        if (items.Count is < 1 or > 50)
        { error = "Use 1 to 50 actions."; return false; }
        foreach (var entry in items)
        {
            JsonObject? cmd = entry as JsonObject;
            if (cmd == null && ReadString(entry) is string old && old.Length <= 16384)
            {
                try { cmd = JsonNode.Parse(old, documentOptions: new JsonDocumentOptions { MaxDepth = 16 }) as JsonObject; }
                catch (JsonException) { }
            }
            if (cmd == null || ReadString(cmd["action"]) is not string raw || string.IsNullOrWhiteSpace(raw))
            { error = "Every batch entry requires a valid action object."; return false; }
            string action = raw.ToLowerInvariant();
            var args = (JsonObject)cmd.DeepClone();
            args.Remove("action");
            error = ValidateActionArguments(action, args, allowBatch: false);
            if (error != null) return false;
            commands.Add((action, args));
        }
        return true;
    }

    private static JsonObject Str(int max = 4096, int min = 1, params string[] choices)
    {
        var rule = new JsonObject { ["type"] = "string", ["minLength"] = min, ["maxLength"] = max };
        if (choices.Length > 0) rule["enum"] = new JsonArray(choices.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        return rule;
    }
    private static JsonObject Integer(int min = int.MinValue, int max = int.MaxValue) =>
        new() { ["type"] = "integer", ["minimum"] = min, ["maximum"] = max };
    private static JsonObject Bool() => new() { ["type"] = "boolean" };
    private static JsonObject Number(double min, double max) =>
        new() { ["type"] = "number", ["minimum"] = min, ["maximum"] = max };

    private static JsonArray GetToolsDefinition() => new()
    {
        Tool("status", "Daemon version, capabilities and physical virtual screen bounds.", new()),
        Tool("list_windows", "List visible top-level windows with snapshot foreground/minimized flags. Recheck target before acting.", new()),
        Tool("inspect_window", "Read a bounded UI Automation snapshot of the explicit unique foreground window, without focus or input. Visible same-process controls only; excludes password subtrees and editable values. Labels may contain private text; use only when authorized. Defaults: 24 visited nodes, depth 3; expand when truncated. Snapshot IDs are not durable handles.", new()
        { ["window"] = Str(512), ["maxNodes"] = Integer(1,128), ["maxDepth"] = Integer(1,8), ["timeoutMs"] = Integer(100,1500) }, "window"),
        Tool("focus", "Request foreground for an unambiguous window and verify the exact target. Windows may require manual activation; do not bypass.", new()
        { ["query"] = Str(512) }, "query"),
        Tool("click", "Click physical screen coordinates. Optional target requires that foreground window.", new()
        { ["x"] = Integer(), ["y"] = Integer(), ["target"] = Str(512),
          ["button"] = Str(8, 1, "left", "right", "middle"), ["count"] = Integer(1,10) }, "x","y"),
        Tool("type", "Type Unicode text into the active element. Optional target requires that foreground window.", new()
        { ["text"] = Str(4096), ["target"] = Str(512) }, "text"),
        Tool("key", "Send a key combination; optional target requires that foreground window.", new()
        { ["combo"] = Str(128), ["target"] = Str(512) }, "combo"),
        Tool("drag", "Drag in physical screen pixels, or window-relative with target; stop if focus or geometry changes.", new()
        { ["target"] = Str(512), ["fromX"] = Integer(), ["fromY"] = Integer(), ["toX"] = Integer(), ["toY"] = Integer(),
          ["durationMs"] = Integer(80,2000), ["button"] = Str(8,1,"left","right","middle") }, "fromX","fromY","toX","toY"),
        Tool("scroll", "Scroll at physical screen coordinates, or window-relative with target. Positive deltaY means up.", new()
        { ["target"] = Str(512), ["x"] = Integer(), ["y"] = Integer(), ["deltaY"] = Integer(-12000,12000),
          ["deltaX"] = Integer(-12000,12000) }, "x","y"),
        Tool("swipe", "Directional pointer drag on a unique foreground window.", new()
        { ["target"] = Str(512), ["direction"] = Str(8,1,"up","down","left","right"),
          ["durationMs"] = Integer(80,2000), ["distance"] = Number(0.1,0.8) }, "target","direction"),
        Tool("navigate", "Dispatch navigation to an HTTP(S) URL. Inspect verificationStatus; dispatch is not proof of loading.", new()
        { ["browser"] = Str(512), ["url"] = Str(4096), ["verifyLoaded"] = Bool() }, "url"),
        Tool("click_element", "Invoke a uniquely identified interactive control with a bounded, isolated UIA worker.", new()
        { ["window"] = Str(512), ["element"] = Str(512), ["timeoutMs"] = Integer(100,1500) }, "window","element"),
        Tool("screenshot", "Capture a unique foreground window or explicitly requested fullscreen. PNG is created only in LocalAppData/FastDesktop/Screenshots.", new()
        { ["target"] = Str(512), ["outputPath"] = Str(1024), ["maxWidth"] = Integer(64,8192),
          ["maxHeight"] = Integer(64,8192) }, "target"),
        Tool("batch", "Execute up to 50 structurally prevalidated actions under one shared deadline. Runtime target checks occur per action. No nested batches or rollback; stop on uncertain outcome.", new()
        {
            ["actions"] = new JsonObject
            {
                ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 50,
                ["items"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["action"] = Str(64) }, ["required"] = new JsonArray("action") },
                        Str(16384))
                }
            },
            ["stopOnError"] = Bool()
        }, "actions")
    };

    private static JsonObject Tool(string action, string description, JsonObject properties, params string[] required) =>
        new()
        {
            ["name"] = "fast_desktop_" + action, ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false,
                ["required"] = new JsonArray(required.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())
            }
        };

    private static string DispatchThroughDaemon(string tool, JsonObject args, CancellationToken cancellationToken, int remainingMs)
    {
        var request = new JsonObject
        {
            ["action"] = tool["fast_desktop_".Length..],
            ["args"] = args.DeepClone()
        };
        return IpcBridge.SendToDaemon(request.ToJsonString(), timeoutMs: remainingMs, cancellationToken: cancellationToken);
    }
}
