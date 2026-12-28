using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AdmBw64Player;

public partial class App : Application {
    /// <summary>
    /// Kept referenced for as long as the app runs, a collected registration stops listening.
    /// </summary>
    readonly List<PosixSignalRegistration> terminationSignals = [];

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted() {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) {
            MainViewModel viewModel = new();
            desktop.MainWindow = new MainWindow {
                DataContext = viewModel
            };
            desktop.Exit += (_, _) => viewModel.Dispose();
            // Also when the process is told to terminate from outside, or mpv would be left running
            foreach (PosixSignal signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }) {
                terminationSignals.Add(PosixSignalRegistration.Create(signal, _ => viewModel.Dispose()));
            }

            // A file passed on the command line, or dropped on the app icon, starts playing right away.
            // A second one is the original mix to compare it with.
            if (desktop.Args is [string path, ..] && File.Exists(path)) {
                viewModel.Open(path);
                if (desktop.Args is [_, string original, ..] && File.Exists(original)) {
                    _ = viewModel.LoadOriginal(original);
                }
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
