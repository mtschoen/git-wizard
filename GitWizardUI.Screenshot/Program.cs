using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace GitWizardUI.Screenshot;

static class Program
{
    static int Main(string[] args) => Run(args, Thread.Sleep, null,
        window => window.CaptureRenderedFrame(), (bitmap, path) => bitmap.Save(path));

    internal static int Run(string[] args, Action<int> sleep,
        Func<Window?>? getWindow, Func<Window, Bitmap?> captureFrame, Action<Bitmap, string> saveFrame)
    {
        try
        {
            var options = ScreenshotOptions.Parse(args);
            var steps = options.StepsPath == null ? null : ScreenshotSteps.Load(options.StepsPath);
            var window = getWindow == null ? CreateWindow(args) : getWindow();

            if (window == null)
            {
                Console.Error.WriteLine("ERROR: MainWindow is null");
                return 1;
            }

            window.Show();

            // Headless Avalonia has no running main loop here: pump the UI thread by hand so layout,
            // bindings and the first render settle before the frame is captured.
            for (var pump = 0; pump < 60; pump++)
            {
                Dispatcher.UIThread.RunJobs();
                sleep(100);
            }

            // The output path still defaults to the file the docs reference.
            var screenshotPath = Path.GetFullPath(options.OutputPath);
            var screenshotDir = Path.GetDirectoryName(screenshotPath);
            if (!string.IsNullOrEmpty(screenshotDir) && !Directory.Exists(screenshotDir))
            {
                Directory.CreateDirectory(screenshotDir);
            }

            // Trigger rendering and capture the rendered frame
            using var bitmap = captureFrame(window);

            if (bitmap == null)
            {
                Console.Error.WriteLine("ERROR: CaptureRenderedFrame returned null");
                return 1;
            }

            // The previous hand-rolled SKBitmap copy freed its pixel buffer before encoding (a crash);
            // WriteableBitmap.Save encodes the PNG itself.
            saveFrame(bitmap, screenshotPath);

            var fileInfo = new FileInfo(screenshotPath);
            Console.WriteLine($"Screenshot captured: {screenshotPath} ({fileInfo.Length / 1024} KB)");

            if (steps != null)
            {
                var stem = Path.ChangeExtension(screenshotPath, null);
                ScreenshotSteps.Run(window, steps, () => Settle(sleep), name =>
                {
                    Dispatcher.UIThread.RunJobs();
                    using var frame = captureFrame(window)
                        ?? throw new InvalidOperationException($"CaptureRenderedFrame returned null for '{name}'.");
                    var path = $"{stem}-{name}.png";
                    saveFrame(frame, path);
                    Console.WriteLine($"Step frame captured: {path} ({new FileInfo(path).Length} bytes)");
                });
            }

            window.Close();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 2;
        }
    }

    static Window? CreateWindow(string[] args)
    {
        // SetupWithClassicDesktopLifetime initializes the application without running the
        // blocking main loop (StartWithClassicDesktopLifetime never returns until shutdown).
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithClassicDesktopLifetime(args);

        var app = Application.Current as App;
        var lifetime = app?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        return lifetime?.MainWindow;
    }

    static void Settle(Action<int> sleep)
    {
        // Match the bounded trial pump window, including time for the search debounce.
        for (var pump = 0; pump < 15; pump++)
        {
            Dispatcher.UIThread.RunJobs();
            sleep(100);
        }
    }
}
