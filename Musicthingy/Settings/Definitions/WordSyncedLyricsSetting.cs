using Musicthingy.Services;

namespace Musicthingy.Settings.Definitions;

/// <summary>
/// ROUND 14: enables word-synced (karaoke) lyrics. When on, Find Lyrics also
/// stores LRCLIB's lyricsfile (per-word timings, hasWordSync records) and the
/// lyrics view highlights the sung word inside the active line; when off, or
/// for records without word timings, lyrics render line-synced exactly as
/// before. Default off - the feature is opt-in from settings.
/// </summary>
public class WordSyncedLyricsSetting : BaseSetting<bool>
{
    public override string Key => "WordSyncedLyrics";
    public override string Title => "Word-Synced Lyrics";
    public override string Icon => "audio_waveform_icon.png";
    protected override string GetBaseDescription() => "Highlight lyrics word by word when LRCLIB provides word-level timing (used on the next Find Lyrics).";
    public override SettingCategory Category => SettingCategory.General;
    public override bool DefaultValue => false;
}
