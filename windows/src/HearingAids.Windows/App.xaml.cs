using System.Windows;
using HearingAids.Windows.ViewModels;

namespace HearingAids.Windows;

public partial class App : System.Windows.Application
{
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.ProcessExit += (_, _) => _viewModel?.EnsureSpeakersRestoredOnExit();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => _viewModel?.EnsureSpeakersRestoredOnExit();
        DispatcherUnhandledException += (_, _) => _viewModel?.EnsureSpeakersRestoredOnExit();
        SessionEnding += (_, _) =>
        {
            _mainWindow?.PrepareForSystemShutdown();
            _viewModel?.EnsureSpeakersRestoredOnExit();
        };

        _viewModel = new MainViewModel();
        _mainWindow = new MainWindow(_viewModel);
        MainWindow = _mainWindow;
        _mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.EnsureSpeakersRestoredOnExit();
        base.OnExit(e);
    }
}
