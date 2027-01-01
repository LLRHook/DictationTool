using System.IO;
using NAudio.Wave;

namespace DictationTool;

internal static class AudioExport
{
    internal static void Save(string destination, WaveFormat format, CancellationToken cancellation,
                              Action<WaveFileWriter> render)
    {
        cancellation.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(destination);
        if (File.Exists(path)) throw new IOException("Choose a new WAV file name.");
        string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        // Publish a fresh WAV only after its length and header are final.
        using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (var writer = new WaveFileWriter(file, format))
            {
                render(writer);
                cancellation.ThrowIfCancellationRequested();
                if (writer.Length == 0) throw new InvalidDataException("The voice produced no audio.");
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temp, path);
        }
        finally
        {
            file.Dispose();
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
