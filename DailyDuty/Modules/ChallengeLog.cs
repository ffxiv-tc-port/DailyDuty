using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using DailyDuty.Classes;
using DailyDuty.Models;
using DailyDuty.Localization;
using DailyDuty.Modules.BaseModules;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.UI;
using Dalamud.Bindings.ImGui;
using KamiLib.Classes;
using KamiLib.Window.SelectionWindows;
using Lumina.Excel.Sheets;
using ClientStructs = FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace DailyDuty.Modules;

public class ChallengeLogConfig : ModuleTaskConfig<ContentsNote> {
    public bool EnableContentFinderWarning = true;
    public bool EnableWarningSound = true;
    
    public HashSet<uint> WarningEntries = [];
    
    protected override void DrawModuleConfig() {
        using var tabBar = ImRaii.TabBar("##SubOptionsTabBar");
        if (tabBar) {
            using (var entryTracking = ImRaii.TabItem($"{Strings.EntryTracking}##entryTracking")) {
                if (entryTracking) {
                    DrawEntryTrackingOptions();
                }
            }

            using (var dutyFinderWarningTab = ImRaii.TabItem($"{Strings.DutyFinderWarning}##dutyFinderFeature")) {
                if (dutyFinderWarningTab) {
                    DrawDutyFinderWarnings();
                }
            }
        }
    }

    private void DrawEntryTrackingOptions() {
        if (ImGui.Button(Strings.AddTasks, new Vector2(ImGui.GetContentRegionAvail().X, 24.0f * ImGuiHelpers.GlobalScale))) {
            System.WindowManager.AddWindow(new ContentsNoteSelectionWindow(Service.PluginInterface) {
                MultiSelectionCallback = selections => {
                    foreach (var selection in selections) {
                        var matchingTask = TaskConfig.ConfigList.FirstOrDefault(tasks => tasks.RowId == selection.RowId);
                        if (matchingTask is not null) {
                            matchingTask.Enabled = true;
                        }
                    }

                    ConfigChanged = true;
                },
            });
        }
        
        ImGui.Spacing();

        var enabledTasks = TaskConfig.ConfigList.Where(entry => entry.Enabled).ToList();

        foreach (var task in enabledTasks) {
            if (ImGuiTweaks.IconButtonWithSize(Service.PluginInterface.UiBuilder.IconFontFixedWidthHandle, FontAwesomeIcon.Trash, $"remove_task##{task.RowId}", ImGuiHelpers.ScaledVector2(24.0f))) {
                task.Enabled = false;
                ConfigChanged = true;
            }
            
            ImGui.SameLine();
            
            ImGui.Text(task.Label());
        }

        if (enabledTasks.Count == 0) {
            ImGuiTweaks.CenteredWarning(Strings.NoTasksTracked);
        }

        ImGui.Spacing();

        ImGuiTweaks.DisabledButton(Strings.ClearAll, () => {
            TaskConfig.ConfigList.ForEach(task => task.Enabled = false);
            ConfigChanged = true;
        });
    }

    private void DrawDutyFinderWarnings() {
        ConfigChanged |= ImGui.Checkbox(Strings.EnableDutyFinderWarnings, ref EnableContentFinderWarning);
        if (!EnableContentFinderWarning) return;

        ImGui.TextWrapped(Strings.DutyFinderWarningHelp);

        ImGui.Spacing();

        if (ImGui.Button(Strings.AddWarning, new Vector2(ImGui.GetContentRegionAvail().X, 24.0f * ImGuiHelpers.GlobalScale))) {
            System.WindowManager.AddWindow(new ContentsNoteSelectionWindow(Service.PluginInterface) {
                MultiSelectionCallback = selections => {
                    foreach (var selection in selections) {
                        WarningEntries.Add(selection.RowId);
                    }

                    ConfigChanged = true;
                },
            });
        }
        
        // 跨版本殘留、表裡已沒有的列以「?<id>」顯示，仍可刪除；不擲例外。
        var enabledWarnings = WarningEntries.Select(warning => (RowId: warning, Name: Service.DataManager.GetExcelSheet<ContentsNote>().GetRowOrDefault(warning)?.Name.ToString() ?? $"?{warning}")).ToList();
        
        foreach (var task in enabledWarnings) {
            if (ImGuiTweaks.IconButtonWithSize(Service.PluginInterface.UiBuilder.IconFontFixedWidthHandle, FontAwesomeIcon.Trash, $"remove_task##{task.RowId}", ImGuiHelpers.ScaledVector2(24.0f))) {
                WarningEntries.Remove(task.RowId);
                ConfigChanged = true;
            }
            
            ImGui.SameLine();
            
            ImGui.Text(task.Name);
        }

        if (enabledWarnings.Count == 0) {
            ImGuiTweaks.CenteredWarning(Strings.NoWarningsActive);
        }

        ImGui.Spacing();

        ImGuiTweaks.DisabledButton(Strings.ClearAll, () => {
            WarningEntries.Clear();
            ConfigChanged = true;
        });
    }
}

public unsafe class ChallengeLog : BaseModules.Modules.WeeklyTask<ModuleTaskData<ContentsNote>, ChallengeLogConfig, ContentsNote> {
    public override ModuleName ModuleName => ModuleName.ChallengeLog;
    
    public override bool HasClickableLink => true;
    
    public override PayloadId ClickableLinkPayloadId => PayloadId.OpenChallengeLog;
    
    private readonly Stopwatch warningThrottleTimer = new();

    protected override void UpdateTaskLists() {
        var luminaUpdater = new LuminaTaskUpdater<ContentsNote>(this, row => row.RequiredAmount is not 0);
        luminaUpdater.UpdateConfig(Config.TaskConfig);
        luminaUpdater.UpdateData(Data.TaskData);
    }

    public override void Update() {
        Data.TaskData.Update(ref DataChanged, rowId => ClientStructs.ContentsNote.Instance()->IsContentNoteComplete((int) rowId));

        base.Update();
    }

    public override void Load() {
        base.Load();
        
        Service.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ContentsFinder", OnContentsFinderOpen);
    }

    public override void Unload() {
        base.Unload();
        
        Service.AddonLifecycle.UnregisterListener(OnContentsFinderOpen);
    }

    private void OnContentsFinderOpen(AddonEvent type, AddonArgs args) {
        if (!Config.EnableContentFinderWarning) return;
        
        // Don't allow a warning more frequently than once every 5 mins
        if (warningThrottleTimer is { IsRunning: true, Elapsed.TotalSeconds: <= 300 }) {
            Service.Log.Info($"Suppressing Duty Finder Warning, time elapsed: {warningThrottleTimer.Elapsed} :: Unlocked at 5mins");
            return;
        }

        var anyWarningGenerated = false;

        foreach (var warningId in Config.WarningEntries) {
            var matchingTaskData = Data.TaskData.FirstOrDefault(task => task.RowId == warningId);
            if (matchingTaskData == null) continue;

            if (!matchingTaskData.Complete) {
                var taskName = Service.DataManager.GetExcelSheet<ContentsNote>().GetRowOrDefault(warningId)?.Name.ToString() ?? $"?{warningId}";
                
                StatusMessage.PrintTaggedMessage(string.Format(Strings.TaskStillIncomplete, taskName), ModuleName.ChallengeLog);
                anyWarningGenerated = true;
            }
        }

        if (anyWarningGenerated && Config.EnableWarningSound) {
            UIGlobals.PlayChatSoundEffect(11);
            warningThrottleTimer.Restart();
        }
    }

    public override void Reset() {
        Data.TaskData.Reset();
        
        base.Reset();
    }

    protected override ModuleStatus GetModuleStatus() {
        if (!HasTrackedTasks()) return ModuleStatus.Unknown;

        return IncompleteTaskCount is 0 ? ModuleStatus.Complete : ModuleStatus.Incomplete;
    }

    protected override StatusMessage GetStatusMessage() 
        => HasTrackedTasks() ? $"{IncompleteTaskCount} {Strings.TasksIncomplete}" : Strings.TasksNoneTracked;
}