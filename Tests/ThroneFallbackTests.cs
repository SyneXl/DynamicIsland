using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DynamicIsland;

static partial class Program
{
    sealed class FallbackApi : IThroneApi
    {
        public int Active = 11, Job, PutCount, Deletes, Probes;
        public string State = "running";
        public bool Busy, NeverFinish, WrongSelection, Transition, RemoveBackup, Stale, FailProfiles;
        public Action<int[]>? AfterProbe;
        public readonly List<int[]> Tested = [];
        public Func<int[], int, int[]> Latencies = (ids, _) => ids.Select(_ => 50).ToArray();
        int[] _ids = [], _latencies = [];
        public static readonly ThroneGroup[] Groups = [new(1, "First subscription", true, 2), new(2, "Second subscription", true, 2), new(3, "Archived", true, 1)];
        public static readonly ThroneProfile[] Profiles = [new(11, 1, "FI Helsinki", 500, "vless", true), new(12, 1, "DE Berlin", 1, "vless", false),
            new(21, 2, "PL Warsaw", 2, "vless", false), new(22, 2, "JP Tokyo", 3, "vless", false), new(23, 2, "Auto", 1, "autoselector", false),
            new(24, 2, "Direct", 1, "direct", false), new(31, 3, "Archived server", 1, "vless", false)];
        public Task<JsonElement> CallAsync(string method, string path, object? body = null, Dictionary<string, string>? query = null, CancellationToken cancel = default)
        {
            cancel.ThrowIfCancellationRequested();
            object value;
            if (path == "/v1/status")
            {
                if (State == "connecting" && Transition) { State = "running"; Transition = false; }
                value = new { state = State, profile = State == "idle" ? null : new { id = Active, name = "FI Test" }, last_profile_id = Active };
            }
            else if (path == "/v1/groups") value = new { groups = Groups.Select(g => new { id = g.Id, name = g.Name, archived = g.Id == 3, subscription = true, profile_count = g.Count }) };
            else if (path == "/v1/profiles" && FailProfiles) throw new IOException("test");
            else if (path == "/v1/profiles") value = new { profiles = Profiles.Where(p => !RemoveBackup || p.Id != 21).Select(p => new { id = p.Id, group = p.Group,
                name = p.Name, latency_ms = p.Latency, type = p.Type, running = p.Id == Active }) };
            else if (path == "/v1/tests" && method == "POST")
            {
                if (Busy) throw new ThroneApiException("busy", 409);
                var b = JsonSerializer.SerializeToElement(body); _ids = b.GetProperty("profiles").EnumerateArray().Select(i => i.GetInt32()).ToArray();
                Check(!b.TryGetProperty("group", out _) && b.GetProperty("kind").GetString() == "latency", "native fallback probes name exact profile ids, never an entire unselected subscription");
                Tested.Add(_ids); _latencies = Latencies(_ids, ++Probes); Job++;
                value = new { id = Job, state = "running", profile_ids = _ids };
            }
            else if (path.StartsWith("/v1/tests/") && method == "DELETE") { Deletes++; value = new { id = Job, state = "cancelled" }; }
            else if (path.StartsWith("/v1/tests/"))
            {
                if (!NeverFinish) AfterProbe?.Invoke(_ids);
                value = new { id = Job, state = NeverFinish ? "running" : "done", profile_ids = WrongSelection ? new[] { 999 } : _ids,
                    started_at = 100, results = _ids.Select((id, i) => new { id, latency_ms = _latencies[i], latency_at = Stale ? 90 : 100 }) };
            }
            else if (path == "/v1/connection" && method == "PUT")
            {
                PutCount++; Active = JsonSerializer.SerializeToElement(body).GetProperty("profile").GetInt32();
                State = "connecting"; Transition = true;
                value = new { state = State, profile = new { id = Active, name = "PL Test" }, last_profile_id = Active };
            }
            else throw new Exception("Unexpected fallback RPC: " + method + " " + path);
            return Task.FromResult(JsonSerializer.SerializeToElement(value));
        }
    }

    static int ThroneFallbackTests(string output)
    {
        try
        {
            Directory.CreateDirectory(output);
            FallbackModelTests(); FallbackWorkerTests().GetAwaiter().GetResult(); FallbackWindowTests(output);
            File.WriteAllText(Path.Combine(output, "result.json"), JsonSerializer.Serialize(new { passed = true, checks = _checks, userVpnChanged = false, userAudioChanged = false }));
            Console.WriteLine($"PASS: {_checks} fallback and mixer-dismissal checks; exit=0"); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    static void FallbackModelTests()
    {
        var groups = FallbackApi.Groups.Where(g => g.Id != 3).ToArray(); var profiles = FallbackApi.Profiles;
        Check(!new ThroneFallbackOptions().Enabled && new ThroneFallbackOptions().Resolve(groups, profiles).Length == 0, "fallback is opt-in and an empty selection never means all servers");
        var selected = new ThroneFallbackOptions(true, [2], [11]);
        var profile = profiles[0] with { Identity = new string('A', 32) };
        var pinned = selected.Remember([profile]);
        Check(pinned.Remember([profile with { Id = 91 }], allowRebind: false).ProfileIds.SequenceEqual([11]), "partial snapshots never remap a missing selection");
        Check((pinned with { Profiles = [11,91] }).Remember([profile with { Id = 91 }]).ProfileIds.SequenceEqual([91]), "manually reselected replacement absorbs the obsolete ID");
        Check(pinned.Remember([profile with { Id = 91 }]).ProfileIds.SequenceEqual([91]), "unique server identity can follow renumbered subscription");
        Check(pinned.Remember([profile with { Id = 91 }, profile with { Id = 92 }]).ProfileIds.SequenceEqual([11]), "ambiguous replacement does not silently select a different server");
        Check(!pinned.Resolve(groups, [profile with { Identity = new string('B', 32) }]).Contains(11), "a reused ID alone does not grant fallback access");
        Check(ThroneFallbackOptions.Parse(pinned.Serialize()).Matches(profile), "endpoint identities survive restart");
        var brief = ThroneData.Profiles(ThroneJson("""{"profiles":[{"id":11,"name":"FI Test","group":1,"type":"vless"}]}"""));
        Check(brief.Length == 1 && brief[0].Latency == 0 && !brief[0].Running, "1.5 fields projection accepts absent latency and running state");
        Check(selected.Resolve(groups, profiles).SequenceEqual([11, 21, 22]), "mixed whitelist includes chosen profiles and whole groups, not other groups, direct exits or autoselectors");
        Check(selected.Resolve(groups, profiles.Append(new(25, 2, "New", 0, "vless", false)).ToArray()).Contains(25), "whole subscription automatically includes new eligible members");
        var partial = selected.SetProfile(21, false, profiles);
        Check(!partial.GroupIds.Contains(2) && partial.Resolve(groups, profiles).SequenceEqual([11, 22]), "unchecking one member converts a whole group into an explicit partial selection");
        Check(partial.SetGroup(2, false, profiles).Resolve(groups, profiles).SequenceEqual([11]), "unchecking a group also clears its individually selected members");
        Check(new ThroneFallbackOptions(true, [3, 999], [31, 999]).Resolve(groups, profiles).Length == 0, "archived groups, removed profiles and unknown ids cannot escape the whitelist");
        Check(ThroneFallbackOptions.Parse(selected.Serialize()).Resolve(groups, profiles).SequenceEqual(selected.Resolve(groups, profiles)), "selection persists without mixing with existing Throne preferences");
        foreach (string input in new[] { "", "{", "null", "{\"Enabled\":true,\"Groups\":[-1]}", new string('x', 65_537) })
            Check(!ThroneFallbackOptions.Parse(input).Enabled, "invalid fallback configuration fails closed");
        Check(ThroneFallbackOptions.Parse("{\"Enabled\":true,\"Interval\":-100,\"Groups\":[1,1]}") is { Interval: 3, GroupIds.Length: 1 }, "interval and duplicate selections are normalized");
    }
    static async Task FallbackWorkerTests()
    {
        long now = 0;
        ThroneFallbackService Service() { var s = new ThroneFallbackService(() => now); Set(s, "_warmAt", long.MaxValue); return s; }
        var options = new ThroneFallbackOptions(true, Profiles: [11, 21]);
        var api = new FallbackApi(); var service = Service(); int switches = 0;
        Task<bool> Switch(int from, int to, CancellationToken token) { switches++; Check(from == 11 && to == 21, "only the confirmed working selected backup is offered to the connection gate"); return Task.FromResult(true); }
        await service.CheckAsync(api, new(), Switch, default);
        Check(api.Probes == 0 && switches == 0, "disabled fallback makes no health or connection requests");
        await service.CheckAsync(api, options, Switch, default); now += 4000;
        await service.CheckAsync(api, options, Switch, default);
        Check(api.Probes == 1 && switches == 0, "a healthy current server stays selected despite other cached pings being lower");
        service.Reset(); now += 4000; api.Probes = 0; api.Tested.Clear();
        api.Latencies = (ids, n) => ids.Select(i => i == 11 ? -1 : 50).ToArray();
        await service.CheckAsync(api, options, Switch, default); now += 4000;
        var result = await service.CheckAsync(api, options, Switch, default);
        Check(result.SwitchedTo == 21 && switches == 1 && api.Probes == 2 && api.Tested[1].SequenceEqual([11, 21]), "two fresh active failures and one fresh successful backup are required for failover");
        Check(api.Tested.All(ids => ids.All(i => i is 11 or 21)), "the full failure path never tests an unselected low-latency server");
        service.Reset(); api.Probes = 0; switches = 0;
        api.Latencies = (ids, n) => ids.Select(_ => n == 1 ? -1 : 30).ToArray();
        await service.CheckAsync(api, options, Switch, default); now += 4000;
        result = await service.CheckAsync(api, options, Switch, default);
        Check(switches == 0 && api.Probes == 2, "a transient failure followed by recovery does not change VPN");
        service.Reset(); api.Probes = 0; api.Latencies = (ids, _) => ids.Select(_ => -1).ToArray();
        await service.CheckAsync(api, options, Switch, default); now += 4000;
        await service.CheckAsync(api, options, Switch, default); int probes = api.Probes;
        await service.CheckAsync(api, options, Switch, default);
        Check(switches == 0 && api.Probes == probes, "total outage enters a bounded retry pause instead of cycling connections endlessly");
        service.Reset(); api.Probes = 0; api.State = "idle";
        await service.CheckAsync(api, options, Switch, default);
        Check(api.Probes == 0 && switches == 0, "a manually stopped VPN is never started by fallback");
        api.State = "running"; api.Active = 12; service.Reset();
        await service.CheckAsync(api, options, Switch, default);
        Check(api.Probes == 0, "a manually selected server outside the allowed set pauses monitoring");
        api.Active = 11; service.Reset(); api.AfterProbe = _ => api.State = "idle";
        await service.CheckAsync(api, options, Switch, default); now += 4000;
        await service.CheckAsync(api, options, Switch, default);
        Check(switches == 0, "a manual stop during an in-flight health check cancels the proposed failover");
        api.AfterProbe = null; api.State = "running";
        var large = Enumerable.Range(11, 6).Select(id => new ThroneProfile(id, 1, "Server", id == 16 ? 0 : 1, "vless", false)).ToArray();
        var queue = Service();
        queue.Catalog = () => (FallbackApi.Groups, large);
        var all = new ThroneFallbackOptions(true, [1]);
        api.Latencies = (ids, _) => ids.Select(i => i == 11 ? -4 : i == 16 ? 45 : -2).ToArray();
        await queue.CheckAsync(api, all, Switch, default); now += 4000;
        var first = await queue.CheckAsync(api, all, Switch, default);
        Check(first.SwitchedTo == null && queue.MoreCandidates, "four unknown backups do not force a 20s wait while candidates remain");
        var next = await queue.CheckAsync(api, all, (_, to, _) => Task.FromResult(to == 16), default);
        Check(next.SwitchedTo == 16, "stalling active profile reaches fifth reserve despite four cached positive pings");
        api.Stale = true;
        Check((await queue.ProbeAsync(api, [16], default))[16] == ThroneProbeState.Unknown, "old successful latency cannot confirm a new job");
        api.Stale = false;
        foreach (int latency in new[] { 0, -2, -3 })
        {
            api.Latencies = (ids, _) => ids.Select(_ => latency).ToArray();
            var measured = await service.ProbeAsync(api, [11], default);
            Check(measured[11] == ThroneProbeState.Unknown, "unknown and TCP-connect-only results cannot prove a working or failed VPN tunnel");
        }
        api.WrongSelection = true;
        Check((await service.ProbeAsync(api, [11], default))[11] == ThroneProbeState.Unknown, "mismatched native job selection is rejected rather than using another job's results");
        api.WrongSelection = false; api.Busy = true; probes = api.Deletes;
        Check((await service.ProbeAsync(api, [11], default))[11] == ThroneProbeState.Unknown && api.Deletes == probes, "an external test's busy response does not trigger a switch or cancel someone else's test");
        api.Busy = false; api.NeverFinish = true; service.ProbeTimeout = TimeSpan.FromMilliseconds(30);
        Check((await service.ProbeAsync(api, [11], default))[11] == ThroneProbeState.Unknown && api.Deletes == probes + 1, "timed-out probes clean up only their own native job and do not manufacture a server failure");
        service.ProbeTimeout = TimeSpan.FromSeconds(2);
        using var cancel = new CancellationTokenSource(30);
        try { await service.ProbeAsync(api, [11], cancel.Token); throw new Exception("Cancellation was ignored"); }
        catch (OperationCanceledException) { Check(api.Deletes == probes + 2, "user cancellation promptly stops the owned job"); }
        api.NeverFinish = false; api.Probes = 0; api.Tested.Clear(); api.Latencies = (ids, _) => ids.Select(_ => 50).ToArray();
        var warmer = new ThroneFallbackService(() => now);
        await warmer.CheckAsync(api, options, Switch, default); now += 4000;
        await warmer.CheckAsync(api, options, Switch, default);
        Check(api.Tested.Count == 2 && api.Tested[1].SequenceEqual([21]), "background reserve warming touches only the selected backup, not the fastest unselected node");
    }
    static void FallbackWindowTests(string output)
    {
        var window = ToolTipWindow(false); var root = (FrameworkElement)window.Content; window.Show(); Pump(100);
        Set(window, "_hovered", true); Set(window, "_cinemaMode", false); Call(window, "SyncCinemaAppearance");
        try
        {
            var api = new FallbackApi(); var saves = new List<ThroneFallbackOptions>();
            Set(window, "_throneInstallation", new ThroneDiscoveryResult("Throne.exe", "fixture", true, true, null, null));
            Set(window, "_catalogValid", true);
            Set(window, "_throneApi", api); Set(window, "_throneGroups", FallbackApi.Groups.Where(g => g.Id != 3).ToArray());
            Set(window, "_throneProfiles", FallbackApi.Profiles); Set(window, "_throneStatus", new ThroneStatus("running", 11, "FI Test", 11));
            Set(window, "_fallbackOptions", new ThroneFallbackOptions());
            Set(window, "_saveFallback", (Func<ThroneFallbackOptions, bool>)(o => { saves.Add(o); return true; }));
            var panel = typeof(MainWindow).GetNestedType("Panel", System.Reflection.BindingFlags.NonPublic)!;
            void Page(string name) { Call(window, "ShowPanel", Enum.Parse(panel, name)); Pump(70); }
            void Capture(string name)
            {
                Pump(750);
                foreach (Spring spring in (Spring[])typeof(MainWindow).GetField("_springs", Private)!.GetValue(window)!) spring.Snap(spring.Target);
                Call(window, "ApplyShape"); foreach (var e in ToolTipVisuals(root).OfType<UIElement>()) { e.CacheMode = null; e.InvalidateVisual(); }
                root.UpdateLayout(); Pump(100); Save(root, Path.Combine(output, name + ".png"));
            }
            Page("ThroneFallback"); Call(window, "SyncThroneFallback"); Capture("fallback-off");
            var fallbackPage = (FrameworkElement)window.FindName("ThroneFallbackView");
            var status = (FrameworkElement)window.FindName("FallbackState");
            Rect statusBounds = status.TransformToAncestor(fallbackPage).TransformBounds(new Rect(0, 0, status.ActualWidth, status.ActualHeight));
            Check(window.FindName("FallbackHint") == null && statusBounds.Bottom <= fallbackPage.ActualHeight
                && fallbackPage.ActualHeight - statusBounds.Bottom <= 24,
                "fallback explanation is removed and the adaptive page leaves no empty footer");
            Call(window, "FallbackToggle_Click", window, new RoutedEventArgs());
            Check(saves.Count == 0, "UI requires two selected servers before enabling fallback");
            Page("ThroneFallbackChoices"); Call(window, "FillFallbackChoices");
            var rows = (StackPanel)window.FindName("FallbackChoiceRows");
            ((Grid)rows.Children[1]).Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(saves.Last().GroupIds.SequenceEqual([2]), "clicking a group selects only that whole subscription"); Capture("fallback-groups");
            Check(((Button)window.FindName("FallbackChoicesBack")).Content is string, "choice-page header is a plain caption, not a TextBlock type name");
            ((Grid)rows.Children[1]).Children.OfType<Button>().Last().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check((int)typeof(MainWindow).GetField("_fallbackGroup", Private)!.GetValue(window)! == 2, "the group arrow opens individual server choices"); Capture("fallback-servers");
            ((Button)rows.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(saves.Last().GroupIds.Length == 0 && saves.Last().ProfileIds.SequenceEqual([22]), "unchecking an included server preserves other members as explicit choices");
            ((Button)rows.Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Page("ThroneFallback"); Call(window, "FallbackToggle_Click", window, new RoutedEventArgs()); Capture("fallback-on");
            Check(saves.Last().Enabled, "the whitelist can be enabled without starting or changing VPN");
            Check(api.PutCount == 0 && api.Probes == 0, "settings and selection pages perform no connection commands or latency jobs");
            Check(((TextBlock)window.FindName("ThroneFallbackValue")).Text == "Пауза", "out-of-list VPN shows a paused indicator");
            var options = saves.Last();
            var old = new ThroneFallbackOptions(true, [2, 999], [11, 900, 901, 902, 903], 5, "fixture");
            Set(window, "_fallbackOptions", old); Call(window, "SyncThroneFallback");
            var prune = (Button)window.FindName("FallbackPrune");
            var staleRow = (Grid)window.FindName("FallbackStaleRow");
            Check(((TextBlock)window.FindName("FallbackStaleText")).Text.EndsWith(": 5") && staleRow.Visibility == Visibility.Visible,
                "five obsolete selections are separate from current server count");
            Capture("fallback-stale");
            int beforePrune = saves.Count;
            Set(window, "_throneReadError", true); Call(window, "SyncThroneFallback");
            Call(window, "FallbackPrune_Click", window, new RoutedEventArgs());
            Check(saves.Count == beforePrune && staleRow.Visibility == Visibility.Collapsed, "unavailable API cannot erase selections");
            Set(window, "_throneReadError", false); Call(window, "SyncThroneFallback");
            api.FailProfiles = true;
            prune.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(saves.Count == beforePrune && prune.IsEnabled, "failed recheck preserves every selection and allows retry");
            api.FailProfiles = false;
            prune.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(saves.Count == beforePrune + 1 && saves.Last().ProfileIds.SequenceEqual([11]) && saves.Last().GroupIds.SequenceEqual([2])
                && saves.Last().Enabled && saves.Last().Interval == 5 && saves.Last().Source == "fixture" && api.PutCount == 0 && api.Probes == 0,
                "one action removes obsolete selections only, retaining the current server and whole groups");
            Check(staleRow.Visibility == Visibility.Collapsed && ((TextBlock)window.FindName("FallbackSelectionText")).Text == "Серверов: 3",
                "cleanup control disappears immediately and correct count survives");
            Capture("fallback-pruned");
            Set(window, "_throneProfiles", FallbackApi.Profiles.Where(p => p.Id != 21).ToArray());
            Set(window, "_fallbackOptions", old with { Profiles = [11,21,900], Groups = [] });
            Call(window, "SyncThroneFallback");
            prune.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(saves.Last().ProfileIds.SequenceEqual([11,21]), "a server restored before pruning is kept");
            Set(window, "_throneProfiles", FallbackApi.Profiles);
            Set(window, "_fallbackOptions", options); Call(window, "SyncThroneFallback");
            Call(window, "FallbackClear_Click", window, new RoutedEventArgs());
            Check(!saves.Last().Enabled && saves.Last().ProfileIds.Length == 0, "clear all also disables monitoring");
            Set(window, "_fallbackOptions", options); Set(window, "_saveFallback", (Func<ThroneFallbackOptions, bool>)(_ => false));
            Call(window, "FallbackInterval_Click", window, new RoutedEventArgs());
            Check(ReferenceEquals(options, typeof(MainWindow).GetField("_fallbackOptions", Private)!.GetValue(window)), "failed persistence keeps the previous effective policy");
            Set(window, "_fallbackOptions", options with { Profiles = [11, 21], Groups = [], Enabled = true });
            int revision = (int)typeof(MainWindow).GetField("_fallbackRevision", Private)!.GetValue(window)!;
            Task<bool> switchTask = (Task<bool>)Call(window, "SwitchFallbackServerAsync", api, 11, 21, revision, CancellationToken.None)!;
            while (!switchTask.IsCompleted) Pump(20);
            Check(switchTask.GetAwaiter().GetResult() && api.PutCount == 1 && api.Active == 21, "UI gate confirms connecting-to-running before reporting a successful selected failover");
            api.Active = 11; api.State = "running"; api.RemoveBackup = true;
            switchTask = (Task<bool>)Call(window, "SwitchFallbackServerAsync", api, 11, 21, revision, CancellationToken.None)!;
            while (!switchTask.IsCompleted) Pump(10);
            Check(!switchTask.GetAwaiter().GetResult() && api.PutCount == 1, "fresh membership check blocks a backup removed by a subscription update");
            api.RemoveBackup = false;
            switchTask = (Task<bool>)Call(window, "SwitchFallbackServerAsync", api, 11, 21, revision - 1, CancellationToken.None)!;
            Check(!switchTask.GetAwaiter().GetResult() && api.PutCount == 1, "a stale policy revision cannot send a late connection command");
            Set(window, "_fallbackOptions", options with { Enabled = true, Source = "different-configuration" });
            Set(window, "_fallbackNextAt", 0L); int before = api.Probes; Call(window, "PollThroneFallback");
            Check(api.Probes == before, "a different Throne configuration cannot reuse old numeric profile selections");
            Set(window, "_fallbackOptions", options with { Enabled = false, Source = "different-configuration" });
            Set(window, "_saveFallback", (Func<ThroneFallbackOptions, bool>)(_ => throw new Exception("A source mismatch must not silently rebind old ids")));
            Call(window, "FallbackToggle_Click", window, new RoutedEventArgs());
            Check(!((ThroneFallbackOptions)typeof(MainWindow).GetField("_fallbackOptions", Private)!.GetValue(window)!).Enabled,
                "toggling fallback cannot silently rebind another configuration's old selections");
            Set(window, "_fallbackOptions", options with { Enabled = true, Profiles = [11, 21], Groups = [], Source = null });
            var service = (ThroneFallbackService)typeof(MainWindow).GetField("_fallbackService", Private)!.GetValue(window)!;
            Set(service, "_observed", 11); Set(service, "_settleUntil", 0L);
            Set(window, "_fallbackNextAt", 0L); api.NeverFinish = true; int deletes = api.Deletes;
            Call(window, "PollThroneFallback");
            var pause = (Task)Call(window, "PauseThroneFallbackAsync")!;
            long deadline = Environment.TickCount64 + 2500;
            while (!pause.IsCompleted && Environment.TickCount64 < deadline) Pump(10);
            Check(pause.IsCompletedSuccessfully && api.Deletes == deletes + 1, "manual actions can cancel the background worker and clean up its owned job without waiting for its network timeout");
            api.NeverFinish = false;
            Set(window, "_fallbackOptions", options with { Source = "other" });
            Call(window, "FallbackChoose_Click", window, new RoutedEventArgs()); Pump(50);
            Check(rows.Children.Count == 0 && !rows.IsEnabled && ((ThroneFallbackOptions)typeof(MainWindow).GetField("_fallbackOptions", Private)!.GetValue(window)!).Source == "other",
                "viewing another data folder never writes or exposes the old whitelist");
            Set(window, "_fallbackOptions", new ThroneFallbackOptions(true, Profiles: [11,21], Source: "fixture"));
            Set(window, "_throneProfiles", FallbackApi.Profiles);
            Set(window, "_fallbackNextAt", 0L); Set(service, "_observed", 11); Set(service, "_settleUntil", 0L);
            Set(window, "_doNotDisturb", false); Page("None");
            api.Latencies = (ids, _) => ids.Select(id=>id == 11 ? -4 : 45).ToArray();
            Call(window, "PollThroneFallback");
            var worker = (Task)typeof(MainWindow).GetField("_fallbackTask", Private)!.GetValue(window)!;
            while (!worker.IsCompleted) Pump(20);
            Check(api.Active == 21 && ((TextBlock)window.FindName("NoticeTitle")).Text == "VPN переключён" &&
                ((CountryFlag)window.FindName("NoticeFlag")).Code == "PL", "a confirmed switch shows the destination flag and a short notice");
            Capture("fallback-notice");
            MixerDismissalTests(window, Page);
        }
        finally { window.Close(); Pump(60); }
    }
    static void MixerDismissalTests(MainWindow window, Action<string> page)
    {
        Set(window, "_mixerReader", (Func<MixerSnapshot?>)(() => new("fixture", "Test output", .5f, false, [])));
        Set(window, "_mixerWriter", (Func<string, string[]?, float?, bool?, bool>)((_, _, _, _) => true));
        page("Mixer"); Call(window, "RefreshMixer"); Pump(100); window.Activate();
        var rows = (StackPanel)window.FindName("MixerRows"); var mute = ToolTipVisuals(rows).OfType<Button>().First();
        mute.Focus(); Set(window, "_hovered", false); Call(window, "ResetMenuRetention");
        Check(((FrameworkElement)window.FindName("MixerView")).IsKeyboardFocusWithin, "baseline reproduction: mixer button retains keyboard focus after interaction");
        Call(window, "Collapse");
        Check(typeof(MainWindow).GetField("_panel", Private)!.GetValue(window)!.ToString() == "None", "retained mixer focus no longer prevents auto-collapse");
        page("Mixer"); var track = ToolTipVisuals(rows).OfType<Button>().Last(); Mouse.Capture(track);
        var collapse = (DelayedAction)typeof(MainWindow).GetField("_collapseTimeout", Private)!.GetValue(window)!;
        collapse.Cancel();
        Set(window, "_hovered", false); Call(window, "ResetMenuRetention"); Call(window, "Collapse");
        Check(typeof(MainWindow).GetField("_panel", Private)!.GetValue(window)!.ToString() == "Mixer", "an actual captured slider is still protected during dragging");
        Mouse.Capture(null); Pump(30);
        var timer = (System.Windows.Threading.DispatcherTimer)typeof(DelayedAction).GetField("_timer", Private)!.GetValue(collapse)!;
        Check(timer.IsEnabled, "releasing a captured slider outside the island rearms the real auto-collapse timer");
        Pump(700);
        Check(typeof(MainWindow).GetField("_panel", Private)!.GetValue(window)!.ToString() == "None", "the real timer dismisses the mixer after release without a Back click");
        page("Mixer"); Call(window, "KeepMixerForKeyboard"); Set(window, "_hovered", false); Call(window, "ResetMenuRetention"); Call(window, "Collapse");
        Check(typeof(MainWindow).GetField("_panel", Private)!.GetValue(window)!.ToString() == "Mixer", "recent keyboard volume input gets a short activity grace period");
        Set(window, "_mixerKeyboardUntil", Environment.TickCount64 - 1); Call(window, "Collapse");
        Check(typeof(MainWindow).GetField("_panel", Private)!.GetValue(window)!.ToString() == "None", "keyboard grace expires instead of pinning mixer indefinitely");
    }
}
