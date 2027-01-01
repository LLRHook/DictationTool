using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace DictationTool;

/// <summary>Kokoro v1.0 weights. A copy on disk loads at startup. Only the Load button can start a transfer.</summary>
internal static class ModelFile
{
    internal const string Url = "https://github.com/Lyrcaxis/KokoroSharpBinaries/releases/download/v2.0.0/kokoro.onnx";
    internal const long Size = 325508342;
    internal const string Digest = "0CFD5E79AAB70A3D8C1A57DC639835110DDB32C9F5FF4FDD1F4DB202EA43BB05";

    private const string FileName = "kokoro.onnx";

    private static string CacheFolder()
    {
        string folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(folder)) throw new IOException("Local app storage is unavailable.");
        return Path.Combine(folder, "DictationTool", "Kokoro-v1");
    }

    /// <summary>The model already on this PC, or null. Never uses the network.</summary>
    internal static Task<string?> FindAsync(CancellationToken token) =>
        FindAsync(AppContext.BaseDirectory, Environment.CurrentDirectory, CacheFolder(), Size, Digest, token);

    internal static async Task<string?> FindAsync(string appFolder, string workingFolder, string cacheFolder,
                                                  long size, string digest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string provided = Path.Combine(appFolder, FileName);
        if (File.Exists(provided)) return provided;

        // Earlier builds saved the model in the working directory. Skip any other file there.
        string earlier = Path.Combine(workingFolder, FileName);
        if (File.Exists(earlier) && await MatchesAsync(earlier, size, digest, token)) return earlier;

        string cached = Path.Combine(cacheFolder, FileName);
        if (!File.Exists(cached)) return null;
        if (await MatchesAsync(cached, size, digest, token)) return cached;
        throw new InvalidDataException("The cached file failed validation. Move it aside before retrying.");
    }

    private static async Task<bool> MatchesAsync(string path, long size, string digest, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return file.Length == size && Convert.ToHexString(await SHA256.HashDataAsync(file, token)) == digest;
    }

    internal static async Task<string> ResolveAsync(IProgress<int> progress, CancellationToken token)
    {
        if (await FindAsync(token) is { } local) return local;

        string cache = CacheFolder();
        string path = Path.Combine(cache, FileName);
        Directory.CreateDirectory(cache);
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        await using var source = await client.GetStreamAsync(Url, token);
        await StoreAsync(source, path, Size, Digest, progress, token);
        return path;
    }

    internal static async Task StoreAsync(Stream source, string path, long size, string digest,
                                         IProgress<int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string partial = path + "." + Guid.NewGuid().ToString("N") + ".part";
        byte[] block = new byte[128 * 1024];
        long received = 0;
        int lastPercent = -1;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                    block.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (output)
            {
                while (true)
                {
                    int read = await source.ReadAsync(block, token);
                    if (read == 0) break;
                    received += read;
                    if (received > size) throw new InvalidDataException("Unexpected model size.");
                    hash.AppendData(block, 0, read);
                    await output.WriteAsync(block.AsMemory(0, read), token);
                    int percent = (int)(received * 100 / size);
                    if (percent != lastPercent) progress?.Report(percent);
                    lastPercent = percent;
                }
            }
            token.ThrowIfCancellationRequested();
            if (received != size || Convert.ToHexString(hash.GetHashAndReset()) != digest)
                throw new InvalidDataException("The model download did not match the release. Please retry.");
            File.Move(partial, path);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }
}
