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
/// Finds the real OasisBot main window (title "OasisBot...", large size) and never selects the splash screen.
/// Waits for OasisBot's WinForms main window to finish its initial control creation before embedding
/// it inside the Manager. Reparenting during initialization was associated with Win32Exception 5023;
/// the window is therefore embedded only after its handle and child-control tree remain stable.
/// If readiness checks or SetParent fail, the original styles are restored and the separate-window
/// fallback remains available through Show/Hide Original UI.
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

    // Start the readiness timer only after the main form has at least one child control.
    // Child-window counts can legitimately change while WinForms finishes building its UI,
    // so count changes must not restart the timer once initialization has visibly begun.
    private static readonly TimeSpan MinControlsReadyBeforeEmbed = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EmbedGiveUpAfter = TimeSpan.FromSeconds(30);
    private const int MinChildWindowsBeforeEmbed = 1;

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
                var watcherStartedAt = DateTime.UtcNow;
                IntPtr candidate = IntPtr.Zero;
                var candidateSince = DateTime.MinValue;
                var controlsReadySince = DateTime.MinValue;
                var noWindowWarningLogged = false;

                while (!token.IsCancellationRequested)
                {
                    bool exited;
                    try { exited = process.HasExited; } catch { exited = true; }
                    if (exited)
                        return;

                    var hwnd = FindMainWindow(process.Id);
                    if (hwnd != IntPtr.Zero)
                    {
                        noWindowWarningLogged = false;
                        var children = CountChildWindows(hwnd);
                        if (hwnd != candidate)
                        {
                            candidate = hwnd;
                            candidateSince = DateTime.UtcNow;
                            controlsReadySince = DateTime.MinValue;
                        }

                        if (children >= MinChildWindowsBeforeEmbed)
                        {
                            if (controlsReadySince == DateTime.MinValue)
                                controlsReadySince = DateTime.UtcNow;
                        }
                        else
                        {
                            controlsReadySince = DateTime.MinValue;
                        }

                        var controlsReadyFor = controlsReadySince == DateTime.MinValue
                            ? TimeSpan.Zero
                            : DateTime.UtcNow - controlsReadySince;
                        var stable = controlsReadyFor >= MinControlsReadyBeforeEmbed;
                        var gaveUpWaiting = DateTime.UtcNow - candidateSince >= EmbedGiveUpAfter;

                        if (stable || gaveUpWaiting)
                        {
                            var finished = await _dispatcher.InvokeAsync(() =>
                            {
                                if (token.IsCancellationRequested || _disposed)
                                    return true;

                                if (stable)
                                    return EmbedWindow(hwnd);

                                UseSeparateWindowFallback(hwnd, $"The OasisBot window/control tree did not reach a safe embedding state within {EmbedGiveUpAfter.TotalSeconds:0} seconds (last child count: {children}); keeping it separate.");
                                return true;
                            });
                            if (finished)
                                return;
                        }
                    }
                    else
                    {
                        candidate = IntPtr.Zero;
                        candidateSince = DateTime.MinValue;
                        controlsReadySince = DateTime.MinValue;
                        if (!noWindowWarningLogged && DateTime.UtcNow - watcherStartedAt >= EmbedGiveUpAfter)
                        {
                            noWindowWarningLogged = true;
                            _log?.Invoke("Could not find OasisBot's visible main window yet; continuing to watch without changing the bot window.");
                        }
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
            // The HWND is already visible; the WPF host controls whether it is shown.
            // Avoid another cross-process ShowWindow/WM_SHOWWINDOW round-trip into the
            // bot's WinForms WndProc after reparenting.
            _wpfHost.Visibility = Visibility.Visible;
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
            // Collapse the hosting surface instead of sending WM_SHOWWINDOW to the
            // external WinForms form. Its native visibility is preserved for restore.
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

    private bool EmbedWindow(IntPtr hwnd)
    {
        // Re-validate right before touching the window: it may have been closed,
        // hidden or already reparented since the watcher last saw it. Return false
        // so the watcher can find/retry if the HWND changed during the dispatcher hop.
        if (!Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd) || Win32.GetParent(hwnd) != IntPtr.Zero)
            return false;

        _botHwnd = hwnd;
        var panelHandle = _panel.Handle;
        var style = Win32.GetWindowLong(hwnd, Win32.GWL_STYLE);
        _originalStyle = style;
        _hasOriginalStyle = true;

        var newStyle = (style & ~(Win32.WS_POPUP | Win32.WS_CAPTION | Win32.WS_THICKFRAME | Win32.WS_MINIMIZEBOX |
                                   Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU | Win32.WS_BORDER | Win32.WS_DLGFRAME))
                       | Win32.WS_CHILD | Win32.WS_CLIPSIBLINGS | Win32.WS_CLIPCHILDREN;

        // Order matters: reparent first, then switch to the child style. Changing the
        // style to WS_CHILD while the window is still top-level leaves it without a
        // parent, which can crash WinForms control creation inside OasisBot
        // (Win32Exception 5023). SetParent first keeps the window in a valid state.
        Win32.SetParent(hwnd, panelHandle);
        var ok = Win32.GetParent(hwnd) == panelHandle;
        if (ok)
            ok = Win32.SetWindowLong(hwnd, Win32.GWL_STYLE, newStyle);
        if (ok)
        {
            Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, Math.Max(1, _panel.ClientSize.Width), Math.Max(1, _panel.ClientSize.Height),
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
            ok = Win32.GetParent(hwnd) == panelHandle;
        }

        if (!ok)
        {
            UseSeparateWindowFallback(hwnd, "Embedding was rejected; restored the original window style and kept OasisBot in a separate window.");
            return true;
        }

        _embedded = true;
        _fallback = false;
        Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, Math.Max(1, _panel.ClientSize.Width), Math.Max(1, _panel.ClientSize.Height),
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
        // The window was already visible when selected. Keep that state; explicitly
        // calling ShowWindow here can send WM_SHOWWINDOW through OasisBot's WinForms
        // WndProc while its controls are still settling.
        _wpfHost.Visibility = _userHidden ? Visibility.Collapsed : Visibility.Visible;
        ResizeEmbedded();
        _log?.Invoke("embedded the real OasisBot main window inside the Manager.");
        RaiseStateChanged();
        return true;
    }

    private void UseSeparateWindowFallback(IntPtr hwnd, string reason)
    {
        if (!Win32.IsWindow(hwnd))
            return;

        // This path is used before reparenting or after it was rejected. Restore the
        // original top-level styles when available and leave the process untouched.
        if (_hasOriginalStyle)
        {
            Win32.SetParent(hwnd, IntPtr.Zero);
            Win32.SetWindowLong(hwnd, Win32.GWL_STYLE, _originalStyle);
            Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
        }

        _botHwnd = hwnd;
        _embedded = false;
        _fallback = true;
        _hasOriginalStyle = false;
        Win32.ShowWindow(hwnd, Win32.SW_MINIMIZE);
        _log?.Invoke(reason + " Use Show Original UI to work with the separate window.");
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

    private static int CountChildWindows(IntPtr hwnd)
    {
        var count = 0;
        try
        {
            Win32.EnumChildWindows(hwnd, (_, _) =>
            {
                count++;
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Best-effort: a failed enumeration just means "not ready yet".
        }
        return count;
    }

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
