using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ComPortBuddy.Models;
using ComPortBuddy.Services;

namespace ComPortBuddy.Views;

public partial class SerialMonitorWindow : Window
{
    private const int MaxConsoleChars = 120_000;
    private const int MaxPendingChars = 4_000_000;

    private static readonly int[] StandardBaudRates =
    [
        9600, 19200, 38400, 57600, 74880, 115200, 230400, 460800, 921600, 1000000, 2000000
    ];

    private static readonly string[] UploaderProcessNames =
    [
        "esptool", "avrdude", "bossac", "stm32_programmer_cli", "openocd", "picotool", "dfu-util"
    ];

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiEscapeRegex();

    private readonly string _portName;
    private readonly string _deviceKey;
    private readonly SerialPortSession _session;
    private readonly Action<string, int> _onBaudRateChanged;
    private readonly Action _onSessionStateChanged;

    private readonly ConcurrentQueue<string> _incomingChunks = new();
    private long _pendingChars;
    private int _droppedPendingData;
    private readonly DispatcherTimer _uiFlushTimer;
    private readonly DispatcherTimer _watchdogTimer;
    private readonly List<string> _sendHistory = new();
    private int _historyIndex = -1;

    // Keep Open by default: yielding on unfocus reopens the port on every refocus, which can reset DTR-reset boards
    private bool _yieldOnUnfocus;
    private bool _manuallyPaused;
    private bool _yieldedForUploader;
    private bool _showTimestamps;
    private bool _autoScroll = true;
    private bool _dtrEnabled;
    private bool _rtsEnabled;
    private bool _atLineStart = true;
    private bool _suppressBaudSelectionEvent;
    private long _totalCharsReceived;
    private int _selectedBaudRate;

    public string PortName => _portName;

    public SerialMonitorWindow(
        ComPortInfo portInfo,
        int initialBaudRate,
        Action<string, int> onBaudRateChanged,
        Action onSessionStateChanged)
    {
        InitializeComponent();

        _portName = portInfo.PortName;
        _deviceKey = portInfo.DeviceKey;
        _selectedBaudRate = initialBaudRate > 0 ? initialBaudRate : 115200;
        _onBaudRateChanged = onBaudRateChanged;
        _onSessionStateChanged = onSessionStateChanged;

        Icon = TrayService.CreateWpfWindowIcon();
        Title = $"{_portName} — {portInfo.PrimaryTitle} (ComPort Buddy)";
        PortHeaderBadgeText.Text = _portName;
        DeviceTitleHeaderText.Text = portInfo.PrimaryTitle;

        // Native USB CDC microcontrollers (ESP32-S3/C3, RP2040, Arduino, Teensy, Adafruit) require DTR=1 to transmit CDC serial.
        // Traditional UART bridges (CP210x, CH340, CH9102, FTDI) work passively with DTR=0, RTS=0 without resetting the MCU.
        _dtrEnabled = IsNativeUsbCdcVid(portInfo.VidPid);
        _rtsEnabled = false;

        _session = new SerialPortSession(_portName);
        _session.DataReceived += OnSerialDataReceived;
        _session.DisconnectedOnError += msg => Dispatcher.InvokeAsync(() => HandleUnexpectedDisconnect(msg));

        PopulateBaudCombo();
        RefreshToolbarButtonStyles();

        // Batch UI text appends at 25 FPS so high-speed 921600 baud floods never lag WPF
        _uiFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _uiFlushTimer.Tick += (_, _) => FlushIncomingBufferToUi();

        // Watchdog checks external busy state while yielded, auto-reconnects after unplug/uploader, and detects esptool in Keep-Open mode
        _watchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _watchdogTimer.Tick += (_, _) => RunWatchdogTick();

        SourceInitialized += SerialMonitorWindow_SourceInitialized;
        Loaded += SerialMonitorWindow_Loaded;
        Activated += SerialMonitorWindow_Activated;
        Deactivated += SerialMonitorWindow_Deactivated;
        Closed += SerialMonitorWindow_Closed;
    }

    public void UpdateDeviceTitle(string newTitle)
    {
        DeviceTitleHeaderText.Text = newTitle;
        Title = $"{_portName} — {newTitle} (ComPort Buddy)";
    }

    // Arduino boards whose USB port is an ATmega8U2/16U2 bridge: DTR is wired to the auto-reset circuit,
    // so asserting it on open resets the board (Uno, Mega 2560, Mega ADK, Due programming port).
    // shortcut: known PIDs from Arduino's boards.txt only; add new bridge boards here as they appear.
    private static readonly HashSet<string> ArduinoUsbBridgeVidPids = new(StringComparer.OrdinalIgnoreCase)
    {
        "2341:0001", "2341:0043", "2341:0243", // Uno
        "2341:0010", "2341:0042", "2341:0210", "2341:0242", // Mega 2560
        "2341:003F", "2341:0044", // Mega ADK
        "2341:003D", // Due programming port
    };

    private static bool IsNativeUsbCdcVid(string vidPid)
    {
        if (string.IsNullOrWhiteSpace(vidPid)) return false;
        if (ArduinoUsbBridgeVidPids.Contains(vidPid)) return false;
        return vidPid.StartsWith("303A:", StringComparison.OrdinalIgnoreCase) || // Espressif native USB
               vidPid.StartsWith("2E8A:", StringComparison.OrdinalIgnoreCase) || // Raspberry Pi RP2040/RP2350
               vidPid.StartsWith("2341:", StringComparison.OrdinalIgnoreCase) || // Arduino native USB
               vidPid.StartsWith("239A:", StringComparison.OrdinalIgnoreCase) || // Adafruit native USB
               vidPid.StartsWith("16C0:", StringComparison.OrdinalIgnoreCase) || // Teensy
               vidPid.StartsWith("1915:", StringComparison.OrdinalIgnoreCase);   // Nordic nRF
    }

    private void PopulateBaudCombo()
    {
        _suppressBaudSelectionEvent = true;
        BaudRateCombo.Items.Clear();
        foreach (int b in StandardBaudRates)
        {
            BaudRateCombo.Items.Add(b);
        }

        if (!StandardBaudRates.Contains(_selectedBaudRate))
            BaudRateCombo.Items.Add(_selectedBaudRate);

        BaudRateCombo.SelectedItem = _selectedBaudRate;
        _suppressBaudSelectionEvent = false;
    }

    private void SerialMonitorWindow_SourceInitialized(object? sender, EventArgs e)
    {
        // Enable native Windows 11 DWM rounded corners
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int cornerPref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
        }
    }

    private void SerialMonitorWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _uiFlushTimer.Start();
        _watchdogTimer.Start();
        // Activated can fire before Loaded and open the port already; reopening would toggle DTR and may reset the board
        if (!_session.IsOpen)
        {
            ConnectPort(logBanner: false);
        }
        SendInputBox.Focus();
    }

    private void SerialMonitorWindow_Activated(object? sender, EventArgs e)
    {
        if (_yieldOnUnfocus && !_manuallyPaused && !_session.IsOpen)
        {
            ConnectPort(logBanner: false);
        }
    }

    private void SerialMonitorWindow_Deactivated(object? sender, EventArgs e)
    {
        if (_yieldOnUnfocus && _session.IsOpen)
        {
            YieldPort($"⚡ Port yielded while unfocused — {_portName} is free for Arduino IDE / VS Code / esptool. Click window to resume.");
        }
    }

    private void SerialMonitorWindow_Closed(object? sender, EventArgs e)
    {
        _uiFlushTimer.Stop();
        _watchdogTimer.Stop();
        _session.Dispose();
        _onSessionStateChanged();
    }

    private void ConnectPort(bool logBanner)
    {
        if (_manuallyPaused) return;

        if (_session.TryOpen(_selectedBaudRate, _dtrEnabled, _rtsEnabled, out string? err))
        {
            _yieldedForUploader = false;
            SetStatusBadge("LIVE", $"{_selectedBaudRate} baud", Color.FromRgb(0x34, 0xD3, 0x99));
            YieldInfoBanner.Visibility = Visibility.Collapsed;
            SendButton.IsEnabled = true;

            if (logBanner)
            {
                EnqueueSystemLine($"--- Connected to {_portName} @ {_selectedBaudRate} baud ---");
            }
        }
        else
        {
            SendButton.IsEnabled = false;
            bool isBusy = err?.Contains("in use", StringComparison.OrdinalIgnoreCase) == true;
            if (isBusy)
            {
                SetStatusBadge("BUSY", "External App", Color.FromRgb(0xFB, 0xBF, 0x24));
                ShowBanner($"🔶 {_portName} is currently open in another app. Will auto-connect once it becomes free.");
            }
            else
            {
                SetStatusBadge("OFFLINE", "Waiting", Color.FromRgb(0xF8, 0x71, 0x71));
                ShowBanner($"⚠ {err ?? "Device unavailable."} Waiting for {_portName}…");
            }
        }

        RefreshToolbarButtonStyles();
        _onSessionStateChanged();
    }

    private void YieldPort(string bannerMessage)
    {
        _session.Close();
        FlushIncomingBufferToUi();
        SendButton.IsEnabled = false;
        SetStatusBadge("YIELDED", "Port Free", Color.FromRgb(0x38, 0xBD, 0xF8));
        ShowBanner(bannerMessage);
        RefreshToolbarButtonStyles();
        _onSessionStateChanged();
    }

    private void HandleUnexpectedDisconnect(string message)
    {
        SendButton.IsEnabled = false;
        SetStatusBadge("DISCONNECTED", "Waiting", Color.FromRgb(0xF8, 0x71, 0x71));
        ShowBanner($"⚠ {_portName} disconnected — waiting to auto-reconnect when plugged back in…");
        RefreshToolbarButtonStyles();
        _onSessionStateChanged();
    }

    private void RunWatchdogTick()
    {
        if (_manuallyPaused)
            return;

        // 1. In "Keep Open" mode, automatically yield if a known firmware uploader (esptool, avrdude, bossac...) launches!
        if (!_yieldOnUnfocus)
        {
            bool uploaderRunning = IsFirmwareUploaderRunning();
            if (uploaderRunning && _session.IsOpen)
            {
                _yieldedForUploader = true;
                YieldPort($"⚡ Auto-yielded {_portName} for firmware upload tool — will auto-resume when upload finishes…");
                return;
            }

            if (!uploaderRunning && !_session.IsOpen)
            {
                // Auto-reconnect in Keep-Open mode once uploader finishes or cable is plugged back in!
                if (ComPortScanner.ProbeIsPortBusy(_portName) == false)
                {
                    ConnectPort(logBanner: _yieldedForUploader);
                }
                else if (ComPortScanner.ProbeIsPortBusy(_portName) == true)
                {
                    SetStatusBadge("BUSY", "External App", Color.FromRgb(0xFB, 0xBF, 0x24));
                }
                return;
            }
        }
        else
        {
            // 2. In "Yield on Unfocus" mode:
            // - If window IS active and port isn't open yet (e.g. external app just released it or device re-plugged), auto-connect!
            // - If window is NOT active, reflect live whether another app is currently using the yielded port!
            if (IsActive && !_session.IsOpen)
            {
                if (ComPortScanner.ProbeIsPortBusy(_portName) == false)
                {
                    ConnectPort(logBanner: false);
                }
            }
            else if (!IsActive && !_session.IsOpen)
            {
                bool? busy = ComPortScanner.ProbeIsPortBusy(_portName);
                if (busy == true)
                {
                    SetStatusBadge("EXTERNAL USE", "Port Busy", Color.FromRgb(0xFB, 0xBF, 0x24));
                    ShowBanner($"🔶 External app is actively using {_portName} right now (no conflict!).");
                }
                else if (busy == false)
                {
                    SetStatusBadge("YIELDED", "Port Free", Color.FromRgb(0x38, 0xBD, 0xF8));
                    ShowBanner($"⚡ Port yielded while unfocused — {_portName} is free for Arduino IDE / VS Code / esptool. Click window to resume.");
                }
            }
        }
    }

    private static bool IsFirmwareUploaderRunning()
    {
        foreach (var procName in UploaderProcessNames)
        {
            try
            {
                var procs = Process.GetProcessesByName(procName);
                if (procs.Length > 0)
                {
                    foreach (var p in procs) p.Dispose();
                    return true;
                }
            }
            catch
            {
                // Ignore process enumeration errors
            }
        }

        return false;
    }

    private void OnSerialDataReceived(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _incomingChunks.Enqueue(text);

        // If the UI stalls, drop the oldest data instead of letting the queue grow without limit
        if (Interlocked.Add(ref _pendingChars, text.Length) > MaxPendingChars)
        {
            while (Interlocked.Read(ref _pendingChars) > MaxPendingChars && _incomingChunks.TryDequeue(out var old))
            {
                Interlocked.Add(ref _pendingChars, -old.Length);
            }
            Interlocked.Exchange(ref _droppedPendingData, 1);
        }
    }

    private void EnqueueSystemLine(string line)
    {
        string text = $"{Environment.NewLine}{line}{Environment.NewLine}";
        Interlocked.Add(ref _pendingChars, text.Length);
        _incomingChunks.Enqueue(text);
    }

    private void FlushIncomingBufferToUi()
    {
        if (_incomingChunks.IsEmpty)
            return;

        var rawBuilder = new StringBuilder();
        if (Interlocked.Exchange(ref _droppedPendingData, 0) == 1)
        {
            rawBuilder.Append($"{Environment.NewLine}--- Some output was dropped: the window could not keep up ---{Environment.NewLine}");
        }
        while (_incomingChunks.TryDequeue(out var chunk))
        {
            Interlocked.Add(ref _pendingChars, -chunk.Length);
            rawBuilder.Append(chunk);
        }

        if (rawBuilder.Length == 0)
            return;

        // Normalize lone \r or \r\n cleanly and strip ANSI color codes from ESP-IDF logs
        string cleaned = AnsiEscapeRegex().Replace(rawBuilder.ToString(), string.Empty);
        cleaned = cleaned.Replace("\r\n", "\n").Replace('\r', '\n');

        _totalCharsReceived += cleaned.Length;
        StatsText.Text = FormatByteCount(_totalCharsReceived);

        string toAppend;
        if (_showTimestamps)
        {
            string stamp = $"[{DateTime.Now:HH:mm:ss.fff}] ";
            var stamped = new StringBuilder(cleaned.Length + 64);
            foreach (char c in cleaned)
            {
                if (_atLineStart && c != '\n')
                {
                    stamped.Append(stamp);
                    _atLineStart = false;
                }

                if (c == '\n')
                {
                    stamped.Append(Environment.NewLine);
                    _atLineStart = true;
                }
                else
                {
                    stamped.Append(c);
                }
            }
            toAppend = stamped.ToString();
        }
        else
        {
            _atLineStart = cleaned.EndsWith('\n');
            toAppend = cleaned.Replace("\n", Environment.NewLine);
        }

        ConsoleTextBox.AppendText(toAppend);

        // Trim scrollback buffer if exceeding cap
        if (ConsoleTextBox.Text.Length > MaxConsoleChars)
        {
            string current = ConsoleTextBox.Text;
            int cut = current.Length - (MaxConsoleChars - 20_000);
            int nextNewline = current.IndexOf('\n', cut);
            if (nextNewline > 0 && nextNewline < current.Length - 1)
                cut = nextNewline + 1;
            ConsoleTextBox.Text = current[cut..];
            ConsoleTextBox.CaretIndex = ConsoleTextBox.Text.Length;
        }

        if (_autoScroll)
        {
            ConsoleTextBox.ScrollToEnd();
        }
    }

    private static string FormatByteCount(long count) => count switch
    {
        < 1024 => $"{count} B",
        < 1024 * 1024 => $"{count / 1024.0:F1} KB",
        _ => $"{count / (1024.0 * 1024.0):F2} MB"
    };

    private void SetStatusBadge(string title, string detail, Color accent)
    {
        ConnectionStatusText.Text = string.IsNullOrWhiteSpace(detail) ? title : $"{title} • {detail}";
        ConnectionStatusText.Foreground = new SolidColorBrush(accent);
        ConnectionStatusDot.Fill = new SolidColorBrush(accent);
        ConnectionStatusPill.Background = new SolidColorBrush(Color.FromArgb(0x22, accent.R, accent.G, accent.B));
        ConnectionStatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, accent.R, accent.G, accent.B));
    }

    private void ShowBanner(string text)
    {
        YieldInfoText.Text = text;
        YieldInfoBanner.Visibility = Visibility.Visible;
    }

    private void RefreshToolbarButtonStyles()
    {
        ApplyToggleAppearance(
            YieldModeButton,
            isActive: _yieldOnUnfocus,
            activeColor: Color.FromRgb(0x38, 0xBD, 0xF8),
            label: _yieldOnUnfocus ? "⚡ Yield on Unfocus" : "📌 Keep Open");

        YieldModeButton.ToolTip = _yieldOnUnfocus
            ? "Smart-Yield Active: Automatically frees the COM port whenever you click into another app (click to switch to Keep Open)"
            : "Keep Open Active: Streams in background while you use other apps, auto-yielding only for esptool/avrdude (click to switch to Yield on Unfocus)";

        ApplyToggleAppearance(
            PauseResumeButton,
            isActive: _manuallyPaused,
            activeColor: Color.FromRgb(0xFB, 0xBF, 0x24),
            label: _manuallyPaused ? "▶ Resume" : "⏸ Pause");

        ApplyToggleAppearance(TimestampsButton, _showTimestamps, Color.FromRgb(0x34, 0xD3, 0x99), "🕒 Time");
        ApplyToggleAppearance(AutoScrollButton, _autoScroll, Color.FromRgb(0x34, 0xD3, 0x99), "⬇ Auto-Scroll");
        ApplyToggleAppearance(DtrButton, _dtrEnabled, Color.FromRgb(0xA7, 0x8B, 0xFA), "DTR");
        ApplyToggleAppearance(RtsButton, _rtsEnabled, Color.FromRgb(0xA7, 0x8B, 0xFA), "RTS");
        ApplyToggleAppearance(PinTopmostButton, Topmost, Color.FromRgb(0x38, 0xBD, 0xF8), "📌");
    }

    private static void ApplyToggleAppearance(Button btn, bool isActive, Color activeColor, string label)
    {
        btn.Content = label;
        if (isActive)
        {
            btn.Foreground = new SolidColorBrush(activeColor);
            btn.Background = new SolidColorBrush(Color.FromArgb(0x24, activeColor.R, activeColor.G, activeColor.B));
            btn.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, activeColor.R, activeColor.G, activeColor.B));
        }
        else
        {
            btn.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            btn.Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x23, 0x33));
            btn.BorderBrush = new SolidColorBrush(Color.FromArgb(0x2A, 0x94, 0xA3, 0xB8));
        }
    }

    #region UI Event Handlers

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void PinTopmostButton_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        RefreshToolbarButtonStyles();
    }

    private void MaxRestoreButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void YieldModeButton_Click(object sender, RoutedEventArgs e)
    {
        _yieldOnUnfocus = !_yieldOnUnfocus;
        RefreshToolbarButtonStyles();

        if (!_manuallyPaused && !_session.IsOpen)
        {
            ConnectPort(logBanner: false);
        }
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _manuallyPaused = !_manuallyPaused;
        if (_manuallyPaused)
        {
            _session.Close();
            FlushIncomingBufferToUi();
            SendButton.IsEnabled = false;
            SetStatusBadge("PAUSED", "Port Free", Color.FromRgb(0x94, 0xA3, 0xB8));
            ShowBanner($"⏸ Manually paused — {_portName} is free for other applications.");
            _onSessionStateChanged();
        }
        else
        {
            ConnectPort(logBanner: false);
        }

        RefreshToolbarButtonStyles();
    }

    private void BaudRateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBaudSelectionEvent) return;
        if (BaudRateCombo.SelectedItem is int newBaud && newBaud != _selectedBaudRate)
        {
            _selectedBaudRate = newBaud;
            _onBaudRateChanged(_deviceKey, newBaud);

            if (_session.IsOpen)
            {
                ConnectPort(logBanner: true);
            }
        }
    }

    private void TimestampsButton_Click(object sender, RoutedEventArgs e)
    {
        _showTimestamps = !_showTimestamps;
        RefreshToolbarButtonStyles();
    }

    private void AutoScrollButton_Click(object sender, RoutedEventArgs e)
    {
        _autoScroll = !_autoScroll;
        if (_autoScroll)
            ConsoleTextBox.ScrollToEnd();
        RefreshToolbarButtonStyles();
    }

    private void DtrButton_Click(object sender, RoutedEventArgs e)
    {
        _dtrEnabled = !_dtrEnabled;
        _session.SetDtr(_dtrEnabled);
        RefreshToolbarButtonStyles();
    }

    private void RtsButton_Click(object sender, RoutedEventArgs e)
    {
        _rtsEnabled = !_rtsEnabled;
        _session.SetRts(_rtsEnabled);
        RefreshToolbarButtonStyles();
    }

    private async void ResetBoardButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.IsOpen)
        {
            _manuallyPaused = false;
            ConnectPort(logBanner: false);
        }

        if (_session.IsOpen)
        {
            ResetBoardButton.IsEnabled = false;
            try
            {
                EnqueueSystemLine($"--- Resetting {_portName} ---");
                await _session.PulseResetAsync();
            }
            finally
            {
                ResetBoardButton.IsEnabled = true;
            }
        }
    }

    private void CopyAllButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ConsoleTextBox.Text);
        }
        catch
        {
            // Ignore transient clipboard lock
        }
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        ConsoleTextBox.Clear();
        _totalCharsReceived = 0;
        _atLineStart = true;
        StatsText.Text = "0 B";
    }

    private void SendButton_Click(object sender, RoutedEventArgs e) => SendCurrentInput();

    private void SendInputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendCurrentInput();
        }
        else if (e.Key == Key.Up && _sendHistory.Count > 0)
        {
            e.Handled = true;
            if (_historyIndex < 0)
                _historyIndex = _sendHistory.Count - 1;
            else if (_historyIndex > 0)
                _historyIndex--;

            SendInputBox.Text = _sendHistory[_historyIndex];
            SendInputBox.CaretIndex = SendInputBox.Text.Length;
        }
        else if (e.Key == Key.Down && _sendHistory.Count > 0 && _historyIndex >= 0)
        {
            e.Handled = true;
            _historyIndex++;
            if (_historyIndex >= _sendHistory.Count)
            {
                _historyIndex = -1;
                SendInputBox.Clear();
            }
            else
            {
                SendInputBox.Text = _sendHistory[_historyIndex];
                SendInputBox.CaretIndex = SendInputBox.Text.Length;
            }
        }
    }

    private void SendCurrentInput()
    {
        if (!_session.IsOpen) return;

        string raw = SendInputBox.Text;
        string suffix = ((LineEndingCombo.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "LF" => "\n",
            "CRLF" => "\r\n",
            "CR" => "\r",
            _ => string.Empty
        };

        if (raw.Length == 0 && suffix.Length == 0)
            return;

        if (_session.TryWrite(raw + suffix))
        {
            if (!string.IsNullOrWhiteSpace(raw) &&
                (_sendHistory.Count == 0 || _sendHistory[^1] != raw))
            {
                _sendHistory.Add(raw);
            }
            _historyIndex = -1;
            SendInputBox.Clear();
        }
        else
        {
            EnqueueSystemLine($"--- Send to {_portName} failed or timed out ---");
        }
    }

    #endregion

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
