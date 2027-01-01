# DictationTool

A local Windows document reader. Listen with the Kokoro voice or an installed Windows voice, review what will be spoken and save one section as a WAV. Kokoro loads at startup when its model is on this PC. The editor opens without downloading anything.

## Read a draft

1. Paste text or press **Ctrl+O** to open a UTF-8 text or Markdown file. Ctrl+Z restores the previous draft. Opening a document leaves its source file unchanged.
2. Choose the full document or a section. Markdown headings with one to six leading # characters and a following space or tab start sections. Text before the first heading becomes an introduction. The selector is enabled when at least two sections are present.
3. Check the spoken preview. It expands numbers and common technical terms, simplifies links and handles lists and tables. Fenced code is skipped by default. Clear **Skip code blocks** for a short description. Backticks and tildes are supported, including longer fences. An unfinished block hides the rest of the draft. This is a reading aid with limited Markdown support.
4. Select a voice and press **Ctrl+Enter**. Pause or resume as needed. **Escape** stops playback or cancels an export. Choose **Save WAV** to write a new file. Existing files are preserved.

## Features

- Windows voices from [System.Speech](https://learn.microsoft.com/en-us/dotnet/api/system.speech.synthesis.speechsynthesizer) and optional [Kokoro](https://github.com/hexgrad/kokoro) neural speech on CPU
- Background preparation after a pause in typing. Replay or change voices without normalizing the document again.
- Streaming playback uses shared-mode WASAPI. Audio starts with the first available samples. A two-second queue slows synthesis when playback falls behind or is paused.
- Multiple English voices (US & UK, male & female)
- Adjustable speech speed (0.5x–2.0x). Windows voice steps approximate the displayed multiplier.
- Play / Pause / Stop controls

## Requirements

- Windows with the .NET 10 desktop runtime, or a self-contained Windows build
- A compatible installed Windows speech voice for offline playback without weights. Preview works without a voice.
- Kokoro loads at every start if its model is next to the executable, in the working directory where earlier builds saved it, or in the cache below. Press Escape while it loads to use a Windows voice instead. Put your own compatible `kokoro.onnx` next to the executable to use it offline.
- If no model is found, **Load Kokoro** downloads the [v2.0.0 release of the model files](https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/tag/v2.0.0). It checks the size and SHA-256 of the 325.5 MB model before saving it in `%LOCALAPPDATA%\DictationTool\Kokoro-v1`. Stop cancels the transfer. If the cached file is damaged, move it aside before retrying. Synthesis runs locally.

## One-shot export

The executable accepts an input document and a new WAV path without opening a window or using the speakers.

```text
DictationTool.exe --export "draft.md" "section two.wav" --section 2
```

- Omit `--section` or use 0 for the full document. Positive numbers match the selector. This mode skips fenced code.
- The first installed Windows voice is the default. Choose another with `--voice "Microsoft David"` if installed.
- For Kokoro, supply a compatible local model with `--model "kokoro.onnx" --voice af_heart`. The command never downloads a model.
- Exit 0 means saved, 1 means a runtime or write failure, 2 means bad arguments or a missing section, 3 means the output exists, 4 means missing input or unusable text and 5 means the requested voice is unavailable.
- The file writer waits for samples during a stall. Store private exports locally. Anyone with the WAV can hear the text.

## Build & Run

Use a .NET 10 SDK with Windows Desktop components. Keep the published voices folder beside the executable. Self-contained publishing includes the runtime and English voice files. The optional Kokoro model is separate.

```
dotnet run --project DictationTool.csproj
dotnet publish DictationTool.csproj -c Release -r win-x64 --self-contained true
```

## Tests

The default suite uses synthetic text, temporary files, in-memory audio, a fake player and a hidden WPF editor. After package restore, it needs no network, model or speakers.

```
dotnet run --project DictationTool.Tests
```

Optional tests write samples or render the controls without playing sound. Use new WAV names and an existing scratch folder.

```
dotnet run --project DictationTool.Tests -- --speech-file windows.wav
dotnet run --project DictationTool.Tests -- --kokoro-file kokoro.onnx kokoro.wav
dotnet run --project DictationTool.Tests -- --preview .\scratch
```

The separate `--live` smoke test may download weights, use a speaker and write a test WAV.

## Dependencies

- [KokoroSharp.CPU](https://github.com/Lyrcaxis/KokoroSharp) — .NET wrapper for the Kokoro TTS model
- [ONNX Runtime](https://onnxruntime.ai/docs/get-started/with-csharp.html) for inference
- [System.Speech](https://www.nuget.org/packages/System.Speech/10.0.16) for installed voices
- [NAudio](https://github.com/naudio/NAudio) for shared-mode WASAPI playback and WAV writing
