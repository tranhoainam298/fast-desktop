using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FastDesktop;

public partial class DesktopController
{
    // The daemon owns deadline/cancellation. A nested batch or action never resets it.
    private sealed record ActionScope(CancellationToken Token, long Started, TimeSpan Budget);
    private static readonly AsyncLocal<ActionScope?> CurrentAction = new();
    private static CancellationToken ActionCancellationToken => CurrentAction.Value?.Token ?? CancellationToken.None;
    private static TimeSpan ActionRemaining => CurrentAction.Value is { } scope
        ? scope.Budget - Stopwatch.GetElapsedTime(scope.Started)
        : TimeSpan.MaxValue;

    private static bool ActionExpired => ActionCancellationToken.IsCancellationRequested || ActionRemaining <= TimeSpan.Zero;

    private static void ThrowIfActionExpired()
    {
        if (ActionExpired)
            throw new OperationCanceledException("Action deadline or cancellation reached", ActionCancellationToken);
    }

    public object ExecuteAction(string action, JsonObject args,
                                CancellationToken cancellationToken = default, DateTime? deadlineUtc = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (CurrentAction.Value != null) return ExecuteCore(action, args);

        var available = deadlineUtc.HasValue ? deadlineUtc.Value - DateTime.UtcNow : TimeSpan.FromSeconds(8);
        var budget = available < TimeSpan.FromSeconds(8) ? available : TimeSpan.FromSeconds(8);
        if (cancellationToken.IsCancellationRequested || budget <= TimeSpan.Zero)
            return new ActionResult(action, "NOT_EXECUTED", "QUEUE_TIMEOUT", "Request expired before action dispatch.", 0);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(budget);
        CurrentAction.Value = new ActionScope(deadline.Token, Stopwatch.GetTimestamp(), budget);
        try { return ExecuteCore(action, args); }
        finally { CurrentAction.Value = null; }
    }

    private object ExecuteCore(string action, JsonObject args)
    {
        var timer = Stopwatch.StartNew();
        if (ActionExpired)
            return new ActionResult(action, "NOT_EXECUTED", "QUEUE_TIMEOUT", "Request expired before action dispatch.", 0);
        try
        {
            string? error = McpServer.ValidateActionArguments(action, args);
            if (error != null)
            {
                if (action == "batch") return new { success = false, error = "INVALID_BATCH", message = error };
                return new ActionResult(action, "FAILED", "INVALID_ARGUMENT", error, timer.Elapsed.TotalMilliseconds);
            }
            if (ActionExpired)
                return new ActionResult(action, "NOT_EXECUTED", "QUEUE_TIMEOUT", "Request expired before action dispatch.", 0);
            return action switch
            {
                "focus" => FocusWindow(args["query"]?.GetValue<string>() ?? args["target"]!.GetValue<string>()),
                "click" => Click(args["x"]!.GetValue<int>(), args["y"]!.GetValue<int>(), args["button"]?.GetValue<string>() ?? "left",
                                 args["count"]?.GetValue<int>() ?? 1, args["target"]?.GetValue<string>()),
                "type" => TypeText(args["text"]!.GetValue<string>(), args["target"]?.GetValue<string>()),
                "key" => KeyPress(args["combo"]!.GetValue<string>(), args["target"]?.GetValue<string>()),
                "scroll" => Scroll(args["x"]!.GetValue<int>(), args["y"]!.GetValue<int>(), args["deltaY"]?.GetValue<int>() ?? 0,
                                   args["deltaX"]?.GetValue<int>() ?? 0, args["target"]?.GetValue<string>()),
                "drag" => Drag(args["fromX"]!.GetValue<int>(), args["fromY"]!.GetValue<int>(), args["toX"]!.GetValue<int>(), args["toY"]!.GetValue<int>(),
                               args["durationMs"]?.GetValue<int>() ?? 300, args["target"]?.GetValue<string>(), args["button"]?.GetValue<string>() ?? "left"),
                "swipe" => Swipe(args["target"]!.GetValue<string>(), args["direction"]!.GetValue<string>(),
                                 args["durationMs"]?.GetValue<int>() ?? 300, args["distance"]?.GetValue<double>() ?? 0.5),
                "navigate" => Navigate(args["browser"]?.GetValue<string>() ?? "Chrome", args["url"]!.GetValue<string>(), args["verifyLoaded"]?.GetValue<bool>() ?? false),
                "click_element" => ClickElement(args["window"]!.GetValue<string>(), args["element"]!.GetValue<string>(), args["timeoutMs"]?.GetValue<int>() ?? 1500),
                "list_windows" => ListWindows(),
                "inspect_window" => InspectWindow(args["window"]!.GetValue<string>(), args["maxNodes"]?.GetValue<int>() ?? 24,
                    args["maxDepth"]?.GetValue<int>() ?? 3, args["timeoutMs"]?.GetValue<int>() ?? 1500),
                "screenshot" => Screenshot(args["target"]!.GetValue<string>(), args["outputPath"]?.GetValue<string>(),
                                           args["maxWidth"]?.GetValue<int>() ?? 1280, args["maxHeight"]?.GetValue<int>() ?? 1280),
                "batch" => RunBatch(args["actions"]!.AsArray(), args["stopOnError"]?.GetValue<bool>() ?? true),
                "status" => new { version = McpServer.Version, pid = Environment.ProcessId, desktop = ScreenBounds(),
                                  capabilities = new[] { "focus", "click", "type", "key", "drag", "swipe", "scroll", "screenshot", "list_windows", "navigate", "click_element", "inspect_window", "batch" } },
                "sleep" => Sleep(args["ms"]!.GetValue<int>()),
                _ => new ActionResult(action, "FAILED", "UNKNOWN_ACTION", "Unknown action.", 0)
            };
        }
        catch (DesktopActionTimeoutException ex)
        {
            return new ActionResult(action, ex.ErrorCode == "UNKNOWN_OUTCOME" ? "UNKNOWN_OUTCOME" : "NOT_EXECUTED",
                                    ex.ErrorCode, ex.Message, timer.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return new ActionResult(action, "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
                                    "Action reached its deadline during execution. Do not retry without checking state.", timer.Elapsed.TotalMilliseconds);
        }
        catch (UnauthorizedAccessException)
        {
            return new ActionResult(action, "FAILED", "ACCESS_DENIED", "Desktop access denied.", timer.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or NullReferenceException or OverflowException or JsonException)
        {
            // Avoid including raw arguments in error/output logs.
            return new ActionResult(action, "FAILED", "INVALID_ARGUMENT", "Invalid action arguments or target state.", timer.Elapsed.TotalMilliseconds);
        }
    }

    private static ActionResult Sleep(int ms)
    {
        ThrowIfActionExpired();
        var wait = TimeSpan.FromMilliseconds(ms);
        if (wait > ActionRemaining || ActionCancellationToken.WaitHandle.WaitOne(wait))
            throw new OperationCanceledException("Sleep interrupted by action deadline", ActionCancellationToken);
        ThrowIfActionExpired();
        return new ActionResult("sleep", "DISPATCHED", null, "Slept", ms);
    }

    // Retain the public API, but route direct callers through the same deadline and preflight.
    public object Batch(JsonElement actions, bool stopOnError = true) =>
        ExecuteAction("batch", new JsonObject { ["actions"] = JsonNode.Parse(actions.GetRawText()), ["stopOnError"] = stopOnError });

    private object RunBatch(JsonArray actions, bool stopOnError)
    {
        var timer = Stopwatch.StartNew();
        string batchId = Guid.NewGuid().ToString("N");
        if (!McpServer.TryGetBatchCommands(actions, out var commands, out var error))
            return new { batchId, success = false, error = "INVALID_BATCH", message = error };

        var results = new List<object>();
        bool failed = false, uncertain = false;
        foreach (var (action, args) in commands)
        {
            if (ActionExpired || uncertain || (failed && stopOnError))
            {
                failed = true;
                string code = uncertain ? "ABORTED_UNKNOWN_OUTCOME" :
                    ActionExpired ? "QUEUE_TIMEOUT" : "ABORTED_PREVIOUS_FAILURE";
                results.Add(new ActionResult(action, "NOT_EXECUTED", code, "Skipped remaining action.", 0));
                continue;
            }
            var result = ExecuteCore(action, args);
            results.Add(result);
            if (result is ActionResult r && r.Status is not ("DISPATCHED" or "VERIFIED"))
            {
                failed = true;
                if (r.Status == "UNKNOWN_OUTCOME" || r.ErrorCode == "UNKNOWN_OUTCOME") uncertain = true;
            }
        }
        return new { batchId, success = !failed, totalDurationMs = timer.Elapsed.TotalMilliseconds, results };
    }
}
