using System.Windows;
using HearingAids.Windows.ViewModels;

namespace HearingAids.Windows;

public partial class App : System.Windows.Application
{
    private MainViewModel? _viewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.ProcessExit += (_, _) => _viewModel?.EnsureSpeakersRestoredOnExit();
        DispatcherUnhandledException += (_, _) => _viewModel?.EnsureSpeakersRestoredOnExit();

        _viewModel = new MainViewModel();
        var window = new MainWindow(_viewModel);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _viewModel?.EnsureSpeakersRestoredOnExit();
        base.OnExit(e);
    }
}
