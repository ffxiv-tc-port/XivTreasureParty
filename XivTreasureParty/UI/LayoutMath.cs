using System;

namespace XivTreasureParty.UI;

/// <summary>主視窗分割的純計算，不碰 ImGui（探針直接編這個檔）。</summary>
/// <remarks>
/// 契約：回傳的每個寬高都 ≥ <see cref="MinPane"/>。ImGui 的子視窗尺寸 0／負數代表「填滿剩餘」、
/// InvisibleButton 尺寸 0 會觸發斷言，所以算不出合理值時寧可給 1 讓內容溢出，也不回 0。
/// 設定值非有限數或 ≤ 0 一律當「自動」（舊版排法），損毀的設定檔不會讓版面消失。
/// </remarks>
internal static class LayoutMath
{
    public const float MinPane = 1f;

    /// <summary>舊版左欄寬：max(260 依字級, 總寬 38%)。</summary>
    public const float AutoLeftRatio = 0.38f;

    public static bool IsAuto(float stored) => !float.IsFinite(stored) || stored <= 0f;

    /// <summary>
    /// 左右兩欄。<paramref name="total"/>＝可用總寬（含拖拉條），<paramref name="gap"/>＝拖拉條寬。
    /// <paramref name="ratio"/> 自動時用舊公式，否則＝左欄佔（總寬－拖拉條）的比例。
    /// </summary>
    public static (float Left, float Right) SplitColumns(float total, float gap, float ratio, float autoMinLeft, float minLeft, float minRight)
    {
        var content = Sanitize(total) - Sanitize(gap);
        var desired = IsAuto(ratio)
            ? MathF.Max(Sanitize(autoMinLeft), Sanitize(total) * AutoLeftRatio)
            : MathF.Min(ratio, 1f) * content;
        var left = Clamp(desired, content, minLeft, minRight);
        return (left, MathF.Max(MinPane, content - left));
    }

    /// <summary>拖拉後要存的比例：先照最小寬夾住，再換回比例；可用寬度不足時回 <paramref name="current"/>（不動）。</summary>
    public static float RatioFromLeft(float newLeft, float total, float gap, float minLeft, float minRight, float current)
    {
        var content = Sanitize(total) - Sanitize(gap);
        if (content <= 2 * MinPane || !float.IsFinite(newLeft)) return current;
        var left = Clamp(newLeft, content, minLeft, minRight);
        return left / content;
    }

    /// <summary>
    /// 上下兩塊。<paramref name="userTop"/> 自動時上塊＝內容自然高度（下塊接在正下方，捲動前看到的和舊版單一捲動區一樣）；
    /// 自然高度未知（≤ 0）時把能給的都給上塊。兩種情況都受最小高度夾住。
    /// </summary>
    public static (float Top, float Bottom) SplitRows(float total, float gap, float userTop, float topNatural, float minTop, float minBottom)
    {
        var content = Sanitize(total) - Sanitize(gap);
        var desired = !IsAuto(userTop) ? userTop
            : Sanitize(topNatural) > 0f ? topNatural
            : content;
        var top = Clamp(desired, content, minTop, minBottom);
        return (top, MathF.Max(MinPane, content - top));
    }

    /// <summary>拖拉上下分界後的上塊高度（像素），夾在最小高度之間；拖到頂端以上也不會變成「自動」。</summary>
    public static float TopFromDrag(float newTop, float total, float gap, float minTop, float minBottom)
    {
        var content = Sanitize(total) - Sanitize(gap);
        return Clamp(float.IsFinite(newTop) ? newTop : minTop, content, minTop, minBottom);
    }

    /// <summary>
    /// 主視窗最小尺寸：寬＝外框＋顯示中的欄最小寬（兩欄都顯示再加拖拉條），兩欄都藏時用右欄最小寬放提示與按鈕；
    /// 高＝外框（標題列、選單列、警示列、內距）＋區塊最小高。兩者都 ≥ <see cref="MinPane"/>。
    /// </summary>
    public static (float Width, float Height) MinWindow(bool showLeft, bool showRight, float minLeft, float minRight, float gap, float chromeW, float chromeH, float minPaneH)
    {
        var panes = showLeft && showRight ? Sanitize(minLeft) + Sanitize(gap) + Sanitize(minRight)
            : showLeft ? Sanitize(minLeft)
            : Sanitize(minRight);
        var w = Sanitize(chromeW) + panes;
        var h = Sanitize(chromeH) + Sanitize(minPaneH);
        return (MathF.Max(MinPane, float.IsFinite(w) ? w : MinPane), MathF.Max(MinPane, float.IsFinite(h) ? h : MinPane));
    }

    /// <summary>單一可拖高度（例如成員清單）：設計像素夾在 [min, max]；存的值損毀時用 <paramref name="fallback"/>。</summary>
    public static float ClampDesign(float stored, float min, float max, float fallback)
    {
        var v = float.IsFinite(stored) && stored > 0f ? stored : fallback;
        var lo = MathF.Max(MinPane, Sanitize(min));
        var hi = MathF.Max(lo, Sanitize(max));
        return MathF.Min(MathF.Max(v, lo), hi);
    }

    /// <summary>目前字級下的像素換回出廠字級（16 px）的設計像素；比例 ≤ 0 時原值回傳。</summary>
    public static float ToDesign(float px, float fontScale) => fontScale > 0f && float.IsFinite(fontScale) ? px / fontScale : px;

    /// <summary>拖拉條寬／高：至少 <paramref name="minHit"/>，也至少 1。</summary>
    public static float BarThickness(float natural, float minHit) => MathF.Max(MinPane, MathF.Max(Sanitize(natural), Sanitize(minHit)));

    /// <summary>
    /// 判定區往相鄰子視窗裡伸多少（蓋住它的邊框）：想要 <paramref name="wanted"/>，
    /// 但不超過子視窗內距的一半，免得蓋到子視窗裡的第一個項目；結果 ≥ 0。
    /// </summary>
    public static float HitExtend(float wanted, float childPadding) => MathF.Min(Sanitize(wanted), Sanitize(childPadding) * 0.5f);

    /// <summary>
    /// 把 <paramref name="desired"/> 夾在 [minA, content－minB]；兩個最小值加起來放不下時按最小值比例分，
    /// 結果一律落在 [1, content－1]（content 太小時為 1）。
    /// </summary>
    /// <remarks>刻意不用 Math.Clamp：極大值的浮點捨入會讓下限大於上限，Math.Clamp 會擲例外（每幀擲＝視窗壞掉）。</remarks>
    private static float Clamp(float desired, float content, float minA, float minB)
    {
        if (content <= 2 * MinPane) return MinPane;
        minA = MathF.Max(MinPane, Sanitize(minA));
        minB = MathF.Max(MinPane, Sanitize(minB));
        var hi = content - minB;
        var a = hi < minA
            ? content * (minA / (minA + minB))
            : MathF.Min(MathF.Max(float.IsFinite(desired) ? desired : minA, minA), hi);
        if (!float.IsFinite(a)) a = content * 0.5f;
        return MathF.Min(MathF.Max(a, MinPane), content - MinPane);
    }

    private static float Sanitize(float v) => float.IsFinite(v) && v > 0f ? v : 0f;
}
