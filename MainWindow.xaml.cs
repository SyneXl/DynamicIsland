using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using static DynamicIsland.Motion;

namespace DynamicIsland;

public partial class MainWindow : Window
{
    enum View { Idle, Media, CinemaMedia, Timer, Record, Volume, Charge, Headset, Focus, Toast, Notice, MediaBig, IdleBig, TimerBig, TimerSet, RecordBig, RecordSet, Menu, Settings, Look, Shelf, Weather, Place, Qr, Update, Lyrics, Loading, Codex, MenuLayout, Zapret, ZapretFolders, ZapretStrategies, Throne, ThroneGroups, ThroneServers, Mixer, ShelfNote, ReleaseNotes, ImageTranslation, Bindings, ThroneFallback, ThroneFallbackChoices }

    enum Panel { None, Player, Timer, TimerSet, Record, Menu, Settings, Look, Shelf, Weather, Place, Qr, Update, Lyrics, Codex, MenuLayout, Zapret, ZapretFolders, ZapretStrategies, Throne, ThroneGroups, ThroneServers, Mixer, ShelfNote, ReleaseNotes, ImageTranslation, Bindings, ThroneFallback, ThroneFallbackChoices }

    readonly record struct PillShape(double Width, double Height, double Radius);

    static readonly Dictionary<View, PillShape> PillShapes = new()
    {
        [View.Idle] = new(118, 34, 17),
        [View.Media] = new(210, 34, 17),
        [View.CinemaMedia] = new(96, 34, 17),
        [View.Timer] = new(132, 34, 17),
        [View.Record] = new(132, 34, 17),
        [View.Volume] = new(250, 34, 17),
        [View.Charge] = new(230, 34, 17),
        [View.Headset] = new(320, 64, 29),
        [View.Focus] = new(236, 34, 17),
        [View.Toast] = new(340, 68, 30),
        [View.Notice] = new(320, 64, 29),
        [View.MediaBig] = new(380, PlayerHeight, 40),
        [View.IdleBig] = new(320, 124, 38),
        [View.TimerBig] = new(330, 92, 40),
        [View.TimerSet] = new(300, 190, 38),
        [View.RecordBig] = new(340, 92, 40),
        [View.RecordSet] = new(320, 92, 40),
        [View.Menu] = new(300, 408, 34),
        [View.Codex] = new(320, 304, 34),
        [View.Settings] = new(320, 454, 34),
        [View.Bindings] = new(440, 460, 34),
        [View.Look] = new(352, LookHeight, 34),
        [View.MenuLayout] = new(380, 408, 34),
        [View.Throne] = new(360, 326, 34),
        [View.ThroneFallback] = new(400, 372, 34),
        [View.ThroneFallbackChoices] = new(420, 466, 34),
        [View.ThroneGroups] = new(380, 430, 34),
        [View.ThroneServers] = new(400, 466, 34),
        [View.Zapret] = new(360, 284, 34),
        [View.ZapretFolders] = new(420, 466, 34),
        [View.ZapretStrategies] = new(380, 432, 34),
        [View.Shelf] = new(380, 136, 34),
        [View.ShelfNote] = new(380, 276, 34),
        [View.Mixer] = new(360, 260, 34),
        [View.Weather] = new(340, 190, 34),
        [View.Place] = new(320, 200, 34),
        [View.Qr] = new(320, 104, 34),
        [View.ImageTranslation] = new(340, 128, 34),
        [View.Update] = new(320, 150, 34),
        [View.ReleaseNotes] = new(360, 250, 34),
        [View.Lyrics] = new(352, 272, 34),
        [View.Loading] = new(118, 34, 17),
    };

    readonly record struct MediaSpot(
        double CoverLeft, double CoverTop, double CoverSize,
        double BarsRight, double BarsCenterY, double BarsWidth, double BarsHeight, double BarsOpen)
    {
        public double[] Values => [CoverLeft, CoverTop, CoverSize, BarsRight, BarsCenterY, BarsWidth, BarsHeight, BarsOpen];
    }

    static readonly Dictionary<View, MediaSpot> MediaSpots = new()
    {
        [View.Media] = new(7, 6, 22, 13, 17, 21, 16, 0),
        [View.CinemaMedia] = new(12, 7, 20, 12, 17, 24, 11, 0),
        [View.Toast] = new(12, 12, 44, 20, 34, 23, 20, 0),
        [View.MediaBig] = new(20, 20, 64, 22, 52, 38, 26, 1),
    };

    static readonly View[] MenuPages = [View.Settings, View.Look, View.TimerSet, View.TimerBig, View.RecordSet, View.RecordBig, View.Shelf, View.Weather, View.Qr, View.Codex, View.Zapret, View.Throne, View.Mixer, View.ImageTranslation];

    static readonly View[] SettingsPages = [View.Update, View.Lyrics, View.Bindings];

    static readonly View[] WeatherPages = [View.Place];

    const double HostWidth = 620, HostHeight = 592;
    const double CompactMaxHeight = 40;
    const double BarelyVisible = 0.05;
    const double IntroScale = 0.3, IntroOffset = -50;
    const int FullscreenCheckTicks = 5, ClockUpdateTicks = 10, HeadsetReadTicks = 300;
    static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);
    static readonly TimeSpan PausedMediaLinger = TimeSpan.FromSeconds(30);
    static readonly TimeSpan CollapseDelay = TimeSpan.FromMilliseconds(550);
    static readonly TimeSpan LongCollapseDelay = TimeSpan.FromSeconds(2.5);
    static readonly TimeSpan AwayDuration = TimeSpan.FromSeconds(5);

    readonly Dictionary<View, FrameworkElement> _views;
    readonly SolidColorBrush _dim, _orange, _green, _red, _indigo;
    readonly Updater _updater = new();
    readonly AudioService _audio = new();
    readonly MediaService _media;
    readonly LyricsService _lyrics = new();
    readonly NetworkService _network;
    readonly IslandToolTips _toolTips;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly DispatcherTimer _ticker = new() { Interval = TickInterval };
    readonly DelayedAction _transientTimeout, _collapseTimeout, _awayTimeout;
    readonly View? _forcedView;
    readonly double _forcedTimerSeconds;
    readonly int _forcedHeadsetCharge;

    View _view = View.Idle;
    View? _transientView;
    Panel _panel;
    bool _hovered, _pressed, _hiddenByFullscreen, _sentAway;
    IntPtr _hwnd;
    int _ticks;

    public MainWindow()
    {
        IslandToolTips.Initialize();
        InitializeComponent();
        _toolTips = new IslandToolTips(this);
        Width *= LargestScale / 100.0;
        Height = Height * LargestScale / 100.0 + LargestGap;

        _dim = BrushResource("Dim");
        _orange = BrushResource("Orange");
        _green = BrushResource("Green");
        _red = BrushResource("Red");
        _indigo = BrushResource("Indigo");

        _views = new()
        {
            [View.Idle] = IdleView,
            [View.Media] = MediaView,
            [View.CinemaMedia] = CinemaMediaView,
            [View.Timer] = TimerView,
            [View.Record] = RecordView,
            [View.Volume] = VolumeView,
            [View.Charge] = ChargeView,
            [View.Headset] = HeadsetView,
            [View.Focus] = FocusView,
            [View.Toast] = ToastView,
            [View.Notice] = NoticeView,
            [View.MediaBig] = MediaBigView,
            [View.IdleBig] = IdleBigView,
            [View.TimerBig] = TimerBigView,
            [View.TimerSet] = TimerSetView,
            [View.RecordBig] = RecordBigView,
            [View.RecordSet] = RecordSetView,
            [View.Menu] = MenuView,
            [View.Settings] = SettingsView,
            [View.Bindings] = BindingsView,
            [View.Look] = LookView,
            [View.MenuLayout] = MenuLayoutView,
            [View.Throne] = ThroneView,
            [View.ThroneFallback] = ThroneFallbackView,
            [View.ThroneFallbackChoices] = ThroneFallbackChoicesView,
            [View.ThroneGroups] = ThroneGroupsView,
            [View.ThroneServers] = ThroneServersView,
            [View.Zapret] = ZapretView,
            [View.ZapretFolders] = ZapretFoldersView,
            [View.ZapretStrategies] = ZapretStrategiesView,
            [View.Shelf] = ShelfView,
            [View.ShelfNote] = ShelfNoteView,
            [View.Mixer] = MixerView,
            [View.Weather] = WeatherView,
            [View.Place] = PlaceView,
            [View.Qr] = QrView,
            [View.ImageTranslation] = ImageTranslationView,
            [View.Codex] = CodexView,
            [View.Update] = UpdatePage,
            [View.ReleaseNotes] = ReleaseNotesPage,
            [View.Lyrics] = LyricsPage,
            [View.Loading] = LoadingView,
        };
        _spotSprings = [_coverLeft, _coverTop, _coverSize, _barsRight, _barsCenterY, _barsWidth, _barsHeight, _barsOpen];
        _springs =
        [
            _width, _height, _radius, _scale, _offsetY, _userScale, _topGap, _bubbleSplit, _bubbleScale, _bubbleRecord, _bubbleTimer, _bubbleShelf, _bubbleUpdate, _shelfBubbleWidth,
            _shelfScroll, _lookScroll, _updateNotesScroll, _volumeOvershoot, _leanX, _coverScale, _coverSnapX, _coverSnapY, _lyricSnapX, _lyricSnapY, .. _spotSprings,
        ];
        _timerTint = new SolidColorBrush(_orange.Color);
        _recordTint = new SolidColorBrush(_red.Color);
        _lyricBlock = LyricA;

        _forcedView = Enum.TryParse(Argument("--view"), true, out View forced) ? forced : null;
        _forcedTimerSeconds = double.TryParse(Argument("--timer"), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ? seconds : 0;
        _forcedHeadsetCharge = int.TryParse(Argument("--headset"), out int charge) ? Math.Clamp(charge, 0, 100) : Headset.Unknown;

        _shapeLoop = new FrameLoop(AdvanceShape, usePresentationTime: true);
        Closed += (_, _) => _shapeLoop.Stop();
        _glass = new Glass(this);
        _eqLoop = new FrameLoop(AdvanceEq, EqFrameSeconds);
        _seekLoop = new FrameLoop(AdvanceSeek);
        _partLoop = new FrameLoop(AdvanceLyricParting);
        _transientTimeout = new DelayedAction(EndTransient);
        _collapseTimeout = new DelayedAction(Collapse);
        _awayTimeout = new DelayedAction(ReturnFromAway);
        _quietAppearanceTimeout = new DelayedAction(() =>
        {
            _quietAppearanceScheduled = false;
            if (!_appearanceExiting) Safely(UpdateView);
        });
        _overshootTimeout = new DelayedAction(ReleaseVolumeOvershoot);
        _dragLeaveTimeout = new DelayedAction(OnDragLeft);
        _placeSearch = new DelayedAction(SearchPlaces);

        _media = new MediaService(Dispatcher);
        _media.Changed += OnMediaChanged;
        Closed += (_, _) => _media.Dispose();
        _lyrics.Changed += OnLyricsChanged;
        _updater.Changed += RefreshUpdatePage;
        Closed += (_, _) => _updater.Dispose();
        Closed += (_, _) => _audio.Dispose();
        _network = new NetworkService(Dispatcher);
        _network.Changed += OnNetworkChanged;
        _fullscreenVideo = new FullscreenVideoService(Dispatcher, _media.IsVideoForProcessAsync);
        _fullscreenVideo.Changed += OnFullscreenVideoChanged;
        Closed += (_, _) => _fullscreenVideo.Dispose();
        _shelf = new Shelf(Dispatcher);
        _shelf.Changed += SyncShelf;
        _shelf.PictureLoaded += OnShelfPictureLoaded;
        _obs.Changed += OnObsChanged;
        _obs.Saved += OnRecordingSaved;
        _weather.Changed += SyncWeather;
        _codex.Changed += () => Dispatcher.InvokeAsync(() => { if (IsLoaded) SyncCodex(); });
        Closed += (_, _) => _codex.Dispose();

        PrepareViews();
        PrepareMenuLayout();
        PrepareBindings();
        PrepareMenuRetention();
        PrepareImageTranslation();
        PrepareZapret();
        _quickStatus = new(QuickThroneStatus);
        PrepareThrone();
        PrepareThroneFallback();
        PrepareMixerInput();
        PrepareWeatherHours();
        ApplyTimerTint();
        ApplyRecordTint();
        TuneDragSprings(false);
        _ticker.Tick += (_, _) => TickSafely();
        Loaded += OnLoaded;
        Deactivated += OnDeactivated;
        GotKeyboardFocus += (_, _) => SyncCinemaAppearance();
        LostKeyboardFocus += (_, _) => Dispatcher.InvokeAsync(SyncCinemaAppearance);
        Closed += (_, _) => { _appearanceExiting = true; _quietAppearanceScheduled = false; _quietAppearanceTimeout.Cancel(); };
        PreviewKeyDown += Shelf_PreviewKeyDown;
        Closing += (_, e) => { if (_panel == Panel.ShelfNote && !CommitShelfNote()) e.Cancel = true; };
    }

    void PrepareViews()
    {
        foreach (FrameworkElement view in _views.Values)
        {
            view.RenderTransformOrigin = new Point(0.5, 0.5);
            view.RenderTransform = CreateViewTransforms();
            view.Visibility = Visibility.Collapsed;
            view.Opacity = 0;
        }
        IdleView.Visibility = Visibility.Visible;
        IdleView.Opacity = 1;

        PagePrevious.RenderTransform = _previousMove;
        PageNext.RenderTransform = _nextMove;
        Shared.RenderTransform = CreateViewTransforms();
        ArtSpot.Clip = Squircle.Of(new Rect(0, 0, FullCoverSize, FullCoverSize), CoverRadius);
        LyricBox.CacheMode = _lyricCache;
        Eq.Fill = _accentBrush;
        Eq.Dots = Settings.Dots;
        SeekLines.Accent = _accentBrush;
        PlayerMatrix.Rounding = PillShapes[View.MediaBig].Radius;
        SyncBackdrop();
        foreach (FrameworkElement icon in new FrameworkElement[] { PlayIcon, PauseIcon, TimerPlayIcon, TimerPauseIcon })
        {
            icon.RenderTransformOrigin = new Point(0.5, 0.5);
            icon.RenderTransform = new ScaleTransform(1, 1);
        }
    }

    bool IsMediaActive => _media.HasTrack && (_media.IsPlaying || DateTime.UtcNow - _lastPlayedAt < PausedMediaLinger);
    bool ShowMediaPage => !_media.HomeSelected && (_media.IsLoading || _media.HasTrack && (IsMediaActive || _media.HasSelectedSession));

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        Native.HideFromTaskSwitcher(_hwnd);
        if (Native.RegisterShellHook(_hwnd)) HwndSource.FromHwnd(_hwnd).AddHook(OnShellMessage);
        InitializeHoverHotkeys();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ResetMenuRetention();
        ApplyShape();
    }

    static string? Argument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int at = Array.IndexOf(args, name);
        return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
    }

    SolidColorBrush BrushResource(string key) => (SolidColorBrush)FindResource(key);

    IntPtr OnShellMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (Native.MediaKeyOf(msg, wParam, lParam))
        {
            case Native.MediaKey.VolumeUp when IsVolumeAtLimit(true):
                OvershootVolume(true);
                break;
            case Native.MediaKey.VolumeDown when IsVolumeAtLimit(false):
                OvershootVolume(false);
                break;
            case Native.MediaKey.NextTrack:
                RememberSkip(1);
                NextIcon.Play();
                break;
            case Native.MediaKey.PreviousTrack:
                RememberSkip(-1);
                PrevIcon.Play();
                break;
        }
        return IntPtr.Zero;
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        CenterOnScreen();
        SystemEvents.DisplaySettingsChanged += (_, _) => Dispatcher.InvokeAsync(CenterOnScreen);
        UpdateClock();
        UpdateSwitches(false);
        RefreshLookPage();
        SyncAccent(false);
        SyncShelf();
        SyncRecord();
        SyncWeather();
        SyncCodex();
        RefreshUpdatePage();
        SyncGlass(false);
        PlayIntro();
        // Build verification opens a real HWND without starting external services
        // or competing with the user's already-running instance.
        if (App.SmokeTest) return;
        _codex.SetEnabled(Settings.CodexAutoPing);
        _ticker.Start();
        if (_forcedTimerSeconds > 0) StartTimer(TimeSpan.FromSeconds(_forcedTimerSeconds));
        _ = _updater.CheckAsync();
        if (_forcedHeadsetCharge >= 0)
            ShowHeadset("AirPods Pro", Enum.TryParse(Argument("--gadget"), true, out Gadget.Model model) ? model : Gadget.Model.Earbuds,
                _forcedHeadsetCharge, _forcedHeadsetCharge <= HeadsetLowPercent);

        try { await _media.StartAsync(); }
        catch (Exception ex) { App.Log(ex); }
        try { await _network.StartAsync(); }
        catch (Exception ex) { App.Log(ex); }
        _obs.Start();
    }

    void CenterOnScreen()
    {
        ResetMenuRetention();
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;
        _glass.Place();
    }

    void PlayIntro()
    {
        _scale.Value = IntroScale;
        _offsetY.Value = IntroOffset;
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Ms(260)));
        UpdateView();
        UpdateTargets();
    }

    void Exit()
    {
        if (_appearanceExiting) return;
        ResetMenuRetention();
        _appearanceExiting = true;
        _quietAppearanceTimeout.Cancel();
        _ticker.Stop();
        _alarm.Stop();
        _glass.Hide();
        var fade = new DoubleAnimation(0, Ms(220));
        fade.Completed += (_, _) => Application.Current.Shutdown();
        Root.BeginAnimation(OpacityProperty, fade);
        _scale.Target = _bubbleScale.Target = 0.5;
        StartShapeLoop();
    }

    void KeepIslandOnTop()
    {
        Native.KeepOnTop(_hwnd);
        _glass.Place();
        _toolTips.Raise();
    }

    void TickSafely() => Safely(OnTick);

    static void Safely(Action step)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            App.Log(ex);
        }
    }

    void OnTick()
    {
        _ticks++;
        Safely(PollVolume);
        Safely(TryAnnounceUpdate);
        if (_ticks % HeadsetReadTicks == 1) Safely(() => ReadHeadset(_audio.Device));
        Safely(() => UpdateLyric());
        Safely(UpdateTimer);
        Safely(UpdateRecord);
        if (_ticks % FullscreenCheckTicks == 0)
        {
            Safely(CheckFullscreen);
            Safely(PollDoNotDisturb);
        }
        if (_ticks % ClockUpdateTicks == 0)
        {
            Safely(UpdateClock);
            if (_view == View.Codex) Safely(SyncCodex);
            if (_view == View.Settings) SyncAutostart(false);
            if (_view == View.Mixer) Safely(RefreshMixer);
            if (ShouldPollThrone) PollThrone();
            if ((_view is View.Zapret or View.ZapretFolders or View.ZapretStrategies || _view == View.Menu && _menuButtons["zapret"].Visibility == Visibility.Visible)
                && !_zapretBusy && Environment.TickCount64 - _zapretStatusAt > 2000) _ = RefreshZapretAsync();
            Safely(PollPower);
            _ = _weather.RefreshAsync();
            Safely(KeepIslandOnTop);
            if (_ticks % (ClockUpdateTicks * 60) == 0) _ = _updater.CheckAsync();
            if (_media.IsPlaying) _lastPlayedAt = DateTime.UtcNow;
            Safely(UpdateView);
        }
    }

    View TargetView()
    {
        View target = _forcedView ?? _panel switch
        {
            Panel.Menu => View.Menu,
            Panel.Settings => View.Settings,
            Panel.Bindings => View.Bindings,
            Panel.Look => View.Look,
            Panel.MenuLayout => View.MenuLayout,
            Panel.Throne => View.Throne,
            Panel.ThroneFallback => View.ThroneFallback,
            Panel.ThroneFallbackChoices => View.ThroneFallbackChoices,
            Panel.ThroneGroups => View.ThroneGroups,
            Panel.ThroneServers => View.ThroneServers,
            Panel.Zapret => View.Zapret,
            Panel.ZapretFolders => View.ZapretFolders,
            Panel.ZapretStrategies => View.ZapretStrategies,
            Panel.Codex => View.Codex,
            Panel.Update => View.Update,
            Panel.ReleaseNotes => View.ReleaseNotes,
            Panel.Lyrics => View.Lyrics,
            Panel.Shelf => View.Shelf,
            Panel.ShelfNote => View.ShelfNote,
            Panel.Mixer => View.Mixer,
            Panel.Weather => View.Weather,
            Panel.Place => View.Place,
            Panel.Qr => View.Qr,
            Panel.ImageTranslation => View.ImageTranslation,
            Panel.TimerSet => View.TimerSet,
            Panel.Record => _obs.Recording ? View.RecordBig : View.RecordSet,
            Panel.Timer when _countdown.IsActive => View.TimerBig,
            Panel.Timer or Panel.Player => !_media.HomeSelected && (_media.HasTrack || _media.IsLoading) ? View.MediaBig : View.IdleBig,
            _ => _transientView ?? (_updater.State == Updater.Stage.Loading ? View.Loading : ShowMediaPage ? (_cinemaDimmed ? View.CinemaMedia : View.Media)
                : _media.HomeSelected ? View.Idle : _obs.Recording ? View.Record : _countdown.IsActive ? View.Timer : View.Idle),
        };
        return target == View.Toast && !_media.HasTrack ? View.Idle : target;
    }

    void UpdateView()
    {
        SyncHoverHotkeys();
        SyncCinemaAppearance();
        View target = TargetView();
        bool changed = target != _view;
        if (changed) MorphTo(target);

        SyncEq();
        SyncRim();
        SyncCover();
        SyncNavigation();
        if (!changed) return;
        if (target == View.MediaBig) StartSeekLoop();
        if (target == View.Media) UpdateLyric(true);
    }

    void MorphTo(View target)
    {
        _toolTips.Dismiss();
        View previous = _view;
        PillShape from = ShapeOf(previous);
        _view = target;
        if (target == View.Settings) SyncAutostart(false);
        if (target == View.IdleBig)
        {
            SyncHomeThrone();
            if (!App.SmokeTest && ShowHomeThrone) PollThrone();
        }
        if (target == View.MediaBig) UpdatePlayerLyrics(true);
        else ShowLyricsPlaceholder(false);
        PillShape to = ShapeOf(target);
        bool growing = to.Width * to.Height >= from.Width * from.Height;
        _width.Tune(growing ? 330 : 260, growing ? 22 : 27);
        _height.Tune(growing ? 220 : 400, growing ? 22 : 33);
        foreach (Spring spring in _spotSprings) spring.Tune(_height.Stiffness, _height.Damping);

        _morphing = true;
        SwitchView(_views[target], _pageDirection != 0 ? _pageDirection : MenuDirection(previous, target));
        if (target == View.Place) BeginTyping();
        else if (previous == View.Place) EndTyping();
        if (previous is View.ThroneServers or View.ThroneFallbackChoices) EndThroneTyping();
        if (target is View.Shelf or View.ShelfNote) BeginShelfTyping(target == View.ShelfNote);
        else if (previous is View.Shelf or View.ShelfNote) EndShelfTyping();
        MoveMediaSpot(previous, target, to);
        UpdateTargets();
    }

    void MoveMediaSpot(View from, View to, PillShape size)
    {
        bool had = MediaSpots.ContainsKey(from), has = MediaSpots.TryGetValue(to, out MediaSpot spot);
        if (has)
        {
            bool fresh = IsHidden(Shared);
            double[] places = spot.Values;
            for (int i = 0; i < _spotSprings.Length; i++)
            {
                if (fresh) _spotSprings[i].Snap(places[i]);
                else _spotSprings[i].Target = places[i];
            }
        }
        ArtSpot.Cursor = to == View.MediaBig ? Cursors.Hand : null;
        if (has == had) return;

        ScaleTransform scale = FadeScaleOf(Shared);
        scale.CenterX = HostWidth / 2;
        scale.CenterY = (has ? size : ShapeOf(from)).Height / 2;
        if (has) FadeIn(Shared);
        else FadeOut(Shared);
    }

    static int MenuDirection(View from, View to) =>
        IsPageOf(from, to) ? 1 : IsPageOf(to, from) ? -1 : 0;

    static bool IsPageOf(View parent, View page) =>
        parent == View.Menu && MenuPages.Contains(page) || parent == View.Settings && SettingsPages.Contains(page)
        || parent == View.Update && page == View.ReleaseNotes
        || parent == View.Weather && WeatherPages.Contains(page)
        || parent == View.Look && page == View.MenuLayout
        || parent == View.Shelf && page == View.ShelfNote
        || parent == View.Zapret && page is View.ZapretFolders or View.ZapretStrategies
        || parent == View.ThroneFallback && page == View.ThroneFallbackChoices
        || parent == View.Throne && page is View.ThroneGroups or View.ThroneServers or View.ThroneFallback;

    PillShape ShapeOf(View view) => view switch
    {
        View.Idle => PillShapes[view] with { Width = CompactHomeWidth },
        View.Media => PillShapes[view] with { Width = _compactMediaWidth },
        View.MediaBig when _playerHasLyricRoom => PillShapes[view] with { Height = PlayerHeight + PlayerLyricsHeight },
        View.RecordSet => PillShapes[view] with { Width = RecordSetView.Width },
        View.Update => PillShapes[view] with { Height = UpdatePage.Height },
        View.ReleaseNotes => PillShapes[view] with { Height = ReleaseNotesPage.Height },
        View.ImageTranslation => PillShapes[view] with { Height = ImageTranslationView.Height },
        View.Weather => PillShapes[view] with { Height = WeatherView.Height },
        View.Place => PillShapes[view] with { Height = PlaceView.Height },
        View.IdleBig => PillShapes[view] with { Height = IdleBigView.Height },
        View.Look => PillShapes[view] with { Height = LookView.Height },
        View.Menu => PillShapes[view] with { Height = MenuView.Height },
        View.MenuLayout => PillShapes[view] with { Height = MenuLayoutView.Height },
        View.Shelf => PillShapes[view] with { Height = ShelfView.Height },
        View.Mixer => PillShapes[view] with { Height = MixerView.Height },
        View.ThroneFallback => PillShapes[view] with { Height = ThroneFallbackView.Height },
        View.ThroneFallbackChoices => PillShapes[view] with { Height = ThroneFallbackChoicesView.Height },
        View.Zapret => PillShapes[view] with { Height = ZapretView.Height },
        View.Throne => PillShapes[view] with { Height = ThroneView.Height },
        View.ThroneGroups => PillShapes[view] with { Height = ThroneGroupsView.Height },
        View.ThroneServers => PillShapes[view] with { Height = ThroneServersView.Height },
        View.Codex => PillShapes[view] with { Height = CodexView.Height },
        _ => PillShapes[view],
    };

    void ShowTransient(View view, double seconds, bool force = false)
    {
        if (force)
        {
            if (_panel == Panel.ShelfNote && !CommitShelfNote()) return;
            CancelNetworkStartPrompt(Panel.None);
            EndMenuReorder(false);
            CancelGrab();
            CancelScrub();
            _collapseTimeout.Cancel();
            _panel = Panel.None;
        }
        else if (_ringing || _panel != Panel.None || _hiddenByFullscreen || _sentAway || (_media.HomeSelected && view == View.Toast) || (_cinemaMode && !_hovered && !_bubbleHovered)) return;
        _transientView = view;
        _transientTimeout.Start(TimeSpan.FromSeconds(seconds));
        UpdateView();
    }

    void EndTransient()
    {
        if (_transientView == View.Volume && VolumeView.IsMouseOver
            || _transientView == View.Notice && _noticeIsUpdate && NoticeView.IsMouseOver)
        {
            _transientTimeout.Start(TimeSpan.FromSeconds(0.5));
            return;
        }
        _transientView = null;
        SilenceAlarm();
        UpdateView();
    }

    void SelectPanel(Panel panel)
    {
        if (panel != Panel.Bindings && _recordingBinding != null) EndBindingCapture();
        if (_imageTranslationBusy && panel is not (Panel.ImageTranslation or Panel.None)) CancelImageTranslation();
        if (_panel == Panel.ShelfNote && panel != Panel.ShelfNote && !CommitShelfNote()) return;
        CancelNetworkStartPrompt(panel);
        if (panel == Panel.Update) _updateAnnouncement.Consume();
        if (panel != Panel.MenuLayout) EndMenuReorder(false);
        if (panel != Panel.Player) CancelScrub();
        if (panel == Panel.None) ResetMenuRetention();
        _panel = panel;
        SyncHoverHotkeys();
        _transientView = null;
        _transientTimeout.Cancel();
        SilenceAlarm();
    }

    void ShowPanel(Panel panel)
    {
        SelectPanel(panel);
        UpdateView();
    }

    void Collapse()
    {
        if (RetainMenuForPointer()) return;
        if (MixerInputActive)
        {
            if (!MixerView.IsMouseCaptureWithin) _collapseTimeout.Start(TimeSpan.FromMilliseconds(1300));
            return;
        }
        if (_ringing || _hovered || _pickingFiles || IsTyping || _recordingBinding != null || _menuDragId != null || _zapretBusy || _throneBusy || _throneDownloading || _imageTranslationBusy
            || _view == View.MenuLayout && IsActive && MenuLayoutView.IsKeyboardFocusWithin) return;
        ShowPanel(Panel.None);
    }

    void ReturnFromAway()
    {
        _sentAway = false;
        UpdateTargets();
    }
}
