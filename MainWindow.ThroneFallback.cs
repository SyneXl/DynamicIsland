using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DynamicIsland;

public partial class MainWindow
{
    ThroneFallbackOptions _fallbackOptions = Settings.ThroneFallback;
    Func<ThroneFallbackOptions, bool> _saveFallback = Settings.TrySetThroneFallback;
    readonly ThroneFallbackService _fallbackService = new();
    readonly DispatcherTimer _fallbackTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    CancellationTokenSource? _fallbackCancel;
    Task? _fallbackTask;
    long _fallbackNextAt;
    int _fallbackRevision, _fallbackGroup = -1;
    string _fallbackStatus = "Ожидаю проверку", _fallbackLastSwitch = "";

    void PrepareThroneFallback()
    {
        _fallbackService.Catalog = () => (_throneGroups, _throneProfiles);
        _fallbackTimer.Tick += (_, _) => { PollThroneFallback(); TryThroneNotice(); };
        Loaded += (_, _) => { if (!App.SmokeTest) _fallbackTimer.Start(); };
        Closed += (_, _) => { _fallbackTimer.Stop(); CancelThroneFallback(); };
        SyncThroneFallback();
    }
    bool FallbackSourceMatches => _fallbackOptions.Source == null ||
        string.Equals(_fallbackOptions.Source, _throneInstallation?.DataDirectory, StringComparison.OrdinalIgnoreCase);
    bool CanEditFallback => _throneApi != null && _throneStatus != null && !_throneLoading &&
        !_throneReadError && !_throneBusy && !string.IsNullOrEmpty(_throneInstallation?.DataDirectory) && _catalogValid;
    string? _pendingThroneNotice;
    long _noticeDeadline;
    void TryThroneNotice()
    {
        if (_pendingThroneNotice == null) return;
        if (Environment.TickCount64 > _noticeDeadline || _throneStatus?.Running != true || _throneStatus.ProfileId != _noticeServer) { _pendingThroneNotice = null; return; }
        if (_ringing || _hiddenByFullscreen || _sentAway || _cinemaMode || _transientView != null || _panel != Panel.None || _doNotDisturb == true) return;
        var label = CountryFlags.Parse(_pendingThroneNotice);
        _pendingThroneNotice = null;
        Notify(Glyph.Vpn, _green, "VPN переключён", label.Label, open: () => ThroneRow_Click(this, new RoutedEventArgs()));
        NoticeFlag.Code = label.Code;
        if (NoticeFlag.Visibility == Visibility.Visible) NoticeIcon.Visibility = Visibility.Collapsed;
    }
    int _noticeServer;
    void CancelThroneFallback()
    {
        _fallbackRevision++;
        _fallbackCancel?.Cancel();
        _fallbackNextAt = Environment.TickCount64 + 3000;
    }
    async Task PauseThroneFallbackAsync()
    {
        CancelThroneFallback();
        if (_fallbackTask != null) await _fallbackTask;
    }
    void PollThroneFallback()
    {
        if (!_fallbackOptions.Enabled || _throneClosed || _fallbackTask is { IsCompleted: false } || Environment.TickCount64 < _fallbackNextAt) return;
        if (_throneApi == null) { _fallbackStatus = "Нет связи с API Throne"; SyncThroneFallback(); return; }
        if (!_catalogValid || _throneReadError || _throneBusy || _throneLoading || _throneTesting || _networkStart != null) return;
        if (_fallbackOptions.Source != null && !string.Equals(_fallbackOptions.Source, _throneInstallation?.DataDirectory, StringComparison.OrdinalIgnoreCase))
        { _fallbackStatus = "Папка Throne изменилась. Выбери резервы заново"; SyncThroneFallback(); return; }
        _fallbackTask = CheckThroneFallbackAsync(_throneApi, _fallbackOptions, _fallbackRevision);
    }
    async Task CheckThroneFallbackAsync(IThroneApi api, ThroneFallbackOptions options, int revision)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_throneLifetime.Token);
        long started = Environment.TickCount64;
        _fallbackCancel = cancel;
        cancel.CancelAfter(TimeSpan.FromSeconds(50));
        _fallbackStatus = "Проверяю соединение…"; SyncThroneFallback();
        try
        {
            var result = await _fallbackService.CheckAsync(api, options,
                (from, to, token) => SwitchFallbackServerAsync(api, from, to, revision, token), cancel.Token);
            if (revision != _fallbackRevision || _throneClosed) return;
            _fallbackStatus = result.Message;
            if (result.SwitchedTo is { } id)
            {
                _noticeServer = id;
                _pendingThroneNotice = _throneProfiles.FirstOrDefault(p => p.Id == id)?.Name ?? _throneStatus?.ProfileName ?? "";
                _fallbackLastSwitch = "Последний резерв: " + CountryFlags.Parse(_pendingThroneNotice).Label;
                _noticeDeadline = Environment.TickCount64 + 20_000;
                TryThroneNotice();
            }
        }
        catch (OperationCanceledException) { if (revision == _fallbackRevision) _fallbackStatus = "Проверка прервана. Повторю позже"; }
        catch (Exception) { if (revision == _fallbackRevision) _fallbackStatus = "Проверка пока недоступна"; }
        finally
        {
            if (ReferenceEquals(_fallbackCancel, cancel)) _fallbackCancel = null;
            if (revision == _fallbackRevision)
                _fallbackNextAt = _fallbackService.MoreCandidates ? 0 : Math.Max(started + options.Interval * 1000, Environment.TickCount64 + 500);
            if (!_throneClosed) SyncThroneFallback();
        }
    }
    async Task<bool> SwitchFallbackServerAsync(IThroneApi api, int from, int to, int revision, CancellationToken cancel)
    {
        if (revision != _fallbackRevision || !_fallbackOptions.Enabled || !ReferenceEquals(api, _throneApi)
            || _throneBusy || _throneTesting || _networkStart != null) return false;
        await _throneGate.WaitAsync(cancel);
        if (revision != _fallbackRevision || _throneBusy || _throneTesting || _networkStart != null || !FallbackSourceMatches
            || !ReferenceEquals(api, _throneApi) || cancel.IsCancellationRequested)
        { _throneGate.Release(); return false; }
        _throneBusy = true; SyncThrone();
        try
        {
            var groups = ThroneData.Groups(await api.CallAsync("GET", "/v1/groups", cancel: cancel));
            var profiles = await ThroneData.ReadProfiles(api, cancel, ids: [from, to]);
            int[] permitted = _fallbackOptions.Resolve(groups, profiles);
            if (!permitted.Contains(from) || !permitted.Contains(to)) return false;
            var current = ThroneStatus.Parse(await api.CallAsync("GET", "/v1/status", cancel: cancel));
            // Recheck local intent AND the actual connection immediately before PUT.
            if (revision != _fallbackRevision || !_fallbackOptions.Enabled || !current.Running || current.ProfileId != from) return false;
            cancel.ThrowIfCancellationRequested();
            _throneStatus = ThroneStatus.Parse(await api.CallAsync("PUT", "/v1/connection", new { profile = to, wait = false }, cancel: cancel));
            long deadline = Environment.TickCount64 + 12_000;
            while (_throneStatus.Transitioning && Environment.TickCount64 < deadline)
            {
                await Task.Delay(250, cancel);
                _throneStatus = ThroneStatus.Parse(await api.CallAsync("GET", "/v1/status", cancel: cancel));
            }
            _thronePolledAt = Environment.TickCount64;
            bool confirmed = _throneStatus.Running && _throneStatus.ProfileId == to;
            if (confirmed)
            {
                _throneProfiles = MergeDetails(_throneProfiles, profiles);
                ReconcileThroneSelection(true, false);
            }
            return confirmed;
        }
        finally { _throneBusy = false; _throneGate.Release(); if (!_throneClosed) { SyncThrone(); RearmThroneCollapse(); } }
    }
    bool SaveThroneFallback(ThroneFallbackOptions options)
    {
        if (CanEditFallback && FallbackSourceMatches) options = options.Remember(_throneProfiles, allowRebind: false);
        if (options.Enabled && options.GroupIds.Length == 0 && options.ProfileIds.Length < 2)
            options = options with { Enabled = false };
        if (options.GroupIds.Length > 256 || options.ProfileIds.Length > 4096 || options.Serialize().Length > 262_144)
        { FallbackState.Text = "Слишком много отдельных серверов. Выбери группу целиком"; return false; }
        if (!_saveFallback(options)) { _fallbackStatus = "Не удалось сохранить настройки"; SyncThroneFallback(); return false; }
        CancelThroneFallback(); _fallbackService.Reset(); _fallbackOptions = options;
        _fallbackStatus = "Ожидаю проверку"; SyncThroneFallback(); return true;
    }
    ThroneProfile[]? _resolvedProfiles;
    ThroneGroup[]? _resolvedGroups;
    ThroneFallbackOptions? _resolvedOptions;
    int[] _resolvedIds = [];
    int _fallbackMissing;
    bool _pruningFallback, _pruneFailed;
    int[] FallbackIds()
    {
        if (!ReferenceEquals(_resolvedProfiles, _throneProfiles) || !ReferenceEquals(_resolvedGroups, _throneGroups)
            || !ReferenceEquals(_resolvedOptions, _fallbackOptions))
        {
            _resolvedProfiles = _throneProfiles; _resolvedGroups = _throneGroups; _resolvedOptions = _fallbackOptions;
            _resolvedIds = _fallbackOptions.Resolve(_throneGroups, _throneProfiles);
            _fallbackMissing = _fallbackOptions.ProfileIds.Except(_resolvedIds).Count()
                + _fallbackOptions.GroupIds.Except(_throneGroups.Select(g => g.Id)).Count();
        }
        return _resolvedIds;
    }
    void SyncThroneFallback()
    {
        if (FallbackSwitch == null) return;
        int[] allowed = FallbackSourceMatches ? FallbackIds() : [];
        int count = allowed.Length;
        bool enabled = _fallbackOptions.Enabled;
        string? paused = !FallbackSourceMatches ? "Другая папка Throne. Верни прежнюю или убери выбор" :
            _throneApi == null || _throneStatus == null || _throneReadError || !_catalogValid ? "Нет связи с Throne" :
            count < 2 ? "Выбери хотя бы два сервера" :
            !_throneStatus.Running ? "Ожидаю включения VPN" :
            !allowed.Contains(_throneStatus.ProfileId) ? "Текущий сервер не выбран" :
            _throneTesting ? "Идёт проверка пинга" : null;
        FallbackSwitch.Set(enabled, false);
        FallbackState.Text = !enabled ? "Выключено" : paused ?? _fallbackStatus;
        FallbackState.Foreground = enabled ? _dim : Brushes.White;
        int missing = FallbackSourceMatches && _catalogValid && !_throneReadError && _throneStatus != null ? _fallbackMissing : 0;
        FallbackSelectionText.Text = !FallbackSourceMatches ? "Другая папка Throne" : count == 0 ? "Не выбраны" : $"Серверов: {count}";
        FallbackStaleRow.Visibility = missing > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (missing == 0) _pruneFailed = false;
        FallbackStaleText.Text = _pruneFailed ? "Не удалось убрать отметки" : $"Устаревших отметок: {missing}";
        FallbackPrune.IsEnabled = CanEditFallback && missing > 0 && !_pruningFallback;
        FallbackPrune.Content = _pruningFallback ? "Проверяю…" : "Убрать";
        FallbackIntervalText.Text = $"{_fallbackOptions.Interval} с";
        ThroneFallbackValue.Text = !enabled ? "Выкл." : paused == null ? "Вкл." : "Пауза";
        FallbackChoiceRows.IsEnabled = CanEditFallback && FallbackSourceMatches;
        FallbackClear.IsEnabled = CanEditFallback && (_fallbackOptions.GroupIds.Length + _fallbackOptions.ProfileIds.Length > 0);
        FallbackLastSwitch.Text = _fallbackLastSwitch;
        FallbackLastSwitch.Visibility = _fallbackLastSwitch.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FallbackContent.Measure(new Size(400, double.PositiveInfinity));
        ThroneFallbackView.Height = Math.Clamp(FallbackContent.DesiredSize.Height, 240, 400);
        if (_view == View.ThroneFallback) UpdateTargets();
    }
    async void ThroneFallbackOpen_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(Panel.ThroneFallback); SyncThroneFallback();
        await OpenThroneAsync(); SyncThroneFallback();
    }
    void FallbackBack_Click(object sender, RoutedEventArgs e) => ShowPanel(Panel.Throne);
    void FallbackToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_fallbackOptions.Enabled && _fallbackOptions.Source != null
            && !string.Equals(_fallbackOptions.Source, _throneInstallation?.DataDirectory, StringComparison.OrdinalIgnoreCase))
        { FallbackState.Text = "Папка Throne изменилась. Выбери резервы заново"; return; }
        if (!_fallbackOptions.Enabled && (!CanEditFallback || FallbackIds().Length < 2))
        { FallbackState.Text = "Сначала выбери хотя бы два сервера"; return; }
        SaveThroneFallback(_fallbackOptions with { Enabled = !_fallbackOptions.Enabled, Source = _fallbackOptions.Source ?? _throneInstallation?.DataDirectory });
    }
    void FallbackInterval_Click(object sender, RoutedEventArgs e)
    {
        int[] values = [3, 5, 10, 15]; int index = Array.IndexOf(values, _fallbackOptions.Interval);
        SaveThroneFallback(_fallbackOptions with { Interval = values[(index + 1) % values.Length] });
    }
    async void FallbackChoose_Click(object sender, RoutedEventArgs e)
    {
        _fallbackGroup = -1; FallbackFilter.Text = ""; ShowPanel(Panel.ThroneFallbackChoices); FillFallbackChoices();
        await OpenThroneAsync();
    }
    void FallbackChoicesBack_Click(object sender, RoutedEventArgs e)
    {
        if (_fallbackGroup >= 0) { _fallbackGroup = -1; FallbackFilter.Text = ""; FillFallbackChoices(); }
        else ShowPanel(Panel.ThroneFallback);
    }
    async void FallbackPrune_Click(object sender, RoutedEventArgs e)
    {
        if (_pruningFallback || _throneClosed || !CanEditFallback || !FallbackSourceMatches || _throneApi is not { } api) return;
        var options = _fallbackOptions;
        var stale = options.ProfileIds.Except(FallbackIds()).ToHashSet();
        var staleGroups = options.GroupIds.Except(_throneGroups.Select(g => g.Id)).ToHashSet();
        if (stale.Count + staleGroups.Count == 0) return;

        _pruningFallback = true; _pruneFailed = false;
        SyncThroneFallback();
        await _throneGate.WaitAsync();
        try
        {
            bool Current() => !_throneClosed && ReferenceEquals(api, _throneApi) && ReferenceEquals(options, _fallbackOptions)
                && CanEditFallback && FallbackSourceMatches;
            if (!Current()) return;
            // Recheck only the suspect entries. A failed read must never clear the selection.
            var token = _throneLifetime.Token;
            var groups = ThroneData.Groups(await api.CallAsync("GET", "/v1/groups", cancel: token));
            var details = await ThroneData.ReadProfiles(api, token, ids: stale.ToArray());
            if (!Current()) return;
            stale.ExceptWith(options.Resolve(groups, details));
            stale.ExceptWith(FallbackIds());
            staleGroups.ExceptWith(groups.Select(g => g.Id));
            staleGroups.ExceptWith(_throneGroups.Select(g => g.Id));
            if (stale.Count + staleGroups.Count < _fallbackMissing) _catalogAt = Environment.TickCount64 - 60_000;
            if (stale.Count + staleGroups.Count == 0) return;
            _pruneFailed = !SaveThroneFallback(options with
            {
                Profiles = options.ProfileIds.Except(stale).ToArray(),
                Groups = options.GroupIds.Except(staleGroups).ToArray()
            });
            if (!_pruneFailed && _view == View.ThroneFallbackChoices) FillFallbackChoices();
        }
        catch (Exception) { _pruneFailed = true; }
        finally
        {
            _throneGate.Release();
            _pruningFallback = false;
            if (!_throneClosed) SyncThroneFallback();
        }
    }
    void FallbackClear_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEditFallback) return;
        if (SaveThroneFallback(new(Interval: _fallbackOptions.Interval, Source: _throneInstallation?.DataDirectory)))
        { _fallbackLastSwitch = ""; FillFallbackChoices(); }
    }
    void FallbackFilter_TextChanged(object sender, TextChangedEventArgs e) => FillFallbackChoices();
    void FallbackSearch_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsActive) _throneTypedAfter = Native.ForegroundWindow;
        Activate(); FallbackFilter.Focus();
    }
    void FallbackSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (FallbackFilter.Text.Length > 0) FallbackFilter.Text = ""; else FallbackChoicesBack_Click(sender, e);
    }
    int _lastChoiceGroup = -2;
    string _lastChoiceFilter = "";
    void FillFallbackChoices()
    {
        if (FallbackChoiceRows == null || _throneClosed) return;
        var snapshot = _throneProfiles;
        var source = _throneInstallation?.DataDirectory;
        bool Valid() => CanEditFallback && FallbackSourceMatches && ReferenceEquals(snapshot, _throneProfiles) &&
            string.Equals(source, _throneInstallation?.DataDirectory, StringComparison.OrdinalIgnoreCase);
        var known = _throneGroups.Select(g => g.Id).ToHashSet();
        var eligible = snapshot.Where(p => known.Contains(p.Group) && ThroneFallbackOptions.Eligible(p)).ToArray();
        var selected = FallbackIds().ToHashSet();
        string filter = FallbackFilter.Text.Trim(); int total;
        bool reset = _lastChoiceFilter != filter || _lastChoiceGroup != _fallbackGroup;
        _lastChoiceFilter = filter; _lastChoiceGroup = _fallbackGroup;
        if (!FallbackSourceMatches || !CanEditFallback)
        {
            FallbackChoiceRows.Bind(FallbackChoicesScroll, 0, _ => throw new InvalidOperationException(), true);
            total = 0;
        }
        else if (_fallbackGroup < 0)
        {
            var byGroup = eligible.ToLookup(p => p.Group);
            var groups = _throneGroups.Where(g => g.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            total = groups.Length;
            FallbackChoiceRows.Bind(FallbackChoicesScroll, total, i =>
            {
                var group = groups[i];
                var members = byGroup[group.Id].ToArray();
                bool whole = _fallbackOptions.GroupIds.Contains(group.Id);
                int count = members.Count(p => selected.Contains(p.Id));
                var row = new Grid(); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = new GridLength(40) });
                var choice = ThroneChoice(group.Name, whole ? "Все" : $"{count}/{members.Length}", whole, group.Id, () =>
                {
                    if (Valid() && SaveThroneFallback(_fallbackOptions.SetGroup(group.Id, !whole, eligible) with { Source = source })) FillFallbackChoices();
                });
                choice.IsEnabled = members.Length > 0 || whole; row.Children.Add(choice);
                var open = new Button { Style = (Style)FindResource("IconButton"), Content = new Icon { Kind = Glyph.Chevron, Width = 12, Height = 12, Fill = _dim },
                    ToolTip = "Выбрать отдельные серверы", Height = 46 };
                AutomationProperties.SetName(open, "Выбрать серверы: " + group.Name);
                Grid.SetColumn(open, 1); row.Children.Add(open);
                open.Click += async (_, _) =>
                {
                    if (!Valid()) return;
                    _fallbackGroup = group.Id; FallbackFilter.Text = ""; FillFallbackChoices();
                    if (members.Any(p => p.Identity == null)) await LoadThroneGroupAsync(group.Id);
                };
                return row;
            }, reset);
        }
        else
        {
            int group = _fallbackGroup;
            bool whole = _fallbackOptions.GroupIds.Contains(group);
            var members = eligible.Where(p => p.Group == group && p.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            total = members.Length;
            FallbackChoiceRows.Bind(FallbackChoicesScroll, total + 1, i =>
            {
                if (i == 0) return ThroneChoice("Вся группа", "", whole, group, () =>
                {
                    if (Valid() && SaveThroneFallback(_fallbackOptions.SetGroup(group, !whole, eligible) with { Source = source })) FillFallbackChoices();
                });
                var profile = members[i-1];
                return ThroneChoice(profile.Name, "", selected.Contains(profile.Id), profile.Id, () =>
                {
                    if (!Valid()) return;
                    var options = _fallbackOptions;
                    if (!options.Matches(profile) && options.Identities != null)
                    {
                        var keys = new Dictionary<int, string>(options.Identities);
                        keys.Remove(profile.Id);
                        options = options with { Identities = keys };
                    }
                    if (SaveThroneFallback(options.SetProfile(profile.Id, !selected.Contains(profile.Id), eligible) with { Source = source })) FillFallbackChoices();
                }, true);
            }, reset);
        }
        string title = _fallbackGroup < 0 ? "СЕРВЕРЫ И ГРУППЫ" : _throneGroups.FirstOrDefault(g => g.Id == _fallbackGroup)?.Name.ToUpperInvariant() ?? "СЕРВЕРЫ";
        var caption = new System.Globalization.StringInfo(title);
        FallbackChoicesBack.Content = caption.LengthInTextElements > 30 ? caption.SubstringByTextElements(0, 28) + "…" : title;
        FallbackChoicesNote.Text = !FallbackSourceMatches ? "Другая папка Throne. «Убрать всё» сбросит прежний выбор" :
            !CanEditFallback ? (_throneLoading ? "Загрузка…" : "Нет связи с Throne") : total == 0 ? "Ничего не найдено" : _fallbackGroup < 0
            ? "Нажатие — вся группа. Стрелка — отдельные серверы" : "«Вся группа» включает и новые серверы подписки";
        ThroneFallbackChoicesView.Height = Math.Clamp(138 + (total + (_fallbackGroup < 0 ? 0 : 1)) * 46, 180, 466);
        if (_view == View.ThroneFallbackChoices) UpdateTargets();
    }
}
