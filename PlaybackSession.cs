using System.IO;
using System.Runtime.ExceptionServices;
using NAudio.Utils;
using NAudio.Wave;

namespace DictationTool;

/// <summary>
/// One producer (Kokoro's job worker), one consumer (the audio device).
/// The UI owns PlayAsync, pause/resume and disposal. No worker calls the UI synchronously.
/// </summary>
internal sealed class PlaybackSession : IWaveProvider, IDisposable
{
    private readonly CircularBuffer _buffer;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _complete;
    private Action? _cancelJob;
    private IWavePlayer? _player;

    public PlaybackSession(WaveFormat format)
    {
        WaveFormat = format;
        // Two seconds of queued audio, independent of document or callback size.
        _buffer = new CircularBuffer(2 * format.AverageBytesPerSecond);
    }

    public WaveFormat WaveFormat { get; }
    public bool IsEnded => _ended.Task.IsCompleted;
    public bool IsPaused => !IsEnded && _player?.PlaybackState == PlaybackState.Paused;

    // The UI registers the job's nonblocking Cancel before enqueueing it.
    public void RegisterJobCancellation(Action cancel) => _cancelJob = cancel;

    public void Write(byte[] bytes, bool last)
    {
        if (bytes.Length % WaveFormat.BlockAlign != 0)
            throw new ArgumentException("Expected whole audio frames.", nameof(bytes));

        lock (_buffer)
        {
            if (_complete || IsEnded) return;
            int offset = 0;
            while (offset < bytes.Length)
            {
                while (_buffer.Count == _buffer.MaxLength && !IsEnded)
                    Monitor.Wait(_buffer);
                if (IsEnded) return;

                offset += _buffer.Write(bytes, offset, bytes.Length - offset);
                // Start draining even if the first callback alone exceeds capacity.
                _ready.TrySetResult();
                Monitor.PulseAll(_buffer);
            }

            _complete = last;
            Monitor.PulseAll(_buffer);
            if (last && !_ready.Task.IsCompleted)
                End(); // All callbacks were empty. Don't open an output device.
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        lock (_buffer)
        {
            if (IsEnded) return 0;
            int read = _buffer.Read(buffer, offset, count);
            if (read > 0) Monitor.Pulse(_buffer);
            if (_complete) return read;

            // Temporary starvation must not signal EOF while synthesis is in progress.
            Array.Clear(buffer, offset + read, count - read);
            return count;
        }
    }

    // A file has no playback clock. Block on underruns, never insert device silence.
    internal void DrainTo(Stream file, CancellationToken cancellation)
    {
        using var registration = cancellation.Register(() => End());
        var bytes = new byte[WaveFormat.BlockAlign * 4096];
        while (true)
        {
            int size;
            lock (_buffer)
            {
                while (_buffer.Count == 0 && !_complete && !IsEnded)
                    Monitor.Wait(_buffer);
                cancellation.ThrowIfCancellationRequested();
                if (IsEnded && _ended.Task.GetAwaiter().GetResult() is { } error)
                    ExceptionDispatchInfo.Throw(error);
                size = _buffer.Read(bytes, 0, bytes.Length);
                if (size == 0) return;
                Monitor.PulseAll(_buffer);
            }
            file.Write(bytes, 0, size);
        }
    }

    public async Task PlayAsync(Func<IWavePlayer> createPlayer, Action onStarted)
    {
        await _ready.Task;
        if (!IsEnded)
        {
            _player = createPlayer();
            _player.PlaybackStopped += OnPlaybackStopped;
            _player.Init(this);
            _player.Play();
            onStarted();
        }

        // Reading the last bytes only transfers them to the device. Wait for its drain.
        if (await _ended.Task is { } error)
            ExceptionDispatchInfo.Throw(error);
    }

    public void Pause()
    {
        if (!IsEnded && _player is { PlaybackState: PlaybackState.Playing } player)
            player.Pause();
    }

    public void Resume()
    {
        // WASAPI can reach Stopped before its posted PlaybackStopped event arrives.
        // Calling Play from Stopped would launch another playback thread.
        if (IsPaused) _player!.Play();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e) => End(e.Exception);

    public void End(Exception? error = null)
    {
        lock (_buffer)
        {
            if (IsEnded) return;
            try
            {
                // The worker checks job state as soon as Write returns. Cancel before
                // releasing it, even if the player stopped with a full queue.
                if (!_complete) _cancelJob?.Invoke();
            }
            finally
            {
                _cancelJob = null;
                _ended.TrySetResult(error);
                _ready.TrySetResult();
                Monitor.PulseAll(_buffer);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            End();
        }
        finally
        {
            if (_player is { } player)
            {
                _player = null;
                player.PlaybackStopped -= OnPlaybackStopped;
                player.Dispose();
            }
        }
    }
}
