using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace XivTreasureParty.UI;

/// <summary>分割拖拉條：一顆 InvisibleButton，拖拉中回傳滑鼠位置，放開時通知存檔。</summary>
/// <remarks>呼叫端保證 <paramref name="size"/> 兩軸都 ≥ 1（<see cref="LayoutMath"/> 的契約）；0 會觸發 ImGui 斷言。</remarks>
internal static class Splitter
{
    /// <summary><see cref="Dragging"/> 要滑鼠真的移動過才成立：按兩下還原時不會被同一下點擊蓋回固定值。</summary>
    public readonly record struct Result(bool Dragging, Vector2 MousePos, bool Released, bool ResetRequested);

    /// <param name="vertical">直條（左右分割）＝true，橫條（上下分割）＝false。</param>
    /// <param name="alwaysLine">平常也畫整條分隔線（取代原本的 Separator）；否則只畫一小段把手。</param>
    public static Result Draw(string id, Vector2 size, bool vertical, bool alwaysLine)
    {
        ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();
        var released = ImGui.IsItemDeactivated();
        var reset = hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        if (hovered || active)
            ImGui.SetMouseCursor(vertical ? ImGuiMouseCursor.ResizeEw : ImGuiMouseCursor.ResizeNs);

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var mid = (min + max) * 0.5f;
        var dl = ImGui.GetWindowDrawList();
        if (hovered || active)
        {
            var col = ImGui.GetColorU32(active ? ImGuiCol.SeparatorActive : ImGuiCol.SeparatorHovered);
            if (vertical)
                dl.AddLine(new Vector2(mid.X, min.Y), new Vector2(mid.X, max.Y), col, 2f);
            else
                dl.AddLine(new Vector2(min.X, mid.Y), new Vector2(max.X, mid.Y), col, 2f);
        }
        else if (alwaysLine)
        {
            var col = ImGui.GetColorU32(ImGuiCol.Separator);
            if (vertical)
                dl.AddLine(new Vector2(mid.X, min.Y), new Vector2(mid.X, max.Y), col);
            else
                dl.AddLine(new Vector2(min.X, mid.Y), new Vector2(max.X, mid.Y), col);
        }
        else
        {
            var col = ImGui.GetColorU32(ImGuiCol.Separator, 0.6f);
            var half = UiScale.Px(12f);
            if (vertical)
                dl.AddLine(new Vector2(mid.X, mid.Y - half), new Vector2(mid.X, mid.Y + half), col, 2f);
            else
                dl.AddLine(new Vector2(mid.X - half, mid.Y), new Vector2(mid.X + half, mid.Y), col, 2f);
        }

        if (hovered && !active)
            ImGui.SetTooltip(vertical ? "拖拉調整寬度，按兩下還原" : "拖拉調整高度，按兩下還原");

        var dragging = active && !reset && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 2f);
        return new Result(dragging, ImGui.GetIO().MousePos, released, reset);
    }
}

/// <summary>所屬區塊被隱藏時仍要顯示在視窗上方的一行警示；長說明放 tooltip。</summary>
internal readonly record struct UiAlert(string Text, Vector4 Color, string? Tooltip);
