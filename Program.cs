using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace FastDesktop;

class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        try { Run(args); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or IOException or JsonException or InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { status = "FAILED", errorCode = "INVALID_ARGUMENT", message = "Invalid or unreadable command." }));
            Environment.ExitCode = 1;
        }
    }

    private static void Run(string[] args)
    {
        // Diagnostic entry points do not open a desktop or launch a daemon.
        if (args.Length > 0 && args[0] == "--ipc-self-test")
        {
            try { Environment.ExitCode = IpcBridge.SelfTestAsync().GetAwaiter().GetResult(); }
            catch (Exception ex)
            {
                Console.Error.WriteLine("IPC self-test failed: " + ex.Message);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args.Length > 0 && args[0] == "--pipe-name")
        {
            Console.WriteLine(IpcBridge.PipeName);
            return;
        }

        // 1. Process-isolated persistent warm UIA worker server (B6)
        if (args.Length > 0 && args[0].Equals("uia-worker-server", StringComparison.OrdinalIgnoreCase))
        {
            if (!NativeMethods.IsAuthorizedInteractiveDesktop())
            {
                Console.Error.WriteLine("UIA worker requires the authorized interactive desktop.");
                Environment.ExitCode = 1;
                return;
            }
            RunUiaWorkerServer();
            return;
        }

        // Legacy one-shot worker was an alternate path outside the daemon queue.
        if (args.Length > 0 && args[0].Equals("uia-worker", StringComparison.OrdinalIgnoreCase))
        {
            CliError("Use click-element through the authorized daemon; the direct worker is disabled.");
            return;
        }

        if (args.Length == 0 || args[0] == "--mcp" || args[0] == "serve")
        {
            // Stdio is only an IPC client. No GUI objects, worker process or
            // attempt to leave the desktop/client host authorization boundary.
            new McpServer().Run();
            return;
        }

        string cmd = args[0].ToLowerInvariant();

        if (cmd == "daemon" || cmd == "--daemon")
        {
            if (!NativeMethods.IsAuthorizedInteractiveDesktop())
            {
                Console.Error.WriteLine("Start the daemon in the explicitly authorized interactive WinSta0\\Default desktop.");
                Environment.ExitCode = 1;
                return;
            }
            try
            {
                var controller = new DesktopController();
                IpcBridge.RunDaemon(controller);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Daemon could not start: " + ex.GetType().Name);
                Environment.ExitCode = 1;
            }
            return;
        }

        if (cmd == "--benchmark" || cmd == "benchmark" || cmd == "--benchmark-json")
        {
            // The old benchmark clicked an arbitrary location on the user's current desktop.
            // It is deliberately disabled. See the isolated, no-input test suite.
            Console.WriteLine(JsonSerializer.Serialize(new { status = "FAILED", errorCode = "UNSAFE_LEGACY_BENCHMARK_DISABLED",
                message = "Use isolated fixture tests; arbitrary desktop input is not a benchmark." }));
            Environment.ExitCode = 1;
            return;
        }

        // Handle CLI commands
        var req = new JsonObject();
        var reqArgs = new JsonObject();

        switch (cmd)
        {
            case "status":
                req["action"] = "status";
                break;
            case "drag":
                if (args.Length < 5) { CliError("Usage: drag <fromX> <fromY> <toX> <toY> [durationMs] [target]"); return; }
                req["action"] = "drag";
                reqArgs["fromX"] = int.Parse(args[1]);
                reqArgs["fromY"] = int.Parse(args[2]);
                reqArgs["toX"] = int.Parse(args[3]);
                reqArgs["toY"] = int.Parse(args[4]);
                if (args.Length > 5) reqArgs["durationMs"] = int.Parse(args[5]);
                if (args.Length > 6) reqArgs["target"] = args[6];
                break;
            case "scroll":
                if (args.Length < 4) { CliError("Usage: scroll <x> <y> <deltaY> [deltaX] [target]"); return; }
                req["action"] = "scroll";
                reqArgs["x"] = int.Parse(args[1]);
                reqArgs["y"] = int.Parse(args[2]);
                reqArgs["deltaY"] = int.Parse(args[3]);
                if (args.Length > 4) reqArgs["deltaX"] = int.Parse(args[4]);
                if (args.Length > 5) reqArgs["target"] = args[5];
                break;
            case "swipe":
                if (args.Length < 3) { CliError("Usage: swipe <target> <up|down|left|right> [durationMs] [distance]"); return; }
                req["action"] = "swipe";
                reqArgs["target"] = args[1];
                reqArgs["direction"] = args[2];
                if (args.Length > 3) reqArgs["durationMs"] = int.Parse(args[3]);
                if (args.Length > 4) reqArgs["distance"] = double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture);
                break;
            case "list":
                req["action"] = "list_windows";
                break;

            case "focus":
                if (args.Length < 2) { CliError("Usage: focus <query>"); return; }
                req["action"] = "focus";
                reqArgs["query"] = args[1];
                break;

            case "click":
                if (args.Length < 3) { CliError("Usage: click <x> <y> [button] [count]"); return; }
                req["action"] = "click";
                reqArgs["x"] = int.Parse(args[1]);
                reqArgs["y"] = int.Parse(args[2]);
                if (args.Length > 3) reqArgs["button"] = args[3];
                if (args.Length > 4) reqArgs["count"] = int.Parse(args[4]);
                break;

            case "type":
                if (args.Length < 2) { CliError("Usage: type <text>"); return; }
                req["action"] = "type";
                reqArgs["text"] = string.Join(" ", args.Skip(1));
                break;

            case "key":
                if (args.Length < 2) { CliError("Usage: key <combo>"); return; }
                req["action"] = "key";
                reqArgs["combo"] = args[1];
                break;

            case "navigate":
                if (args.Length < 3) { CliError("Usage: navigate <browserQuery> <url> [--verify]"); return; }
                req["action"] = "navigate";
                reqArgs["browser"] = args[1];
                reqArgs["url"] = args[2];
                if (args.Length > 3 && (args[3] == "--verify" || args[3] == "-v")) reqArgs["verifyLoaded"] = true;
                break;

            case "click-element":
                if (args.Length < 3) { CliError("Usage: click-element <windowQuery> <elementName>"); return; }
                req["action"] = "click_element";
                reqArgs["window"] = args[1];
                reqArgs["element"] = args[2];
                break;

            case "inspect-window":
                if (args.Length < 2 || args.Length > 5 || string.IsNullOrWhiteSpace(args[1]))
                { CliError("Usage: inspect-window <windowQuery> [maxNodes] [maxDepth] [timeoutMs]"); return; }
                req["action"] = "inspect_window";
                reqArgs["window"] = args[1];
                if (args.Length > 2) reqArgs["maxNodes"] = int.Parse(args[2]);
                if (args.Length > 3) reqArgs["maxDepth"] = int.Parse(args[3]);
                if (args.Length > 4) reqArgs["timeoutMs"] = int.Parse(args[4]);
                if (McpServer.ValidateActionArguments("inspect_window", reqArgs) is string inspectError)
                { CliError(inspectError); return; }
                break;

            case "screenshot":
                if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
                {
                    CliError("Usage: screenshot <explicit-window-target|fullscreen> [outputPath]");
                    return;
                }
                req["action"] = "screenshot";
                reqArgs["target"] = args[1];
                if (args.Length > 2) reqArgs["outputPath"] = args[2];
                break;

            case "batch":
                if (args.Length < 2) { CliError("Usage: batch <actionsJsonStringOrFilePath>"); return; }
                req["action"] = "batch";
                string json = args[1];
                if (File.Exists(json))
                {
                    using var input = File.OpenRead(json);
                    if (input.Length >= IpcBridge.MaxPayloadBytes)
                    {
                        CliError("Batch file exceeds the 1 MiB limit.");
                        return;
                    }
                    byte[] bytes = new byte[IpcBridge.MaxPayloadBytes];
                    int length = 0;
                    while (length < bytes.Length)
                    {
                        int n = input.Read(bytes, length, bytes.Length - length);
                        if (n == 0) break;
                        length += n;
                    }
                    if (length == bytes.Length)
                    {
                        CliError("Batch file exceeds the 1 MiB limit.");
                        return;
                    }
                    json = new UTF8Encoding(false, true).GetString(bytes, 0, length).TrimStart('\uFEFF');
                }
                if (Encoding.UTF8.GetByteCount(json) >= IpcBridge.MaxPayloadBytes)
                {
                    CliError("Batch exceeds the 1 MiB limit.");
                    return;
                }
                reqArgs["actions"] = JsonNode.Parse(json);
                break;

            case "ping":
                req["action"] = "ping";
                break;

            default:
                CliError("Unknown command.");
                return;
        }

        req["args"] = reqArgs;
        string reqJson = req.ToJsonString();

        // Send once. A missing/denied daemon is a structured failure; there is no
        // in-process controller fallback and no automatic retry of uncertain actions.
        string resultJson = IpcBridge.SendToDaemon(reqJson);

        if (JsonNode.Parse(resultJson) is JsonObject result)
        {
            bool FailedStatus(string property) => result[property] is JsonValue v &&
                v.TryGetValue<string>(out string? status) && status == "FAILED";
            bool failed = result["errorCode"] != null || result["ErrorCode"] != null ||
                result["error"] != null || FailedStatus("status") || FailedStatus("Status") ||
                (result["success"] is JsonValue sv && sv.TryGetValue<bool>(out bool success) && !success);
            if (failed) Environment.ExitCode = 1;
        }
        Console.WriteLine(resultJson);
    }

    private static void CliError(string message)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { status = "FAILED", errorCode = "INVALID_ARGUMENT", message }));
        Environment.ExitCode = 1;
    }

    // Trusted worker parent protocol is persistent, unlike one-shot IPC. Bound its
    // line size without ReadLine's unbounded allocation. EOF must terminate the worker.
    private static string? ReadWorkerFrame(StreamReader reader)
    {
        var text = new StringBuilder();
        int ch;
        while ((ch = reader.Read()) != -1)
        {
            if (ch == 10) return text.ToString().TrimEnd('\r');
            if (text.Length >= IpcBridge.MaxPayloadBytes)
                throw new IOException("Worker frame exceeds limit.");
            text.Append((char)ch);
        }
        if (text.Length != 0) throw new EndOfStreamException("Incomplete worker frame.");
        return null;
    }

    [STAThread]
    private static void RunUiaWorkerServer()
    {
        if (!NativeMethods.IsAuthorizedInteractiveDesktop())
        {
            Console.Error.WriteLine("UIA worker requires the authorized interactive desktop.");
            Environment.ExitCode = 1;
            return;
        }

        try
        {
            // Warm up UIA COM runtime so queries do not incur CLR/COM initialization latency
            if (AutomationElement.RootElement == null) throw new InvalidOperationException();
        }
        catch
        {
            Console.Error.WriteLine("UIA is unavailable on the authorized interactive desktop.");
            Environment.ExitCode = 1;
            return;
        }

        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
        using var writer = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };

        // Signal ready to parent process
        writer.WriteLine("READY");

        string? line;
        while ((line = ReadWorkerFrame(reader)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var req = JsonNode.Parse(line);
                long hwnd = req?["hwnd"]?.GetValue<long>() ?? 0;
                string query = req?["query"]?.GetValue<string>() ?? "";
                int timeoutMs = req?["timeoutMs"]?.GetValue<int>() ?? 1500;

                uint? expectedPid = req?["expectedPid"]?.GetValue<uint>();
                string operation = req?["operation"]?.GetValue<string>() ?? "invoke";
                int maxNodes = req?["maxNodes"]?.GetValue<int>() ?? 0;
                int maxDepth = req?["maxDepth"]?.GetValue<int>() ?? 0;
                if (hwnd == 0 || expectedPid is null || expectedPid == 0 ||
                    (operation != "inspect" && operation != "invoke") ||
                    (operation == "invoke" && string.IsNullOrWhiteSpace(query)) ||
                    (operation == "inspect" && (maxNodes is < 1 or > 128 || maxDepth is < 1 or > 8)) ||
                    timeoutMs < 50 || timeoutMs > 5000 ||
                    !NativeMethods.IsAuthorizedInteractiveDesktop())
                {
                    writer.WriteLine(JsonSerializer.Serialize(new { status = "FAILED", errorCode = "INVALID_UIA_REQUEST", message = "Target or desktop authorization invalid." }));
                    continue;
                }

                string resJson = operation == "inspect"
                    ? DesktopController.ExecuteUiaInspect(hwnd, expectedPid.Value, maxNodes, maxDepth, timeoutMs)
                    : DesktopController.ExecuteUiaSearchAndInvoke(hwnd, query, timeoutMs, expectedPid);
                writer.WriteLine(resJson);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FastDesktop UIA] Request error: {ex.GetType().Name}");
                writer.WriteLine(JsonSerializer.Serialize(new { status = "FAILED", errorCode = "UNKNOWN_OUTCOME", message = "UIA request interrupted; verify current state." }));
            }
        }
    }

}
