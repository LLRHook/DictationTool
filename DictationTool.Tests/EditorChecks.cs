using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DictationTool;

internal static class EditorChecks
{
    private const string Sample = """
        # Editorial notes

        Start by listening for repeated ideas. A paragraph can look tidy on the page and still sound too long.

        ## Release notes

        The first preview is 25% smaller. Read the last two sentences twice to check the pace.

        ```text
        build --sample
        ```

        ## Next steps

        Compare the short version with the full draft. Try a second voice before exporting.
        """;

    public static Task RunAsync(string? folder = null)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await InspectAsync(folder); done.TrySetResult(); }
                catch (Exception error) { done.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static void Require(bool condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? code = null)
    {
        if (!condition) throw new InvalidOperationException(code);
    }

    private static async Task InspectAsync(string? folder)
    {
        // Exercise the real controls on a dispatcher without opening a window or playing audio.
        var window = new MainWindow(discoverVoices: folder is not null);
        try
        {
            window.InputBox.Text = "Stale editor draft";
            window.InputBox.Text = Sample;
            await window.PreviewReady;
            Require(window.SectionCombo.Items.Count == 4);
            Require(window.PreviewBox.Text.Contains("listening") && !window.PreviewBox.Text.Contains("Stale"));
            Require(!window.PreviewBox.Text.Contains("build"));
            Require(window.InputBox.IsReadOnly == false && window.PreviewBox.IsReadOnly);
            Require(window.KokoroButton.IsEnabled && !window.StopButton.IsEnabled);
            window.SectionCombo.SelectedIndex = 1;
            window.SectionCombo.SelectedIndex = 2;
            await window.PreviewReady;
            Require(window.PreviewBox.Text.Contains("percent") && !window.PreviewBox.Text.Contains("listening"));
            string expected = window.PreviewBox.Text;
            window.SkipCode.IsChecked = false;
            Require(!window.PlayButton.IsEnabled && !window.SaveButton.IsEnabled);
            await window.PreviewReady;
            Require(window.PreviewBox.Text.Contains("Here is a") && !window.PreviewBox.Text.Contains("sample"));
            window.SkipCode.IsChecked = true;
            await window.PreviewReady;
            await window.VoicesReady;
            Require(window.PreviewBox.Text == expected);
            bool installed = window.VoiceCombo.Items.Count != 0;
            Require(window.PlayButton.IsEnabled == installed && window.SaveButton.IsEnabled == installed);
            var panel = (FrameworkElement)window.Content;
            foreach (var (width, height) in new[] { (1080, 713), (674, 571) })
            {
                window.UpdateLayoutMode(width);
                panel.Measure(new Size(width, height));
                panel.Arrange(new Rect(0, 0, width, height));
                panel.UpdateLayout();
                window.SectionCombo.SelectedIndex = 1;
                await window.PreviewReady;
                window.SectionCombo.SelectedIndex = 2;
                await window.PreviewReady;
                panel.UpdateLayout();
                Require(window.SourcePanel.ActualHeight > 65 && window.PreviewPanel.ActualHeight > 65);
                Require(window.VoiceCombo.ActualWidth > 135);
                Require(Grid.GetColumn(window.PreviewPanel) == (width < 840 ? 0 : 1));
                if (folder is null) continue;
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var context = background.RenderOpen())
                    context.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
                bitmap.Render(background);
                bitmap.Render(panel);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(folder, $"reader-{width}.png"));
                png.Save(file);
            }
            if (folder is not null)
            {
                File.WriteAllText(Path.Combine(folder, "example.md"), Sample);
                Console.WriteLine($"Windows voices {window.VoiceCombo.Items.Count}, installed mode {installed}");
                Benchmark();
            }
            window.InputBox.Text = "";
            await window.PreviewReady;
            Require(window.PreviewBox.Text.Length == 0 && !window.PlayButton.IsEnabled);
            Require(!window.SectionCombo.IsEnabled && window.Hint.Visibility == Visibility.Visible);
        }
        finally { window.Close(); }
    }

    private static void Benchmark()
    {
        string raw = "# Introduction\nA small note.\n# Main\n" + string.Concat(
            Enumerable.Repeat("The API uses 45% of its capacity on 2026-01-02. Another short sentence.\n", 1600));
        var plan = ReviewDocument.Parse(raw, true);
        var preview = plan.Speakable(2);
        var section = raw[(raw.IndexOf("# Main", StringComparison.Ordinal) + 2)..];
        Require(preview == TextNormalizer.Normalize(section));
        const int count = 21;
        double[] cold = new double[count], cached = new double[count];
        for (int i = 0; i < count; i++)
        {
            long tick = Stopwatch.GetTimestamp();
            string rebuilt = TextNormalizer.Normalize(section);
            cold[i] = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            tick = Stopwatch.GetTimestamp();
            string? value = null;
            for (int j = 0; j < 1000; j++) value = plan.Speakable(2);
            cached[i] = Stopwatch.GetElapsedTime(tick).TotalMilliseconds / 1000;
            Require(ReferenceEquals(value, preview) && value == rebuilt);
        }
        Array.Sort(cold);
        Array.Sort(cached);
        Console.WriteLine($"Matched {section.Length} characters for {count} repeats. Normalization only, ms per request.");
        Console.WriteLine($"Median rebuilt {cold[count / 2]:F6}, cached {cached[count / 2]:F6}");
    }
}
