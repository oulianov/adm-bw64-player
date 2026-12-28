// Runs the real player without a window and at volume 0: opens a file, goes through every layout and binaural render
// mode, and saves a picture of the window for each. Checks the whole chain (engine, renderers, window) without a sound.
//   dotnet run --project legacy/tools/UiProbe -c Release -- file.wav output-folder
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using AdmBw64Player;

string file = args[0], outDir = args[1];
AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont().SetupWithoutStarting();
MainViewModel vm = new();
MainWindow window = new() { DataContext = vm };
window.Show();
void Pump(int ms) { DateTime until = DateTime.UtcNow.AddMilliseconds(ms); while (DateTime.UtcNow < until) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); Thread.Sleep(15); } }
void Report(string step) => Console.WriteLine($"{step}: position={vm.PositionText} output=\"{vm.OutputText}\" modes=[{string.Join(", ", vm.RenderModeChoices)}] selected={vm.RenderModeChoice}");
vm.Volume = 0;
vm.Open(file);
Directory.CreateDirectory(outDir);
for (int layout = 1; layout < vm.LayoutChoices.Count; layout++) {
    vm.LayoutChoice = layout;
    for (int mode = 0; mode < (layout == 1 ? vm.RenderModeChoices.Count : 1); mode++) {
        vm.RenderModeChoice = mode;
        Pump(2000);
        string name = vm.LayoutChoices[layout] + (layout == 1 ? " " + vm.RenderModeChoices[mode] : "");
        Report(name);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        window.CaptureRenderedFrame()!.Save(Path.Combine(outDir, name.Replace(' ', '-') + ".png"));
    }
}
vm.Dispose();
