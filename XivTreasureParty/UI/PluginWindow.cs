using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TcUiKit;

namespace XivTreasureParty.UI;

/// <summary>
/// 主視窗。左欄＝隊伍（上）＋新增藏寶圖（下），右欄＝藏寶圖清單；左右與左欄上下都可拖拉。
/// 選單列「顯示項目」決定每個區塊顯不顯示；被藏起來的區塊有問題時，改在選單列下方顯示一行警示。
/// </summary>
public sealed class PluginWindow
{
    public bool IsOpen;

    private readonly PartyPanel _partyPanel = new();
    private readonly TreasureListPanel _listPanel = new();
    public AddTreasurePanel AddPanel { get; } = new();

    private readonly List<UiAlert> _alerts = new();

    // 左欄上塊上一幀量到的內容高度（像素）；自動分割用，0＝還沒量過。
    private float _partyNaturalHeight;

    // 拖拉起點（像素）：按下那一幀記下，之後＝起點＋滑鼠位移。
    private float _dragStartLeft;
    private float _dragStartTop;

    // 選單標題只在隱藏數變了才重組，不每幀配置。
    private int _viewHidden = -1;
    private string _viewTitle = "顯示項目###xtp-view";

    public void Draw()
    {
        if (!IsOpen) return;

        ImGui.SetNextWindowSize(UiScale.Px(820, 540), ImGuiCond.FirstUseEver);
        var max = UiScale.Px(1600, 1200);
        var min = MinWindowSize(Plugin.Config);
        ImGui.SetNextWindowSizeConstraints(new Vector2(MathF.Min(min.X, max.X), MathF.Min(min.Y, max.Y)), max);

        var open = IsOpen;
        if (!ImGui.Begin("XIV 藏寶圖工具小幫手", ref open, ImGuiWindowFlags.MenuBar))
        {
            IsOpen = open;
            ImGui.End();
            return;
        }
        IsOpen = open;

        try
        {
            var cfg = Plugin.Config;
            DrawMenuBar(cfg);

            var showLeft = cfg.AnyLeftSection();
            var showRight = cfg.AnyRightSection();
            DrawAlerts(cfg, partyPaneDrawn: showLeft && cfg.AnyPartyPaneSection(), listPaneDrawn: showRight);

            if (!showLeft && !showRight)
            {
                ImGui.TextDisabled("所有項目都隱藏了。");
                if (ImGui.Button("全部顯示"))
                {
                    cfg.ShowAllItems();
                    cfg.Save();
                }
                return;
            }

            if (showLeft && showRight)
                DrawTwoColumns(cfg);
            else if (showLeft)
            {
                if (ImGui.BeginChild("##left", Vector2.Zero, true))
                    DrawLeftColumn(cfg);
                ImGui.EndChild();
            }
            else
            {
                if (ImGui.BeginChild("##right", Vector2.Zero, true))
                    _listPanel.Draw();
                ImGui.EndChild();
            }
        }
        finally
        {
            ImGui.End();
        }
    }

    private const float MinLeftDesign = 160f;
    private const float MinRightDesign = 200f;
    // 區塊最小高：夠放清單標題、一列按鈕和一兩行內容，其餘交給子視窗捲軸。
    private const float MinPaneHeightDesign = 150f;

    /// <summary>跟著目前顯示的欄算；警示列行數用上一幀的（警示在 Begin 之後才收集）。</summary>
    private Vector2 MinWindowSize(Configuration cfg)
    {
        var style = ImGui.GetStyle();
        var titleAndMenu = 2f * ImGui.GetFrameHeight();
        var alerts = _alerts.Count * ImGui.GetTextLineHeightWithSpacing();
        var (w, h) = LayoutMath.MinWindow(cfg.AnyLeftSection(), cfg.AnyRightSection(),
            UiScale.Px(MinLeftDesign), UiScale.Px(MinRightDesign), ColumnGap(style),
            2f * style.WindowPadding.X, titleAndMenu + alerts + 2f * style.WindowPadding.Y, UiScale.Px(MinPaneHeightDesign));
        return new Vector2(w, h);
    }

    private static float ColumnGap(ImGuiStylePtr style) => LayoutMath.BarThickness(style.ItemSpacing.X, UiScale.Px(4f));

    private void DrawTwoColumns(Configuration cfg)
    {
        var style = ImGui.GetStyle();
        var avail = ImGui.GetContentRegionAvail();
        // 拖拉條佔掉原本兩欄之間的間距，預設寬度和舊版一樣；判定區再往兩邊子視窗伸進去蓋住它們的邊框。
        var gap = ColumnGap(style);
        var ext = LayoutMath.HitExtend(UiScale.Px(4f), style.WindowPadding.X);
        var minLeft = UiScale.Px(MinLeftDesign);
        var minRight = UiScale.Px(MinRightDesign);
        var (leftWidth, _) = LayoutMath.SplitColumns(avail.X, gap, cfg.LeftColumnRatio, UiScale.Px(260f), minLeft, minRight);
        var origin = ImGui.GetCursorScreenPos();

        if (ImGui.BeginChild("##left", new Vector2(leftWidth, 0), true))
            DrawLeftColumn(cfg);
        ImGui.EndChild();

        var bar = Splitter.Draw("##split-columns",
            new Vector2(origin.X + leftWidth - ext, origin.Y),
            new Vector2(gap + 2f * ext, MathF.Max(LayoutMath.MinPane, avail.Y)),
            vertical: true, lineAt: origin.X + leftWidth + gap * 0.5f, Splitter.Look.Handle);
        if (bar.Activated)
            _dragStartLeft = leftWidth;
        if (bar.ResetRequested)
            cfg.LeftColumnRatio = 0f;
        else if (bar.Dragging)
            cfg.LeftColumnRatio = LayoutMath.RatioFromLeft(_dragStartLeft + bar.DragDelta, avail.X, gap, minLeft, minRight, cfg.LeftColumnRatio);
        if (bar.Released || bar.ResetRequested)
        {
            cfg.Save();
            Plugin.Log.Information($"[版面] 左右分割{(bar.ResetRequested ? "還原預設" : "放開存檔")}：左欄比例 {DescribeRatio(cfg.LeftColumnRatio)}");
        }

        ImGui.SetCursorScreenPos(new Vector2(origin.X + leftWidth + gap, origin.Y));
        if (ImGui.BeginChild("##right", Vector2.Zero, true))
            _listPanel.Draw();
        ImGui.EndChild();
    }

    private static string DescribeRatio(float ratio) => LayoutMath.IsAuto(ratio) ? "自動" : ratio.ToString("0.000");

    private static string DescribeDesignPx(float px) => LayoutMath.IsAuto(px) ? "自動" : px.ToString("0");

    private void DrawLeftColumn(Configuration cfg)
    {
        if (!cfg.ShowAddTreasure)
        {
            _partyPanel.Draw();
            return;
        }
        if (!cfg.AnyPartyPaneSection())
        {
            AddPanel.Draw();
            return;
        }

        // 拖拉條佔掉原本「間距＋分隔線＋間距」的位置（前後各退一個間距），預設看起來和舊版一樣。
        var style = ImGui.GetStyle();
        var avail = ImGui.GetContentRegionAvail();
        var bar = LayoutMath.BarThickness(style.ItemSpacing.Y * 2f + 1f, UiScale.Px(6f));
        var minTop = UiScale.Px(30f);
        var minBottom = UiScale.Px(30f);
        var userTop = LayoutMath.IsAuto(cfg.LeftTopHeight) ? 0f : UiScale.Px(cfg.LeftTopHeight);
        var (top, bottom) = LayoutMath.SplitRows(avail.Y, bar, userTop, _partyNaturalHeight, minTop, minBottom);

        if (ImGui.BeginChild("##left-party", new Vector2(0, top), false))
        {
            _partyPanel.Draw();
            _partyNaturalHeight = NaturalHeight();
        }
        ImGui.EndChild();

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - style.ItemSpacing.Y);
        var barMin = ImGui.GetCursorScreenPos();
        var drag = Splitter.Draw("##split-left", barMin, new Vector2(MathF.Max(LayoutMath.MinPane, avail.X), bar),
            vertical: false, lineAt: barMin.Y + bar * 0.5f, Splitter.Look.FullLine);
        ImGui.SetCursorScreenPos(new Vector2(barMin.X, barMin.Y + bar));
        if (drag.Activated)
            _dragStartTop = top;
        if (drag.ResetRequested)
            cfg.LeftTopHeight = 0f;
        else if (drag.Dragging)
        {
            var newTop = LayoutMath.TopFromDrag(_dragStartTop + drag.DragDelta, avail.Y, bar, minTop, minBottom);
            cfg.LeftTopHeight = LayoutMath.ToDesign(newTop, UiScale.Px(1f));
        }
        if (drag.Released || drag.ResetRequested)
        {
            cfg.Save();
            Plugin.Log.Information($"[版面] 左欄上下分割{(drag.ResetRequested ? "還原預設" : "放開存檔")}：上塊高度 {DescribeDesignPx(cfg.LeftTopHeight)}");
        }

        if (ImGui.BeginChild("##left-add", new Vector2(0, bottom), false))
            AddPanel.Draw();
        ImGui.EndChild();
    }

    /// <summary>目前子視窗內容實際需要的高度（含上下內距）；在內容畫完後呼叫。</summary>
    private static float NaturalHeight() =>
        MathF.Ceiling(ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y + ImGui.GetCursorStartPos().Y) + 1f;

    private void DrawMenuBar(Configuration cfg)
    {
        if (!ImGui.BeginMenuBar())
            return;

        var hidden = cfg.HiddenItemCount();
        if (hidden != _viewHidden)
        {
            _viewHidden = hidden;
            _viewTitle = hidden > 0 ? $"顯示項目（已隱藏 {hidden} 項）###xtp-view" : "顯示項目###xtp-view";
        }
        if (ImGui.BeginMenu(_viewTitle))
        {
            var changed = false;
            ImGui.TextDisabled("左欄");
            changed |= Toggle("連線狀態", cfg.ShowConnectionRow, v => cfg.ShowConnectionRow = v);
            changed |= Toggle("我的暱稱", cfg.ShowNicknameRow, v => cfg.ShowNicknameRow = v);
            changed |= Toggle("隊伍（建立／加入、代碼、操作按鈕）", cfg.ShowPartySection, v => cfg.ShowPartySection = v);
            changed |= Toggle("成員清單", cfg.ShowMemberList, v => cfg.ShowMemberList = v);
            changed |= Toggle("進階：臨時伺服器", cfg.ShowAdvancedSection, v => cfg.ShowAdvancedSection = v);
            changed |= Toggle("新增藏寶圖", cfg.ShowAddTreasure, v => cfg.ShowAddTreasure = v);
            ImGui.Separator();
            ImGui.TextDisabled("右欄");
            changed |= Toggle("發送設定（頻道、訊息格式、Mappy）", cfg.ShowListSettings, v => cfg.ShowListSettings = v);
            changed |= Toggle("路線列（依路線前往下一個）", cfg.ShowRouteBar, v => cfg.ShowRouteBar = v);
            changed |= Toggle("藏寶圖清單", cfg.ShowTreasureTable, v => cfg.ShowTreasureTable = v);
            if (ImGui.BeginMenu("清單欄位"))
            {
                changed |= Toggle("順序", cfg.ShowColumnOrder, v => cfg.ShowColumnOrder = v);
                changed |= Toggle("等級", cfg.ShowColumnGrade, v => cfg.ShowColumnGrade = v);
                changed |= Toggle("負責玩家", cfg.ShowColumnPlayer, v => cfg.ShowColumnPlayer = v);
                changed |= Toggle("備註", cfg.ShowColumnNote, v => cfg.ShowColumnNote = v);
                changed |= Toggle("操作", cfg.ShowColumnActions, v => cfg.ShowColumnActions = v);
                ImGui.TextDisabled("地點 / 座標一律顯示");
                ImGui.Separator();
                if (ImGui.MenuItem("欄寬還原預設"))
                    _listPanel.ResetColumnWidths(cfg);
                if (ImGui.IsItemHovered())
                    TcUi.Tooltip("地點 / 座標、負責玩家、備註三欄的寬度回到預設。\n欄寬是拖清單標題列上的直線調整的。");
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu("操作按鈕"))
            {
                changed |= Toggle("完成／取消", cfg.ShowActionComplete, v => cfg.ShowActionComplete = v);
                changed |= Toggle("↑ ↓（調整順序）", cfg.ShowActionMove, v => cfg.ShowActionMove = v);
                changed |= Toggle("地圖（開地圖並設旗標）", cfg.ShowActionMap, v => cfg.ShowActionMap = v);
                changed |= Toggle("前往（Lifestream）", cfg.ShowActionNavigate, v => cfg.ShowActionNavigate = v);
                changed |= Toggle("發送（送到頻道）", cfg.ShowActionSend, v => cfg.ShowActionSend = v);
                changed |= Toggle("刪除", cfg.ShowActionDelete, v => cfg.ShowActionDelete = v);
                ImGui.TextDisabled("全部關掉時「操作」欄整欄不顯示");
                ImGui.EndMenu();
            }
            ImGui.Separator();
            if (ImGui.MenuItem("全部顯示"))
            {
                cfg.ShowAllItems();
                changed = true;
            }
            if (ImGui.MenuItem("分割位置還原預設"))
            {
                cfg.ResetSplits();
                changed = true;
            }
            if (ImGui.IsItemHovered())
                TcUi.Tooltip("左右欄寬、左欄上下分界、成員清單高度回到預設。\n也可以在個別拖拉條上按兩下，只還原那一條。");
            if (changed)
                cfg.Save();
            ImGui.EndMenu();
        }
        ImGui.EndMenuBar();
    }

    /// <summary>勾選框不會關掉選單，一次可以改好幾項。</summary>
    private static bool Toggle(string label, bool current, Action<bool> set)
    {
        var v = current;
        if (!ImGui.Checkbox(label, ref v))
            return false;
        set(v);
        return true;
    }

    private void DrawAlerts(Configuration cfg, bool partyPaneDrawn, bool listPaneDrawn)
    {
        _alerts.Clear();
        _partyPanel.AppendHiddenAlerts(_alerts, cfg, partyPaneDrawn);
        AddPanel.AppendHiddenAlerts(_alerts, cfg);
        _listPanel.AppendHiddenAlerts(_alerts, listPaneDrawn);
        if (_alerts.Count == 0)
            return;

        ImGui.PushTextWrapPos(0f);
        foreach (var alert in _alerts)
        {
            ImGui.TextColored(alert.Color, alert.Text);
            if (alert.Tooltip != null && ImGui.IsItemHovered())
                TcUi.Tooltip(alert.Tooltip);
        }
        ImGui.PopTextWrapPos();
    }
}
