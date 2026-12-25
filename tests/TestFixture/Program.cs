using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace FastDesktopTestFixture;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // Deliberately refuse to run from an ordinary CI/desktop invocation.
        // This flag is an operator assertion, not proof of VM isolation.
        if (Environment.GetEnvironmentVariable("FAST_DESKTOP_GUI_TEST_ISOLATED_VM") != "1"
            || args.Length != 5 || args[0] != "--ack-isolated-desktop"
            || args[1] != "--state" || args[3] != "--title"
            || !Path.IsPathFullyQualified(args[2])
            || !Regex.IsMatch(args[4], @"^FastDesktop_TestFixture_[0-9a-f]{32}$"))
            return 2;

        string state = Path.GetFullPath(args[2]);
        string tempRoot = Path.GetFullPath(Path.GetTempPath());
        // Accept only a new state file under a unique temporary fixture directory.
        if (!state.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(state) != "state.json"
            || File.Exists(state)
            || Path.GetDirectoryName(state) is not string directory
            || !Path.GetFileName(directory).StartsWith("fast-desktop-fixture-", StringComparison.Ordinal)
            || !Directory.Exists(directory))
            return 2;

        try
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm(state, args[4]));
            return 0;
        }
        catch
        {
            // No shared crash file, no local-machine state or path disclosure.
            return 1;
        }
    }
}

public sealed class MainForm : Form
{
    private readonly string _statePath;
    private readonly Button _button;
    private readonly TextBox _text;
    private readonly CheckBox _check;
    private readonly Panel _gesturePanel;
    private int _buttonClicks, _textChanges, _checkboxChanges;
    private int _pointerDowns, _pointerUps, _pointerMoves, _wheel;
    private bool _ready;

    public MainForm(string statePath, string title)
    {
        _statePath = statePath;
        Text = title;
        Width = 640;
        Height = 420;
        StartPosition = FormStartPosition.CenterScreen;
        _button = new Button
        {
            Name = "TestButton", AccessibleName = "FastDesktop fixture button",
            Text = "Fixture button", Location = new Point(20, 20),
            Width = 180, Height = 40
        };
        _text = new TextBox
        {
            Name = "TestTextBox", AccessibleName = "FastDesktop fixture text",
            Location = new Point(20, 80), Width = 560
        };
        _check = new CheckBox
        {
            Name = "TestCheckbox", AccessibleName = "FastDesktop fixture checkbox",
            Text = "Fixture checkbox", Location = new Point(20, 125), Width = 200
        };
        _gesturePanel = new Panel
        {
            Name = "GesturePanel", AccessibleName = "FastDesktop fixture gesture panel",
            Location = new Point(20, 170), Width = 560, Height = 160,
            BorderStyle = BorderStyle.FixedSingle, BackColor = Color.LightBlue,
            TabStop = true,
        };
        _button.Click += (_, _) => { _buttonClicks++; WriteState(); };
        _text.TextChanged += (_, _) => { _textChanges++; WriteState(); };
        _check.CheckedChanged += (_, _) => { _checkboxChanges++; WriteState(); };
        _gesturePanel.MouseDown += (_, _) => { _pointerDowns++; _gesturePanel.Focus(); WriteState(); };
        _gesturePanel.MouseUp += (_, _) => { _pointerUps++; WriteState(); };
        _gesturePanel.MouseMove += (_, _) => { _pointerMoves++; WriteState(); };
        _gesturePanel.MouseWheel += (_, e) => { _wheel += e.Delta; WriteState(); };
        Controls.Add(_button);
        Controls.Add(_text);
        Controls.Add(_check);
        Controls.Add(_gesturePanel);
        Shown += (_, _) => { _ready = true; WriteState(); };
        Move += (_, _) => WriteState();
        Resize += (_, _) => WriteState();
    }

    private void WriteState()
    {
        if (!_ready || IsDisposed) return;
        var panel = _gesturePanel.RectangleToScreen(_gesturePanel.ClientRectangle);
        var point = _button.PointToScreen(new Point(_button.Width / 2, _button.Height / 2));
        var state = new
        {
            title = Text,
            pid = Environment.ProcessId,
            hwnd = Handle.ToInt64(),
            ready = true,
            buttonClicks = _buttonClicks,
            textChanges = _textChanges,
            text = _text.Text,
            checkboxChanges = _checkboxChanges,
            isChecked = _check.Checked,
            pointerDowns = _pointerDowns,
            pointerUps = _pointerUps,
            pointerMoves = _pointerMoves,
            wheel = _wheel,
            buttonCenter = new { x = point.X, y = point.Y },
            panel = new { x = panel.X, y = panel.Y, width = panel.Width, height = panel.Height },
            updatedAtUtc = DateTimeOffset.UtcNow,
        };
        // Publish a complete JSON snapshot atomically inside our own temp dir.
        string next = Path.Combine(Path.GetDirectoryName(_statePath)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(next, JsonSerializer.Serialize(state));
            File.Move(next, _statePath, overwrite: true);
        }
        catch (IOException)
        {
            // Readers can briefly hold a handle on Windows. Missing state is a
            // test failure; no fake action success is recorded.
        }
        finally
        {
            if (File.Exists(next)) File.Delete(next);
        }
    }
}
