using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace FastDesktop;

public partial class DesktopController
{
    // Observation is always standalone, explicit and foreground-only. It never focuses a window.
    public ActionResult InspectWindow(string windowQuery, int maxNodes = 24, int maxDepth = 3, int timeoutMs = 1500)
    {
        var sw = Stopwatch.StartNew();
        ActionResult Fail(string code, string message) =>
            new("inspect_window", "FAILED", code, message, sw.Elapsed.TotalMilliseconds);
        if (string.IsNullOrWhiteSpace(windowQuery) || windowQuery.Length > 512 ||
            windowQuery.Equals("fullscreen", StringComparison.OrdinalIgnoreCase) ||
            maxNodes is < 1 or > 128 || maxDepth is < 1 or > 8 || timeoutMs is < 100 or > 1500)
            return Fail("INVALID_ARGUMENT", "Explicit window title/class and bounded limits required.");
        return _dispatcher.Run(() =>
        {
            // Do not accept fuzzy title matches for observation of potentially private labels.
            var windows = ListWindows();
            var matches = windows.Where(w => w.Title.Equals(windowQuery, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0)
                matches = windows.Where(w => w.ClassName.Equals(windowQuery, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1 || !TargetIsForeground(matches[0]))
                return Fail("TARGET_NOT_FOREGROUND", "Exactly one matching title/class must already be foreground.");
            var win = matches[0];
            if (NativeMethods.IsHungAppWindow((IntPtr)win.Hwnd))
                return Fail("TARGET_WINDOW_HUNG", "Target window not responding.");
            RequireAuthorizedInput();
            var output = _uiaPool.Invoke(win.Hwnd, win.ProcessId, "", timeoutMs, maxNodes, maxDepth);
            // Do not return a snapshot after target changes or the request expires.
            RequireAuthorizedInput();
            if (!TargetIsForeground(win))
                return Fail("TARGET_CHANGED", "Target changed while observing.");
            try
            {
                var result = JsonNode.Parse(output);
                if (result?["status"]?.GetValue<string>() == "VERIFIED" && result["details"] is JsonObject details)
                {
                    var bounds = details["bounds"];
                    if (details["hwnd"]?.GetValue<long>() != win.Hwnd ||
                        details["processId"]?.GetValue<uint>() != win.ProcessId ||
                        !NativeMethods.GetWindowRect((IntPtr)win.Hwnd, out var now) ||
                        bounds?["x"]?.GetValue<int>() != now.Left || bounds?["y"]?.GetValue<int>() != now.Top ||
                        bounds?["width"]?.GetValue<int>() != now.Width || bounds?["height"]?.GetValue<int>() != now.Height ||
                        !TargetIsForeground(win))
                        return Fail("TARGET_CHANGED", "Window identity or geometry changed while observing.");
                    return new ActionResult("inspect_window", "VERIFIED", null, "Bounded observation; not proof of clickability.",
                        sw.Elapsed.TotalMilliseconds, details);
                }
                return Fail("OBSERVATION_UNAVAILABLE", "UI Automation observation failed or timed out; no snapshot returned.");
            }
            catch (JsonException)
            {
                return Fail("OBSERVATION_UNAVAILABLE", "Invalid observation response.");
            }
        });
    }

    // Runs inside the existing kill-on-timeout isolated worker. No SetFocus, patterns,
    // clipboard, screenshot, or root desktop traversal. IDs are snapshot-local.
    public static string ExecuteUiaInspect(long hwnd, uint expectedPid, int maxNodes, int maxDepth, int timeoutMs)
    {
        string Fail(string code) => JsonSerializer.Serialize(new { status = "FAILED", errorCode = code });
        if (hwnd == 0 || expectedPid == 0 || maxNodes is < 1 or > 128 ||
            maxDepth is < 1 or > 8 || timeoutMs is < 1 or > 1500)
            return Fail("INVALID_WORKER_CONTEXT");
        try
        {
            var sw = Stopwatch.StartNew();
            var target = (IntPtr)hwnd;
            bool StillTarget() => sw.ElapsedMilliseconds < timeoutMs &&
                NativeMethods.IsAuthorizedInteractiveDesktop() && NativeMethods.IsWindow(target) &&
                NativeMethods.IsWindowVisible(target) && !NativeMethods.IsIconic(target) &&
                NativeMethods.GetForegroundWindow() == target &&
                NativeMethods.GetWindowThreadProcessId(target, out uint pid) != 0 && pid == expectedPid;
            if (!StillTarget() || NativeMethods.IsHungAppWindow(target) ||
                !NativeMethods.GetWindowRect(target, out var rect))
                return Fail("TARGET_UNAVAILABLE");
            bool Stable() => StillTarget() && NativeMethods.GetWindowRect(target, out var now) &&
                now.Left == rect.Left && now.Top == rect.Top && now.Right == rect.Right && now.Bottom == rect.Bottom;
            var root = AutomationElement.FromHandle(target);
            if (root == null) return Fail("AUTOMATION_ELEMENT_NULL");
            var walker = TreeWalker.ControlViewWalker;
            var nodes = new List<object>();
            int visited = 0;
            bool limited = false;
            string? Label(string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return null;
                // Omit long identifiers rather than return ambiguous truncated click selectors.
                return value.Length <= 256 ? value : null;
            }
            // Only interaction-oriented accessible names. Never read Text/Value/RangeValue.
            bool LabelledControl(ControlType t) =>
                t == ControlType.Button || t == ControlType.CheckBox || t == ControlType.RadioButton ||
                t == ControlType.MenuItem || t == ControlType.TabItem || t == ControlType.ComboBox ||
                t == ControlType.Hyperlink || t == ControlType.TreeItem || t == ControlType.ListItem;

            void Walk(AutomationElement element, int depth, int? parent)
            {
                if (!Stable()) throw new OperationCanceledException();
                if (visited >= maxNodes) { limited = true; return; }
                visited++;
                var info = element.Current;
                // Be conservative about providers outside the explicit root process and
                // password subtrees; do not read their name/ID or descendants.
                if (info.ProcessId != expectedPid || info.IsPassword)
                    return;
                var type = info.ControlType;
                var bounds = info.BoundingRectangle;
                bool within = !bounds.IsEmpty && double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) &&
                    double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) &&
                    bounds.Width > 0 && bounds.Height > 0 &&
                    bounds.Left >= rect.Left && bounds.Top >= rect.Top &&
                    bounds.Right <= rect.Right && bounds.Bottom <= rect.Bottom;
                int? currentParent = parent;
                if (depth > 0 && within && !info.IsOffscreen)
                {
                    int index = nodes.Count + 1;
                    // IDs for edit/text/document/custom may embed private contents in providers.
                    // Skip both name and automationId for these potentially content-bearing types.
                    bool labels = LabelledControl(type);
                    nodes.Add(new {
                        index, parentIndex = parent, depth,
                        controlType = type.ProgrammaticName,
                        name = labels ? Label(info.Name) : null,
                        automationId = labels ? Label(info.AutomationId) : null,
                        enabled = info.IsEnabled, keyboardFocusable = info.IsKeyboardFocusable,
                        hasKeyboardFocus = info.HasKeyboardFocus,
                        bounds = new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height }
                    });
                    currentParent = index;
                }
                if (depth >= maxDepth) { limited = true; return; }
                if (!Stable()) throw new OperationCanceledException();
                var child = walker.GetFirstChild(element);
                while (child != null)
                {
                    if (visited >= maxNodes) { limited = true; break; }
                    Walk(child, depth + 1, currentParent);
                    if (visited >= maxNodes) { limited = true; break; }
                    if (!Stable()) throw new OperationCanceledException();
                    child = walker.GetNextSibling(child);
                }
            }

            Walk(root, 0, null);
            if (!Stable()) return Fail("TARGET_CHANGED_OR_TIMEOUT");
            return JsonSerializer.Serialize(new
            {
                status = "VERIFIED",
                details = new
                {
                    hwnd, processId = expectedPid, observedAtUtc = DateTimeOffset.UtcNow,
                    bounds = new { x = rect.Left, y = rect.Top, width = rect.Width, height = rect.Height },
                    visitedNodes = visited, maxNodes, maxDepth, mayBeTruncated = limited,
                    elements = nodes,
                    limitations = "The visit cap counts all examined nodes including root and non-emitted nodes. Provider-reported same-process controls within target bounds only; no password subtree, editable values or document text. Visibility is provider-reported, not proof of unobscured pixels. Indices are snapshot-local; selectors are not necessarily unique. UI may change immediately."
                }
            });
        }
        catch (OperationCanceledException) { return Fail("TARGET_CHANGED_OR_TIMEOUT"); }
        catch (Exception) { return Fail("UIA_OBSERVATION_FAILED"); }
    }
}
