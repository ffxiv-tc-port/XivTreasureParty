using System;
using System.Threading;
using System.Threading.Tasks;
using XivTreasureParty.Firebase;

namespace XivTreasureParty.Party;

/// <summary>
/// 因 Firebase REST 無 onDisconnect，改用心跳 (每 30 秒寫入 lastSeen) 讓其他成員可判斷線上狀態。
/// 成員資料只在使用者按「離開隊伍」時移除；關閉插件只停心跳，不離隊（下次用同一身分回來不佔新名額）。
/// </summary>
public sealed class HeartbeatService
{
    private readonly FirebaseDatabaseClient _db;
    private readonly PartyService _party;
    private readonly FirebaseAuthClient _auth;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    // 連續幾次被伺服器以 401／403／404 拒絕才判定隊伍不能用；502、逾時這類伺服器故障不算。
    private const int RejectionsBeforeLost = 2;

    public HeartbeatService(FirebaseDatabaseClient db, PartyService party, FirebaseAuthClient auth)
    {
        _db = db;
        _party = party;
        _auth = auth;
    }

    /// <summary>重開心跳迴圈；插件已開始卸載時不開並回 false。</summary>
    public bool Start() => Plugin.RunIfNotUnloading(StartCore);

    private void StartCore()
    {
        Stop();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _loop = Task.Run(() => LoopAsync(cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var rejections = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_party.IsInParty)
                {
                    await _party.HeartbeatAsync(ct).ConfigureAwait(false);
                    rejections = 0;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (FirebaseHttpException ex) when (ex.StatusCode is 401 or 403 or 404)
            {
                Plugin.Log.Debug($"Heartbeat 被拒絕: {ex.Message}");
                if (++rejections >= RejectionsBeforeLost)
                {
                    _party.MarkSessionLost("伺服器一直拒絕更新你的成員資料（隊伍可能已不存在，或你已被移出）");
                    return;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Debug($"Heartbeat 失敗 (可忽略): {ex.Message}");
            }

            // 換證失敗改用新的匿名身分後，舊 uid 底下的成員資料再也寫不進去。
            if (_party.IsInParty && _auth.LocalId is { } now && _party.CurrentUserId is { } joined && now != joined)
            {
                _party.MarkSessionLost("登入憑證失效、已換成新的匿名身分，舊身分的成員資料無法再更新；請離開後重新加入");
                return;
            }

            try { await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }
}
