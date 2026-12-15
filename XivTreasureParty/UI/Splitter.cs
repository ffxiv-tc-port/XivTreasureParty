using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace XivTreasureParty.UI;

/// <summary>分割拖拉條：一顆 InvisibleButton，拖拉中回傳滑鼠自按下起的位移，放開時通知存檔。</summary>
/// <remarks>
/// 呼叫端保證 hitSize 兩軸都 ≥ 1（<see cref="LayoutMath"/> 的契約）；0 會觸發 ImGui 斷言。
/// 判定區可以蓋到相鄰子視窗的邊框：滑鼠在邊框上時 HoveredWindow 是子視窗，一般按鈕判定不到
/// （按下去還會變成拖動整個視窗），所以用 FlattenChildren 把同一棵視窗樹的子視窗當成自己。
/// 呼叫後游標停在判定區之後；下一個項目的位置由呼叫端自己設。
/// </remarks>
internal static class Splitter
{
    /// <summary><see cref="Dragging"/> 要滑鼠真的移動過才成立：按兩下還原時不會被同一下點擊蓋回固定值。</summary>
    /// <param name="Activated">這一幀剛按下：呼叫端在此記下拖拉起點的值。</param>
    /// <param name="DragDelta">自按下起滑鼠在拖拉軸上的位移；抓在線的哪一側都不會跳。</param>
    public readonly record struct Result(bool Activated, bool Dragging, float DragDelta, bool Released, bool ResetRequested);

    public enum Look
    {
        /// <summary>平常只畫一小段把手（旁邊已有子視窗邊框可看）。</summary>
        Handle,

        /// <summary>平常也畫整條分隔線（取代原本的 Separator）。</summary>
        FullLine,
    }

    // ImGui 1.88 內部旗標；InvisibleButton 會原樣轉交 ButtonBehavior。
    private const ImGuiButtonFlags FlattenChildren = (ImGuiButtonFlags)ImGuiButtonFlagsPrivate.FlattenChildren;

    /// <param name="vertical">直條（左右分割）＝true，橫條（上下分割）＝false。</param>
    /// <param name="lineAt">提示線畫在哪（直條給 X、橫條給 Y，螢幕座標）。</param>
    public static Result Draw(string id, Vector2 hitMin, Vector2 hitSize, bool vertical, float lineAt, Look look)
    {
        ImGui.SetCursorScreenPos(hitMin);
        ImGui.InvisibleButton(id, hitSize, FlattenChildren);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var active = ImGui.IsItemActive();
        var activated = ImGui.IsItemActivated();
        var released = ImGui.IsItemDeactivated();
        // IsItemHovered 在邊框上會因 HoveredWindow 是子視窗而回 false；改看這顆按鈕這一幀有沒有拿到 HoveredId。
        var hovered = ImGui.IsMouseHoveringRect(min, max) && ImGuiP.GetHoveredID() == ImGuiP.GetItemID();
        var reset = hovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
        if (hovered || active)
            ImGui.SetMouseCursor(vertical ? ImGuiMouseCursor.ResizeEw : ImGuiMouseCursor.ResizeNs);

        var dl = ImGui.GetWindowDrawList();
        if (hovered || active)
        {
            var col = ImGui.GetColorU32(active ? ImGuiCol.SeparatorActive : ImGuiCol.SeparatorHovered);
            if (vertical)
                dl.AddLine(new Vector2(lineAt, min.Y), new Vector2(lineAt, max.Y), col, 2f);
            else
                dl.AddLine(new Vector2(min.X, lineAt), new Vector2(max.X, lineAt), col, 2f);
        }
        else if (look == Look.FullLine)
        {
            var col = ImGui.GetColorU32(ImGuiCol.Separator);
            if (vertical)
                dl.AddLine(new Vector2(lineAt, min.Y), new Vector2(lineAt, max.Y), col);
            else
                dl.AddLine(new Vector2(min.X, lineAt), new Vector2(max.X, lineAt), col);
        }
        else
        {
            var col = ImGui.GetColorU32(ImGuiCol.Separator, 0.6f);
            var half = UiScale.Px(12f);
            var mid = (min + max) * 0.5f;
            if (vertical)
                dl.AddLine(new Vector2(lineAt, mid.Y - half), new Vector2(lineAt, mid.Y + half), col, 2f);
            else
                dl.AddLine(new Vector2(mid.X - half, lineAt), new Vector2(mid.X + half, lineAt), col, 2f);
        }

        if (hovered && !active)
            ImGui.SetTooltip(vertical ? "拖拉調整寬度，按兩下還原" : "拖拉調整高度，按兩下還原");

        var drag = ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0f);
        var dragging = active && !reset && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 2f);
        return new Result(activated, dragging, vertical ? drag.X : drag.Y, released, reset);
    }
}

/// <summary>所屬區塊被隱藏時仍要顯示在視窗上方的一行警示；長說明放 tooltip。</summary>
internal readonly record struct UiAlert(string Text, Vector4 Color, string? Tooltip);
