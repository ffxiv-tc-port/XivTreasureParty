using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dalamud.Game;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;

namespace XivTreasureParty.Game;

/// <summary>
/// 接收端訊息解析 hook：把聊天訊息中 "🚩地圖名 ( X.X , Y.Y )" 形式的純文字
/// 改寫為 <see cref="PreMapLinkPayload"/>（AutoTranslateText chunk），讓座標
/// 變成可點擊地圖連結。
///
/// 為什麼必須 hook 接收端而不是發送端：
///   ProcessChatBoxEntry 對輸入 SeString 有 whitelist，自製 AutoTranslateText
///   chunk 會被靜默剝掉。但訊息「接收 / 解析」這條 path 對這類 chunk 無限制，
///   所以在 incoming message 改寫即可達到效果。
///
/// 演算法 port 自 DailyRoutines AutoConvertMapLink (KirisameVanilla / Asvel)。
/// </summary>
public sealed unsafe class MapLinkAutoConverter : IDisposable
{
    // c：呼叫端傳 0/1；原生函式把它整個 qword 往下轉交，所以維持指標寬度。
    private delegate nint MessageParseDelegate(nint a, nint b, nint c);

    // 呼叫點：第一個 E8 是 hook 對象（回傳 Utf8String*），緊接著把回傳值當來源傳給第二個 E8（Utf8String 複製建構子）。
    private const string ParseCallSiteSig = "E8 ?? ?? ?? ?? 48 8B D0 48 8D 4D D0 E8 ?? ?? ?? ?? 49 8B 07";
    private const int SecondCallOffset = 12;
    private const string Utf8StringCopyCtorShape = "48 89 5C 24 ?? 57 48 83 EC 20 48 8D 41 22 66 C7 41 20 01 01";

    // 超過就不轉換（聊天訊息遠小於此）；也擋住 BufUsed 被讀成垃圾時的大配置。
    private const long MaxMessageBytes = 0x10000;

    private readonly Hook<MessageParseDelegate>? _hook;

    /// <summary>hook 已建立；false＝特徵碼找不到或形狀核對不符，收到的座標文字不會轉成地圖連結。</summary>
    public bool IsAvailable => _hook != null;

    // 規格：必須有  (FFXIV 內建的旗標 PUA 字符) 開頭，
    // 例如 "🚩太陽神草原 ( 32.6  , 28.3 )"。注意座標前後都有空格、 , 前是雙空格。
    private static readonly Regex MapLinkRegex = new(
        @"(?<map>.+?)(?<instance>[-])? \( (?<x>\d{1,2}\.\d)  , (?<y>\d{1,2}\.\d) \)",
        RegexOptions.Compiled);

    /// <summary>地圖名 (繁中) → (territoryId, mapId) lazy cache。</summary>
    private static readonly Lazy<Dictionary<string, (uint TerritoryId, uint MapId)>> ZoneByName = new(() =>
    {
        var dict = new Dictionary<string, (uint, uint)>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
            if (sheet == null) return dict;
            foreach (var zone in sheet)
            {
                try
                {
                    var name = zone.PlaceName.Value.Name.ExtractText();
                    if (string.IsNullOrEmpty(name)) continue;
                    dict.TryAdd(name, (zone.RowId, zone.Map.RowId));
                }
                catch { /* 個別 row 失敗略過 */ }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[MapLinkAutoConverter] 建立 zone 索引失敗: {ex.Message}");
        }
        return dict;
    });

    public MapLinkAutoConverter(IGameInteropProvider interop, ISigScanner scanner)
    {
        try
        {
            if (!TryResolveTarget(scanner, out var target, out var reason))
            {
                Plugin.Log.Warning($"[MapLinkAutoConverter] {reason}：收到的座標文字轉地圖連結功能停用（遊戲改版後需要更新）");
                return;
            }
            _hook = interop.HookFromAddress<MessageParseDelegate>(target, ParseMessageDetour);
            _hook.Enable();
            Plugin.Log.Info("[MapLinkAutoConverter] 已啟用接收端地圖連結轉換");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning($"[MapLinkAutoConverter] 初始化失敗: {ex.Message}");
        }
    }

    // 命中錯的函式時 detour 會把任意回傳值當 Utf8String* 解參（攔不到），所以 hook 前先核對呼叫點形狀。
    private static bool TryResolveTarget(ISigScanner scanner, out nint target, out string reason)
    {
        target = 0;
        var sites = scanner.ScanAllText(ParseCallSiteSig);
        if (sites.Length != 1)
        {
            reason = $"特徵碼命中 {sites.Length} 處（應為 1）";
            return false;
        }
        if (!CodeShape.TryCallTarget(scanner, sites[0], out var parse) ||
            !CodeShape.TryCallTarget(scanner, sites[0] + SecondCallOffset, out var copyCtor))
        {
            reason = "呼叫點的呼叫目標不在程式碼區段內";
            return false;
        }
        if (!CodeShape.MatchesAt(scanner, copyCtor, Utf8StringCopyCtorShape))
        {
            reason = "呼叫點形狀核對不符（回傳值的去處不是 Utf8String 複製建構子）";
            return false;
        }
        target = parse;
        reason = string.Empty;
        return true;
    }

    public void Dispose()
    {
        try { _hook?.Disable(); } catch { }
        try { _hook?.Dispose(); } catch { }
    }

    private nint ParseMessageDetour(nint a, nint b, nint c)
    {
        var ret = _hook!.OriginalDisposeSafe(a, b, c);
        if (!Plugin.Config.EnableMapLinkConversion) return ret;

        if (ret == 0) return ret;
        try
        {
            var str = (Utf8String*)ret;
            var pMessage = (nint)str->StringPtr.Value;
            if (pMessage == IntPtr.Zero) return ret;

            // 只在 BufUsed 範圍內找結尾 0，不沿指標一路掃。
            var used = str->BufUsed;
            if (used <= 0 || used > str->BufSize || used > MaxMessageBytes) return ret;
            var length = new ReadOnlySpan<byte>((byte*)pMessage, (int)used).IndexOf((byte)0);
            if (length < 0) length = (int)used;
            if (length == 0) return ret;

            var raw = new byte[length];
            Marshal.Copy(pMessage, raw, 0, length);

            var parsed = SeString.Parse(raw);

            // 已有 [C9][04] 地圖連結 chunk，把同訊息中重複的純文字 "(map)( X , Y )" 吃掉
            // (我們送出端為了「chunk 被吞」的保險會雙塞文字 + chunk；對方有插件時要去重)
            var hasMapChunk = false;
            foreach (var p in parsed.Payloads)
            {
                if (p is AutoTranslatePayload at)
                {
                    var enc = at.Encode();
                    if (enc.Length >= 5 && enc[3] == 0xC9 && enc[4] == 0x04) { hasMapChunk = true; break; }
                }
            }
            if (hasMapChunk)
            {
                var dedupChanged = false;
                foreach (var p in parsed.Payloads)
                {
                    if (p is TextPayload tp && !string.IsNullOrEmpty(tp.Text))
                    {
                        var newText = MapLinkRegex.Replace(tp.Text, "");
                        if (newText != tp.Text)
                        {
                            tp.Text = newText;
                            dedupChanged = true;
                        }
                    }
                }
                if (dedupChanged)
                {
                    var newMessage = parsed.Encode();
                    var capacity = str->BufSize;
                    if (newMessage.Length + 1 <= capacity)
                        WriteBackInPlace(str, pMessage, newMessage);
                }
                return ret;
            }

            for (var i = 0; i < parsed.Payloads.Count; i++)
            {
                if (parsed.Payloads[i] is not TextPayload tp) continue;
                if (string.IsNullOrEmpty(tp.Text)) continue;
                var match = MapLinkRegex.Match(tp.Text);
                if (!match.Success) continue;

                var mapName = match.Groups["map"].Value;
                if (!ZoneByName.Value.TryGetValue(mapName, out var ids)) continue;

                var territoryId = ids.TerritoryId;
                var mapId = ids.MapId;

                var mapSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Map>();
                if (mapSheet == null) return ret;
                var map = mapSheet.GetRow(mapId);

                if (!float.TryParse(match.Groups["x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                    !float.TryParse(match.Groups["y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                    continue;

                var rawX = PreMapLinkPayload.GenerateRawPosition(x, map.OffsetX, map.SizeFactor);
                var rawY = PreMapLinkPayload.GenerateRawPosition(y, map.OffsetY, map.SizeFactor);

                // 多副本標記 (~ 對應副本 1~9)
                if (match.Groups["instance"].Value.Length > 0)
                    mapId |= ((uint)match.Groups["instance"].Value[0] - 0xE0B0u) << 16;

                var newPayloads = new List<Payload>();
                if (match.Index > 0)
                    newPayloads.Add(new TextPayload(tp.Text[..match.Index]));
                newPayloads.Add(new PreMapLinkPayload(territoryId, mapId, rawX, rawY));
                if (match.Index + match.Length < tp.Text.Length)
                    newPayloads.Add(new TextPayload(tp.Text[(match.Index + match.Length)..]));

                parsed.Payloads.RemoveAt(i);
                parsed.Payloads.InsertRange(i, newPayloads);

                var newMessage = parsed.Encode();
                var capacity = str->BufSize;
                if (newMessage.Length + 1 > capacity)
                {
                    Plugin.Log.Debug($"[MapLinkAutoConverter] 訊息容量 {capacity} 不足以容納 {newMessage.Length + 1} bytes");
                    return ret;
                }
                WriteBackInPlace(str, pMessage, newMessage);
                break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Debug($"[MapLinkAutoConverter] 例外 (略過): {ex.Message}");
        }

        return ret;
    }

    // 呼叫端已確認 newMessage.Length + 1 <= BufSize；就地寫入、不重配置緩衝區。
    // 欄位照原生 SetString：0x18 是 UTF-8 字元數快取、0x20（CS 名 IsEmpty）是「快取有效」旗標，
    // SetString 只清旗標讓下次取字元數重算，不直接寫 0x18。
    private static void WriteBackInPlace(Utf8String* str, nint pMessage, byte[] newMessage)
    {
        Marshal.Copy(newMessage, 0, pMessage, newMessage.Length);
        Marshal.WriteByte(pMessage, newMessage.Length, 0x00);
        str->BufUsed = newMessage.Length + 1;
        str->IsEmpty = false;
    }
}
