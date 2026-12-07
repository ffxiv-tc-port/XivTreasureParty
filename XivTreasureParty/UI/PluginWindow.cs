using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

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

    public void Draw()
    {
        if (!IsOpen) return;

        ImGui.SetNextWindowSize(UiScale.Px(820, 540), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(UiScale.Px(640, 420), UiScale.Px(1600, 1200));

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

    private void DrawTwoColumns(Configuration cfg)
    {
        var avail = ImGui.GetContentRegionAvail();
        // 拖拉條佔掉原本兩欄之間的間距，預設寬度和舊版一樣。
        var gap = LayoutMath.BarThickness(ImGui.GetStyle().ItemSpacing.X, UiScale.Px(4f));
        var minLeft = UiScale.Px(160f);
        var minRight = UiScale.Px(200f);
        var (leftWidth, _) = LayoutMath.SplitColumns(avail.X, gap, cfg.LeftColumnRatio, UiScale.Px(260f), minLeft, minRight);
        var origin = ImGui.GetCursorScreenPos();

        if (ImGui.BeginChild("##left", new Vector2(leftWidth, 0), true))
            DrawLeftColumn(cfg);
        ImGui.EndChild();

        ImGui.SameLine(0, 0);
        var bar = Splitter.Draw("##split-columns", new Vector2(gap, MathF.Max(LayoutMath.MinPane, avail.Y)), vertical: true, alwaysLine: false);
        if (bar.ResetRequested)
        {
            cfg.LeftColumnRatio = 0f;
            cfg.Save();
        }
        else if (bar.Dragging)
            cfg.LeftColumnRatio = LayoutMath.RatioFromLeft(bar.MousePos.X - origin.X - gap * 0.5f, avail.X, gap, minLeft, minRight, cfg.LeftColumnRatio);
        if (bar.Released)
            cfg.Save();

        ImGui.SameLine(0, 0);
        if (ImGui.BeginChild("##right", Vector2.Zero, true))
            _listPanel.Draw();
        ImGui.EndChild();
    }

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
        var minTop = UiScale.Px(60f);
        var minBottom = UiScale.Px(60f);
        var userTop = LayoutMath.IsAuto(cfg.LeftTopHeight) ? 0f : UiScale.Px(cfg.LeftTopHeight);
        var (top, bottom) = LayoutMath.SplitRows(avail.Y, bar, userTop, _partyNaturalHeight, minTop, minBottom);
        var origin = ImGui.GetCursorScreenPos();

        if (ImGui.BeginChild("##left-party", new Vector2(0, top), false))
        {
            _partyPanel.Draw();
            _partyNaturalHeight = NaturalHeight();
        }
        ImGui.EndChild();

        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - style.ItemSpacing.Y);
        var drag = Splitter.Draw("##split-left", new Vector2(MathF.Max(LayoutMath.MinPane, avail.X), bar), vertical: false, alwaysLine: true);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - style.ItemSpacing.Y);
        if (drag.ResetRequested)
        {
            cfg.LeftTopHeight = 0f;
            cfg.Save();
        }
        else if (drag.Dragging)
        {
            var newTop = LayoutMath.TopFromDrag(drag.MousePos.Y - origin.Y - bar * 0.5f, avail.Y, bar, minTop, minBottom);
            cfg.LeftTopHeight = LayoutMath.ToDesign(newTop, UiScale.Px(1f));
        }
        if (drag.Released)
            cfg.Save();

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
        var title = hidden > 0 ? $"顯示項目（已隱藏 {hidden} 項）###xtp-view" : "顯示項目###xtp-view";
        if (ImGui.BeginMenu(title))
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
                ImGui.SetTooltip("左右欄寬、左欄上下分界、成員清單高度回到預設。\n也可以在個別拖拉條上按兩下，只還原那一條。");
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
                ImGui.SetTooltip(alert.Tooltip);
        }
        ImGui.PopTextWrapPos();
    }
}
