using System.Collections.Generic;

namespace DailyDuty.Models;

/// <summary>
///     一件收藏品對這個角色的狀態。
///     ⚠️ <see cref="Unknown" /> 刻意放在 0:record struct 的 <c>default</c> 會落在這裡,
///     而「不知道」是唯一在資訊上安全的預設值——把不知道畫成「已取得」或「未取得」都是說謊。
/// </summary>
public enum CollectableState {
    /// <summary>查不到這件道具的解鎖狀態(客戶端沒有這筆 Item row)。不能宣稱有、也不能宣稱沒有。</summary>
    Unknown = 0,

    /// <summary>確認尚未取得。</summary>
    Missing,

    /// <summary>確認已取得。</summary>
    Acquired,
}

public readonly record struct CollectableItemInfo(uint ItemId, byte Type, string Name, CollectableState State);

/// <summary>
///     一個副本的**完整**收藏品清單(不是缺口清單)。
///     一律帶著全部項目與各自的狀態(只帶缺口的話,全部取得時整份資訊就消失了),
///     顯示端要「只看缺的」或「全部都看」都由顯示端自己決定。
/// </summary>
public sealed class DutyCollectableInfo {
    public required uint CfcId { get; init; }
    public required string DutyName { get; init; }
    public required byte Level { get; init; }

    private readonly List<CollectableItemInfo> items = [];

    /// <summary>建立後不再增減：三個件數在設定這一刻算好，總表視窗每幀會讀好幾次。</summary>
    public required List<CollectableItemInfo> Items {
        get => items;
        init {
            items = value;
            foreach (var item in value) {
                switch (item.State) {
                    case CollectableState.Missing: MissingCount++; break;
                    case CollectableState.Acquired: AcquiredCount++; break;
                    default: UnknownCount++; break;
                }
            }
        }
    }

    public int Total => Items.Count;
    public int MissingCount { get; private init; }
    public int AcquiredCount { get; private init; }
    public int UnknownCount { get; private init; }
}
