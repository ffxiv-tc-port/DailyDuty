using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;

namespace DailyDuty.Modules;

/// <summary>
/// 任務搜尋器清單一列要上色時用到的指標。只依賴 ClientStructs，離線探針直接編譯這個檔。
/// 契約：每一跳在解參考之前判空、轉型成文字節點之前判節點型別；判不過回 false，呼叫端這一列不加工。
/// </summary>
/// <remarks>
/// 刻意不判 nodeList 長度：填充函式的參數裡沒有欄位數，索引 3／4 是任務搜尋器設定清單時自己排的欄位。
/// </remarks>
internal static unsafe class DutyListRow {
    public const int NameNodeIndex = 3;
    public const int LevelNodeIndex = 4;

    public static bool TryRead(
        AtkComponentListItemPopulator.ListItemInfo* listItemInfo,
        AtkResNode** nodeList,
        out uint rowNodeId,
        out CStringPointer name,
        out AtkTextNode* nameNode,
        out AtkTextNode* levelNode) {
        rowNodeId = 0;
        name = default;
        nameNode = null;
        levelNode = null;

        if (listItemInfo is null || nodeList is null) return false;

        var item = listItemInfo->ListItem;
        if (item is null) return false;

        var renderer = item->Renderer;
        if (renderer is null) return false;

        var owner = renderer->OwnerNode;
        if (owner is null) return false;

        if (item->StringValues.LongCount < 1) return false;
        var text = item->StringValues[0];
        if (!text.HasValue) return false;

        var nameRes = nodeList[NameNodeIndex];
        var levelRes = nodeList[LevelNodeIndex];
        if (nameRes is null || levelRes is null) return false;
        if (nameRes->Type is not NodeType.Text || levelRes->Type is not NodeType.Text) return false;

        rowNodeId = owner->NodeId;
        name = text;
        nameNode = (AtkTextNode*) nameRes;
        levelNode = (AtkTextNode*) levelRes;
        return true;
    }
}
