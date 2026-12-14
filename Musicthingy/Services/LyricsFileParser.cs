using System.Globalization;

namespace Musicthingy.Services;

// ===================== LRCLIB Lyricsfile (word-synced lyrics) =====================
// LRCLIB's /api/get (and /api/search) return a "lyricsfile" field: a raw YAML
// document with per-WORD timings (https://lrclib.net/lyricsfile). When the
// document has word-level timings the record also carries hasWordSync: true.
//
// This parser reads the documented subset of YAML that LRCLIB emits - a
// fixed-shape document:
//
//   version: '1.0'
//   metadata:
//     title: ...            (single-quoted, '' escape)
//     artist: ...
//     album: '...'
//     duration_ms: 513006
//     instrumental: false
//     language: fr
//   lines:
//   - text: Continuer à t'aimer, continuer de peindre
//     start_ms: 135130
//     end_ms: 142940
//     words:
//     - text: 'Continuer '
//       start_ms: 135130
//   plain: |-
//     ...
//
// A hand-rolled focused parser instead of a YAML dependency: the shape is
// fixed by the producer, the app ships no YAML library, and a malformed or
// future-evolved document must degrade to "no word sync" (null), never throw.

/// <summary>One timed word inside a lyricsfile line. Start is absolute.</summary>
public sealed class LyricsFileWord
{
    public string Text { get; set; } = string.Empty;

    /// <summary>Materialized absolute start (from the raw milliseconds).</summary>
    public TimeSpan Start { get; set; }

    // Raw value while parsing; -1 = absent/unparseable (word is dropped).
    internal long StartMsValue = -1;
}

/// <summary>One timed line; Words is empty for line-synced-only content.</summary>
public sealed class LyricsFileLine
{
    public string Text { get; set; } = string.Empty;

    /// <summary>Materialized absolute start (from the raw milliseconds).</summary>
    public TimeSpan Start { get; set; }

    /// <summary>Materialized absolute end (0 when the document gave none).</summary>
    public TimeSpan End { get; set; }

    public List<LyricsFileWord> Words { get; } = new();

    // Raw values while parsing; -1 = absent/unparseable.
    internal long StartMs = -1;
    internal long EndMs = -1;
}

/// <summary>Parsed lyricsfile document. HasWordSync is true only when at
/// least one line carries word timings that tile its text exactly.</summary>
public sealed class LyricsFileDocument
{
    public string? Version { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? Language { get; set; }
    public long DurationMs { get; set; }
    public bool Instrumental { get; set; }
    public List<LyricsFileLine> Lines { get; } = new();
    public bool HasWordSync { get; set; }
}

public static class LyricsFileParser
{
    /// <summary>
    /// Parses a lyricsfile YAML document. Returns null when nothing usable
    /// was found (not YAML-shaped, no timed lines) - callers fall back to the
    /// plain LRC text. Never throws on malformed input.
    /// </summary>
    public static LyricsFileDocument? Parse(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            return null;

        var textLines = yaml.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');

        string? version = null;
        string? title = null, artist = null, album = null, language = null;
        long durationMs = 0;
        bool instrumental = false;
        var docLines = new List<LyricsFileLine>();
        LyricsFileLine? curLine = null;
        LyricsFileWord? curWord = null;
        var mode = Mode.Top;
        int plainKeyIndent = 0;
        bool sawLines = false;

        void FinishWord()
        {
            if (curWord != null)
            {
                curLine?.Words.Add(curWord);
                curWord = null;
            }
        }

        void FinishLine()
        {
            FinishWord();
            if (curLine != null)
            {
                docLines.Add(curLine);
                curLine = null;
            }
        }

        for (int i = 0; i < textLines.Length; i++)
        {
            string raw = textLines[i];
            string stripped = raw.Trim();
            int indent = raw.Length - raw.TrimStart(' ').Length;
            if (indent < raw.Length && raw[indent] == '\t')
                continue; // tab indentation: defensive skip (LRCLIB emits spaces)

            if (stripped.Length == 0 || stripped.StartsWith('#'))
                continue;

            if (mode == Mode.Plain)
            {
                // Block scalar body: skip everything deeper than its key.
                if (indent > plainKeyIndent)
                    continue;
                mode = Mode.Top; // dedented line: fall through and reprocess
            }

            switch (mode)
            {
                case Mode.Top:
                {
                    if (indent != 0)
                        continue; // stray deeper line at top level: ignore
                    if (stripped.StartsWith("- "))
                    {
                        if (!sawLines)
                            continue; // list item without a known list: ignore
                        FinishLine();
                        curLine = new LyricsFileLine();
                        ReadTextFieldOnDash(stripped.AsSpan(2), curLine);
                        mode = Mode.Line;
                        continue;
                    }
                    int colon = stripped.IndexOf(':');
                    if (colon < 0)
                        continue;
                    string key = stripped[..colon].Trim();
                    string rest = stripped[(colon + 1)..];
                    if (key == "metadata" && rest.Trim().Length == 0) { mode = Mode.Meta; continue; }
                    if (key == "lines" && rest.Trim().Length == 0) { sawLines = true; mode = Mode.Line; continue; }
                    if (key == "plain") { plainKeyIndent = 0; mode = Mode.Plain; continue; }
                    if (key == "version")
                    {
                        var v = ParseScalar(rest);
                        if (v.Ok) version = v.Value;
                        continue;
                    }
                    continue;
                }
                case Mode.Meta:
                {
                    if (indent == 0) { mode = Mode.Top; i--; continue; }
                    int colon = stripped.IndexOf(':');
                    if (colon < 0)
                        continue;
                    string key = stripped[..colon].Trim();
                    string rest = stripped[(colon + 1)..];
                    switch (key)
                    {
                        case "title" or "artist" or "album" or "language":
                            var sv = ParseScalar(rest);
                            if (!sv.Ok) continue;
                            if (key == "title") title = sv.Value;
                            else if (key == "artist") artist = sv.Value;
                            else if (key == "album") album = sv.Value;
                            else language = sv.Value;
                            break;
                        case "duration_ms":
                            durationMs = ParseLong(rest) ?? 0;
                            break;
                        case "instrumental":
                            instrumental = ParseBool(rest) ?? false;
                            break;
                    }
                    continue;
                }
                case Mode.Line:
                {
                    if (stripped.StartsWith("- ") && indent == 0)
                    {
                        FinishLine();
                        curLine = new LyricsFileLine();
                        ReadTextFieldOnDash(stripped.AsSpan(2), curLine);
                        continue;
                    }
                    if (indent == 0 || (stripped.StartsWith("- ") && indent <= 2))
                    {
                        FinishLine();
                        if (indent == 0) { mode = Mode.Top; i--; }
                        else { mode = Mode.Words; i--; }
                        continue;
                    }
                    if (indent == 2 && curLine != null)
                    {
                        int colon = stripped.IndexOf(':');
                        if (colon < 0)
                            continue;
                        string key = stripped[..colon].Trim();
                        string rest = stripped[(colon + 1)..];
                        if (key == "start_ms") curLine.StartMs = ParseLong(rest) ?? -1;
                        else if (key == "end_ms") curLine.EndMs = ParseLong(rest) ?? -1;
                        else if (key == "words" && rest.Trim().Length == 0) mode = Mode.Words;
                        continue;
                    }
                    continue;
                }
                case Mode.Words:
                {
                    if (stripped.StartsWith("- ") && indent == 2)
                    {
                        FinishWord();
                        curWord = new LyricsFileWord();
                        ReadWordTextFieldOnDash(stripped.AsSpan(2), curWord);
                        continue;
                    }
                    if (indent <= 1 || (indent == 2 && !stripped.StartsWith("- ")))
                    {
                        FinishWord();
                        if (indent == 0) { FinishLine(); mode = Mode.Top; }
                        else mode = Mode.Line;
                        i--;
                        continue;
                    }
                    if (indent >= 4 && curWord != null)
                    {
                        int colon = stripped.IndexOf(':');
                        if (colon < 0)
                            continue;
                        string key = stripped[..colon].Trim();
                        string rest = stripped[(colon + 1)..];
                        if (key == "start_ms") curWord.StartMsValue = ParseLong(rest) ?? -1;
                        continue;
                    }
                    continue;
                }
            }
        }

        FinishLine();

        if (docLines.Count == 0)
            return null;

        // Untimed lines cannot participate in a synced list: drop them.
        docLines.RemoveAll(l => l.StartMs < 0);

        // Defensive ordering. List.Sort is UNSTABLE for equal timestamps, so
        // tied lines/words could swap order between loads (the "same lyrics
        // come out in a different order sometimes" report). Order by time and
        // break ties with the original document position.
        var orderedLines = docLines
            .Select((line, index) => (line, index))
            .OrderBy(item => item.line.StartMs)
            .ThenBy(item => item.index)
            .Select(item => item.line)
            .ToList();
        docLines.Clear();
        docLines.AddRange(orderedLines);

        bool hasWordSync = false;
        foreach (var line in docLines)
        {
            line.Start = TimeSpan.FromMilliseconds(line.StartMs);
            if (line.EndMs >= 0)
                line.End = TimeSpan.FromMilliseconds(line.EndMs);

            line.Words.RemoveAll(w => w.StartMsValue < 0);
            var orderedWords = line.Words
                .Select((word, index) => (word, index))
                .OrderBy(item => item.word.StartMsValue)
                .ThenBy(item => item.index)
                .Select(item => item.word)
                .ToList();
            line.Words.Clear();
            line.Words.AddRange(orderedWords);
            foreach (var w in line.Words)
                w.Start = TimeSpan.FromMilliseconds(w.StartMsValue);

            // Word-sync validity: word timings exist AND tile the line text
            // exactly (concatenated word texts == line text). On any mismatch
            // the line falls back to plain line sync - a karaoke fill over a
            // misaligned tile would look worse than no karaoke.
            if (line.Words.Count > 0)
            {
                string joined = string.Concat(line.Words.Select(w => w.Text));
                if (joined == line.Text)
                    hasWordSync = true;
                else
                    line.Words.Clear();
            }
        }

        if (docLines.Count == 0)
            return null;

        var document = new LyricsFileDocument
        {
            Version = version,
            Title = title,
            Artist = artist,
            Album = album,
            Language = language,
            DurationMs = durationMs,
            Instrumental = instrumental,
            HasWordSync = hasWordSync,
        };
        document.Lines.AddRange(docLines); // Lines is get-only (built once at parse)
        return document;
    }

    private enum Mode { Top, Meta, Line, Words, Plain }

    // ---------- internals ----------

    /// <summary>"- text: VALUE" - read the text field off a dash line onto a
    /// fresh line. Any other first key is ignored (the spec fixes text).</summary>
    private static void ReadTextFieldOnDash(ReadOnlySpan<char> body, LyricsFileLine line)
    {
        string s = body.ToString();
        int colon = s.IndexOf(':');
        if (colon < 0)
            return;
        if (!s[..colon].Trim().Equals("text", StringComparison.Ordinal))
            return;
        var v = ParseScalar(s[(colon + 1)..]);
        if (v.Ok)
            line.Text = v.Value;
    }

    /// <summary>Same for a word item ("  - text: 'Continuer '").</summary>
    private static void ReadWordTextFieldOnDash(ReadOnlySpan<char> body, LyricsFileWord word)
    {
        string s = body.ToString();
        int colon = s.IndexOf(':');
        if (colon < 0)
            return;
        if (!s[..colon].Trim().Equals("text", StringComparison.Ordinal))
            return;
        var v = ParseScalar(s[(colon + 1)..]);
        if (v.Ok)
            word.Text = v.Value;
    }

    private readonly struct Scalar
    {
        public Scalar(string value, bool ok) { Value = value; Ok = ok; }
        public string Value { get; }
        public bool Ok { get; }
    }

    /// <summary>YAML focused-subset scalar: 'single-quoted' ('' escape),
    /// "double-quoted" (backslash escape), or plain (inline " #..." comment stripped).</summary>
    private static Scalar ParseScalar(string raw)
    {
        string s = raw.Trim();
        if (s.Length == 0)
            return new Scalar(string.Empty, true);

        if (s[0] == '\'')
        {
            var sb = new System.Text.StringBuilder();
            int i = 1;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\'')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\'') { sb.Append('\''); i += 2; continue; }
                    break; // closing quote
                }
                sb.Append(c);
                i++;
            }
            if (i >= s.Length)
                return new Scalar("", false); // unterminated
            if (s[(i + 1)..].Trim().Length > 0)
                return new Scalar("", false); // trailing junk after the closing quote
            return new Scalar(sb.ToString(), true);
        }

        if (s[0] == '"')
        {
            var sb = new System.Text.StringBuilder();
            int i = 1;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\\')
                {
                    if (i + 1 >= s.Length)
                        return new Scalar("", false);
                    char n = s[i + 1];
                    if (n == 'n') { sb.Append('\n'); i += 2; continue; }
                    if (n == 't') { sb.Append('\t'); i += 2; continue; }
                    if (n == '"') { sb.Append('"'); i += 2; continue; }
                    if (n == '\\') { sb.Append('\\'); i += 2; continue; }
                    return new Scalar("", false);
                }
                if (c == '"')
                    break;
                sb.Append(c);
                i++;
            }
            if (i >= s.Length)
                return new Scalar("", false);
            if (s[(i + 1)..].Trim().Length > 0)
                return new Scalar("", false);
            return new Scalar(sb.ToString(), true);
        }

        // Plain scalar: strip an inline comment (whitespace + #).
        int hash = s.IndexOf(" #", StringComparison.Ordinal);
        if (hash >= 0)
            s = s[..hash].TrimEnd();
        return new Scalar(s, true);
    }

    private static long? ParseLong(string raw)
    {
        var v = ParseScalar(raw);
        if (!v.Ok || v.Value.Length == 0)
            return null;
        return long.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms) && ms >= 0
            ? ms
            : null;
    }

    private static bool? ParseBool(string raw)
    {
        var v = ParseScalar(raw);
        if (!v.Ok)
            return null;
        return v.Value.ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            _ => null,
        };
    }
}
