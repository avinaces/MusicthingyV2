using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Musicthingy.Services;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;

namespace Musicthingy.Models;

public partial class PlaylistItem : ObservableObject
{
    public PlaylistItem()
    {
        Tags.CollectionChanged += (s, e) => NotifyTagChanges();
    }

    [ObservableProperty][JsonPropertyName("title")] public partial string Title { get; set; } = string.Empty;
    [ObservableProperty][JsonPropertyName("url")] public partial string Url { get; set; } = string.Empty;
    [ObservableProperty][JsonPropertyName("startTime")] public partial int? StartTime { get; set; }
    [ObservableProperty][JsonPropertyName("endTime")] public partial int? EndTime { get; set; }
    [ObservableProperty][JsonPropertyName("icon")] public partial string IconUrl { get; set; } = string.Empty;
    [ObservableProperty][JsonPropertyName("tags")] public partial ObservableCollection<string> Tags { get; set; } = new();
    [ObservableProperty][JsonPropertyName("lyrics")] public partial string Lyrics { get; set; } = string.Empty;
    [ObservableProperty][JsonPropertyName("lastPlayedAt")] public partial DateTime? LastPlayedAt { get; set; }
    [ObservableProperty][JsonPropertyName("views")] public partial int Views { get; set; } = 0;
    [ObservableProperty][JsonPropertyName("duration")] public partial TimeSpan Duration { get; set; }

    /// <summary>
    /// ROUND 14 (word-synced lyrics): raw LRCLIB lyricsfile YAML captured by
    /// Find Lyrics when the record carries word-level timings
    /// (hasWordSync: true). Persisted with the library so a word-synced track
    /// re-parses offline; empty when the source had no word timings.
    /// </summary>
    [ObservableProperty][JsonPropertyName("lyricsFile")] public partial string LyricsFile { get; set; } = string.Empty;

    [ObservableProperty][JsonIgnore] public partial bool IsHovered { get; set; }
    [ObservableProperty][JsonIgnore] public partial bool IsSelected { get; set; }

    /// <summary>Multi-selection state (toggled by tapping the icon).</summary>
    [ObservableProperty][JsonIgnore] public partial bool IsMultiSelected { get; set; }

    [ObservableProperty]
    [JsonIgnore]
    public partial Playlist? SourcePlaylist { get; set; }

    [ObservableProperty]
    [JsonIgnore]
    public partial PlaylistItem? SourceTrack { get; set; }

    [ObservableProperty]
    [JsonIgnore]
    public partial Playlist? Playlist { get; set; }

    [JsonIgnore]
    public bool IsResolutionAttempted { get; set; }

    /// <summary>
    /// Artist for a track opened from outside the library (Intent.ActionView).
    /// Normal tracks have no value here - <see cref="Artist"/> falls back to the
    /// playlist name, which is how the UI has always labelled the "artist".
    /// Not persisted: external tracks live only in the playback queue.
    /// </summary>
    [JsonIgnore]
    public string? ExternalArtist { get; set; }

    /// <summary>
    /// True while this track's URL is covered by a temporary permission grant
    /// from the intent that opened it (ACTION_VIEW content:// URI). Playback
    /// must not ask for storage permission in that case - the grant already
    /// allows reading this one file, and READ_MEDIA_AUDIO would not.
    /// </summary>
    [JsonIgnore]
    public bool HasTemporaryReadGrant { get; set; }

    // Helper to combine Playlist tags and Item tags
    [JsonIgnore]
    public string? Artist => !string.IsNullOrWhiteSpace(ExternalArtist)
        ? ExternalArtist
        : (SourcePlaylist?.Name ?? Playlist?.Name);

    private List<string> AllDisplayTags =>
        ((SourcePlaylist ?? Playlist)?.Tags ?? Enumerable.Empty<string>())
        .Concat(Tags)
        .ToList();

    public bool HasTags => AllDisplayTags.Count > 0;

    public string Tag1 => AllDisplayTags.Count > 0 ? AllDisplayTags[0] : "";
    public bool HasTag1 => AllDisplayTags.Count > 0;

    public string Tag2 => AllDisplayTags.Count > 1 ? AllDisplayTags[1] : "";
    public bool HasTag2 => AllDisplayTags.Count > 1;

    public string Tag3 => AllDisplayTags.Count > 2 ? AllDisplayTags[2] : "";
    public bool HasTag3 => AllDisplayTags.Count > 2;

    public string Tag4 => AllDisplayTags.Count > 3 ? AllDisplayTags[3] : "";
    public bool HasTag4 => AllDisplayTags.Count > 3;

    // Call this to refresh the UI tags
    public void NotifyTagChanges()
    {
        OnPropertyChanged(nameof(Tag1));
        OnPropertyChanged(nameof(HasTag1));
        OnPropertyChanged(nameof(Tag2));
        OnPropertyChanged(nameof(HasTag2));
        OnPropertyChanged(nameof(Tag3));
        OnPropertyChanged(nameof(HasTag3));
        OnPropertyChanged(nameof(Tag4));
        OnPropertyChanged(nameof(HasTag4));
    }

    // Ensure UI updates if the playlist reference is changed
    partial void OnPlaylistChanged(Playlist? value) => NotifyTagChanges();

    public string DisplayUrl
    {
        get
        {
            if (string.IsNullOrEmpty(Url)) return "";
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri)) return uri.Host;
            return "";
        }
    }

    // Static cache and throttler across ALL playlist items
    private static readonly ConcurrentDictionary<string, ImageSource> _sharedItemIconCache = new();
    private static readonly SemaphoreSlim _itemIconSemaphore = new(4, 4);

    private ImageSource? _itemIconSource;
    private bool _isGeneratingIcon;

    [JsonIgnore]
    public ImageSource? ItemIconSource
    {
        get
        {
            if (_itemIconSource != null) return _itemIconSource;

            // Fast path: if we've generated this icon before, return it instantly to the UI
            string cacheKey = string.IsNullOrEmpty(IconUrl) ? $"TITLE_{Title}" : IconUrl;
            if (_sharedItemIconCache.TryGetValue(cacheKey, out var cachedSource))
            {
                _itemIconSource = cachedSource;
                return cachedSource;
            }

            if (!_isGeneratingIcon)
            {
                _isGeneratingIcon = true;
                GenerateIconAsync(cacheKey);
            }

            return null;
        }
    }

    /// <summary>
    /// Returns the icon only if it is already available, without starting a
    /// generation pass. Search rows use this so a keystroke never queues icon
    /// work for results that may never be shown.
    /// </summary>
    [JsonIgnore]
    public ImageSource? CachedItemIconSource
    {
        get
        {
            if (_itemIconSource != null) return _itemIconSource;

            string cacheKey = string.IsNullOrEmpty(IconUrl) ? $"TITLE_{Title}" : IconUrl;
            return _sharedItemIconCache.TryGetValue(cacheKey, out ImageSource? cached) ? cached : null;
        }
    }

    [JsonIgnore]
    public string DisplayDuration
    {
        get
        {
            if (Duration.TotalSeconds <= 0) return "--:--";

            if (Duration.TotalHours >= 1)
                return $"{(int)Duration.TotalHours}:{Duration.Minutes:D2}:{Duration.Seconds:D2}";
            return $"{Duration.Minutes:D2}:{Duration.Seconds:D2}";
        }
    }

    partial void OnDurationChanged(TimeSpan value)
    {
        OnPropertyChanged(nameof(DisplayDuration));
        Playlist?.RequestRecalculateDuration();
    }

    private void GenerateIconAsync(string cacheKey)
    {
        Task.Run(async () =>
        {
            try
            {
                await _itemIconSemaphore.WaitAsync();

                if (_sharedItemIconCache.TryGetValue(cacheKey, out var cachedSource))
                {
                    MainThread.BeginInvokeOnMainThread(() => {
                        _itemIconSource = cachedSource;
                        OnPropertyChanged(nameof(ItemIconSource));
                    });
                    return;
                }

                byte[]? imageBytes = null;
                bool isGenerator = false;
                bool isFileFallback = false;

                // Do the heavy lifting (file IO / decoding) safely on the background thread
                if (string.IsNullOrEmpty(IconUrl))
                {
                    isGenerator = true;
                }
                else if (IconUrl.StartsWith("data:image"))
                {
                    var base64Data = IconUrl.Substring(IconUrl.IndexOf(',') + 1);
                    imageBytes = Convert.FromBase64String(base64Data);
                }
                else if (File.Exists(IconUrl))
                {
                    imageBytes = await File.ReadAllBytesAsync(IconUrl);
                }
                else
                {
                    isFileFallback = true;
                }

                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    try
                    {
                        const int iconUiSize = 44;
                        const int generatedIconLogicalSize = 8;
                        ImageSource? source = null;

                        if (isGenerator)
                        {
                            source = IconGenerator.GenerateIcon(Title, generatedIconLogicalSize, iconUiSize);
                        }
                        else if (imageBytes != null)
                        {
                            source = await ImageScalingService.ScaleIfSmallAsync(imageBytes, iconUiSize)
                                     ?? ImageSource.FromStream(() => new MemoryStream(imageBytes));
                        }
                        else if (isFileFallback)
                        {
                            source = ImageSource.FromFile(IconUrl);
                        }

                        if (source != null)
                        {
                            _sharedItemIconCache[cacheKey] = source;
                            _itemIconSource = source;
                            OnPropertyChanged(nameof(ItemIconSource));
                        }
                    }
                    catch { /* Ignore UI thread exceptions during fast scrolling */ }
                });
            }
            catch { }
            finally
            {
                _itemIconSemaphore.Release();
            }
        });
    }

    partial void OnIconUrlChanged(string value)
    {
        _itemIconSource = null;
        _isGeneratingIcon = false;
        OnPropertyChanged(nameof(ItemIconSource));
    }

    [RelayCommand] private void OnPointerEntered() => IsHovered = true;
    [RelayCommand] private void OnPointerExited() => IsHovered = false;
}