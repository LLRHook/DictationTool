using System.Diagnostics;
using System.IO;
using DictationTool;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using NAudio.Wave;

if (args.Length == 0) return await OfflineTests.RunAsync();
if (args is ["--kokoro-file", var modelPath, var target])
{
    if (!File.Exists(modelPath)) return 2;
    var clock = Stopwatch.StartNew();
    using var narrator = new KokoroNarrator(Path.GetFullPath(modelPath));
    var installed = KokoroNarrator.Voices();
    Console.WriteLine($"Loaded in {clock.Elapsed.TotalSeconds:F3} s. English voices: {installed.Count}");
    if (installed.Count == 0) return 1;
    var doc = ReviewDocument.Parse("# Summary\nThis is the first paragraph.\n~~~\nnever read this\n~~~\n" +
        "# Reading notes\nThe second section is ready. Listen again to review a sentence.", true);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    clock.Restart();
    narrator.Save(target, doc.Speakable(2), installed[0], 1, timeout.Token);
    Console.WriteLine($"WAV ready in {clock.Elapsed.TotalSeconds:F3} s.");
    using var wave = new WaveFileReader(target);
    var data = new byte[8192];
    bool hasSignal = false;
    int count;
    while ((count = wave.Read(data, 0, data.Length)) > 0)
        hasSignal |= data.AsSpan(0, count).ContainsAnyExcept((byte)0);
    Console.WriteLine($"WAV {wave.TotalTime.TotalSeconds:F3} seconds, {wave.WaveFormat}, signal {hasSignal}");
    return wave.TotalTime.TotalSeconds > 0 && hasSignal ? 0 : 1;
}
if (args is ["--preview", var folder])
{
    await EditorChecks.RunAsync(folder);
    return 0;
}
if (args is ["--speech-file", var samplePath])
{
    // Use a local Windows voice only. This never opens an audio output device.
    string[] voices = WindowsNarrator.Voices();
    Console.WriteLine($"Installed voices: {voices.Length}");
    if (voices.Length == 0) return 3;
    string input = "# Summary\nThis is the first paragraph.\n~~~\nnever read this\n~~~\n" +
                   "# Reading notes\nThe second section is ready. Listen again to review a sentence.";
    var plan = ReviewDocument.Parse(input, skipFences: true);
    string text = plan.Speakable(2);
    var t = Stopwatch.StartNew();
    WindowsNarrator.Save(samplePath, text, voices[0], 1);
    Console.WriteLine($"Rendered {text.Length} characters in {t.Elapsed.TotalMilliseconds:F2} ms.");
    using var reader = new WaveFileReader(samplePath);
    if (reader.WaveFormat.SampleRate != 22050 || reader.WaveFormat.Channels != 1 ||
        reader.WaveFormat.BitsPerSample != 16 || reader.TotalTime <= TimeSpan.Zero) return 1;
    var buffer = new byte[4096];
    bool audio = false;
    int framesRead;
    while ((framesRead = reader.Read(buffer, 0, buffer.Length)) > 0)
        audio |= buffer.AsSpan(0, framesRead).ContainsAnyExcept((byte)0);
    Console.WriteLine($"WAV {reader.TotalTime.TotalSeconds:F3} seconds, {reader.WaveFormat}, signal {audio}");
    return audio ? 0 : 1;
}
if (args is not ["--live"])
{
    Console.Error.WriteLine("Run offline tests, --speech-file NEW.wav for Windows speech, or --live for Kokoro and speakers.");
    return 2;
}

// Explicitly opt in to the original model, speaker and WAV smoke checks.
const string TestText = "Hello world. This is a test of the text to speech pipeline.";
int failures = 0;

void Pass(string msg) => Console.WriteLine($"  PASS: {msg}");
void Fail(string msg) { Console.WriteLine($"  FAIL: {msg}"); failures++; }

Console.WriteLine("=== DictationTool TTS Pipeline Test ===\n");

// 1. Model load
Console.WriteLine("[1] Loading model...");
KokoroTTS? tts = null;
try
{
    tts = KokoroTTS.LoadModel();
    if (tts != null) Pass("Model loaded");
    else { Fail("Model is null"); return 1; }
}
catch (Exception ex)
{
    Fail(ex.Message);
    return 1;
}

// 2. Voice load
Console.WriteLine("\n[2] Loading voice af_heart...");
KokoroVoice? voice = null;
try
{
    voice = KokoroVoiceManager.GetVoice("af_heart");
    if (voice != null) Pass("Voice loaded");
    else { Fail("Voice is null"); return 1; }
}
catch (Exception ex)
{
    Fail(ex.Message);
    return 1;
}

// 3. SpeakFast sanity check
Console.WriteLine("\n[3] SpeakFast sanity check (\"Hello world\")...");
try
{
    tts.SpeakFast("Hello world", voice);
    Pass("SpeakFast completed without error");
}
catch (Exception ex)
{
    Fail(ex.Message);
}

// 4. Tokenizer
Console.WriteLine("\n[4] Tokenizer...");
try
{
    var tokens = Tokenizer.Tokenize(TestText, voice.GetLangCode(), true);
    var tokenCount = tokens.Count();
    Console.WriteLine($"  Token count: {tokenCount}");
    if (tokenCount > 0) Pass("Tokens produced");
    else Fail("No tokens produced");
}
catch (Exception ex)
{
    Fail(ex.Message);
}

// 5. Segmentation
Console.WriteLine("\n[5] Segmentation...");
try
{
    var tokens = Tokenizer.Tokenize(TestText, voice.GetLangCode(), true);
    var segs = SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig());
    Console.WriteLine($"  Segment type: {segs.GetType().FullName}");
    Console.WriteLine($"  Segment count: {segs.Count}");
    if (segs.Count > 0) Pass("Segments produced");
    else Fail("No segments produced");
}
catch (Exception ex)
{
    Fail(ex.Message);
}

// 6. Manual synthesis (replicating SynthesizeAll logic)
Console.WriteLine("\n[6] Manual synthesis (SynthesizeAll logic)...");
float[]? synthSamples = null;
try
{
    var tokens = Tokenizer.Tokenize(TestText, voice.GetLangCode(), true);
    var segs = SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig());
    var allSamples = new List<float>();

    int expected = segs.Count;
    int completed = 0;
    Console.WriteLine($"  Expected callbacks: {expected}");

    using var done = new ManualResetEventSlim(false);

    var job = KokoroJob.Create(segs, voice, 1.0f, (float[] samples) =>
    {
        var c = Interlocked.Increment(ref completed);
        Console.WriteLine($"  Callback fired: segment {c}/{expected} ({samples.Length} samples)");
        var processed = KokoroPlayback.PostProcessSamples(samples);
        lock (allSamples) { allSamples.AddRange(processed); }
        if (c >= expected)
        {
            Console.WriteLine("  All callbacks received, signaling done");
            done.Set();
        }
    });

    tts.EnqueueJob(job);

    Console.WriteLine("  Waiting for completion (10s timeout)...");
    var sw = Stopwatch.StartNew();
    bool finished = done.Wait(TimeSpan.FromSeconds(10));
    sw.Stop();

    if (finished)
    {
        lock (allSamples) { synthSamples = [.. allSamples]; }
        Pass($"Synthesis completed in {sw.ElapsedMilliseconds}ms, {synthSamples.Length} total samples");
    }
    else
    {
        Fail($"Timed out after {sw.ElapsedMilliseconds}ms. completed={completed}/{expected}");
    }
}
catch (Exception ex)
{
    Fail($"{ex.Message}\n  {ex.StackTrace}");
}

// 7. WAV export
Console.WriteLine("\n[7] WAV export...");
if (synthSamples != null && synthSamples.Length > 0)
{
    try
    {
        var wavPath = Path.Combine(AppContext.BaseDirectory, "test_output.wav");
        using (var writer = new WaveFileWriter(wavPath, KokoroPlayback.waveFormat))
        {
            writer.WriteSamples(synthSamples, 0, synthSamples.Length);
        }
        Pass($"WAV written to {wavPath}");
    }
    catch (Exception ex)
    {
        Fail(ex.Message);
    }
}
else
{
    Console.WriteLine("  SKIP: No samples to export (synthesis failed)");
}

Console.WriteLine($"\n=== Tests complete: {(failures == 0 ? "ALL PASSED" : $"{failures} FAILED")} ===");
tts?.Dispose();
return failures > 0 ? 1 : 0;
