using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Lumi;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma"
    };

    /// <summary>Extra loudness for YouTube songs (180%), kept clean by a limiter inside the player.</summary>
    private const double BoostGain = 1.8;

    private readonly MediaPlayer _player = new();
    private readonly DispatcherTimer _positionTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.4) };
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private readonly Random _random = new();

    private LibraryState _state = new();
    private HashSet<string> _libraryIds = [];
    private List<Track> _queue = [];
    private int _queueIndex = -1;
    private Track? _currentTrack;
    private bool _isPlaying;
    private bool _isSeeking;
    private bool _allowClose;
    private Forms.NotifyIcon? _trayIcon;

    // Pages
    private string _page = "songs";
    private string _detailKind = string.Empty;
    private string _detailKey = string.Empty;
    private string _detailReturnPage = "playlists";
    private DateTime _cascadeUntil = DateTime.MinValue;

    // Search
    private CancellationTokenSource? _searchCancel;
    private string? _linkPlaylistId;
    private List<TrackItem>? _lastResults;
    private bool _suppressSuggest;
    private CancellationTokenSource? _suggestCancel;
    private Track? _similarSeed;

    // Magic radio
    private readonly HashSet<string> _radioPlayed = [];
    private Task? _radioExtending;

    // Home feed ("Per te")
    private List<FeedSection>? _feed;
    private DateTime _feedBuiltAt;
    private int _feedBuiltAtPlays;
    private int _playsSinceStart;
    private Task? _feedTask;

    // YouTube player (official IFrame player, created only when first needed)
    private Task? _youTubeInit;
    private TaskCompletionSource<bool>? _youTubeReady;
    private readonly Dictionary<string, TaskCompletionSource<List<string>>> _pendingPlaylists = new();
    private double _ytPosition;
    private double _ytDuration;
    private string? _boostScriptId;
    private bool _boostDisabled;

    private bool CurrentIsYouTube => _currentTrack?.IsYouTube == true;
    private string LibraryPath => Path.Combine(WebHost.DataRoot, "library.json");
    private Brush Aurora => (Brush)FindResource("AuroraBrush");
    private Brush Muted => (Brush)FindResource("MutedBrush");

    public MainWindow()
    {
        InitializeComponent();
        _player.MediaOpened += Player_MediaOpened;
        _player.MediaEnded += (_, _) => { if (!CurrentIsYouTube) OnTrackEnded(); };
        _player.MediaFailed += Player_MediaFailed;
        _positionTimer.Tick += PositionTimer_Tick;
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveStateNow(); };
        _searchTimer.Tick += async (_, _) => { _searchTimer.Stop(); await RunSuggestAsync(YtSearchBox.Text); };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); HideToast(); };
        // Coming back to Lumi with a playlist link or room code copied: offer it.
        Activated += (_, _) => { if (IsLoaded) CheckClipboard(); };
    }

    // =====================================================================
    // Window lifecycle
    // =====================================================================

    private void Window_SourceInitialized(object? sender, EventArgs e) => WindowChrome.UseDarkTitleBar(this);

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        LoadState();
        VolumeSlider.Value = _state.Settings!.Volume;
        UpdateModeButtons();
        UpdateRadioButton();
        foreach (var list in new Control[] { ResultsList, SongsList, DetailList, ArtistsList, PlaylistsList, AlbumsScroll, FeedScroll })
            SmoothScroll.Attach(list);
        StartBackdrop();
        ShowPage(_state.Tracks!.Count == 0 && _state.History!.Count == 0 ? "add" : "songs", animate: false);
        // Prepare the home in the background once the window is idle, so it is ready when you open it.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => EnsureFeed());
        _ = OpenLinkFromCommandLineAsync();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose && _state.Settings!.KeepPlayingInBackground && _isPlaying)
        {
            // Keep the music going, silently: no Windows notification.
            e.Cancel = true;
            EnsureTrayIcon();
            Hide();
            return;
        }

        _saveTimer.Stop();
        SaveStateNow();
        _positionTimer.Stop();
        _player.Close();
        YouTubeView.Dispose();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
    }

    public void BringToFront()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null) return;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Apri Lumi", null, (_, _) => Dispatcher.Invoke(BringToFront));
        menu.Items.Add("Riproduci / Pausa", null, (_, _) => Dispatcher.Invoke(TogglePlay));
        menu.Items.Add("Successivo", null, (_, _) => Dispatcher.Invoke(NextTrack));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Esci", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        System.Drawing.Icon? icon = null;
        try { icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { /* default */ }
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            Text = "Lumi",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(BringToFront);
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
    }

    // =====================================================================
    // Library storage
    // =====================================================================

    private void LoadState()
    {
        try
        {
            _state = File.Exists(LibraryPath)
                ? JsonSerializer.Deserialize<LibraryState>(File.ReadAllText(LibraryPath)) ?? new LibraryState()
                : new LibraryState();
        }
        catch
        {
            _state = new LibraryState();
        }
        NormalizeState();
    }

    private void NormalizeState()
    {
        _state.Tracks ??= [];
        _state.Playlists ??= [];
        _state.Settings ??= new PlayerSettings();
        _state.History ??= [];
        _state.Settings.Volume = Math.Clamp(_state.Settings.Volume, 0, 1);
        if (_state.Settings.Repeat is not ("off" or "all" or "one")) _state.Settings.Repeat = "off";
        _libraryIds = _state.Tracks.Select(track => track.Id).ToHashSet();
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveStateNow()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryPath)!);
            var tempPath = LibraryPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_state, _jsonOptions));
            File.Move(tempPath, LibraryPath, true);
        }
        catch (Exception ex)
        {
            ShowToast($"Impossibile salvare: {ex.Message}");
        }
    }

    private Track LibraryVersion(Track track) =>
        _state.Tracks!.FirstOrDefault(item => item.Id == track.Id) ?? track;

    private bool InLibrary(Track track) => _libraryIds.Contains(track.Id);

    private void AddToLibrary(Track track, bool toast = true)
    {
        if (InLibrary(track)) return;
        track.AddedAt = DateTimeOffset.UtcNow;
        _state.Tracks!.Add(track);
        _libraryIds.Add(track.Id);
        ScheduleSave();
        SyncRows(track);
        UpdateNowPlaying();
        if (_page == "add" && _lastResults is null) RefreshResults();
        if (toast) ShowToast("Aggiunto ai brani ✓");
    }

    private void RemoveFromLibrary(Track track)
    {
        _state.Tracks!.RemoveAll(item => item.Id == track.Id);
        foreach (var playlist in _state.Playlists!) playlist.TrackIds.Remove(track.Id);
        _libraryIds.Remove(track.Id);
        ScheduleSave();
        RefreshPage();
        UpdateNowPlaying();
        ShowToast("Rimosso dai brani");
    }

    // =====================================================================
    // Pages & navigation
    // =====================================================================

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page }) ShowPage(page);
    }

    private void GoToAdd_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("add");
        YtSearchBox.Focus();
    }

    private void ShowPage(string page, bool animate = true)
    {
        _page = page;
        var target = page switch
        {
            "add" => AddPage,
            "songs" => SongsPage,
            "albums" => AlbumsPage,
            "artists" => ArtistsPage,
            "playlists" => PlaylistsPage,
            _ => DetailPage
        };
        foreach (var child in new FrameworkElement[] { AddPage, SongsPage, AlbumsPage, ArtistsPage, PlaylistsPage, DetailPage })
            child.Visibility = child == target ? Visibility.Visible : Visibility.Collapsed;

        var tab = page == "detail" ? _detailReturnPage : page;
        foreach (var button in new[] { TabAdd, TabSongs, TabAlbums, TabArtists, TabPlaylists })
            button.Foreground = (string)button.Tag == tab ? Aurora : Muted;
        MoveTabIndicator(animate);

        RefreshPage(animate);
        if (animate) SlideIn(target, 0, 18);
    }

    private void RefreshPage(bool animate = false)
    {
        if (animate) _cascadeUntil = DateTime.UtcNow.AddMilliseconds(700);
        switch (_page)
        {
            case "add": RefreshResults(); break;
            case "songs": RefreshSongs(); break;
            case "albums": RefreshAlbums(); break;
            case "artists": RefreshArtists(); break;
            case "playlists": RefreshPlaylists(); break;
            case "detail": RefreshDetail(); break;
        }
    }

    private TrackItem Item(Track track, bool isSearchResult = false) =>
        new(track, isSearchResult, InLibrary(track), _currentTrack is not null && _currentTrack.Id == track.Id);

    private static bool Matches(Track track, string query) =>
        track.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        track.Artist.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
        track.Album.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    // ---------- Brani ----------

    private List<Track> SortedSongs()
    {
        var tracks = _state.Tracks!.AsEnumerable();
        var query = SongSearchBox.Text.Trim();
        if (query.Length > 0) tracks = tracks.Where(track => Matches(track, query));
        return (_state.Settings!.SongSort switch
        {
            "artist" => tracks.OrderBy(track => track.Artist, StringComparer.CurrentCultureIgnoreCase).ThenBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase),
            "recent" => tracks.OrderByDescending(track => track.AddedAt),
            _ => tracks.OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase)
        }).ToList();
    }

    private void RefreshSongs()
    {
        var songs = SortedSongs();
        SongsList.ItemsSource = songs.Select(track => Item(track)).ToList();
        SongCountText.Text = songs.Count == 1 ? "1 brano" : $"{songs.Count} brani";
        SongsEmpty.Visibility = _state.Tracks!.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SongSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshSongs();
        var query = SongSearchBox.Text.Trim();
        SongsYouTubeButton.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SongsYouTubeText.Text = query.Length > 22 ? $"Cerca “{query[..22]}…” su YouTube" : $"Cerca “{query}” su YouTube";
    }

    private void SortSongs_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var (key, label) in new[] { ("title", "Titolo"), ("artist", "Artista"), ("recent", "Aggiunti di recente") })
        {
            menu.Items.Add(MenuEntry(label, _state.Settings!.SongSort == key ? "" : string.Empty, () =>
            {
                _state.Settings.SongSort = key;
                ScheduleSave();
                RefreshPage(animate: true);
            }));
        }
        OpenMenu(menu, sender as FrameworkElement);
    }

    private void PlaySongs_Click(object sender, RoutedEventArgs e)
    {
        var songs = SortedSongs();
        if (songs.Count > 0) PlayFromList(songs, 0);
    }

    private void ShuffleSongs_Click(object sender, RoutedEventArgs e) => PlayShuffled(SortedSongs());

    // ---------- Album / Artisti / Playlist ----------

    private void RefreshAlbums()
    {
        var albums = _state.Tracks!
            .Where(track => !string.IsNullOrWhiteSpace(track.Album))
            .GroupBy(track => track.Album.Trim(), StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new GroupItem
            {
                Key = group.Key,
                Title = group.Key,
                Subtitle = group.GroupBy(track => track.Artist).OrderByDescending(g => g.Count()).First().Key is { Length: > 0 } artist ? artist : Count(group.Count()),
                Tracks = group.ToList()
            }).ToList();
        AlbumsGrid.ItemsSource = albums;
        AlbumsEmpty.Visibility = albums.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshArtists()
    {
        var query = ArtistSearchBox.Text.Trim();
        var artists = _state.Tracks!
            .Where(track => !string.IsNullOrWhiteSpace(track.Artist))
            .GroupBy(track => track.Artist.Trim(), StringComparer.CurrentCultureIgnoreCase)
            .Where(group => query.Length == 0 || group.Key.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new GroupItem { Key = group.Key, Title = group.Key, Subtitle = Count(group.Count()), Tracks = group.ToList() })
            .ToList();
        ArtistsList.ItemsSource = artists;
        ArtistsEmpty.Visibility = artists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPlaylists()
    {
        var query = PlaylistSearchBox.Text.Trim();
        var items = new List<GroupItem>();
        var favorites = _state.Tracks!.Where(track => track.Favorite).ToList();
        if (query.Length == 0 || "Mi piace".Contains(query, StringComparison.CurrentCultureIgnoreCase))
            items.Add(new GroupItem { Key = "favorites", Title = "Mi piace", Subtitle = Count(favorites.Count), Tracks = favorites });
        items.AddRange(_state.Playlists!
            .Where(playlist => query.Length == 0 || playlist.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(playlist => playlist.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(playlist =>
            {
                var tracks = TracksForPlaylist(playlist);
                return new GroupItem { Key = playlist.Id, Title = playlist.Name, Subtitle = Count(tracks.Count), Tracks = tracks };
            }));
        PlaylistsList.ItemsSource = items;
    }

    private static string Count(int count) => count == 1 ? "1 brano" : $"{count} brani";

    private List<Track> TracksForPlaylist(Playlist playlist)
    {
        var lookup = _state.Tracks!.GroupBy(track => track.Id).ToDictionary(group => group.Key, group => group.First());
        return playlist.TrackIds.Where(lookup.ContainsKey).Select(id => lookup[id]).ToList();
    }

    private void ArtistSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) RefreshArtists();
    }

    private void PlaylistSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) RefreshPlaylists();
    }

    private void AlbumCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GroupItem group }) OpenDetail("album", group.Key, "albums");
    }

    private void GroupRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: GroupItem group }) return;
        if (_page == "artists") OpenDetail("artist", group.Key, "artists");
        else OpenDetail(group.Key == "favorites" ? "favorites" : "playlist", group.Key, "playlists");
    }

    private void NewPlaylistMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Nuova playlist", "", () => CreatePlaylist(null)));
        menu.Items.Add(MenuEntry("Importa da YouTube…", "", ImportPlaylistFromLinkPrompt));
        OpenMenu(menu, sender as FrameworkElement);
    }

    private Playlist? CreatePlaylist(Track? withTrack)
    {
        var name = Prompt.Ask(this, "Nuova playlist", [("Nome", "")], "Crea")?[0];
        if (string.IsNullOrWhiteSpace(name)) return null;
        var playlist = new Playlist { Id = Guid.NewGuid().ToString("N"), Name = name.Trim() };
        if (withTrack is not null)
        {
            AddToLibrary(withTrack, toast: false);
            playlist.TrackIds.Add(withTrack.Id);
        }
        _state.Playlists!.Add(playlist);
        ScheduleSave();
        RefreshPage();
        ShowToast(withTrack is null ? $"Playlist “{playlist.Name}” creata" : $"Aggiunto a “{playlist.Name}”");
        return playlist;
    }

    // ---------- Dettaglio ----------

    private void OpenDetail(string kind, string key, string returnPage)
    {
        _detailKind = kind;
        _detailKey = key;
        _detailReturnPage = returnPage;
        DetailBackText.Text = returnPage switch { "albums" => "Album", "artists" => "Artisti", _ => "Playlist" };
        ShowPage("detail");
    }

    private Playlist? DetailPlaylist => _detailKind == "playlist" ? _state.Playlists!.FirstOrDefault(p => p.Id == _detailKey) : null;

    private List<Track> DetailTracks() => _detailKind switch
    {
        "album" => _state.Tracks!.Where(track => string.Equals(track.Album.Trim(), _detailKey, StringComparison.CurrentCultureIgnoreCase)).ToList(),
        "artist" => _state.Tracks!.Where(track => string.Equals(track.Artist.Trim(), _detailKey, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
        "favorites" => _state.Tracks!.Where(track => track.Favorite).OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
        _ => DetailPlaylist is { } playlist ? TracksForPlaylist(playlist) : []
    };

    private void RefreshDetail()
    {
        if (_detailKind == "playlist" && DetailPlaylist is null)
        {
            ShowPage("playlists");
            return;
        }
        var tracks = DetailTracks();
        DetailTitle.Text = _detailKind switch
        {
            "favorites" => "Mi piace",
            "playlist" => DetailPlaylist!.Name,
            _ => _detailKey
        };
        DetailSubtitle.Text = Count(tracks.Count);
        DetailMoreButton.Visibility = _detailKind == "playlist" ? Visibility.Visible : Visibility.Collapsed;
        DetailList.ItemsSource = tracks.Select(track => Item(track)).ToList();
    }

    private void DetailBack_Click(object sender, RoutedEventArgs e) => ShowPage(_detailReturnPage);

    private void PlayDetail_Click(object sender, RoutedEventArgs e)
    {
        var tracks = DetailTracks();
        if (tracks.Count > 0) PlayFromList(tracks, 0);
    }

    private void ShuffleDetail_Click(object sender, RoutedEventArgs e) => PlayShuffled(DetailTracks());

    private void DetailMore_Click(object sender, RoutedEventArgs e)
    {
        if (DetailPlaylist is not { } playlist) return;
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Rinomina", "", () =>
        {
            var name = Prompt.Ask(this, "Rinomina playlist", [("Nome", playlist.Name)], "Salva")?[0];
            if (string.IsNullOrWhiteSpace(name)) return;
            playlist.Name = name.Trim();
            ScheduleSave();
            RefreshDetail();
        }));
        menu.Items.Add(MenuEntry("Elimina playlist", "", () =>
        {
            if (Prompt.Ask(this, $"Eliminare “{playlist.Name}”?", [], "Elimina") is null) return;
            _state.Playlists!.Remove(playlist);
            ScheduleSave();
            ShowPage("playlists");
        }));
        OpenMenu(menu, sender as FrameworkElement);
    }

    // =====================================================================
    // Rows: click, menu, "+", magic
    // =====================================================================

    private void TrackRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: TrackItem item } row) return;
        var list = ItemsControl.ItemsControlFromItemContainer(row);
        var items = list?.ItemsSource as IEnumerable<TrackItem>;
        var tracks = items?.Select(i => i.Track).ToList() ?? [item.Track];
        PlayFromList(tracks, Math.Max(0, tracks.FindIndex(t => t.Id == item.Track.Id)));
    }

    private void TrackRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: TrackItem item } row) ShowTrackMenu(item.Track, row);
        e.Handled = true;
    }

    private void TrackMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrackItem item } element) ShowTrackMenu(item.Track, element);
    }

    private async void RowMagic_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrackItem item }) await ShowSimilarAsync(item.Track);
    }

    private void AddResult_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TrackItem item }) return;
        if (item.InLibrary)
        {
            ShowToast("Già nei tuoi brani");
            return;
        }
        AddToLibrary(item.Track);
    }

    private void ShowTrackMenu(Track track, FrameworkElement target)
    {
        // Only what matters: queue, magic, playlists, like. Clicking a row already plays it.
        track = LibraryVersion(track);
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Riproduci dopo", "\uE893", () => PlayNext(track)));
        menu.Items.Add(MenuEntry("Aggiungi in coda", "\uE8FD", () => AddToQueue(track)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("✨ Brani simili", "\uE721", () => _ = ShowSimilarAsync(track)));
        menu.Items.Add(MenuEntry("✨ Radio da questo brano", "\uE93E", () => StartRadio(track)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("Aggiungi a playlist…", "\uE710", () => Dispatcher.BeginInvoke(() => ShowAddToPlaylistMenu(track, target))));
        menu.Items.Add(MenuEntry(track.Favorite ? "Togli da Mi piace" : "Mi piace", track.Favorite ? "\uEB52" : "\uEB51", () => ToggleFavorite(track)));
        if (_page == "detail" && DetailPlaylist is { } playlist && playlist.TrackIds.Contains(track.Id))
        {
            menu.Items.Add(MenuEntry("Togli dalla playlist", "\uE738", () =>
            {
                playlist.TrackIds.Remove(track.Id);
                ScheduleSave();
                RefreshDetail();
            }));
        }
        if (InLibrary(track))
        {
            menu.Items.Add(MenuEntry("Modifica info…", "\uE70F", () => EditTrack(track)));
            menu.Items.Add(MenuEntry("Rimuovi dai brani", "\uE74D", () => RemoveFromLibrary(track)));
        }
        OpenMenu(menu, target);
    }

    public void ShowAddToPlaylistMenu(Track track, FrameworkElement? target)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Nuova playlist…", "", () => CreatePlaylist(track)));
        if (_state.Playlists!.Count > 0) menu.Items.Add(new Separator());
        foreach (var playlist in _state.Playlists.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            menu.Items.Add(MenuEntry(playlist.Name, playlist.TrackIds.Contains(track.Id) ? "" : "", () =>
            {
                AddToLibrary(track, toast: false);
                if (!playlist.TrackIds.Contains(track.Id)) playlist.TrackIds.Add(track.Id);
                ScheduleSave();
                RefreshPage();
                ShowToast($"Aggiunto a “{playlist.Name}”");
            }));
        }
        OpenMenu(menu, target);
    }

    private void ToggleFavorite(Track track)
    {
        AddToLibrary(track, toast: false);
        track.Favorite = !track.Favorite;
        ScheduleSave();
        RefreshPage();
        UpdateNowPlaying();
        Pop(NowFavButton, 0.6);
        if (track.Favorite && NowPanel.IsVisible) Sparkle(NowFavButton, 12, spread: 70);
        ShowToast(track.Favorite ? "Aggiunto a Mi piace ♥" : "Tolto da Mi piace");
    }

    private void EditTrack(Track track)
    {
        var values = Prompt.Ask(this, "Modifica info", [("Titolo", track.Title), ("Artista", track.Artist), ("Album", track.Album)], "Salva");
        if (values is null) return;
        if (!string.IsNullOrWhiteSpace(values[0])) track.Title = values[0].Trim();
        track.Artist = values[1].Trim();
        track.Album = values[2].Trim();
        ScheduleSave();
        RefreshPage();
        UpdateNowPlaying();
    }

    private static MenuItem MenuEntry(string header, string glyph, Action action)
    {
        var item = new MenuItem { Header = header, Tag = glyph };
        item.Click += (_, _) =>
        {
            try { action(); }
            catch (Exception ex) { App.Log(ex); }
        };
        return item;
    }

    private static void OpenMenu(ContextMenu menu, FrameworkElement? target)
    {
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.Opened += (_, _) =>
        {
            // Menus pop in with a little spring.
            menu.RenderTransformOrigin = new Point(0, 0);
            var scale = new ScaleTransform(0.92, 0.92);
            menu.RenderTransform = scale;
            var grow = new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(380)) { EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 6 } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            menu.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        };
        menu.IsOpen = true;
    }

    /// <summary>Updates every visible row that shows this track (added / current / favorite).</summary>
    private void SyncRows(Track? track = null)
    {
        var visible = new[] { ResultsList, SongsList, DetailList }
            .Select(list => list.ItemsSource as IEnumerable<TrackItem>)
            .Append(_feed?.SelectMany(section => section.Items));
        foreach (var items in visible)
        {
            if (items is null) continue;
            foreach (var item in items)
            {
                item.InLibrary = InLibrary(item.Track);
                item.IsCurrent = _currentTrack is not null && item.Track.Id == _currentTrack.Id;
                if (track is not null && item.Track.Id == track.Id) item.Refresh();
            }
        }
    }

    // =====================================================================
    // YouTube search (inline, suggestions dropdown)
    // =====================================================================

    private void YtSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSuggest) return;
        _searchTimer.Stop();
        if (string.IsNullOrWhiteSpace(YtSearchBox.Text))
        {
            _suggestCancel?.Cancel();
            _searchCancel?.Cancel();
            SuggestPopup.IsOpen = false;
            _similarSeed = null;
            _lastResults = null;
            RefreshResults();
            return;
        }
        _searchTimer.Start();
    }

    // Typing shows live song previews (with covers) under the search bar; Enter shows every result.
    private List<TrackItem>? _previewItems;

    private async Task RunSuggestAsync(string text)
    {
        var query = text.Trim();
        _suggestCancel?.Cancel();
        if (query.Length == 0) { SuggestPopup.IsOpen = false; return; }
        if (Soundroom.TryParse(query, out var room))
        {
            SuggestPopup.IsOpen = false;
            await JoinRoomAsync(room!);
            return;
        }
        if (YouTube.ParseVideoId(query) is not null || YouTube.ParsePlaylistId(query) is not null)
        {
            SuggestPopup.IsOpen = false;
            await RunSearchAsync(query);
            return;
        }
        var cancel = new CancellationTokenSource();
        _suggestCancel = cancel;
        try
        {
            var hits = await Task.Run(() => YouTube.SearchQuickAsync(query, cancel.Token), cancel.Token);
            if (cancel.IsCancellationRequested || YtSearchBox.Text.Trim() != query) return;
            _previewItems = hits.Where(hit => hit.DurationSeconds is >= 45 and <= 900 && !CompilationTitle.IsMatch(hit.Title)).Take(6).Select(HitToTrack).Select(track => Item(LibraryVersion(track), isSearchResult: true)).ToList();
            SuggestList.ItemsSource = _previewItems;
            SuggestList.SelectedIndex = -1;
            SuggestAllText.Text = $"Tutti i risultati per “{(query.Length > 40 ? query[..40] + "…" : query)}”";
            SuggestPopup.IsOpen = _previewItems.Count > 0 && YtSearchBox.IsKeyboardFocusWithin;
            if (_previewItems.Count == 0) await RunSearchAsync(query);
        }
        catch
        {
            if (cancel.IsCancellationRequested) return;
            SuggestPopup.IsOpen = false;
            await RunSearchAsync(query);
        }
    }

    private async void YtSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var count = SuggestList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when SuggestPopup.IsOpen && count > 0:
                SuggestList.SelectedIndex = (SuggestList.SelectedIndex + 1) % count;
                e.Handled = true;
                break;
            case Key.Up when SuggestPopup.IsOpen && count > 0:
                SuggestList.SelectedIndex = SuggestList.SelectedIndex <= 0 ? count - 1 : SuggestList.SelectedIndex - 1;
                e.Handled = true;
                break;
            case Key.Escape:
                SuggestPopup.IsOpen = false;
                e.Handled = true;
                break;
            case Key.Enter:
                e.Handled = true;
                if (SuggestPopup.IsOpen && SuggestList.SelectedIndex >= 0) PlayPreview(SuggestList.SelectedIndex);
                else await SearchFor(YtSearchBox.Text);
                break;
        }
    }

    private void Suggestion_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem row) PlayPreview(SuggestList.ItemContainerGenerator.IndexFromContainer(row));
    }

    private void PlayPreview(int index)
    {
        if (_previewItems is null || index < 0 || index >= _previewItems.Count) return;
        SuggestPopup.IsOpen = false;
        PlayFromList(_previewItems.Select(item => item.Track).ToList(), index);
    }

    private async void SuggestAll_Click(object sender, RoutedEventArgs e) => await SearchFor(YtSearchBox.Text);

    private async Task SearchFor(string query)
    {
        _searchTimer.Stop();
        _suggestCancel?.Cancel();
        SuggestPopup.IsOpen = false;
        SetSearchText(query);
        await RunSearchAsync(query);
    }

    private void SetSearchText(string text)
    {
        _suppressSuggest = true;
        YtSearchBox.Text = text;
        YtSearchBox.CaretIndex = YtSearchBox.Text.Length;
        _suppressSuggest = false;
    }

    private async void SongsYouTube_Click(object sender, RoutedEventArgs e)
    {
        var query = SongSearchBox.Text.Trim();
        if (query.Length == 0) return;
        ShowPage("add");
        await SearchFor(query);
    }

    private void RefreshResults()
    {
        if (_lastResults is not null && (_similarSeed is not null || !string.IsNullOrWhiteSpace(YtSearchBox.Text)))
        {
            foreach (var item in _lastResults)
            {
                item.InLibrary = InLibrary(item.Track);
                item.IsCurrent = _currentTrack is not null && item.Track.Id == _currentTrack.Id;
            }
            if (!ReferenceEquals(ResultsList.ItemsSource, _lastResults)) ResultsList.ItemsSource = _lastResults;
            return;
        }

        _lastResults = null;
        _linkPlaylistId = null;
        _similarSeed = null;
        ResultsList.Opacity = 1;
        ImportLinkButton.Visibility = Visibility.Collapsed;
        ResultsRadioButton.Visibility = Visibility.Collapsed;
        SetSearchStatus(null);
        SetResultsMode(false);
        EnsureFeed();
    }

    /// <summary>Search / similar results, or the "Per te" home when the search box is empty.</summary>
    private void SetResultsMode(bool results)
    {
        var showResults = results ? Visibility.Visible : Visibility.Collapsed;
        ResultsHeader.Visibility = showResults;
        ResultsList.Visibility = showResults;
        if (!results) SearchStatusPanel.Visibility = Visibility.Collapsed;
        if (FeedScroll.Visibility != (results ? Visibility.Collapsed : Visibility.Visible))
        {
            FeedScroll.Visibility = results ? Visibility.Collapsed : Visibility.Visible;
            if (!results) SlideIn(FeedScroll, 0, 16);
        }
    }

    // =====================================================================
    // Home feed "Per te": recommendations from what you listen to
    // =====================================================================

    private void RefreshFeed_Click(object sender, RoutedEventArgs e) => EnsureFeed(force: true);

    private void EnsureFeed(bool force = false)
    {
        var hour = DateTime.Now.Hour;
        FeedGreeting.Text = hour < 5 ? "Buonanotte" : hour < 12 ? "Buongiorno" : hour < 18 ? "Buon pomeriggio" : "Buonasera";
        if (_feedTask is { IsCompleted: false }) return;
        var fresh = _feed is not null && DateTime.UtcNow - _feedBuiltAt < TimeSpan.FromMinutes(25) && _playsSinceStart - _feedBuiltAtPlays < 4;
        if (!force && fresh)
        {
            if (!ReferenceEquals(FeedSections.ItemsSource, _feed)) ShowFeed();
            return;
        }
        _feedTask = BuildFeedAsync();
    }

    private void ShowFeed()
    {
        foreach (var item in _feed!.SelectMany(section => section.Items))
        {
            item.InLibrary = InLibrary(item.Track);
            item.IsCurrent = _currentTrack is not null && item.Track.Id == _currentTrack.Id;
        }
        _cascadeUntil = DateTime.UtcNow.AddMilliseconds(900);
        FeedSections.ItemsSource = _feed;
        FeedHint.Text = _state.History!.Count > 0 || _state.Tracks!.Count > 0
            ? "Scelti per te in base a quello che ascolti"
            : "Ascolta qualcosa: la home impara i tuoi gusti";
    }

    private async Task BuildFeedAsync()
    {
        if (_feed is null)
        {
            FeedLoading.Visibility = Visibility.Visible;
            ((RotateTransform)FeedSpinner.RenderTransform).BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        try
        {
            var sections = await ComputeFeedAsync();
            if (sections.Count > 0)
            {
                _feed = sections;
                _feedBuiltAt = DateTime.UtcNow;
                _feedBuiltAtPlays = _playsSinceStart;
                ShowFeed();
                TestLog($"feed: {string.Join(" | ", sections.Select(s => $"{s.Title} ({s.Items.Count})"))}");
            }
            else if (_feed is null)
            {
                FeedHint.Text = "YouTube non raggiungibile: riprova tra poco";
            }
        }
        finally
        {
            FeedLoading.Visibility = Visibility.Collapsed;
            ((RotateTransform)FeedSpinner.RenderTransform).BeginAnimation(RotateTransform.AngleProperty, null);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex CompilationTitle = new(@"\b(top\s?\d+|mix|compilation|playlist|mashup|medley|full album|nonstop|non stop|hits?\s?20\d\d|canzoni|best of|\d+\s?hours?|ore di)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task<List<FeedSection>> ComputeFeedAsync()
    {
        // ---- Snapshot of your taste (UI thread) ----
        var history = _state.History!.ToList();
        var library = _state.Tracks!.ToList();
        var libraryIds = library.Select(track => track.Id).ToHashSet();
        var recentlyPlayed = history.Take(15).Select(entry => YouTubeTrackId(entry.VideoId)).ToHashSet();

        var seeds = history.Select(entry => (entry.VideoId, entry.Title, entry.Artist)).ToList();
        if (seeds.Count == 0)
            seeds = library.Where(track => track.IsYouTube)
                .OrderByDescending(track => track.Favorite).ThenByDescending(track => track.PlayCount).ThenByDescending(track => track.AddedAt)
                .Select(track => (track.VideoId, track.Title, track.Artist)).ToList();
        var recentSeeds = seeds.DistinctBy(seed => seed.VideoId).Take(3).ToList();
        var topSeed = library.Where(track => track.IsYouTube && recentSeeds.All(seed => seed.VideoId != track.VideoId))
            .OrderByDescending(track => track.PlayCount + (track.Favorite ? 3 : 0)).FirstOrDefault();

        var artistScore = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var entry in history.Take(40).Where(entry => !string.IsNullOrWhiteSpace(entry.Artist)))
            artistScore[entry.Artist] = artistScore.GetValueOrDefault(entry.Artist) + 2;
        foreach (var track in library.Where(track => !string.IsNullOrWhiteSpace(track.Artist)))
            artistScore[track.Artist] = artistScore.GetValueOrDefault(track.Artist) + 1 + track.PlayCount + (track.Favorite ? 2 : 0);
        var topArtists = artistScore.OrderByDescending(pair => pair.Value).Select(pair => pair.Key).Take(2).ToList();

        // ---- Fetch in parallel, off the UI thread (keeps animations smooth) ----
        static Task<List<YouTube.SearchHit>> Safe(Func<Task<List<YouTube.SearchHit>>> fetch) =>
            Task.Run(async () => { try { return await fetch(); } catch { return new List<YouTube.SearchHit>(); } });

        var related = recentSeeds.Select(seed => Safe(() => YouTube.RelatedAsync(seed.VideoId, CancellationToken.None))).ToList();
        var topRelated = topSeed is null ? Task.FromResult(new List<YouTube.SearchHit>()) : Safe(() => YouTube.RelatedAsync(topSeed.VideoId, CancellationToken.None));
        var artistHits = topArtists.Select(artist => Safe(() => YouTube.SearchAsync(artist, CancellationToken.None))).ToList();
        var newUser = recentSeeds.Count == 0;
        var popular = newUser ? Safe(() => YouTube.SearchAsync("official music video 2026", CancellationToken.None)) : Task.FromResult(new List<YouTube.SearchHit>());
        var italy = newUser ? Safe(() => YouTube.SearchAsync("nuovo singolo videoclip ufficiale 2026", CancellationToken.None)) : Task.FromResult(new List<YouTube.SearchHit>());
        await Task.WhenAll(related.Cast<Task>().Concat(artistHits).Append(topRelated).Append(popular).Append(italy));

        // ---- Compose sections ----
        var used = new HashSet<string>();
        // Same song uploaded twice (lyrics video, official audio…) counts as known too.
        static string SongKey(string title) => new string(title.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var knownSongs = library.Select(track => SongKey(track.Title)).Concat(history.Take(15).Select(entry => SongKey(entry.Title))).ToHashSet();
        var usedSongs = new HashSet<string>();
        List<TrackItem> Pick(IEnumerable<YouTube.SearchHit> hits, int max, bool skipKnown = true) => hits
            .Where(hit => hit.DurationSeconds is >= 60 and <= 600 && !CompilationTitle.IsMatch(hit.Title)) // songs, not compilations or snippets
            .Select(HitToTrack)
            .Where(track => !skipKnown || (!libraryIds.Contains(track.Id) && !recentlyPlayed.Contains(track.Id) && !knownSongs.Contains(SongKey(track.Title))))
            .Where(track => used.Add(track.Id) && usedSongs.Add(SongKey(track.Title)))
            .Take(max)
            .Select(track => Item(LibraryVersion(track), isSearchResult: true))
            .ToList();

        var sections = new List<FeedSection>();
        void Add(string title, string subtitle, List<TrackItem> items)
        {
            if (items.Count >= 3) sections.Add(new FeedSection { Title = title, Subtitle = subtitle, Items = items });
        }

        if (recentSeeds.Count > 0)
        {
            // Round-robin across your last songs so "Per te" mixes all of them.
            var lists = related.Select(task => task.Result).ToList();
            var mixed = Enumerable.Range(0, lists.Count == 0 ? 0 : lists.Max(list => list.Count))
                .SelectMany(i => lists.Where(list => i < list.Count).Select(list => list[i]));
            Add("✨ Per te", "Un mix nuovo da quello che hai ascoltato", Pick(mixed, 20));
        }
        if (topSeed is not null)
            Add($"Perché ascolti “{topSeed.Title}”", topSeed.Artist, Pick(topRelated.Result, 15));
        for (var i = 0; i < topArtists.Count; i++)
            Add($"Altro da {topArtists[i]}", "Dai tuoi artisti", Pick(artistHits[i].Result, 15));

        var replay = library.Where(track => track.PlayCount > 0 || track.LastPlayedAt is not null)
            .OrderByDescending(track => track.PlayCount).ThenByDescending(track => track.LastPlayedAt)
            .Take(15).Select(track => Item(track)).ToList();
        Add("Riascolta", "I tuoi più ascoltati", replay);
        Add("Aggiunti di recente", string.Empty, library.OrderByDescending(track => track.AddedAt).Take(15).Select(track => Item(track)).ToList());

        if (newUser)
        {
            Add("🔥 Popolari ora", "Le hit del momento", Pick(popular.Result, 20, skipKnown: false));
            Add("Nuove uscite", "Singoli appena usciti", Pick(italy.Result, 20, skipKnown: false));
        }
        return sections;
    }

    private void CarouselLeft_Click(object sender, RoutedEventArgs e) => ScrollCarousel(sender, -1);

    private void CarouselRight_Click(object sender, RoutedEventArgs e) => ScrollCarousel(sender, 1);

    private static void ScrollCarousel(object sender, int direction)
    {
        // The carousel is the ListBox in the same section as the arrow.
        DependencyObject? node = sender as DependencyObject;
        while (node is not null && node is not ContentPresenter) node = VisualTreeHelper.GetParent(node);
        if (node is null) return;
        var list = FindChild<ListBox>(node);
        var viewer = list is null ? null : FindChild<ScrollViewer>(list);
        if (viewer is not null) SmoothScroll.ScrollHorizontally(viewer, direction * Math.Max(200, viewer.ViewportWidth * 0.8));
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private void SetSearchStatus(string? text, bool busy = false)
    {
        SearchStatusPanel.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        SearchStatus.Text = text ?? string.Empty;
        SearchSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        var rotate = (RotateTransform)SearchSpinner.RenderTransform;
        rotate.BeginAnimation(RotateTransform.AngleProperty, busy
            ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }

    private void ShowResults(List<Track> tracks, string heading)
    {
        SetResultsMode(true);
        _lastResults = tracks.Select(track => Item(LibraryVersion(track), isSearchResult: true)).ToList();
        _cascadeUntil = DateTime.UtcNow.AddMilliseconds(800);
        ResultsList.ItemsSource = _lastResults;
        if (_lastResults.Count > 0) ResultsList.ScrollIntoView(_lastResults[0]);
        ResultsHeading.Text = heading;
        ResultsList.Opacity = 1;
    }

    private async Task RunSearchAsync(string text)
    {
        var query = text.Trim();
        if (query.Length == 0) return;

        _searchCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _searchCancel = cancel;
        _similarSeed = null;
        ResultsRadioButton.Visibility = Visibility.Collapsed;
        SetResultsMode(true);
        if (_lastResults is null) SetSearchStatus("Cerco…", busy: true);
        ResultsList.Opacity = 0.55;

        try
        {
            List<Track> tracks;
            _linkPlaylistId = YouTube.ParsePlaylistId(query);
            var linkVideo = YouTube.ParseVideoId(query);
            if (linkVideo is not null) tracks = [await CreateYouTubeTrackAsync(linkVideo, null, null)];
            else if (_linkPlaylistId is not null) tracks = [];
            else tracks = (await YouTube.SearchAsync(query, cancel.Token)).Select(HitToTrack).ToList();
            if (cancel.IsCancellationRequested) return;

            ShowResults(tracks, _linkPlaylistId is not null && tracks.Count == 0 ? "Playlist YouTube" : "Risultati");
            ImportLinkButton.Visibility = _linkPlaylistId is not null ? Visibility.Visible : Visibility.Collapsed;
            SetSearchStatus(tracks.Count == 0 && _linkPlaylistId is null ? "Nessun risultato" : null);
        }
        catch (OperationCanceledException)
        {
            // A newer search replaced this one.
        }
        catch
        {
            if (cancel.IsCancellationRequested) return;
            SetSearchStatus("YouTube non raggiungibile");
        }
        finally
        {
            if (!cancel.IsCancellationRequested) ResultsList.Opacity = 1;
        }
    }

    private static Track HitToTrack(YouTube.SearchHit hit)
    {
        var (title, artist) = YouTube.SplitMetadata(hit.Title, hit.Channel);
        return new Track
        {
            Id = YouTubeTrackId(hit.VideoId),
            Source = "youtube",
            VideoId = hit.VideoId,
            Title = string.IsNullOrWhiteSpace(title) ? hit.Title : title,
            Artist = artist,
            DurationSeconds = hit.DurationSeconds
        };
    }

    private async void ImportLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_linkPlaylistId is not null) await ImportYouTubePlaylistAsync(_linkPlaylistId);
    }

    private void ImportPlaylistFromLinkPrompt()
    {
        var link = Prompt.Ask(this, "Importa playlist da YouTube", [("Link della playlist", "")], "Importa")?[0];
        if (string.IsNullOrWhiteSpace(link)) return;
        var listId = YouTube.ParsePlaylistId(link);
        if (listId is null)
        {
            ShowToast("Link di playlist non valido");
            return;
        }
        _ = ImportYouTubePlaylistAsync(listId);
    }

    private static string YouTubeTrackId(string videoId) => $"yt:{videoId}";

    private static async Task<Track> CreateYouTubeTrackAsync(string videoId, string? titleHint, string? authorHint)
    {
        var rawTitle = titleHint ?? string.Empty;
        var rawAuthor = authorHint ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            var info = await YouTube.GetInfoAsync(YouTube.WatchUrl(videoId));
            if (info is not null)
            {
                rawTitle = info.Value.Title;
                rawAuthor = info.Value.Author;
            }
        }
        var (title, artist) = YouTube.SplitMetadata(rawTitle, rawAuthor);
        return new Track
        {
            Id = YouTubeTrackId(videoId),
            Source = "youtube",
            VideoId = videoId,
            Title = string.IsNullOrWhiteSpace(title) ? videoId : title,
            Artist = artist
        };
    }

    /// <summary>Video ids of a playlist or YouTube Mix, read through the official player.</summary>
    private async Task<List<string>> ResolvePlaylistAsync(string listId)
    {
        await EnsureYouTubeAsync();
        var pending = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPlaylists[listId] = pending;
        await YouTubeView.CoreWebView2!.ExecuteScriptAsync($"lumi.resolvePlaylist({JsonSerializer.Serialize(listId)})");
        var finished = await Task.WhenAny(pending.Task, Task.Delay(TimeSpan.FromSeconds(25)));
        _pendingPlaylists.Remove(listId);
        return finished == pending.Task ? (await pending.Task).Distinct().ToList() : [];
    }

    private async Task<List<Track>> TracksForIdsAsync(IReadOnlyList<string> ids)
    {
        var known = _state.Tracks!.Where(track => track.IsYouTube).GroupBy(track => track.VideoId).ToDictionary(g => g.Key, g => g.First());
        var result = new Track?[ids.Count];
        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(ids.Select(async (id, index) =>
        {
            if (known.TryGetValue(id, out var existing))
            {
                result[index] = existing;
                return;
            }
            await gate.WaitAsync();
            try { result[index] = await CreateYouTubeTrackAsync(id, null, null); }
            finally { gate.Release(); }
        }));
        return result.Where(track => track is not null).Select(track => track!).ToList();
    }

    /// <summary>Imports a public or unlisted YouTube playlist as a Lumi playlist.</summary>
    public async Task ImportYouTubePlaylistAsync(string listId)
    {
        ShowToast("Leggo la playlist…", sticky: true);
        List<string> ids;
        try
        {
            ids = await ResolvePlaylistAsync(listId);
        }
        catch (Exception ex)
        {
            ShowToast($"Importazione non riuscita: {ex.Message}");
            UpdateNowPlaying();
            return;
        }
        UpdateNowPlaying();

        if (ids.Count == 0)
        {
            ShowToast("Playlist privata o vuota");
            return;
        }

        var info = await YouTube.GetInfoAsync($"https://www.youtube.com/playlist?list={listId}");
        var suggested = string.IsNullOrWhiteSpace(info?.Title) ? "Playlist YouTube" : info!.Value.Title;
        var name = Prompt.Ask(this, $"Importa {ids.Count} brani", [("Nome della playlist", suggested)], "Importa")?[0];
        if (string.IsNullOrWhiteSpace(name)) return;

        ShowToast($"Importo {ids.Count} brani…", sticky: true);
        foreach (var track in await TracksForIdsAsync(ids)) AddToLibrary(track, toast: false);
        var playlist = new Playlist { Id = Guid.NewGuid().ToString("N"), Name = name.Trim(), TrackIds = ids.Select(YouTubeTrackId).ToList() };
        _state.Playlists!.Add(playlist);
        ScheduleSave();
        ShowToast($"“{playlist.Name}” importata");
        OpenDetail("playlist", playlist.Id, "playlists");
    }

    // =====================================================================
    // ✨ Magic: similar songs + endless radio
    // =====================================================================

    /// <summary>
    /// Songs similar to <paramref name="seed"/>: the YouTube "Mix" of that song (read through the official player),
    /// or — for local files or when no Mix exists — a search for the same artist.
    /// </summary>
    private async Task<List<Track>> FindSimilarAsync(Track seed, int max)
    {
        var ids = new List<string>();
        if (seed.IsYouTube)
        {
            try { ids = await ResolvePlaylistAsync("RD" + seed.VideoId); } catch { /* fall back to search */ }
        }
        ids = ids.Where(id => id != seed.VideoId).Distinct().Take(max).ToList();
        if (ids.Count > 0) return await TracksForIdsAsync(ids);

        var query = string.IsNullOrWhiteSpace(seed.Artist) ? seed.Title : seed.Artist;
        var hits = await YouTube.SearchAsync(query, CancellationToken.None);
        return hits.Where(hit => hit.VideoId != seed.VideoId).Take(max).Select(HitToTrack).Select(LibraryVersion).ToList();
    }

    private async Task ShowSimilarAsync(Track seed)
    {
        ShowPage("add");
        _searchCancel?.Cancel();
        _similarSeed = seed;
        SetSearchText(string.Empty);
        SuggestPopup.IsOpen = false;
        ImportLinkButton.Visibility = Visibility.Collapsed;
        ResultsRadioButton.Visibility = Visibility.Collapsed;
        ResultsHeading.Text = $"✨ Simili a “{seed.Title}”";
        ResultsList.ItemsSource = null;
        SetResultsMode(true);
        SetSearchStatus("La bacchetta magica cerca brani simili…", busy: true);
        try
        {
            var similar = await FindSimilarAsync(seed, 30);
            TestLog($"similar to {seed.VideoId}: {similar.Count} -> {string.Join(" | ", similar.Take(6).Select(t => $"{t.Artist} - {t.Title}"))}");
            UpdateNowPlaying(); // hide the player card again if nothing is playing
            if (!ReferenceEquals(_similarSeed, seed)) return;
            ShowResults(similar, $"✨ Simili a “{seed.Title}”");
            SetSearchStatus(similar.Count == 0 ? "Nessun brano simile trovato" : null);
            ResultsRadioButton.Visibility = similar.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch
        {
            if (ReferenceEquals(_similarSeed, seed)) SetSearchStatus("YouTube non raggiungibile");
        }
    }

    private void ResultsRadio_Click(object sender, RoutedEventArgs e)
    {
        if (_similarSeed is null || _lastResults is null) return;
        SetAutoRadio(true);
        PlayFromList(new[] { LibraryVersion(_similarSeed) }.Concat(_lastResults.Select(item => item.Track)).ToList(), 0);
        ShowToast("✨ Radio avviata");
    }

    private void StartRadio(Track seed)
    {
        SetAutoRadio(true);
        _radioPlayed.Clear();
        PlayFromList([seed], 0);
        _ = ExtendRadioAsync();
        ShowToast("✨ Radio avviata: continua all'infinito");
    }

    private void ToggleRadio_Click(object sender, RoutedEventArgs e)
    {
        SetAutoRadio(!_state.Settings!.AutoRadio);
        Pop(RadioButton, 0.9);
        ShowToast(_state.Settings.AutoRadio ? "✨ Radio infinita attiva" : "Radio infinita disattivata");
        if (_state.Settings.AutoRadio) _ = ExtendRadioAsync();
    }

    private void SetAutoRadio(bool on)
    {
        _state.Settings!.AutoRadio = on;
        ScheduleSave();
        UpdateRadioButton();
    }

    private void UpdateRadioButton()
    {
        var on = _state.Settings!.AutoRadio;
        RadioButton.Style = (Style)FindResource(on ? "AuroraButton" : "PillButton");
        RadioText.Text = "Radio";
        MiniRadioBadge.Visibility = on && _currentTrack is not null ? Visibility.Visible : Visibility.Collapsed;
        var dj = Edition.IsSupporter && _state.Settings.Crossfade;
        DjButton.Style = (Style)FindResource(dj ? "AuroraButton" : "PillButton");
        DjText.Text = Edition.IsSupporter ? "DJ" : "DJ ✦";
    }

    /// <summary>When the queue is about to end, append similar songs so the music never stops.</summary>
    private Task ExtendRadioAsync()
    {
        if (!_state.Settings!.AutoRadio || _currentTrack is null) return Task.CompletedTask;
        if (_queue.Count - 1 - _queueIndex > 1) return Task.CompletedTask;
        if (_radioExtending is { IsCompleted: false }) return _radioExtending;
        _radioExtending = ExtendRadioCoreAsync(_currentTrack);
        return _radioExtending;
    }

    private async Task ExtendRadioCoreAsync(Track seed)
    {
        try
        {
            var queued = _queue.Select(track => track.Id).ToHashSet();
            var similar = await FindSimilarAsync(seed, 25);
            var fresh = similar.Where(track => !queued.Contains(track.Id) && !_radioPlayed.Contains(track.Id)).Take(15).ToList();
            if (fresh.Count == 0) fresh = similar.Where(track => !queued.Contains(track.Id)).Take(10).ToList();
            _queue.AddRange(fresh);
            TestLog($"radio: +{fresh.Count} after {seed.VideoId}, queue {_queue.Count}");
            PlanNext();
        }
        catch (Exception ex)
        {
            App.Log(ex); // Offline: the queue simply ends.
        }
    }

    // =====================================================================
    // Queue & playback
    // =====================================================================

    private void PlayFromList(IReadOnlyList<Track> tracks, int index, double startAt = 0)
    {
        if (tracks.Count == 0) return;
        _queue = tracks.ToList();
        _queueIndex = Math.Clamp(index, 0, _queue.Count - 1);
        StartTrack(_queue[_queueIndex], startAt);
    }

    private void PlayShuffled(List<Track> tracks)
    {
        if (tracks.Count == 0) return;
        _state.Settings!.Shuffle = true;
        UpdateModeButtons();
        ScheduleSave();
        PlayFromList(tracks, _random.Next(tracks.Count));
    }

    private void PlayNext(Track track)
    {
        if (_currentTrack is null)
        {
            PlayFromList([track], 0);
            return;
        }
        _queue.Insert(Math.Min(_queueIndex + 1, _queue.Count), track);
        PlanNext();
        ShowToast("Arriva subito dopo ✓");
    }

    private void AddToQueue(Track track)
    {
        if (_currentTrack is null)
        {
            PlayFromList([track], 0);
            return;
        }
        _queue.Add(track);
        PlanNext();
        ShowToast("Aggiunto in coda ✓");
    }

    /// <param name="startAt">Seconds into the song (Soundroom joins mid-song).</param>
    /// <param name="alreadyPlaying">DJ mode already faded this song in: only update the app.</param>
    private void StartTrack(Track track, double startAt = 0, bool alreadyPlaying = false)
    {
        if (!track.IsYouTube && !File.Exists(track.FilePath))
        {
            ShowToast("File non trovato");
            return;
        }

        var wasYouTube = CurrentIsYouTube;
        var wasEmpty = _currentTrack is null;
        _currentTrack = track;
        _radioPlayed.Add(track.Id);
        RecordListen(track);
        PositionSlider.Value = 0;
        ElapsedText.Text = "0:00";
        PositionSlider.Maximum = Math.Max(1, track.DurationSeconds);
        DurationText.Text = Covers.FormatDuration(track.DurationSeconds) is { Length: > 0 } d ? d : "0:00";

        if (track.IsYouTube)
        {
            _player.Stop();
            _ytPosition = startAt;
            _ytDuration = track.DurationSeconds;
            if (!alreadyPlaying) _ = PlayYouTubeAsync(track, startAt);
        }
        else
        {
            if (wasYouTube)
            {
                RunPlayerScript("lumi.pause()");
                SetPlayerMemory(low: true);
            }
            try
            {
                _player.Open(new Uri(track.FilePath, UriKind.Absolute));
                _player.Volume = VolumeSlider.Value;
                _player.Play();
            }
            catch (Exception ex)
            {
                App.Log(ex);
                ShowToast("Questo file non si può riprodurre");
            }
        }

        _isPlaying = true;
        _positionTimer.Start();
        UpdateNowPlaying();
        SyncRows();
        if (wasEmpty) SlideIn(NowPanel, 400, 0);
        Pop(MiniPlayer, 0.94);
        Pop(MediaCard, 0.9);
        SpinCover();
        _ = ApplyCoverColorsAsync(track);
        _ = ExtendRadioAsync();
        if (alreadyPlaying || !track.IsYouTube) PlanNext();
    }

    /// <summary>Remembers what you listen to: play counts and a short history that feeds the "Per te" home.</summary>
    private void RecordListen(Track track)
    {
        _playsSinceStart++;
        if (InLibrary(track))
        {
            track.LastPlayedAt = DateTimeOffset.UtcNow;
            track.PlayCount++;
        }
        if (track.IsYouTube)
        {
            var history = _state.History!;
            history.RemoveAll(entry => entry.VideoId == track.VideoId);
            history.Insert(0, new HistoryEntry { VideoId = track.VideoId, Title = track.Title, Artist = track.Artist, PlayedAt = DateTimeOffset.UtcNow });
            if (history.Count > 80) history.RemoveRange(80, history.Count - 80);
        }
        ScheduleSave();
    }

    private void TogglePlay_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void TogglePlay()
    {
        if (_currentTrack is null)
        {
            var songs = SortedSongs();
            if (songs.Count > 0) PlayFromList(songs, 0);
            return;
        }

        if (_isPlaying)
        {
            if (CurrentIsYouTube) RunPlayerScript("lumi.pause()");
            else _player.Pause();
            _isPlaying = false;
            _positionTimer.Stop();
        }
        else
        {
            if (CurrentIsYouTube) RunPlayerScript("lumi.play()");
            else _player.Play();
            _isPlaying = true;
            _positionTimer.Start();
        }
        UpdateNowPlaying();
    }

    private void Previous_Click(object sender, RoutedEventArgs e) => PreviousTrack();

    private void PreviousTrack()
    {
        if (_currentTrack is null) return;
        if (CurrentPosition > TimeSpan.FromSeconds(3) || _queue.Count == 0)
        {
            SeekTo(TimeSpan.Zero);
            return;
        }
        _queueIndex = _queueIndex <= 0 ? _queue.Count - 1 : _queueIndex - 1;
        StartTrack(_queue[_queueIndex]);
    }

    private void Next_Click(object sender, RoutedEventArgs e) => NextTrack();

    private async void NextTrack()
    {
        try
        {
            if (_queue.Count == 0) return;
            if (_state.Settings!.Shuffle && _queue.Count > 1)
            {
                var candidate = _plannedNext >= 0 && _plannedNext < _queue.Count && _plannedNext != _queueIndex ? _plannedNext : _random.Next(_queue.Count - 1);
                if (candidate == _queueIndex) candidate = (candidate + 1) % _queue.Count;
                _queueIndex = candidate;
                StartTrack(_queue[_queueIndex]);
                return;
            }

            if (_queueIndex >= _queue.Count - 1 && _state.Settings.AutoRadio && _state.Settings.Repeat != "all")
            {
                // End of the queue: the magic radio keeps going with similar songs.
                await ExtendRadioAsync();
            }

            if (_queueIndex < _queue.Count - 1)
            {
                _queueIndex++;
                StartTrack(_queue[_queueIndex]);
            }
            else if (_state.Settings.Repeat == "all")
            {
                _queueIndex = 0;
                StartTrack(_queue[_queueIndex]);
            }
            else
            {
                if (CurrentIsYouTube) RunPlayerScript("lumi.pause()");
                else _player.Stop();
                _isPlaying = false;
                _positionTimer.Stop();
                SetPlayerMemory(low: true);
                UpdateNowPlaying();
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    // =====================================================================
    // 🎚 DJ mode (Supporter): the next song fades in over the last seconds
    // =====================================================================

    private int _plannedNext = -1;

    /// <summary>Decides the next song now, so the player can start fading into it before the end.</summary>
    private void PlanNext()
    {
        _plannedNext = -1;
        if (_currentTrack is null || _queue.Count == 0 || _state.Settings!.Repeat == "one")
        {
            RunPlayerScript("lumi.setNext(null, 0)");
            return;
        }
        if (_state.Settings.Shuffle && _queue.Count > 1)
        {
            var candidate = _random.Next(_queue.Count - 1);
            _plannedNext = candidate >= _queueIndex ? candidate + 1 : candidate;
        }
        else if (_queueIndex < _queue.Count - 1) _plannedNext = _queueIndex + 1;
        else if (_state.Settings.Repeat == "all") _plannedNext = 0;

        var next = _plannedNext >= 0 && _plannedNext < _queue.Count ? _queue[_plannedNext] : null;
        var fade = Edition.IsSupporter && _state.Settings.Crossfade && CurrentIsYouTube && next is { IsYouTube: true };
        var seconds = Math.Clamp(_state.Settings.CrossfadeSeconds, 3, 12).ToString(CultureInfo.InvariantCulture);
        RunPlayerScript(fade ? $"lumi.setNext({JsonSerializer.Serialize(next!.VideoId)}, {seconds})" : "lumi.setNext(null, 0)");
    }

    /// <summary>The player has started fading into the planned song.</summary>
    private void HandleCrossfade(string videoId)
    {
        var index = _plannedNext >= 0 && _plannedNext < _queue.Count && _queue[_plannedNext].VideoId == videoId
            ? _plannedNext
            : _queue.FindIndex(Math.Max(0, _queueIndex + 1), track => track.VideoId == videoId);
        if (index < 0) return;
        _queueIndex = index;
        StartTrack(_queue[index], alreadyPlaying: true);
        TestLog($"crossfade -> {videoId}");
    }

    private void ToggleDj_Click(object sender, RoutedEventArgs e)
    {
        if (!Edition.IsSupporter)
        {
            ShowSupporterPitch("La modalità DJ");
            return;
        }
        _state.Settings!.Crossfade = !_state.Settings.Crossfade;
        ScheduleSave();
        UpdateRadioButton();
        PlanNext();
        Pop(DjButton, 0.85);
        if (_state.Settings.Crossfade) Sparkle(DjButton, 10);
        ShowToast(_state.Settings.Crossfade ? "🎚 DJ attivo: le canzoni si sciolgono una nell'altra" : "DJ disattivato");
    }

    private void ShowSupporterPitch(string feature)
    {
        if (Prompt.Confirm(this, $"✨ {feature} è di Lumi Supporter",
                "4 € una volta sola, per sempre. Sblocchi la modalità DJ con dissolvenza, i colori che seguono la copertina e le Soundroom, e aiuti Lumi a crescere.",
                "Diventa Supporter", "Più tardi"))
            OpenExternal(Edition.SupportUrl);
    }

    // =====================================================================
    // 🎨 Colours that follow the cover (Supporter)
    // =====================================================================

    private string? _paletteFor;

    private async Task ApplyCoverColorsAsync(Track track)
    {
        try
        {
            var use = Edition.IsSupporter && _state.Settings!.CoverColors && track.IsYouTube;
            var key = use ? track.VideoId : "default";
            if (_paletteFor == key) return;
            _paletteFor = key;
            var colors = use ? await CoverPalette.ForVideoAsync(track.VideoId) : CoverPalette.Default;
            if (_paletteFor != key) return;
            BlendPalette(colors);
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    private void BlendPalette(Color[] colors)
    {
        var duration = TimeSpan.FromSeconds(1.6);
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        void Fade(GradientStop stop, Color color, byte alpha) =>
            stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(alpha, color.R, color.G, color.B), duration) { EasingFunction = ease });

        // The drifting clouds behind everything.
        var blobs = new[] { BlobViolet, BlobPink, BlobOrange };
        for (var i = 0; i < blobs.Length; i++)
        {
            if (blobs[i].Fill is not RadialGradientBrush brush || brush.IsFrozen) continue;
            var stops = brush.GradientStops;
            if (stops.Count < 3 || stops.IsFrozen) continue;
            Fade(stops[0], colors[i], (byte)(i == 0 ? 0x80 : 0x66));
            Fade(stops[1], colors[i], (byte)(i == 0 ? 0x30 : 0x22));
            Fade(stops[2], colors[i], 0);
        }

        // The aurora accents (buttons, sliders, titles) follow too.
        foreach (var key in new[] { "AuroraBrush", "AuroraHorizontal" })
        {
            if (TryFindResource(key) is not LinearGradientBrush aurora || aurora.IsFrozen || aurora.GradientStops.Count < 3) continue;
            for (var i = 0; i < 3; i++) Fade(aurora.GradientStops[i], colors[i], 0xFF);
        }
        WindowChrome.SetCaptionColor(this, Color.FromRgb((byte)(colors[0].R / 7 + 12), (byte)(colors[0].G / 7 + 9), (byte)(colors[0].B / 7 + 18)));
    }

    // =====================================================================
    // 🎧 Soundroom: listen together with a shareable room code
    // =====================================================================

    private void Room_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry(Edition.IsSupporter ? "Crea una stanza e copia il codice" : "Crea una stanza ✦ Supporter", "\uE716", CreateRoom));
        menu.Items.Add(MenuEntry("Entra in una stanza…", "\uE8AD", () =>
        {
            var code = Prompt.Ask(this, "🎧 Entra in una Soundroom", [("Codice della stanza", ReadClipboard() is { } c && Soundroom.TryParse(c, out _) ? c : "")], "Entra",
                "Incolla il codice che ti hanno mandato: partirete dallo stesso punto della stessa canzone.")?[0];
            if (code is not null && Soundroom.TryParse(code, out var room)) _ = JoinRoomAsync(room!);
            else if (code is not null) ShowToast("Codice stanza non valido");
        }));
        OpenMenu(menu, sender as FrameworkElement);
    }

    private void CreateRoom()
    {
        if (!Edition.IsSupporter)
        {
            ShowSupporterPitch("Creare una Soundroom");
            return;
        }
        if (_currentTrack is not { IsYouTube: true })
        {
            ShowToast("Fai partire un brano da YouTube, poi crea la stanza");
            return;
        }
        var upcoming = _queue.Skip(Math.Max(0, _queueIndex)).Where(track => track.IsYouTube).Take(40).ToList();
        if (upcoming.Count == 0 || upcoming[0].Id != _currentTrack.Id) upcoming.Insert(0, _currentTrack);
        var code = Soundroom.Create(upcoming, CurrentPosition.TotalSeconds);
        if (!WriteClipboard(code))
        {
            ShowToast("Non riesco a copiare il codice, riprova");
            return;
        }
        Sparkle(RoomButton, 14);
        ShowToast("🎧 Codice copiato: incollalo agli amici, chi entra ascolta con te");
    }

    private async Task JoinRoomAsync(Soundroom.Room room)
    {
        var (index, offset) = room.Position(DateTimeOffset.UtcNow);
        if (index < 0)
        {
            ShowToast("Questa stanza è finita: chiedine una nuova");
            return;
        }
        ShowToast("🎧 Entro nella stanza…", sticky: true);
        var tracks = await TracksForIdsAsync(room.Ids);
        for (var i = 0; i < tracks.Count && i < room.Durations.Length; i++)
            if (tracks[i].DurationSeconds <= 0) tracks[i].DurationSeconds = room.Durations[i];
        // Recompute after loading titles so we land exactly where the room is now.
        (index, offset) = room.Position(DateTimeOffset.UtcNow);
        if (index < 0 || index >= tracks.Count) return;
        SetSearchText(string.Empty);
        PlayFromList(tracks, index, offset);
        ShowToast("🎧 Sei nella stanza: state ascoltando insieme");
    }

    private static string? ReadClipboard()
    {
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch { return null; }
    }

    private static bool WriteClipboard(string text)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { Clipboard.SetText(text); return true; }
            catch { Thread.Sleep(60); }
        }
        return false;
    }

    // ---- Clipboard surprise: a copied YouTube playlist link or room code is offered on return ----
    private string? _lastClipboard;

    private void CheckClipboard()
    {
        var text = ReadClipboard()?.Trim();
        if (string.IsNullOrEmpty(text) || text == _lastClipboard || text.Length > 4000) return;
        _lastClipboard = text;
        if (Soundroom.TryParse(text, out var room))
        {
            ShowToast("🎧 Hai copiato una Soundroom", action: ("Entra", () => _ = JoinRoomAsync(room!)));
            return;
        }
        if (YouTube.ParsePlaylistId(text) is { } list && !list.StartsWith("RD", StringComparison.Ordinal))
            ShowToast("📋 Playlist YouTube negli appunti", action: ("Importa", () => _ = ImportYouTubePlaylistAsync(list)));
    }

    private void OnTrackEnded()
    {
        if (_state.Settings!.Repeat == "one" && _currentTrack is not null)
        {
            SeekTo(TimeSpan.Zero);
            if (CurrentIsYouTube) RunPlayerScript("lumi.play()");
            else _player.Play();
            return;
        }
        NextTrack();
    }

    private void Player_MediaOpened(object? sender, EventArgs e)
    {
        if (CurrentIsYouTube || !_player.NaturalDuration.HasTimeSpan) return;
        var seconds = _player.NaturalDuration.TimeSpan.TotalSeconds;
        PositionSlider.Maximum = Math.Max(1, seconds);
        DurationText.Text = Covers.FormatDuration(seconds);
        if (_currentTrack is not null && Math.Abs(_currentTrack.DurationSeconds - seconds) > 0.5)
        {
            _currentTrack.DurationSeconds = seconds;
            ScheduleSave();
        }
    }

    private void Player_MediaFailed(object? sender, ExceptionEventArgs e)
    {
        if (CurrentIsYouTube) return;
        _isPlaying = false;
        UpdateNowPlaying();
        ShowToast("Questo file non si può riprodurre");
    }

    private TimeSpan CurrentPosition => CurrentIsYouTube ? TimeSpan.FromSeconds(_ytPosition) : _player.Position;

    private void SeekTo(TimeSpan position)
    {
        if (CurrentIsYouTube)
        {
            _ytPosition = position.TotalSeconds;
            RunPlayerScript($"lumi.seek({position.TotalSeconds.ToString(CultureInfo.InvariantCulture)})");
        }
        else
        {
            _player.Position = position;
        }
    }

    private void PositionTimer_Tick(object? sender, EventArgs e)
    {
        if (_currentTrack is null) return;
        var position = CurrentPosition.TotalSeconds;
        var duration = Math.Max(1, PositionSlider.Maximum);
        if (!_isSeeking)
        {
            PositionSlider.Value = Math.Clamp(position, 0, duration);
            ElapsedText.Text = Covers.FormatDuration(position) is { Length: > 0 } t ? t : "0:00";
        }
        var width = Math.Max(0, (MiniPlayer.ActualWidth - 32) * Math.Clamp(position / duration, 0, 1));
        MiniProgress.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromMilliseconds(380)));
    }

    private void PositionSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e) => _isSeeking = true;

    private void PositionSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_currentTrack is not null) SeekTo(TimeSpan.FromSeconds(PositionSlider.Value));
        _isSeeking = false;
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSeeking) ElapsedText.Text = Covers.FormatDuration(e.NewValue) is { Length: > 0 } t ? t : "0:00";
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _player.Volume = e.NewValue;
        RunPlayerScript($"lumi.volume({(int)Math.Round(e.NewValue * 100)})");
        if (_state.Settings is null || !IsLoaded) return;
        _state.Settings.Volume = e.NewValue;
        ScheduleSave();
        // Pushed all the way up: a short stellar pulse around the window.
        if (e.OldValue < 0.985 && e.NewValue >= 0.985) Starburst(VolumeSlider);
    }

    private void ToggleShuffle_Click(object sender, RoutedEventArgs e)
    {
        _state.Settings!.Shuffle = !_state.Settings.Shuffle;
        ScheduleSave();
        UpdateModeButtons();
        PlanNext();
    }

    private void ToggleRepeat_Click(object sender, RoutedEventArgs e)
    {
        _state.Settings!.Repeat = _state.Settings.Repeat switch { "off" => "all", "all" => "one", _ => "off" };
        ScheduleSave();
        UpdateModeButtons();
        PlanNext();
    }

    private void UpdateModeButtons()
    {
        ShuffleButton.Foreground = _state.Settings!.Shuffle ? Aurora : Muted;
        RepeatButton.Foreground = _state.Settings.Repeat != "off" ? Aurora : Muted;
        RepeatButton.Content = _state.Settings.Repeat == "one" ? "" : "";
    }

    private void UpdateNowPlaying()
    {
        var track = _currentTrack;
        var visible = track is not null ? Visibility.Visible : Visibility.Collapsed;
        NowPanel.Visibility = visible;
        MiniPlayer.Visibility = visible;
        UpdateRadioButton();
        if (track is null)
        {
            Title = "Lumi";
            return;
        }

        var artist = string.IsNullOrWhiteSpace(track.Artist) ? (track.IsYouTube ? "YouTube" : "Artista sconosciuto") : track.Artist;
        NowTitle.Text = track.Title;
        NowArtist.Text = artist;
        MiniTitle.Text = track.Title;
        MiniArtist.Text = artist;
        var glyph = _isPlaying ? "" : "";
        BigPlayButton.Content = glyph;
        MiniPlayButton.Content = glyph;
        NowFavButton.Content = track.Favorite ? "" : "";
        NowAddButton.Content = InLibrary(track) ? "" : "";
        NowAddButton.Foreground = InLibrary(track) ? (Brush)FindResource("GreenBrush") : Aurora;

        var cover = Covers.For(track);
        var brush = cover is null ? null : new ImageBrush(cover) { Stretch = Stretch.UniformToFill };
        NowArt.Background = brush;
        MiniArt.Background = brush;
        // YouTube's player stays visible while a YouTube song is loaded (required by YouTube).
        VideoHost.Visibility = track.IsYouTube ? Visibility.Visible : Visibility.Collapsed;
        ArtBox.Visibility = track.IsYouTube ? Visibility.Collapsed : Visibility.Visible;
        Title = $"{track.Title} · Lumi";
    }

    private void NowAdd_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        if (InLibrary(_currentTrack)) ShowToast("Già nei tuoi brani");
        else AddToLibrary(_currentTrack);
    }

    private void NowFav_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is not null) ToggleFavorite(LibraryVersion(_currentTrack));
    }

    private void NowMore_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is not null) ShowTrackMenu(_currentTrack, (FrameworkElement)sender);
    }

    // =====================================================================
    // YouTube player plumbing (+ volume booster)
    // =====================================================================

    private async Task PlayYouTubeAsync(Track track, double startAt = 0)
    {
        try
        {
            await EnsureYouTubeAsync();
            if (!ReferenceEquals(_currentTrack, track)) return;
            var start = Math.Max(0, startAt).ToString("0.#", CultureInfo.InvariantCulture);
            RunPlayerScript($"lumi.load({JsonSerializer.Serialize(track.VideoId)}, {(int)Math.Round(VolumeSlider.Value * 100)}, {start})");
            PlanNext();
        }
        catch (Exception ex)
        {
            _isPlaying = false;
            UpdateNowPlaying();
            ShowToast($"YouTube non disponibile: {ex.Message}");
        }
    }

    private Task EnsureYouTubeAsync()
    {
        if (_youTubeInit is null || _youTubeInit.IsFaulted || _youTubeInit.IsCanceled) _youTubeInit = InitializeYouTubeAsync();
        return _youTubeInit;
    }

    private async Task InitializeYouTubeAsync()
    {
        NowPanel.Visibility = Visibility.Visible;
        VideoHost.Visibility = Visibility.Visible;
        if (YouTubeView.CoreWebView2 is null)
        {
            var environment = await WebHost.GetEnvironmentAsync();
            await YouTubeView.EnsureCoreWebView2Async(environment);
            var core = YouTubeView.CoreWebView2!;
            core.SetVirtualHostNameToFolderMapping(WebHost.PlayerHost, WebHost.EnsurePlayerFolder(), CoreWebView2HostResourceAccessKind.Allow);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.WebMessageReceived += YouTube_WebMessageReceived;
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            if (!_boostDisabled) _boostScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(WebHost.BoostScript);
        }

        _youTubeReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        YouTubeView.CoreWebView2!.Navigate(WebHost.PlayerUrl);
        var finished = await Task.WhenAny(_youTubeReady.Task, Task.Delay(TimeSpan.FromSeconds(25)));
        if (finished != _youTubeReady.Task) throw new TimeoutException("controlla la connessione");
        await _youTubeReady.Task;
        RunPlayerScript($"lumi.gain({BoostGain.ToString(CultureInfo.InvariantCulture)})");
    }

    /// <summary>If a video cannot go through the booster, turn the booster off and resume where we were.</summary>
    private async Task DisableBoostAsync()
    {
        if (_boostDisabled || YouTubeView.CoreWebView2 is null) return;
        _boostDisabled = true;
        if (_boostScriptId is not null) YouTubeView.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(_boostScriptId);
        var track = _currentTrack;
        var position = _ytPosition;
        _youTubeInit = InitializeYouTubeAsync();
        try
        {
            await _youTubeInit;
            if (track is null || !ReferenceEquals(track, _currentTrack)) return;
            RunPlayerScript($"lumi.load({JsonSerializer.Serialize(track.VideoId)}, {(int)Math.Round(VolumeSlider.Value * 100)}, {position.ToString("0.#", CultureInfo.InvariantCulture)})");
            PlanNext();
        }
        catch
        {
            // The normal error path reports problems.
        }
    }

    /// <summary>When nothing plays on YouTube, ask WebView2 to give memory back.</summary>
    private void SetPlayerMemory(bool low)
    {
        try
        {
            if (YouTubeView.CoreWebView2 is { } core)
                core.MemoryUsageTargetLevel = low ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch
        {
            // Older runtimes do not support it.
        }
    }

    private void RunPlayerScript(string script)
    {
        if (YouTubeView.CoreWebView2 is null || _youTubeReady?.Task.IsCompletedSuccessfully != true) return;
        _ = YouTubeView.CoreWebView2.ExecuteScriptAsync($"try {{ {script}; }} catch (e) {{ }}");
    }

    private void YouTube_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    _youTubeReady?.TrySetResult(true);
                    break;
                case "loadError":
                    _youTubeReady?.TrySetException(new InvalidOperationException("YouTube non raggiungibile"));
                    break;
                case "time":
                    if (!CurrentIsYouTube) break;
                    _ytPosition = root.GetProperty("current").GetDouble();
                    var duration = root.GetProperty("duration").GetDouble();
                    if (duration > 0 && Math.Abs(duration - _ytDuration) > 0.5)
                    {
                        _ytDuration = duration;
                        PositionSlider.Maximum = Math.Max(1, duration);
                        DurationText.Text = Covers.FormatDuration(duration);
                    }
                    break;
                case "state":
                    HandleYouTubeState(root.GetProperty("state").GetInt32());
                    break;
                case "meta":
                    HandleYouTubeMeta(root);
                    break;
                case "error":
                    HandleYouTubeError(root.GetProperty("code").GetInt32());
                    break;
                case "boost":
                    TestLog($"booster: {root.GetProperty("status").GetString()}");
                    if (root.GetProperty("status").GetString() is "silent" or "error") _ = DisableBoostAsync();
                    break;
                case "crossfade":
                    HandleCrossfade(root.GetProperty("id").GetString() ?? string.Empty);
                    break;
                case "playlist":
                    var list = root.GetProperty("list").GetString() ?? string.Empty;
                    var ids = root.GetProperty("ids").EnumerateArray().Select(item => item.GetString() ?? string.Empty).Where(YouTube.IsVideoId).ToList();
                    if (_pendingPlaylists.Remove(list, out var pending)) pending.TrySetResult(ids);
                    break;
            }
        }
        catch
        {
            // Ignore malformed player messages.
        }
    }

    private void HandleYouTubeState(int state)
    {
        if (!CurrentIsYouTube) return;
        switch (state)
        {
            case 1:
                _isPlaying = true;
                _positionTimer.Start();
                SetPlayerMemory(low: false);
                UpdateNowPlaying();
                break;
            case 2:
                _isPlaying = false;
                _positionTimer.Stop();
                SetPlayerMemory(low: true);
                UpdateNowPlaying();
                break;
            case 0:
                OnTrackEnded();
                break;
        }
    }

    private void HandleYouTubeMeta(JsonElement meta)
    {
        var track = _currentTrack;
        if (track is null || !track.IsYouTube || meta.GetProperty("id").GetString() != track.VideoId) return;
        var duration = meta.GetProperty("duration").GetDouble();
        if (duration > 0 && Math.Abs(track.DurationSeconds - duration) > 0.5)
        {
            track.DurationSeconds = duration;
            if (InLibrary(track)) ScheduleSave();
            SyncRows(track);
        }
    }

    private void HandleYouTubeError(int code)
    {
        if (!CurrentIsYouTube) return;
        ShowToast(code switch
        {
            101 or 150 or 152 => "Questo video non si può riprodurre fuori da YouTube",
            100 => "Video rimosso o privato",
            _ => "YouTube non riesce a riprodurlo"
        });
        _isPlaying = false;
        UpdateNowPlaying();
        if (_queue.Count <= 1 && !_state.Settings!.AutoRadio) return;
        var failed = _currentTrack;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_currentTrack, failed)) NextTrack();
        };
        timer.Start();
    }

    // =====================================================================
    // Settings menu, local files, import/export
    // =====================================================================

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var settings = _state.Settings!;
        string Check(bool on) => on ? "\uE73E" : string.Empty;
        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Importa playlist da un link YouTube…", "\uE71B", ImportPlaylistFromLinkPrompt));
        menu.Items.Add(MenuEntry("Aggiungi musica dal PC…", "\uE8B7", AddFolder));
        menu.Items.Add(MenuEntry("Accedi a YouTube…", "\uE77B", () => new SignInWindow { Owner = this }.ShowDialog()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("✨ Radio infinita", Check(settings.AutoRadio), () => SetAutoRadio(!settings.AutoRadio)));
        menu.Items.Add(MenuEntry(Edition.IsSupporter ? "🎚 DJ: dissolvenza tra le canzoni" : "🎚 DJ: dissolvenza ✦ Supporter", Check(Edition.IsSupporter && settings.Crossfade), () => ToggleDj_Click(DjButton, new RoutedEventArgs())));
        menu.Items.Add(MenuEntry(Edition.IsSupporter ? "🎨 Colori dalla copertina" : "🎨 Colori dalla copertina ✦ Supporter", Check(Edition.IsSupporter && settings.CoverColors), () =>
        {
            if (!Edition.IsSupporter) { ShowSupporterPitch("I colori dalla copertina"); return; }
            settings.CoverColors = !settings.CoverColors;
            ScheduleSave();
            if (_currentTrack is not null) _ = ApplyCoverColorsAsync(_currentTrack);
        }));
        menu.Items.Add(MenuEntry("Continua a suonare dopo la chiusura", Check(settings.KeepPlayingInBackground), () =>
        {
            settings.KeepPlayingInBackground = !settings.KeepPlayingInBackground;
            ScheduleSave();
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("Esporta libreria…", "\uE74E", ExportLibrary));
        menu.Items.Add(MenuEntry("Importa libreria…", "\uE8B5", ImportLibrary));
        menu.Items.Add(new Separator());
        menu.Items.Add(Edition.IsSupporter
            ? MenuEntry($"💜 Lumi Supporter · grazie! · v{Edition.Version}", string.Empty, () => Sparkle(sender as FrameworkElement ?? this, 16))
            : MenuEntry($"💜 Diventa Supporter (4 € per sempre) · v{Edition.Version}", string.Empty, () => ShowSupporterPitch("Lumi Supporter")));
        OpenMenu(menu, sender as FrameworkElement);
    }

    private void AddFiles()
    {
        var picker = new OpenFileDialog
        {
            Title = "Aggiungi musica",
            Filter = "File musicali|*.mp3;*.m4a;*.aac;*.wav;*.flac;*.ogg;*.opus;*.wma",
            Multiselect = true
        };
        if (picker.ShowDialog(this) == true) AddFilePaths(picker.FileNames);
    }

    private async void AddFolder()
    {
        using var picker = new Forms.FolderBrowserDialog { Description = "Cartella con la tua musica", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (picker.ShowDialog() != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(picker.SelectedPath)) return;
        ShowToast("Cerco i brani…", sticky: true);
        var files = await Task.Run(() => ScanAudioFiles(picker.SelectedPath));
        AddFilePaths(files);
    }

    private void AddFilePaths(IEnumerable<string> paths)
    {
        var added = 0;
        foreach (var filePath in paths)
        {
            if (!File.Exists(filePath) || !AudioExtensions.Contains(Path.GetExtension(filePath))) continue;
            var track = CreateFileTrack(filePath);
            if (InLibrary(track)) continue;
            AddToLibrary(track, toast: false);
            added++;
        }
        RefreshPage(animate: true);
        ShowToast(added == 0 ? "Nessun brano nuovo" : $"{Count(added)} aggiunti");
    }

    private static List<string> ScanAudioFiles(string root)
    {
        var paths = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0 && paths.Count < 5000)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    if (Directory.Exists(entry)) pending.Push(entry);
                    else if (AudioExtensions.Contains(Path.GetExtension(entry))) paths.Add(entry);
                    if (paths.Count >= 5000) break;
                }
            }
            catch
            {
                // Skip folders we cannot read.
            }
        }
        return paths;
    }

    private static Track CreateFileTrack(string filePath)
    {
        var fileName = Path.GetFileNameWithoutExtension(filePath).Replace('_', ' ').Trim();
        var parts = fileName.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(filePath.ToLowerInvariant()));
        return new Track
        {
            Id = Convert.ToHexString(hash)[..20],
            FilePath = filePath,
            Title = parts.Length > 1 ? string.Join(" - ", parts.Skip(1)) : fileName,
            Artist = parts.Length > 1 ? parts[0] : string.Empty
        };
    }

    private void ExportLibrary()
    {
        var save = new SaveFileDialog { Title = "Esporta libreria", FileName = "lumi-library.json", Filter = "Libreria Lumi|*.json" };
        if (save.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(save.FileName, JsonSerializer.Serialize(_state, _jsonOptions));
            ShowToast("Libreria esportata");
        }
        catch (Exception ex)
        {
            ShowToast($"Esportazione non riuscita: {ex.Message}");
        }
    }

    private void ImportLibrary()
    {
        var open = new OpenFileDialog { Title = "Importa libreria", Filter = "Libreria Lumi|*.json" };
        if (open.ShowDialog(this) != true) return;
        try
        {
            var imported = JsonSerializer.Deserialize<LibraryState>(File.ReadAllText(open.FileName)) ?? throw new InvalidDataException();
            // Merge: keep what is here, add what is new.
            foreach (var track in imported.Tracks ?? [])
                if (!_libraryIds.Contains(track.Id)) { _state.Tracks!.Add(track); _libraryIds.Add(track.Id); }
            foreach (var playlist in imported.Playlists ?? [])
                if (_state.Playlists!.All(p => p.Id != playlist.Id)) _state.Playlists.Add(playlist);
            ScheduleSave();
            RefreshPage(animate: true);
            ShowToast("Libreria importata");
        }
        catch
        {
            ShowToast("File di libreria non valido");
        }
    }

    private async Task OpenLinkFromCommandLineAsync()
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        if (args.FirstOrDefault(arg => Soundroom.TryParse(arg, out _)) is { } roomCode && Soundroom.TryParse(roomCode, out var room))
        {
            await JoinRoomAsync(room!);
            return;
        }
        var link = args.FirstOrDefault(arg => YouTube.ParseVideoId(arg) is not null || YouTube.ParsePlaylistId(arg) is not null);
        if (link is null) return;
        var videoId = YouTube.ParseVideoId(link);
        if (videoId is null)
        {
            await ImportYouTubePlaylistAsync(YouTube.ParsePlaylistId(link)!);
            return;
        }
        var track = LibraryVersion(await CreateYouTubeTrackAsync(videoId, null, null));
        if (args.Contains("--similar"))
        {
            await ShowSimilarAsync(track);
            return;
        }
        AddToLibrary(track, toast: false);
        PlayFromList([track], 0);
    }

    /// <summary>Only in test mode (separate data folder): a tiny event log for checking features.</summary>
    private static void TestLog(string message)
    {
        if (Environment.GetEnvironmentVariable("LUMI_DATA") is not { Length: > 0 }) return;
        try { File.AppendAllText(Path.Combine(WebHost.DataRoot, "test.log"), $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}"); } catch { }
    }

    private static void OpenExternal(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
    }

    private static void ShowInExplorer(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    // =====================================================================
    // Motion: aurora backdrop, tab indicator, cascade, slide, pop, toast
    // =====================================================================

    private void StartBackdrop()
    {
        // Slow drifting colour clouds. Cached bitmaps + 30 fps: smooth and light on the GPU.
        Drift(BlobViolet, 160, 110, 23);
        Drift(BlobPink, -170, 130, 29);
        Drift(BlobOrange, 140, -120, 26);
    }

    private static void Drift(FrameworkElement blob, double dx, double dy, double seconds)
    {
        var shift = (TranslateTransform)blob.RenderTransform;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var x = new DoubleAnimation(0, dx, TimeSpan.FromSeconds(seconds)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
        var y = new DoubleAnimation(0, dy, TimeSpan.FromSeconds(seconds * 0.8)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
        Timeline.SetDesiredFrameRate(x, 30);
        Timeline.SetDesiredFrameRate(y, 30);
        shift.BeginAnimation(TranslateTransform.XProperty, x);
        shift.BeginAnimation(TranslateTransform.YProperty, y);
    }

    private void TabHost_SizeChanged(object sender, SizeChangedEventArgs e) => MoveTabIndicator(animate: false);

    private void MoveTabIndicator(bool animate)
    {
        if (TabHost.ActualWidth <= 0) return;
        var tab = _page == "detail" ? _detailReturnPage : _page;
        var index = Array.IndexOf(new[] { "add", "songs", "albums", "artists", "playlists" }, tab);
        if (index < 0) return;
        var slot = TabHost.ActualWidth / 5;
        var left = slot * index + (slot - TabIndicator.Width) / 2;
        if (!animate)
        {
            TabIndicator.BeginAnimation(Canvas.LeftProperty, null);
            Canvas.SetLeft(TabIndicator, left);
            return;
        }
        TabIndicator.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(left, TimeSpan.FromMilliseconds(620))
        {
            EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 5, EasingMode = EasingMode.EaseOut }
        });
    }

    private void Row_Loaded(object sender, RoutedEventArgs e)
    {
        if (DateTime.UtcNow > _cascadeUntil || sender is not FrameworkElement element) return;
        var index = 0;
        if (element is ListBoxItem item && ItemsControl.ItemsControlFromItemContainer(item) is { } owner)
            index = owner.ItemContainerGenerator.IndexFromContainer(item);
        else if (VisualTreeHelper.GetParent(element) is ContentPresenter presenter && ItemsControl.ItemsControlFromItemContainer(presenter) is { } panelOwner)
            index = panelOwner.ItemContainerGenerator.IndexFromContainer(presenter);
        var delay = TimeSpan.FromMilliseconds(Math.Min(Math.Max(index, 0), 14) * 30);

        var shift = new TranslateTransform(0, 26);
        element.RenderTransform = shift;
        element.Opacity = 0;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)) { BeginTime = delay });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(640))
        {
            BeginTime = delay,
            EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 6, EasingMode = EasingMode.EaseOut }
        });
    }

    private static void SlideIn(FrameworkElement element, double fromX, double fromY)
    {
        var shift = element.RenderTransform as TranslateTransform ?? new TranslateTransform();
        element.RenderTransform = shift;
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        var ease = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut };
        shift.BeginAnimation(TranslateTransform.XProperty, fromX == 0 ? null : new DoubleAnimation(fromX, 0, TimeSpan.FromMilliseconds(520)) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.YProperty, fromY == 0 ? null : new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(460)) { EasingFunction = ease });
    }

    private static void Pop(FrameworkElement element, double from)
    {
        if (element.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform();
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = scale;
        }
        var animation = new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(620)) { EasingFunction = new ElasticEase { Oscillations = 2, Springiness = 4 } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private void SpinCover()
    {
        var rotate = (RotateTransform)MiniArtBox.RenderTransform;
        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(700))
        {
            EasingFunction = new ElasticEase { Oscillations = 2, Springiness = 3 }
        });
    }

    private Action? _toastAction;

    public void ShowToast(string message, bool sticky = false, (string Label, Action Run)? action = null)
    {
        ToastText.Text = message;
        _toastAction = action?.Run;
        ToastAction.Content = action?.Label;
        ToastAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        Toast.IsHitTestVisible = action is not null;
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
        ((TranslateTransform)Toast.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(560)) { EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 5 } });
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(action is null ? 2.4 : 7);
        if (!sticky) _toastTimer.Start();
    }

    private void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        _toastAction = null;
        HideToast();
        try { action?.Invoke(); }
        catch (Exception ex) { App.Log(ex); }
    }

    private void HideToast()
    {
        Toast.IsHitTestVisible = false;
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)));
        ((TranslateTransform)Toast.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, 12, TimeSpan.FromMilliseconds(260)));
    }

    // ---- Stardust: a glowing pulse around the window frame + sparks (exists only while it plays) ----
    private int _fxRunning;

    private void Starburst(FrameworkElement origin)
    {
        BeginFx();
        var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(1300) };
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140))));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1300)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        EdgeGlow.BeginAnimation(OpacityProperty, pulse);
        EdgeLine.BeginAnimation(OpacityProperty, pulse);
        // Tiny stardust right around the volume knob (the end of the bar).
        var knob = origin.TransformToVisual(this).Transform(new Point(origin.ActualWidth - 7, origin.ActualHeight / 2));
        Sparkle(origin, 18, spread: 34, at: knob, tiny: true);
        EndFxLater(1400);
    }

    private void Sparkle(FrameworkElement origin, int count, double spread = 120, Point? at = null, bool tiny = false)
    {
        if (!origin.IsVisible) return;
        BeginFx();
        var center = at ?? origin.TransformToVisual(this).Transform(new Point(origin.ActualWidth / 2, origin.ActualHeight / 2));
        var palette = new[] { Colors.White, Color.FromRgb(0xF4, 0x72, 0xB6), Color.FromRgb(0xA7, 0x8B, 0xFA), Color.FromRgb(0xFF, 0xB4, 0x47) };
        for (var i = 0; i < count; i++)
        {
            var size = tiny ? 1.2 + _random.NextDouble() * 1.8 : 3 + _random.NextDouble() * 5;
            var star = new System.Windows.Shapes.Ellipse
            {
                Width = size,
                Height = size,
                Fill = new SolidColorBrush(palette[_random.Next(palette.Length)]),
                Effect = !tiny && i % 4 == 0 ? new System.Windows.Media.Effects.BlurEffect { Radius = 3 } : null
            };
            Canvas.SetLeft(star, center.X - size / 2);
            Canvas.SetTop(star, center.Y - size / 2);
            var shift = new TranslateTransform();
            star.RenderTransform = shift;
            Sparks.Children.Add(star);

            var angle = _random.NextDouble() * Math.PI * 2;
            var distance = spread * (tiny ? 0.25 + _random.NextDouble() * 0.75 : 0.35 + _random.NextDouble() * 0.65);
            var life = TimeSpan.FromMilliseconds(650 + _random.Next(500));
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, Math.Cos(angle) * distance, life) { EasingFunction = ease });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Math.Sin(angle) * distance, life) { EasingFunction = ease });
            var fade = new DoubleAnimation(1, 0, life) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
            fade.Completed += (_, _) => Sparks.Children.Remove(star);
            star.BeginAnimation(OpacityProperty, fade);
        }
        EndFxLater(1300);
    }

    private void BeginFx()
    {
        _fxRunning++;
        FxLayer.Visibility = Visibility.Visible;
    }

    private void EndFxLater(int milliseconds)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (--_fxRunning <= 0)
            {
                _fxRunning = 0;
                FxLayer.Visibility = Visibility.Collapsed;
                Sparks.Children.Clear();
            }
        };
        timer.Start();
    }
}

/// <summary>Dark title bar so the window matches the app.</summary>
internal static class WindowChrome
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void UseDarkTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var on = 1;
        DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));          // immersive dark mode
        var caption = 0x001F0D12;                                        // #120D1F as 0x00BBGGRR
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));     // caption color (Windows 11)
    }

    /// <summary>The title bar takes a deep tint of the song's colours.</summary>
    public static void SetCaptionColor(Window window, Color color)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        var value = color.R | (color.G << 8) | (color.B << 16);
        DwmSetWindowAttribute(handle, 35, ref value, sizeof(int));
    }
}

/// <summary>Mouse-wheel scrolling that glides to the target instead of jumping.</summary>
internal static class SmoothScroll
{
    private sealed class State
    {
        public required ScrollViewer Viewer { get; init; }
        public double Target;
        public bool Running;
        public EventHandler? Tick;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, State> States = new();

    private static readonly ConditionalWeakTable<ScrollViewer, State> HorizontalStates = new();

    public static void Attach(Control host) => host.PreviewMouseWheel += OnWheel;

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        // Shift + wheel over a carousel scrolls it sideways.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && FindHorizontalAncestor(e.OriginalSource as DependencyObject) is { } row)
        {
            e.Handled = true;
            ScrollHorizontally(row, -e.Delta * 1.2);
            return;
        }

        var viewer = sender as ScrollViewer ?? FindViewer((DependencyObject)sender);
        if (viewer is null || viewer.ScrollableHeight <= 0) return;
        e.Handled = true;
        var state = States.GetValue(viewer, v => new State { Viewer = v, Target = v.VerticalOffset });
        if (!state.Running) state.Target = viewer.VerticalOffset;
        state.Target = Math.Clamp(state.Target - e.Delta * 0.85, 0, viewer.ScrollableHeight);
        Glide(state, vertical: true);
    }

    public static void ScrollHorizontally(ScrollViewer viewer, double delta)
    {
        var state = HorizontalStates.GetValue(viewer, v => new State { Viewer = v, Target = v.HorizontalOffset });
        if (!state.Running) state.Target = viewer.HorizontalOffset;
        state.Target = Math.Clamp(state.Target + delta, 0, viewer.ScrollableWidth);
        Glide(state, vertical: false);
    }

    private static void Glide(State state, bool vertical)
    {
        if (state.Running) return;
        state.Running = true;
        state.Tick = (_, _) =>
        {
            var current = vertical ? state.Viewer.VerticalOffset : state.Viewer.HorizontalOffset;
            var next = current + (state.Target - current) * 0.18;
            var done = Math.Abs(state.Target - next) < 0.6;
            if (vertical) state.Viewer.ScrollToVerticalOffset(done ? state.Target : next);
            else state.Viewer.ScrollToHorizontalOffset(done ? state.Target : next);
            if (!done) return;
            CompositionTarget.Rendering -= state.Tick;
            state.Running = false;
        };
        CompositionTarget.Rendering += state.Tick;
    }

    private static ScrollViewer? FindHorizontalAncestor(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ScrollViewer { ScrollableWidth: > 0 } viewer) return viewer;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private static ScrollViewer? FindViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;
            if (FindViewer(child) is { } found) return found;
        }
        return null;
    }
}
