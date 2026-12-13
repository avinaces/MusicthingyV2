using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using Musicthingy.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Musicthingy.Services.LyricsClient;

namespace Musicthingy.Views;

public partial class EditLyricsForm : ObservableObject
{
    [ObservableProperty] public partial string LyricsText { get; set; } = string.Empty;

    /// <summary>
    /// ROUND 14.2: the raw LRCLIB lyricsfile (word-synced YAML) captured by the
    /// tab's online search - empty when the fetch was not word-synced. The
    /// sheet's save writes it onto the track; a manual text edit without a new
    /// search preserves whatever the track already had (the property starts at
    /// the track's current file, not blank).
    /// ROUND 15: now also the two-way edit surface of the new YAML pane - see
    /// LyricsFileText's own setter notes for the paste-own flow.
    /// </summary>
    [ObservableProperty] public partial string LyricsFileText { get; set; } = string.Empty;

    [ObservableProperty] public partial string SearchTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string SearchArtist { get; set; } = string.Empty;
    [ObservableProperty] public partial string TrackUrl { get; set; } = string.Empty;

    public TimeSpan? Duration { get; init; }

    // ===================== ROUND 15: advanced search state =====================
    // The old editor ran one silent automatic fetch and overwrote the text -
    // the user could not see WHICH records existed, which one won, or why (the
    // "weird version where each line is a different language" report: a
    // bilingual record won and there was no way to inspect the alternatives).
    // The remake searches through SearchCandidatesAsync and lists EVERY
    // candidate with its badges, score and preview; picking one is the user's
    // call. The word-synced YAML rides on each candidate and can be inspected,
    ///  edited or replaced outright (paste-own).
    [ObservableProperty] public partial bool IsSearching { get; set; }
    [ObservableProperty] public partial bool HasSearched { get; set; }
    [ObservableProperty] public partial string SearchStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial LyricsCandidate? SelectedCandidate { get; set; }
    [ObservableProperty] public partial bool ShowCandidates { get; set; }

    /// <summary>Every LRCLIB record found for the current query, ranked by
    /// the same confidence the automatic fetch uses. Display projections of
    /// the same records (preview text) live in CandidateViews, kept in sync
    /// by the search.</summary>
    public ObservableCollection<LyricsCandidate> Candidates { get; } = new();
    public ObservableCollection<LyricsCandidateViewModel> CandidateViews { get; } = new();

    /// <summary>
    /// ROUND 15: the word-synced YAML edit pane. Editing here VALIDATES on
    /// the fly (a status line under the editor), so pasting a custom
    /// lyricsfile gives immediate feedback instead of a silent fallback to
    /// the LRC text on the next track load. Clearing the pane removes word
    /// sync for the track (back to line-synced LRC).
    /// </summary>
    [ObservableProperty]
    public partial string LyricsFileEdit { get; set; } = string.Empty;

    [ObservableProperty] public partial string LyricsFileStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial bool LyricsFileValid { get; set; }
    [ObservableProperty] public partial bool IsYamlPaneOpen { get; set; }

    private CancellationTokenSource? _searchCts;
    private LyricsCandidate? _appliedCandidate;

    public EditLyricsForm(string initialLyrics, string defaultTitle, string defaultArtist,
        string trackUrl = "", TimeSpan? duration = null, string initialLyricsFile = "")
    {
        LyricsText = initialLyrics ?? string.Empty;
        LyricsFileText = initialLyricsFile ?? string.Empty;
        LyricsFileEdit = LyricsFileText;
        SyncYamlStatus(LyricsFileEdit);
        SearchTitle = defaultTitle ?? string.Empty;
        SearchArtist = defaultArtist ?? string.Empty;
        TrackUrl = trackUrl ?? string.Empty;
        Duration = duration is { } d && d > TimeSpan.Zero ? d : null;
    }

    partial void OnLyricsFileEditChanged(string value)
    {
        // The edit pane is the source of truth while it is being used; a
        // candidate pick (ApplyCandidate) also writes through here, so the
        // status line tracks every path.
        LyricsFileText = value ?? string.Empty;
        SyncYamlStatus(value);
    }

    /// <summary>Validates the YAML pane against the same parser the app uses
    /// on track load, and updates the status line. A document with too few
    /// timed lines or no word sync reads as INVALID (it would fall back to
    /// the LRC text) - the message says which.</summary>
    private void SyncYamlStatus(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            LyricsFileStatus = "No word-synced file - the lyrics above are used as-is (line-synced).";
            LyricsFileValid = false;
            return;
        }

        var doc = LyricsFileParser.Parse(yaml);
        if (doc == null)
        {
            LyricsFileStatus = "Not a readable lyricsfile - it will be ignored.";
            LyricsFileValid = false;
            return;
        }

        if (!doc.HasWordSync)
        {
            LyricsFileStatus = $"Parsed {doc.Lines.Count} lines, but none carry word timings - it will be ignored.";
            LyricsFileValid = false;
            return;
        }

        int wordCount = doc.Lines.Sum(l => l.Words.Count);
        LyricsFileStatus = $"Valid word-synced file: {doc.Lines.Count} lines, {wordCount} words"
            + (doc.Language is { Length: > 0 } lang ? $" (language: {lang})" : "");
        LyricsFileValid = true;
    }

    /// <summary>
    /// ROUND 15: one line of LRC from a parsed lyricsfile, for the
    /// "Generate LRC from YAML" button - the karaoke YAML carries per-line
    /// starts the LRC text does not, so a word-synced record can seed a
    /// correct line-synced file too. Interpolated lines keep the line text.
    /// </summary>
    private static string BuildLrcFromDocument(LyricsFileDocument doc)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var line in doc.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text))
                continue;
            double ms = line.Start.TotalMilliseconds;
            int minutes = (int)line.Start.TotalMinutes;
            int seconds = line.Start.Seconds;
            sb.Append($"[{minutes:D2}:{seconds:D2}.{(int)(ms % 1000):D3}] {line.Text.Trim()}")
              .Append('\n');
        }
        return sb.ToString();
    }

    [RelayCommand]
    private async Task SearchOnlineAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchTitle))
            return;

        // A newer search supersedes the one in flight.
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        IsSearching = true;
        HasSearched = true;
        ShowCandidates = true;
        SelectedCandidate = null;
        SearchStatus = "Searching LRCLIB…";

        try
        {
            var found = await LyricsClient.SearchCandidatesAsync(
                SearchTitle, SearchArtist, Duration, cts.Token);

            if (cts.IsCancellationRequested)
                return;

            Candidates.Clear();
            CandidateViews.Clear();
            foreach (var candidate in found)
            {
                Candidates.Add(candidate);
                CandidateViews.Add(new LyricsCandidateViewModel { Record = candidate });
            }

            SearchStatus = found.Count == 0
                ? "No records found - try adjusting the title or artist."
                : $"{found.Count} record{(found.Count == 1 ? "" : "s")} found - ranked by match confidence. Tap one to preview and apply.";

            // Auto-preview the top-ranked candidate: the list is scrolled to
            // it and its details are already visible (the old single-shot
            // search's convenience, without its blindness).
            if (found.Count > 0)
                SelectedCandidate = found[0];
        }
        catch (Exception ex)
        {
            SearchStatus = $"Search failed: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                IsSearching = false;
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Applies the selected candidate: text + (when word-synced) its YAML into
    /// the edit panes. Choosing a candidate the automatic search would not have
    /// picked is exactly the point of the list.
    /// </summary>
    [RelayCommand]
    private void ApplyCandidate(LyricsCandidate? candidate)
    {
        if (candidate == null)
            return;

        SelectedCandidate = candidate;
        _appliedCandidate = candidate;

        string? text = candidate.SyncedLyrics ?? candidate.PlainLyrics;
        if (!string.IsNullOrWhiteSpace(text))
            LyricsText = text;

        // The candidate's YAML goes into BOTH the stored text and the edit
        // pane (the pane's setter re-validates and updates the status line).
        LyricsFileEdit = candidate.LyricsFile ?? string.Empty;
        IsYamlPaneOpen = candidate.WordSynced;

        SearchStatus = candidate.WordSynced
            ? $"Applied: {candidate.TrackName} - {candidate.ArtistName} (word-synced)."
            : $"Applied: {candidate.TrackName} - {candidate.ArtistName}.";
    }

    /// <summary>Opens/closes the YAML pane; reopening re-syncs it with the
    /// stored file (an edit elsewhere may have superseded the pane).</summary>
    [RelayCommand]
    private void ToggleYamlPane()
    {
        IsYamlPaneOpen = !IsYamlPaneOpen;
        if (IsYamlPaneOpen)
        {
            LyricsFileEdit = LyricsFileText;
            SyncYamlStatus(LyricsFileEdit);
        }
    }

    /// <summary>Generates LRC text from the YAML pane's word-synced file (see
    /// BuildLrcFromDocument) and writes it into the lyrics editor.</summary>
    [RelayCommand]
    private void GenerateLrcFromYaml()
    {
        var doc = LyricsFileParser.Parse(LyricsFileText);
        if (doc is not { HasWordSync: true })
        {
            SearchStatus = "The YAML pane does not hold a valid word-synced file - nothing to generate from.";
            return;
        }

        LyricsText = BuildLrcFromDocument(doc);
        SearchStatus = $"Generated line-synced LRC from the YAML ({doc.Lines.Count} timed lines).";
    }

    /// <summary>The old tab's "Search Online (Auto)" behavior, preserved as a
    /// one-tap convenience: fetches through the automatic tiers (which hunt
    /// word sync) and applies the winner, then lists the candidates so the
    /// choice can still be inspected and changed afterwards.</summary>
    [RelayCommand]
    private async Task QuickSearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchTitle))
            return;

        IsSearching = true;
        try
        {
            var fetched = await LyricsClient.FetchLyricsAsync(
                TrackUrl, SearchTitle, SearchArtist, preferTimed: true, Duration);
            string? foundLyrics = fetched?.Lyrics;

            if (!string.IsNullOrWhiteSpace(foundLyrics))
            {
                LyricsText = foundLyrics;
                LyricsFileEdit = fetched?.LyricsFile ?? string.Empty;
                _appliedCandidate = null;
                SearchStatus = fetched?.LyricsFile != null
                    ? "Automatic search applied a word-synced record."
                    : "Automatic search applied a record (line-synced).";
            }
            else
            {
                SearchStatus = "Automatic search found nothing - use the advanced search to see all records.";
            }
        }
        catch (Exception ex)
        {
            SearchStatus = $"Automatic search failed: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }
}

public partial class EditTrackLyricsTab : ContentView
{
    public EditTrackLyricsTab()
    {
        InitializeComponent();

#if WINDOWS
        LyricsEditor.FontFamily = "Consolas";
#endif
    }
}

/// <summary>
/// ROUND 15: display projection of one candidate row - carries the record plus
/// the first lines of its lyrics for the list preview (the raw record is kept
/// intact on Apply; this is a read-only view shape for the template).
/// </summary>
public sealed class LyricsCandidateViewModel
{
    public required LyricsCandidate Record { get; init; }
    public string PreviewText => PreviewOf(Record.SyncedLyrics ?? Record.PlainLyrics);
    public string SourceLine => Record.Source
        + (Record.DurationSeconds is { } secs ? $" · {TimeSpan.FromSeconds(secs):m\\:ss}" : "");

    private static string PreviewOf(string? lyrics)
    {
        if (string.IsNullOrWhiteSpace(lyrics))
            return "(no lyrics preview)";

        // Strip LRC tags for a clean reading preview.
        string stripped = System.Text.RegularExpressions.Regex.Replace(
            lyrics, @"^\[[0-9:.]+\]\s*", "", System.Text.RegularExpressions.RegexOptions.Multiline);
        string[] lines = stripped.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string preview = string.Join("\n", lines.Take(3)).Trim();
        return preview.Length == 0 ? "(no lyrics preview)" : preview;
    }
}
