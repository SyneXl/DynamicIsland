using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DynamicIsland;

public partial class MainWindow
{
    readonly CancellationTokenSource _throneLifetime = new();
    readonly SemaphoreSlim _throneGate = new(1, 1);
    ThronePreferences _thronePreferences = Settings.Throne;
    Func<ThronePreferences, bool> _saveThronePreferences = Settings.TrySetThrone;
    Func<ThronePreferences, ThroneDiscoveryResult> _findThrone = ThroneDiscovery.Find;
    ThroneDiscoveryResult? _throneInstallation;
    IThroneApi? _throneApi;
    ThroneStatus? _throneStatus;
    ThroneGroup[] _throneGroups = [];
    ThroneProfile[] _throneProfiles = [];
    int _throneObservedProfile = -1;
    bool _throneObservedRunning;
    Task? _throneRefreshTask;
    bool _throneLoading, _throneBusy, _throneTesting, _throneDownloading, _throneClosed, _throneReadError, _throneConnectionRefused;
    CancellationTokenSource? _pingCancel;
    Task? _pingTask;
    TimeSpan _pingLimit = TimeSpan.FromMinutes(3);
    bool _discovering, _discoverQueued, _catalogValid;
    long _catalogAt;
    readonly Dictionary<int, long> _detailsAt = [];
    int _serverCount, _serverGroup = -1;
    string _lastFilter = "";
    int? _pendingThroneProfile;
    long _transitionDeadline;
    readonly DelayedAction _quickStatus;
    long _thronePolledAt;
    string _throneMessage = "";
    ThroneInstallerFile? _throneInstallerFile;
    readonly ThroneInstaller _throneInstaller = new();
    Func<ProcessStartInfo, CancellationToken, Task> _runThroneInstaller = ThroneInstaller.RunAsync;
    bool _throneInstalling;
    CancellationTokenSource? _throneDownloadCancel;
    IntPtr _throneTypedAfter;

    void PrepareThrone()
    {
        Closed += (_, _) =>
        {
            _throneClosed = true; _quickStatus.Cancel(); _throneLifetime.Cancel();
            _networkConflictAnswer?.TrySetResult(null);
            var endpoint = _throneInstallation?.Endpoint;
            var pending = Task.WhenAll(_fallbackTask ?? Task.CompletedTask, _pingTask ?? Task.CompletedTask, _throneRefreshTask ?? Task.CompletedTask);
            if (!pending.IsCompleted)
                _ = pending.ContinueWith(_ => endpoint?.Dispose(), TaskScheduler.Default);
            else endpoint?.Dispose();
        };
        if (!App.SmokeTest) Loaded += async (_, _) => await RefreshThroneAsync(true);
        SyncThrone();
    }

    async void ThroneRow_Click(object sender, RoutedEventArgs e) { ShowPanel(Panel.Throne); await OpenThroneAsync(); }
    async void ThroneRefresh_Click(object sender, RoutedEventArgs e) { _throneMessage = ""; await RefreshThroneAsync(true); }
    void ThroneBack_Click(object sender, RoutedEventArgs e) { ShowPanel(Panel.Throne); SyncThrone(); }
    Task OpenThroneAsync()
    {
        if (_throneTesting) return RefreshThroneAsync(false);
        if (_throneApi == null || _throneReadError) return RefreshThroneAsync(true);
        return RefreshThroneAsync(false);
    }

    void RearmThroneCollapse()
    {
        if (!_throneClosed && !_hovered && _panel != Panel.None && !RetainMenuForPointer())
            _collapseTimeout.Start(CollapseDelay);
    }

    async void QuickThroneStatus()
    {
        if (_throneClosed || _throneStatus?.Transitioning != true) return;
        if (Environment.TickCount64 > _transitionDeadline)
        {
            _throneMessage = "Throne ещё переключается";
            SyncThrone(); return;
        }
        await RefreshThroneAsync(false);
        if (!_throneClosed && _throneStatus?.Transitioning == true) _quickStatus.Start(TimeSpan.FromMilliseconds(250));
    }

    void PollThrone()
    {
        // While this page is open, also notice installs and API setup changes.
        // Healthy connections only need their lightweight status request.
        bool discover = _throneApi == null || _throneReadError || _throneInstallation?.Capable != true;
        if (!_throneBusy && !_throneLoading && !_throneClosed && !(_throneTesting && discover)
            && Environment.TickCount64 - _thronePolledAt > (discover ? 5000 : 2000))
            _ = RefreshThroneAsync(discover);
    }
    Task RefreshThroneAsync(bool discover)
    {
        if (_throneClosed || _throneBusy || (_throneTesting && discover)) return Task.CompletedTask;
        if (_throneRefreshTask is { IsCompleted: false })
        {
            if (discover && !_discovering) _discoverQueued = true;
            return _throneRefreshTask;
        }
        return _throneRefreshTask = RefreshLoopAsync(discover);
    }

    async Task RefreshLoopAsync(bool discover)
    {
        do
        {
            _discovering = discover;
            _discoverQueued = false;
            await RefreshThroneCoreAsync(discover);
            discover = _discoverQueued;
        } while (discover && !_throneClosed && !_throneTesting && !_throneBusy);
        _discovering = false;
    }

    async Task LoadThroneCatalogAsync(IThroneApi api, CancellationToken token)
    {
        var groups = ThroneData.Groups(await api.CallAsync("GET", "/v1/groups", cancel: token));
        var profiles = await ThroneData.ReadProfiles(api, token, brief: true);
        bool fullCatalog = false;
        if (FallbackSourceMatches && _fallbackOptions.ProfileIds.Length > 0)
        {
            // On 1.5 request just the selected rows with their endpoint identities.
            // Older clients ignore fields and already supply full rows.
            var wanted = _fallbackOptions.ProfileIds.ToHashSet();
            int[] ids = profiles.Where(p => wanted.Contains(p.Id) && p.Identity == null).Select(p => p.Id).ToArray();
            if (ids.Length > 0)
                profiles = MergeDetails(profiles, await ThroneData.ReadProfiles(api, token, ids: ids));
            if (_fallbackOptions.Identities is { } keys)
            {
                var present = profiles.Select(p => p.Id).ToHashSet();
                if (keys.Keys.Any(id => !present.Contains(id)) &&
                    (!_catalogValid || _discovering || !groups.SequenceEqual(_throneGroups) ||
                        !present.SetEquals(_throneProfiles.Select(p => p.Id))))
                {
                    profiles = await ThroneData.ReadProfiles(api, token);
                    fullCatalog = true;
                }
            }
        }
        token.ThrowIfCancellationRequested();
        _detailsAt.Clear();
        _throneGroups = groups;
        _throneProfiles = profiles;
        _catalogValid = true; _catalogAt = Environment.TickCount64;
        if (FallbackSourceMatches && _fallbackOptions.ProfileIds.Length > 0 && !App.SmokeTest)
        {
            var next = _fallbackOptions.Remember(profiles, allowRebind: fullCatalog);
            if (next.Serialize() != _fallbackOptions.Serialize() && next.Serialize().Length <= 262_144 && _saveFallback(next))
            {
                CancelThroneFallback(); _fallbackOptions = next;
            }
        }
    }

    static ThroneProfile[] MergeDetails(ThroneProfile[] profiles, ThroneProfile[] details)
    {
        var byId = details.DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        return profiles.Select(p => byId.TryGetValue(p.Id, out var updated) && p.Group == updated.Group ? updated : p).ToArray();
    }

    async Task LoadThroneGroupAsync(int group, bool force = false)
    {
        if (group < 0 || _throneApi is not { } api || _throneTesting || _throneClosed || _throneLoading) return;
        if (!force && _detailsAt.TryGetValue(group, out long stamp) && Environment.TickCount64 - stamp < 30_000) return;
        await _throneGate.WaitAsync();
        try
        {
            if (_throneClosed || !ReferenceEquals(api, _throneApi) || _throneTesting || _throneLoading) return;
            var details = await ThroneData.ReadProfiles(api, _throneLifetime.Token, group: group);
            if (_throneClosed || !ReferenceEquals(api, _throneApi)) return;
            _throneProfiles = _throneProfiles.Where(p => p.Group != group).Concat(details.Where(p => p.Group == group)).ToArray();
            _detailsAt[group] = Environment.TickCount64;
            if (_view == View.ThroneServers && _thronePreferences.Group == group) FillThroneServers();
            if (_view == View.ThroneFallbackChoices) FillFallbackChoices();
        }
        catch (Exception ex) { if (!_throneClosed) _throneMessage = ThroneError(ex); }
        finally { _throneGate.Release(); if (!_throneClosed) SyncThrone(); }
    }

    async Task RefreshThroneCoreAsync(bool discover)
    {
        // The worker may itself be waiting for the gate. Finish its cancellation
        // first, while cleanup can still use the old endpoint's key.
        _throneLoading = discover;
        if (discover) { SyncThrone(); await PauseThroneFallbackAsync(); }
        _throneConnectionRefused = false;
        await _throneGate.WaitAsync();
        try
        {
            if (discover && !_throneTesting)
            {
                var found = await Task.Run(() => _findThrone(_thronePreferences), _throneLifetime.Token);
                if (_throneClosed) { found.Endpoint?.Dispose(); return; }
                bool changed = !string.Equals(found.DataDirectory, _throneInstallation?.DataDirectory, StringComparison.OrdinalIgnoreCase);
                if (changed || found.Endpoint == null)
                {
                    _catalogValid = false;
                    _throneGroups = []; _throneProfiles = []; _detailsAt.Clear();
                    _fallbackLastSwitch = ""; _throneObservedRunning = false; _pendingThroneProfile = null;
                    _fallbackService.Reset();
                    if (changed && _throneInstallation != null) _thronePreferences = _thronePreferences with { Profile = -1, Group = -1 };
                }
                _throneInstallation?.Endpoint?.Dispose();
                _throneInstallation = found;
                _throneApi = found.Endpoint == null ? null : new ThroneApi(found.Endpoint);
                _throneStatus = null;
                MenuLayout.ThroneDefaultVisible = found.Capable;
                // Automatic visibility survives reorders and later installs;
                // an explicit toggle in the editor always wins over detection.
                var detectedMenu = _menuLayout.DetectThrone(found.Capable);
                if (!App.SmokeTest && !detectedMenu.Entries.SequenceEqual(_menuLayout.Entries)) SaveMenuLayout(detectedMenu);
                _throneMessage = found.Error ?? "";
            }
            if (_throneApi != null)
            {
                _throneStatus = ThroneStatus.Parse(await _throneApi.CallAsync("GET", "/v1/status", cancel: _throneLifetime.Token));
                if (_throneReadError || !_throneStatus.Transitioning && _throneMessage == "Throne ещё переключается")
                { _throneMessage = ""; _throneReadError = false; }
                bool followActive = ShouldFollowThroneActive;
                bool due = _catalogValid && Environment.TickCount64 - _catalogAt >= 60_000
                    && (_fallbackOptions.Enabled || _view is View.Throne or View.ThroneGroups or View.ThroneServers or View.ThroneFallback or View.ThroneFallbackChoices);
                bool reload = !_throneTesting && (discover || due || followActive && !_throneProfiles.Any(p => p.Id == _throneStatus.ProfileId));
                if (reload)
                {
                    try { await LoadThroneCatalogAsync(_throneApi, _throneLifetime.Token); }
                    catch (Exception ex) when (!_throneClosed)
                    {
                        _catalogValid = false; _catalogAt = 0;
                        _throneMessage = ThroneError(ex); _throneReadError = true;
                        return;
                    }
                }
                if (_pendingThroneProfile is { } expected && !_throneStatus.Transitioning)
                {
                    _pendingThroneProfile = null;
                    if (_throneStatus.Running && _throneStatus.ProfileId == expected)
                    {
                        followActive = true;
                        var chosen = _throneProfiles.FirstOrDefault(p => p.Id == expected);
                        if (chosen != null) SaveThrone(_thronePreferences with { Profile = expected, Group = chosen.Group });
                    }
                    else { followActive = _throneStatus.Running; _throneMessage = "Сервер не переключился"; }
                }
                ReconcileThroneSelection(followActive, reload);
                if (reload && !followActive) RefreshVisibleThroneRows();
            }
        }
        catch (OperationCanceledException) when (_throneClosed) { }
        catch (Exception ex)
        {
            _throneStatus = null; _throneReadError = true;
            _throneConnectionRefused = ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused };
            _throneMessage = ThroneError(ex);
        }
        finally
        {
            _thronePolledAt = Environment.TickCount64; _throneLoading = false; _throneGate.Release();
            if (!_throneClosed)
            {
                SyncThrone();
                if (discover && _view == View.ThroneFallbackChoices) FillFallbackChoices();
                if (discover && _view == View.ThroneServers && _catalogValid && !_throneReadError)
                    _ = LoadThroneGroupAsync(_thronePreferences.Group);
            }
        }
    }

    bool ShouldFollowThroneActive => _throneStatus is { Running: true, ProfileId: >= 0 }
        && (!_throneObservedRunning || _throneObservedProfile != _throneStatus.ProfileId);

    void ReconcileThroneSelection(bool followActive, bool normalize)
    {
        if (_throneStatus == null) return;
        if (followActive)
        {
            var active = _throneProfiles.FirstOrDefault(p => p.Id == _throneStatus.ProfileId);
            _thronePreferences = _thronePreferences with { Profile = _throneStatus.ProfileId, Group = active?.Group ?? _thronePreferences.Group };
        }
        else if (normalize) NormalizeThroneSelection();
        _throneObservedRunning = _throneStatus.Running;
        if (_throneStatus.Running) _throneObservedProfile = _throneStatus.ProfileId;
        if (followActive) RefreshVisibleThroneRows();
    }

    void RefreshVisibleThroneRows()
    {
        if (_view == View.ThroneGroups) FillThroneGroups();
        if (_view == View.ThroneServers)
        {
            FillThroneServers();
            if (!_throneLoading) _ = LoadThroneGroupAsync(_thronePreferences.Group);
        }
        if (_view == View.ThroneFallbackChoices) FillFallbackChoices();
    }

    void NormalizeThroneSelection()
    {
        var profile = _throneProfiles.FirstOrDefault(p => p.Id == _thronePreferences.Profile);
        int group = _thronePreferences.Group;
        if (!_throneGroups.Any(g => g.Id == group)) group = _throneProfiles.FirstOrDefault(p => p.Id == _throneStatus?.ProfileId)?.Group ?? _throneGroups.FirstOrDefault()?.Id ?? -1;
        if (profile?.Group != group)
            profile = _throneProfiles.FirstOrDefault(p => p.Group == group && p.Id == (_throneStatus?.ProfileId >= 0 ? _throneStatus.ProfileId : _throneStatus?.LastProfileId))
                ?? _throneProfiles.FirstOrDefault(p => p.Group == group);
        // Discovery defaults are in-memory until a deliberate user choice.
        _thronePreferences = _thronePreferences with { Group = group, Profile = profile?.Id ?? -1 };
    }

    bool SaveThrone(ThronePreferences preferences)
    {
        if (!_saveThronePreferences(preferences)) { _throneMessage = "Не удалось сохранить выбор"; SyncThrone(); return false; }
        _thronePreferences = preferences; return true;
    }
    static string ThroneError(Exception error) => error switch
    {
        ThroneApiException or InvalidDataException or TimeoutException => error.Message,
        SocketException or EndOfStreamException => "Нет связи с Throne. Запусти его и проверь API",
        OperationCanceledException => "Действие отменено",
        _ => "Не удалось связаться с Throne. Обнови подключение"
    };

    void SyncThrone()
    {
        if (_throneClosed) return;
        bool connected = _throneApi != null && _throneStatus != null;
        bool capable = _throneInstallation?.Capable == true;
        bool running = _throneStatus?.Running == true;
        bool changing = _throneBusy || _throneStatus?.Transitioning == true;
        bool discoveryFinished = _throneInstallation != null || _throneReadError;
        bool recovery = discoveryFinished && !connected && !_throneLoading;
        bool executableMissing = string.IsNullOrWhiteSpace(_throneInstallation?.Executable);
        bool configurationProblem = capable && (_throneInstallation!.DataDirectory == null
            || _throneInstallation.Error != null || _throneInstallation.Enabled && _throneReadError);
        ThroneControls.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        ThroneSetup.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        ThroneSetupTitle.Text = _throneLoading ? "Подключаюсь…" : !capable ? "Нужна новая версия Throne" : "Подключи API Throne";
        ThroneSetupText.Text = !capable ? "Управление доступно в версии с API. Скачаем актуальный установщик, включая бета-версии."
            : "В Throne: Настройки → Настройки интеграции → Throne API → Включить. Затем нажми обновление сверху.";
        ThroneUpdate.Visibility = !capable ? Visibility.Visible : Visibility.Collapsed;
        // A disabled API is normal setup, not a failed executable lookup. Keep
        // manual recovery out of the normal screen and reveal only the relevant
        // picker after discovery/connection has actually failed.
        ThroneBrowse.Visibility = recovery && executableMissing ? Visibility.Visible : Visibility.Collapsed;
        ThroneDataFolder.Visibility = recovery && !executableMissing && configurationProblem ? Visibility.Visible : Visibility.Collapsed;
        ThroneUpdate.IsEnabled = !_throneLoading;
        ThroneUpdate.Content = _throneDownloading ? "Отменить загрузку" : "Обновить Throne";
        ThroneRefresh.IsEnabled = !_throneBusy && !_throneLoading && !_throneTesting;
        ThroneDataFolder.IsEnabled = ThroneBrowse.IsEnabled = !_throneBusy && !_throneLoading && !_throneTesting;
        ThroneOpen.Visibility = !connected && _throneInstallation?.Executable != null ? Visibility.Visible : Visibility.Collapsed;
        ThroneState.Text = _throneBusy ? "Переключаю…" : _throneStatus?.State switch { "running" => "Включён", "idle" => "Выключен", "connecting" => "Подключаю…", "stopping" => "Отключаю…", _ => "Нет связи" };
        ThroneState.Foreground = running ? _green : _dim;
        var activeLabel = CountryFlags.Parse(running ? _throneStatus!.ProfileName : "");
        ThroneActive.Text = activeLabel.Label;
        ThroneActiveFlag.Code = activeLabel.Code;
        ThroneActiveRow.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        ThroneActive.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        ThroneAction.IsEnabled = connected && !changing && !_throneLoading && (!_throneTesting || running) && (running || _thronePreferences.Profile >= 0 || _throneStatus?.LastProfileId >= 0);
        ThronePlay.Visibility = !running && !changing ? Visibility.Visible : Visibility.Collapsed;
        ThronePause.Visibility = running && !changing ? Visibility.Visible : Visibility.Collapsed;
        ThroneBusyIcon.Visibility = changing ? Visibility.Visible : Visibility.Collapsed;
        string action = running ? "Выключить Throne" : "Включить Throne";
        ThroneAction.ToolTip = action; AutomationProperties.SetName(ThroneAction, action);
        ThroneGroupText.Text = _throneGroups.FirstOrDefault(g => g.Id == _thronePreferences.Group)?.Name ?? "Нет групп";
        string? selectedName = running && _thronePreferences.Profile == _throneStatus!.ProfileId && _throneStatus.ProfileName.Length > 0
            ? _throneStatus.ProfileName : _throneProfiles.FirstOrDefault(p => p.Id == _thronePreferences.Profile)?.Name;
        var serverLabel = CountryFlags.Parse(selectedName ?? "Нет серверов");
        ThroneServerText.Text = serverLabel.Label;
        ThroneServerFlag.Code = serverLabel.Code;
        ThroneServerButton.IsEnabled = connected && !changing && !_throneLoading && !_throneReadError;
        ThroneGroupButton.IsEnabled = ThroneServerButton.IsEnabled && !_throneTesting;
        ThroneCancelPing.Visibility = _throneTesting ? Visibility.Visible : Visibility.Collapsed;
        ThronePing.Content = _throneTesting ? "Остановить тест" : "Проверить пинг";
        ThronePing.IsEnabled = _throneTesting || ThroneServerButton.IsEnabled && _throneProfiles.Any(p => p.Group == _thronePreferences.Group && p.Type != "autoselector");
        ThroneSort.Content = _thronePreferences.SortByLatency ? "По пингу ↑" : "По порядку";
        ThroneServerRows.IsEnabled = ThroneGroupRows.IsEnabled = ThroneGroupButton.IsEnabled;
        if (_view == View.ThroneServers) SyncServerNote();
        if (_view == View.ThroneGroups) SyncGroupNote();
        ThroneNote.Text = _throneMessage;
        ThroneNote.Visibility = _throneMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Keep the downloaded file, not its obsolete call to action. API may be
        // disabled in a compatible install; that calls for setup, not reinstall.
        ThroneInstallOffer.Visibility = _throneInstallerFile != null && !capable && !connected ? Visibility.Visible : Visibility.Collapsed;
        ThroneRunInstaller.IsEnabled = !_throneInstalling;
        ThroneHomeRow.Visibility = capable || connected ? Visibility.Visible : Visibility.Collapsed;
        ThroneFallbackRow.Visibility = capable || connected ? Visibility.Visible : Visibility.Collapsed;
        SyncThroneFallback();
        ThroneHomeSwitch.Set(_thronePreferences.ShowOnHome, false);
        SyncHomeThrone();
        ThroneContent.Measure(new Size(340, double.PositiveInfinity));
        ThroneView.Height = Math.Clamp(ThroneContent.DesiredSize.Height, 220, 480);
        if (_view == View.Throne) UpdateTargets();
        SyncNetworkConflict();
    }

    async void ThroneAction_Click(object sender, RoutedEventArgs e)
    {
        if (!ThroneAction.IsEnabled || _throneBusy || _throneApi == null) return;
        bool start = _throneStatus?.Running != true;
        await StopThronePingAsync();
        await PauseThroneFallbackAsync();
        if (_throneClosed || _throneStatus == null || _throneStatus.Running == start) return;
        if (start) await StartNetworkAsync(NetworkApp.Throne);
        else if (_networkStart == null) await ChangeThroneAsync(false, _thronePreferences.Profile);
    }
    async Task<bool> ChangeThroneAsync(bool start, int profile)
    {
        CancelThroneFallback();
        if (_throneBusy || _throneTesting || _throneApi == null) return false;
        _throneBusy = true; _throneMessage = ""; SyncThrone();
        await _throneGate.WaitAsync();
        try
        {
            object body = start ? profile >= 0 ? new { profile, wait = false } : new { select = "last", wait = false } : new { wait = false };
            var result = await _throneApi.CallAsync(start ? "PUT" : "DELETE", "/v1/connection", body, cancel: _throneLifetime.Token);
            _throneStatus = ThroneStatus.Parse(result); // 202 is a transition, never fabricated success
            _thronePolledAt = Environment.TickCount64;
            if (_throneStatus.Transitioning && _networkStart != NetworkApp.Zapret)
            {
                _transitionDeadline = Environment.TickCount64 + 12_000;
                _quickStatus.Start(TimeSpan.FromMilliseconds(200));
            }
            if (!start) _pendingThroneProfile = null;
            return true;
        }
        catch (OperationCanceledException) when (_throneClosed) { return false; }
        catch (Exception ex) { _throneMessage = ThroneError(ex); return false; }
        finally { _throneBusy = false; _throneGate.Release(); if (!_throneClosed) { SyncThrone(); RearmThroneCollapse(); } }
    }

    async void ThroneGroups_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(Panel.ThroneGroups); FillThroneGroups(); await OpenThroneAsync();
    }
    async void ThroneServers_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(Panel.ThroneServers);
        if (ThroneServerFilter.Text.Length != 0) ThroneServerFilter.Clear(); else FillThroneServers();
        await OpenThroneAsync();
        if (_view == View.ThroneServers) await LoadThroneGroupAsync(_thronePreferences.Group);
    }
    Button ThroneChoice(string title, string detail, bool selected, int id, Action choose, bool server = false)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); grid.ColumnDefinitions.Add(new() { Width = new GridLength(82) });
        var label = server ? CountryFlags.Parse(title) : new CountryFlags.LabelInfo(null, title);
        var text = new TextBlock { Text = label.Label, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new(label.Code == null ? 0 : 30, 0, 8, 0) };
        grid.Children.Add(text);
        if (label.Code != null) grid.Children.Add(new CountryFlag { Code = label.Code, Width = 20, Height = 14, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center });
        var tail = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        tail.Children.Add(new TextBlock { Text = detail, Foreground = _dim, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        if (selected) tail.Children.Add(new Icon { Kind = Glyph.Check, Width = 12, Height = 12, Fill = Brushes.White, Margin = new(8, 0, 0, 0) });
        Grid.SetColumn(tail, 1); grid.Children.Add(tail);
        var button = new Button { Style = (Style)FindResource("MenuEditButton"), Height = 46, Content = grid, Tag = id };
        AutomationProperties.SetName(button, title + (selected ? ", выбран" : "")); button.Click += (_, _) => choose(); return button;
    }
    void FillThroneGroups()
    {
        if (_throneClosed) return;
        var groups = _throneGroups;
        ThroneGroupRows.Bind(ThroneGroupsScroll, groups.Length, i =>
        {
            var group = groups[i];
            return ThroneChoice(group.Name, group.Count.ToString(), group.Id == _thronePreferences.Group, group.Id, () =>
            {
                if (!ReferenceEquals(groups, _throneGroups) || !ThroneGroupButton.IsEnabled) return;
                int profile = _throneProfiles.FirstOrDefault(p => p.Group == group.Id && p.Id == _throneStatus?.ProfileId)?.Id
                    ?? _throneProfiles.FirstOrDefault(p => p.Group == group.Id)?.Id ?? -1;
                if (SaveThrone(_thronePreferences with { Group = group.Id, Profile = profile })) ShowPanel(Panel.Throne);
                SyncThrone();
            });
        });
        SyncGroupNote();
    }

    void SyncGroupNote()
    {
        ThroneGroupsEmpty.Text = _throneReadError ? _throneMessage : "Добавь подписку или серверы в Throne";
        ThroneGroupsEmpty.Visibility = _throneReadError || _throneGroups.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ThroneGroupsView.Height = Math.Clamp(68 + _throneGroups.Length * 46 + (_throneReadError ? 36 : 0), 164, 430);
        if (_view == View.ThroneGroups) UpdateTargets();
    }

    void FillThroneServers()
    {
        if (_throneClosed || ThroneServerRows == null) return;
        string filter = ThroneServerFilter.Text.Trim();
        int group = _thronePreferences.Group;
        bool reset = group != _serverGroup || filter != _lastFilter;
        _serverGroup = group; _lastFilter = filter;
        var profiles = ThroneData.Sorted(_throneProfiles.Where(p => p.Group == group && (filter.Length == 0 ||
            p.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase))), _thronePreferences.SortByLatency);
        _serverCount = profiles.Length;
        int selected = _throneStatus?.Running == true ? _throneStatus.ProfileId : _thronePreferences.Profile;
        ThroneServerRows.Bind(ThroneServersScroll, profiles.Length, i =>
        {
            var profile = profiles[i];
            return ThroneChoice(profile.Name, ThroneData.LatencyText(profile.Latency), profile.Id == selected,
                profile.Id, () => ChooseThroneServer(profile), server: true);
        }, reset);
        SyncServerNote();
    }

    async void ChooseThroneServer(ThroneProfile profile)
    {
        if (_networkStart != null || _throneBusy || _throneLoading || _throneTesting || _throneReadError ||
            _throneStatus == null || _throneStatus.Transitioning || !_throneProfiles.Contains(profile)) return;
        if (_throneStatus.Running && _throneStatus.ProfileId != profile.Id)
        {
            if (!await StartNetworkAsync(NetworkApp.Throne, profile.Id, replaceRunning: true))
            { FillThroneServers(); return; }
            if (_throneStatus?.Transitioning == true) _pendingThroneProfile = profile.Id;
            else if (_throneStatus?.Running != true || _throneStatus.ProfileId != profile.Id)
            { _throneMessage = "Сервер не переключился"; SyncThrone(); return; }
        }
        if (_pendingThroneProfile != null || SaveThrone(_thronePreferences with { Profile = profile.Id, Group = profile.Group }))
        {
            if (_panel == Panel.ThroneServers) ShowPanel(Panel.Throne);
        }
        SyncThrone();
    }

    void SyncServerNote()
    {
        ThroneServerNote.Text = _throneTesting ? "Проверяю задержку через серверы…" :
            _throneMessage.Length != 0 ? _throneMessage : _serverCount == 0 ? "Серверы не найдены" : "";
        ThroneServersView.Height = Math.Clamp(146 + _serverCount * 46 + (ThroneServerNote.Text.Length > 0 ? 32 : 0), 238, 466);
        if (_view == View.ThroneServers) UpdateTargets();
    }

    void ThroneServerFilter_TextChanged(object sender, TextChangedEventArgs e) => FillThroneServers();
    void ThroneSearch_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsActive) _throneTypedAfter = Native.ForegroundWindow;
        Activate(); ThroneServerFilter.Focus();
    }
    void ThroneSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (ThroneServerFilter.Text.Length > 0) ThroneServerFilter.Clear();
        else ShowPanel(Panel.Throne);
        e.Handled = true;
    }
    void EndThroneTyping()
    {
        if (IsActive && _throneTypedAfter != IntPtr.Zero && _throneTypedAfter != _hwnd) Native.BringForward(_throneTypedAfter);
        _throneTypedAfter = IntPtr.Zero;
    }
    void ThroneSort_Click(object sender, RoutedEventArgs e)
    {
        SaveThrone(_thronePreferences with { SortByLatency = !_thronePreferences.SortByLatency }); SyncThrone(); FillThroneServers();
    }

    async Task StopThronePingAsync()
    {
        _pingCancel?.Cancel();
        if (_pingTask != null) await _pingTask;
    }

    async void ThronePing_Click(object sender, RoutedEventArgs e)
    {
        if (_throneTesting) { await StopThronePingAsync(); return; }
        if (_throneApi == null || _throneBusy || _throneLoading || _throneClosed || !ThronePing.IsEnabled || _networkStart != null) return;
        _throneTesting = true;
        await (_pingTask = PingGroupAsync(_throneApi, _thronePreferences.Group));
    }

    async Task PingGroupAsync(IThroneApi api, int group)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_throneLifetime.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        deadline.CancelAfter(_pingLimit);
        _pingCancel = cancel;
        _throneMessage = "";
        SyncThrone();
        int? owned = null;
        bool done = false;
        try
        {
            await PauseThroneFallbackAsync();
            deadline.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(api, _throneApi) || _throneLoading || _throneBusy) return;
            // Keep the accepted job id even when the user cancels during POST.
            var job = await api.CallAsync("POST", "/v1/tests", new { kind = "latency", group, wait = false }, cancel: _throneLifetime.Token);
            int id = job.GetProperty("id").GetInt32();
            if (id < 0) throw new InvalidDataException("Проверка не запущена");
            owned = id;
            while (job.GetProperty("state").GetString() == "running")
            {
                await Task.Delay(500, deadline.Token);
                job = await api.CallAsync("GET", $"/v1/tests/{id}", cancel: deadline.Token);
                if (job.GetProperty("id").GetInt32() != id) { owned = null; throw new InvalidDataException("Проверка изменилась"); }
            }
            owned = null;
            done = job.GetProperty("state").GetString() == "done";
            if (done && ReferenceEquals(api, _throneApi))
            {
                var details = await ThroneData.ReadProfiles(api, deadline.Token, group: group);
                deadline.Token.ThrowIfCancellationRequested();
                _throneProfiles = MergeDetails(_throneProfiles, details.Where(p => p.Group == group).ToArray());
                _detailsAt[group] = Environment.TickCount64;
                SaveThrone(_thronePreferences with { SortByLatency = true });
            }
        }
        catch (OperationCanceledException) { if (!cancel.IsCancellationRequested) _throneMessage = "Время проверки истекло"; }
        catch (Exception ex) { _throneMessage = ThroneError(ex); }
        finally
        {
            if (owned != null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await api.CallAsync("DELETE", $"/v1/tests/{owned}", cancel: cleanup.Token); } catch { }
            }
            _pingCancel = null;
            _throneTesting = false;
            if (!_throneClosed)
            {
                SyncThrone();
                if (done) RefreshVisibleThroneRows();
                RearmThroneCollapse();
            }
        }
    }

    async void ThroneBrowse_Click(object sender, RoutedEventArgs e)
    {
        _pickingFiles = true;
        try
        {
            var picker = new OpenFileDialog { Title = "Выбери Throne.exe", Filter = "Throne|Throne.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) == true && SaveThrone(_thronePreferences with { Executable = picker.FileName, DataDirectory = null })) await RefreshThroneAsync(true);
        }
        finally { _pickingFiles = false; }
    }
    async void ThroneDataFolder_Click(object sender, RoutedEventArgs e)
    {
        _pickingFiles = true;
        try
        {
            var picker = new OpenFolderDialog { Title = "Папка Throne, содержащая config\\throne.db", Multiselect = false };
            if (picker.ShowDialog(this) != true) return;
            string path = picker.FolderName;
            if (File.Exists(Path.Combine(path, "throne.db"))) path = Path.GetDirectoryName(path)!;
            if (!File.Exists(Path.Combine(path, "config", "throne.db"))) { _throneMessage = "В этой папке нет config\\throne.db"; SyncThrone(); return; }
            if (SaveThrone(_thronePreferences with { DataDirectory = path })) await RefreshThroneAsync(true);
        }
        finally { _pickingFiles = false; }
    }
    void ThroneOpen_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_throneInstallation?.Executable is { } path && File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)! });
        }
        catch { _throneMessage = "Не удалось открыть Throne"; SyncThrone(); }
    }
    async void ThroneUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_throneDownloading) { _throneDownloadCancel?.Cancel(); return; }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_throneLifetime.Token);
        _throneDownloadCancel = cancellation;
        _throneDownloading = true; _throneMessage = "Ищу актуальную версию…"; SyncThrone();
        try
        {
            var release = await _throneInstaller.LatestAsync(cancellation.Token);
            _throneMessage = "Скачиваю " + release.Version; SyncThrone();
            _throneInstallerFile = await _throneInstaller.DownloadAsync(release, ThroneInstaller.Downloads(), new Progress<int>(p =>
            {
                if (!_throneClosed && _throneDownloading) { _throneMessage = $"Скачиваю {release.Version} — {p}%"; SyncThrone(); }
            }), cancellation.Token);
            _throneMessage = "";
        }
        catch (OperationCanceledException) when (_throneClosed) { }
        catch (OperationCanceledException) { _throneMessage = cancellation.IsCancellationRequested ? "Загрузка отменена" : "Throne: время загрузки истекло"; }
        catch (Exception ex) { _throneMessage = ex is InvalidDataException ? ex.Message : "Не удалось скачать Throne. Попробуй ещё раз"; }
        finally { _throneDownloading = false; _throneDownloadCancel = null; if (!_throneClosed) { SyncThrone(); RearmThroneCollapse(); } }
    }
    async void ThroneRunInstaller_Click(object sender, RoutedEventArgs e) => await RunThroneInstallerAsync();

    async Task RunThroneInstallerAsync()
    {
        if (_throneInstallerFile is not { } file || _throneInstalling || _throneClosed
            || _throneInstallation?.Capable == true || _throneStatus != null && _throneApi != null) return;
        _throneInstalling = true; _throneMessage = ""; SyncThrone();
        try
        {
            if (!await ThroneInstaller.VerifyAsync(file, _throneLifetime.Token)) { _throneMessage = "Установщик изменился. Скачай его снова"; _throneInstallerFile = null; return; }
            _throneLifetime.Token.ThrowIfCancellationRequested();
            if (_throneInstallation?.Capable == true || _throneStatus != null && _throneApi != null) return;
            await _runThroneInstaller(new ProcessStartInfo(file.Path)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(file.Path)!
            }, _throneLifetime.Token);
            // Exiting the installer is not proof of success. Rediscover the
            // actual executable/API; cancelled or failed installs keep the offer.
            if (_throneRefreshTask is { IsCompleted: false } pending) await pending;
            await RefreshThroneAsync(true);
        }
        catch (OperationCanceledException) when (_throneClosed) { }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { _throneMessage = "Запуск отменён"; }
        catch { _throneMessage = "Установщик не запущен"; }
        finally { _throneInstalling = false; if (!_throneClosed) SyncThrone(); }
    }
}
