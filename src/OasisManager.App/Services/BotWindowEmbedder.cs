using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Forms.Integration;
using WinForms = System.Windows.Forms;

namespace OasisManager.App.Services;

/// <summary>
/// Embeds the real OasisBot main window inside a WindowsFormsHost using Win32 SetParent.
/// Waits for the real main window (title "OasisBot...", large size) and never embeds the splash screen.
/// If SetParent or the style change fails, the original style is restored and the window is minimized;
/// the Manager then offers Show/Hide Original UI for the separate window.
/// </summary>
public sealed class BotWindowEmbedder : IDisposable
{
    private readonly WindowsFormsHost _wpfHost;
    private readonly WinForms.Panel _panel;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _lifetimeCts = new();

    private CancellationTokenSource _attachCts;
    private Process _process;
    private IntPtr _botHwnd = IntPtr.Zero;
    private int _originalStyle;
    private bool _hasOriginalStyle;
    private bool _embedded;
    private bool _fallback;
    private bool _userHidden;
    private bool _disposed;

    public event Action StateChanged;

    public bool IsEmbedded => _embedded;
    public bool IsFallback => _fallback;
    public bool IsHidden => _embedded ? _userHidden : _fallback && _userHidden;
    public bool HasWindow => _botHwnd != IntPtr.Zero || _fallback;
    public bool IsHostVisible => _embedded && !_userHidden;
    public IntPtr BotWindowHandle => _botHwnd;

    public BotWindowEmbedder(WindowsFormsHost wpfHost, Action<string> log)
    {
        _wpfHost = wpfHost ?? throw new ArgumentNullException(nameof(wpfHost));
        _log = log;
        _dispatcher = wpfHost.Dispatcher;
        _panel = new WinForms.Panel { BackColor = System.Drawing.Color.FromArgb(15, 17, 21) };
        _panel.Resize += (_, _) => ResizeEmbedded();
        _wpfHost.Child = _panel;
        _wpfHost.Visibility = Visibility.Collapsed;
        _wpfHost.SizeChanged += (_, _) => ResizeEmbedded();
    }

    /// <summary>Starts looking for the main window of a freshly launched OasisBot process. Call on the UI thread.</summary>
    public void Attach(Process process)
    {
        if (_disposed || process == null)
            return;

        DetachInternal(raise: false);
        _process = process;
        _userHidden = false;
        _attachCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var token = _attachCts.Token;
        RaiseStateChanged();

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool exited;
                    try { exited = process.HasExited; } catch { exited = true; }
                    if (exited)
                        return;

                    var hwnd = FindMainWindow(process.Id);
                    if (hwnd != IntPtr.Zero)
                    {
                        await _dispatcher.InvokeAsync(() =>
                        {
                            if (!token.IsCancellationRequested && !_disposed)
                                EmbedWindow(hwnd);
                        });
                        return;
                    }

                    await Task.Delay(350, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // detached or Manager closing
            }
            catch (Exception ex)
            {
                _log?.Invoke("embedding watcher stopped: " + ex.GetType().Name + ": " + ex.Message);
            }
        });
    }

    /// <summary>Shows the original UI: embedded host becomes visible, or the separate window is restored.</summary>
    public void ShowOriginal()
    {
        if (_disposed)
            return;
        _userHidden = false;
        if (_embedded && IsWindowAlive())
        {
            _wpfHost.Visibility = Visibility.Visible;
            Win32.ShowWindow(_botHwnd, Win32.SW_SHOW);
            ResizeEmbedded();
        }
        else if (_fallback && IsWindowAlive())
        {
            Win32.ShowWindow(_botHwnd, Win32.SW_RESTORE);
            Win32.SetForegroundWindow(_botHwnd);
        }

        RaiseStateChanged();
    }

    /// <summary>Hides the original UI without closing the bot.</summary>
    public void HideOriginal()
    {
        if (_disposed)
            return;
        _userHidden = true;
        if (_embedded)
        {
            if (IsWindowAlive())
                Win32.ShowWindow(_botHwnd, Win32.SW_HIDE);
            _wpfHost.Visibility = Visibility.Collapsed;
        }
        else if (_fallback && IsWindowAlive())
        {
            Win32.ShowWindow(_botHwnd, Win32.SW_HIDE);
        }

        RaiseStateChanged();
    }

    /// <summary>Asks the bot's main window to close gracefully (WM_CLOSE). Returns false when no window is known yet.</summary>
    public bool RequestClose()
    {
        if (IsWindowAlive())
            return Win32.PostMessage(_botHwnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        return false;
    }

    /// <summary>Detaches from the current bot window and restores its original style if it is still alive.</summary>
    public void Detach()
    {
        DetachInternal(raise: true);
    }

    private void DetachInternal(bool raise)
    {
        try { _attachCts?.Cancel(); } catch { /* ignore */ }
        try { _attachCts?.Dispose(); } catch { /* ignore */ }
        _attachCts = null;
        _process = null;

        if (_botHwnd != IntPtr.Zero && Win32.IsWindow(_botHwnd))
        {
            if (_embedded)
            {
                Win32.SetParent(_botHwnd, IntPtr.Zero);
                if (_hasOriginalStyle)
                {
                    Win32.SetWindowLong(_botHwnd, Win32.GWL_STYLE, _originalStyle);
                    Win32.SetWindowPos(_botHwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
                }
            }
            else if (_fallback && !_userHidden)
            {
                // Leave a still-alive fallback window in a normal visible state when the Manager detaches (only relevant on shutdown).
            }
        }

        _botHwnd = IntPtr.Zero;
        _embedded = false;
        _fallback = false;
        _hasOriginalStyle = false;
        _userHidden = false;
        _originalStyle = 0;
        _wpfHost.Visibility = Visibility.Collapsed;
        if (raise)
            RaiseStateChanged();
    }

    private void EmbedWindow(IntPtr hwnd)
    {
        if (!Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd))
            return;

        _botHwnd = hwnd;
        var panelHandle = _panel.Handle;
        var style = Win32.GetWindowLong(hwnd, Win32.GWL_STYLE);
        _originalStyle = style;
        _hasOriginalStyle = true;

        var newStyle = (style & ~(Win32.WS_POPUP | Win32.WS_CAPTION | Win32.WS_THICKFRAME | Win32.WS_MINIMIZEBOX |
                                   Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU | Win32.WS_BORDER | Win32.WS_DLGFRAME))
                       | Win32.WS_CHILD | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN;

        var ok = Win32.SetWindowLong(hwnd, Win32.GWL_STYLE, newStyle);
        if (ok)
        {
            Win32.SetParent(hwnd, panelHandle);
            if (Win32.GetParent(hwnd) != panelHandle)
                ok = false;
        }

        if (!ok)
        {
            // Restore the original top-level style exactly as it was.
            Win32.SetParent(hwnd, IntPtr.Zero);
            Win32.SetWindowLong(hwnd, Win32.GWL_STYLE, _originalStyle);
            Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
            _embedded = false;
            _fallback = true;
            _hasOriginalStyle = false;
            Win32.ShowWindow(hwnd, Win32.SW_MINIMIZE);
            _log?.Invoke("embedding failed (SetParent/style change was rejected); restored the original window style and minimized the separate OasisBot window.");
            RaiseStateChanged();
            return;
        }

        _embedded = true;
        _fallback = false;
        Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, Math.Max(1, _panel.ClientSize.Width), Math.Max(1, _panel.ClientSize.Height),
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
        _wpfHost.Visibility = _userHidden ? Visibility.Collapsed : Visibility.Visible;
        if (!_userHidden)
            Win32.ShowWindow(hwnd, Win32.SW_SHOW);
        ResizeEmbedded();
        _log?.Invoke("embedded the real OasisBot main window inside the Manager.");
        RaiseStateChanged();
    }

    private void ResizeEmbedded()
    {
        if (_disposed || !_embedded || _botHwnd == IntPtr.Zero)
            return;
        try
        {
            if (!Win32.IsWindow(_botHwnd))
                return;
            var size = _panel.ClientSize;
            if (size.Width <= 0 || size.Height <= 0)
                return;
            Win32.MoveWindow(_botHwnd, 0, 0, size.Width, size.Height, true);
        }
        catch
        {
            // Resizing is best-effort; a later resize event retries.
        }
    }

    private bool IsWindowAlive() => _botHwnd != IntPtr.Zero && Win32.IsWindow(_botHwnd);

    private static IntPtr FindMainWindow(int processId)
    {
        IntPtr found = IntPtr.Zero;
        var title = new StringBuilder(512);
        var className = new StringBuilder(256);

        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd))
                return true;

            Win32.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != (uint)processId)
                return true;

            if (Win32.GetParent(hwnd) != IntPtr.Zero)
                return true;

            title.Clear();
            Win32.GetWindowTextW(hwnd, title, title.Capacity);
            var text = title.ToString();
            if (string.IsNullOrWhiteSpace(text) || text.IndexOf("Splash", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!text.StartsWith("OasisBot", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!Win32.GetWindowRect(hwnd, out var rect))
                return true;
            if (rect.Width < 800 || rect.Height < 550)
                return true;

            className.Clear();
            Win32.GetClassNameW(hwnd, className, className.Capacity);
            var cls = className.ToString();
            if (!cls.StartsWith("WindowsForms", StringComparison.OrdinalIgnoreCase))
                return true;

            found = hwnd;
            return false;
        }, IntPtr.Zero);

        return found;
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { /* ignore */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _lifetimeCts.Cancel(); } catch { /* ignore */ }
        DetachInternal(raise: false);
        try
        {
            _wpfHost.Child = null;
            _panel.Dispose();
        }
        catch
        {
            // ignore
        }
        _lifetimeCts.Dispose();
    }
}
