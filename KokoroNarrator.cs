using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;

namespace DictationTool;

internal sealed class KokoroNarrator : IDisposable
{
    private readonly Lock _preparation = new();
    private readonly KokoroTTS _model;

    internal KokoroNarrator(string modelPath)
    {
        // Leave room for playback and the editor while running on CPU.
        using var options = new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        _model = new KokoroTTS(modelPath, options);
    }

    internal static List<KokoroVoice> Voices() =>
        KokoroVoiceManager.GetVoices(KokoroLanguage.AmericanEnglish)
            .Concat(KokoroVoiceManager.GetVoices(KokoroLanguage.BritishEnglish))
            .DistinctBy(v => v.Name)
            .OrderByDescending(v => v.Name == "af_heart").ThenBy(v => v.Name).ToList();

    internal void Enqueue(KokoroJob job) => _model.EnqueueJob(job);

    internal void Save(string destination, string text, KokoroVoice voice, float speed,
                       CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        AudioExport.Save(destination, KokoroPlayback.waveFormat, cancellation, writer =>
        {
            using var session = new PlaybackSession(KokoroPlayback.waveFormat);
            var job = PrepareJob(session, text, voice, speed)
                ?? throw new InvalidOperationException("The voice could not read this section.");
            cancellation.ThrowIfCancellationRequested();
            session.RegisterJobCancellation(job.Cancel);
            Enqueue(job);
            session.DrainTo(writer, cancellation);
        });
    }

    internal KokoroJob? PrepareJob(PlaybackSession session, string text, KokoroVoice voice, float speed)
    {
        // Don't overlap calls to the native tokenizer during rapid Stop / Play.
        lock (_preparation)
        {
            if (session.IsEnded) return null;
            var tokens = Tokenizer.Tokenize(text, voice.GetLangCode(), true);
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

    public void Dispose() => _model.Dispose();
}
