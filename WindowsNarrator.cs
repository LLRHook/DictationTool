using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using NAudio.Wave;

namespace DictationTool;

/// <summary>Installed Windows speech voices. No download, microphone or speaker is needed for export.</summary>
internal static class WindowsNarrator
{
    private const int SampleRate = 22050;
    internal static WaveFormat Format => new(SampleRate, 16, 1);

    public static string[] Voices()
    {
        using var engine = new SpeechSynthesizer();
        engine.SetOutputToNull();
        return engine.GetInstalledVoices().Where(v => v.Enabled)
            .OrderByDescending(v => v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en")
            .ThenBy(v => v.VoiceInfo.Name).Select(v => v.VoiceInfo.Name).Distinct().ToArray();
    }

    // Prefer sentence boundaries, then spaces, then an intact Unicode scalar.
    internal static IEnumerable<string> Chunks(string text, int limit = 320)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 8);
        int start = 0;
        while (start < text.Length)
        {
            int end = start + Math.Min(limit, text.Length - start);
            if (end < text.Length)
            {
                int space = 0, sentence = 0;
                for (int i = end - 1; i > start; i--)
                {
                    if (!char.IsWhiteSpace(text[i])) continue;
                    if (space == 0) space = i + 1;
                    if (text[i - 1] is '.' or '?' or '!' || text[i] is '\n' or '\r')
                    {
                        sentence = i + 1;
                        break;
                    }
                }
                if (sentence > 0) end = sentence;
                else if (space > 0) end = space;
                else if (char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
            }
            var part = text[start..end].Trim();
            if (part.Length != 0) yield return part;
            start = end;
        }
    }

    private static void Render(string text, string name, double speed, Func<bool> stopped, Action<byte[]> write)
    {
        if (stopped()) return;
        using var engine = new SpeechSynthesizer();
        engine.SetOutputToNull();
        engine.SelectVoice(name);
        // SAPI rates are relative steps and vary by voice.
        engine.Rate = Math.Clamp((int)Math.Round(6 * Math.Log2(speed)), -10, 10);
        var format = new SpeechAudioFormatInfo(SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        foreach (string part in Chunks(text))
        {
            if (stopped()) return;
            using var audio = new MemoryStream();
            engine.SetOutputToAudioStream(audio, format);
            try { engine.Speak(part); }
            finally { engine.SetOutputToNull(); }
            if (stopped()) return;
            if (audio.Length > 0) write(audio.ToArray());
        }
    }

    public static void Produce(PlaybackSession session, string text, string voice, double speed)
    {
        try
        {
            Render(text, voice, speed, () => session.IsEnded, bytes => session.Write(bytes, false));
            session.Write([], true);
        }
        catch (Exception error) { session.End(error); }
    }

    internal static void Save(string destination, string text, string voice, double speed,
                              CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        AudioExport.Save(destination, Format, cancellation, writer =>
            Render(text, voice, speed, () => cancellation.IsCancellationRequested,
                   bytes => writer.Write(bytes, 0, bytes.Length)));
    }
}
