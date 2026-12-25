using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace FastDesktopManualGestureFixture;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "--ack-visible-demo" ||
            !Regex.IsMatch(args[1], "^FastDesktop_Gestures_[0-9a-f]{32}$") ||
            args[2] != "--state" || !Path.IsPathFullyQualified(args[3])) return 2;
        var path = Path.GetFullPath(args[3]);
        var dir = Path.GetDirectoryName(path);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (dir == null || !dir.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(dir).StartsWith("fast-desktop-gestures-", StringComparison.Ordinal) ||
            Path.GetFileName(path) != "state.json" || File.Exists(path) || !Directory.Exists(dir)) return 2;
        ApplicationConfiguration.Initialize();
        Application.Run(new Fixture(args[1], path));
        return 0;
    }
}

sealed class GestureSurface : Panel
{
    public int Downs, Ups, HeldMoves, WheelDelta, WheelEvents, HorizontalDelta, HorizontalEvents;
    public GestureSurface()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        BackColor = Color.LightBlue;
        BorderStyle = BorderStyle.FixedSingle;
        MouseDown += (_, _) => { Downs++; Focus(); };
        MouseUp += (_, _) => Ups++;
        MouseMove += (_, e) => { if (e.Button != MouseButtons.None) HeldMoves++; };
        MouseWheel += (_, e) => { WheelDelta += e.Delta; WheelEvents++; };
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x020e)
        {
            HorizontalDelta += unchecked((short)((m.WParam.ToInt64() >> 16) & 0xffff));
            HorizontalEvents++;
        }
        base.WndProc(ref m);
    }
}

sealed class Fixture : Form
{
    private readonly string statePath;
    private readonly Button button;
    private readonly TextBox edit;
    private readonly GestureSurface surface;
    private readonly System.Windows.Forms.Timer tick;
    private int clicks;
    private bool ready, didMinimize;
    public Fixture(string title, string path)
    {
        statePath = path;
        Text = title;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        ClientSize = new Size(840, 540);
        button = new Button { Text = "QA action", Name = "QaAction", AccessibleName = "QA action",
            Location = new Point(24, 20), Size = new Size(160, 48) };
        edit = new TextBox { Name = "FixtureEdit", AccessibleName = "Fixture edit",
            Location = new Point(24, 82), Width = 780 };
        surface = new GestureSurface { Name = "FixtureGestureSurface", AccessibleName = "Fixture gesture surface",
            Location = new Point(24, 128), Size = new Size(780, 370) };
        Controls.AddRange(new Control[] { button, edit, surface });
        button.Click += (_, _) => clicks++;
        tick = new System.Windows.Forms.Timer { Interval = 50 };
        tick.Tick += (_, _) =>
        {
            if (!didMinimize && File.Exists(Path.Combine(Path.GetDirectoryName(statePath)!, "minimize.signal")))
            { didMinimize = true; WindowState = FormWindowState.Minimized; }
            WriteState();
        };
        Shown += (_, _) => { Activate(); ready = true; WriteState(); tick.Start(); };
        FormClosed += (_, _) => tick.Dispose();
    }
    private static object Center(Control c)
    {
        var p = c.PointToScreen(new Point(c.Width/2, c.Height/2));
        return new { x = p.X, y = p.Y };
    }
    private void WriteState()
    {
        if (!ready || IsDisposed) return;
        var rect = surface.RectangleToScreen(surface.ClientRectangle);
        var data = new
        {
            title = Text, pid = Environment.ProcessId, hwnd = Handle.ToInt64(), ready,
            clicks, text = edit.Text, editFocused = edit.Focused, surfaceFocused = surface.Focused,
            minimized = WindowState == FormWindowState.Minimized, minimizeRequested = didMinimize,
            downs = surface.Downs, ups = surface.Ups, heldMoves = surface.HeldMoves,
            wheelDelta = surface.WheelDelta, wheelEvents = surface.WheelEvents,
            horizontalDelta = surface.HorizontalDelta, horizontalEvents = surface.HorizontalEvents,
            buttonCenter = Center(button), editCenter = Center(edit),
            panel = new { x = rect.X, y = rect.Y, width = rect.Width, height = rect.Height },
        };
        var next = Path.Combine(Path.GetDirectoryName(statePath)!, "state-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(next, JsonSerializer.Serialize(data));
            File.Move(next, statePath, overwrite:true);
        }
        catch (IOException) { }
        finally { if (File.Exists(next)) File.Delete(next); }
    }
}
