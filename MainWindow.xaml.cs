using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DictationTool;

public partial class MainWindow : Window
{
    private sealed record VoiceChoice(string DisplayName, string Name, KokoroVoice? Kokoro = null);
    private readonly SemaphoreSlim _reviewGate = new(1);
    private KokoroNarrator? _tts;
    private PlaybackSession? _session;
    private ReviewDocument? _document;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _export;
    private CancellationTokenSource? _download;
    private bool LoadingModel => _download is not null;
    private bool _ready, _changingSelection, _closed, _opening, _closeAfterWork;
    private string _spoken = "";
    internal Task PreviewReady { get; private set; } = Task.CompletedTask;
    internal Task VoicesReady { get; private set; } = Task.CompletedTask;
    internal Task KokoroReady { get; private set; } = Task.CompletedTask;

    public MainWindow() : this(discoverVoices: true, loadKokoro: true) { }

    internal MainWindow(bool discoverVoices, bool loadKokoro = false)
    {
        InitializeComponent();
        if (SystemParameters.HighContrast)
        {
            Resources["Paper"] = Resources["Page"] = Resources["Preview"] = SystemColors.WindowBrush;
            Resources["Ink"] = Resources["Muted"] = Resources["Edge"] = SystemColors.WindowTextBrush;
            Resources["Accent"] = SystemColors.HighlightBrush;
            Resources["ActiveText"] = SystemColors.HighlightTextBrush;
        }
        SectionCombo.ItemsSource = new[] { "Whole document" };
        SectionCombo.SelectedIndex = 0;
        _ready = true;
        UpdateLayoutMode(Width);
        DocumentStatus.Text = "Preview stays on this device. Select a Markdown heading to replay a section.";
        UpdateControls();
        if (discoverVoices) VoicesReady = DiscoverVoicesAsync();
        // Kokoro is the main voice. Load it on every start when it is already on this PC.
        if (loadKokoro) KokoroReady = LoadKokoroAsync(download: false);
    }

    private async Task DiscoverVoicesAsync()
    {
        try
        {
            var voices = await Task.Run(WindowsNarrator.Voices);
            if (_closed) return;
            foreach (var name in voices)
                VoiceCombo.Items.Add(new VoiceChoice($"Windows · {name}", name));
            if (VoiceCombo.SelectedIndex < 0 && voices.Length > 0) VoiceCombo.SelectedIndex = 0;
            if (!LoadingModel && _tts is null)
                AudioStatus.Text = voices.Length == 0
                    ? "No Windows voices found. Preview works offline. Kokoro may download about 320 MB."
                    : "Windows voices work offline. Loading Kokoro may download about 320 MB once.";
        }
        catch (Exception)
        {
            if (!_closed && _tts is null && !LoadingModel)
                AudioStatus.Text = "Windows voices are unavailable. Preview works offline. Kokoro may download about 320 MB.";
        }
        if (!_closed) UpdateControls();
    }

    private async void KokoroButton_Click(object sender, RoutedEventArgs e)
    {
        if (KokoroButton.IsEnabled) await LoadKokoroAsync(download: true);
    }

    private async Task LoadKokoroAsync(bool download)
    {
        if (_tts is not null || LoadingModel) return;
        using var cancel = new CancellationTokenSource();
        _download = cancel;
        var progress = new Progress<int>(percent =>
        {
            if (_download == cancel && !cancel.IsCancellationRequested)
                AudioStatus.Text = percent < 100 ? $"Downloading Kokoro · {percent}% · Escape to cancel"
                    : "Verifying the model and loading voices…";
        });
        AudioStatus.Text = download
            ? "Loading Kokoro. First use may download about 320 MB. Preview is still available."
            : "Looking for Kokoro on this PC. Escape to use a Windows voice.";
        UpdateControls();
        try
        {
            string? path = await Task.Run(async () => download
                ? await ModelFile.ResolveAsync(progress, cancel.Token)
                : await ModelFile.FindAsync(cancel.Token));
            cancel.Token.ThrowIfCancellationRequested();
            if (path is null)
            {
                if (!_closed) AudioStatus.Text = "Choose Load Kokoro for the natural voice. It downloads about 320 MB once.";
                return;
            }
            if (!_closed) AudioStatus.Text = "Loading Kokoro. Preview is still available.";
            var (tts, voices) = await Task.Run(() =>
            {
                var model = new KokoroNarrator(path);
                try
                {
                    var available = KokoroNarrator.Voices();
                    if (available.Count == 0) throw new InvalidOperationException("No English voices found.");
                    return (model, available);
                }
                catch { model.Dispose(); throw; }
            });
            if (_closed || cancel.IsCancellationRequested)
            {
                tts.Dispose();
                if (!_closed) AudioStatus.Text = "Model loading cancelled.";
                return;
            }
            _tts = tts;
            int first = VoiceCombo.Items.Count;
            foreach (var voice in voices)
                VoiceCombo.Items.Add(new VoiceChoice($"Kokoro · {FormatVoiceName(voice.Name)}", voice.Name, voice));
            VoiceCombo.SelectedIndex = first;
            KokoroButton.Visibility = Visibility.Collapsed;
            AudioStatus.Text = "Kokoro is ready for playback or WAV export.";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (!_closed) AudioStatus.Text = "Model loading cancelled.";
        }
        catch (Exception ex)
        {
            if (!_closed) AudioStatus.Text = $"Kokoro could not load. You can retry. {ex.Message}";
        }
        finally
        {
            _download = null;
            if (!_closed) UpdateControls();
            if (_closeAfterWork && !_closed) Close();
        }
    }

    private static string FormatVoiceName(string name)
    {
        var parts = name.Split('_', 2);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return name;
        var region = parts[0][0] == 'b' ? "UK" : "US";
        return $"{char.ToUpper(parts[1][0])}{parts[1][1..]} ({region})";
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_ready) UpdateLayoutMode(e.NewSize.Width);
    }

    internal void UpdateLayoutMode(double width)
    {
        bool compact = width < 840;
        var star = new GridLength(1, GridUnitType.Star);
        RightColumn.Width = compact ? new GridLength(0) : star;
        LowerRow.Height = compact ? star : new GridLength(0);
        Grid.SetColumn(PreviewPanel, compact ? 0 : 1);
        Grid.SetRow(PreviewPanel, compact ? 1 : 0);
        SourcePanel.Margin = compact ? new Thickness(0, 0, 0, 6) : new Thickness(0, 0, 8, 0);
        PreviewPanel.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private async void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (!OpenButton.IsEnabled) return;
        var dialog = new OpenFileDialog
        {
            Filter = "Plain text or Markdown|*.txt;*.md;*.markdown|All files|*.*",
            Title = "Read a local document", CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        _opening = true;
        UpdateControls();
        try
        {
            string source = await File.ReadAllTextAsync(dialog.FileName, new UTF8Encoding(false, true));
            if (_closed) return;
            if (source.Contains('\0')) throw new InvalidDataException("Choose a plain text file.");
            // Keep the previous draft in the editor's undo history.
            InputBox.IsReadOnly = false;
            InputBox.SelectAll();
            InputBox.SelectedText = source;
            InputBox.Select(0, 0);
            InputBox.ScrollToHome();
            InputBox.Focus();
        }
        catch (Exception)
        {
            if (!_closed) AudioStatus.Text = "Could not open this file. Choose readable UTF-8 text or Markdown.";
        }
        finally
        {
            _opening = false;
            if (!_closed) UpdateControls();
        }
    }

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e) => Refresh(reparse: true);
    private void SkipCode_Changed(object sender, RoutedEventArgs e) => Refresh(reparse: true);

    private void SectionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_changingSelection) Refresh(reparse: false);
    }

    private void Refresh(bool reparse)
    {
        if (!_ready || _closed) return;
        _refresh?.Cancel();
        _refresh = new CancellationTokenSource();
        if (reparse) _document = null;
        _spoken = "";
        PreviewCount.Text = "";
        PreviewBox.Text = "";
        DocumentStatus.Text = "Preparing the spoken text…";
        Hint.Visibility = Visibility.Collapsed;
        UpdateControls();
        PreviewReady = BuildPreviewAsync(_refresh);
    }

    private async Task BuildPreviewAsync(CancellationTokenSource owner)
    {
        var token = owner.Token;
        try
        {
            var document = _document;
            string? previous = SectionCombo.SelectedItem as string;
            int choice = Math.Max(0, SectionCombo.SelectedIndex);
            if (document is null) await Task.Delay(190, token);
            bool skip = SkipCode.IsChecked == true;
            string? source = document is null ? InputBox.Text : null;
            if (source is not null)
            {
                Hint.Visibility = source.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                SourceCount.Text = $"{source.Length:N0} characters";
            }
            // At most one normalizer runs, even when edits arrive faster than it can finish.
            await _reviewGate.WaitAsync(token);
            try
            {
                if (document is null)
                {
                    document = await Task.Run(() => ReviewDocument.Parse(source!, skip, token), token);
                    token.ThrowIfCancellationRequested();
                    if (choice >= document.Choices.Length || document.Choices[choice] != previous) choice = 0;
                    _document = document;
                    _changingSelection = true;
                    try
                    {
                        SectionCombo.ItemsSource = document.Choices;
                        SectionCombo.SelectedIndex = choice;
                    }
                    finally { _changingSelection = false; }
                    UpdateControls();
                }
                string spoken = await Task.Run(() => document.Speakable(choice, token), token);
                token.ThrowIfCancellationRequested();
                _spoken = spoken;
                PreviewBox.Text = spoken;
                PreviewBox.ScrollToHome();
                if (source is null && InputBox.IsArrangeValid)
                {
                    int line = InputBox.GetLineIndexFromCharacterIndex(document.Offset(choice));
                    if (line >= 0) InputBox.ScrollToLine(line);
                }
                PreviewCount.Text = $"{spoken.Length:N0} characters";
                string handling = skip ? "skipped" : "described";
                string blocks = document.CodeBlocks == 1 ? "1 code block" : $"{document.CodeBlocks} code blocks";
                DocumentStatus.Text = spoken.Length == 0 ? "No spoken text here. Try a different section or add prose."
                    : $"{blocks} {handling} in this document. Play and Save use the preview.";
            }
            finally { _reviewGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) DocumentStatus.Text = "Unable to prepare this text. Try a smaller section.";
        }
        finally
        {
            if (ReferenceEquals(owner, _refresh))
            {
                _refresh = null;
                if (!_closed) UpdateControls();
            }
            owner.Dispose();
        }
    }

    private void UpdateControls()
    {
        if (!_ready || _closed) return;
        bool idle = _session is null && _export is null && !_opening;
        var voice = VoiceCombo.SelectedItem as VoiceChoice;
        bool playable = idle && !LoadingModel && voice is not null && _spoken.Length > 0 && _refresh is null;
        OpenButton.IsEnabled = idle;
        InputBox.IsReadOnly = !idle;
        SectionCombo.IsEnabled = idle && _document?.Choices.Length > 1;
        SkipCode.IsEnabled = idle;
        KokoroButton.IsEnabled = idle && !LoadingModel;
        VoiceCombo.IsEnabled = idle && !LoadingModel && VoiceCombo.Items.Count > 0;
        RateSlider.IsEnabled = idle;
        PlayButton.IsEnabled = playable;
        SaveButton.IsEnabled = playable;
        StopButton.IsEnabled = _session is not null || _export is { IsCancellationRequested: false }
            || _download is { IsCancellationRequested: false };
        if (_session is null)
        {
            PauseButton.IsEnabled = false;
            PauseButton.Content = "Pause";
        }
    }

    private void VoiceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateControls();
        if (!_ready || LoadingModel || _tts is null) return;
        AudioStatus.Text = VoiceCombo.SelectedItem is VoiceChoice { Kokoro: not null }
            ? "Kokoro is ready for playback or WAV export." : "Windows voice ready for playback or WAV export.";
    }

    private void RateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RateLabel is not null) RateLabel.Text = $"{e.NewValue:F1}×";
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled || VoiceCombo.SelectedItem is not VoiceChoice voice) return;
        var dialog = new SaveFileDialog
        {
            Filter = "Wave audio|*.wav", DefaultExt = ".wav", AddExtension = true,
            Title = "Save a new WAV file", OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true) return;
        string text = _spoken, file = dialog.FileName;
        double speed = RateSlider.Value;
        using var cancel = new CancellationTokenSource();
        _export = cancel;
        AudioStatus.Text = "Saving WAV locally. Stop to cancel.";
        UpdateControls();
        try
        {
            await Task.Run(() =>
            {
                if (voice.Kokoro is null) WindowsNarrator.Save(file, text, voice.Name, speed, cancel.Token);
                else _tts!.Save(file, text, voice.Kokoro, (float)speed, cancel.Token);
            });
            if (!_closed) AudioStatus.Text = "WAV saved.";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            if (!_closed) AudioStatus.Text = "Export cancelled.";
        }
        catch (Exception ex)
        {
            if (!_closed) AudioStatus.Text = $"Unable to save the WAV. {ex.Message}";
        }
        finally
        {
            _export = null;
            UpdateControls();
            if (_closeAfterWork && !_closed) Close();
        }
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (!PlayButton.IsEnabled || VoiceCombo.SelectedItem is not VoiceChoice voice) return;
        string text = _spoken;
        float speed = (float)RateSlider.Value;
        var session = new PlaybackSession(voice.Kokoro is null ? WindowsNarrator.Format : KokoroPlayback.waveFormat);
        _session = session;
        UpdateControls();
        AudioStatus.Text = "Preparing audio…";
        try
        {
            if (voice.Kokoro is null)
                _ = Task.Run(() => WindowsNarrator.Produce(session, text, voice.Name, speed));
            else
            {
                var job = await Task.Run(() => _tts!.PrepareJob(session, text, voice.Kokoro, speed));
                if (_session != session) return;
                if (job is null) { AudioStatus.Text = "The voice could not read this section."; return; }
                session.RegisterJobCancellation(job.Cancel);
                _tts!.Enqueue(job);
            }
            await session.PlayAsync(() => new WasapiOut(AudioClientShareMode.Shared, true, 100), () =>
            {
                AudioStatus.Text = "Playing the preview. Press Escape to stop.";
                PauseButton.IsEnabled = true;
            });
            if (_session == session) AudioStatus.Text = "Finished. Press Ctrl+Enter to replay.";
        }
        catch (Exception ex)
        {
            if (_session == session) AudioStatus.Text = $"Playback failed. {ex.Message}";
        }
        finally { if (_session == session) Stop(); }
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        if (_session.IsPaused) _session.Resume();
        else _session.Pause();
        PauseButton.Content = _session.IsPaused ? "Resume" : "Pause";
        AudioStatus.Text = _session.IsPaused ? "Paused." : "Playing the preview.";
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        AudioStatus.Text = LoadingModel ? "Cancelling model loading…" :
            _export is null ? "Stopped." : "Cancelling WAV export…";
        Stop();
    }

    private void Stop()
    {
        _export?.Cancel();
        _download?.Cancel();
        var session = _session;
        _session = null;
        session?.Dispose();
        UpdateControls();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && StopButton.IsEnabled) StopButton_Click(sender, e);
        else if (Keyboard.Modifiers != ModifierKeys.Control) return;
        else if (e.Key == Key.Enter && PlayButton.IsEnabled) PlayButton_Click(sender, e);
        else if (e.Key == Key.O && OpenButton.IsEnabled) OpenButton_Click(sender, e);
        else return;
        e.Handled = true;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if ((_export is null && !LoadingModel) || e.Cancel) return;
        // Let the worker discard its partial file before shutdown.
        e.Cancel = true;
        _closeAfterWork = true;
        AudioStatus.Text = "Cancelling work before closing…";
        Stop();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refresh?.Cancel();
        Stop();
        _tts?.Dispose();
        base.OnClosed(e);
    }
}
