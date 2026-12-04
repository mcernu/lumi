using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lumi;

public sealed class LibraryState
{
    public int SchemaVersion { get; set; } = 2;
    public List<Track>? Tracks { get; set; } = [];
    public List<Playlist>? Playlists { get; set; } = [];
    public PlayerSettings? Settings { get; set; } = new();
    /// <summary>Recently played YouTube songs (newest first), used to build the "Per te" home.</summary>
    public List<HistoryEntry>? History { get; set; } = [];
}

public sealed class HistoryEntry
{
    public string VideoId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public DateTimeOffset PlayedAt { get; set; }
}

/// <summary>One carousel of the home feed.</summary>
public sealed class FeedSection
{
    public required string Title { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public required List<TrackItem> Items { get; init; }
}

public sealed class PlayerSettings
{
    public double Volume { get; set; } = 0.8;
    public bool Shuffle { get; set; }
    public string Repeat { get; set; } = "off";
    /// <summary>Closing the window keeps the music going in the tray (silently). Off by default.</summary>
    public bool KeepPlayingInBackground { get; set; }
    public string SongSort { get; set; } = "title";
    /// <summary>When a queue ends, keep playing similar songs automatically.</summary>
    public bool AutoRadio { get; set; } = true;
    /// <summary>Supporter: songs melt into each other (DJ mode).</summary>
    public bool Crossfade { get; set; } = true;
    public double CrossfadeSeconds { get; set; } = 7;
    /// <summary>Supporter: the aurora takes the colours of the cover that is playing.</summary>
    public bool CoverColors { get; set; } = true;
}

public sealed class Track
{
    public string Id { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public bool Favorite { get; set; }
    public DateTimeOffset AddedAt { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }

    /// <summary>"file" (local audio file) or "youtube".</summary>
    public string Source { get; set; } = "file";
    public string VideoId { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public int PlayCount { get; set; }

    [JsonIgnore]
    public bool IsYouTube => Source == "youtube" && !string.IsNullOrEmpty(VideoId);
}

public sealed class Playlist
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<string> TrackIds { get; set; } = [];
}

/// <summary>Small shared cache so each cover is downloaded and decoded once, at list size.</summary>
internal static class Covers
{
    private static readonly Dictionary<string, BitmapImage> Cache = new();

    public static ImageSource? For(Track? track)
    {
        if (track is null || !track.IsYouTube) return null;
        if (Cache.TryGetValue(track.VideoId, out var cached)) return cached;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(YouTube.ThumbnailUrl(track.VideoId));
            image.DecodePixelWidth = 160;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            Cache[track.VideoId] = image;
            return image;
        }
        catch
        {
            return null;
        }
    }

    public static string FormatDuration(double seconds)
    {
        if (seconds <= 0) return string.Empty;
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}

/// <summary>One row in any song list (library, playlist, search results).</summary>
public sealed class TrackItem : INotifyPropertyChanged
{
    private bool _isCurrent;
    private bool _inLibrary;

    public TrackItem(Track track, bool isSearchResult, bool inLibrary, bool isCurrent)
    {
        Track = track;
        IsSearchResult = isSearchResult;
        _inLibrary = inLibrary;
        _isCurrent = isCurrent;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Track Track { get; }
    public bool IsSearchResult { get; }
    public string Title => Track.Title;
    public string Artist => string.IsNullOrWhiteSpace(Track.Artist) ? (Track.IsYouTube ? "YouTube" : "Artista sconosciuto") : Track.Artist;
    public string Duration => Covers.FormatDuration(Track.DurationSeconds);
    public ImageSource? Cover => Covers.For(Track);
    public Visibility PlaceholderVisibility => Track.IsYouTube ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FavoriteVisibility => Track.Favorite ? Visibility.Visible : Visibility.Collapsed;

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
        }
    }

    public bool InLibrary
    {
        get => _inLibrary;
        set
        {
            if (_inLibrary == value) return;
            _inLibrary = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InLibrary)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AddVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AddedVisibility)));
        }
    }

    public Visibility AddVisibility => IsSearchResult && !InLibrary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AddedVisibility => IsSearchResult && InLibrary ? Visibility.Visible : Visibility.Collapsed;

    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

/// <summary>A row in the Albums / Artists / Playlists pages.</summary>
public sealed class GroupItem
{
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required IReadOnlyList<Track> Tracks { get; init; }
    public ImageSource? Cover => Covers.For(Tracks.FirstOrDefault(track => track.IsYouTube));
    public ImageSource? Cover2 => Covers.For(Tracks.Where(track => track.IsYouTube).Skip(1).FirstOrDefault());
    public ImageSource? Cover3 => Covers.For(Tracks.Where(track => track.IsYouTube).Skip(2).FirstOrDefault());
    public ImageSource? Cover4 => Covers.For(Tracks.Where(track => track.IsYouTube).Skip(3).FirstOrDefault());
    public string Initial => string.IsNullOrWhiteSpace(Title) ? "♫" : Title[..1].ToUpperInvariant();
}
