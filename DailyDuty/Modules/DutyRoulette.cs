using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Numerics;
using DailyDuty.Classes;
using DailyDuty.Localization;
using DailyDuty.Models;
using DailyDuty.Modules.BaseModules;
using DailyDuty.Windows;
using Dalamud.Game.Addon.Events;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Hooking;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Bindings.ImGui;
using KamiLib.Classes;
using KamiLib.Extensions;
using KamiToolKit.Classes;
using KamiToolKit.Extensions;
using KamiToolKit.Nodes;
using Lumina.Excel.Sheets;
using InstanceContent = FFXIVClientStructs.FFXIV.Client.Game.UI.InstanceContent;
using SeStringBuilder = Lumina.Text.SeStringBuilder;

namespace DailyDuty.Modules;

public class DutyRouletteData : ModuleTaskData<ContentRoulette> {
    public int ExpertTomestones;
    public int ExpertTomestoneCap;
    public bool AtTomeCap;

    protected override void DrawModuleData() {
        DrawDataTable(
            (Strings.CurrentWeeklyTomestones, ExpertTomestones.ToString()),
            (Strings.WeeklyTomestoneLimit, ExpertTomestoneCap.ToString()),
            (Strings.AtWeeklyTomestoneLimit, AtTomeCap.ToString())
        );
        
        base.DrawModuleData();
    }
}

public class DutyRouletteConfig : ModuleTaskConfig<ContentRoulette> {
    public bool CompleteWhenCapped;
    public bool ClickableLink = true;
    public bool ColorContentFinder = true;
    public Vector4 CompleteColor = KnownColor.LimeGreen.Vector();
    public Vector4 IncompleteColor = KnownColor.OrangeRed.Vector();
    public bool ShowOpenDailyDutyButton = true;
    public bool ShowResetTimer = true;
    public Vector4 TimerColor = KnownColor.Black.Vector();
    
    protected override void DrawModuleConfig() {
        ConfigChanged |= ImGui.Checkbox(Strings.ClickableLink, ref ClickableLink);
        ConfigChanged |= ImGui.Checkbox(Strings.CompleteWhenTomeCapped, ref CompleteWhenCapped);
        ConfigChanged |= ImGui.Checkbox(Strings.ShowOpenDailyDutyButton, ref ShowOpenDailyDutyButton);

        ImGui.Spacing();

        ConfigChanged |= ImGui.Checkbox(Strings.ShowDailyResetTimerInDutyFinder, ref ShowResetTimer);

        if (ShowResetTimer) {
            ConfigChanged |= ImGuiTweaks.ColorEditWithDefault(Strings.TimerColor, ref TimerColor, ColorHelper.GetColor(7));
        }
        
        ImGui.Spacing();

        ConfigChanged |= ImGui.Checkbox(Strings.ColorDutyFinder, ref ColorContentFinder);
        
        if (ColorContentFinder) {
            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            ConfigChanged |= ImGuiTweaks.ColorEditWithDefault(Strings.CompleteColor, ref CompleteColor, KnownColor.LimeGreen.Vector());
            ConfigChanged |= ImGuiTweaks.ColorEditWithDefault(Strings.IncompleteColor, ref IncompleteColor, KnownColor.OrangeRed.Vector());
        }
        
        ImGui.Dummy(UiScale.Px(5.0f, 5.0f));
        
        base.DrawModuleConfig();
    }
}

public unsafe class DutyRoulette : BaseModules.Modules.DailyTask<DutyRouletteData, DutyRouletteConfig, ContentRoulette> {
    public override ModuleName ModuleName => ModuleName.DutyRoulette;

    public override bool HasClickableLink => Config.ClickableLink;
    
    public override PayloadId ClickableLinkPayloadId => PayloadId.OpenDutyFinderRoulette;

    public override bool HasTooltip => true;

    private TextNode? infoTextNode;
    private TextButtonNode? openDailyDutyButton;
    private TextNode? dailyResetTimer;

    private Hook<AtkComponentListItemPopulator.PopulateDelegate>? onDutyListPopulate;
    // 遊戲程式碼區的函式位址（不是物件指標），整個行程不變；用來判斷這次開窗能不能沿用上次建的 hook。
    private nint hookedPopulateAddress;
    private int contentsFinderOpenCount;
    private int populateHookCreateCount;
    private readonly List<uint> modifiedIndexes = [];
    
    public DutyRoulette() {
        Service.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ContentsFinder", OnContentsFinderSetup); 
        Service.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, "ContentsFinder", OnContentsFinderFinalize);
        
        System.ContentsFinderController.OnAttach += AttachNodes;
        System.ContentsFinderController.OnDetach += DetachNodes;
        System.ContentsFinderController.OnUpdate += OnContentFinderUpdate;
    }

    public override void Dispose() {
        Service.AddonLifecycle.UnregisterListener(OnContentsFinderSetup, OnContentsFinderFinalize);
        
        System.ContentsFinderController.OnAttach -= AttachNodes;
        System.ContentsFinderController.OnDetach -= DetachNodes;
        System.ContentsFinderController.OnUpdate -= OnContentFinderUpdate;
        
        onDutyListPopulate?.Dispose();
        
        base.Dispose();
    }
    
    // 🔴 這條鏈上要判空的有兩跳（AVE 攔不到，只能事前擋）：addon->DutyList 是純指標欄位，
    //    尚未建好時是 null；GetItemRendererByNodeId(6) 找不到就回 null（清單項目還沒填好時是常態）。
    //    args.GetAddon<T>() 本身不必判：具名 listener 在 Addon 為 null 時根本不會被叫到。
    //    失敗語意：記一行 Warning 後放棄掛 hook，本模組退成「不上色任務輪盤清單」，
    //    下次再開任務搜尋器會再觸發一次 PostSetup 重試。
    private void OnContentsFinderSetup(AddonEvent type, AddonArgs args) {
        var start = Stopwatch.GetTimestamp();
        contentsFinderOpenCount++;
        var addon = args.GetAddon<AddonContentsFinder>();

        var dutyList = addon->DutyList;
        if (dutyList is null) {
            Service.Log.Warning("[DutyRoulette] 任務搜尋器的清單元件尚未建立，本次不掛載清單填充 hook。");
            return;
        }

        var itemRenderer = dutyList->GetItemRendererByNodeId(6);
        if (itemRenderer is null) {
            Service.Log.Warning("[DutyRoulette] 找不到任務清單的項目算繪器（node 6），本次不掛載清單填充 hook。");
            return;
        }

        // Populator 是內嵌值型別（+0x128）不是二次指標，itemRenderer 非 null 即可安全取；
        // 但 Populate 本身是函式指標欄位，尚未安裝填充函式時是 null，交給 HookFromAddress 沒有意義。
        var populateMethod = itemRenderer->Populator.Populate;
        if (populateMethod is null) {
            Service.Log.Warning("[DutyRoulette] 任務清單項目算繪器沒有填充函式位址，本次不掛載清單填充 hook。");
            return;
        }

        var resolved = Stopwatch.GetTimestamp();

        // 建 hook 只在第一次（或位址變了）做：Dalamud 建 hook 時會立即組 log 字串，期間有 DLL 載入過就重抓整份
        // 模組清單（約 350 個模組、80～130 ms），每次開窗都建＝開窗那一幀卡住。關窗只停用，效果與釋放相同。
        var created = false;
        if (onDutyListPopulate is not { IsDisposed: false } || hookedPopulateAddress != (nint) populateMethod) {
            onDutyListPopulate?.Dispose();
            onDutyListPopulate = Service.Hooker.HookFromAddress<AtkComponentListItemPopulator.PopulateDelegate>(populateMethod, OnPopulateHook);
            hookedPopulateAddress = (nint) populateMethod;
            populateHookCreateCount++;
            created = true;
        }
        var hooked = Stopwatch.GetTimestamp();

        onDutyListPopulate?.Enable();

        var totalMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (totalMs >= SlowSetupLogMs) {
            Service.Log.Information($"[DutyRoulette] 任務搜尋器開啟處理耗時 {totalMs:F1} ms（取清單 {Stopwatch.GetElapsedTime(start, resolved).TotalMilliseconds:F1} ms、" +
                                    $"{(created ? "新建" : "沿用")} hook {Stopwatch.GetElapsedTime(resolved, hooked).TotalMilliseconds:F1} ms、啟用 {Stopwatch.GetElapsedTime(hooked).TotalMilliseconds:F1} ms；" +
                                    $"本次執行第 {contentsFinderOpenCount} 次開啟、共新建 hook {populateHookCreateCount} 次）。");
        }
    }

    private const double SlowSetupLogMs = 16.0;

    private void OnContentsFinderFinalize(AddonEvent type, AddonArgs args) {
        onDutyListPopulate?.Disable();
        modifiedIndexes.Clear();
    }

    // 遊戲自己的填充先做、我方上色在後：上色任何一步判不過或擲例外，只少這一列的顏色，不會讓整列沒填。
    private void OnPopulateHook(AtkUnitBase* unitBase, AtkComponentListItemPopulator.ListItemInfo* listItemInfo, AtkResNode** nodeList) {
        HookSafety.ExecuteSafe(() => onDutyListPopulate!.OriginalDisposeSafe(unitBase, listItemInfo, nodeList), Service.Log);
        HookSafety.ExecuteSafe(() => ColorDutyListRow(listItemInfo, nodeList), Service.Log);
    }

    private void ColorDutyListRow(AtkComponentListItemPopulator.ListItemInfo* listItemInfo, AtkResNode** nodeList) {
        if (!DutyListRow.TryRead(listItemInfo, nodeList, out var index, out var dutyNameText, out var dutyNameTextNode, out var levelTextNode)) return;

        // 🔴 用 CStringPointer.ExtractText() 而不是 ToString():後者把整段位元組當 UTF-8 直接解碼、不剝 SeString payload,
        //    而比對的另一端 roulette.Category.ExtractText() 是 Lumina 的解析器(payload 已剝掉)。
        //    兩端基準不同時比不中的後果是靜默的:dutyInfo 為 null → 該列不上色、也不會被當成隨機任務追蹤。
        var dutyName = dutyNameText.ExtractText();
        ContentRoulette? dutyInfo = GetRouletteByCategory().TryGetValue(dutyName, out var matched) ? matched : null;

        if (Config.ColorContentFinder) {
            
            // If this is already modified
            if (modifiedIndexes.Contains(index)) {
                
                // And this is not a roulette
                if (dutyInfo is null) {
                    TryResetEntry(index, dutyNameTextNode, levelTextNode);
                }
                // else it is already colored correctly
                
            }
            
            // else, this hasn't been modified, and is a roulette
            else if (dutyInfo is { } roulette) {
                
                // If this roulette is being tracked, apply color
                if (Config.TaskConfig.FirstOrDefault(task => task.RowId == roulette.RowId) is { Enabled: true }
                    && InstanceContent.Instance() is var instanceContent && instanceContent is not null) {
                    var isRouletteCompleted = instanceContent->IsRouletteComplete((byte) roulette.RowId);
                    dutyNameTextNode->TextColor = isRouletteCompleted ? Config.CompleteColor.ToByteColor() : Config.IncompleteColor.ToByteColor();

                    modifiedIndexes.Add(index);
                }
                // else leave it unmodified
                
            }
        }
        else {
            TryResetEntry(index, dutyNameTextNode, levelTextNode);
        }
        
        if (infoTextNode is not null) {
            infoTextNode.IsVisible = modifiedIndexes.Count is not 0;
        }
    }

    // 表在一次遊戲執行中不變：建一次。TryAdd 依列序保留第一筆，與原本 FirstOrNull 整表掃描的命中結果相同。
    private static Dictionary<string, ContentRoulette>? rouletteByCategory;

    private static Dictionary<string, ContentRoulette> GetRouletteByCategory() {
        if (rouletteByCategory is not null) return rouletteByCategory;

        var map = new Dictionary<string, ContentRoulette>(StringComparer.OrdinalIgnoreCase);
        foreach (var roulette in Service.DataManager.GetExcelSheet<ContentRoulette>()) {
            map.TryAdd(roulette.Category.ExtractText(), roulette);
        }

        return rouletteByCategory = map;
    }

    private void TryResetEntry(uint index, AtkTextNode* nameNode, AtkTextNode* levelNode) {
        if (modifiedIndexes.Contains(index)) {
            nameNode->TextColor = levelNode->TextColor;
            modifiedIndexes.Remove(index);
        }
    }

    private void AttachNodes(AddonContentsFinder* addon) {
        var targetResNode = addon->GetNodeById(56);
        if (targetResNode is null) return;

        infoTextNode = new TextNode {
            NodeId = 1000,
            X = 16.0f,
            Y = targetResNode->GetYFloat() + 2.0f, 
            TextFlags = TextFlags.AutoAdjustNodeSize,
            AlignmentType = AlignmentType.TopLeft,
            Text = GetHintText(),
            Tooltip = Strings.DailyDutyFeatureTooltip,
            EnableEventFlags = true,
            IsVisible = false,
        };
        System.NativeController.AttachNode(infoTextNode, targetResNode, NodePosition.AfterTarget);
        
        openDailyDutyButton = new TextButtonNode {
            Position = new Vector2(50.0f, 622.0f),
            Size = new Vector2(130.0f, 28.0f),
            IsVisible = true,
            Label = Strings.OpenDailyDuty,
        };
        openDailyDutyButton.AddEvent(AddonEventType.ButtonClick, _ => System.WindowManager.GetWindow<ConfigurationWindow>()?.UnCollapseOrToggle() );
        System.NativeController.AttachNode(openDailyDutyButton, addon->RootNode);

        var targetComponent = GetListHeaderComponentNode(addon);
        if (targetComponent is not null) {
            dailyResetTimer = new TextNode {
                Position = new Vector2(targetComponent->X, targetComponent->Y),
                Size = new Vector2(targetComponent->Width, targetComponent->Height),
                AlignmentType = AlignmentType.Center,
                Tooltip = Strings.DailyResetTimerTooltip,
                Text = "0:00:00:00",
                EnableEventFlags = true,
                TextColor = Config.TimerColor,
            };
            System.NativeController.AttachNode(dailyResetTimer, targetComponent);
        }
        
        if (Config.TimerColor == Vector4.Zero) {
            Config.TimerColor = ColorHelper.GetColor(7);
            ConfigChanged = true;
        }
    }

    private void DetachNodes(AddonContentsFinder* addon) {
        System.NativeController.DetachNode(infoTextNode, () => {
            infoTextNode?.Dispose();
            infoTextNode = null;
        });
        
        System.NativeController.DetachNode(openDailyDutyButton, () => {
            openDailyDutyButton?.Dispose();
            openDailyDutyButton = null;
        });
        
        System.NativeController.DetachNode(dailyResetTimer, () => {
            dailyResetTimer?.Dispose();
            dailyResetTimer = null;
        });
    }

    private void OnContentFinderUpdate(AddonContentsFinder* addon) {
        if (openDailyDutyButton is not null) {
            openDailyDutyButton.IsVisible = Config.ShowOpenDailyDutyButton;
        }
        
        if (dailyResetTimer is not null && Config.ShowResetTimer) {
            var nextReset = Time.NextDailyReset();
            var timeRemaining = nextReset - DateTime.UtcNow;
        
            dailyResetTimer.Text = timeRemaining.FormatTimeSpanShort(System.TimersConfig.HideTimerSeconds);
            dailyResetTimer.TextColor = Config.TimerColor;
        }
        
        if (dailyResetTimer is not null) {
            dailyResetTimer.IsVisible = Config.ShowResetTimer && addon->SelectedRadioButton == 0;
        }
    }

    /// <summary>任何一跳還沒建好就回 null（不建重置計時節點），比照 <see cref="OnContentsFinderSetup"/> 逐跳判空。</summary>
    private AtkComponentNode* GetListHeaderComponentNode(AddonContentsFinder* addon) {
        var dutyList = addon->DutyList;
        var categoryList = dutyList is null ? null : dutyList->CategoryItemRendererList;
        var renderer = categoryList is null ? null : categoryList->AtkComponentListItemRenderer;
        if (renderer is null) {
            Service.Log.Information($"[DutyRoulette] 任務搜尋器的清單標頭還沒建好（{(dutyList is null ? "清單元件" : categoryList is null ? "分類項目清單" : "項目算繪器")}為空），這次不建每日重置計時。");
            return null;
        }

        return renderer->ComponentNode;
    }

    private SeString GetHintText()
        => SeString.Parse(new SeStringBuilder()
            .PushColorRgba(Config.IncompleteColor)
            .Append(Strings.IncompleteTask)
            .PopColor()
            .Append("        ")
            .PushColorRgba(Config.CompleteColor)
            .Append(Strings.CompleteTask)
            .PopColor()
            .ToSeString()
            .RawData);

    protected override void UpdateTaskLists() {
        var luminaUpdater = new LuminaTaskUpdater<ContentRoulette>(this, roulette => roulette.DutyType.ExtractText() != string.Empty);
        luminaUpdater.UpdateConfig(Config.TaskConfig);
        luminaUpdater.UpdateData(Data.TaskData);
    }

    public override void Update() {
        Data.TaskData.Update(ref DataChanged, rowId => InstanceContent.Instance()->IsRouletteComplete((byte) rowId));

        Data.ExpertTomestones = TryUpdateData(Data.ExpertTomestones, InventoryManager.Instance()->GetWeeklyAcquiredTomestoneCount());
        Data.ExpertTomestoneCap = TryUpdateData(Data.ExpertTomestoneCap, InventoryManager.GetLimitedTomestoneWeeklyLimit());
        Data.AtTomeCap = TryUpdateData(Data.AtTomeCap, Data.ExpertTomestones == Data.ExpertTomestoneCap);
        
        base.Update();
    }

    public override void Reset() {
        Data.TaskData.Reset();
        
        base.Reset();
    }

    protected override ModuleStatus GetModuleStatus() {
        // 「達上限就算完成」是使用者自己開的規則，與選了哪幾項無關，所以排在「一項都沒選」之前。
        if (Config.CompleteWhenCapped && Data.AtTomeCap) return ModuleStatus.Complete;
        if (!HasTrackedTasks()) return ModuleStatus.Unknown;

        return IncompleteTaskCount == 0 ? ModuleStatus.Complete : ModuleStatus.Incomplete;
    }
    
    protected override StatusMessage GetStatusMessage() => new LinkedStatusMessage {
        Message = HasTrackedTasks() ? $"{IncompleteTaskCount} {Strings.RoulettesRemaining}" : Strings.TasksNoneTracked, 
        LinkEnabled = Config.ClickableLink, 
        Payload = PayloadId.OpenDutyFinderRoulette,
    };
}