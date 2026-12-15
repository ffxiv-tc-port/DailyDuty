using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using DailyDuty.Classes;
using DailyDuty.Localization;
using DailyDuty.Models;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel;

namespace DailyDuty.Modules.BaseModules;

public enum ModuleType {
    [Description("Daily")]
    Daily,
    
    [Description("Weekly")]
    Weekly,
    
    [Description("Special")]
    Special,
}

public class ModuleTaskData<T> : ModuleData where T : struct, IExcelRow<T> {
    public LuminaTaskDataList<T> TaskData = [];

    protected override void DrawModuleData()
        => TaskData.Draw();
}

public class ModuleTaskConfig<T> : ModuleConfig where T : struct, IExcelRow<T> {
    public LuminaTaskConfigList<T> TaskConfig = [];

    protected override void DrawModuleConfig() {
        ConfigChanged |= TaskConfig.Draw();
    }
}

public static class Modules {
    public abstract class Daily<T, TU> : Module<T, TU> where T : ModuleData, new() where TU : ModuleConfig, new() {
        public override ModuleType ModuleType => ModuleType.Daily;

        public override DateTime GetNextReset() 
            => Time.NextDailyReset();
    }

    public abstract class Weekly<T, TU> : Module<T, TU> where T : ModuleData, new() where TU : ModuleConfig, new() {
        public override ModuleType ModuleType => ModuleType.Weekly;
        
        public override DateTime GetNextReset()
            => Time.NextWeeklyReset();
    }

    public abstract class Special<T, TU> : Module<T, TU> where T : ModuleData, new() where TU : ModuleConfig, new() {
        public override ModuleType ModuleType => ModuleType.Special;
    }

    public abstract class DailyTask<T, TU, TV> : Daily<T, TU> where T : ModuleTaskData<TV>, new() where TU : ModuleTaskConfig<TV>, new() where TV : struct, IExcelRow<TV> {
        public override bool HasTooltip => true;
        
        public override string TooltipText { get; protected set; } = string.Empty;

        protected int IncompleteTaskCount;

        /// <summary>設定裡有沒有選任何一項要追蹤。一項都沒選時模組回 Unknown，不回 Complete。</summary>
        protected bool HasTrackedTasks() => AnyTaskTracked(Config.TaskConfig);

        protected override bool NothingSelectedToTrack => !HasTrackedTasks();

        protected override void UpdateTaskData() {
            IncompleteTaskCount = GetIncompleteCount(Config.TaskConfig, Data.TaskData);
            TooltipText = string.Join("\n", GetIncompleteRows(ModuleName, Config.TaskConfig, Data.TaskData));
            System.TodoListController.Refresh();
        }

        public override void DrawData() {
            DrawNoneTrackedHint(HasTrackedTasks());
            base.DrawData();
        }
    }

    public abstract class WeeklyTask<T, TU, TV> : Weekly<T, TU> where T : ModuleTaskData<TV>, new() where TU : ModuleTaskConfig<TV>, new() where TV : struct, IExcelRow<TV> {
        public override bool HasTooltip => true;
        
        public override string TooltipText { get; protected set; } = string.Empty;

        protected int IncompleteTaskCount;

        /// <summary>設定裡有沒有選任何一項要追蹤。一項都沒選時模組回 Unknown，不回 Complete。</summary>
        protected bool HasTrackedTasks() => AnyTaskTracked(Config.TaskConfig);

        protected override bool NothingSelectedToTrack => !HasTrackedTasks();

        protected override void UpdateTaskData() {
            IncompleteTaskCount = GetIncompleteCount(Config.TaskConfig, Data.TaskData);
            TooltipText = string.Join("\n", GetIncompleteRows(ModuleName, Config.TaskConfig, Data.TaskData));
            System.TodoListController.Refresh();
        }

        public override void DrawData() {
            DrawNoneTrackedHint(HasTrackedTasks());
            base.DrawData();
        }
    }

    public abstract class SpecialTask<T, TU, TV> : Special<T, TU> where T : ModuleTaskData<TV>, new() where TU : ModuleTaskConfig<TV>, new() where TV : struct, IExcelRow<TV> {
        public override bool HasTooltip => true;

        public override string TooltipText { get; protected set; } = string.Empty;
        
        protected int IncompleteTaskCount;

        /// <summary>設定裡有沒有選任何一項要追蹤。一項都沒選時模組回 Unknown，不回 Complete。</summary>
        protected bool HasTrackedTasks() => AnyTaskTracked(Config.TaskConfig);

        protected override bool NothingSelectedToTrack => !HasTrackedTasks();

        protected override void UpdateTaskData() {
            IncompleteTaskCount = GetIncompleteCount(Config.TaskConfig, Data.TaskData);
            TooltipText = string.Join("\n", GetIncompleteRows(ModuleName, Config.TaskConfig, Data.TaskData));
            System.TodoListController.Refresh();
        }
    }
    
    // 模組清單與狀態 IPC 每幀都可能讀到，所以不用 LINQ。
    private static bool AnyTaskTracked<TV>(LuminaTaskConfigList<TV> config) where TV : struct, IExcelRow<TV> {
        foreach (var task in config.ConfigList) {
            if (task.Enabled) return true;
        }

        return false;
    }

    // 狀態列只寫灰字「未知」；為什麼不知道、去哪裡補，放在資料頁最上面一眼看得到的地方。
    private static void DrawNoneTrackedHint(bool hasTrackedTasks) {
        if (hasTrackedTasks) return;

        using (ImRaii.PushColor(ImGuiCol.Text, KnownColor.Orange.Vector())) {
            ImGui.TextWrapped(Strings.TasksNoneTracked);
        }

        ImGui.Dummy(UiScale.Px(5.0f, 5.0f));
    }

    private static readonly ConcurrentDictionary<string, byte> LoggedMissingDataRows = new();

    private static int GetIncompleteCount<TV>(LuminaTaskConfigList<TV> config, LuminaTaskDataList<TV> data) where TV : struct, IExcelRow<TV>
        => CollectIncompleteTasks(config, data, null).Count;

    private static IEnumerable<string> GetIncompleteRows<TV>(ModuleName moduleName, LuminaTaskConfigList<TV> config, LuminaTaskDataList<TV> data) where TV : struct, IExcelRow<TV> {
        var tasks = CollectIncompleteTasks(config, data, missing => {
            if (LoggedMissingDataRows.TryAdd($"{moduleName}:{missing.RowId}", 0)) {
                Service.Log.Information($"[{moduleName}] 設定裡勾選的第 {missing.RowId} 列（{missing.Label()}）在資料裡沒有，當作未完成。設定 {config.Count} 列、資料 {data.Count} 列。");
            }
        });

        foreach (var task in tasks) yield return task.Label();
    }

    /// <summary>
    /// 以設定清單為準、照列號找資料；兩份清單對不上（跨版本殘留、複製別的角色的設定）也不擲。
    /// 資料裡沒有的已勾選列算未完成（待辦看得見），交給 <paramref name="onMissingData"/> 記錄。
    /// 兩份逐列一致時結果與照索引逐筆比對相同。
    /// </summary>
    private static List<LuminaTaskConfig<TV>> CollectIncompleteTasks<TV>(LuminaTaskConfigList<TV> config, LuminaTaskDataList<TV> data, Action<LuminaTaskConfig<TV>>? onMissingData) where TV : struct, IExcelRow<TV> {
        var aligned = config.Count == data.Count;
        for (var i = 0; aligned && i < config.Count; i++) {
            aligned = config.ConfigList[i].RowId == data.DataList[i].RowId;
        }

        Dictionary<uint, LuminaTaskData<TV>>? dataByRow = null;
        if (!aligned) {
            dataByRow = new Dictionary<uint, LuminaTaskData<TV>>(data.Count);
            foreach (var dataTask in data.DataList) {
                dataByRow.TryAdd(dataTask.RowId, dataTask);
            }
        }

        var incomplete = new List<LuminaTaskConfig<TV>>();
        for (var i = 0; i < config.Count; i++) {
            var configTask = config.ConfigList[i];
            if (!configTask.Enabled) continue;

            var dataTask = dataByRow is null ? data.DataList[i] : dataByRow.GetValueOrDefault(configTask.RowId);
            if (dataTask is null) {
                onMissingData?.Invoke(configTask);
                incomplete.Add(configTask);
                continue;
            }

            var isCountableTaskIncomplete = configTask.TargetCount != 0 && dataTask.CurrentCount < configTask.TargetCount;
            var isNonCountableTaskIncomplete = configTask.TargetCount == 0 && !dataTask.Complete;

            if (isCountableTaskIncomplete || isNonCountableTaskIncomplete) incomplete.Add(configTask);
        }

        return incomplete;
    }
}