using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicIsland;

sealed record ThroneFallbackOptions(bool Enabled = false, int[]? Groups = null, int[]? Profiles = null, int Interval = 3, string? Source = null, Dictionary<int, string>? Identities = null)
{
    [JsonIgnore] public int[] GroupIds => Groups ?? [];
    [JsonIgnore] public int[] ProfileIds => Profiles ?? [];
    public static bool Eligible(ThroneProfile p) => p.Type is not ("autoselector" or "direct" or "block" or "dns");
    public bool Matches(ThroneProfile p) => Identities == null || !Identities.TryGetValue(p.Id, out var saved) || saved == p.Identity;

    // Retain missing entries. Rebind only to one unambiguous exact match within the same group.
    public ThroneFallbackOptions Remember(ThroneProfile[] profiles, bool allowRebind = true)
    {
        if (ProfileIds.Length == 0) return this with { Identities = null };
        var byId = profiles.Where(Eligible).DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        var known = byId.Values.Where(p => p.Identity != null).ToLookup(p => p.Identity!);
        var keys = new Dictionary<int, string>();
        var ids = new HashSet<int>(ProfileIds);
        var next = new List<int>();
        foreach (int previous in ProfileIds)
        {
            int id = previous;
            string? identity = Identities?.GetValueOrDefault(id) ?? byId.GetValueOrDefault(id)?.Identity;
            if (identity != null)
            {
                if (allowRebind && !byId.ContainsKey(id) && known[identity].Take(2).Count() == 1)
                {
                    int replacement = known[identity].First().Id;
                    // A manual re-selection may already have saved the new ID.
                    if (ids.Add(replacement)) id = replacement;
                    else if (Matches(byId[replacement])) continue;
                }
                keys[id] = identity;
            }
            next.Add(id);
        }
        return this with { Profiles = next.ToArray(), Identities = keys.Count == 0 ? null : keys };
    }
    public int[] Resolve(ThroneGroup[] groups, ThroneProfile[] profiles)
    {
        var known = groups.Select(g => g.Id).ToHashSet();
        var groupOrder = GroupIds.Distinct().Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);
        var profileOrder = ProfileIds.Distinct().Select((id, i) => (id, i)).ToDictionary(p => p.id, p => p.i);
        return profiles.Where(p => known.Contains(p.Group) && Eligible(p) && (groupOrder.ContainsKey(p.Group) || profileOrder.ContainsKey(p.Id) && Matches(p)))
            .OrderBy(p => profileOrder.GetValueOrDefault(p.Id, int.MaxValue))
            .ThenBy(p => groupOrder.GetValueOrDefault(p.Group, int.MaxValue))
            .Select(p => p.Id).Distinct().ToArray();
    }
    public ThroneFallbackOptions SetGroup(int id, bool selected, ThroneProfile[] profiles)
    {
        var members = profiles.Where(p => p.Group == id).Select(p => p.Id).ToHashSet();
        return this with { Groups = selected ? GroupIds.Append(id).Distinct().ToArray() : GroupIds.Where(g => g != id).ToArray(),
            Profiles = ProfileIds.Where(p => !members.Contains(p)).ToArray() };
    }
    public ThroneFallbackOptions SetProfile(int id, bool selected, ThroneProfile[] profiles)
    {
        var p = profiles.First(x => x.Id == id);
        var chosen = ProfileIds.AsEnumerable();
        if (GroupIds.Contains(p.Group)) chosen = chosen.Concat(profiles.Where(x => x.Group == p.Group && Eligible(x)).Select(x => x.Id));
        return this with { Groups = GroupIds.Where(g => g != p.Group).ToArray(),
            Profiles = (selected ? chosen.Append(id) : chosen.Where(x => x != id)).Distinct().ToArray() };
    }
    public string Serialize() => JsonSerializer.Serialize(this);
    public static ThroneFallbackOptions Parse(string json)
    {
        try
        {
            if (json.Length > 262_144) return new();
            var value = JsonSerializer.Deserialize<ThroneFallbackOptions>(json);
            if (value == null || value.GroupIds.Length > 256 || value.ProfileIds.Length > 4096 || value.Source?.Length > 1024
                || value.Identities is { } keys && (keys.Count > 4096 || keys.Any(k => k.Key < 0 || k.Value?.Length != 32))
                || value.GroupIds.Concat(value.ProfileIds).Any(i => i < 0)) return new();
            return value with { Groups = value.GroupIds.Distinct().ToArray(), Profiles = value.ProfileIds.Distinct().ToArray(),
                Interval = value.Interval is 3 or 5 or 10 or 15 ? value.Interval : 3 };
        }
        catch (JsonException) { return new(); }
    }
}

enum ThroneProbeState { Unknown, Failed, Working }
sealed record ThroneFallbackResult(string Message, int? SwitchedTo = null);

// Every probe is a targeted native URL job, never an ICMP/TCP-only check or
// an HTTP request that could accidentally follow a DIRECT routing rule.
sealed class ThroneFallbackService
{
    readonly Func<long> _now;
    readonly Func<TimeSpan, CancellationToken, Task> _delay;
    IThroneApi? _cachedApi;
    ThroneGroup[] _groups = [];
    ThroneProfile[] _profiles = [];
    long _metadataAt = -60_000, _settleUntil, _retryAt, _warmAt;
    int _observed = -1, _cursor;
    readonly Dictionary<int, long> _healthy = [];
    readonly Dictionary<int, long> _failedUntil = [];
    readonly HashSet<int> _attempted = [];
    readonly HashSet<int> _recentFailure = [];
    public Func<(ThroneGroup[] Groups, ThroneProfile[] Profiles)>? Catalog { get; set; }
    public bool MoreCandidates { get; private set; }
    public TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(12);
    public ThroneFallbackService(Func<long>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    { _now = now ?? (() => Environment.TickCount64); _delay = delay ?? Task.Delay; }
    public void Reset() { _cachedApi = null; _observed = -1; _retryAt = _settleUntil = 0; _healthy.Clear(); _failedUntil.Clear(); _recentFailure.Clear(); _attempted.Clear(); _cursor = 0; MoreCandidates = false; }

    public async Task<ThroneFallbackResult> CheckAsync(IThroneApi api, ThroneFallbackOptions options,
        Func<int, int, CancellationToken, Task<bool>> switchServer, CancellationToken cancel)
    {
        MoreCandidates = false;
        if (!options.Enabled) return new("Выключено");
        var status = ThroneStatus.Parse(await api.CallAsync("GET", "/v1/status", cancel: cancel));
        if (!status.Running) { _observed = -1; return new(status.State == "idle" ? "VPN выключен" : "Ожидаю подключение"); }
        if (Catalog != null) (_groups, _profiles) = Catalog();
        else if (!ReferenceEquals(api, _cachedApi) || _now() - _metadataAt >= 30_000)
        {
            _groups = ThroneData.Groups(await api.CallAsync("GET", "/v1/groups", cancel: cancel));
            _profiles = ThroneData.Profiles(await api.CallAsync("GET", "/v1/profiles", cancel: cancel));
            _metadataAt = _now(); _cachedApi = api;
        }
        int active = status.ProfileId;
        if (_observed != active) { _attempted.Clear(); _observed = active; _settleUntil = _now() + 3000; _retryAt = 0; }
        int[] allowed = options.Resolve(_groups, _profiles);
        if (!allowed.Contains(status.ProfileId)) return new("Текущий сервер не выбран для автопереключения");
        if (allowed.Length < 2) return new("Выбери хотя бы два сервера");
        if (_now() < _settleUntil) return new("Ожидаю готовность соединения");
        if (_now() < _retryAt) return new("Рабочий резерв не найден. Повторю проверку");

        var first = await ProbeAsync(api, [active], cancel);
        if (!await StillActive(api, active, cancel)) return new("Подключение изменено вручную");
        if (first[active] == ThroneProbeState.Unknown) return new("Проверка пока недоступна");
        if (first[active] == ThroneProbeState.Working)
        {
            _attempted.Clear();
            _healthy[active] = _now();
            // Warm one permitted reserve occasionally, not every subscription.
            if (_now() >= _warmAt)
            {
                _warmAt = _now() + 30_000;
                int[] reserves = allowed.Where(p => p != active).ToArray();
                int candidate = reserves[_cursor++ % reserves.Length];
                var warm = await ProbeAsync(api, [candidate], cancel);
                if (warm[candidate] == ThroneProbeState.Working) _healthy[candidate] = _now(); else _healthy.Remove(candidate);
                if (!await StillActive(api, active, cancel)) return new("Подключение изменено вручную");
            }
            return new("Соединение работает");
        }
        var others = allowed.Where(p => p != active && (!_failedUntil.TryGetValue(p, out long until) || _now() >= until)).ToArray();
        if (others.Length == 0) return new("Ожидаю повторную проверку резервов");
        _attempted.IntersectWith(others);
        if (_attempted.Count == others.Length) _attempted.Clear();
        int start = _cursor % others.Length;
        var knownWorking = _profiles.Where(p => p.Latency > 0 && !_recentFailure.Contains(p.Id)).Select(p => p.Id).ToHashSet();
        int[] candidates = others.Skip(start).Concat(others.Take(start)).Where(id => !_attempted.Contains(id))
            .OrderByDescending(p => _healthy.TryGetValue(p, out long at) && _now() - at < 120_000)
            .ThenByDescending(p => knownWorking.Contains(p)).Take(4).ToArray();
        // Confirm the failure and test reserves in the same native job.
        var results = await ProbeAsync(api, [active, .. candidates], cancel);
        if (!await StillActive(api, active, cancel)) return new("Подключение изменено вручную");
        if (results[active] != ThroneProbeState.Failed)
        {
            if (results[active] == ThroneProbeState.Working) _attempted.Clear();
            return new(results[active] == ThroneProbeState.Working ? "Соединение восстановилось" : "Проверка пока недоступна");
        }
        _healthy.Remove(active);
        _failedUntil[active] = _now() + 30_000;
        _cursor = (start + candidates.Length) % others.Length;
        _attempted.UnionWith(candidates);
        foreach (int candidate in candidates)
        {
            if (results[candidate] != ThroneProbeState.Working) { _healthy.Remove(candidate); continue; }
            _healthy[candidate] = _now();
            cancel.ThrowIfCancellationRequested();
            if (await switchServer(active, candidate, cancel))
            {
                _attempted.Clear();
                _observed = candidate; _settleUntil = _now() + 3000;
                return new("Переключено на рабочий сервер", candidate);
            }
            return new("Переключение не подтверждено");
        }
        if (_attempted.Count < others.Length)
        {
            MoreCandidates = true;
            return new("Проверяю следующие резервы…");
        }
        _attempted.Clear();
        _retryAt = _now() + 20_000;
        return new("Рабочий резерв не найден. Повторю проверку");
    }

    static async Task<bool> StillActive(IThroneApi api, int expected, CancellationToken cancel)
    {
        var s = ThroneStatus.Parse(await api.CallAsync("GET", "/v1/status", cancel: cancel));
        return s.Running && s.ProfileId == expected;
    }

    internal async Task<Dictionary<int, ThroneProbeState>> ProbeAsync(IThroneApi api, int[] ids, CancellationToken cancel)
    {
        var result = ids.ToDictionary(i => i, _ => ThroneProbeState.Unknown);
        int? owned = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(ProbeTimeout);
        bool complete = false;
        try
        {
            var job = await api.CallAsync("POST", "/v1/tests", new { kind = "latency", profiles = ids, wait = false }, cancel: timeout.Token);
            owned = job.GetProperty("id").GetInt32();
            if (owned < 0) { owned = null; return result; }
            job = await api.CallAsync("GET", $"/v1/tests/{owned}", cancel: timeout.Token);
            if (job.GetProperty("id").GetInt32() != owned) { owned = null; return result; }
            while (job.GetProperty("state").GetString() == "running")
            {
                await _delay(TimeSpan.FromMilliseconds(200), timeout.Token);
                job = await api.CallAsync("GET", $"/v1/tests/{owned}", cancel: timeout.Token);
                if (job.GetProperty("id").GetInt32() != owned) { owned = null; return result; }
            }
            complete = true;
            if (job.GetProperty("state").GetString() != "done" || !job.TryGetProperty("results", out var rows)) return result;
            if (!job.TryGetProperty("profile_ids", out var selected) || !selected.EnumerateArray().Select(p => p.GetInt32()).Order().SequenceEqual(ids.Order())) return result;
            var seen = new HashSet<int>();
            foreach (var row in rows.EnumerateArray())
            {
                int id = row.GetProperty("id").GetInt32();
                if (!result.ContainsKey(id) || !seen.Add(id)) return ids.ToDictionary(i => i, _ => ThroneProbeState.Unknown);
                int ms = row.GetProperty("latency_ms").GetInt32();
                // Job results are live profile rows, not an immutable snapshot.
                if (job.TryGetProperty("started_at", out var start) && start.GetInt64() > 0 &&
                    (!row.TryGetProperty("latency_at", out var at) || at.GetInt64() < start.GetInt64())) continue;
                result[id] = ms > 0 ? ThroneProbeState.Working : ms is -1 or -4 ? ThroneProbeState.Failed : ThroneProbeState.Unknown;
            }
            cancel.ThrowIfCancellationRequested();
            foreach (var (id, state) in result)
                if (state == ThroneProbeState.Failed) _recentFailure.Add(id); else if (state == ThroneProbeState.Working) _recentFailure.Remove(id);
            return result;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return result; }
        catch (ThroneApiException ex) when (ex.Code == "busy") { return result; }
        finally
        {
            // Only our job can be cancelled. Never stop an external manual test.
            if (owned != null && !complete)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await api.CallAsync("DELETE", $"/v1/tests/{owned}", cancel: cleanup.Token); } catch { }
            }
        }
    }
}
