using System.Diagnostics;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace FastDesktop;

public partial class DesktopController
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle hFile, StringBuilder path, uint capacity, uint flags);

    private static readonly Regex ScreenshotName = new(
        @"^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,119}\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void AssertNoLinkedDirectory(string directory)
    {
        for (DirectoryInfo? current = new DirectoryInfo(directory); current != null; current = current.Parent)
        {
            if (Directory.Exists(current.FullName) &&
                (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("OUTPUT_PATH_DENIED");
        }
    }

    private static (string Directory, string Filename) ResolveCapturePath(string? outputPath)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData)) throw new InvalidOperationException("OUTPUT_PATH_DENIED");
        string directory = Path.GetFullPath(Path.Combine(localAppData, "FastDesktop", "Screenshots"));
        string name = outputPath ?? $"screenshot_{DateTime.UtcNow:yyyyMMdd_HHmmssfff}_{Guid.NewGuid():N}.png";
        if (name.StartsWith(@"\\?\", StringComparison.Ordinal) || name.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException("OUTPUT_PATH_DENIED");
        // Only a single PNG leaf. Existing absolute paths inside the capture directory remain compatible.
        string path = Path.IsPathFullyQualified(name) ? Path.GetFullPath(name) : Path.GetFullPath(Path.Combine(directory, name));
        string filename = Path.GetFileName(path);
        if (!string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase) ||
            !ScreenshotName.IsMatch(filename) ||
            Regex.IsMatch(filename.Split('.')[0], @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            File.Exists(path))
            throw new InvalidOperationException("OUTPUT_PATH_DENIED");
        // Check before and after creation; do not create anything through a linked ancestor.
        AssertNoLinkedDirectory(directory);
        return (directory, path);
    }

    private static bool FilePathMatches(FileStream stream, string expectedPath)
    {
        var sb = new StringBuilder(32768);
        uint length = GetFinalPathNameByHandle(stream.SafeFileHandle, sb, (uint)sb.Capacity, 0);
        if (length == 0 || length >= (uint)sb.Capacity) return false;
        string actual = sb.ToString();
        if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) actual = @"\\" + actual[8..];
        else if (actual.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) actual = actual[4..];
        return string.Equals(actual, expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    public ActionResult Screenshot(string target, string? outputPath = null, int maxWidth = 1280, int maxHeight = 1280)
    {
        return _dispatcher.Run(() =>
        {
            var timer = Stopwatch.StartNew();
            try
            {
                if (string.IsNullOrWhiteSpace(target) || target.Length > 512)
                    return new ActionResult("screenshot", "FAILED", "INVALID_TARGET", "Supply a foreground window name or explicitly request fullscreen.", 0);
                if (maxWidth < 64 || maxWidth > 8192 || maxHeight < 64 || maxHeight > 8192)
                    return new ActionResult("screenshot", "FAILED", "INVALID_ARGUMENT", "Image bounds must be 64-8192.", 0);

                RequireAuthorizedInput();
                var (directory, path) = ResolveCapturePath(outputPath);
                Rectangle bounds = ScreenBounds();
                WindowInfo? window = null;
                if (!target.Equals("fullscreen", StringComparison.OrdinalIgnoreCase))
                {
                    window = RequireWindow(target);
                    if (NativeMethods.IsIconic((IntPtr)window.Hwnd))
                        return new ActionResult("screenshot", "FAILED", "TARGET_MINIMIZED", "Restore the target first.", 0);
                    if (NativeMethods.GetForegroundWindow() != (IntPtr)window.Hwnd)
                        return new ActionResult("screenshot", "FAILED", "TARGET_NOT_FOREGROUND", "Focus the target before visible capture.", 0);
                    AssertWindowUnchanged(window);
                    bounds.Intersect(new Rectangle(window.X, window.Y, window.Width, window.Height));
                }
                // Bound allocations by actual capture size, not only requested output dimensions.
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    return new ActionResult("screenshot", "FAILED", "DESKTOP_UNAVAILABLE", "No visible capture area.", 0);
                if (bounds.Width > 16384 || bounds.Height > 16384 || (long)bounds.Width * bounds.Height > 32_000_000)
                    return new ActionResult("screenshot", "FAILED", "CAPTURE_TOO_LARGE", "Capture area exceeds the local memory budget.", 0);

                RequireAuthorizedInput();
                using var original = new Bitmap(bounds.Width, bounds.Height);
                if (window != null) AssertWindowUnchanged(window);
                using (var graphics = Graphics.FromImage(original))
                    graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                // If focus/geometry changed during capture, discard rather than return pixels of a changed target.
                if (window != null) AssertWindowUnchanged(window);

                double scale = Math.Min(1, Math.Min((double)maxWidth / bounds.Width, (double)maxHeight / bounds.Height));
                int width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
                int height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
                using var resized = new Bitmap(width, height);
                using (var graphics = Graphics.FromImage(resized))
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(original, 0, 0, width, height);
                }
                using var png = new MemoryStream();
                resized.Save(png, ImageFormat.Png);
                RequireAuthorizedInput();
                AssertNoLinkedDirectory(directory);
                Directory.CreateDirectory(directory);
                AssertNoLinkedDirectory(directory);
                // Race-resistant final check: never write image bytes until the open file's final
                // resolved filesystem path exactly equals the sandbox path. CreateNew forbids replacement.
                using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                if (!FilePathMatches(file, path))
                    return new ActionResult("screenshot", "FAILED", "OUTPUT_PATH_DENIED", "Resolved output is outside capture directory.", 0);
                RequireAuthorizedInput();
                png.Position = 0;
                png.CopyTo(file);
                file.Flush();
                return new ActionResult("screenshot", "DISPATCHED", null, "Visible screen pixels captured (overlays may be visible).",
                    timer.Elapsed.TotalMilliseconds, new
                    {
                        path, width, height, screenX = bounds.X, screenY = bounds.Y,
                        screenWidth = bounds.Width, screenHeight = bounds.Height,
                        scaleX = (double)bounds.Width / width, scaleY = (double)bounds.Height / height,
                        captureMethod = "visible-screen", capturedAtUtc = DateTime.UtcNow
                    });
            }
            catch (InvalidOperationException ex)
            {
                return new ActionResult("screenshot", "FAILED", ex.Message, "Capture stopped", timer.Elapsed.TotalMilliseconds);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or ExternalException)
            {
                return new ActionResult("screenshot", "FAILED", "CAPTURE_FAILED",
                    "Capture or output path rejected.", timer.Elapsed.TotalMilliseconds);
            }
        });
    }
}
