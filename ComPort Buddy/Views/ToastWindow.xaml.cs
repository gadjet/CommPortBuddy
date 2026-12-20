using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ComPortBuddy.Services;

namespace ComPortBuddy.Views;

public partial class ToastWindow : Window
{
    private readonly string _portName;
    private readonly DispatcherTimer _closeTimer;
    private bool _isClosingAnimated;

    public ToastWindow(string portName, string deviceTitle, bool isConnected)
    {
        InitializeComponent();
        _portName = portName;

        PortText.Text = portName;
        DeviceTitleText.Text = deviceTitle;

        if (isConnected)
        {
            EventHeaderText.Text = "🔌 DEVICE PLUGGED IN";
            EventHeaderText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            HintText.Text = $"Click to copy {portName} to clipboard";
        }
        else
        {
            EventHeaderText.Text = "DEVICE DISCONNECTED";
            EventHeaderText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            AccentBorderBrush.Color = Color.FromArgb(0x55, 0xEF, 0x44, 0x44);
            PortBadge.Background = new SolidColorBrush(Color.FromArgb(0x22, 0xEF, 0x44, 0x44));
            PortBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xEF, 0x44, 0x44));
            PortText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            HintText.Text = $"{portName} removed";
        }

        _closeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _closeTimer.Tick += (_, _) => FadeOutAndClose();

        Loaded += ToastWindow_Loaded;
    }

    private void ToastWindow_Loaded(object sender, RoutedEventArgs e)
    {
        DesktopPinHelper.HideFromAltTab(this);

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - ActualWidth - 12;
        Top = workArea.Bottom - ActualHeight - 12;

        Opacity = 0;
        var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fadeIn);
        _closeTimer.Start();
    }

    private void CardBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(_portName);
            HintText.Text = $"✓ Copied {_portName}!";
            HintText.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        }
        catch
        {
            // Clipboard temporarily locked
        }

        _closeTimer.Stop();
        var quickClose = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        quickClose.Tick += (_, _) =>
        {
            quickClose.Stop();
            FadeOutAndClose();
        };
        quickClose.Start();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        FadeOutAndClose();
    }

    private void FadeOutAndClose()
    {
        if (_isClosingAnimated) return;
        _isClosingAnimated = true;
        _closeTimer.Stop();

        var fadeOut = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(220));
        fadeOut.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fadeOut);
    }
}
