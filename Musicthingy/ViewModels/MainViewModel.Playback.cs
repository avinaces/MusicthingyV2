using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Musicthingy.Models;
using Musicthingy.Services;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace Musicthingy.ViewModels;

public enum RepeatMode
{
    Off = 0,
    All = 1,
    One = 2
}

public partial class MainViewModel
{
    [ObservableProperty] public partial TimeSpan CurrentPosition { get; set; }
    [ObservableProperty] public partial TimeSpan Duration { get; set; }
    [ObservableProperty] public partial double CurrentPositionSeconds { get; set; } = 0;
    [ObservableProperty] public partial double DurationSeconds { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayPauseIcon))]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatIconSource))]
    [NotifyPropertyChangedFor(nameof(RepeatIconColor))]
    public partial RepeatMode RepeatState { get; set; } = RepeatMode.Off;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShuffleIconColor))]
    [NotifyPropertyChangedFor(nameof(ShuffleIconSource))]
    public partial bool IsShuffleEnabled { get; set; }

    public string ShuffleIconSource =>
    IsShuffleEnabled
        ? "shuffle_icon.png"
        : "shuffle_off_icon.png";

    public string PlayPauseIcon => IsPlaying ? "pause_icon.png" : "play_icon.png";

    /// <summary>On-color glyph tint for the M3 play/pause button (near black, tinted).</summary>
    public Color PlayPauseIconColor => ThemeResources.Color("PlayButtonIconColor");

    public Color ShuffleIconColor => IsShuffleEnabled ? ThemeResources.Color("IconSelectedColor") : ThemeResources.Color("MutedColor");

    public string RepeatIconSource => RepeatState switch
    {
        RepeatMode.All => "repeat_icon.png",
        RepeatMode.One => "repeat_1_icon.png",
        _ => "repeat_off_icon.png"
    };

    public Color RepeatIconColor => RepeatState switch
    {
        RepeatMode.All => ThemeResources.Color("IconSelectedColor"),
        RepeatMode.One => ThemeResources.Color("IconSelectedColor"),
        _ => ThemeResources.Color("MutedColor")
    };

    private PlaylistItem? _lastTrackSkipped;
    private DateTime _lastPositionSave = DateTime.MinValue;
    private bool _isDragging;

    // Monotonic timestamp of the last position report. ExoPlayer reports in
    // bursts and the UI throttles updates to ~64ms, so CurrentPositionSeconds
    // alone lags the audio - word-synced lyrics lit up visibly late. The
    // interpolated getter below advances that last report by the elapsed
    // monotonic time while playing.
    private long _positionAnchorTicks;

    private bool _pauseOnLoad = false;

    // Auto-Play on Startup off (the default): RestorePlaybackState shows the
    // saved track without loading its stream. _suppressPlaybackOnStartupRestore
    // is set only around that restore; _restoredTrackNeedsLoad then makes the
    // first Play press fetch and start the media (see Play()).
    private bool _suppressPlaybackOnStartupRestore;
    private bool _restoredTrackNeedsLoad;

    // Allows to auto-resume when volume goes back up.
    private bool _pausedByZeroVolume = false;

    // Track if the current song has already received a view count increment 
    private bool _hasIncrementedViewForCurrentTrack = false;

    // A shadow queue to preserve the un-shuffled state (including any manually added tracks)
    private List<PlaylistItem> _unshuffledQueue = new();

    [ObservableProperty]
    public partial ObservableCollection<PlaylistItem> PlaybackQueue { get; set; } = new();

    private void SavePlaybackQueueState()
    {
        if (SettingsManager.IsRestoringState) return;

        var queueData = PlaybackQueue
            .Where(t => t.Playlist != null)
            .Select(t => new QueueItemRef
            {
                Playlist = t.Playlist!.Name,
                Url = t.Url,
                StartTime = t.StartTime,
                EndTime = t.EndTime
            })
            .ToList();

        // Persist via SettingsManager
        _settingsManager.PlaybackQueueData.Value = JsonSerializer.Serialize(queueData);
    }

    /// <summary>
    /// Reusable method to initialize or rebuild the playback queue.
    /// Handles un-shuffled shadow queue tracking, shuffle state logic, queue swapping, and current track targeting.
    /// </summary>
    private void SetupPlaybackQueue(IEnumerable<PlaylistItem> items, PlaylistItem? startTrack = null)
    {
        if (items == null || !items.Any()) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            _unshuffledQueue = items.ToList();
            PlaybackQueue.Clear();

            // If a start track isn't forced: when shuffled pick randomly; otherwise pick naturally.
            var firstTrack = startTrack ?? (IsShuffleEnabled
                ? _unshuffledQueue[Random.Shared.Next(_unshuffledQueue.Count)]
                : _unshuffledQueue.First());

            if (IsShuffleEnabled)
            {
                var remaining = _unshuffledQueue.Where(x => x != firstTrack).OrderBy(x => Random.Shared.Next());
                PlaybackQueue.Add(firstTrack);
                foreach (var item in remaining) PlaybackQueue.Add(item);
            }
            else
            {
                foreach (var item in _unshuffledQueue) PlaybackQueue.Add(item);
            }

            SavePlaybackQueueState();

            // Trigger track playback if it's not already correct 
            // (Setting this will naturally flow into OnCurrentTrackChanged avoiding an endless loop since the track is now in PlaybackQueue)
            if (CurrentTrack != firstTrack)
            {
                CurrentTrack = firstTrack;
            }
        });
    }

    [RelayCommand]
    private void ToggleShuffle()
    {
        IsShuffleEnabled = !IsShuffleEnabled;
        _settingsManager.ShuffleEnabled.Value = IsShuffleEnabled;

        if (PlaybackQueue == null || PlaybackQueue.Count == 0 || CurrentTrack == null) return;

        if (_unshuffledQueue.Count == 0)
        {
            if (IsShuffleEnabled)
            {
                // Ensure shadow queue is populated as a fallback for app reboots
                _unshuffledQueue = PlaybackQueue.ToList();
            }
            else
            {
                // Fallback if _unshuffledQueue wasn't tracked across an app restart
                if (CurrentTrack.Playlist != null)
                {
                    var sourceList = (CurrentTrack.Playlist == SelectedPlaylist) ? DisplayedItems : CurrentTrack.Playlist.Items;
                    _unshuffledQueue = sourceList.ToList();
                }
                else
                {
                    _unshuffledQueue = PlaybackQueue.ToList();
                }
            }
        }

        // Reuse the generic setup passing the track so it doesn't change what's currently playing
        SetupPlaybackQueue(_unshuffledQueue, CurrentTrack);
    }

    [RelayCommand]
    private void ToggleRepeat()
    {
        RepeatState = RepeatState switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            RepeatMode.One => RepeatMode.Off,
            _ => RepeatMode.Off
        };

        _settingsManager.RepeatMode.Value = (int)RepeatState;
    }

    [RelayCommand]
    private void PlayPlaylist()
    {
        if (SelectedPlaylist == null || DisplayedItems.Count == 0) return;

        IsShuffleEnabled = false;
        _settingsManager.ShuffleEnabled.Value = false;

        SetupPlaybackQueue(DisplayedItems);
    }

    [RelayCommand]
    private void ShufflePlaylist()
    {
        if (SelectedPlaylist == null || DisplayedItems.Count == 0) return;

        IsShuffleEnabled = true;
        _settingsManager.ShuffleEnabled.Value = true;

        SetupPlaybackQueue(DisplayedItems);
    }

    [RelayCommand]
    public void PlayNext(string? trigger = null)
    {
        if (PlaybackQueue == null || PlaybackQueue.Count == 0 || CurrentTrack == null) return;

        int currentIndex = PlaybackQueue.IndexOf(CurrentTrack);
        if (currentIndex == -1) return;

        if (trigger == "Natural" && RepeatState == RepeatMode.One)
        {
            CurrentTrack.LastPlayedAt = DateTime.Now;
            _ = ReloadMediaAsync(CurrentTrack);
            return;
        }

        int nextIndex = currentIndex + 1;
        if (nextIndex >= PlaybackQueue.Count)
        {
            if (RepeatState == RepeatMode.All || RepeatState == RepeatMode.One)
            {
                if (IsShuffleEnabled)
                {
                    // Starts the entire queue fresh and re-shuffled dynamically
                    SetupPlaybackQueue(_unshuffledQueue);
                    return;
                }
                else
                {
                    nextIndex = 0;
                }
            }
            else
            {
                MainThread.BeginInvokeOnMainThread(() => CurrentTrack = null);
                return;
            }
        }

        CurrentTrack = PlaybackQueue[nextIndex];
    }

    [RelayCommand]
    public void PlayPrevious()
    {
        if (PlaybackQueue == null || PlaybackQueue.Count == 0 || CurrentTrack == null) return;

        int currentIndex = PlaybackQueue.IndexOf(CurrentTrack);
        if (currentIndex == -1) return;

        int prevIndex = currentIndex - 1;
        if (prevIndex < 0)
        {
            if (RepeatState == RepeatMode.All || RepeatState == RepeatMode.One)
            {
                prevIndex = PlaybackQueue.Count - 1;
            }
            else
            {
                CurrentPositionSeconds = 0;
                SeekCommand.Execute(null);
                return;
            }
        }

        CurrentTrack = PlaybackQueue[prevIndex];
    }

    /// <summary>
    /// Debug entry point (MainActivity's MUSIC_ACTION_PLAY_VIDEO intent, used
    /// over adb) that plays a bare YouTube video by ID with no playlist
    /// involved. It exists so the resolver/SABR path can be driven on a device
    /// without UI taps:
    ///   adb shell am start -n Musicthingy/crc64….MainActivity \
    ///       -a MUSIC_ACTION_PLAY_VIDEO --es videoId w6g1yQV0dIY --ei startSeconds 55
    /// Setting CurrentTrack flows through OnCurrentTrackChanged →
    /// ReloadMediaAsync exactly like a normal track selection.
    /// </summary>
    public async Task PlayVideoByIdAsync(string videoId, int? startSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(videoId)) return;

        // Startup restores the previous track (RestorePlaybackState) a moment
        // after OnCreate delivers the intent — wait it out so the debug track
        // is not immediately replaced by the restored one.
        for (int i = 0; i < 50 && SettingsManager.IsRestoringState; i++)
            await Task.Delay(200).ConfigureAwait(false);

        PlaylistItem item = new()
        {
            Title = $"debug {videoId}",
            Url = $"https://www.youtube.com/watch?v={videoId}",
            StartTime = startSeconds is > 0 ? startSeconds : null,
        };

        System.Diagnostics.Debug.WriteLine($"[DebugApi] PlayVideo {videoId} (start {startSeconds?.ToString() ?? "0"}s)");
        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            // Replace the queue so next/previous cannot jump into the user's
            // real playlist while the debug track is playing.
            PlaybackQueue.Clear();
            PlaybackQueue.Add(item);
            CurrentTrack = item;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Plays an audio file or stream opened from another app
    /// (Intent.ActionView - "Open with Musicthingy").
    /// </summary>
    /// <remarks>
    /// The URI is played DIRECTLY: ExoPlayer's DefaultDataSource understands
    /// content://, file:// and plain paths, so nothing needs copying just to
    /// play. The intent's temporary read grant covers this URI for the lifetime
    /// of the task, which is exactly as long as a non-persisted track lives.
    /// The queue is replaced (like the debug PlayVideo path) so next/previous
    /// cannot jump into the user's real playlist while an external file plays.
    /// </remarks>
    private async Task PlayExternalUriAsync(MediaControlMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Uri)) return;

        // Startup restores the previous track a moment after the intent is
        // delivered and would otherwise replace the opened file.
        for (int i = 0; i < 50 && SettingsManager.IsRestoringState; i++)
            await Task.Delay(200).ConfigureAwait(false);

        PlaylistItem item = new()
        {
            Title = string.IsNullOrWhiteSpace(message.Title) ? "Audio Track" : message.Title,
            Url = message.Uri,
            Duration = message.DurationMs > 0 ? TimeSpan.FromMilliseconds(message.DurationMs) : TimeSpan.Zero,
            IconUrl = message.ArtworkPath ?? string.Empty,
            ExternalArtist = message.Artist,
            HasTemporaryReadGrant = true,
        };

        System.Diagnostics.Debug.WriteLine($"[External] PlayUri {message.Uri} ({message.Title} / {message.Artist})");

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            PlaybackQueue.Clear();
            PlaybackQueue.Add(item);
            CurrentTrack = item;
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    public void Play()
    {
        _pausedByZeroVolume = false;

        // The startup restore with Auto-Play off only presented the track -
        // nothing was resolved or loaded. This first Play loads it (and
        // ReloadMediaAsync seeks to the saved position).
        if (_restoredTrackNeedsLoad && CurrentTrack != null)
        {
            _restoredTrackNeedsLoad = false;
            _ = ReloadMediaAsync(CurrentTrack);
            return;
        }

        if (IsLoadingMedia)
        {
            _pauseOnLoad = false;
            return;
        }

        if (IsPlaying) return;

        // No wake lock here on purpose. Resuming already-buffered audio starts
        // immediately (the audio path holds its own wake lock), and any
        // re-buffering is covered by ExoPlayer's own wake mode. Acquiring here
        // used to leak a permanent partial wake lock whenever Play() was hit in
        // a state where nothing could actually start (idle/ended player), i.e.
        // the CPU was kept awake with nothing playing.
        _playbackService.Play();
    }

    [RelayCommand]
    public void Pause()
    {
        _pausedByZeroVolume = false;

        if (IsLoadingMedia)
        {
            _pauseOnLoad = true;
        }

        if (IsPlaying || IsLoadingMedia)
        {
            _playbackService.Pause();
            IsPlaying = false;
            ReleaseTransientWakeLock();
            SyncOSPlaybackState();
        }
    }

    [RelayCommand]
    public void TogglePlay()
    {
        // If playing, OR if loading and we haven't already flagged it to pause
        if (IsPlaying || (IsLoadingMedia && !_pauseOnLoad))
        {
            Pause();
        }
        else
        {
            Play();
        }
    }

    [RelayCommand]
    private void DragStarted()
    {
        _isDragging = true;
    }

    /// <summary>
    /// ROUND 12: called from MainActivity.OnResume after a swipe-out.
    /// A slider scrub that was in flight when the app was swiped away
    /// never receives its DragCompletedCommand (the native control died
    /// with the activity), so _isDragging stayed true forever - and the
    /// per-tick position updater is gated on !_isDragging, which froze the
    /// position slider and the mm:ss label at the pre-background value
    /// for the rest of the session. Clear the flag; the very next tick
    /// (the round-11 background suppression is lifted on the same
    /// OnResume) pushes the true position straight back into the UI.
    /// </summary>
    public void OnAppResumed()
    {
        _isDragging = false;
    }

    [RelayCommand]
    private void Seek()
    {
        if (_restoredTrackNeedsLoad)
        {
            // Nothing is loaded yet (startup restore with Auto-Play off).
            // Remember the scrub so the first Play starts there instead of
            // the position saved on the previous session.
            _initialRestorePosition = CurrentPositionSeconds;
            _isDragging = false;
            SyncActiveLyric(TimeSpan.FromSeconds(Math.Max(0, CurrentPositionSeconds)));
            return;
        }

        double startMs = (CurrentTrack?.StartTime ?? 0) * 1000.0;
        _playbackService.Seek((CurrentPositionSeconds * 1000.0) + startMs);

        _isDragging = false;

        // Re-sync the highlighted lyric line immediately. TimeChanged is gated
        // on PlayWhenReady in the playback service, so while PAUSED nothing
        // else would update the highlight - it stayed on the pre-seek line
        // (desync) until playback resumed. Tap-to-seek on a lyric line also
        // goes through here.
        SyncActiveLyric(TimeSpan.FromSeconds(Math.Max(0, CurrentPositionSeconds)));

        SyncOSPlaybackState();
    }

    partial void OnCurrentPositionSecondsChanged(double value)
        => _positionAnchorTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    partial void OnIsPlayingChanged(bool value)
        => _positionAnchorTicks = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>
    /// Playback position advanced with the wall clock since the last report.
    /// Use this for anything that must line up with the audio to the
    /// millisecond (the karaoke word cursor); UI labels keep using
    /// CurrentPositionSeconds, which is already throttled by design.
    /// </summary>
    public double GetInterpolatedPositionSeconds()
    {
        double baseSeconds = CurrentPositionSeconds;
        if (!IsPlaying)
            return baseSeconds;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsed = (now - _positionAnchorTicks) / (double)System.Diagnostics.Stopwatch.Frequency;

        // 0 = never anchored; >5s = stale anchor (paused/resumed without a
        // report, or a clock oddity) - fall back rather than jump the cursor.
        if (elapsed <= 0 || elapsed > 5)
            return baseSeconds;

        return Math.Max(0, baseSeconds + elapsed);
    }

    partial void OnCurrentPositionChanged(TimeSpan value)
    {
        if (!SettingsManager.IsRestoringState && value.TotalSeconds > 0 && (DateTime.Now - _lastPositionSave).TotalSeconds >= 5)
        {
            _settingsManager.CurrentPositionSeconds.Value = value.TotalSeconds;
            _lastPositionSave = DateTime.Now;
        }

        // View Increment Logic
        if (!_hasIncrementedViewForCurrentTrack && CurrentTrack != null && !SettingsManager.IsRestoringState)
        {
            double targetSeconds = 20.0;

            // Check if track is shorter than 20 seconds
            if (Duration.TotalSeconds > 0 && Duration.TotalSeconds < 20.0)
            {
                // Trigger just before the track naturally ends
                targetSeconds = Math.Max(0.5, Duration.TotalSeconds - 0.5);
            }

            if (value.TotalSeconds >= targetSeconds)
            {
                CurrentTrack.Views++;

                // Sync view increment to the real track
                if (CurrentTrack.SourceTrack != null)
                {
                    CurrentTrack.SourceTrack.Views = CurrentTrack.Views;
                }

                _hasIncrementedViewForCurrentTrack = true;
                RequestSaveLibrary();
            }
        }
    }

    partial void OnCurrentTrackChanged(PlaylistItem? oldValue, PlaylistItem? newValue)
    {
        _lastTrackSkipped = null;
        _hasIncrementedViewForCurrentTrack = false; // Reset view tracker on track change

        // Only the track restored at startup (Auto-Play on Startup off) may skip
        // loading; any later selection loads and plays exactly like before.
        bool restoreWithoutPlayback = _suppressPlaybackOnStartupRestore && newValue != null;
        _restoredTrackNeedsLoad = restoreWithoutPlayback;

        // External (ACTION_VIEW) tracks are not part of any playlist and their
        // content:// grant dies with the task, so they must not overwrite the
        // saved "last played" restore target - otherwise the next cold start
        // restores nothing.
        if (!SettingsManager.IsRestoringState && newValue != null && !newValue.HasTemporaryReadGrant)
        {
            var currentRef = new QueueItemRef
            {
                Playlist = newValue.Playlist?.Name ?? string.Empty,
                Url = newValue.Url ?? string.Empty,
                StartTime = newValue.StartTime,
                EndTime = newValue.EndTime
            };

            _settingsManager.CurrentTrackData.Value = JsonSerializer.Serialize(currentRef);
            _settingsManager.CurrentPositionSeconds.Value = 0.0;
        }

        if (newValue == null)
        {
            // Clears the timed list plus HasNoLyrics / HasTimedLyrics /
            // HasStaticLyrics / StaticLyricsText in one place - the old code
            // left HasStaticLyrics true after the queue ended, so the static
            // pane stayed visible with the previous track's text.
            ParseLyrics(null);

            _currentResolvedMedia = null;
            _currentResolvedMediaTrackUrl = null;
            _currentIsCached = false;
            _currentResolveMs = 0;
            NotifyDiagnosticsChanged();

            // Queue finished (repeat off) - the app must stop itself now.
            // Before this, IsLoadingMedia stayed true (spinner forever) and the
            // partial wake lock + WiFi lock acquired for the finished track were
            // NEVER released (OnStopped skips releasing while loading), so the
            // phone was kept out of suspend for hours with nothing playing.
            // Reset the loading state, drop the locks, and tear the whole OS
            // media surface (session, notification, foreground service) down.
            IsPlaying = false;
            IsLoadingMedia = false;
            _playbackService.Stop();
            ReleaseTransientWakeLock();
            TeardownOSMedia();

            return;
        }

        // ROUND 14: the track's persisted lyricsfile (word-synced timings)
        // rides along; ParseLyrics decides between it and the .lrc text.
        ParseLyrics(newValue.Lyrics, newValue.LyricsFile);

        if (newValue.Playlist != null && !PlaybackQueue.Contains(newValue))
        {
            var sourceList = (newValue.Playlist == SelectedPlaylist) ? DisplayedItems.ToList() : newValue.Playlist.Items.ToList();
            SetupPlaybackQueue(sourceList, newValue);
        }

        newValue.LastPlayedAt = DateTime.Now;

        // Sync last played time to the real track
        if (newValue.SourceTrack != null)
        {
            newValue.SourceTrack.LastPlayedAt = newValue.LastPlayedAt;
        }

        if (oldValue != null) oldValue.IsSelected = false;
        newValue.IsSelected = true;

        NotifyDiagnosticsChanged();

        if (restoreWithoutPlayback)
        {
            PresentRestoredTrack(newValue);
            return;
        }

        _ = ReloadMediaAsync(newValue);
    }

    /// <summary>
    /// Shows a restored track (metadata, cached duration, saved position)
    /// without resolving or loading its stream. Used at startup when Auto-Play
    /// on Startup is off - the first Play press loads the media.
    /// </summary>
    private void PresentRestoredTrack(PlaylistItem track)
    {
        IsPlaying = false;
        IsLoadingMedia = false;

        double restoredSeconds = Math.Max(0, _initialRestorePosition);
        CurrentPosition = TimeSpan.FromSeconds(restoredSeconds);
        CurrentPositionSeconds = restoredSeconds;

        double cachedSeconds = track.Duration.TotalSeconds;
        if (cachedSeconds > 0)
            UpdateTrackDuration(cachedSeconds + (track.StartTime ?? 0), track);
    }

    /// <summary>
    /// Manually centers the track list on the currently playing track (and
    /// switches to its playlist first if a different one is shown). This is
    /// the ONLY scroll-to-track trigger now - invoked by clicking the track
    /// name in the player header, or when the app is opened from the media
    /// notification.
    /// </summary>
    public void ScrollToCurrentTrack()
    {
        if (CurrentTrack != null && CurrentTrack.Playlist != null)
        {
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new ScrollToTrackMessage(CurrentTrack));

            if (SelectedPlaylist != CurrentTrack.Playlist)
            {
                SelectedPlaylist = CurrentTrack.Playlist;
            }
        }
    }

    // --- AddToPlaybackQueue Overloads ---

    public void AddToPlaybackQueue(PlaylistItem item) => AddToPlaybackQueue(new[] { item });
    public void AddToPlaybackQueue(Playlist playlist) => AddToPlaybackQueue(playlist.Items);

    public void AddToPlaybackQueue(IEnumerable<PlaylistItem> items)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            bool isModified = false;

            // Failsafe for app restarts
            if (_unshuffledQueue.Count == 0 && PlaybackQueue.Count > 0)
                _unshuffledQueue = PlaybackQueue.ToList();

            // Determine where we currently are in the queue
            int currentIndex = CurrentTrack != null ? PlaybackQueue.IndexOf(CurrentTrack) : -1;

            foreach (PlaylistItem item in items)
            {
                if (item.Playlist == null) continue;

                if (!PlaybackQueue.Contains(item))
                {
                    if (IsShuffleEnabled && currentIndex != -1)
                    {
                        // Distribute the new track randomly ANYWHERE after the current playing track
                        // +1 allows it to potentially be placed at the very end as well
                        int insertIndex = Random.Shared.Next(currentIndex + 1, PlaybackQueue.Count + 1);
                        PlaybackQueue.Insert(insertIndex, item);
                    }
                    else
                    {
                        // If shuffle is off (or nothing is playing), just add to the end
                        PlaybackQueue.Add(item);
                    }

                    // Always append to our shadow queue so it survives un-shuffled in standard order
                    if (!_unshuffledQueue.Contains(item))
                    {
                        _unshuffledQueue.Add(item);
                    }

                    isModified = true;
                }
            }

            if (isModified)
            {
                SavePlaybackQueueState();
            }
        });
    }

    // --- PlayNextInQueue Overloads ---

    public void PlayNextInQueue(PlaylistItem item) => PlayNextInQueue(new[] { item });
    public void PlayNextInQueue(Playlist playlist) => PlayNextInQueue(playlist.Items);

    public void PlayNextInQueue(IEnumerable<PlaylistItem> items)
    {
        if (CurrentTrack == null) return;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            bool isModified = false;
            int insertOffset = 1;

            if (_unshuffledQueue.Count == 0 && PlaybackQueue.Count > 0) _unshuffledQueue = PlaybackQueue.ToList();

            foreach (PlaylistItem item in items)
            {
                if (item.Playlist == null || item == CurrentTrack) continue;

                PlaybackQueue.Remove(item);
                _unshuffledQueue.Remove(item);

                int currentIndex = PlaybackQueue.IndexOf(CurrentTrack);
                if (currentIndex == -1) break;

                PlaybackQueue.Insert(currentIndex + insertOffset, item);

                // Track into unshuffled queue right after the current track so it plays naturally un-shuffled too.
                int unIndex = _unshuffledQueue.IndexOf(CurrentTrack);
                if (unIndex != -1)
                {
                    _unshuffledQueue.Insert(unIndex + insertOffset, item);
                }
                else
                {
                    _unshuffledQueue.Add(item);
                }

                insertOffset++;
                isModified = true;
            }

            if (isModified)
            {
                SavePlaybackQueueState();
            }
        });
    }
}