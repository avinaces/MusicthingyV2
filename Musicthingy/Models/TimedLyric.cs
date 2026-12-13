using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;

namespace Musicthingy.Models;

public partial class TimedLyric : ObservableObject
{
    public TimeSpan Time { get; set; }

    [ObservableProperty]
    public partial string Text { get; set; }

    [ObservableProperty]
    public partial bool IsActive { get; set; }

    /// <summary>
    /// ROUND 14 (word-synced lyrics): per-word timings for this line, from an
    /// LRCLIB lyricsfile. Null (or empty) = the line is line-synced only and
    /// renders as before. Not observable: set once at parse time, read by the
    /// lyrics view's karaoke cursor.
    /// </summary>
    public List<LyricWord>? Words { get; set; }

    /// <summary>Line end from the lyricsfile (0 when the source gave none);
    /// bounds the last word of the line in the karaoke cursor.</summary>
    public TimeSpan End { get; set; }

    partial void OnIsActiveChanged(bool value)
    {
        // When this lyric becomes active, send a message to the UI to scroll to it
        if (value)
        {
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new ActiveLyricChangedMessage { Lyric = this });
        }
    }
}

/// <summary>One timed word of a word-synced line (LRCLIB lyricsfile).</summary>
public sealed class LyricWord
{
    public string Text { get; set; } = string.Empty;
    public TimeSpan Start { get; set; }
}

public class ActiveLyricChangedMessage
{
    public TimedLyric? Lyric { get; set; }
}