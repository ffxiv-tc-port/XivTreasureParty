using System;
using Dalamud.Game;

namespace XivTreasureParty.Game;

/// <summary>
/// 載入時核對特徵碼解出的位址「長得像不像」預期的函式／資料，命中錯處時讓功能停用而不是呼叫或 hook 下去。
/// </summary>
/// <remarks>
/// 契約：只讀落在模組 <c>.text</c> 範圍內的程式碼位元組，範圍外一律回 false、不解參。
/// Dalamud 的掃描器是副本時讀副本（<c>.text</c> 取自磁碟上的執行檔，不受別的插件 hook 影響）；不是副本才讀行程內的 <c>.text</c>。
/// 這裡的形狀常數與 <c>~/.claude/tools/fleet/xtp_sig_count.py</c> 同一套，改一邊要改另一邊。
/// </remarks>
internal static unsafe class CodeShape
{
    public static bool TryReadText(ISigScanner scanner, nint address, Span<byte> dest)
    {
        var moduleBase = scanner.Module.BaseAddress;
        var rel = (long)address - (long)moduleBase;
        var textStart = scanner.TextSectionOffset;
        var textEnd = textStart + scanner.TextSectionSize;
        if (rel < textStart || rel + dest.Length > textEnd)
            return false;

        new ReadOnlySpan<byte>((byte*)(scanner.SearchBase + (nint)rel), dest.Length).CopyTo(dest);
        return true;
    }

    /// <summary><paramref name="address"/> 開頭的位元組符合 <paramref name="pattern"/>（IDA 格式，<c>??</c> 為萬用）。</summary>
    public static bool MatchesAt(ISigScanner scanner, nint address, string pattern)
    {
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Span<byte> buf = stackalloc byte[parts.Length];
        if (!TryReadText(scanner, address, buf))
            return false;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "??") continue;
            if (buf[i] != Convert.ToByte(parts[i], 16)) return false;
        }
        return true;
    }

    /// <summary><paramref name="callSite"/> 是 <c>E8 rel32</c> 且目標落在 <c>.text</c> 內時回 true。</summary>
    public static bool TryCallTarget(ISigScanner scanner, nint callSite, out nint target)
    {
        target = 0;
        Span<byte> buf = stackalloc byte[5];
        if (!TryReadText(scanner, callSite, buf) || buf[0] != 0xE8)
            return false;
        var candidate = callSite + 5 + BitConverter.ToInt32(buf[1..]);
        if (!TryReadText(scanner, candidate, buf[..1]))
            return false;
        target = candidate;
        return true;
    }

    public static bool InData(ISigScanner scanner, nint address)
    {
        var rel = (long)address - (long)scanner.Module.BaseAddress;
        return rel >= scanner.DataSectionOffset && rel < scanner.DataSectionOffset + scanner.DataSectionSize;
    }
}
