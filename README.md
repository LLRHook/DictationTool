# DictationTool

A Windows desktop app that reads text aloud using the [Kokoro](https://github.com/hexgrad/kokoro) text-to-speech model. Paste or type text, pick a voice, and hit Play.

## Features

- Offline TTS powered by Kokoro (ONNX, runs on CPU)
- Background text preparation keeps the window responsive while a document is normalized and split into segments.
- Streaming playback uses shared-mode WASAPI. Audio starts with the first available samples. A two-second queue slows synthesis when playback falls behind or is paused.
- Multiple English voices (US & UK, male & female)
- Adjustable speech speed (0.5x–2.0x)
- Play / Pause / Stop controls

## Requirements

- Windows 10+ with .NET 10
- ~310 MB for the Kokoro ONNX model (downloaded automatically by KokoroSharp on first run)

## Build & Run

```
dotnet run
```

## Tests

The default suite uses synthetic text, in-memory bytes and a fake player. Once NuGet packages are restored, it needs no network, model, audio device or WAV file.

```
dotnet run --project DictationTool.Tests
```

The optional `--live` argument runs the model smoke checks instead. These may download the model, play sound and write a WAV file.

## Dependencies

- [KokoroSharp.CPU](https://github.com/Lyrcaxis/KokoroSharp) — .NET wrapper for the Kokoro TTS model
- [NAudio](https://github.com/naudio/NAudio) — Audio playback (transitive via KokoroSharp)
