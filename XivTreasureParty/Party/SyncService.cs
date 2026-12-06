using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using XivTreasureParty.Firebase;
using XivTreasureParty.Party.Models;

namespace XivTreasureParty.Party;

/// <summary>
/// 對應網頁版 sync-service.js — 監聽隊伍的 members / treasures / meta。
/// Firebase 後端預設走 WebSocket（和網頁版同一套協定，1 條連線）；用不了就退回 SSE。
/// 預設只開一個訂閱整個 <c>parties/{code}</c>，依事件 path 分給三個處理器；
/// 伺服器不准讀整個隊伍節點時，自動改回三個各訂一個子節點（舊作法，網頁版也是分三個監聽）。
/// </summary>
/// <remarks>
/// 執行緒契約：<see cref="Members"/>／<see cref="Treasures"/> 是「發佈後結構不再改」的快照，
/// 任何執行緒都可以無鎖直接讀；寫入端一律在 <c>_writeLock</c> 內複製副本、改完再整體換引用。
/// 訂閱欄位只在 <c>_subLock</c> 內改；鎖的順序固定是 Plugin 的 StartGate → <c>_subLock</c>。
/// </remarks>
public sealed class SyncService
{
    private static readonly string[] ChildNodes = { "members", "treasures", "meta" };

    private readonly FirebaseStreamClient _stream;
    private readonly FirebaseRealtimeClient? _realtime;
    private readonly Func<bool> _preferSingleStream;
    private readonly Func<bool> _preferRealtime;

    private readonly object _subLock = new();
    private volatile ISyncSubscription? _partySub;
    private volatile ISyncSubscription? _membersSub;
    private volatile ISyncSubscription? _treasuresSub;
    private volatile ISyncSubscription? _metaSub;

    /// <summary>目前這一輪的訂閱走 WebSocket；退回 SSE 後為 false。只在 <c>_subLock</c> 內改。</summary>
    private volatile bool _usingRealtime;

    /// <summary>「已連上，連線方式是…」那行上次記的是哪一輪哪一種（每輪每種只記一次）。</summary>
    private string? _connectLogKey;

    /// <summary>WebSocket 退回 SSE 的原因（同一種整個插件生命期只記一次）。</summary>
    private readonly ConcurrentDictionary<string, byte> _loggedFallbacks = new();

    /// <summary>每次 Start／Stop 加一；退回三條的回呼對不上目前世代就作廢（那條訂閱早就被換掉了）。</summary>
    private int _generation;

    /// <summary>單條被拒過的資料庫網址：同一個伺服器之後直接開三條，不再每次先被拒一次。</summary>
    private readonly HashSet<string> _singleDeniedDatabases = new(StringComparer.OrdinalIgnoreCase);

    private volatile string? _currentCode;

    private DateTime _lastManualReconnectUtc = DateTime.MinValue;

    // 寫入端：SSE 事件（轉派到 framework 執行緒）、Stop()／Start()（執行緒池）、樂觀本地增刪。
    // 讀取端：每幀的繪製執行緒與 Framework.Update，外加執行緒池上的樂觀路線更新。
    // 讀取端不進這把鎖，所以繪製永遠不會被同步工作阻塞。
    private readonly object _writeLock = new();
    private Dictionary<string, PartyMember> _members = new();
    private Dictionary<string, Treasure> _treasures = new();

    /// <summary>已發佈的成員快照；字典結構發佈後不再改（元素物件的欄位仍會就地更新）。</summary>
    public IReadOnlyDictionary<string, PartyMember> Members => Volatile.Read(ref _members);

    /// <summary>已發佈的藏寶圖快照；同 <see cref="Members"/> 的契約。</summary>
    public IReadOnlyDictionary<string, Treasure> Treasures => Volatile.Read(ref _treasures);

    public PartyMeta? Meta { get; private set; }

    public event Action? TreasuresChanged;

    // 串流事件與本機增刪都照到達順序進這條佇列，在 framework 執行緒依序套用：
    // RunOnFrameworkThread 同一幀內不保序，逐筆轉派會讓較舊的整筆覆寫蓋掉較新的子欄位更新。
    // 每筆帶入列當時的世代，Stop／換隊之後才輪到的舊事件直接丟掉。
    private readonly ConcurrentQueue<(int Generation, Action Work, string Scope)> _applyQueue = new();
    private int _draining;

    /// <param name="stream">SSE 串流用戶端（WebSocket 用不了或沒開時用）。</param>
    /// <param name="preferSingleStream">每次 Start 時讀一次；null＝讀設定 <c>SingleStreamSync</c>。</param>
    /// <param name="realtime">WebSocket 用戶端；null＝只用 SSE。</param>
    /// <param name="preferRealtime">每次 Start 時讀一次；null＝設定 <c>RealtimeSync</c> 且目前後端是 Firebase。</param>
    public SyncService(FirebaseStreamClient stream, Func<bool>? preferSingleStream = null,
                       FirebaseRealtimeClient? realtime = null, Func<bool>? preferRealtime = null)
    {
        _stream = stream;
        _realtime = realtime;
        _preferSingleStream = preferSingleStream ?? (() => Plugin.Config.SingleStreamSync);
        _preferRealtime = preferRealtime ?? (() => Plugin.Config.RealtimeSync && Plugin.Backend.Current.SupportsRealtime);
    }

    /// <summary>重建串流；插件已開始卸載時什麼都不開並回 false。</summary>
    public bool Start(string partyCode) => Plugin.RunIfNotUnloading(() => StartCore(partyCode));

    private void StartCore(string partyCode)
    {
        Stop();
        lock (_subLock)
        {
            _currentCode = partyCode;
            _usingRealtime = _realtime != null && _preferRealtime();
            SubscribeLocked(partyCode, _generation);
        }
    }

    /// <summary>照目前的傳輸方式開一個或三個訂閱。呼叫端持有 <c>_subLock</c>。</summary>
    private void SubscribeLocked(string partyCode, int generation)
    {
        bool single;
        lock (_singleDeniedDatabases)
            single = _preferSingleStream() && !_singleDeniedDatabases.Contains(CurrentDatabaseUrl);

        if (single)
            SubscribeSingle(partyCode, generation);
        else
            SubscribeTriple(partyCode, generation);
    }

    private string CurrentDatabaseUrl => _usingRealtime ? _realtime!.DatabaseUrl : _stream.DatabaseUrl;

    private ISyncSubscription Open(string path, Action<StreamEvent> onEvent, Action<Exception> onError,
                                   string partyCode, int generation, bool single)
    {
        var mode = (_usingRealtime ? "ws" : "sse") + (single ? "1" : "3");
        void OnConnected() => LogConnectedOnce(generation, mode, partyCode);
        return _usingRealtime
            ? _realtime!.Listen(path, onEvent, onError, OnConnected)
            : _stream.Subscribe(path, onEvent, onError, OnConnected);
    }

    private void SubscribeSingle(string partyCode, int generation)
    {
        _partySub = Open(
            $"parties/{partyCode}",
            ev => EnqueueApply(generation, () => ApplyPartyEvent(ev), "party"),
            ex => OnSingleStreamError(ex, partyCode, generation),
            partyCode, generation, single: true);
    }

    private void SubscribeTriple(string partyCode, int generation)
    {
        _membersSub = Open(
            $"parties/{partyCode}/members",
            ev => EnqueueApply(generation, () => ApplyMembers(ev), "members"),
            ex => OnStreamError(ex, partyCode, generation),
            partyCode, generation, single: false);

        _treasuresSub = Open(
            $"parties/{partyCode}/treasures",
            ev => EnqueueApply(generation, () => ApplyTreasures(ev), "treasures"),
            ex => OnStreamError(ex, partyCode, generation),
            partyCode, generation, single: false);

        _metaSub = Open(
            $"parties/{partyCode}/meta",
            ev => EnqueueApply(generation, () => HandleMeta(ev), "meta"),
            ex => OnStreamError(ex, partyCode, generation),
            partyCode, generation, single: false);
    }

    private void OnStreamError(Exception ex, string partyCode, int generation)
    {
        if (ex is RealtimeUnavailableException unavailable)
        {
            FallBackToSse(unavailable, partyCode, generation);
            return;
        }
    }

    /// <summary>WebSocket 用不了：這一輪改走 SSE（之後照 SSE 的規則決定一條或三條）。下次建立／加入隊伍會再試 WebSocket。</summary>
    private void FallBackToSse(RealtimeUnavailableException ex, string partyCode, int generation)
    {
        Plugin.RunIfNotUnloading(() =>
        {
            lock (_subLock)
            {
                if (generation != _generation || !_usingRealtime) return;
                _generation++;
                DisposeSubscriptionsLocked();
                _usingRealtime = false;
                if (_loggedFallbacks.TryAdd(ex.ReasonKey, 0))
                    Plugin.Log.Information($"[Sync] 和網頁版相同的連線方式（WebSocket）用不了：{ex.Message}；改用 SSE 連線（隊伍 {partyCode}，同一種原因只記這一次）");
                SubscribeLocked(partyCode, _generation);
            }
        });
    }

    private void DisposeSubscriptionsLocked()
    {
        _partySub?.Dispose(); _partySub = null;
        _membersSub?.Dispose(); _membersSub = null;
        _treasuresSub?.Dispose(); _treasuresSub = null;
        _metaSub?.Dispose(); _metaSub = null;
    }

    /// <summary>每次加入隊伍、每種連線方式記一行：從實機 log 就看得出實際走哪一種連線方式。</summary>
    private void LogConnectedOnce(int generation, string mode, string partyCode)
    {
        if (generation != Volatile.Read(ref _generation)) return;
        var key = $"{generation}|{mode}";
        if (Interlocked.Exchange(ref _connectLogKey, key) == key) return;
        var text = mode switch
        {
            "ws1" => "WebSocket（和網頁版相同；1 條連線，整個隊伍 1 個監聽）",
            "ws3" => "WebSocket（和網頁版相同；1 條連線，成員／藏寶圖／隊伍設定 3 個監聽）",
            "sse1" => "SSE（1 條連線）",
            _ => "SSE（成員／藏寶圖／隊伍設定 3 條連線）",
        };
        Plugin.Log.Information($"[Sync] 隊伍 {partyCode} 已連上，連線方式：{text}");
    }

    /// <summary>
    /// 單條串流的錯誤回呼（在該串流的背景執行緒上）。被拒讀（cancel、任何 401／403）時改開三條；
    /// 其他錯誤（含 402 連線已滿）交給串流自己的退避重連，不切換。
    /// </summary>
    /// <remarks>刻意不只認「Permission denied」字樣：正式伺服器拒讀的回應內容沒有證據，認錯就會整個隊伍永遠連不上；誤退三條只是少省連線。</remarks>
    private void OnSingleStreamError(Exception ex, string partyCode, int generation)
    {
        if (ex is RealtimeUnavailableException unavailable)
        {
            FallBackToSse(unavailable, partyCode, generation);
            return;
        }

        var denied = ex is StreamCancelledException || ex is StreamHttpException { StatusCode: 401 or 403 };
        if (!denied) return;

        Plugin.RunIfNotUnloading(() =>
        {
            lock (_subLock)
            {
                if (generation != _generation || _partySub == null) return;

                lock (_singleDeniedDatabases) _singleDeniedDatabases.Add(CurrentDatabaseUrl);
                _partySub.Dispose();
                _partySub = null;
                Plugin.Log.Information(_usingRealtime
                    ? $"[Sync] 伺服器不准用一個監聽讀整個隊伍（{ex.Message}），同一條 WebSocket 連線改成成員／藏寶圖／隊伍設定三個監聽（隊伍 {partyCode}）"
                    : $"[Sync] 伺服器不准用一條連線讀整個隊伍（{ex.Message}），改回成員／藏寶圖／隊伍設定三條連線（隊伍 {partyCode}）");
                SubscribeTriple(partyCode, generation);
            }
        });
    }

    private void EnqueueApply(int generation, Action work, string scope)
    {
        // 卸載窗內轉派會就地在 SSE 的執行緒上跑，那時改 snapshot 或觸發 UI 回調都不安全。
        if (FrameworkUnloadGuard.ShouldSkip(scope))
            return;

        _applyQueue.Enqueue((generation, work, scope));
        Plugin.Framework.RunOnFrameworkThread(DrainApplyQueue).ContinueWith(t =>
        {
            if (t.Exception != null)
                Plugin.Log.Error(t.Exception, $"[Sync:{scope}] framework task 例外");
        }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>在 framework 執行緒上依入列順序清空佇列；重入（套用中又轉派）時直接返回，由外層接著清。</summary>
    private void DrainApplyQueue()
    {
        while (Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
        {
            try
            {
                while (_applyQueue.TryDequeue(out var item))
                {
                    if (item.Generation != Volatile.Read(ref _generation)) continue;
                    try { item.Work(); }
                    catch (Exception ex) { Plugin.Log.Error(ex, $"[Sync:{item.Scope}] 處理事件時例外"); }
                }
            }
            finally
            {
                Volatile.Write(ref _draining, 0);
            }

            if (_applyQueue.IsEmpty) return;
        }
    }

    /// <summary>離開／切換隊伍。呼叫端多半在執行緒池上（UI 按鈕都包在 Task.Run 裡）。</summary>
    public void Stop()
    {
        lock (_subLock)
        {
            _generation++;
            DisposeSubscriptionsLocked();
            _currentCode = null;
        }

        lock (_writeLock)
        {
            Volatile.Write(ref _members, new Dictionary<string, PartyMember>());
            Volatile.Write(ref _treasures, new Dictionary<string, Treasure>());
        }

        Meta = null;

        // 換成空快照不會自己發事件；不通知的話 Mappy 標記要等下一次定期重推才會消失。
        NotifyTreasuresChanged();
    }

    /// <summary>目前是合併的單條串流（false＝三條或沒有訂閱）。</summary>
    public bool IsSingleStream => _partySub != null;

    /// <summary>目前的訂閱走 WebSocket（false＝SSE 或沒有訂閱）。</summary>
    public bool IsRealtime => _usingRealtime && HasSubscriptions;

    /// <summary>還有任何訂閱存在（含退避中的）。</summary>
    public bool HasSubscriptions => _partySub != null || _membersSub != null || _treasuresSub != null || _metaSub != null;

    /// <summary>
    /// 把目前的串流狀態聚合成一列給 UI 用。在繪製執行緒呼叫；
    /// 每條串流的狀態都是背景執行緒整體指派的不可變快照，讀到的一定是完整的一份。
    /// </summary>
    public SyncConnectionInfo GetConnectionInfo()
    {
        var party = _partySub;
        var subs = party != null
            ? new[] { party }
            : new[] { _membersSub, _treasuresSub, _metaSub };
        var info = new SyncConnectionInfo { Total = 0, Connected = 0, State = StreamConnectionState.Idle };

        var anyStopped = false;
        var anyReconnecting = false;
        var anyConnecting = false;

        foreach (var sub in subs)
        {
            if (sub == null) continue;
            var st = sub.Status;
            info.Total++;

            switch (st.State)
            {
                case StreamConnectionState.Connected: info.Connected++; break;
                case StreamConnectionState.Reconnecting: anyReconnecting = true; break;
                case StreamConnectionState.Connecting: anyConnecting = true; break;
                case StreamConnectionState.Stopped: anyStopped = true; break;
            }

            if (st.FailedAttempts > info.FailedAttempts) info.FailedAttempts = st.FailedAttempts;

            if (st.NextRetryUtc is { } next && (info.NextRetryUtc == null || next < info.NextRetryUtc))
                info.NextRetryUtc = next;

            if (st.LastEventUtc is { } le && (info.LastEventUtc == null || le > info.LastEventUtc))
                info.LastEventUtc = le;

            if (info.LastError == null && st.State != StreamConnectionState.Connected)
            {
                info.LastError = st.LastError;
                info.LastStatusCode = st.LastStatusCode;
            }
        }

        if (info.Total == 0)
            info.State = StreamConnectionState.Idle;
        else if (anyStopped)
            info.State = StreamConnectionState.Stopped;
        else if (anyReconnecting)
            info.State = StreamConnectionState.Reconnecting;
        else if (info.Connected == info.Total)
            info.State = StreamConnectionState.Connected;
        else if (anyConnecting)
            info.State = StreamConnectionState.Connecting;
        else
            info.State = StreamConnectionState.Idle;

        info.Single = party != null;
        info.Realtime = _usingRealtime && info.Total > 0;
        return info;
    }

    /// <summary>
    /// 手動重新連線：每條串流各插隊一次立刻重試（不等退避）。
    /// 訂閱整個不見時（例如重連迴圈曾經停掉、或啟動時沒接上）則重新建立訂閱。
    /// 自帶 3 秒節流，避免使用者連點變成每幀重試。
    /// </summary>
    public bool ReconnectNow()
    {
        var now = DateTime.UtcNow;
        if (now - _lastManualReconnectUtc < TimeSpan.FromSeconds(3)) return false;
        _lastManualReconnectUtc = now;

        var code = _currentCode ?? Plugin.PartyService.CurrentPartyCode;
        if (string.IsNullOrWhiteSpace(code))
        {
            Plugin.Log.Information("[Sync] 手動重新連線：目前不在任何隊伍中，沒有東西可以連。");
            return false;
        }

        ISyncSubscription?[] subs;
        lock (_subLock)
        {
            subs = _partySub != null
                ? new[] { _partySub }
                : new[] { _membersSub, _treasuresSub, _metaSub };
        }

        if (Array.Exists(subs, s => s == null))
        {
            Plugin.Log.Information($"[Sync] 手動重新連線：訂閱不存在，重新建立串流（隊伍 {code}）。");
            return Start(code!);
        }

        Plugin.Log.Information($"[Sync] 手動重新連線：要求 {subs.Length} 條串流立刻重試（隊伍 {code}）。");
        foreach (var sub in subs) sub!.RequestImmediateRetry();
        return true;
    }

    /// <summary>
    /// 單條串流的事件（path 相對於 <c>parties/{code}</c>）改寫成三條子串流各自會收到的形狀，再交給原本的處理器。
    /// 只在 framework 執行緒上執行。
    /// </summary>
    private void ApplyPartyEvent(StreamEvent ev)
    {
        if (ev.Path == "/")
        {
            using var doc = JsonDocument.Parse(ev.DataJson);
            var root = doc.RootElement;

            if (ev.Type == StreamEventType.Put)
            {
                // 整個隊伍節點的快照（或 null＝隊伍被刪）：三個子節點各收一次 put "/"，缺的就是 null。
                foreach (var child in ChildNodes)
                {
                    var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty(child, out var v)
                        ? v.GetRawText()
                        : "null";
                    DispatchChild(child, StreamEventType.Put, "/", data);
                }
                return;
            }

            // 隊伍層的多路徑更新：每個鍵各自拆成對應子節點的 put。
            if (root.ValueKind != JsonValueKind.Object) return;
            foreach (var prop in root.EnumerateObject())
            {
                var (child, rest) = SplitChild(prop.Name);
                DispatchChild(child, StreamEventType.Put, rest, prop.Value.GetRawText());
            }
            return;
        }

        var (c, r) = SplitChild(ev.Path);
        DispatchChild(c, ev.Type, r, ev.DataJson);
    }

    /// <summary>"/treasures/k1/order" → ("treasures", "/k1/order")；"/members" → ("members", "/")。</summary>
    private static (string Child, string Tail) SplitChild(string path)
    {
        var trimmed = path.Trim('/');
        var slash = trimmed.IndexOf('/');
        return slash < 0 ? (trimmed, "/") : (trimmed[..slash], "/" + trimmed[(slash + 1)..]);
    }

    private void DispatchChild(string child, StreamEventType type, string path, string dataJson)
    {
        var ev = new StreamEvent { Type = type, Path = path, DataJson = dataJson };
        try
        {
            switch (child)
            {
                case "members": ApplyMembers(ev); break;
                case "treasures": ApplyTreasures(ev); break;
                case "meta": HandleMeta(ev); break;
                default:
                    Plugin.Log.Debug($"[Sync] 略過隊伍節點下未知的子節點：{child}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"[Sync:{child}] 處理事件時例外");
        }
    }

    /// <summary>
    /// 給 PartyService 在 push 成功後立刻把新藏寶圖補進本地 dict 用，
    /// 避免 SSE 延遲或在 NAT/proxy 後靜默斷線時 UI 看不到剛新增的圖。
    /// SSE 之後若送回同一筆會直接覆寫，不會產生重複。
    /// </summary>
    public void UpsertTreasureLocal(string key, Treasure t)
    {
        // 呼叫端在 await 之後的執行緒池上。
        EnqueueApply(Volatile.Read(ref _generation), () =>
        {
            t.FirebaseKey = key;
            lock (_writeLock)
            {
                var next = new Dictionary<string, Treasure>(_treasures) { [key] = t };
                Volatile.Write(ref _treasures, next);
            }

            // 事件放在鎖外：訂閱端會碰 UI 狀態。
            TreasuresChanged?.Invoke();
        }, "本地新增藏寶圖");
    }

    /// <summary>同上，刪除時也補一個本地刪除（remove 在 SSE 醒來前不會出現）。</summary>
    public void RemoveTreasureLocal(string key)
    {
        EnqueueApply(Volatile.Read(ref _generation), () =>
        {
            bool removed;
            lock (_writeLock)
            {
                var next = new Dictionary<string, Treasure>(_treasures);
                removed = next.Remove(key);
                if (removed) Volatile.Write(ref _treasures, next);
            }

            if (removed)
                TreasuresChanged?.Invoke();
        }, "本地刪除藏寶圖");
    }

    /// <summary>給 PartyService 在批次本機更新 order 後通知 UI 重畫。</summary>
    public void NotifyTreasuresChanged() =>
        EnqueueApply(Volatile.Read(ref _generation), () => TreasuresChanged?.Invoke(), "藏寶圖清單通知");

    /// <summary>成員事件：複製一份→改副本→整體發佈。只在 framework 執行緒上執行。</summary>
    private void ApplyMembers(StreamEvent ev)
    {
        lock (_writeLock)
        {
            var next = new Dictionary<string, PartyMember>(_members);
            ApplyPut(next, ev, ApplyMemberValue);
            Volatile.Write(ref _members, next);
        }
    }

    /// <summary>藏寶圖事件：同 <see cref="ApplyMembers"/>。解析失敗時整份副本丟掉，不會留半套。</summary>
    private void ApplyTreasures(StreamEvent ev)
    {
        lock (_writeLock)
        {
            var next = new Dictionary<string, Treasure>(_treasures);
            ApplyPut(next, ev, ApplyTreasureValue);
            Volatile.Write(ref _treasures, next);
        }

        TreasuresChanged?.Invoke();
    }

    private static void ApplyPut<T>(Dictionary<string, T> target, StreamEvent ev,
                                    Action<Dictionary<string, T>, string, JsonElement> applyValue) where T : class
    {
        var path = ev.Path;
        using var doc = JsonDocument.Parse(ev.DataJson);
        var root = doc.RootElement;

        if (path == "/")
        {
            // PUT 於 "/" = 全量替換（初次訂閱 snapshot 或整路徑覆寫）
            // PATCH 於 "/" = 多路徑部分更新：data 形如 {"key1/field": v1, "key2/field": v2}
            //   或 {"key3": {...}}。不應清空原有 dict。
            if (ev.Type == StreamEventType.Put)
                target.Clear();

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.StartsWith('.')) continue;
                    DispatchKeyedUpdate(target, prop.Name, prop.Value, applyValue);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array && ev.Type == StreamEventType.Put)
            {
                var i = 0;
                foreach (var item in root.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Null)
                        applyValue(target, i.ToString(), item);
                    i++;
                }
            }
        }
        else
        {
            var segments = path.Trim('/').Split('/');
            if (segments.Length == 0) return;
            var id = segments[0];
            if (segments.Length == 1)
            {
                if (root.ValueKind == JsonValueKind.Null)
                    target.Remove(id);
                else
                    applyValue(target, id, root);
            }
            else
            {
                // 子節點更新 (e.g. /key1/order) — 簡化處理：從 DB 已儲存的記錄直接更新該欄位
                if (!target.TryGetValue(id, out _))
                    return;
                // 讓呼叫者遇到子欄位變更時保守地從 Firebase 重讀該記錄；為了低延遲這裡依欄位名 patch
                var fieldPath = string.Join('/', segments[1..]);
                ApplyFieldPatch(target, id, fieldPath, root);
            }
        }
    }

    /// <summary>
    /// 給 path="/" 底下的一個 property：
    ///   "key1" → 整筆覆寫 (或 null 刪除)
    ///   "key1/sub/field" → 單欄位 patch（來自 Firebase multi-path update）
    /// </summary>
    private static void DispatchKeyedUpdate<T>(Dictionary<string, T> target, string keyOrPath, JsonElement value,
                                               Action<Dictionary<string, T>, string, JsonElement> applyValue) where T : class
    {
        var slashIdx = keyOrPath.IndexOf('/');
        if (slashIdx < 0)
        {
            if (value.ValueKind == JsonValueKind.Null)
                target.Remove(keyOrPath);
            else
                applyValue(target, keyOrPath, value);
        }
        else
        {
            var id = keyOrPath[..slashIdx];
            var fieldPath = keyOrPath[(slashIdx + 1)..];
            if (!target.TryGetValue(id, out _)) return;
            ApplyFieldPatch(target, id, fieldPath, value);
        }
    }

    private static void ApplyMemberValue(Dictionary<string, PartyMember> target, string key, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) { target.Remove(key); return; }
        if (value.ValueKind != JsonValueKind.Object)
        {
            Plugin.Log.Debug($"[Sync] Skipping non-object member value at key={key}, kind={value.ValueKind}");
            return;
        }
        try
        {
            var member = JsonSerializer.Deserialize<PartyMember>(value.GetRawText(), FirebaseDatabaseClient.JsonOptions);
            if (member != null) target[key] = member;
        }
        catch (JsonException ex)
        {
            Plugin.Log.Warning($"[Sync] 無法解析成員 {key}: {ex.Message}");
        }
    }

    private static void ApplyTreasureValue(Dictionary<string, Treasure> target, string key, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) { target.Remove(key); return; }
        if (value.ValueKind != JsonValueKind.Object)
        {
            // 例如 Firebase 的 .priority 標記或孤立的非物件鍵，直接略過
            Plugin.Log.Debug($"[Sync] Skipping non-object treasure value at key={key}, kind={value.ValueKind}");
            return;
        }
        try
        {
            var treasure = JsonSerializer.Deserialize<Treasure>(value.GetRawText(), FirebaseDatabaseClient.JsonOptions);
            if (treasure == null) return;
            treasure.FirebaseKey = key;
            target[key] = treasure;
        }
        catch (JsonException ex)
        {
            Plugin.Log.Warning($"[Sync] 無法解析藏寶圖 {key}: {ex.Message} raw={value.GetRawText()}");
        }
    }

    private static void ApplyFieldPatch<T>(Dictionary<string, T> target, string id, string fieldPath, JsonElement value) where T : class
    {
        if (!target.TryGetValue(id, out var item)) return;
        // 針對我們關心的幾個欄位做直接賦值，其餘忽略 (容錯)
        if (item is Treasure t)
        {
            switch (fieldPath)
            {
                case "completed": t.Completed = value.ValueKind == JsonValueKind.True; break;
                case "order": if (value.TryGetInt32(out var o)) t.Order = o; break;
                case "note": t.Note = value.ValueKind == JsonValueKind.Null ? null : value.GetString(); break;
                case "player": t.Player = value.ValueKind == JsonValueKind.Null ? null : value.GetString(); break;
            }
        }
        else if (item is PartyMember m)
        {
            switch (fieldPath)
            {
                case "nickname": m.Nickname = value.GetString() ?? ""; break;
                case "isLeader": m.IsLeader = value.ValueKind == JsonValueKind.True; break;
                case "lastSeen":
                    m.LastSeen = value.ValueKind switch
                    {
                        JsonValueKind.Number => value.GetInt64(),
                        _ => null
                    };
                    break;
            }
        }
    }

    private void HandleMeta(StreamEvent ev)
    {
        using var doc = JsonDocument.Parse(ev.DataJson);
        var root = doc.RootElement;
        var path = ev.Path;

        if (path == "/")
        {
            Meta = root.ValueKind == JsonValueKind.Null
                ? null
                : JsonSerializer.Deserialize<PartyMeta>(root.GetRawText(), FirebaseDatabaseClient.JsonOptions);

            // 隊伍建立時一定寫 meta；整個 meta 變成 null＝隊伍節點已被刪（解散或過期清理）。
            if (Meta == null)
                Plugin.PartyService.MarkSessionLost("隊伍已不存在（已解散或過期）");
        }
        else
        {
            Meta ??= new PartyMeta();
            var field = path.Trim('/');
            switch (field)
            {
                case "expiresAt":
                    if (root.ValueKind == JsonValueKind.Number) Meta.ExpiresAt = root.GetInt64();
                    else if (root.ValueKind == JsonValueKind.Null) Meta.ExpiresAt = null;
                    break;
                case "orderLocked":
                    Meta.OrderLocked = root.ValueKind == JsonValueKind.True;
                    break;
                case "createdBy":
                    Meta.CreatedBy = root.ValueKind == JsonValueKind.Null ? null : root.GetString();
                    break;
            }
        }

        // 同步更新 PartyService 狀態
        Plugin.PartyService.SetExpiresAt(Meta?.ExpiresAt);
        Plugin.PartyService.SetOrderLocked(Meta?.OrderLocked ?? false);
    }
}

/// <summary>串流（一條或三條）聚合後的連線狀態，只給 UI 顯示用。</summary>
public sealed class SyncConnectionInfo
{
    public StreamConnectionState State { get; set; } = StreamConnectionState.Idle;

    /// <summary>各條串流裡最高的連續失敗次數。</summary>
    public int FailedAttempts { get; set; }

    /// <summary>最快的一條下次重試的時刻。</summary>
    public DateTime? NextRetryUtc { get; set; }

    /// <summary>最後一次收到資料的時刻。null＝從來沒收過（畫面上要顯示成「?」而不是 0）。</summary>
    public DateTime? LastEventUtc { get; set; }

    public string? LastError { get; set; }

    /// <summary>最後一次失敗的 HTTP 狀態碼（例如 402）；不是 HTTP 錯誤時為 null。</summary>
    public int? LastStatusCode { get; set; }

    /// <summary>目前是合併的單條串流。</summary>
    public bool Single { get; set; }

    /// <summary>目前走 WebSocket：不論一個或三個監聽都只佔 1 條連線。</summary>
    public bool Realtime { get; set; }

    /// <summary>目前有幾條串流。</summary>
    public int Total { get; set; }

    /// <summary>其中連上的有幾條。</summary>
    public int Connected { get; set; }
}
