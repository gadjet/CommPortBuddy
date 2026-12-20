using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ComPortBuddy.Models;
using ComPortBuddy.Services;
using ComPortBuddy.Views;

namespace ComPortBuddy;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ComPortInfo> _usbPorts = new();
    private readonly ObservableCollection<ComPortInfo> _otherPorts = new();
    private readonly Dictionary<string, ComPortInfo> _portsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SerialMonitorWindow> _openMonitors = new(StringComparer.OrdinalIgnoreCase);

    private readonly AppSettings _settings;
    private readonly TrayService _trayService;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _debounceScanTimer;
    private readonly DispatcherTimer _followUpScanTimer;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    private List<IntPtr> _deviceNotifyHandles = new();
    private bool _isInitialScan = true;
    private bool _isShuttingDown;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsService.Load();
        Icon = TrayService.CreateWpfWindowIcon();

        UsbPortsItemsControl.ItemsSource = _usbPorts;
        OtherPortsItemsControl.ItemsSource = _otherPorts;

        ApplyLoadedSettingsToUi();

        _trayService = new TrayService(_settings.AlwaysOnTop, _settings.ShowToastNotifications);
        _trayService.ShowOrToggleRequested += RevealWidgetFromTray;
        _trayService.RefreshRequested += () => Dispatcher.InvokeAsync(() => TriggerScanNow());
        _trayService.AlwaysOnTopToggled += enabled => Dispatcher.InvokeAsync(() => SetAlwaysOnTop(enabled));
        _trayService.ToastToggled += enabled => Dispatcher.InvokeAsync(() => SetToastNotifications(enabled));
        _trayService.CopyPortRequested += port => Dispatcher.InvokeAsync(() => CopyPortByName(port));
        _trayService.ExitRequested += () => Dispatcher.InvokeAsync(ExitApplication);

        // Hardware event debounce timer (coalesces rapid WM_DEVICECHANGE bursts)
        _debounceScanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _debounceScanTimer.Tick += async (_, _) =>
        {
            _debounceScanTimer.Stop();
            await RefreshPortsAsync();
        };

        // Follow-up verification scan after driver finishes registering SERIALCOMM key
        _followUpScanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _followUpScanTimer.Tick += async (_, _) =>
        {
            _followUpScanTimer.Stop();
            await RefreshPortsAsync();
        };

        // Periodic lightweight background poll for Busy/Ready status & virtual COM ports
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _pollTimer.Tick += async (_, _) => await RefreshPortsAsync();

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Deactivated += MainWindow_Deactivated;
        Closing += MainWindow_Closing;
    }

    private void ApplyLoadedSettingsToUi()
    {
        Width = _settings.WindowWidth;
        GlassBackgroundBrush.Opacity = _settings.WindowOpacity;

        var workArea = SystemParameters.WorkArea;
        if (_settings.WindowLeft.HasValue && _settings.WindowTop.HasValue &&
            IsPositionOnVirtualScreen(_settings.WindowLeft.Value, _settings.WindowTop.Value))
        {
            Left = _settings.WindowLeft.Value;
            Top = _settings.WindowTop.Value;
        }
        else
        {
            Left = Math.Max(workArea.Left + 16, workArea.Right - Width - 24);
            Top = workArea.Top + 24;
        }

        UpdatePinButtonVisuals();
        UpdateToastButtonVisuals();
        UpdateOtherPortsSectionVisuals();
        SyncMenuCheckmarks();
    }

    private static bool IsPositionOnVirtualScreen(double left, double top)
    {
        double vLeft = SystemParameters.VirtualScreenLeft - 100;
        double vTop = SystemParameters.VirtualScreenTop - 50;
        double vRight = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80;
        double vBottom = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 60;
        return left >= vLeft && left <= vRight && top >= vTop && top <= vBottom;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);

        _deviceNotifyHandles = DesktopPinHelper.RegisterUsbAndComNotifications(this);
        DesktopPinHelper.ApplyDesktopMode(this, _settings.AlwaysOnTop);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        DesktopPinHelper.ApplyDesktopMode(this, _settings.AlwaysOnTop);
        await RefreshPortsAsync();
        _pollTimer.Start();
    }

    private void MainWindow_Deactivated(object? sender, EventArgs e)
    {
        if (!_settings.AlwaysOnTop && IsVisible)
        {
            DesktopPinHelper.SendToDesktopBottom(this);
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isShuttingDown)
        {
            // Hide to tray rather than accidentally terminating when closed via Alt+F4
            e.Cancel = true;
            Hide();
            return;
        }

        _pollTimer.Stop();
        _debounceScanTimer.Stop();
        _followUpScanTimer.Stop();
        DesktopPinHelper.UnregisterNotifications(_deviceNotifyHandles);
        _trayService.Dispose();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (DesktopPinHelper.ShouldIgnoreMinimize(msg, wParam))
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == DesktopPinHelper.WM_DEVICECHANGE)
        {
            int eventType = (int)wParam.ToInt64();
            if (eventType is DesktopPinHelper.DBT_DEVICEARRIVAL
                or DesktopPinHelper.DBT_DEVICEREMOVECOMPLETE
                or DesktopPinHelper.DBT_DEVNODES_CHANGED)
            {
                ScheduleHardwareRescan();
            }
        }

        return IntPtr.Zero;
    }

    private void ScheduleHardwareRescan()
    {
        _debounceScanTimer.Stop();
        _debounceScanTimer.Start();

        _followUpScanTimer.Stop();
        _followUpScanTimer.Start();
    }

    private async void TriggerScanNow()
    {
        await RefreshPortsAsync();
    }

    private async Task RefreshPortsAsync()
    {
        if (!await _scanLock.WaitAsync(0))
            return;

        try
        {
            bool checkBusy = _settings.CheckBusyStatus;
            var scanned = await Task.Run(() => ComPortScanner.ScanActivePorts(checkBusy));

            bool wasInitial = _isInitialScan;
            _isInitialScan = false;

            var seenPortNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in scanned)
            {
                seenPortNames.Add(item.PortName);
                string savedNickname = ResolveNickname(item.DeviceKey, item.VidPid, item.SerialNumber);

                if (_portsByName.TryGetValue(item.PortName, out var existing))
                {
                    existing.FriendlyDescription = item.FriendlyDescription;
                    existing.RawFriendlyName = item.RawFriendlyName;
                    existing.IsMonitoredBySelf = SerialPortSession.IsOpenedByComPortBuddy(item.PortName);
                    existing.IsBusy = item.IsBusy;
                    if (!existing.IsEditingNickname)
                    {
                        existing.Nickname = savedNickname;
                    }
                }
                else
                {
                    var model = new ComPortInfo
                    {
                        PortName = item.PortName,
                        PortNumber = item.PortNumber,
                        DeviceKey = item.DeviceKey,
                        DeviceInstanceId = item.DeviceInstanceId,
                        FriendlyDescription = item.FriendlyDescription,
                        RawFriendlyName = item.RawFriendlyName,
                        VidPid = item.VidPid,
                        SerialNumber = item.SerialNumber,
                        Manufacturer = item.Manufacturer,
                        ServiceName = item.ServiceName,
                        Category = item.Category,
                        Nickname = savedNickname,
                        IsMonitoredBySelf = SerialPortSession.IsOpenedByComPortBuddy(item.PortName),
                        IsBusy = item.IsBusy,
                        IsNewlyConnected = !wasInitial
                    };

                    _portsByName[item.PortName] = model;
                    InsertSorted(model.Category == PortCategory.Usb ? _usbPorts : _otherPorts, model);

                    if (!wasInitial)
                    {
                        ScheduleClearNewHighlight(model);
                        LastEventText.Text = $"+ {model.PortName}";
                        LastEventText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));

                        if (_settings.ShowToastNotifications && model.Category == PortCategory.Usb)
                        {
                            var toast = new ToastWindow(model.PortName, model.PrimaryTitle, isConnected: true);
                            toast.Show();
                        }
                    }
                }
            }

            // Remove disconnected ports
            var removedPorts = _portsByName.Keys
                .Where(p => !seenPortNames.Contains(p))
                .ToList();

            foreach (var portName in removedPorts)
            {
                if (_portsByName.Remove(portName, out var removed))
                {
                    _usbPorts.Remove(removed);
                    _otherPorts.Remove(removed);

                    if (!wasInitial)
                    {
                        LastEventText.Text = $"− {removed.PortName}";
                        LastEventText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));

                        if (_settings.ShowToastNotifications && removed.Category == PortCategory.Usb)
                        {
                            var toast = new ToastWindow(removed.PortName, removed.PrimaryTitle, isConnected: false);
                            toast.Show();
                        }
                    }
                }
            }

            UpdateCountsAndSections();
        }
        finally
        {
            _scanLock.Release();
        }
    }

    private string ResolveNickname(string deviceKey, string vidPid, string? serial)
    {
        if (_settings.Nicknames.TryGetValue(deviceKey, out var direct) && !string.IsNullOrWhiteSpace(direct))
            return direct;

        if (!string.IsNullOrWhiteSpace(vidPid) && !string.IsNullOrWhiteSpace(serial))
        {
            string baseKey = $"USB|{vidPid}|{serial}";
            if (_settings.Nicknames.TryGetValue(baseKey, out var fallback) && !string.IsNullOrWhiteSpace(fallback))
                return fallback;
        }

        return string.Empty;
    }

    private static void InsertSorted(ObservableCollection<ComPortInfo> collection, ComPortInfo item)
    {
        int idx = 0;
        while (idx < collection.Count && collection[idx].PortNumber < item.PortNumber)
            idx++;
        collection.Insert(idx, item);
    }

    private static void ScheduleClearNewHighlight(ComPortInfo port)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(14) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            port.IsNewlyConnected = false;
        };
        timer.Start();
    }

    private void UpdateCountsAndSections()
    {
        int usbCount = _usbPorts.Count;
        UsbCountText.Text = $"{usbCount} USB";
        EmptyUsbStateBorder.Visibility = usbCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (usbCount > 0)
        {
            UsbCountPill.Background = new SolidColorBrush(Color.FromArgb(0x24, 0x10, 0xB9, 0x81));
            UsbCountPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x10, 0xB9, 0x81));
            UsbCountText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            LivePulseDot.Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
        }
        else
        {
            UsbCountPill.Background = new SolidColorBrush(Color.FromArgb(0x22, 0x64, 0x74, 0x8B));
            UsbCountPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0x64, 0x74, 0x8B));
            UsbCountText.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            LivePulseDot.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
        }

        int otherCount = _otherPorts.Count;
        OtherPortsToggleSection.Visibility = otherCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        OtherPortsHeaderText.Text = $"System & Bluetooth Ports ({otherCount})";

        if (otherCount > 0 && !_settings.ShowSystemAndBluetooth)
        {
            var preview = string.Join(", ", _otherPorts.Take(3).Select(p => p.PortName));
            if (otherCount > 3) preview += "…";
            OtherPortsSummaryText.Text = preview;
        }
        else
        {
            OtherPortsSummaryText.Text = string.Empty;
        }

        UpdateOtherPortsSectionVisuals();

        var trayUsbList = _usbPorts
            .Select(p => (p.PortName, p.PrimaryTitle))
            .ToList();
        _trayService.SyncState(_settings.AlwaysOnTop, _settings.ShowToastNotifications, trayUsbList);
    }

    #region Header & Drag Interactions

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.LockPosition)
            return;

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
            SettingsService.Save(_settings);

            if (!_settings.AlwaysOnTop)
            {
                DesktopPinHelper.SendToDesktopBottom(this);
            }
        }
    }

    private void RightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_settings.LockPosition) return;
        double targetWidth = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Width = targetWidth;
    }

    private void RightResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _settings.WindowWidth = Width;
        SettingsService.Save(_settings);
    }

    private void PinModeButton_Click(object sender, RoutedEventArgs e)
    {
        SetAlwaysOnTop(!_settings.AlwaysOnTop);
    }

    private void ToastToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SetToastNotifications(!_settings.ShowToastNotifications);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshPortsAsync();
    }

    private void SettingsGearButton_Click(object sender, RoutedEventArgs e)
    {
        SyncMenuCheckmarks();
        MainSettingsMenu.PlacementTarget = SettingsGearButton;
        MainSettingsMenu.Placement = PlacementMode.Bottom;
        MainSettingsMenu.IsOpen = true;
    }

    private void ToggleOtherPortsButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowSystemAndBluetooth = !_settings.ShowSystemAndBluetooth;
        SettingsService.Save(_settings);
        UpdateCountsAndSections();
        SyncMenuCheckmarks();
    }

    #endregion

    #region Card Actions (Copy & Inline Nickname)

    private void PortCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ComPortInfo port })
        {
            if (port.IsEditingNickname)
                return;

            CopyPortToClipboard(port);
        }
    }

    private void CopyPortByName(string portName)
    {
        if (_portsByName.TryGetValue(portName, out var port))
        {
            CopyPortToClipboard(port);
        }
        else
        {
            try
            {
                Clipboard.SetText(portName);
            }
            catch
            {
                // Ignore transient clipboard lock
            }
        }
    }

    private void CopyPortToClipboard(ComPortInfo port)
    {
        try
        {
            Clipboard.SetText(port.PortName);
            port.IsNewlyConnected = false;
            port.JustCopied = true;
            LastEventText.Text = $"✓ Copied {port.PortName}";
            LastEventText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1300) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                port.JustCopied = false;
            };
            timer.Start();
        }
        catch
        {
            // Ignore transient clipboard lock
        }
    }

    private void EditNicknameButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ComPortInfo port })
        {
            BeginNicknameEdit(port);
        }
    }

    private void OpenMonitorButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: ComPortInfo port })
        {
            OpenSerialMonitor(port);
        }
    }

    private void ContextOpenMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ComPortInfo port })
        {
            OpenSerialMonitor(port);
        }
    }

    private void OpenSerialMonitor(ComPortInfo port)
    {
        port.IsNewlyConnected = false;

        if (_openMonitors.TryGetValue(port.PortName, out var existingWin) && existingWin.IsLoaded)
        {
            if (existingWin.WindowState == WindowState.Minimized)
                existingWin.WindowState = WindowState.Normal;
            existingWin.Activate();
            return;
        }

        int savedBaud = _settings.BaudRates.TryGetValue(port.DeviceKey, out int b) && b > 0 ? b : 115200;

        var monitor = new SerialMonitorWindow(
            port,
            savedBaud,
            onBaudRateChanged: (devKey, newBaud) =>
            {
                _settings.BaudRates[devKey] = newBaud;
                SettingsService.Save(_settings);
            },
            onSessionStateChanged: () =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    if (_portsByName.TryGetValue(port.PortName, out var p))
                    {
                        bool selfOpen = SerialPortSession.IsOpenedByComPortBuddy(p.PortName);
                        p.IsMonitoredBySelf = selfOpen;
                        if (!selfOpen && _settings.CheckBusyStatus && p.Category != PortCategory.Bluetooth)
                        {
                            p.IsBusy = ComPortScanner.ProbeIsPortBusy(p.PortName);
                        }
                    }
                });
            });

        monitor.Closed += (_, _) => _openMonitors.Remove(port.PortName);
        _openMonitors[port.PortName] = monitor;
        monitor.Show();
        monitor.Activate();
    }

    private void BeginNicknameEdit(ComPortInfo port)
    {
        foreach (var p in _portsByName.Values)
            p.IsEditingNickname = false;

        Activate();
        port.IsEditingNickname = true;
    }

    private void InlineEditor_SwallowClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void NicknameTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible)
        {
            if (tb.Tag is ComPortInfo port)
                tb.Text = port.Nickname;

            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                Activate();
                tb.Focus();
                tb.SelectAll();
            });
        }
    }

    private void NicknameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: ComPortInfo port } tb)
            return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitNickname(port, tb.Text);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            port.IsEditingNickname = false;
        }
    }

    private void SaveNicknameButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: ComPortInfo port } btn &&
            VisualTreeHelper.GetParent(btn) is Grid grid)
        {
            var tb = grid.Children.OfType<TextBox>().FirstOrDefault();
            if (tb is not null)
            {
                CommitNickname(port, tb.Text);
            }
        }
    }

    private void CancelNicknameButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: ComPortInfo port })
        {
            port.IsEditingNickname = false;
        }
    }

    private void CommitNickname(ComPortInfo port, string? rawText)
    {
        string cleaned = (rawText ?? string.Empty).Trim();
        port.Nickname = cleaned;
        port.IsEditingNickname = false;

        if (string.IsNullOrEmpty(cleaned))
        {
            _settings.Nicknames.Remove(port.DeviceKey);
        }
        else
        {
            _settings.Nicknames[port.DeviceKey] = cleaned;
        }

        SettingsService.Save(_settings);
        if (_openMonitors.TryGetValue(port.PortName, out var openMonitor))
        {
            openMonitor.UpdateDeviceTitle(port.PrimaryTitle);
        }
        UpdateCountsAndSections();
    }

    private void ContextCopyPort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ComPortInfo port })
            CopyPortToClipboard(port);
    }

    private void ContextCopyDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ComPortInfo port })
        {
            try
            {
                string info = $"{port.PortName} — {port.PrimaryTitle}";
                if (!string.IsNullOrWhiteSpace(port.VidPid))
                    info += $" ({port.VidPid})";
                if (!string.IsNullOrWhiteSpace(port.SerialNumber))
                    info += $" [SN: {port.SerialNumber}]";

                Clipboard.SetText(info);
                LastEventText.Text = $"✓ Copied info";
                LastEventText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            }
            catch
            {
                // Ignore clipboard lock
            }
        }
    }

    private void ContextEditNickname_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ComPortInfo port })
            BeginNicknameEdit(port);
    }

    private void ContextClearNickname_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ComPortInfo port })
            CommitNickname(port, string.Empty);
    }

    #endregion

    #region Settings Menu & Tray Handlers

    private void SetAlwaysOnTop(bool enabled)
    {
        _settings.AlwaysOnTop = enabled;
        SettingsService.Save(_settings);

        DesktopPinHelper.ApplyDesktopMode(this, enabled);
        UpdatePinButtonVisuals();
        SyncMenuCheckmarks();
        UpdateCountsAndSections();
    }

    private void SetToastNotifications(bool enabled)
    {
        _settings.ShowToastNotifications = enabled;
        SettingsService.Save(_settings);

        UpdateToastButtonVisuals();
        SyncMenuCheckmarks();
        UpdateCountsAndSections();
    }

    private void UpdatePinButtonVisuals()
    {
        if (_settings.AlwaysOnTop)
        {
            PinModeButton.Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            PinModeButton.Background = new SolidColorBrush(Color.FromArgb(0x26, 0x38, 0xBD, 0xF8));
            PinModeButton.ToolTip = "Always on Top Active (Click to pin behind windows on Desktop)";
            FooterHintText.Text = "Always on Top  •  Click port to copy";
        }
        else
        {
            PinModeButton.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            PinModeButton.Background = Brushes.Transparent;
            PinModeButton.ToolTip = "Pinned to Desktop (Click to float Always on Top)";
            FooterHintText.Text = _settings.LockPosition
                ? "Desktop Locked  •  Click port to copy"
                : "Pinned to Desktop  •  Click port to copy";
        }
    }

    private void UpdateToastButtonVisuals()
    {
        if (_settings.ShowToastNotifications)
        {
            ToastToggleButton.Content = "🔔";
            ToastToggleButton.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            ToastToggleButton.ToolTip = "Plug/Unplug Toast Alerts: ON (Click to mute)";
        }
        else
        {
            ToastToggleButton.Content = "🔕";
            ToastToggleButton.Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            ToastToggleButton.ToolTip = "Plug/Unplug Toast Alerts: OFF (Click to enable)";
        }
    }

    private void UpdateOtherPortsSectionVisuals()
    {
        if (_settings.ShowSystemAndBluetooth)
        {
            OtherPortsChevron.Text = "▾";
            OtherPortsItemsControl.Visibility = Visibility.Visible;
        }
        else
        {
            OtherPortsChevron.Text = "▸";
            OtherPortsItemsControl.Visibility = Visibility.Collapsed;
        }
    }

    private void SyncMenuCheckmarks()
    {
        MenuAlwaysOnTop.IsChecked = _settings.AlwaysOnTop;
        MenuLockPosition.IsChecked = _settings.LockPosition;
        MenuToastAlerts.IsChecked = _settings.ShowToastNotifications;
        MenuBusyCheck.IsChecked = _settings.CheckBusyStatus;
        MenuShowSystemBt.IsChecked = _settings.ShowSystemAndBluetooth;
        MenuStartWithWindows.IsChecked = SettingsService.IsStartWithWindowsEnabled();
    }

    private void MenuAlwaysOnTop_Click(object sender, RoutedEventArgs e) =>
        SetAlwaysOnTop(MenuAlwaysOnTop.IsChecked);

    private void MenuLockPosition_Click(object sender, RoutedEventArgs e)
    {
        _settings.LockPosition = MenuLockPosition.IsChecked;
        SettingsService.Save(_settings);
        UpdatePinButtonVisuals();
    }

    private void MenuToastAlerts_Click(object sender, RoutedEventArgs e) =>
        SetToastNotifications(MenuToastAlerts.IsChecked);

    private async void MenuBusyCheck_Click(object sender, RoutedEventArgs e)
    {
        _settings.CheckBusyStatus = MenuBusyCheck.IsChecked;
        SettingsService.Save(_settings);
        await RefreshPortsAsync();
    }

    private void MenuShowSystemBt_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowSystemAndBluetooth = MenuShowSystemBt.IsChecked;
        SettingsService.Save(_settings);
        UpdateCountsAndSections();
    }

    private void MenuOpacity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tagStr } &&
            double.TryParse(tagStr, System.Globalization.CultureInfo.InvariantCulture, out double opacity))
        {
            _settings.WindowOpacity = Math.Clamp(opacity, 0.45, 1.0);
            GlassBackgroundBrush.Opacity = _settings.WindowOpacity;
            SettingsService.Save(_settings);
        }
    }

    private void MenuStartWithWindows_Click(object sender, RoutedEventArgs e)
    {
        SettingsService.SetStartWithWindows(MenuStartWithWindows.IsChecked);
        SyncMenuCheckmarks();
    }

    private void MenuOpenDeviceManager_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("devmgmt.msc") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch errors
        }
    }

    private void MenuOpenSettingsFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SettingsService.Save(_settings);
            if (File.Exists(SettingsService.SettingsFilePath))
            {
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{SettingsService.SettingsFilePath}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Ignore shell launch errors
        }
    }

    private void MenuHideToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        ExitApplication();
    }

    public void RevealWidgetFromTray()
    {
        if (!IsVisible)
        {
            Show();
        }

        DesktopPinHelper.ApplyDesktopMode(this, _settings.AlwaysOnTop);
        if (_settings.AlwaysOnTop)
        {
            Activate();
        }
    }

    private void ExitApplication()
    {
        _isShuttingDown = true;
        foreach (var win in _openMonitors.Values.ToList())
        {
            try
            {
                win.Close();
            }
            catch
            {
                // Ignore closing errors
            }
        }
        _openMonitors.Clear();
        Close();
        Application.Current.Shutdown();
    }

    #endregion
}
