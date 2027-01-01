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
