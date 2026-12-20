using System.Threading;
using System.Windows;

namespace ComPortBuddy;

public partial class App : Application
{
    private const string MutexName = @"Local\ComPortBuddy_SingleInstance_Mutex";
    private const string ShowEventName = @"Local\ComPortBuddy_ShowWidget_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _ipcCts;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Signal the running instance to reveal/flash its widget, then exit cleanly
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowEventName);
                evt.Set();
            }
            catch
            {
                // Ignore if event isn't ready yet
            }

            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _ipcCts = new CancellationTokenSource();
        StartShowListener(_ipcCts.Token);

        _mainWindow = new MainWindow();
        MainWindow = _mainWindow;
        _mainWindow.Show();
    }

    private void StartShowListener(CancellationToken token)
    {
        Task.Run(() =>
        {
            if (_showEvent is null) return;
            var handles = new WaitHandle[] { _showEvent, token.WaitHandle };

            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    Dispatcher.InvokeAsync(() => _mainWindow?.RevealWidgetFromTray());
                }
                else
                {
                    break;
                }
            }
        }, token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcCts?.Cancel();
        _showEvent?.Dispose();
        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if not owned
            }
            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
