using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace FastDesktop;

public record WindowInfo(long Hwnd, string Title, string ClassName, uint ProcessId, int X, int Y, int Width, int Height, bool IsForeground = false, bool IsMinimized = false);

public record ActionResult(
    string Action,
    string Status, // "DISPATCHED", "VERIFIED", "FAILED", "NOT_EXECUTED"
    string? ErrorCode,
    string Message,
    double DurationMs,
    object? Details = null
);

public sealed class DesktopActionTimeoutException : TimeoutException
{
    public string ErrorCode { get; }
    public DesktopActionTimeoutException(string errorCode, string message) : base(message) => ErrorCode = errorCode;
}

public partial class DesktopController : IDisposable
{
    // =========================================================================
    // 1. PERSISTENT STA DESKTOP DISPATCHER (DEADLINE & CANCELLATION SAFE)
    // =========================================================================
    private static readonly AsyncLocal<(CancellationToken Token, long Deadline)?> DispatchBudget = new();
    private sealed class DesktopDispatcher : IDisposable
    {
        private enum State { Pending, Running, Completed, Expired }
        private sealed class WorkItem
        {
            public readonly Func<object?> Action;
            public readonly TaskCompletionSource<object?> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly long Deadline;
            public readonly CancellationToken Token;
            public readonly bool RequiresSafeWorker;
            public readonly ExecutionContext? Context = ExecutionContext.Capture();
            public int Status = (int)State.Pending;
            public WorkItem(Func<object?> action, long deadline, CancellationToken token, bool requiresSafeWorker)
            { Action = action; Deadline = deadline; Token = token; RequiresSafeWorker = requiresSafeWorker; }
            public void Expire()
            {
                if (Interlocked.CompareExchange(ref Status, (int)State.Expired, (int)State.Pending) == (int)State.Pending)
                    Tcs.TrySetException(new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "Dispatcher request expired before starting."));
            }
        }
        private readonly BlockingCollection<WorkItem> _queue = new(new ConcurrentQueue<WorkItem>(), 100);
        private readonly Thread _thread;
        private readonly Action _requireSafeWorker;
        private volatile bool _disposed;
        private volatile bool _available = true;

        public DesktopDispatcher(Action requireSafeWorker)
        {
            _requireSafeWorker = requireSafeWorker;
            // Inherit the already-authorized desktop. Never switch station or desktop.
            _thread = new Thread(Loop) { IsBackground = true, Name = "FastDesktop_STA_Dispatcher" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        private static TimeSpan Remaining(long deadline)
            => TimeSpan.FromSeconds(Math.Max(0L, deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);

        private void Loop()
        {
            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    if (_disposed || item.Token.IsCancellationRequested || Remaining(item.Deadline) <= TimeSpan.Zero)
                    { item.Expire(); continue; }
                    if (Interlocked.CompareExchange(ref item.Status, (int)State.Running, (int)State.Pending) != (int)State.Pending)
                        continue;
                    object? Execute()
                    {
                        if (_disposed || item.Token.IsCancellationRequested || Remaining(item.Deadline) <= TimeSpan.Zero)
                            throw new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "Dispatcher request expired before executing.");
                        if (!NativeMethods.IsAuthorizedInteractiveDesktop())
                            throw new UnauthorizedAccessException("DESKTOP_UNAVAILABLE");
                        ThrowIfActionExpired();
                        if (item.RequiresSafeWorker) _requireSafeWorker();
                        if (_disposed || item.Token.IsCancellationRequested || Remaining(item.Deadline) <= TimeSpan.Zero)
                            throw new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "Dispatcher request expired before executing.");
                        var previousBudget = DispatchBudget.Value;
                        DispatchBudget.Value = (item.Token, item.Deadline);
                        try { return item.Action(); }
                        finally { DispatchBudget.Value = previousBudget; }
                    }
                    try
                    {
                        object? result = null;
                        if (item.Context != null) ExecutionContext.Run(item.Context, _ => { result = Execute(); }, null);
                        else result = Execute();
                        item.Tcs.TrySetResult(result);
                    }
                    catch (Exception ex) { item.Tcs.TrySetException(ex); }
                    finally { Volatile.Write(ref item.Status, (int)State.Completed); }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"[DesktopDispatcher] stopped: {ex.GetType().Name}"); }
            finally
            {
                _available = false;
                try { _queue.CompleteAdding(); } catch (InvalidOperationException) { }
                while (_queue.TryTake(out var pending)) pending.Expire();
            }
        }

        public T Run<T>(Func<T> func, int timeoutMs = 8000, CancellationToken ct = default, bool requiresSafeWorker = true)
        {
            if (_disposed || !_available) throw new InvalidOperationException("DISPATCHER_UNAVAILABLE");
            ThrowIfActionExpired();
            var actionRemaining = ActionRemaining;
            if (actionRemaining <= TimeSpan.Zero)
                throw new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "Action deadline expired.");
            // Nested calls during a single dispatcher operation run inline.
            if (Thread.CurrentThread == _thread)
            {
                if (!NativeMethods.IsAuthorizedInteractiveDesktop()) throw new UnauthorizedAccessException("DESKTOP_UNAVAILABLE");
                if (requiresSafeWorker) _requireSafeWorker();
                ThrowIfActionExpired();
                return func();
            }
            var budget = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1, 60000));
            if (actionRemaining < budget) budget = actionRemaining;
            var deadline = Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ActionCancellationToken);
            var item = new WorkItem(() => func(), deadline, linked.Token, requiresSafeWorker);
            try
            {
                if (!_queue.TryAdd(item, (int)Math.Min(500, Math.Ceiling(Remaining(deadline).TotalMilliseconds)), linked.Token))
                { item.Expire(); throw new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "Dispatcher queue full."); }
                return (T)item.Tcs.Task.WaitAsync(Remaining(deadline), linked.Token).GetAwaiter().GetResult()!;
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                if (item.Tcs.Task.IsCompleted) return (T)item.Tcs.Task.GetAwaiter().GetResult()!;
                item.Expire();
                if (Volatile.Read(ref item.Status) == (int)State.Expired)
                    throw new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "Dispatcher request expired while queued.");
                if (item.Tcs.Task.IsCompleted) return (T)item.Tcs.Task.GetAwaiter().GetResult()!;
                throw new DesktopActionTimeoutException("UNKNOWN_OUTCOME",
                    "Operation started before deadline; it may have partially completed. Inspect state, do not replay.");
            }
            finally { linked.Cancel(); }
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.CompleteAdding();
            if (_thread.Join(500)) _queue.Dispose();
        }
    }

    // =========================================================================
    // 2. WARM PROCESS-ISOLATED UIA WORKER POOL (B6: SUB-50MS & DEADLOCK GUARD)
    // =========================================================================
    private sealed class UiaWorkerPool : IDisposable
    {
        private readonly object _lock = new();
        private Process? _workerProcess;
        private StreamWriter? _writer;
        private StreamReader? _reader;
        private bool _disposed;
        private bool _quarantined;
        private readonly string _exePath = Environment.ProcessPath ??
            throw new InvalidOperationException("Cannot resolve worker executable.");

        private static int RemainingMs(Stopwatch timer, int timeoutMs)
            => Math.Max(0, timeoutMs - (int)Math.Min(int.MaxValue, timer.ElapsedMilliseconds));

        private bool EnsureWorkerRunning(Stopwatch timer, int timeoutMs)
        {
            RequireSafeState();
            if (_disposed) return false;
            if (_workerProcess != null && !_workerProcess.HasExited && _writer != null && _reader != null)
                return true;
            if (!KillWorkerUnsafe()) { RequireSafeState(); return false; }
            if (RemainingMs(timer, timeoutMs) == 0) return false;
            try
            {
                RequireAuthorizedInput();
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath, UseShellExecute = false, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
                };
                if (Path.GetFileNameWithoutExtension(_exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    // Framework-dependent DLL launch only; published single-file app uses its apphost.
                    var assembly = Path.Combine(AppContext.BaseDirectory, "fast-desktop.dll");
                    if (!File.Exists(assembly)) return false;
                    psi.ArgumentList.Add(assembly);
                }
                psi.ArgumentList.Add("uia-worker-server");
                _workerProcess = Process.Start(psi);
                if (_workerProcess == null) return false;
                // Drain stderr without logging potentially private raw worker messages.
                _workerProcess.ErrorDataReceived += (_, _) => { };
                _workerProcess.BeginErrorReadLine();
                _writer = _workerProcess.StandardInput;
                _writer.AutoFlush = true;
                _reader = _workerProcess.StandardOutput;
                int remaining = RemainingMs(timer, timeoutMs);
                if (remaining <= 0) { KillWorkerUnsafe(); return false; }
                string? ready = _reader.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(remaining),
                    ActionCancellationToken).GetAwaiter().GetResult();
                if (ready != "READY" || _workerProcess.HasExited) { KillWorkerUnsafe(); return false; }
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[UiaWorkerPool] startup failed: {ex.GetType().Name}");
                KillWorkerUnsafe();
                return false;
            }
        }

        public void RequireSafeState()
        {
            lock (_lock)
            {
                if (_quarantined)
                    throw new DesktopActionTimeoutException("UNKNOWN_OUTCOME",
                        "UI Automation worker exit could not be confirmed. Desktop actions quarantined for this daemon lifetime; inspect state manually, do not replay.");
                if (_disposed)
                    throw new DesktopActionTimeoutException("TIMEOUT_BEFORE_START", "UI Automation pool is disposed; desktop actions stopped.");
            }
        }

        private bool KillWorkerUnsafe()
        {
            var proc = _workerProcess;
            var writer = _writer; _writer = null;
            var reader = _reader; _reader = null;
            if (proc != null)
            {
                bool exited = false;
                try
                {
                    if (!proc.HasExited) { proc.Kill(entireProcessTree: true); proc.WaitForExit(250); }
                    exited = proc.HasExited;
                }
                catch (Exception ex) { Console.Error.WriteLine($"[UiaWorkerPool] cleanup: {ex.GetType().Name}"); }
                if (!exited)
                {
                    // Do not close a stream with pending asynchronous I/O or discard the
                    // only owned process handle. No replacement or further desktop input.
                    _quarantined = true;
                    _writer = writer;
                    _reader = reader;
                    Console.Error.WriteLine("[UiaWorkerPool] exit unconfirmed; daemon quarantined.");
                    return false;
                }
                try { writer?.Dispose(); } catch { }
                try { reader?.Dispose(); } catch { }
                proc.Dispose();
                _workerProcess = null;
            }
            return true;
        }

        public string Invoke(long hwnd, uint expectedPid, string elementQuery, int timeoutMs = 1500, int inspectNodes = 0, int inspectDepth = 0)
        {
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(UiaWorkerPool));
                RequireSafeState();
                var timer = Stopwatch.StartNew();
                int remaining = (int)Math.Min(timeoutMs, Math.Max(0, ActionRemaining.TotalMilliseconds));
                bool sent = false;
                try
                {
                    // No retry or fallback process after an ambiguous action.
                    if (remaining == 0 || !EnsureWorkerRunning(timer, remaining) || _writer == null || _reader == null)
                    {
                        RequireSafeState();
                        return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "WORKER_UNAVAILABLE" });
                    }
                    int budget = RemainingMs(timer, remaining);
                    if (budget <= 0)
                        return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "TIMEOUT_BEFORE_START" });
                    RequireAuthorizedInput();
                    string reqJson = JsonSerializer.Serialize(new { hwnd, expectedPid, query = elementQuery, timeoutMs = budget,
                        operation = inspectNodes > 0 ? "inspect" : "invoke", maxNodes = inspectNodes, maxDepth = inspectDepth });
                    sent = true; // Even a failed write may have reached the worker.
                    _writer.WriteLineAsync(reqJson.AsMemory(), ActionCancellationToken)
                        .WaitAsync(TimeSpan.FromMilliseconds(budget), ActionCancellationToken).GetAwaiter().GetResult();
                    budget = RemainingMs(timer, remaining);
                    if (budget <= 0) throw new TimeoutException();
                    string? resp = _reader.ReadLineAsync().WaitAsync(TimeSpan.FromMilliseconds(budget),
                        ActionCancellationToken).GetAwaiter().GetResult();
                    if (string.IsNullOrWhiteSpace(resp)) throw new IOException("Worker terminated.");
                    return resp;
                }
                catch (Exception)
                {
                    KillWorkerUnsafe();
                    RequireSafeState();
                    return JsonSerializer.Serialize(new {
                        status = sent ? "UNKNOWN_OUTCOME" : "FAILED",
                        errorCode = sent ? "UNKNOWN_OUTCOME" : "UIA_WORKER_ERROR",
                        message = sent ? "UIA request may have completed. Inspect state; do not replay." : "Worker failed before dispatch."
                    });
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                KillWorkerUnsafe();
            }
        }
    }

    // =========================================================================
    // 3. CONTROLLER STATE & INITIALIZATION
    // =========================================================================
    private readonly DesktopDispatcher _dispatcher;
    private readonly UiaWorkerPool _uiaPool;

    public DesktopController()
    {
        if (!NativeMethods.IsAuthorizedInteractiveDesktop())
            throw new UnauthorizedAccessException("DESKTOP_UNAVAILABLE: launch inside the active authorized interactive session.");
        NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        _uiaPool = new UiaWorkerPool();
        _dispatcher = new DesktopDispatcher(_uiaPool.RequireSafeState);
    }

    // Compatibility method checks authorization only; it never attaches to another desktop.
    public void EnsureThreadAttached(IntPtr targetDesktop = default)
    {
        if (targetDesktop != IntPtr.Zero && targetDesktop != NativeMethods.GetThreadDesktop(NativeMethods.GetCurrentThreadId()))
            throw new UnauthorizedAccessException("DESKTOP_SWITCH_DENIED");
        if (!NativeMethods.IsAuthorizedInteractiveDesktop()) throw new UnauthorizedAccessException("DESKTOP_UNAVAILABLE");
    }

    public T RunOnDesktopThread<T>(Func<T> func, IntPtr targetDesktop = default)
    {
        if (targetDesktop != IntPtr.Zero) EnsureThreadAttached(targetDesktop);
        return _dispatcher.Run(func, 8000);
    }

    // =========================================================================
    // 4. WINDOW ENUMERATION & SAFE FOCUS (B3: NON-INVASIVE FOCUS)
    // =========================================================================
    public List<WindowInfo> ListWindows()
    {
        return _dispatcher.Run(() =>
        {
            var list = new List<WindowInfo>();
            // Snapshot foreground once for consistent, low-cost list metadata. Recheck before input.
            var foreground = NativeMethods.GetForegroundWindow();
            var desktop = NativeMethods.GetThreadDesktop(NativeMethods.GetCurrentThreadId());
            if (desktop == IntPtr.Zero) throw new UnauthorizedAccessException("DESKTOP_UNAVAILABLE");
            if (!NativeMethods.EnumDesktopWindows(desktop, (hWnd, _) =>
            {
                if (!NativeMethods.IsWindow(hWnd) || !NativeMethods.IsWindowVisible(hWnd)) return true;
                var title = new StringBuilder(512);
                if (NativeMethods.GetWindowText(hWnd, title, 512) == 0 || string.IsNullOrWhiteSpace(title.ToString())) return true;
                var className = new StringBuilder(256);
                NativeMethods.GetClassName(hWnd, className, 256);
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != 0 && NativeMethods.GetWindowRect(hWnd, out var rect) && rect.Width > 30 && rect.Height > 30)
                    list.Add(new WindowInfo((long)hWnd, title.ToString(), className.ToString(), pid, rect.Left, rect.Top, rect.Width, rect.Height, hWnd == foreground, NativeMethods.IsIconic(hWnd)));
                return true;
            }, IntPtr.Zero))
                throw new InvalidOperationException("DESKTOP_ENUMERATION_FAILED");
            return list;
        }, requiresSafeWorker: false);
    }

    public WindowInfo? FindWindow(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var windows = ListWindows();
        var exactTitle = windows.Where(w => w.Title.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactTitle.Count > 0) return exactTitle.Count == 1 ? exactTitle[0] : null;
        var exactClass = windows.Where(w => w.ClassName.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactClass.Count > 0) return exactClass.Count == 1 ? exactClass[0] : null;
        var matches = windows.Where(w => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                         w.ClassName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static bool MatchesWindow(WindowInfo window)
    {
        var hwnd = (IntPtr)window.Hwnd;
        return hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd) && NativeMethods.IsWindowVisible(hwnd) &&
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid == window.ProcessId;
    }

    private static bool TargetIsForeground(WindowInfo window)
        => MatchesWindow(window) && !NativeMethods.IsIconic((IntPtr)window.Hwnd) &&
           NativeMethods.GetForegroundWindow() == (IntPtr)window.Hwnd;

    public ActionResult FocusWindow(string query)
    {
        return _dispatcher.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var win = FindWindow(query);
            if (win == null) return new ActionResult("focus", "FAILED", "TARGET_NOT_UNIQUE",
                "No unique matching window; inspect list_windows and use exact title.", sw.Elapsed.TotalMilliseconds);
            return FocusExactWindow(win, sw);
        });
    }

    private static ActionResult FocusExactWindow(WindowInfo win, Stopwatch sw)
    {
        IntPtr hwnd = (IntPtr)win.Hwnd;
        if (!MatchesWindow(win) || NativeMethods.IsHungAppWindow(hwnd))
            return new ActionResult("focus", "FAILED", "TARGET_UNAVAILABLE", "Window disappeared or is not responding.", sw.Elapsed.TotalMilliseconds);
        RequireAuthorizedInput();
        bool requestedRestore = false, requestedFocus = false;
        if (NativeMethods.IsIconic(hwnd))
        {
            // A posted successful async restore can still happen after our observation budget.
            RequireActionBudget();
            requestedRestore = NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_RESTORE);
            var restore = Stopwatch.StartNew();
            while (requestedRestore && restore.ElapsedMilliseconds < 250 && NativeMethods.IsIconic(hwnd))
            {
                RequireAuthorizedInput(mayHaveMutated: true);
                if (!MatchesWindow(win)) break;
                Thread.Sleep(15);
            }
            if (!MatchesWindow(win) || NativeMethods.IsIconic(hwnd))
                return new ActionResult("focus", requestedRestore ? "UNKNOWN_OUTCOME" : "FAILED",
                    requestedRestore ? "UNKNOWN_OUTCOME" : "TARGET_RESTORE_INCOMPLETE",
                    requestedRestore ? "Windows accepted an asynchronous restore but completion was not observed. It may still restore. Re-observe before continuing."
                                     : "Restore rejected. Activate the exact window manually, then verify again.",
                    sw.Elapsed.TotalMilliseconds, new { hwnd = win.Hwnd, isForeground = false, requiresUserActivation = true });
        }
        if (!TargetIsForeground(win))
        {
            // Respect Windows' own foreground policy; no attach-thread or focus-override tricks.
            RequireAuthorizedInput(mayHaveMutated: requestedRestore);
            if (!MatchesWindow(win))
                return new ActionResult("focus", requestedRestore ? "UNKNOWN_OUTCOME" : "FAILED",
                    requestedRestore ? "UNKNOWN_OUTCOME" : "TARGET_UNAVAILABLE", "Target changed before focus.", sw.Elapsed.TotalMilliseconds);
            RequireActionBudget();
            requestedFocus = NativeMethods.SetForegroundWindow(hwnd);
        }
        var polling = Stopwatch.StartNew();
        while (polling.ElapsedMilliseconds < 300 && !TargetIsForeground(win))
        {
            RequireAuthorizedInput(mayHaveMutated: requestedRestore || requestedFocus);
            Thread.Sleep(15);
        }
        RequireAuthorizedInput(mayHaveMutated: requestedRestore || requestedFocus);
        if (!TargetIsForeground(win))
        {
            if (requestedFocus)
                return new ActionResult("focus", "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
                    "Windows accepted a focus request but the exact foreground was not observed; inspect or activate it manually before continuing.",
                    sw.Elapsed.TotalMilliseconds, new { hwnd = win.Hwnd, isForeground = false, requiresUserActivation = true });
            if (!MatchesWindow(win))
                return new ActionResult("focus", "FAILED", "TARGET_UNAVAILABLE", "Target changed while waiting for focus.", sw.Elapsed.TotalMilliseconds);
            return new ActionResult("focus", "FAILED", "FOREGROUND_LOCK_PREVENTED",
                "Windows did not activate the exact target. Activate this window manually, then re-run focus or inspect_window; do not send input to another window.",
                sw.Elapsed.TotalMilliseconds, new { hwnd = win.Hwnd, isForeground = false, requiresUserActivation = true });
        }
        return new ActionResult("focus", "VERIFIED", null, "Exact target window is foreground.",
            sw.Elapsed.TotalMilliseconds, new { hwnd = win.Hwnd, isForeground = true });
    }

    // =========================================================================
    // 5. MOUSE & KEYBOARD HARDWARE INPUT (B1: UNICODE SURROGATE & PACING)
    // =========================================================================
    private static (IntPtr Hwnd, uint Pid) CurrentKeyboardDestination()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        return (hwnd, pid);
    }

    private static bool StillKeyboardDestination(IntPtr hwnd, uint pid)
        => hwnd != IntPtr.Zero && pid != 0 && NativeMethods.GetForegroundWindow() == hwnd &&
           NativeMethods.GetWindowThreadProcessId(hwnd, out uint nowPid) != 0 && pid == nowPid;

    private static void RequireActionBudget()
    {
        if (DispatchBudget.Value is { } budget &&
            (budget.Token.IsCancellationRequested || Stopwatch.GetTimestamp() >= budget.Deadline))
            throw new DesktopActionTimeoutException("UNKNOWN_OUTCOME", "Running desktop operation expired; inspect state.");
        try { ThrowIfActionExpired(); }
        catch (OperationCanceledException)
        { throw new DesktopActionTimeoutException("UNKNOWN_OUTCOME", "Running desktop operation expired; inspect state."); }
    }

    private static void RequireAuthorizedInput(bool mayHaveMutated = false)
    {
        RequireActionBudget();
        if (!NativeMethods.IsAuthorizedInteractiveDesktop())
        {
            if (mayHaveMutated)
                throw new DesktopActionTimeoutException("UNKNOWN_OUTCOME", "Desktop became unavailable after partial input. Inspect state.");
            throw new UnauthorizedAccessException("DESKTOP_UNAVAILABLE");
        }
        RequireActionBudget();
    }

    private static NativeMethods.INPUT MouseInput(Point point, Rectangle bounds, uint flag)
        => new() {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion { mi = new NativeMethods.MOUSEINPUT {
                dx = (int)Math.Round((point.X - (double)bounds.Left) * 65535 / (bounds.Width - 1)),
                dy = (int)Math.Round((point.Y - (double)bounds.Top) * 65535 / (bounds.Height - 1)),
                dwFlags = NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK | NativeMethods.MOUSEEVENTF_MOVE | flag
            }}
        };

    public ActionResult Click(int x, int y, string button = "left", int count = 1, string? target = null)
    {
        var sw = Stopwatch.StartNew();
        var btn = button?.ToLowerInvariant();
        uint down = btn switch { "left" => NativeMethods.MOUSEEVENTF_LEFTDOWN,
            "right" => NativeMethods.MOUSEEVENTF_RIGHTDOWN, "middle" => NativeMethods.MOUSEEVENTF_MIDDLEDOWN, _ => 0u };
        if (down == 0 || count < 1 || count > 10)
            return new ActionResult("click", "FAILED", "INVALID_ARGUMENT", "Use left/right/middle and count 1–10.", sw.Elapsed.TotalMilliseconds);

        return _dispatcher.Run(() =>
        {
            var window = target == null ? null : FindWindow(target);
            if (target != null && (window == null || !TargetIsForeground(window)))
                return new ActionResult("click", "FAILED", "TARGET_NOT_FOREGROUND", "A unique target must be foreground.", sw.Elapsed.TotalMilliseconds);
            var bounds = ScreenBounds();
            if (bounds.Width < 2 || bounds.Height < 2 || !bounds.Contains(x, y))
                return new ActionResult("click", "FAILED", "COORDINATES_OUT_OF_BOUNDS", "Click outside available virtual-screen pixels.", sw.Elapsed.TotalMilliseconds);
            var point = new Point(x, y);
            var root = NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y }), 2);
            if (root == IntPtr.Zero || (window != null && root != (IntPtr)window.Hwnd))
                return new ActionResult("click", "FAILED", "TARGET_OCCLUDED", "Click point did not resolve to requested window.", sw.Elapsed.TotalMilliseconds);
            NativeMethods.GetWindowThreadProcessId(root, out uint pid);
            if (pid == 0) return new ActionResult("click", "FAILED", "TARGET_UNAVAILABLE", "Click point has no valid process.", sw.Elapsed.TotalMilliseconds);
            if (!NativeMethods.GetWindowRect(root, out var initialRect))
                return new ActionResult("click", "FAILED", "TARGET_UNAVAILABLE", "Click target geometry unavailable.", sw.Elapsed.TotalMilliseconds);
            for (int i = 0; i < count; i++)
            {
                RequireAuthorizedInput(i != 0);
                var rootNow = NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y }), 2);
                NativeMethods.GetWindowThreadProcessId(rootNow, out uint pidNow);
                // Screen normalization must not use stale geometry after a display configuration change.
                if (ScreenBounds() != bounds || rootNow != root || pidNow != pid ||
                    !NativeMethods.GetWindowRect(rootNow, out var rectNow) ||
                    rectNow.Left != initialRect.Left || rectNow.Top != initialRect.Top ||
                    rectNow.Right != initialRect.Right || rectNow.Bottom != initialRect.Bottom ||
                    (window != null && !TargetIsForeground(window)))
                    return new ActionResult("click", i == 0 ? "FAILED" : "UNKNOWN_OUTCOME", i == 0 ? "TARGET_CHANGED" : "UNKNOWN_OUTCOME",
                        "Display or window under click point changed; stopped remaining clicks.", sw.Elapsed.TotalMilliseconds);
                if (AnyMouseButtonPressed())
                    return new ActionResult("click", i == 0 ? "FAILED" : "UNKNOWN_OUTCOME", i == 0 ? "POINTER_ALREADY_PRESSED" : "UNKNOWN_OUTCOME",
                        "Mouse button already pressed; stopped.", sw.Elapsed.TotalMilliseconds);
                if (NativeMethods.AnyKeyboardModifierPressed())
                    return new ActionResult("click", i == 0 ? "FAILED" : "UNKNOWN_OUTCOME",
                        i == 0 ? "MODIFIER_ALREADY_PRESSED" : "UNKNOWN_OUTCOME",
                        "A keyboard modifier is physically held; input rejected.", sw.Elapsed.TotalMilliseconds);
                var inputs = new[] { MouseInput(point, bounds, down), MouseInput(point, bounds, down << 1) };
                RequireActionBudget();
                uint sent = NativeMethods.SendInput(2, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
                if (sent == 1)
                {
                    // Release only the down event we dispatched, without moving the cursor.
                    var release = new NativeMethods.INPUT { type = NativeMethods.INPUT_MOUSE,
                        u = new NativeMethods.InputUnion { mi = new NativeMethods.MOUSEINPUT { dwFlags = down << 1 } } };
                    NativeMethods.SendInput(1, new[] { release }, Marshal.SizeOf<NativeMethods.INPUT>());
                }
                if (sent != 2)
                    return new ActionResult("click", sent == 0 && i == 0 ? "FAILED" : "UNKNOWN_OUTCOME",
                        sent == 0 && i == 0 ? "SENDINPUT_FAILED" : "UNKNOWN_OUTCOME",
                        "Input not fully dispatched; inspect state.", sw.Elapsed.TotalMilliseconds);
                if (i < count - 1) Thread.Sleep(20);
            }
            return new ActionResult("click", "DISPATCHED", null, "Click dispatched", sw.Elapsed.TotalMilliseconds, new { x, y, button = btn, count });
        });
    }

    public ActionResult KeyPress(string combo, string? target = null)
    {
        return _dispatcher.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (string.IsNullOrWhiteSpace(combo) || combo.Length > 128)
                return new ActionResult("key", "FAILED", "INVALID_ARGUMENT", "Key combo missing or exceeds 128 characters.", sw.Elapsed.TotalMilliseconds);
            var keys = combo.Split('+', StringSplitOptions.TrimEntries);
            if (keys.Length is < 1 or > 8 || keys.Any(string.IsNullOrEmpty))
                return new ActionResult("key", "FAILED", "INVALID_ARGUMENT", "Use one to eight nonempty keys.", sw.Elapsed.TotalMilliseconds);
            var vks = keys.Select(ParseVk).ToArray();
            if (vks.Contains((byte)0) || vks.Distinct().Count() != vks.Length)
                return new ActionResult("key", "FAILED", "INVALID_ARGUMENT", "Unknown or repeated key.", sw.Elapsed.TotalMilliseconds);
            var window = target == null ? null : FindWindow(target);
            var (hwnd, pid) = window != null ? ((IntPtr)window.Hwnd, window.ProcessId) : CurrentKeyboardDestination();
            if ((target != null && (window == null || !TargetIsForeground(window))) || !StillKeyboardDestination(hwnd, pid))
                return new ActionResult("key", "FAILED", "TARGET_NOT_FOREGROUND", "Unique keyboard destination must be foreground.", sw.Elapsed.TotalMilliseconds);
            return KeyPressCore(vks, hwnd, pid, sw);
        });
    }

    private static ActionResult KeyPressCore(byte[] vks, IntPtr hwnd, uint pid, Stopwatch sw, bool priorUiChange = false)
    {
        RequireAuthorizedInput(priorUiChange);
        if (!StillKeyboardDestination(hwnd, pid))
            return new ActionResult("key", "FAILED", "TARGET_CHANGED", "Keyboard destination changed.", sw.Elapsed.TotalMilliseconds);
        if (NativeMethods.AnyKeyboardModifierPressed())
            return new ActionResult("key", priorUiChange ? "UNKNOWN_OUTCOME" : "FAILED",
                priorUiChange ? "UNKNOWN_OUTCOME" : "MODIFIER_ALREADY_PRESSED",
                "A keyboard modifier is physically held; input rejected.", sw.Elapsed.TotalMilliseconds);
        if (vks.Any(vk => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0))
            return new ActionResult("key", "FAILED", "KEY_ALREADY_PRESSED", "Requested key already held by user.", sw.Elapsed.TotalMilliseconds);
        var inputs = vks.Select(vk => MakeKeyInput(vk, false)).Concat(vks.Reverse().Select(vk => MakeKeyInput(vk, true))).ToArray();
        RequireActionBudget();
        int sent = (int)NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent < inputs.Length)
        {
            int pending = Math.Min(sent, vks.Length) - Math.Max(0, sent - vks.Length);
            if (pending > 0)
            {
                var releases = vks.Take(pending).Reverse().Select(vk => MakeKeyInput(vk, true)).ToArray();
                NativeMethods.SendInput((uint)releases.Length, releases, Marshal.SizeOf<NativeMethods.INPUT>());
            }
            return new ActionResult("key", sent == 0 ? "FAILED" : "UNKNOWN_OUTCOME", sent == 0 ? "SENDINPUT_FAILED" : "UNKNOWN_OUTCOME",
                "Keyboard events not fully dispatched.", sw.Elapsed.TotalMilliseconds);
        }
        return new ActionResult("key", "DISPATCHED", null, "Key combo dispatched", sw.Elapsed.TotalMilliseconds);
    }

    public ActionResult TypeText(string text, string? target = null)
    {
        return _dispatcher.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var window = target == null ? null : FindWindow(target);
            var (hwnd, pid) = window != null ? ((IntPtr)window.Hwnd, window.ProcessId) : CurrentKeyboardDestination();
            if ((target != null && (window == null || !TargetIsForeground(window))) || !StillKeyboardDestination(hwnd, pid))
                return new ActionResult("type", "FAILED", "TARGET_NOT_FOREGROUND", "Unique keyboard destination must be foreground.", sw.Elapsed.TotalMilliseconds);
            return TypeTextCore(text, hwnd, pid, sw);
        });
    }

    private static ActionResult TypeTextCore(string text, IntPtr hwnd, uint pid, Stopwatch sw, bool priorUiChange = false)
    {
        if (text == null || text.Length > 4096)
            return new ActionResult("type", "FAILED", "INVALID_ARGUMENT", "Text exceeds 4096 UTF-16 code unit limit.", sw.Elapsed.TotalMilliseconds);
        for (int j = 0; j < text.Length; j++)
        {
            if (char.IsHighSurrogate(text[j]) && j + 1 < text.Length && char.IsLowSurrogate(text[j + 1])) { j++; continue; }
            if (char.IsSurrogate(text[j])) return new ActionResult("type", "FAILED", "INVALID_ARGUMENT", "Invalid UTF-16 surrogate.", sw.Elapsed.TotalMilliseconds);
        }
        uint totalSent = 0;
        for (int i = 0; i < text.Length; i++)
        {
            RequireAuthorizedInput(priorUiChange || totalSent != 0);
            if (!StillKeyboardDestination(hwnd, pid))
                return new ActionResult("type", totalSent == 0 ? "FAILED" : "UNKNOWN_OUTCOME",
                    totalSent == 0 ? "TARGET_CHANGED" : "UNKNOWN_OUTCOME", "Foreground changed; stopped typing.", sw.Elapsed.TotalMilliseconds);
            if (NativeMethods.AnyKeyboardModifierPressed())
                return new ActionResult("type", priorUiChange || totalSent != 0 ? "UNKNOWN_OUTCOME" : "FAILED",
                    priorUiChange || totalSent != 0 ? "UNKNOWN_OUTCOME" : "MODIFIER_ALREADY_PRESSED",
                    "A keyboard modifier is physically held; stopped typing.", sw.Elapsed.TotalMilliseconds);
            char c = text[i];
            var chars = char.IsHighSurrogate(c) ? new[] { c, text[++i] } : new[] { c };
            var inputs = chars.Select(ch => MakeUnicodeInput(ch, false)).Concat(chars.Reverse().Select(ch => MakeUnicodeInput(ch, true))).ToArray();
            RequireActionBudget();
            int sent = (int)NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
            totalSent += (uint)sent;
            if (sent != inputs.Length)
            {
                int pending = Math.Min(sent, chars.Length) - Math.Max(0, sent - chars.Length);
                if (pending > 0)
                {
                    var releases = chars.Take(pending).Reverse().Select(ch => MakeUnicodeInput(ch, true)).ToArray();
                    NativeMethods.SendInput((uint)releases.Length, releases, Marshal.SizeOf<NativeMethods.INPUT>());
                }
                return new ActionResult("type", totalSent == 0 ? "FAILED" : "UNKNOWN_OUTCOME",
                    totalSent == 0 ? "SENDINPUT_FAILED" : "UNKNOWN_OUTCOME", "Text events not fully dispatched.", sw.Elapsed.TotalMilliseconds);
            }
            if (i < text.Length - 1) Thread.Sleep(2);
        }
        return new ActionResult("type", "DISPATCHED", null, "Text dispatched", sw.Elapsed.TotalMilliseconds, new { length = text.Length, totalEvents = totalSent });
    }

    private static NativeMethods.INPUT MakeUnicodeInput(char c, bool keyUp)
    {
        uint flags = NativeMethods.KEYEVENTF_UNICODE;
        if (keyUp) flags |= NativeMethods.KEYEVENTF_KEYUP;

        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = 0,
                    wScan = c,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static NativeMethods.INPUT MakeKeyInput(byte vk, bool keyUp)
    {
        uint scan = NativeMethods.MapVirtualKey(vk, 0);
        uint flags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0;

        if (IsExtendedKey(vk)) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        if (scan > 0) flags |= NativeMethods.KEYEVENTF_SCANCODE;

        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = scan > 0 ? (ushort)0 : vk,
                    wScan = (ushort)scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    private static bool IsExtendedKey(byte vk)
    {
        return vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C;
    }

    private static byte ParseVk(string key)
    {
        return key.ToLowerInvariant() switch
        {
            "ctrl" or "control" => 0x11,
            "alt" => 0x12,
            "shift" => 0x10,
            "win" or "windows" => 0x5B,
            "enter" or "return" => 0x0D,
            "esc" or "escape" => 0x1B,
            "tab" => 0x09,
            "backspace" => 0x08,
            "delete" or "del" => 0x2E,
            "space" => 0x20,
            "up" => 0x26,
            "down" => 0x28,
            "left" => 0x25,
            "right" => 0x27,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" => 0x21,
            "pagedown" => 0x22,
            "f1" => 0x70,
            "f2" => 0x71,
            "f3" => 0x72,
            "f4" => 0x73,
            "f5" => 0x74,
            "f6" => 0x75,
            "f7" => 0x76,
            "f8" => 0x77,
            "f9" => 0x78,
            "f10" => 0x79,
            "f11" => 0x7A,
            "f12" => 0x7B,
            var s when s.Length == 1 && s[0] >= 'a' && s[0] <= 'z' => (byte)(s[0] - 'a' + 0x41),
            var s when s.Length == 1 && s[0] >= '0' && s[0] <= '9' => (byte)(s[0] - '0' + 0x30),
            _ => 0
        };
    }

    // =========================================================================
    // 6. BROWSER NAVIGATION (B4: CLIPBOARD PRESERVATION & B5: VERIFICATION)
    // =========================================================================
    public ActionResult Navigate(string browserQuery, string url, bool verifyLoaded = false)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(url) || url.Length > 4096 || url.Any(char.IsControl) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsoluteUri.Length > 4096)
            return new ActionResult("navigate", "FAILED", "INVALID_URL_SCHEME", "Use an absolute HTTP(S) URL without credentials or controls.", sw.Elapsed.TotalMilliseconds);

        return _dispatcher.Run(() =>
        {
            var win = FindWindow(browserQuery);
            if (win == null)
                return new ActionResult("navigate", "FAILED", "TARGET_NOT_UNIQUE",
                    "Open intended browser first and provide its unique window title.", sw.Elapsed.TotalMilliseconds);
            // An arbitrary window title can contain a browser name. Reject non-browser processes
            // instead of typing a URL into a coincidentally matching editor or messenger.
            string processName;
            try { using var process = Process.GetProcessById((int)win.ProcessId); processName = process.ProcessName; }
            catch (Exception) { return new ActionResult("navigate", "FAILED", "TARGET_UNAVAILABLE", "Browser process vanished.", sw.Elapsed.TotalMilliseconds); }
            if (!new[] { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "chromium", "waterfox", "floorp", "zen", "arc", "thorium" }
                .Contains(processName, StringComparer.OrdinalIgnoreCase))
                return new ActionResult("navigate", "FAILED", "UNSUPPORTED_BROWSER", "Target process is not a recognized browser.", sw.Elapsed.TotalMilliseconds);
            var focus = FocusExactWindow(win, sw);
            if (focus.Status != "VERIFIED")
                return new ActionResult("navigate", focus.Status,
                    focus.Status == "UNKNOWN_OUTCOME" ? "UNKNOWN_OUTCOME" : "BROWSER_FOCUS_FAILED",
                    focus.Message, sw.Elapsed.TotalMilliseconds, focus.Details);
            var hwnd = (IntPtr)win.Hwnd;
            // Unicode keyboard input avoids overwriting ANY clipboard format.
            var key = KeyPressCore(new byte[] { 0x11, 0x4C }, hwnd, win.ProcessId, sw);
            if (key.Status != "DISPATCHED")
                return new ActionResult("navigate", key.Status, key.ErrorCode, "Could not dispatch omnibox focus.", sw.Elapsed.TotalMilliseconds);
            Thread.Sleep(60);
            var typed = TypeTextCore(uri.AbsoluteUri, hwnd, win.ProcessId, sw, priorUiChange: true);
            if (typed.Status != "DISPATCHED")
                return new ActionResult("navigate", "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
                    "Navigation may have partially entered text; inspect browser.", sw.Elapsed.TotalMilliseconds);
            var enter = KeyPressCore(new byte[] { 0x0D }, hwnd, win.ProcessId, sw, priorUiChange: true);
            if (enter.Status != "DISPATCHED")
                return new ActionResult("navigate", "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
                    "Navigation not fully dispatched; inspect browser.", sw.Elapsed.TotalMilliseconds);
            // A window title change is not evidence that the requested page loaded.
            return new ActionResult("navigate", "DISPATCHED", null,
                verifyLoaded ? "Navigation dispatched; URL/load verification unavailable through this native interface."
                             : "Navigation dispatched to intended browser.",
                sw.Elapsed.TotalMilliseconds, new { verificationStatus = "NOT_VERIFIED" });
        });
    }

    // =========================================================================
    // 7. UI AUTOMATION VIA ISOLATED WARM WORKER (B6)
    // =========================================================================
    public ActionResult ClickElement(string windowQuery, string elementQuery, int timeoutMs = 1500)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(elementQuery) || elementQuery.Length > 512 || timeoutMs is < 100 or > 10000)
            return new ActionResult("click_element", "FAILED", "INVALID_ARGUMENT", "Element query or timeout is outside documented bounds.", sw.Elapsed.TotalMilliseconds);
        return _dispatcher.Run(() =>
        {
            var win = FindWindow(windowQuery);
            if (win == null || !TargetIsForeground(win))
                return new ActionResult("click_element", "FAILED", "TARGET_NOT_FOREGROUND", "A unique target window must be foreground.", sw.Elapsed.TotalMilliseconds);
            if (NativeMethods.IsHungAppWindow((IntPtr)win.Hwnd))
                return new ActionResult("click_element", "FAILED", "TARGET_WINDOW_HUNG", "Target window not responding.", sw.Elapsed.TotalMilliseconds);
            RequireAuthorizedInput();
            var output = _uiaPool.Invoke(win.Hwnd, win.ProcessId, elementQuery, timeoutMs);
            try
            {
                var json = JsonNode.Parse(output);
                var status = json?["status"]?.GetValue<string>();
                var code = json?["errorCode"]?.GetValue<string>();
                if (status == "DISPATCHED")
                    return new ActionResult("click_element", "DISPATCHED", null, "UI Automation action dispatched.", sw.Elapsed.TotalMilliseconds);
                if (status == "FAILED")
                    return new ActionResult("click_element", "FAILED", code ?? "WORKER_ERROR", "UI Automation did not invoke the target element.", sw.Elapsed.TotalMilliseconds);
            }
            catch (Exception) { }
            return new ActionResult("click_element", "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
                "UI Automation response did not establish the outcome. Inspect state; do not replay.", sw.Elapsed.TotalMilliseconds);
        });
    }

    // Worker only: exact foreground HWND/PID, unique enabled visible element, no fallback click.
    public static string ExecuteUiaSearchAndInvoke(long hwnd, string elementQuery, int timeoutMs, uint? expectedPid = null)
    {
        bool invoking = false;
        try
        {
            if (!NativeMethods.IsAuthorizedInteractiveDesktop() || expectedPid is null or 0 ||
                string.IsNullOrWhiteSpace(elementQuery) || elementQuery.Length > 512 || timeoutMs is < 1 or > 10000)
                return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "INVALID_WORKER_CONTEXT" });
            var timer = Stopwatch.StartNew();
            var targetHwnd = (IntPtr)hwnd;
            bool StillTarget() => timer.ElapsedMilliseconds < timeoutMs && NativeMethods.IsAuthorizedInteractiveDesktop() &&
                NativeMethods.IsWindow(targetHwnd) && NativeMethods.IsWindowVisible(targetHwnd) && !NativeMethods.IsIconic(targetHwnd) &&
                NativeMethods.GetForegroundWindow() == targetHwnd &&
                NativeMethods.GetWindowThreadProcessId(targetHwnd, out uint pid) != 0 && pid == expectedPid;
            if (!StillTarget() || NativeMethods.IsHungAppWindow(targetHwnd) || !NativeMethods.GetWindowRect(targetHwnd, out var initialRect))
                return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "TARGET_UNAVAILABLE" });
            var root = AutomationElement.FromHandle(targetHwnd);
            if (root == null) return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "AUTOMATION_ELEMENT_NULL" });
            var cond = new PropertyCondition(AutomationElement.NameProperty, elementQuery, PropertyConditionFlags.IgnoreCase);
            var matches = root.FindAll(TreeScope.Descendants, cond);
            if (matches.Count == 0)
                matches = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, elementQuery, PropertyConditionFlags.IgnoreCase));
            if (matches.Count != 1)
                return JsonSerializer.Serialize(new { status = "FAILED", errorCode = matches.Count == 0 ? "ELEMENT_NOT_FOUND" : "AMBIGUOUS_ELEMENT" });
            var target = matches[0];
            bool Eligible()
            {
                if (!StillTarget() || !NativeMethods.GetWindowRect(targetHwnd, out var rect) ||
                    rect.Left != initialRect.Left || rect.Top != initialRect.Top ||
                    rect.Right != initialRect.Right || rect.Bottom != initialRect.Bottom) return false;
                var current = target.Current;
                if (current.ProcessId != expectedPid || current.IsPassword || !current.IsEnabled || current.IsOffscreen) return false;
                var bounds = current.BoundingRectangle;
                if (bounds.IsEmpty || !double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) ||
                    !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0 ||
                    bounds.Left < rect.Left || bounds.Top < rect.Top || bounds.Right > rect.Right || bounds.Bottom > rect.Bottom)
                    return false;
                // A descendant of a password or foreign-process provider is not eligible. Bound the
                // parent walk, verify it reaches the original UIA root, and fail closed if not.
                var walker = TreeWalker.RawViewWalker;
                AutomationElement? node = target;
                for (int depth = 0; depth <= 128 && node != null; depth++)
                {
                    if (!StillTarget()) return false;
                    var info = node.Current;
                    if (info.ProcessId != expectedPid || info.IsPassword) return false;
                    if (Automation.Compare(node, root)) return StillTarget();
                    node = walker.GetParent(node);
                }
                return false;
            }
            if (!Eligible())
                return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "ELEMENT_UNAVAILABLE" });
            if (target.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
            {
                if (!Eligible()) return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "TARGET_CHANGED" });
                invoking = true;
                ((TogglePattern)toggle).Toggle();
                return JsonSerializer.Serialize(new { status = "DISPATCHED", method = "TOGGLE" });
            }
            if (target.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            {
                if (!Eligible()) return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "TARGET_CHANGED" });
                invoking = true;
                ((InvokePattern)invoke).Invoke();
                return JsonSerializer.Serialize(new { status = "DISPATCHED", method = "INVOKE" });
            }
            return JsonSerializer.Serialize(new { status = "FAILED", errorCode = "UNSUPPORTED_ELEMENT_PATTERN" });
        }
        catch (Exception)
        {
            return JsonSerializer.Serialize(new { status = invoking ? "UNKNOWN_OUTCOME" : "FAILED", errorCode = invoking ? "UNKNOWN_OUTCOME" : "UIA_EXCEPTION" });
        }
    }

    public static void RunUiaWorkerProcess(long hwnd, string elementQuery, int timeoutMs)
    {
        // Legacy standalone entry point lacks the caller-validated PID. Fail closed.
        Console.WriteLine(JsonSerializer.Serialize(new { status = "FAILED", errorCode = "WORKER_REQUEST_REQUIRES_CONTEXT" }));
    }

    public void Dispose()
    {
        _uiaPool?.Dispose();
        _dispatcher?.Dispose();
    }
}
