using System.IO;
using DictationTool;
using NAudio.Wave;

internal static class OfflineTests
{
    private static readonly WaveFormat Format = new(8000, 16, 1);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static async Task<int> RunAsync()
    {
        (string Name, Func<Task> Test)[] tests =
        [
            ("Normalization and exact word boundaries", Normalization),
            ("Unit replacements and numbered prose", Units),
            ("Heading order, preface and cached replay", Sections),
            ("Code markers and incomplete fences", Fences),
            ("Windows speech chunking and Unicode", Chunks),
            ("Preview cancellation and invalid choices", Cancellation),
            ("Hidden WPF editor and section changes", () => EditorChecks.RunAsync()),
            ("WAV drain handles pause, failure and cancellation", FileDrain),
            ("Local export arguments and overwrite guard", ExportArguments),
            ("Optional model download validation", ModelIntegrity),
            ("Model lookup order at startup", ModelLookup),
            ("Oversized first callback and ordered drain", OversizedCallback),
            ("Underrun, pause, resume and final short read", Underrun),
            ("Cancel job before releasing a blocked writer", CancelBeforeRelease),
            ("Dispose player even when cancellation fails", CancellationFailure),
            ("Resume ignores delayed stop delivery", DelayedStop),
            ("Stop a full queue, then replay", StopAndReplay),
            ("Empty segments and stop before first bytes", Empty),
            ("Synthesis and device errors", Errors),
        ];
        int failures = 0;
        foreach (var (name, test) in tests)
        {
            try
            {
                await test().WaitAsync(Timeout);
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"FAIL {name}: {ex}");
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void Check(bool condition,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException(expression);
    }

    private static Task Normalization()
    {
        Check(TextNormalizer.ExpandAbbreviations("API APIs API_2 ÉAPI APIé api PyPI JSONL CI/CD") ==
            "A P I A P I's API_2 ÉAPI APIé api pie pie JSON L C I C D");
        Check(TextNormalizer.CleanFileExtensions("a.js.jsonl .csproj b.csvx c.CS d.cs_2") ==
            "a dot js dot JSON L  dot C S proj b.csvx c.CS d.cs_2");
        Check(TextNormalizer.Normalize("One line\n\nNext line!") == "One line. Next line!");
        Check(TextNormalizer.Normalize("API uses 2MB on 2026-12-31.") ==
            "A P I uses 2 megabytes on December 31, 2026.");
        Check(TextNormalizer.Normalize("x!=y and a + b") == "x not equals y and a plus b.");
        Check(TextNormalizer.Normalize("...") == "");
        return Task.CompletedTask;
    }

    private static Task Units()
    {
        Check(TextNormalizer.ExpandUnits("1ms 1.5 MB 50unknown 2MHz 3MBx") ==
            "1 millisecond 1.5 megabytes 50unknown 2 megahertz 3MBx");
        Check(TextNormalizer.ExpandUnits("1 B, 01KB, 1.0\tms, 1 GHz, 2\u00a0Mbps, ٣px.") ==
            "1 byte, 01 kilobytes, 1.0 milliseconds, 1 gigahertz, 2 megabits per second, ٣ pixels.");
        Check(TextNormalizer.ExpandUnits("x1s/2ns 4\nfps 1ps 8.25kHz 1MB+2GB") ==
            "x1 second/2 nanoseconds 4 frames per second 1 picosecond 8.25 kilohertz 1 megabyte+2 gigabytes");
        var prose = "In 2025 we counted 72 items across 17 groups. 1mb 4MS 5KB_2 6GBé 9Hz2";
        Check(ReferenceEquals(prose, TextNormalizer.ExpandUnits(prose)));
        return Task.CompletedTask;
    }

    private static Task Sections()
    {
        string raw = "Opening note.\r\n# One\r\nSee the API.\r## Two ##\nCosts 20%.\n# One\nFinal line.";
        var doc = ReviewDocument.Parse(raw, true);
        Check(doc.Choices.SequenceEqual(["Whole document", "1. Introduction", "2. One", "3. Two", "4. One"]));
        Check(doc.Offset(0) == 0 && doc.Offset(3) == raw.IndexOf("## Two", StringComparison.Ordinal));
        var full = doc.Speakable(0);
        Check(ReferenceEquals(full, doc.Speakable(0)));
        Check(ReferenceEquals(doc.Speakable(3), doc.Speakable(3)));
        Check(full == string.Join("\n\n", Enumerable.Range(1, 4).Select(i => doc.Speakable(i))));
        Check(doc.Speakable(2).Contains("A P I") && !doc.Speakable(2).Contains("Final"));
        Check(doc.Speakable(3).Contains("percent"));
        Check(ReviewDocument.Parse("   ", true).Speakable(0) == "");
        Check(ReviewDocument.Parse("# Heading\nBody.", true).Choices.Length == 1);
        return Task.CompletedTask;
    }

    private static Task Fences()
    {
        const string raw = "# Notes\nBefore.\n````cs\n# Hidden\n```\nSecret\n````\nAfter.\n" +
            "~~~python\n# Hidden too\n~~~\n## News\nVisible.\n```sh\nHidden tail";
        foreach (bool skip in new[] { true, false })
        {
            var doc = ReviewDocument.Parse(raw, skip);
            Check(doc.CodeBlocks == 3 && doc.Choices.Length == 3);
            string spoken = doc.Speakable(0);
            Check(!spoken.Contains("Secret") && !spoken.Contains("Hidden") && spoken.Contains("After"));
            Check(spoken.Contains("Here is a") != skip);
            Check(doc.Speakable(2).Contains("Visible"));
        }
        Check(ReviewDocument.Parse("  # Good\n    ## Bad\n#No\n####### Not\n# Good too", false)
            .Choices.Length == 3);
        return Task.CompletedTask;
    }

    private static Task Chunks()
    {
        const string text = "One. Two. Three.   Four\nFive.";
        var chunks = WindowsNarrator.Chunks(text, 10).ToArray();
        Check(chunks[0] == "One. Two." && chunks.All(x => x.Length <= 10));
        Check(string.Concat(chunks).Replace(" ", "") == "One.Two.Three.FourFive.");
        string longToken = string.Concat(Enumerable.Repeat("1234567😀xyz", 100));
        foreach (int limit in new[] { 8, 17, 63, 320 })
        {
            var batch = WindowsNarrator.Chunks(longToken, limit).ToList();
            Check(batch.All(x => x.Length <= limit && !char.IsHighSurrogate(x[^1]) && !char.IsLowSurrogate(x[0])));
            Check(string.Concat(batch) == longToken);
        }
        Check(!WindowsNarrator.Chunks(" \n\t ").Any());
        return Task.CompletedTask;
    }

    private static Task Cancellation()
    {
        var token = new CancellationToken(canceled: true);
        var document = ReviewDocument.Parse("Abc", true);
        try { document.Speakable(0, token); throw new Exception(); }
        catch (OperationCanceledException) { }
        try { ReviewDocument.Parse("Abc", true, token); throw new Exception(); }
        catch (OperationCanceledException) { }
        try { WindowsNarrator.Save("unused.wav", "Abc", "none", 1, token); throw new Exception(); }
        catch (OperationCanceledException) { }
        foreach (int n in new[] { -1, 1, int.MaxValue })
        {
            try { document.Speakable(n); throw new Exception(); }
            catch (ArgumentOutOfRangeException) { }
        }
        return Task.CompletedTask;
    }

    private static async Task ModelIntegrity()
    {
        byte[] content = Enumerable.Range(0, 420001).Select(i => (byte)i).ToArray();
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
        var dir = Directory.CreateTempSubdirectory("reader-transfer-");
        string file = Path.Combine(dir.FullName, "sample.bin");
        try
        {
            foreach (var (size, hash) in new[] { (content.Length - 1, digest), (content.Length + 1, digest),
                                                (content.Length, "mismatch") })
            {
                using var stream = new MemoryStream(content);
                try { await ModelFile.StoreAsync(stream, file, size, hash, null, default); throw new Exception(); }
                catch (InvalidDataException) { }
                Check(!dir.EnumerateFiles().Any());
            }
            using var cancel = new CancellationTokenSource();
            using var sample = new MemoryStream(content);
            try
            {
                await ModelFile.StoreAsync(sample, file, content.Length, digest, new CancelProgress(cancel), cancel.Token);
                throw new Exception();
            }
            catch (OperationCanceledException) { }
            Check(!dir.EnumerateFiles().Any());
            sample.Position = 0;
            await ModelFile.StoreAsync(sample, file, content.Length, digest, null, default);
            Check(File.ReadAllBytes(file).SequenceEqual(content));
            sample.Position = 0;
            try { await ModelFile.StoreAsync(sample, file, content.Length, digest, null, default); throw new Exception(); }
            catch (IOException) { }
            Check(dir.EnumerateFiles().Count() == 1);
        }
        finally
        {
            File.Delete(file);
            dir.Delete();
        }
    }

    private static async Task ModelLookup()
    {
        byte[] content = [1, 2, 3, 4];
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content));
        var root = Directory.CreateTempSubdirectory("reader-lookup-");
        try
        {
            string app = root.CreateSubdirectory("app").FullName;
            string work = root.CreateSubdirectory("work").FullName;
            string cache = Path.Combine(root.FullName, "cache");
            Task<string?> Find() => ModelFile.FindAsync(app, work, cache, content.Length, digest, default);
            string Model(string folder) => Path.Combine(folder, "kokoro.onnx");

            Check(await Find() is null); // Nothing on disk, and no folder or download is created.
            Check(!Directory.Exists(cache));

            Directory.CreateDirectory(cache);
            File.WriteAllBytes(Model(cache), content);
            Check(await Find() == Model(cache));

            File.WriteAllBytes(Model(work), [9, 9, 9, 9]); // Some other model in the working folder.
            Check(await Find() == Model(cache));
            File.WriteAllBytes(Model(work), content); // The copy an earlier build saved.
            Check(await Find() == Model(work));

            File.WriteAllBytes(Model(app), [7]); // A file beside the executable is the user's choice.
            Check(await Find() == Model(app));

            File.Delete(Model(app));
            File.Delete(Model(work));
            File.WriteAllBytes(Model(cache), [0]);
            try { await Find(); throw new Exception("A damaged cached model was accepted."); }
            catch (InvalidDataException) { }
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class CancelProgress(CancellationTokenSource source) : IProgress<int>
    {
        public void Report(int value) => source.Cancel();
    }

    private static Task ExportArguments()
    {
        var r = ExportCommand.Parse(["--export", "in.md", "out.wav", "--model", "m.onnx",
                                     "--voice", "af_heart", "--section", "2"]);
        Check(r is { Section: 2, Model: "m.onnx", Voice: "af_heart" });
        Check(ExportCommand.Parse(["--export", "x", "out.WAV"]) is { Section: 0, Model: null });
        Check(ExportCommand.Parse(["--export", "x", "out.md"]) is null);
        Check(ExportCommand.Parse(["--export", "x", "out.wav", "--voice"]) is null);
        Check(ExportCommand.Parse(["--export", "x", "out.wav", "--section", "-1"]) is null);
        Check(ExportCommand.Parse(["--export", "x", "out.wav", "--section", "1", "--section", "2"]) is null);
        Check(ExportCommand.Parse(["--export", "x", "out.wav", "--invalid", "2"]) is null);
        var folder = Directory.CreateTempSubdirectory("dictation-export-");
        string path = Path.Combine(folder.FullName, "new.wav");
        try
        {
            Check(ExportCommand.Run(["--export", path, path]) == 4);
            using var cancel = new CancellationTokenSource();
            try
            {
                AudioExport.Save(path, Format, cancel.Token, w =>
                {
                    w.Write([1, 2], 0, 2);
                    cancel.Cancel();
                });
                throw new Exception();
            }
            catch (OperationCanceledException) { }
            Check(!folder.EnumerateFiles().Any());
            File.WriteAllText(path, "previous");
            Check(ExportCommand.Run(["--export", path, path]) == 3);
            Check(File.ReadAllText(path) == "previous");
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
        return Task.CompletedTask;
    }

    private static async Task FileDrain()
    {
        using var memory = new MemoryStream();
        using (var session = new PlaybackSession(Format))
        {
            var block = Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray();
            var drain = Task.Run(() => session.DrainTo(memory, CancellationToken.None));
            await Task.Run(() => session.Write(block, false));
            session.Write([1, 2], true);
            await drain;
            Check(memory.Length == block.Length + 2);
            Check(memory.ToArray().Take(block.Length).SequenceEqual(block));
        }
        using (var session = new PlaybackSession(Format))
        {
            var drain = Task.Run(() => session.DrainTo(memory, CancellationToken.None));
            var error = new InvalidOperationException("fixture");
            session.End(error);
            try { await drain; throw new Exception("Expected producer error"); }
            catch (InvalidOperationException ex) when (ex == error) { }
        }
        using (var session = new PlaybackSession(Format))
        using (var cancel = new CancellationTokenSource())
        {
            var drain = Task.Run(() => session.DrainTo(memory, cancel.Token));
            cancel.Cancel();
            try { await drain; throw new Exception("Expected cancellation"); }
            catch (OperationCanceledException) { }
            Check(session.IsEnded);
        }
    }

    private static async Task OversizedCallback()
    {
        using var session = new PlaybackSession(Format);
        var player = new FakePlayer();
        var run = session.PlayAsync(() => player, player.SignalStart);
        var input = new byte[31 * Format.AverageBytesPerSecond];
        for (int i = 0; i < input.Length; i++) input[i] = (byte)(i % 255 + 1);
        var producer = Task.Run(() => session.Write(input, last: true));
        await player.Started.Task.WaitAsync(Timeout);
        Check(!producer.IsCompleted);

        var block = new byte[2 * Format.AverageBytesPerSecond];
        int received = 0;
        while (true)
        {
            int count = player.Source.Read(block, 0, block.Length);
            if (count == 0) break;
            // Nonzero fixture bytes distinguish the queue's silence padding from data.
            int payload = block.AsSpan(0, count).TrimEnd((byte)0).Length;
            if (received == 0) Check(payload == block.Length);
            Check(input.AsSpan(received, payload).SequenceEqual(block.AsSpan(0, payload)));
            received += payload;
            if (payload == 0) await Task.Delay(1);
        }
        await producer;
        Check(received == input.Length && player.Plays == 1 && !run.IsCompleted);
        player.Stop();
        await run;
        Console.WriteLine($"  Delivered {received} bytes through {block.Length} bytes of queue capacity.");
    }

    private static async Task Underrun()
    {
        using var session = new PlaybackSession(Format);
        var player = new FakePlayer();
        var run = session.PlayAsync(() => player, player.SignalStart);
        session.Write([], last: false);
        Check(!player.Started.Task.IsCompleted);
        session.Write([1, 2], last: false);
        await player.Started.Task;
        byte[] block = [9, 9, 9, 9, 9, 9];
        Check(player.Source.Read(block, 1, 4) == 4);
        Check(block.SequenceEqual(new byte[] { 9, 1, 2, 0, 0, 9 }));
        session.Pause();
        Check(player.PlaybackState == PlaybackState.Paused);
        session.Write([3, 4], last: true);
        session.Resume();
        Check(player.PlaybackState == PlaybackState.Playing);
        Check(player.Source.Read(block, 0, 4) == 2 && block[0] == 3 && block[1] == 4);
        Check(player.Source.Read(block, 0, 4) == 0 && !run.IsCompleted);
        player.Stop();
        await run;
    }

    private static async Task CancelBeforeRelease()
    {
        using var session = new PlaybackSession(Format);
        var player = new FakePlayer();
        int cancellations = 0;
        session.RegisterJobCancellation(() =>
        {
            Check(!session.IsEnded && !player.Disposed);
            Interlocked.Increment(ref cancellations);
        });
        var run = session.PlayAsync(() => player, player.SignalStart);
        var worker = Task.Run(() =>
        {
            session.Write(new byte[2 * Format.AverageBytesPerSecond + 2], last: false);
            // Kokoro checks for another step immediately after the callback returns.
            return Volatile.Read(ref cancellations);
        });
        await player.Started.Task.WaitAsync(Timeout);
        session.Pause();
        Check(!worker.IsCompleted);
        // Model a player that waits for the worker during disposal. This forces the
        // worker's check to happen before Dispose returns, regardless of scheduling.
        player.OnDispose = () => Check(worker.Wait(Timeout));
        session.Dispose();
        await run;
        Check(await worker == 1 && player.Disposed);
        session.Dispose();
        Check(cancellations == 1);
    }

    private static async Task CancellationFailure()
    {
        using var session = new PlaybackSession(Format);
        var player = new FakePlayer();
        var fault = new InvalidOperationException("synthetic cancellation failure");
        session.RegisterJobCancellation(() => throw fault);
        session.Write([1, 2], last: false);
        var run = session.PlayAsync(() => player, player.SignalStart);
        try
        {
            session.Dispose();
            throw new Exception("Missing cancellation failure");
        }
        catch (Exception ex) when (ex == fault) { }
        await run;
        Check(session.IsEnded && player.Disposed);
    }

    private static async Task DelayedStop()
    {
        using var session = new PlaybackSession(Format);
        var player = new FakePlayer();
        session.Write([1, 2], last: true);
        var run = session.PlayAsync(() => player, player.SignalStart);
        Check(player.Source.Read(new byte[2], 0, 2) == 2);
        session.Pause();
        Check(session.IsPaused);
        player.MarkStopped();
        Check(!session.IsPaused && !session.IsEnded);
        session.Resume();
        Check(player.Plays == 1 && player.PlaybackState == PlaybackState.Stopped && !run.IsCompleted);
        player.DeliverStop();
        await run;
        session.Resume();
        Check(player.Plays == 1 && session.IsEnded);
    }

    private static async Task StopAndReplay()
    {
        using var old = new PlaybackSession(Format);
        var player = new FakePlayer();
        var run = old.PlayAsync(() => player, player.SignalStart);
        var producer = Task.Run(() => old.Write(new byte[2 * Format.AverageBytesPerSecond + 2], true));
        await player.Started.Task.WaitAsync(Timeout);
        old.Pause();
        Check(!producer.IsCompleted);
        old.Dispose();
        await Task.WhenAll(run, producer).WaitAsync(Timeout);
        Check(player.Disposed && old.IsEnded);

        using var next = new PlaybackSession(Format);
        next.Write([5, 6], true);
        old.Write([7, 8], true);
        old.End(new Exception("late failure"));
        byte[] bytes = new byte[4];
        Check(next.Read(bytes, 0, 4) == 2 && bytes[0] == 5 && bytes[1] == 6 && !next.IsEnded);
        Check(old.Read(bytes, 0, 4) == 0);
    }

    private static async Task Empty()
    {
        foreach (bool stop in new[] { true, false })
        {
            using var session = new PlaybackSession(Format);
            var run = session.PlayAsync(() => throw new Exception("Unexpected device open"), () => { });
            if (stop) session.Dispose();
            else session.Write([], last: true);
            await run;
        }
    }

    private static async Task Errors()
    {
        foreach (bool device in new[] { true, false })
        {
            using var session = new PlaybackSession(Format);
            var player = new FakePlayer();
            var run = session.PlayAsync(() => player, player.SignalStart);
            var fault = new InvalidOperationException("synthetic failure");
            if (device)
            {
                session.Write([1, 2], false);
                await player.Started.Task;
                player.Fail(fault);
            }
            else session.End(fault);
            try
            {
                await run;
                throw new Exception("Missing failure");
            }
            catch (Exception ex) when (ex == fault) { }
        }
    }

    private sealed class FakePlayer : IWavePlayer
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IWaveProvider Source { get; private set; } = null!;
        public int Plays { get; private set; }
        public bool Disposed { get; private set; }
        public Action? OnDispose { get; set; }
        public WaveFormat OutputWaveFormat => Source.WaveFormat;
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public void SignalStart() => Started.SetResult();
        public void Init(IWaveProvider waveProvider) => Source = waveProvider;
        public void Play() { PlaybackState = PlaybackState.Playing; Plays++; }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void MarkStopped() => PlaybackState = PlaybackState.Stopped;
        public void DeliverStop() => PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        public void Stop()
        {
            MarkStopped();
            DeliverStop();
        }
        public void Fail(Exception error) => PlaybackStopped?.Invoke(this, new StoppedEventArgs(error));
        public void Dispose()
        {
            OnDispose?.Invoke();
            Disposed = true;
        }
    }
}
