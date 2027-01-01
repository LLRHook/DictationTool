using System.Text;

namespace DictationTool;

/// <summary>A snapshot of the editor. All section text stays in memory.</summary>
internal sealed class ReviewDocument
{
    private sealed class Section(string title, string body, int offset)
    {
        public string Title { get; } = title;
        public int Offset { get; } = offset;
        public Lazy<string> Spoken { get; } = new(() => TextNormalizer.Normalize(body).Trim());
    }

    private readonly List<Section> _sections;
    private string? _whole;

    private ReviewDocument(List<Section> sections, int codeBlocks)
    {
        _sections = sections;
        CodeBlocks = codeBlocks;
        Choices = sections.Count <= 1
            ? ["Whole document"]
            : ["Whole document", .. sections.Select((s, i) => $"{i + 1}. {s.Title}")];
    }

    public int CodeBlocks { get; }
    public string[] Choices { get; }

    public int Offset(int choice) => choice == 0 ? 0 : _sections[choice - 1].Offset;

    // Index zero is always the full document. Preview and playback share one result.
    public string Speakable(int choice, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(choice);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(choice, Choices.Length);
        if (choice > 0) return _sections[choice - 1].Spoken.Value;
        if (_whole is not null) return _whole;
        if (_sections.Count == 1) return _whole = _sections[0].Spoken.Value;
        var text = new StringBuilder();
        foreach (var section in _sections)
        {
            cancellation.ThrowIfCancellationRequested();
            var next = section.Spoken.Value;
            if (next.Length == 0) continue;
            if (text.Length > 0) text.Append("\n\n");
            text.Append(next);
        }
        return _whole = text.ToString();
    }

    public static ReviewDocument Parse(string input, bool skipFences, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var sections = new List<Section>();
        var body = new StringBuilder();
        string title = "Introduction";
        char fence = default;
        int fenceLength = 0, codeBlocks = 0, offset = 0;
        void Finish()
        {
            string raw = body.ToString().Trim();
            if (raw.Length != 0) sections.Add(new Section(title, raw, offset));
            body.Clear();
        }

        foreach (var source in input.AsSpan().EnumerateLines())
        {
            cancellation.ThrowIfCancellationRequested();
            var line = source.TrimStart(' ');
            bool markerAllowed = source.Length - line.Length <= 3;
            if (fenceLength != 0)
            {
                if (markerAllowed && Run(line, fence) >= fenceLength && line.TrimStart(fence).Trim().IsEmpty)
                {
                    fenceLength = 0;
                    body.Append('\n');
                }
                continue;
            }

            if (markerAllowed && line.Length >= 3 && line[0] is '`' or '~')
            {
                int length = Run(line, line[0]);
                if (length >= 3 && (line[0] != '`' || !line[length..].Contains('`')))
                {
                    fence = line[0];
                    fenceLength = length;
                    codeBlocks++;
                    if (!skipFences)
                    {
                        // Announce a fenced block without ever speaking its contents.
                        var language = line[length..].Trim();
                        int i = 0;
                        while (i < language.Length && i < 32 && char.IsAsciiLetterOrDigit(language[i])) i++;
                        body.Append(TextNormalizer.DescribeCodeBlocks($"```{language[..i]}\n...\n```"));
                        body.Append('\n');
                    }
                    continue;
                }
            }

            int hashes = markerAllowed ? Run(line, '#') : 0;
            if (hashes is > 0 and <= 6 && hashes < line.Length && line[hashes] is ' ' or '\t')
            {
                var heading = line[hashes..].Trim();
                var noSuffix = heading.TrimEnd('#');
                if (!noSuffix.IsEmpty && noSuffix.Length < heading.Length && char.IsWhiteSpace(noSuffix[^1]))
                    heading = noSuffix.TrimEnd();
                if (heading.Length != 0)
                {
                    Finish();
                    input.AsSpan().Overlaps(source, out offset);
                    title = heading.ToString();
                    body.Append(heading).Append('\n');
                    continue;
                }
            }
            body.Append(source).Append('\n');
        }
        Finish();
        return new ReviewDocument(sections, codeBlocks);
    }

    private static int Run(ReadOnlySpan<char> text, char marker)
    {
        int i = 0;
        while (i < text.Length && text[i] == marker) i++;
        return i;
    }
}
