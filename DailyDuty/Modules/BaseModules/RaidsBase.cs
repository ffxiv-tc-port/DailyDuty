using System.Collections.Generic;
using System.Linq;
using DailyDuty.Classes;
using DailyDuty.Localization;
using DailyDuty.Models;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;

namespace DailyDuty.Modules.BaseModules;

public class RaidsConfig : ModuleTaskConfig<ContentFinderCondition> {
	public bool ClickableLink = true;
	
	protected override void DrawModuleConfig() {
		ConfigChanged |= ImGui.Checkbox(Strings.ClickableLink, ref ClickableLink);
		
		ImGui.Dummy(UiScale.Px(5.0f, 5.0f));
		
		base.DrawModuleConfig();
	}
}

public abstract unsafe class RaidsBase : Modules.WeeklyTask<ModuleTaskData<ContentFinderCondition>, RaidsConfig, ContentFinderCondition> {
	protected override ModuleStatus GetModuleStatus() {
		if (!HasTrackedTasks()) return ModuleStatus.Unknown;

		return IncompleteTaskCount == 0 ? ModuleStatus.Complete : ModuleStatus.Incomplete;
	}
	private static AgentContentsFinder* Agent => AgentContentsFinder.Instance();
	
	public override bool HasClickableLink => Config.ClickableLink;

	protected abstract List<ContentFinderCondition> RaidDuties { get; set; }

	protected RaidsBase() {
		Service.GameInventory.ItemAdded += OnItemEvent;
		Service.GameInventory.ItemChanged += OnItemEvent;
	}

	public override void Dispose() {
		Service.GameInventory.ItemAdded -= OnItemEvent;
		Service.GameInventory.ItemChanged -= OnItemEvent;
	}

	protected override void UpdateTaskLists() {
		CheckForDutyListUpdate(RaidDuties);
	}

	public override void Update() {
		if (Agent is not null && Agent->IsAgentActive()) {
			var selectedDuty = Agent->SelectedDuty.Id;
			var task = Data.TaskData.FirstOrDefault(task => task.RowId == selectedDuty);
			var numRewards = Agent->NumCollectedRewards;
            
			if (task is not null && task.CurrentCount != numRewards) {
				task.CurrentCount = numRewards;
				DataChanged = true;
			}
		}
        
		base.Update();
	}

	public override void Reset() {
		Data.TaskData.Reset();
        
		base.Reset();
	}

	private void OnItemEvent(GameInventoryEvent type, InventoryEventArgs data) {
		// If the item event is not for main inventory, we don't care.
		if (data.Item.ContainerType is not (GameInventoryType.Inventory1 or GameInventoryType.Inventory2 or GameInventoryType.Inventory3 or GameInventoryType.Inventory4)) return;
		
		// If we are not in a tracked zone, return
		if (GetDataForCurrentZone() is not { } trackedRaid) return;

		// If we can't get the exd data for this item, return
		// ⚠️ data.Item.ItemId 是「已套用旗標」的原始 id：HQ 會 +1,000,000、收藏品 +500,000
		//    （正規化過的那顆叫 BaseItemId），在 Item 表裡查不到，所以用 TryGetRow、查不到就跳過（計數不變）。
		//    ⚠️ 不可改用 BaseItemId：那會讓 HQ 製作裝備開始被算進掉落計數
		//    （ItemUICategory 34~38 會命中），屬於回退既有行為。
		if (!Service.DataManager.GetExcelSheet<Item>().TryGetRow(data.Item.ItemId, out var item)) return;
		if (item.RowId is 0) return;
		
		Service.Log.Debug($"InventoryEvent: {type}: {item.Name}");

		// If the item is a limited type that we care about, increment the current count
		switch (item.ItemUICategory.RowId) {
			case 34: // Head
			case 35: // Body
			case 36: // Legs
			case 37: // Hands
			case 38: // Feet
			case 61 when item.ItemAction.RowId == 0: // Miscellany with no itemAction
				trackedRaid.CurrentCount += 1;
				DataChanged = true;
				break;
		}
	}
    
	private LuminaTaskData<ContentFinderCondition>? GetDataForCurrentZone()
		=> Data.TaskData.FirstOrDefault(task => task.RowId == GameMain.Instance()->CurrentContentFinderConditionId);

	/// <summary>列號集合與副本清單不同（多或少都算；不看順序與重複）。</summary>
	private static bool RowsDiffer(IEnumerable<uint> rowIds, ICollection<ContentFinderCondition> dutyList) {
		var rows = rowIds.ToHashSet();
		return !rows.SetEquals(dutyList.Select(duty => duty.RowId));
	}

	private void CheckForDutyListUpdate(List<ContentFinderCondition> dutyList) {
		var dataStale = RowsDiffer(Data.TaskData.Select(task => task.RowId), dutyList) || Config.TaskConfig.Count is 0 || Data.TaskData.Count is 0;
		// 只有設定過期＝複製了別的角色、清單變動前存的設定；資料照舊，只重建設定。
		var configStale = !dataStale && RowsDiffer(Config.TaskConfig.Select(task => task.RowId), dutyList);
		if (!dataStale && !configStale) return;

		RebuildConfig(dutyList);
		if (dataStale) {
			Data.TaskData.Clear();
			foreach (var duty in dutyList) {
				Data.TaskData.Add(new LuminaTaskData<ContentFinderCondition> {
					RowId = duty.RowId,
					Complete = false,
					CurrentCount = 0,
				});
			}
		}

		// 全部加完才各存一次（每次存都是整份重寫）；清單為空時一筆都沒加，不存。
		// 先設定後資料：兩份都過期時，存到一半中斷也只會剩「只有設定過期」，下次登入照樣重建。
		if (dutyList.Count > 0) {
			SaveConfig();
			if (dataStale) SaveData();
		}
	}

	/// <summary>照副本清單重建設定；仍在清單裡的列保留勾選與目標數，新列預設不勾。</summary>
	private void RebuildConfig(List<ContentFinderCondition> dutyList) {
		var previous = new Dictionary<uint, LuminaTaskConfig<ContentFinderCondition>>();
		foreach (var task in Config.TaskConfig) previous.TryAdd(task.RowId, task);

		Config.TaskConfig.Clear();
		foreach (var duty in dutyList) {
			var kept = previous.GetValueOrDefault(duty.RowId);
			Config.TaskConfig.Add(new LuminaTaskConfig<ContentFinderCondition> {
				RowId = duty.RowId,
				Enabled = kept?.Enabled ?? false,
				TargetCount = kept?.TargetCount ?? 0,
			});
		}
	}
}