using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AdmBw64Player;

public partial class MainWindow : Window {
    public MainWindow() {
        InitializeComponent();

        // The waveforms scroll with playback, so they are redrawn on a timer instead of on property changes
        DispatcherTimer waveformTimer = new() {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        waveformTimer.Tick += (_, _) => {
            if (DataContext is MainViewModel { Loaded: true } viewModel) {
                SourceWaveform.Playhead = OutputWaveform.Playhead = viewModel.Playhead;
                SourceWaveform.InvalidateVisual(); // Audio for a position can arrive after the playhead got there
                OutputWaveform.InvalidateVisual();
            }
        };
        Opened += (_, _) => waveformTimer.Start();
        Closed += (_, _) => waveformTimer.Stop();
    }

    MainViewModel ViewModel => (MainViewModel)DataContext!;

    async void OpenFile(object? sender, RoutedEventArgs e) {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title = "Open an ADM BW64 file",
            AllowMultiple = false,
            FileTypeFilter = [
                new FilePickerFileType("ADM BW64") {
                    Patterns = ["*.wav", "*.bw64", "*.bwf"]
                }
            ]
        });
        if (files.Count == 1) {
            ViewModel.Open(files[0].Path.LocalPath);
        }
    }

    async void OpenOriginal(object? sender, RoutedEventArgs e) {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title = "Open the original mix",
            AllowMultiple = false,
            FileTypeFilter = [
                new FilePickerFileType("Audio") {
                    Patterns = ["*.mp3", "*.m4a", "*.aac", "*.flac", "*.ogg", "*.opus", "*.wav", "*.aif", "*.aiff"]
                },
                FilePickerFileTypes.All
            ]
        });
        if (files.Count == 1) {
            await ViewModel.LoadOriginal(files[0].Path.LocalPath);
        }
    }

    /// <summary>
    /// A dropped WAVE file is the file to play, any other dropped file is the original to compare it with.
    /// </summary>
    async void DropFile(object? sender, DragEventArgs e) {
        string? path = e.DataTransfer.TryGetFiles()?.Select(item => item.Path.LocalPath).FirstOrDefault(File.Exists);
        if (path == null) {
            return;
        }
        if (waveExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) {
            ViewModel.Open(path);
        } else {
            await ViewModel.LoadOriginal(path);
        }
    }

    static readonly string[] waveExtensions = [".wav", ".bw64", ".bwf", ".rf64"];

    void TogglePause(object? sender, RoutedEventArgs e) => ViewModel.TogglePause();
}
