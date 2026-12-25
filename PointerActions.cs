using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace FastDesktop;

public partial class DesktopController
{
    private static Rectangle ScreenBounds() => new(
        NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
        NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

    private WindowInfo RequireWindow(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("INVALID_TARGET");
        var windows = ListWindows();
        var matches = windows.Where(w => w.Title.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = windows.Where(w => w.ClassName.Equals(target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = windows.Where(w => w.Title.Contains(target, StringComparison.OrdinalIgnoreCase) ||
                                         w.ClassName.Contains(target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) throw new InvalidOperationException("TARGET_NOT_FOUND");
        if (matches.Count != 1) throw new InvalidOperationException("AMBIGUOUS_TARGET");
        return matches[0];
    }

    private WindowInfo RequirePointerWindow(string? target)
    {
        RequireAuthorizedInput();
        var window = target == null
            ? ListWindows().SingleOrDefault(w => (IntPtr)w.Hwnd == NativeMethods.GetForegroundWindow())
               ?? throw new InvalidOperationException("TARGET_NOT_FOREGROUND")
            : RequireWindow(target);
        if (NativeMethods.GetForegroundWindow() != (IntPtr)window.Hwnd)
            throw new InvalidOperationException("TARGET_NOT_FOREGROUND");
        AssertWindowUnchanged(window);
        return window;
    }

    private static void AssertWindowUnchanged(WindowInfo window)
    {
        RequireAuthorizedInput();
        IntPtr hwnd = (IntPtr)window.Hwnd;
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd) ||
            NativeMethods.IsIconic(hwnd) || NativeMethods.GetForegroundWindow() != hwnd)
            throw new InvalidOperationException("TARGET_LOST_FOCUS");
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint currentPid);
        if (currentPid != window.ProcessId || !NativeMethods.GetWindowRect(hwnd, out var rect) ||
            rect.Left != window.X || rect.Top != window.Y ||
            (long)rect.Right - rect.Left != window.Width || (long)rect.Bottom - rect.Top != window.Height)
            throw new InvalidOperationException("TARGET_CHANGED");
        if (window.Width <= 0 || window.Height <= 0)
            throw new InvalidOperationException("TARGET_UNAVAILABLE");
    }

    private static Point ResolvePointer(int x, int y, WindowInfo window, bool relative)
    {
        if (relative)
        {
            if (!new Rectangle(0, 0, window.Width, window.Height).Contains(x, y))
                throw new InvalidOperationException("COORDINATES_OUT_OF_BOUNDS");
            x = checked(x + window.X);
            y = checked(y + window.Y);
        }
        var p = new Point(x, y);
        AssertPointerTarget(window, p);
        return p;
    }

    private static void AssertPointerTarget(WindowInfo window, Point point)
    {
        AssertWindowUnchanged(window);
        if (!ScreenBounds().Contains(point) || !new Rectangle(window.X, window.Y, window.Width, window.Height).Contains(point))
            throw new InvalidOperationException("COORDINATES_OUT_OF_BOUNDS");
        var nativePoint = new NativeMethods.POINT { X = point.X, Y = point.Y };
        var root = NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(nativePoint), 2);
        if (root != (IntPtr)window.Hwnd) throw new InvalidOperationException("TARGET_OCCLUDED");
    }

    private static void SendMouse(Point point, uint flags, int data = 0)
    {
        var bounds = ScreenBounds();
        if (bounds.Width < 2 || bounds.Height < 2 || !bounds.Contains(point))
            throw new InvalidOperationException("DESKTOP_UNAVAILABLE");
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = (int)Math.Round(((long)point.X - bounds.Left) * 65535.0 / (bounds.Width - 1)),
                    dy = (int)Math.Round(((long)point.Y - bounds.Top) * 65535.0 / (bounds.Height - 1)),
                    mouseData = unchecked((uint)data),
                    dwFlags = flags | NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK
                }
            }
        };
        RequireAuthorizedInput();
        if (NativeMethods.AnyKeyboardModifierPressed())
            throw new InvalidOperationException("MODIFIER_ALREADY_PRESSED");
        RequireActionBudget();
        if (NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>()) != 1)
            throw new InvalidOperationException("SENDINPUT_FAILED");
    }

    // Cleanup releases only the button we pressed; never moves the pointer after losing the target.
    private static bool ReleaseMouse(uint up)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion { mi = new NativeMethods.MOUSEINPUT { dwFlags = up } }
        };
        return NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>()) == 1;
    }

    private static bool AnyMouseButtonPressed() =>
        new[] { 1, 2, 4, 5, 6 }.Any(vk => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0);

    public ActionResult Drag(int fromX, int fromY, int toX, int toY, int durationMs = 300,
                             string? target = null, string button = "left", string action = "drag")
    {
        return _dispatcher.Run(() =>
        {
            try
            {
                return DragCore(RequirePointerWindow(target), target != null,
                                fromX, fromY, toX, toY, durationMs, button, action);
            }
            catch (InvalidOperationException ex)
            {
                return new ActionResult(action, "FAILED", ex.Message, "Target rejected before gesture.", 0);
            }
        });
    }

    private ActionResult DragCore(WindowInfo window, bool relative, int fromX, int fromY, int toX, int toY,
                                  int durationMs, string button, string action)
    {
        var timer = Stopwatch.StartNew();
        uint down = button switch
        {
            "left" => NativeMethods.MOUSEEVENTF_LEFTDOWN,
            "right" => NativeMethods.MOUSEEVENTF_RIGHTDOWN,
            "middle" => NativeMethods.MOUSEEVENTF_MIDDLEDOWN,
            _ => 0u
        };
        if (down == 0 || durationMs < 80 || durationMs > 2000)
            return new ActionResult(action, "FAILED", "INVALID_ARGUMENT", "Use left/right/middle and durationMs 80-2000.", timer.Elapsed.TotalMilliseconds);
        if (TimeSpan.FromMilliseconds(durationMs) > ActionRemaining)
            return new ActionResult(action, "NOT_EXECUTED", "QUEUE_TIMEOUT", "Not enough action budget for gesture.", timer.Elapsed.TotalMilliseconds);

        uint up = down << 1;
        bool pressed = false, released = true;
        ActionResult result;
        try
        {
            var start = ResolvePointer(fromX, fromY, window, relative);
            var end = ResolvePointer(toX, toY, window, relative);
            if (AnyMouseButtonPressed()) throw new InvalidOperationException("POINTER_ALREADY_PRESSED");
            AssertPointerTarget(window, start);
            SendMouse(start, down);
            pressed = true;
            var motion = Stopwatch.StartNew();
            int frames = Math.Max(2, durationMs / 8);
            for (int i = 1; i <= frames; i++)
            {
                int wait = (int)((long)durationMs * i / frames - motion.ElapsedMilliseconds);
                if (wait > 0 && ActionCancellationToken.WaitHandle.WaitOne(wait))
                    ThrowIfActionExpired();
                ThrowIfActionExpired();
                double progress = (double)i / frames;
                var current = new Point((int)Math.Round(start.X + ((long)end.X - start.X) * progress),
                                        (int)Math.Round(start.Y + ((long)end.Y - start.Y) * progress));
                // Check the same HWND, process, geometry and visible coordinate on every frame.
                AssertPointerTarget(window, current);
                SendMouse(current, 0);
            }
            result = new ActionResult(action, "DISPATCHED", null, "Pointer gesture dispatched",
                timer.Elapsed.TotalMilliseconds, new { fromX, fromY, toX, toY, durationMs, targetHwnd = window.Hwnd, button });
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or OverflowException or UnauthorizedAccessException)
        {
            result = pressed
                ? new ActionResult(action, "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
                        "Gesture interrupted after mouse down; verify state before retrying.", timer.Elapsed.TotalMilliseconds)
                : new ActionResult(action, "NOT_EXECUTED", ex is OperationCanceledException ? "QUEUE_TIMEOUT" : ex is OverflowException ? "COORDINATES_OUT_OF_BOUNDS" : ex is UnauthorizedAccessException ? "DESKTOP_UNAVAILABLE" : ex.Message,
                        "Gesture rejected before mouse down.", timer.Elapsed.TotalMilliseconds);
        }
        finally
        {
            if (pressed)
            {
                try { released = ReleaseMouse(up); }
                catch { released = false; }
            }
        }
        return released ? result : new ActionResult(action, "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME",
            "Mouse release failed; verify physical button state.", timer.Elapsed.TotalMilliseconds);
    }

    public ActionResult Scroll(int x, int y, int deltaY, int deltaX = 0, string? target = null)
    {
        return _dispatcher.Run(() =>
        {
            var timer = Stopwatch.StartNew();
            if (Math.Abs((long)deltaY) > 12000 || Math.Abs((long)deltaX) > 12000 || (deltaX == 0 && deltaY == 0))
                return new ActionResult("scroll", "FAILED", "INVALID_ARGUMENT", "Use nonzero wheel deltas up to 12000.", timer.Elapsed.TotalMilliseconds);
            bool dispatched = false;
            try
            {
                var window = RequirePointerWindow(target);
                var location = ResolvePointer(x, y, window, target != null);
                if (AnyMouseButtonPressed()) throw new InvalidOperationException("POINTER_ALREADY_PRESSED");
                if (deltaY != 0)
                {
                    AssertPointerTarget(window, location);
                    SendMouse(location, NativeMethods.MOUSEEVENTF_WHEEL, deltaY);
                    dispatched = true;
                }
                if (deltaX != 0)
                {
                    AssertPointerTarget(window, location);
                    SendMouse(location, NativeMethods.MOUSEEVENTF_HWHEEL, deltaX);
                    dispatched = true;
                }
                return new ActionResult("scroll", "DISPATCHED", null, "Mouse wheel dispatched",
                    timer.Elapsed.TotalMilliseconds, new { x, y, deltaY, deltaX, targetHwnd = window.Hwnd });
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or OverflowException or UnauthorizedAccessException)
            {
                return dispatched
                    ? new ActionResult("scroll", "UNKNOWN_OUTCOME", "UNKNOWN_OUTCOME", "Wheel partially dispatched; verify state before retrying.", timer.Elapsed.TotalMilliseconds)
                    : new ActionResult("scroll", "NOT_EXECUTED", ex is OperationCanceledException ? "QUEUE_TIMEOUT" : ex is OverflowException ? "COORDINATES_OUT_OF_BOUNDS" : ex is UnauthorizedAccessException ? "DESKTOP_UNAVAILABLE" : ex.Message,
                        "Scroll rejected before dispatch.", timer.Elapsed.TotalMilliseconds);
            }
        });
    }

    public ActionResult Swipe(string target, string direction, int durationMs = 300, double distance = 0.5)
    {
        if (!new[] { "up", "down", "left", "right" }.Contains(direction) || !double.IsFinite(distance) || distance < 0.1 || distance > 0.8)
            return new ActionResult("swipe", "FAILED", "INVALID_ARGUMENT", "Use up/down/left/right with distance 0.1-0.8.", 0);
        return _dispatcher.Run(() =>
        {
            try
            {
                var window = RequirePointerWindow(target);
                int x = window.Width / 2, y = window.Height / 2;
                int dx = direction is "left" or "right" ? (int)(window.Width * distance / 2) : 0;
                int dy = direction is "up" or "down" ? (int)(window.Height * distance / 2) : 0;
                int sign = direction is "up" or "left" ? -1 : 1;
                return DragCore(window, true, x - sign * dx, y - sign * dy, x + sign * dx, y + sign * dy,
                                durationMs, "left", "swipe");
            }
            catch (InvalidOperationException ex)
            {
                return new ActionResult("swipe", "FAILED", ex.Message, "Swipe rejected before gesture.", 0);
            }
        });
    }
}
