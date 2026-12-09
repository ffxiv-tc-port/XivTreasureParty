using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using TcUiKit;
using XivTreasureParty.Data;
using XivTreasureParty.Game;
using XivTreasureParty.Party.Models;

namespace XivTreasureParty.UI;

public sealed class TreasureListPanel
{
    private string? _editingKey;
    private string _editBuf = "";
    private int _editMode; // 0: none, 1: note, 2: player
    private bool _editJustStarted;
    private string _chatCommandBuf;
    private string _templateBuf;
    private bool _showTemplate;
    private string? _previewKey;
    private string _previewText = string.Empty;
    private volatile StatusLine? _status;

    // 順序互換是「讀兩筆再寫回」，兩筆同時在途會寫出兩邊同值；一次只放一筆，結束（含失敗）才放下一筆。
    private volatile bool _orderInFlight;

    private sealed record StatusLine(string Message, bool IsError, DateTime Until);
    private static System.Numerics.Vector4 ErrorColor => TcUi.ToneColor(TcTone.Error);
    private static System.Numerics.Vector4 HintColor => TcUi.ToneColor(TcTone.Warning);

    // 佔位符清單是常數：第一次畫才組，之後每幀沿用。
    private static string? _placeholderTokens;

    public TreasureListPanel()
    {
        _chatCommandBuf = NormalizeChatCommand(Plugin.Config.TreasureChatCommand);
        _templateBuf = ChatTemplate.Sanitize(Plugin.Config.TreasureChatTemplate);
    }

    private enum Column { Order, Grade, Location, Player, Note, Actions }

    // 每幀重用，不配置。
    private readonly Column[] _columns = new Column[6];

    // 可拖的三欄（地點 / 座標、負責玩家、備註）：量到的寬、對應欄、預設權重，每幀重用。
    private readonly float[] _stretchWidths = new float[3];
    private readonly Column[] _stretchColumns = new Column[3];
    private readonly float[] _stretchDefaults = new float[3];
    private readonly float[] _stretchWeights = new float[3];
    private readonly ColumnResizeWatcher _resizeWatcher = new();

    // 表格 ID 換了 ImGui 才會重新初始化（才會讀我們給的初始欄寬）；載入一次一個 salt，熱重載後不沿用上次留在 ImGui 裡的欄寬。
    private static readonly int TableSalt = Environment.TickCount;
    private int _tableGeneration;
    private int _tableKey = int.MinValue;
    private string _tableId = "##treasures";

    // 「操作」欄寬的快取：按鈕組合或字級變了才重量。
    private (ActionButtons Buttons, float FontSize) _actionsWidthKey = (ActionButtons.None, -1f);
    private float _actionsWidth;

    private const float DefaultWeightLocation = 2f;
    private const float DefaultWeightPlayer = 1.2f;
    private const float DefaultWeightNote = 1.2f;

    public void Draw()
    {
        var cfg = Plugin.Config;
        ImGui.TextUnformatted("藏寶圖清單");
        ImGui.Separator();

        if (cfg.ShowListSettings)
            DrawSendSettings();

        if (!Plugin.MapLinkAutoConverter.IsAvailable)
        {
            ImGui.TextDisabled("收到的座標文字轉地圖連結：停用");
            if (ImGui.IsItemHovered())
                TcUi.Tooltip(MapLinkDisabledReason);
        }

        DrawStatus();

        if (!cfg.ShowRouteBar && !cfg.ShowTreasureTable)
            return;

        if (!Plugin.PartyService.IsInParty)
        {
            ImGui.TextDisabled("加入隊伍後會在此顯示同步的藏寶圖");
            return;
        }

        var treasures = Plugin.SyncService.Treasures.Values
            .OrderBy(t => t.Completed)
            .ThenBy(t => t.Order)
            .ToList();

        if (treasures.Count == 0)
        {
            ImGui.TextDisabled("清單為空，從左側新增藏寶圖");
            return;
        }

        if (cfg.ShowRouteBar)
            DrawRouteControls(treasures);

        if (cfg.ShowTreasureTable)
            DrawTable(cfg, treasures);
    }

    private const string MapLinkDisabledReason = "遊戲改版後特徵碼對不上或核對不符，這項功能先停用（不影響發送）；等插件更新。";

    /// <summary>整欄沒畫時，清單上方那行操作結果（尤其是失敗原因）與停用提示改在視窗上方顯示。</summary>
    internal void AppendHiddenAlerts(List<UiAlert> alerts, bool paneDrawn)
    {
        if (paneDrawn)
            return;
        var status = _status;
        if (status != null && DateTime.UtcNow < status.Until)
            alerts.Add(new UiAlert(status.Message, status.IsError ? ErrorColor : HintColor, null));
        if (!Plugin.MapLinkAutoConverter.IsAvailable)
            alerts.Add(new UiAlert("收到的座標文字轉地圖連結：停用", TcUi.ToneColor(TcTone.Unknown), MapLinkDisabledReason));
    }

    private void DrawTable(Configuration cfg, List<Treasure> treasures)
    {
        var buttons = cfg.ActionButtonMask();
        var n = 0;
        if (cfg.ShowColumnOrder) _columns[n++] = Column.Order;
        if (cfg.ShowColumnGrade) _columns[n++] = Column.Grade;
        _columns[n++] = Column.Location;
        if (cfg.ShowColumnPlayer) _columns[n++] = Column.Player;
        if (cfg.ShowColumnNote) _columns[n++] = Column.Note;
        if (ListLayout.ActionsColumnVisible(cfg.ShowColumnActions, buttons)) _columns[n++] = Column.Actions;

        var fontSize = ImGui.GetFontSize();
        var key = TableKey(n, fontSize);
        if (key != _tableKey)
        {
            _tableKey = key;
            _tableId = $"##treasures-{key:x8}";
        }

        // 欄寬自己存在設定檔（放開滑鼠才存），不進 ImGui 的 ini。
        var tableWidth = ImGui.GetContentRegionAvail().X;
        if (!ImGui.BeginTable(_tableId, n,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp
                | ImGuiTableFlags.Resizable | ImGuiTableFlags.NoSavedSettings
                | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.NoBordersInBodyUntilResize))
            return;

        var m = 0;
        for (var c = 0; c < n; c++)
        {
            switch (_columns[c])
            {
                case Column.Order: ImGui.TableSetupColumn("順序", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, UiScale.Px(40f)); break;
                case Column.Grade: ImGui.TableSetupColumn("等級", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoResize, UiScale.Px(60f)); break;
                case Column.Location: SetupStretch("地點 / 座標", Column.Location, cfg.ColumnWeightLocation, DefaultWeightLocation, ref m); break;
                case Column.Player: SetupStretch("負責玩家", Column.Player, cfg.ColumnWeightPlayer, DefaultWeightPlayer, ref m); break;
                case Column.Note: SetupStretch("備註", Column.Note, cfg.ColumnWeightNote, DefaultWeightNote, ref m); break;
                case Column.Actions: ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, ActionsWidth(buttons, fontSize)); break;
            }
        }
        ImGui.TableHeadersRow();

        var navStatus = TreasureNavigator.GetStatus();
        for (var i = 0; i < treasures.Count; i++)
        {
            ImGui.TableNextRow();
            var si = 0;
            for (var c = 0; c < n; c++)
            {
                ImGui.TableNextColumn();
                if (i == 0 && si < m && _columns[c] == _stretchColumns[si])
                    _stretchWidths[si++] = ImGui.GetContentRegionAvail().X;
                DrawCell(_columns[c], treasures, i, navStatus, buttons);
            }
        }

        ImGui.EndTable();

        // EndTable 之後最後一個項目＝整個表格的外框。
        var inTable = ImGui.IsMouseHoveringRect(ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), false);
        if (_resizeWatcher.Update(_stretchWidths.AsSpan(0, m), key, tableWidth,
                ImGui.IsMouseClicked(ImGuiMouseButton.Left), inTable,
                ImGui.IsMouseDown(ImGuiMouseButton.Left), ImGui.IsMouseReleased(ImGuiMouseButton.Left)))
            SaveColumnWeights(cfg, m);
    }

    private void SetupStretch(string label, Column column, float stored, float fallback, ref int m)
    {
        ImGui.TableSetupColumn(label, ImGuiTableColumnFlags.WidthStretch, ListLayout.InitWeight(stored, fallback));
        _stretchColumns[m] = column;
        _stretchDefaults[m] = fallback;
        _stretchWidths[m] = 0f;
        m++;
    }

    private int TableKey(int n, float fontSize)
    {
        Span<int> cols = stackalloc int[6];
        for (var c = 0; c < n; c++)
            cols[c] = (int)_columns[c];
        return ListLayout.TableKey(TableSalt, _tableGeneration, fontSize, cols[..n]);
    }

    private void SaveColumnWeights(Configuration cfg, int m)
    {
        if (!ListLayout.TryWeightsFromWidths(_stretchWidths.AsSpan(0, m), _stretchDefaults.AsSpan(0, m), _stretchWeights))
            return;
        var sb = new System.Text.StringBuilder("[版面] 清單欄寬放開存檔：");
        for (var i = 0; i < m; i++)
        {
            var w = _stretchWeights[i];
            switch (_stretchColumns[i])
            {
                case Column.Location: cfg.ColumnWeightLocation = w; sb.Append("地點 "); break;
                case Column.Player: cfg.ColumnWeightPlayer = w; sb.Append("負責玩家 "); break;
                case Column.Note: cfg.ColumnWeightNote = w; sb.Append("備註 "); break;
            }
            sb.Append(w.ToString("0.00")).Append(i + 1 < m ? "、" : "");
        }
        cfg.Save();
        Plugin.Log.Information(sb.ToString());
    }

    /// <summary>可拖三欄回到預設權重；換一個表格 ID 讓 ImGui 重新初始化。</summary>
    internal void ResetColumnWidths(Configuration cfg)
    {
        cfg.ResetColumnWeights();
        cfg.Save();
        _tableGeneration++;
        _resizeWatcher.Forget();
        Plugin.Log.Information("[版面] 清單欄寬還原預設");
    }

    /// <summary>全部按鈕都顯示時＝舊版的 320（依字級）；只顯示部分時按按鈕實際寬度等比縮。</summary>
    private float ActionsWidth(ActionButtons buttons, float fontSize)
    {
        if (_actionsWidthKey == (buttons, fontSize))
            return _actionsWidth;
        _actionsWidthKey = (buttons, fontSize);
        _actionsWidth = ListLayout.ActionsColumnWidth(UiScale.Px(320f), ButtonsNaturalWidth(ActionButtons.All), ButtonsNaturalWidth(buttons));
        return _actionsWidth;
    }

    private static float ButtonsNaturalWidth(ActionButtons buttons)
    {
        var style = ImGui.GetStyle();
        float total = 0f;
        var count = 0;
        void Add(string label)
        {
            total += ImGui.CalcTextSize(label).X + style.FramePadding.X * 2f;
            count++;
        }
        if ((buttons & ActionButtons.Complete) != 0) Add("取消");
        if ((buttons & ActionButtons.Move) != 0) { Add("↑"); Add("↓"); }
        if ((buttons & ActionButtons.Map) != 0) Add("地圖");
        if ((buttons & ActionButtons.Navigate) != 0) Add("前往");
        if ((buttons & ActionButtons.Send) != 0) Add("發送");
        if ((buttons & ActionButtons.Delete) != 0) Add("刪除");
        return count == 0 ? 0f : total + style.ItemSpacing.X * (count - 1);
    }

    private void DrawSendSettings()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("發送頻道指令");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiScale.Px(90f));
        var commandCommitted = ImGui.InputText(
            "##treasure-chat-command",
            ref _chatCommandBuf,
            16,
            ImGuiInputTextFlags.EnterReturnsTrue);
        if (commandCommitted || ImGui.IsItemDeactivatedAfterEdit())
            SaveChatCommand();
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("藏寶圖座標的發送頻道，例如 /p（小隊）或 /cwl1（跨界通訊貝 1）");
        ImGui.SameLine();
        if (ImGui.SmallButton(_showTemplate ? "收起訊息格式" : "訊息格式…"))
            _showTemplate = !_showTemplate;
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("自訂按「發送」時送出的訊息內容（例如只送角色和地圖連結）");
        if (_showTemplate)
            DrawTemplateEditor();

        var showOnMappy = Plugin.Config.ShowTreasuresOnMappy;
        if (ImGui.Checkbox("藏寶圖標到 Mappy 地圖", ref showOnMappy))
        {
            Plugin.Config.ShowTreasuresOnMappy = showOnMappy;
            Plugin.Config.Save();
            Plugin.MappyMarkers.MarkDirty();
        }
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("把清單裡尚未完成的藏寶點「全部」畫到 Mappy 的地圖上（不只一個旗標）。\n"
                             + "需要安裝 Mappy；沒裝時這個選項不會有任何作用，原本的『地圖』按鈕照舊。\n"
                             + "標記可以在 Mappy 的設定裡以來源「XivTreasureParty」單獨關掉。");
    }

    private void DrawCell(Column column, List<Treasure> list, int index, TreasureNavigator.NavStatus navStatus, ActionButtons buttons)
    {
        var t = list[index];
        switch (column)
        {
            case Column.Order: DrawOrderCell(t, navStatus); break;
            case Column.Grade: DrawGradeCell(t); break;
            case Column.Location: DrawLocationCell(t); break;
            case Column.Player: DrawPlayerCell(t); break;
            case Column.Note: DrawNoteCell(t); break;
            case Column.Actions: DrawActionsCell(list, index, navStatus, buttons); break;
        }
    }

    private static void DrawOrderCell(Treasure t, TreasureNavigator.NavStatus navStatus)
    {
        var navigatingHere = navStatus.Busy == true && TreasureNavigator.NavigatingKey == t.FirebaseKey;
        ImGui.TextUnformatted(navigatingHere ? "→" + t.Order : t.Order.ToString());
        if (navigatingHere && ImGui.IsItemHovered())
            ImGui.SetTooltip("Lifestream 正在前往這一筆");
    }

    private static void DrawGradeCell(Treasure t)
    {
        var grade = GradeData.GetByItemId(t.GradeItemId);
        if (t.Completed)
            ImGui.TextDisabled(grade?.Grade ?? $"#{t.GradeItemId}");
        else
            ImGui.TextUnformatted(grade?.Grade ?? $"#{t.GradeItemId}");
    }

    private static void DrawLocationCell(Treasure t)
    {
        var line1 = MapData.GetMapName(t.MapId);
        var line2 = $"X: {t.Coords.X:0.0}  Y: {t.Coords.Y:0.0}";
        if (t.Completed)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 1f));
            ImGui.TextUnformatted(line1);
            ImGui.TextUnformatted(line2);
            ImGui.PopStyleColor();
        }
        else
        {
            ImGui.TextUnformatted(line1);
            ImGui.TextUnformatted(line2);
        }
    }

    private void DrawPlayerCell(Treasure t)
    {
        if (_editingKey == t.FirebaseKey && _editMode == 2)
        {
            if (_editJustStarted) { ImGui.SetKeyboardFocusHere(); _editJustStarted = false; }
            ImGui.SetNextItemWidth(-1);
            var committed = ImGui.InputText($"##player-{t.FirebaseKey}", ref _editBuf, 32, ImGuiInputTextFlags.EnterReturnsTrue);
            if (committed || ImGui.IsItemDeactivatedAfterEdit())
                CommitPlayer(t);
            else if (ImGui.IsItemDeactivated())
            {
                _editingKey = null; _editMode = 0; _editBuf = "";
            }
        }
        else
        {
            var label = string.IsNullOrEmpty(t.Player) ? "(未指定)" : t.Player!;
            if (ImGui.Selectable($"{label}##p-{t.FirebaseKey}"))
            {
                _editingKey = t.FirebaseKey;
                _editMode = 2;
                _editBuf = t.Player ?? "";
                _editJustStarted = true;
            }
        }
    }

    private void DrawNoteCell(Treasure t)
    {
        if (_editingKey == t.FirebaseKey && _editMode == 1)
        {
            if (_editJustStarted) { ImGui.SetKeyboardFocusHere(); _editJustStarted = false; }
            ImGui.SetNextItemWidth(-1);
            var committed = ImGui.InputText($"##note-{t.FirebaseKey}", ref _editBuf, 64, ImGuiInputTextFlags.EnterReturnsTrue);
            if (committed || ImGui.IsItemDeactivatedAfterEdit())
                CommitNote(t);
            else if (ImGui.IsItemDeactivated())
            {
                _editingKey = null; _editMode = 0; _editBuf = "";
            }
        }
        else
        {
            var label = string.IsNullOrEmpty(t.Note) ? "(點擊新增)" : t.Note!;
            if (ImGui.Selectable($"{label}##n-{t.FirebaseKey}"))
            {
                _editingKey = t.FirebaseKey;
                _editMode = 1;
                _editBuf = t.Note ?? "";
                _editJustStarted = true;
            }
        }
    }

    private void DrawActionsCell(List<Treasure> list, int index, TreasureNavigator.NavStatus navStatus, ActionButtons buttons)
    {
        var t = list[index];
        var canModifyOrder = Plugin.PartyService.CanModifyOrder();
        var orderBusy = _orderInFlight;
        var first = true;

        if ((buttons & ActionButtons.Complete) != 0)
        {
            NextButton(ref first);
            if (ImGui.SmallButton((t.Completed ? "取消" : "完成") + $"##c-{t.FirebaseKey}"))
            {
                var key = t.FirebaseKey;
                RunTreasureOp(t.Completed ? "取消完成" : "標記完成", () => Plugin.PartyService.ToggleTreasureCompleteAsync(key));
            }
        }

        if ((buttons & ActionButtons.Move) != 0)
        {
            NextButton(ref first);
            var canMoveUp = canModifyOrder && index > 0 && !orderBusy;
            if (!canMoveUp) ImGui.BeginDisabled();
            if (ImGui.SmallButton($"↑##u-{t.FirebaseKey}") && canMoveUp)
                SwapOrder(t.FirebaseKey, list[index - 1].FirebaseKey);
            if (!canMoveUp) ImGui.EndDisabled();
            if (!canMoveUp && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(!canModifyOrder ? "房主已鎖定順序，只有房主能調整" : orderBusy ? "上一次調整順序還在送出中" : "已經是第一筆");

            NextButton(ref first);
            var canMoveDown = canModifyOrder && index < list.Count - 1 && !orderBusy;
            if (!canMoveDown) ImGui.BeginDisabled();
            if (ImGui.SmallButton($"↓##d-{t.FirebaseKey}") && canMoveDown)
                SwapOrder(t.FirebaseKey, list[index + 1].FirebaseKey);
            if (!canMoveDown) ImGui.EndDisabled();
            if (!canMoveDown && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(!canModifyOrder ? "房主已鎖定順序，只有房主能調整" : orderBusy ? "上一次調整順序還在送出中" : "已經是最後一筆");
        }

        if ((buttons & ActionButtons.Map) != 0)
        {
            NextButton(ref first);
            if (ImGui.SmallButton($"地圖##map-{t.FirebaseKey}"))
            {
                TreasureLocator.OpenInGame(t);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("在遊戲內開啟地圖並將旗標設在藏寶點");
        }

        if ((buttons & ActionButtons.Navigate) != 0)
        {
            NextButton(ref first);
            var canNavigate = navStatus.LifestreamAvailable && navStatus.Busy != true && !t.Completed;
            if (!canNavigate) ImGui.BeginDisabled();
            if (ImGui.SmallButton("前往##go-" + t.FirebaseKey))
                TreasureNavigator.TryGoTo(t);
            if (!canNavigate) ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TcUi.Tooltip(NavigateTooltip(navStatus, t));
        }

        if ((buttons & ActionButtons.Send) != 0)
        {
            NextButton(ref first);
            if (ImGui.SmallButton($"發送##send-{t.FirebaseKey}"))
            {
                // 若玩家剛改完指令就直接按發送，先提交目前輸入值，避免這次仍使用舊頻道。
                SaveChatCommand();
                SendTreasureToChat(t);
            }
            if (ImGui.IsItemHovered())
                TcUi.Tooltip($"以 {NormalizeChatCommand(Plugin.Config.TreasureChatCommand)} 發送『地圖 ( X , Y )』，含可點擊的地圖連結");
        }

        if ((buttons & ActionButtons.Delete) != 0)
        {
            NextButton(ref first);
            // 不按 Ctrl 時照常畫（停用樣式會看起來像壞掉），只是點了不刪。
            if (ImGui.SmallButton($"刪除##rm-{t.FirebaseKey}"))
            {
                if (ImGui.GetIO().KeyCtrl)
                    RemoveTreasure(t);
                else
                    ShowStatus("要按住 Ctrl 再點「刪除」才會刪除", isError: false);
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                TcUi.Tooltip("按住 Ctrl 再點才會刪除。\n刪的是整隊共用的清單，隊友那邊也會一起消失。");
        }
    }

    private static void NextButton(ref bool first)
    {
        if (!first)
            ImGui.SameLine();
        first = false;
    }

    private void RemoveTreasure(Treasure t)
    {
        var key = t.FirebaseKey;
        var name = $"{MapData.GetMapName(t.MapId)} ( {t.Coords.X:0.0} , {t.Coords.Y:0.0} )";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try { await Plugin.PartyService.RemoveTreasureAsync(key); }
            catch (Exception ex)
            {
                Plugin.Log.Warning($"[RemoveTreasure] 刪除藏寶圖失敗：{name}：{ex.Message}");
                ShowStatus($"刪除失敗（{name}）：{ex.Message}", isError: true);
            }
        });
    }

    private void SwapOrder(string key1, string key2)
    {
        if (_orderInFlight) return;
        _orderInFlight = true;
        RunTreasureOp("調整順序", () => Plugin.PartyService.SwapTreasureOrderAsync(key1, key2), () => _orderInFlight = false);
    }

    /// <summary>清單上的按鈕操作：在執行緒池跑，失敗時清單上方顯示紅字並記一行 Warning；<paramref name="always"/> 一定會跑。</summary>
    private void RunTreasureOp(string what, Func<System.Threading.Tasks.Task> op, Action? always = null)
    {
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try { await op(); }
            catch (Exception ex)
            {
                Plugin.Log.Warning($"[TreasureList] {what}失敗：{ex.Message}");
                ShowStatus($"{what}失敗：{ex.Message}", isError: true);
            }
            finally
            {
                always?.Invoke();
            }
        });
    }

    private void ShowStatus(string message, bool isError)
    {
        // 背景工作會呼叫：整筆換掉參考，畫面那一幀不會讀到半新半舊的內容。
        _status = new StatusLine(message, isError, DateTime.UtcNow.AddSeconds(isError ? 15 : 4));
    }

    private void DrawStatus()
    {
        var status = _status;
        if (status == null || DateTime.UtcNow >= status.Until)
            return;
        ImGui.PushTextWrapPos(0f);
        ImGui.TextColored(status.IsError ? ErrorColor : HintColor, status.Message);
        ImGui.PopTextWrapPos();
    }

    /// <summary>
    /// 清單上方的路線控制列：一鍵前往「依目前排序的下一個未完成藏寶點」。
    /// </summary>
    /// <remarks>
    /// 🔴 順序沿用清單上看到的排序（已完成的排最後，其餘依 <c>order</c>），
    /// 而 <c>order</c> 正是「優化路線」用 <see cref="Party.RouteOptimizer"/> 寫回去的那一份
    /// ——所以「下一個」永遠是使用者在畫面上看到的下一列，不會偷偷走另一條路線。
    /// 🔴 只有按下去才會動，沒有任何自動接手；也不會幫忙開寶箱或打怪。
    /// </remarks>
    private static void DrawRouteControls(System.Collections.Generic.List<Treasure> treasures)
    {
        var status = TreasureNavigator.GetStatus();
        var next = treasures.FirstOrDefault(x => !x.Completed);

        var canGo = status.LifestreamAvailable && status.Busy != true && next != null;
        if (!canGo) ImGui.BeginDisabled();
        if (ImGui.Button("依路線前往下一個") && next != null)
            TreasureNavigator.TryGoTo(next);
        if (!canGo) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(NavigateTooltip(status, next));
        ImGui.SameLine();

        var fly = Plugin.Config.NavigateWithFlight;
        if (ImGui.Checkbox("允許飛行", ref fly))
        {
            Plugin.Config.NavigateWithFlight = fly;
            Plugin.Config.Save();
        }
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("最後一段路允許使用飛行坐騎。\n區域不可飛、或還沒解鎖飛行時，Lifestream 會自動改用走的。");
        ImGui.SameLine();

        // 「不知道」要在列上看得見：問不到 Lifestream 狀態時畫灰字的問號，不要畫成「就緒」。
        ImGui.AlignTextToFramePadding();
        if (!status.LifestreamAvailable)
            ImGui.TextDisabled("需要 Lifestream");
        else if (status.Busy == true)
            ImGui.TextDisabled("移動中…");
        else if (status.Busy == null)
            ImGui.TextDisabled("狀態 ?");
        else
            ImGui.TextDisabled("可出發");
    }

    /// <summary>「前往」按鈕的 tooltip：能按時說要去哪，不能按時說為什麼。</summary>
    private static string NavigateTooltip(TreasureNavigator.NavStatus status, Treasure? target)
    {
        if (!status.LifestreamAvailable)
            return "需要 Lifestream\n請先安裝並啟用 Lifestream（實際走路／飛行由 vnavmesh 負責）。";
        if (target == null)
            return "清單上沒有未完成的藏寶點";
        if (target.Completed)
            return "這一筆已經標記完成了";
        if (status.Busy == true)
            return "Lifestream 正在移動中，等它抵達之後再按";

        var line = $"傳送並移動到 {MapData.GetMapName(target.MapId)} ( {target.Coords.X:0.0} , {target.Coords.Y:0.0} )。\n"
                   + "只把人送過去，不會自動開寶箱、不會自動戰鬥。";
        if (status.Busy == null)
            line += "\n（問不到 Lifestream 目前狀態；按下去若被拒絕，稍後再試一次。）";
        return line;
    }

    /// <summary>
    /// 以玩家設定的頻道指令＋訊息樣板發送（<see cref="ChatTemplate"/>）。預設樣板＝下面這種**純文字座標** —
    /// 含一個保險的 PreMapLinkPayload 在文字後面（給有裝 AutoConvertMapLink
    /// 等接收端 rewrite 工具的玩家可點），但即使 payload 被 input
    /// sanitizer 剝掉，文字部分的座標一定看得到。
    ///
    /// 為何不靠 PreMapLinkPayload 取代文字：實測 ProcessChatBoxEntry 對
    /// AutoTranslateText 類 payload 有 whitelist (只允許 &lt;flag&gt;/&lt;pos&gt;
    /// 等預設 token)，地圖位置 chunk `[0xC9][0x04]` 雖然格式合法但不在
    /// whitelist，會被靜默剝掉，導致整段座標消失，下游 viewer 只看到
    /// "/p 玩家 | 最近傳送水晶:[..]"。
    /// </summary>
    private static void SendTreasureToChat(Treasure t)
    {
        try
        {
            var preLink = TreasureLocator.TryBuildAutoTranslateMapLink(t);
            var chatCommand = NormalizeChatCommand(Plugin.Config.TreasureChatCommand);
            var parts = ChatTemplate.Render(ChatTemplate.Sanitize(Plugin.Config.TreasureChatTemplate), TemplateValues(t, preLink != null));

            var sb = new Dalamud.Game.Text.SeStringHandling.SeStringBuilder();
            var prefix = chatCommand + " ";
            foreach (var part in parts)
            {
                if (part.IsLink)
                {
                    if (prefix.Length > 0) { sb.AddText(prefix); prefix = string.Empty; }
                    sb.Add(preLink!);
                }
                else
                {
                    sb.AddText(prefix + part.Text);
                    prefix = string.Empty;
                }
            }
            if (prefix.Length > 0) sb.AddText(prefix);

            var message = sb.Build();
            var bytes = message.Encode().Length;
            if (bytes >= ChatTemplate.MaxMessageBytes)
            {
                Plugin.Log.Warning($"[SendTreasure] 訊息太長（{bytes} 位元組），沒有送出");
                Plugin.ChatGui.PrintError($"[藏寶圖小幫手] 訊息太長（{bytes} 位元組，上限 {ChatTemplate.MaxMessageBytes - 1}），沒有送出；請縮短訊息樣板。");
                return;
            }
            Plugin.ChatSender.SendSeString(message);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[SendTreasure] 發送聊天失敗");
        }
    }

    private static ChatTemplate.Values TemplateValues(Treasure t, bool hasLink) => new(
        string.IsNullOrWhiteSpace(t.Player) ? string.Empty : t.Player,
        MapData.GetMapName(t.MapId),
        t.Coords.X,
        t.Coords.Y,
        hasLink,
        AetheryteData.FindNearestByMapId(t.MapId, t.Coords.X, t.Coords.Y)?.Name);

    private void DrawTemplateEditor()
    {
        ImGui.TextUnformatted("訊息樣板（頻道指令固定放在最前面）");
        ImGui.SetNextItemWidth(-1);
        var committed = ImGui.InputText("##treasure-chat-template", ref _templateBuf, 512, ImGuiInputTextFlags.EnterReturnsTrue);
        if (committed || ImGui.IsItemDeactivatedAfterEdit())
            SaveTemplate(_templateBuf);

        if (ImGui.SmallButton("完整（預設）"))
            SaveTemplate(ChatTemplate.Default);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("角色、地圖名與座標文字、地圖連結、最近傳送水晶（和以前一樣）");
        ImGui.SameLine();
        if (ImGui.SmallButton("最簡"))
            SaveTemplate(ChatTemplate.Minimal);
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("只送「頻道指令 角色 地圖連結」。\n如果隊友那邊只看到名字、沒有連結，請改回完整格式。");

        ImGui.TextDisabled(_placeholderTokens ??= "可用：" + string.Join(" ", ChatTemplate.Placeholders.Select(p => p.Token)));
        if (ImGui.IsItemHovered())
            TcUi.Tooltip(string.Join("\n", ChatTemplate.Placeholders.Select(p => $"{p.Token}：{p.Help}"))
                             + "\n\n值是空的佔位符會連同旁邊一個空白一起省略。");

        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted("預覽：" + BuildPreview());
        ImGui.PopTextWrapPos();
    }

    /// <summary>用目前清單的第一筆代入；樣板或那一筆沒變就沿用上次的結果。</summary>
    private string BuildPreview()
    {
        var first = Plugin.PartyService.IsInParty
            ? Plugin.SyncService.Treasures.Values.OrderBy(t => t.Completed).ThenBy(t => t.Order).FirstOrDefault()
            : null;
        if (first == null)
            return "（清單有藏寶圖後，會用第一筆代入顯示）";

        var template = ChatTemplate.Sanitize(Plugin.Config.TreasureChatTemplate);
        var command = NormalizeChatCommand(Plugin.Config.TreasureChatCommand);
        var key = $"{template}|{command}|{first.FirebaseKey}|{first.MapId}|{first.Coords.X}|{first.Coords.Y}|{first.Player}";
        if (key != _previewKey)
        {
            _previewKey = key;
            var hasLink = TreasureLocator.TryBuildAutoTranslateMapLink(first) != null;
            _previewText = ChatTemplate.Preview(command, ChatTemplate.Render(template, TemplateValues(first, hasLink)));
        }
        return _previewText;
    }

    private void SaveTemplate(string template)
    {
        var sanitized = ChatTemplate.Sanitize(template);
        _templateBuf = sanitized;
        if (Plugin.Config.TreasureChatTemplate == sanitized)
            return;
        Plugin.Config.TreasureChatTemplate = sanitized;
        Plugin.Config.Save();
    }

    private void SaveChatCommand()
    {
        _chatCommandBuf = NormalizeChatCommand(_chatCommandBuf);
        if (Plugin.Config.TreasureChatCommand == _chatCommandBuf)
            return;

        Plugin.Config.TreasureChatCommand = _chatCommandBuf;
        Plugin.Config.Save();
    }

    internal static string NormalizeChatCommand(string? command)
    {
        command = command?.Trim();
        if (string.IsNullOrEmpty(command))
            return "/p";

        var firstWhitespace = command.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
        if (firstWhitespace >= 0)
            command = command[..firstWhitespace];

        if (!command.StartsWith("/", StringComparison.Ordinal))
            command = "/" + command;

        return command.Length > 1 ? command : "/p";
    }

    private void CommitPlayer(Treasure t)
    {
        var newValue = _editBuf;
        var key = t.FirebaseKey;
        _editingKey = null; _editMode = 0; _editBuf = "";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try { await Plugin.PartyService.UpdateTreasurePlayerAsync(key, newValue); }
            catch (Exception ex) { Plugin.Log.Error(ex, "更新玩家失敗"); }
        });
    }

    private void CommitNote(Treasure t)
    {
        var newValue = _editBuf;
        var key = t.FirebaseKey;
        _editingKey = null; _editMode = 0; _editBuf = "";
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try { await Plugin.PartyService.UpdateTreasureNoteAsync(key, newValue); }
            catch (Exception ex) { Plugin.Log.Error(ex, "更新備註失敗"); }
        });
    }
}
