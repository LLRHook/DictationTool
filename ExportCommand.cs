using System.Globalization;
using System.IO;
using System.Text;

namespace DictationTool;

/// <summary>One local document in, one new PCM WAV out. Never downloads a model.</summary>
internal static class ExportCommand
{
    internal sealed record Request(string Source, string Output, int Section, string? Voice, string? Model);

    internal static Request? Parse(string[] args)
    {
        if (args.Length < 3 || args[0] != "--export" || args.Length % 2 == 0 ||
            string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2]) ||
            !args[2].EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return null;

        int section = 0;
        string? voice = null, model = null;
        var seen = new HashSet<string>();
        for (int i = 3; i < args.Length; i += 2)
        {
            string flag = args[i], value = args[i + 1];
            if (!seen.Add(flag) || string.IsNullOrWhiteSpace(value)) return null;
            switch (flag)
            {
                case "--section":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out section))
                        return null;
                    break;
                case "--voice": voice = value; break;
                case "--model": model = value; break;
                default: return null;
            }
        }
        return new Request(args[1], args[2], section, voice, model);
    }

    public static int Run(string[] args)
    {
        var request = Parse(args);
        if (request is null) return 2;
        try
        {
            if (File.Exists(request.Output)) return 3;
            if (!File.Exists(request.Source) ||
                (request.Model is not null && !File.Exists(request.Model))) return 4;
            string source = File.ReadAllText(request.Source, new UTF8Encoding(false, true));
            if (source.Contains('\0')) return 4;
            var document = ReviewDocument.Parse(source, true);
            if (request.Section >= document.Choices.Length) return 2;
            string spoken = document.Speakable(request.Section);
            if (string.IsNullOrWhiteSpace(spoken)) return 4;

            if (request.Model is null)
            {
                var name = WindowsNarrator.Voices().FirstOrDefault(n => request.Voice is null ||
                    string.Equals(n, request.Voice, StringComparison.OrdinalIgnoreCase));
                if (name is null) return 5;
                WindowsNarrator.Save(request.Output, spoken, name, 1);
            }
            else
            {
                using var narrator = new KokoroNarrator(Path.GetFullPath(request.Model));
                var voice = KokoroNarrator.Voices().FirstOrDefault(v => request.Voice is null ||
                    string.Equals(v.Name, request.Voice, StringComparison.OrdinalIgnoreCase));
                if (voice is null) return 5;
                narrator.Save(request.Output, spoken, voice, 1, CancellationToken.None);
            }
            return 0;
        }
        catch (DecoderFallbackException) { return 4; }
        catch (Exception) { return 1; }
    }
}
