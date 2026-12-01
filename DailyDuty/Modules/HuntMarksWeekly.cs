using System;
using DailyDuty.Classes;
using DailyDuty.Localization;
using DailyDuty.Models;
using DailyDuty.Modules.BaseModules;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using KamiLib.Classes;
using Lumina.Excel.Sheets;

namespace DailyDuty.Modules;

public class HuntMarksWeekly : HuntMarksBase {
	public override ModuleName ModuleName => ModuleName.HuntMarksWeekly;

	public override ModuleType ModuleType => ModuleType.Weekly;

	/// <summary>Only the elite bill names a single mark, so only it can offer the patrol.</summary>
	protected override bool SupportsTargetAssist => true;

	protected override bool SupportsAutoContinue => true;

	public override DateTime GetNextReset() => Time.NextWeeklyReset() + TimeSpan.FromMinutes(1);

	protected override void UpdateTaskLists() {
		var luminaUpdater = new LuminaTaskUpdater<MobHuntOrderType>(this, order => order.Type is 2);
		luminaUpdater.UpdateConfig(Config.TaskConfig);
		luminaUpdater.UpdateData(Data.TaskData);
	}

	protected override void DrawAssistSettings() {
		var config = System.HuntAssistConfig;
		var configChanged = false;

		ImGuiTweaks.Header(Strings.HuntAssistPatrolSettings);
		using var indent = ImRaii.PushIndent();

		configChanged |= ImGui.Checkbox(Strings.HuntChainToggle, ref config.AutoContinueNextBill);
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(Strings.HuntChainToggleHelp);

		configChanged |= ImGui.Checkbox(Strings.HuntAutoAcceptToggle, ref config.AutoAcceptBill);
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(Strings.HuntAutoAcceptToggleHelp);

		configChanged |= ImGui.Checkbox(Strings.HuntAssistUseFlying, ref config.UseFlying);

		configChanged |= ImGui.Checkbox(Strings.HuntAssistYieldToInput, ref config.YieldToManualInput);
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(Strings.HuntAssistYieldToInputHelp);

		ImGui.TextUnformatted(Strings.HuntAssistDetectionRadius);
		ImGuiComponents.HelpMarker(Strings.HuntAssistDetectionRadiusHelp);

		var radius = config.DetectionRadius;
		ImGuiTweaks.SetFullWidth();
		if (ImGui.SliderFloat("##DetectionRadius", ref radius, HuntAssistConfig.MinimumDetectionRadius, HuntAssistConfig.MaximumDetectionRadius, "%.0f")) {
			config.DetectionRadius = radius;
		}

		// SliderFloat reports true every frame while dragging - only persist once it settles.
		if (ImGui.IsItemDeactivatedAfterEdit()) configChanged = true;

		ImGui.TextUnformatted(Strings.HuntAssistPatrolRepeat);
		ImGuiComponents.HelpMarker(Strings.HuntAssistPatrolRepeatHelp);

		var repeatRounds = config.PatrolRepeatRounds;
		ImGuiTweaks.SetFullWidth();
		if (ImGui.SliderInt("##PatrolRepeatRounds", ref repeatRounds, 0, HuntAssistConfig.MaximumPatrolRepeatRounds)) {
			config.PatrolRepeatRounds = repeatRounds;
		}

		if (ImGui.IsItemDeactivatedAfterEdit()) configChanged = true;

		configChanged |= ImGui.Checkbox(Strings.HuntAssistPatrolAfterZone, ref config.PatrolAfterZoneTeleport);
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(Strings.HuntAssistPatrolAfterZoneHelp);

		configChanged |= ImGui.Checkbox(Strings.HuntAssistApproachTarget, ref config.ApproachFoundTarget);
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(Strings.HuntAssistApproachTargetHelp);

		configChanged |= ImGui.Checkbox(Strings.HuntAutoEngageToggle, ref config.AutoEngageTarget);
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(Strings.HuntAutoEngageToggleHelp);

		ImGui.TextUnformatted(Strings.HuntAssistApproachDistance);
		ImGuiComponents.HelpMarker(Strings.HuntAssistApproachDistanceHelp);

		var approachDistance = config.ApproachDistance;
		ImGuiTweaks.SetFullWidth();
		if (ImGui.SliderFloat("##ApproachDistance", ref approachDistance, HuntAssistConfig.MinimumApproachDistance, HuntAssistConfig.MaximumApproachDistance, "%.0f")) {
			config.ApproachDistance = approachDistance;
		}

		if (ImGui.IsItemDeactivatedAfterEdit()) configChanged = true;

		if (configChanged) config.Save();
	}
}
