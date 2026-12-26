using System.ComponentModel;
using System.Drawing;
using System.Windows;
using HearingAids.Windows.ViewModels;
using WinForms = System.Windows.Forms;

namespace HearingAids.Windows;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly WinForms.NotifyIcon _trayIcon;
    private bool _forceExit;
    private bool _isClosingDisposed;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "Hearing Aids — iPhone USB Wireless Hub",
            Icon = SystemIcons.Application,
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Hearing Aids", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Toggle Mic Mute", null, (_, _) => Dispatcher.Invoke(() => _viewModel.ToggleMicMute()));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit & Restore Speakers", null, (_, _) =>
        {
            _forceExit = true;
            Dispatcher.Invoke(Close);
        });
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
        Closing += OnWindowClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.InitializeAsync();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            ShowInTaskbar = false;
        }
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            ShowInTaskbar = true;
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
    }

    private void OnToggleMicMuteClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ToggleMicMute();
    }

    private void OnRefreshDevicesClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RefreshAudioDevices();
    }

    private async void OnRefreshDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshDiagnosticsAsync();
    }

    public void PrepareForSystemShutdown()
    {
        _forceExit = true;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_forceExit && WindowState == WindowState.Minimized)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (_isClosingDisposed) return;
        _isClosingDisposed = true;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _viewModel.EnsureSpeakersRestoredOnExit();
        try
        {
            _viewModel.DisposeAsync().AsTask().Wait(TimeSpan.FromMilliseconds(1500));
        }
        catch { }
    }
}
