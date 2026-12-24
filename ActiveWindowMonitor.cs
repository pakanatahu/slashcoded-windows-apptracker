using System.Diagnostics;
using Vanara.PInvoke;

namespace Slashcoded.DesktopObserver;

public sealed class ActiveWindowMonitor(ISelectedSessionSource? source = null) : IActiveWindowMonitor
{
    public DesktopWindowSample? TryCapture()
    {
        var hwnd = User32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        User32.GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var path = SafeGetProcessPath(process);
            var captured = DateTimeOffset.Now;
            nint window = hwnd.DangerousGetHandle();
            var selection = source?.Capture(window, pid, captured);
            if (User32.GetForegroundWindow() != hwnd) return null;
            return new DesktopWindowSample(
                ProcessName: process.ProcessName,
                ProcessPath: path,
                CapturedAt: captured, Window: window, ProcessId: pid, Selection: selection);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? SafeGetProcessPath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }
}

public interface ISelectedSessionSource
{
    SelectedSession? Capture(nint window, uint processId, DateTimeOffset capturedAt);
}

public sealed record SelectedSession(nint Window, uint ProcessId, long SelectionId,
    DateTimeOffset CapturedAt, string Repository);

public record DesktopWindowSample(string ProcessName, string? ProcessPath, DateTimeOffset CapturedAt,
    nint Window = 0, uint ProcessId = 0, SelectedSession? Selection = null)
{
    internal SelectedSession? Binding
    {
        get
        {
            if (Window == 0 || ProcessId == 0 || Selection is not { SelectionId: > 0 } s ||
                s.Window != Window || s.ProcessId != ProcessId || s.CapturedAt != CapturedAt ||
                s.Repository is not { Length: > 0 and <= 256 }) return null;

            var parts = s.Repository.Split('/');
            if (parts.Length < 3 || !parts[0].Contains('.') || parts[0].Split('.').Any(p => p.Length == 0)
                || parts.Any(p => p is "" or "." or ".." || p.Any(c =>
                    !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_'))))
                return null;
            return s;
        }
    }
}
