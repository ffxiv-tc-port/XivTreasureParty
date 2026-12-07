using System;

namespace XivTreasureParty.UI;

/// <summary>清單「操作」欄要顯示哪些按鈕；設定檔存的是各自的 bool，這裡只在畫面上組合。</summary>
[Flags]
internal enum ActionButtons
{
    None = 0,
    Complete = 1 << 0,
    Move = 1 << 1,
    Map = 1 << 2,
    Navigate = 1 << 3,
    Send = 1 << 4,
    Delete = 1 << 5,
    All = Complete | Move | Map | Navigate | Send | Delete,
}

/// <summary>藏寶圖清單表格的純計算，不碰 ImGui（探針直接編這個檔）。</summary>
internal static class ListLayout
{
    /// <summary>「操作」欄：使用者沒關、而且至少有一顆按鈕要顯示才畫。</summary>
    public static bool ActionsColumnVisible(bool showColumn, ActionButtons buttons) => showColumn && (buttons & ActionButtons.All) != 0;

    /// <summary>
    /// 「操作」欄寬：全部按鈕都顯示時＝<paramref name="allWidth"/>（和舊版一樣），
    /// 只顯示部分時按按鈕自然寬度等比縮；量不到自然寬度時回 <paramref name="allWidth"/>。結果 ≥ 1。
    /// </summary>
    public static float ActionsColumnWidth(float allWidth, float naturalAll, float naturalShown)
    {
        var all = float.IsFinite(allWidth) && allWidth > 1f ? allWidth : 1f;
        if (!float.IsFinite(naturalAll) || naturalAll <= 0f || !float.IsFinite(naturalShown) || naturalShown <= 0f)
            return all;
        return MathF.Max(1f, MathF.Min(all, all * naturalShown / naturalAll));
    }

    /// <summary>
    /// 清單表格的 ID 鍵。ImGui 只在新 ID 的第一幀讀 TableSetupColumn 給的初始欄寬，之後由使用者拖拉決定，
    /// 所以鍵只跟「需要重新初始化」的東西有關：載入批次、還原次數、字級、欄組成。存下的權重不在鍵裡（存檔不會把表格重設）。
    /// </summary>
    public static int TableKey(int salt, int generation, float fontSize, ReadOnlySpan<int> columns)
    {
        var hash = new HashCode();
        hash.Add(salt);
        hash.Add(generation);
        hash.Add(float.IsFinite(fontSize) ? MathF.Round(fontSize * 4f) : 0f);
        hash.Add(columns.Length);
        foreach (var c in columns)
            hash.Add(c);
        return hash.ToHashCode();
    }

    /// <summary>可拖欄的初始權重：存的值有限且 &gt; 0 才用，否則用預設。ImGui 只在表格初始化那一幀讀它。</summary>
    public static float InitWeight(float stored, float fallback) =>
        float.IsFinite(stored) && stored > 0f ? stored : fallback;

    /// <summary>
    /// 量到的欄寬換成要存的權重：各欄佔可拖欄總寬的比例 × 這幾欄預設權重的和（存的值和預設同一個量級）。
    /// 寬度有任何一個非有限數或 ≤ 0、或欄數對不上時回 false、不寫 <paramref name="weights"/>。
    /// </summary>
    public static bool TryWeightsFromWidths(ReadOnlySpan<float> widths, ReadOnlySpan<float> defaults, Span<float> weights)
    {
        if (widths.Length == 0 || widths.Length != defaults.Length || weights.Length < widths.Length)
            return false;
        float sum = 0f, defSum = 0f;
        for (var i = 0; i < widths.Length; i++)
        {
            if (!float.IsFinite(widths[i]) || widths[i] <= 0f) return false;
            sum += widths[i];
            defSum += float.IsFinite(defaults[i]) && defaults[i] > 0f ? defaults[i] : 1f;
        }
        for (var i = 0; i < widths.Length; i++)
            weights[i] = widths[i] / sum * defSum;
        return true;
    }

    /// <summary>
    /// 兩組欄寬的「比例」差到 <paramref name="minPixels"/> 像素以上才算使用者拖過；
    /// 只縮放視窗時可拖欄按權重等比變動，比例只差捨入的 1 像素，不算。
    /// </summary>
    public static bool ProportionsChanged(ReadOnlySpan<float> now, ReadOnlySpan<float> before, float minPixels)
    {
        if (now.Length != before.Length || now.Length < 2)
            return false;
        float sumNow = 0f, sumBefore = 0f;
        for (var i = 0; i < now.Length; i++)
        {
            if (!float.IsFinite(now[i]) || !float.IsFinite(before[i]) || now[i] <= 0f || before[i] <= 0f) return false;
            sumNow += now[i];
            sumBefore += before[i];
        }
        for (var i = 0; i < now.Length; i++)
            if (MathF.Abs(now[i] / sumNow - before[i] / sumBefore) * sumNow >= minPixels)
                return true;
        return false;
    }
}

/// <summary>
/// 表格欄寬「放開才存」：滑鼠沒按著時每幀記下欄寬當基準，按著時凍結；放開那一幀和基準比，比例變了才要存。
/// 只認「在表格裡按下、表格總寬沒變」的那一次放開：拖主視窗分割或視窗邊緣時可拖欄被擠到最小寬，比例也會變，那不是使用者調欄寬。
/// 欄組成（layoutKey）一變就重設基準、不存：在選單勾掉一欄的那一下放開不會被當成拖過欄寬。
/// </summary>
internal sealed class ColumnResizeWatcher
{
    public const int MaxColumns = 8;
    public const float MinPixels = 2f;

    private readonly float[] _baseline = new float[MaxColumns];
    private int _count = -1;
    private int _key;
    private float _tableWidth;
    private bool _pressInTable;

    /// <summary>
    /// 每幀量完欄寬後呼叫一次；回 true＝這一幀要存。
    /// <paramref name="mouseClicked"/>＝這一幀剛按下，<paramref name="mouseInTable"/>＝滑鼠在表格範圍內。
    /// </summary>
    public bool Update(ReadOnlySpan<float> widths, int layoutKey, float tableWidth,
        bool mouseClicked, bool mouseInTable, bool mouseDown, bool mouseReleased)
    {
        if (mouseClicked)
            _pressInTable = mouseInTable;
        if (widths.Length > MaxColumns)
        {
            _count = -1;
            return false;
        }
        if (_count != widths.Length || _key != layoutKey)
        {
            Capture(widths, layoutKey, tableWidth);
            return false;
        }
        var save = mouseReleased && _pressInTable
            && float.IsFinite(tableWidth) && MathF.Abs(tableWidth - _tableWidth) < 0.5f
            && ListLayout.ProportionsChanged(widths, _baseline.AsSpan(0, _count), MinPixels);
        if (!mouseDown)
            Capture(widths, layoutKey, tableWidth);
        return save;
    }

    /// <summary>表格換了一份（還原預設）時呼叫，下一幀重新取基準。</summary>
    public void Forget() => _count = -1;

    private void Capture(ReadOnlySpan<float> widths, int layoutKey, float tableWidth)
    {
        widths.CopyTo(_baseline);
        _count = widths.Length;
        _key = layoutKey;
        _tableWidth = tableWidth;
    }
}
