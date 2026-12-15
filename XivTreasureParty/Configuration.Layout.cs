namespace XivTreasureParty;

// 主視窗「顯示項目」與分割位置。
// 契約：舊設定檔缺這些鍵時沿用屬性初始式＝全部顯示、分割照舊版排法（Dalamud 的 Newtonsoft 載入不覆寫缺的鍵）。
// 分割只存比例或出廠字級（16 px）下的設計像素，不存縮放後的像素，字級改了才不會越存越偏。
public partial class Configuration
{
    public bool ShowConnectionRow { get; set; } = true;
    public bool ShowNicknameRow { get; set; } = true;
    public bool ShowPartySection { get; set; } = true;
    public bool ShowMemberList { get; set; } = true;
    public bool ShowAdvancedSection { get; set; } = true;
    public bool ShowAddTreasure { get; set; } = true;

    public bool ShowListSettings { get; set; } = true;
    public bool ShowRouteBar { get; set; } = true;
    public bool ShowTreasureTable { get; set; } = true;

    public bool ShowColumnOrder { get; set; } = true;
    public bool ShowColumnGrade { get; set; } = true;
    public bool ShowColumnPlayer { get; set; } = true;
    public bool ShowColumnNote { get; set; } = true;
    public bool ShowColumnActions { get; set; } = true;

    public bool ShowActionComplete { get; set; } = true;
    public bool ShowActionMove { get; set; } = true;
    public bool ShowActionMap { get; set; } = true;
    public bool ShowActionNavigate { get; set; } = true;
    public bool ShowActionSend { get; set; } = true;
    public bool ShowActionDelete { get; set; } = true;

    /// <summary>左欄佔兩欄可用寬的比例；≤ 0＝自動（max(260 依字級, 38%)）。</summary>
    public float LeftColumnRatio { get; set; }

    /// <summary>左欄上塊（隊伍）高度，設計像素；≤ 0＝自動（隊伍內容多高就多高，新增藏寶圖接在下面）。</summary>
    public float LeftTopHeight { get; set; }

    /// <summary>成員清單高度，設計像素。</summary>
    public float MemberListHeight { get; set; } = DefaultMemberListHeight;

    public const float DefaultMemberListHeight = 120f;

    /// <summary>清單可拖三欄的權重；≤ 0＝預設（2／1.2／1.2）。只在清單表格初始化時讀。</summary>
    public float ColumnWeightLocation { get; set; }
    public float ColumnWeightPlayer { get; set; }
    public float ColumnWeightNote { get; set; }

    // 以下是方法不是屬性：設定檔會序列化所有公開屬性，衍生值不該進檔。
    public bool AnyPartyPaneSection() => ShowConnectionRow || ShowNicknameRow || ShowPartySection || ShowMemberList || ShowAdvancedSection;
    public bool AnyLeftSection() => AnyPartyPaneSection() || ShowAddTreasure;
    public bool AnyRightSection() => ShowListSettings || ShowRouteBar || ShowTreasureTable;

    internal UI.ActionButtons ActionButtonMask() =>
        (ShowActionComplete ? UI.ActionButtons.Complete : 0)
        | (ShowActionMove ? UI.ActionButtons.Move : 0)
        | (ShowActionMap ? UI.ActionButtons.Map : 0)
        | (ShowActionNavigate ? UI.ActionButtons.Navigate : 0)
        | (ShowActionSend ? UI.ActionButtons.Send : 0)
        | (ShowActionDelete ? UI.ActionButtons.Delete : 0);

    /// <summary>被隱藏的區塊與欄位數（給選單標題提示）。</summary>
    public int HiddenItemCount() =>
        Hidden(ShowConnectionRow) + Hidden(ShowNicknameRow) + Hidden(ShowPartySection) + Hidden(ShowMemberList)
        + Hidden(ShowAdvancedSection) + Hidden(ShowAddTreasure)
        + Hidden(ShowListSettings) + Hidden(ShowRouteBar) + Hidden(ShowTreasureTable)
        + Hidden(ShowColumnOrder) + Hidden(ShowColumnGrade) + Hidden(ShowColumnPlayer) + Hidden(ShowColumnNote) + Hidden(ShowColumnActions)
        + Hidden(ShowActionComplete) + Hidden(ShowActionMove) + Hidden(ShowActionMap) + Hidden(ShowActionNavigate)
        + Hidden(ShowActionSend) + Hidden(ShowActionDelete);

    private static int Hidden(bool shown) => shown ? 0 : 1;

    public void ShowAllItems()
    {
        ShowConnectionRow = ShowNicknameRow = ShowPartySection = ShowMemberList = ShowAdvancedSection = ShowAddTreasure = true;
        ShowListSettings = ShowRouteBar = ShowTreasureTable = true;
        ShowColumnOrder = ShowColumnGrade = ShowColumnPlayer = ShowColumnNote = ShowColumnActions = true;
        ShowActionComplete = ShowActionMove = ShowActionMap = ShowActionNavigate = ShowActionSend = ShowActionDelete = true;
    }

    public void ResetColumnWeights() => ColumnWeightLocation = ColumnWeightPlayer = ColumnWeightNote = 0f;

    public void ResetSplits()
    {
        LeftColumnRatio = 0f;
        LeftTopHeight = 0f;
        MemberListHeight = DefaultMemberListHeight;
    }
}
