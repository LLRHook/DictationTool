using System.Windows;
using System.Windows.Controls;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DictationTool;

public partial class MainWindow : Window
{
    private KokoroTTS? _tts;
    private PlaybackSession? _session;
    private bool _closed;
    private readonly Lock _preparation = new();

    public MainWindow()
    {
        InitializeComponent();
        LoadModelAsync();
    }

    private async void LoadModelAsync()
    {
        PlayButton.IsEnabled = false;
        PlayButton.Content = "Loading model...";

        try
        {
            var (tts, voices) = await Task.Run(() =>
            {
                var model = KokoroTTS.LoadModel();
                try
                {
                    var available = KokoroVoiceManager.GetVoices(KokoroLanguage.AmericanEnglish)
                        .Concat(KokoroVoiceManager.GetVoices(KokoroLanguage.BritishEnglish))
                        .DistinctBy(v => v.Name)
                        .OrderByDescending(v => v.Name == "af_heart")
                        .ThenBy(v => v.Name)
                        .ToList();
                    return (model, available);
                }
                catch
                {
                    model.Dispose();
                    throw;
                }
            });

            if (_closed)
            {
                tts.Dispose();
                return;
            }
            _tts = tts;
            foreach (var voice in voices)
                VoiceCombo.Items.Add(new ComboBoxItem { Content = FormatVoiceName(voice.Name), Tag = voice });

            if (voices.Count > 0)
                VoiceCombo.SelectedIndex = 0;

            PlayButton.Content = voices.Count > 0 ? "Play" : "No voices";
            PlayButton.IsEnabled = voices.Count > 0;
        }
        catch (Exception ex)
        {
            if (_closed) return;
            PlayButton.Content = "Load failed";
            MessageBox.Show($"Failed to load TTS model: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string FormatVoiceName(string name)
    {
        var parts = name.Split('_', 2);
        if (parts.Length != 2) return name;
        var region = parts[0][0] == 'b' ? "UK" : "US";
        var gender = parts[0].Length > 1 && parts[0][1] == 'f' ? "Female" : "Male";
        var displayName = char.ToUpper(parts[1][0]) + parts[1][1..];
        return $"{displayName} ({gender}, {region})";
    }

    private void RateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (RateLabel is not null)
            RateLabel.Text = $"{e.NewValue:F1}x";
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session != null || _tts == null ||
            VoiceCombo.SelectedItem is not ComboBoxItem { Tag: KokoroVoice voice }) return;

        var text = InputBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        var speed = (float)RateSlider.Value;
        var session = new PlaybackSession(KokoroPlayback.waveFormat);
        _session = session;
        InputBox.IsReadOnly = true;
        InputBox.Background = System.Windows.Media.Brushes.White;
        PlayButton.IsEnabled = false;
        PlayButton.Content = "Loading...";
        StopButton.IsEnabled = true;

        try
        {
            var job = await Task.Run(() => PrepareJob(session, text, voice, speed));
            // Stop and a new Play may both have happened during normalization.
            if (_session != session || job == null) return;

            session.RegisterJobCancellation(job.Cancel);
            _tts.EnqueueJob(job);
            await session.PlayAsync(() => new WasapiOut(AudioClientShareMode.Shared, true, 100), () =>
            {
                PlayButton.Content = "Play";
                PauseButton.IsEnabled = true;
            });
        }
        catch (Exception ex)
        {
            if (_session != session) return;
            ResetState();
            MessageBox.Show($"Playback failed: {ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (_session == session) ResetState();
        }
    }

    private KokoroJob? PrepareJob(PlaybackSession session, string text, KokoroVoice voice, float speed)
    {
        // Don't overlap calls to the native tokenizer during rapid Stop / Play.
        lock (_preparation)
        {
            if (session.IsEnded) return null;
            var normalized = TextNormalizer.Normalize(text);
            if (session.IsEnded || string.IsNullOrWhiteSpace(normalized)) return null;
            var tokens = Tokenizer.Tokenize(normalized, voice.GetLangCode(), true);
            if (session.IsEnded) return null;
            var segments = SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig());
            if (segments.Count == 0 || session.IsEnded) return null;

            int remaining = segments.Count;
            return KokoroJob.Create(segments, voice, speed, (float[] samples) =>
            {
                if (session.IsEnded) return;
                try
                {
                    var bytes = KokoroPlayback.GetBytes(KokoroPlayback.PostProcessSamples(samples));
                    session.Write(bytes, last: --remaining == 0);
                }
                catch (Exception ex)
                {
                    session.End(ex);
                }
            });
        }
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        if (_session.IsPaused) _session.Resume();
        else _session.Pause();
        PauseButton.Content = _session.IsPaused ? "Resume" : "Pause";
    }

    private void StopButton_Click(object sender, RoutedEventArgs e) => ResetState();

    private void ResetState()
    {
        var session = _session;
        _session = null;
        session?.Dispose();
        InputBox.IsReadOnly = false;
        InputBox.ClearValue(BackgroundProperty);
        PlayButton.IsEnabled = _tts != null;
        PlayButton.Content = "Play";
        PauseButton.IsEnabled = false;
        PauseButton.Content = "Pause";
        StopButton.IsEnabled = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        ResetState();
        _tts?.Dispose();
        base.OnClosed(e);
    }
}
