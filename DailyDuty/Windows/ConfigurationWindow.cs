using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Numerics;
using DailyDuty.Classes;
using DailyDuty.CustomNodes;
using DailyDuty.Localization;
using DailyDuty.Modules.BaseModules;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Bindings.ImGui;
using KamiLib.Classes;
using KamiLib.CommandManager;
using KamiLib.Configuration;
using KamiLib.Extensions;
using KamiLib.Window;
using KamiToolKit.Classes;
using TcUiKit;

namespace DailyDuty.Windows;

public class ConfigurationWindow : TabbedSelectionWindow<Module> {

    protected override string SelectionListTabName => Strings.Modules;
    
    protected override List<ITabItem> Tabs { get; } = [
        new TodoConfigTab(),
        new TimersConfigTab(),
        new CollectableConfigTab(),
        new VoiceConfigTab(),
    ];
    
    protected override List<Module> Options => System.ModuleController.Modules;
    
    protected override float SelectionListWidth => UiScale.PxPreGlobalScale(200.0f);
    
    protected override float SelectionItemHeight => ImGui.GetTextLineHeight() / ImGuiHelpers.GlobalScale;

    protected override bool ShowListButton => true;

    // 清單每幀每列畫一個圖示；ToIconString() 每次都配置新字串。
    private static readonly string WarningIcon = FontAwesomeIcon.ExclamationTriangle.ToIconString();
    private static readonly string SuppressedIcon = FontAwesomeIcon.History.ToIconString();
    private static readonly string UnknownIcon = FontAwesomeIcon.Question.ToIconString();
    private static readonly string StatusIcon = FontAwesomeIcon.Circle.ToIconString();

    // 載入失敗的一律留在列上：藏起來就只剩記錄檔看得見「它今天沒上工」。
    protected override bool FilterOptions(Module option)
        => option.LoadFailed || !System.SystemConfig.HideDisabledModules || option.IsEnabled;

    public ConfigurationWindow() : base("DailyDuty - Configuration Window", new Vector2(1000.0f, 500.0f)) {
        TitleBarButtons.Add(new TitleBarButton {
            Click = _ => System.WindowManager.AddWindow(new ConfigurationManagerWindow(), WindowFlags.OpenImmediately),
            Icon = FontAwesomeIcon.Cog,
            ShowTooltip = () => ImGui.SetTooltip(Strings.OpenConfigurationManager),
            IconOffset = new Vector2(2.0f, 1.0f),
        });
        
        System.CommandManager.RegisterCommand(new CommandHandler {
            Delegate = _ => UnCollapseOrToggle(),
            ActivationPath = "/",
        });

        System.CommandManager.RegisterCommand(new CommandHandler {
            Delegate = _ => System.WindowManager.OpenOrCreateUnique<CollectableWindow>(WindowFlags.OpenImmediately | WindowFlags.RequireLoggedIn),
            ActivationPath = "/collectables",
        });
    }

    public override void PreDraw() {
        SizeConstraints = UiScale.MinWindowSize(1000.0f, 500.0f);
        base.PreDraw();
    }

    /// <summary>
    /// Opens the window on a specific module. Driven by the chat link payloads, so a reminder
    /// in chat can take the player straight to the module that produced it.
    /// </summary>
    public void OpenToModule(ModuleName moduleName) {
        var module = System.ModuleController.Modules.FirstOrDefault(item => item.ModuleName == moduleName);

        if (module is not null) {
            SelectItem(module);
            FocusSelectionListTab();
        }

        UnCollapseOrShow();
    }

    protected override void DrawListOption(Module option) {
        ImGui.Text(option.ModuleName.GetDescription());
        
        ImGui.SameLine(ImGui.GetContentRegionAvail().X - UiScale.Px(13.0f));

        // 這次沒載起來的模組不去讀 ModuleStatus —— 那個 getter 正是會擲例外的地方。
        if (option.LoadFailed) {
            using (var failedIcon = Service.PluginInterface.PushIconFont()) {
                ImGui.TextColored(KnownColor.Orange.Vector(), WarningIcon);
            }

            if (ImGui.IsItemHovered()) {
                TcUi.Tooltip(Strings.ModuleLoadFailed);
            }

            return;
        }

        using var _ = Service.PluginInterface.PushIconFont();

        switch (option.ModuleStatus) {
            case ModuleStatus.Suppressed when option.IsEnabled:
                ImGui.TextColored(KnownColor.MediumPurple.Vector(), SuppressedIcon);
                break;
            
            case ModuleStatus.Unknown when option.IsEnabled:
                ImGui.TextColored(KnownColor.Orange.Vector(), UnknownIcon);
                break;
            
            default:
                var color = option.IsEnabled ? KnownColor.Green.Vector() : KnownColor.Red.Vector();
                ImGui.TextColored(color, StatusIcon);
                break;
        }
    }

    protected override void DrawSelectedOption(Module option) {
        // Load() 失敗的模組其 Config/Data 還是預設值:畫出來是假的,而這裡任何一次
        // 存檔都會把玩家真正的設定檔蓋成預設。
        if (option.LoadFailed) {
            ImGuiHelpers.CenteredText(Strings.ModuleLoadFailed);
            return;
        }

        using var table = ImRaii.Table("module_table", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Resizable, ImGui.GetContentRegionAvail());
        if (!table) return;

        ImGui.TableNextColumn();
        DrawConfigPane(option);

        ImGui.TableNextColumn();
        DrawDataPane(option);
    }

    private static void DrawDataPane(Module option) {
        using var dataChild = ImRaii.Child($"data_child_{option.ModuleName}", ImGui.GetContentRegionAvail() - ImGui.GetStyle().FramePadding);
        if (!dataChild) return;

        option.DrawData();
    }

    private static void DrawConfigPane(Module option) {
        using var configChild = ImRaii.Child($"config_child_{option.ModuleName}", ImGui.GetContentRegionAvail() - ImGui.GetStyle().FramePadding);
        if (!configChild) return;

        option.DrawConfig();
    }

    protected override void DrawExtraButton() {
        var label = System.SystemConfig.HideDisabledModules ? Strings.ShowDisabled : Strings.HideDisabled;

        if (ImGui.Button(label, ImGui.GetContentRegionAvail())) {
            System.SystemConfig.HideDisabledModules = !System.SystemConfig.HideDisabledModules;
            System.SystemConfig.Save();
        }
    }

    public override void OnClose() => SaveAll();

    public override void OnTabChanged() => SaveAll();

    private void SaveAll() {
        // 這個方法也會在卸載外掛(WindowManager.Dispose → OnClose)時跑到,
        // 那時節點已經在登出的 DetachNodes 裡被釋放了,所以一律走存活檢查。
        var batch = new StyleSaveBatch();

        System.TodoListController.SaveInto(batch);
        batch.Save(System.TimersController.WeeklyTimerNode, () => System.TimersController.WeeklyTimerSavePath);
        batch.Save(System.TimersController.DailyTimerNode, () => System.TimersController.DailyTimerSavePath);

        foreach (var module in System.ModuleController.Modules) {
            batch.Save(module.TodoTaskNode, () => StyleFileHelper.GetPath($"{module.ModuleName}.style.json"));
        }

        batch.LogIfSlow("設定視窗");
        batch.LogSkipped("樣式存檔");
    }
}

public class TodoConfigTab : ITabItem {
    public string Name => Strings.TodoList;
    public bool Disabled => false;

    public void Draw() {
        if (System.TodoListController.TodoListNode is not { } listNode) return;
        
        var configChanged = false;

        using var id = ImRaii.PushId("main_config");
  
        ImGuiTweaks.Header(Strings.TodoListConfig);
        using (ImRaii.PushIndent()) {
            configChanged |= ImGui.Checkbox(Strings.Enable, ref System.TodoConfig.Enabled);

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            var enableMoving = listNode.EnableMoving;
            if (ImGui.Checkbox(Strings.AllowMoving, ref enableMoving)) {
                listNode.EnableMoving = enableMoving;
            }

            var enableResizing = listNode.EnableResizing;
            if (ImGui.Checkbox(Strings.AllowResizing, ref enableResizing)) {
                listNode.EnableResizing = enableResizing;
            }
        }

        ImGuiTweaks.Header(Strings.FunctionalOptions);
        using (ImRaii.PushIndent()) {
            configChanged |= ImGui.Checkbox(Strings.HideInQuestEvent, ref System.TodoConfig.HideDuringQuests);
            configChanged |= ImGui.Checkbox(Strings.HideInDuties, ref System.TodoConfig.HideInDuties);
        }
        
        ImGuiTweaks.Header(Strings.TodoListStyle);
        DrawTodoConfig();
        
        if (configChanged) {
            System.TodoConfig.Save();
        }
        
        System.TodoListController.Refresh();
    }

    private static void DrawTodoConfig() {
        using var tabBar = ImRaii.TabBar("mode_select");
        if (!tabBar) return;

        DrawSimpleModeConfig();
        DrawAdvancedModeConfig();
    }

    private static void DrawSimpleModeConfig() {
        using var simpleMode = ImRaii.TabItem($"{Strings.SimpleMode}###SimpleMode");
        if (!simpleMode) return;

        using var tabChild = ImRaii.Child("tab_child", ImGui.GetContentRegionAvail());
        if (!tabChild) return;
        
        DrawBasicSimpleNodeTable();
        ImGui.Spacing();

        using var categoryTabBar = ImRaii.TabBar("category_tab_bar");
        if (!categoryTabBar) return;

        DrawSimpleDailyTab();
        DrawSimpleWeeklyTab();
        DrawSimpleSpecialTab();
    }

    private static void DrawSimpleDailyTab() {
        using var dailyTab = ImRaii.TabItem($"{Strings.DailyTasks}###DailyTasks");
        if (!dailyTab) return;

        DrawSimpleCategoryConfig(System.TodoListController.DailyTaskNode);
    }

    private static void DrawSimpleWeeklyTab() {
        using var weeklyTab = ImRaii.TabItem($"{Strings.WeeklyTasks}###WeeklyTasks");
        if (!weeklyTab) return;

        DrawSimpleCategoryConfig(System.TodoListController.WeeklyTaskNode);
    }

    private static void DrawSimpleSpecialTab() {
        using var specialTab = ImRaii.TabItem($"{Strings.SpecialTasks}###SpecialTasks");
        if (!specialTab) return;
        
        DrawSimpleCategoryConfig(System.TodoListController.SpecialTaskNode);        
    }

    private static void DrawBasicSimpleNodeTable() {
        using var table = ImRaii.Table("simple_mode_table", 2);
        if (!table) return;

        var todoController = System.TodoListController;

        var dailyCategory = todoController.DailyTaskNode;
        if (dailyCategory is null) return;
        
        var weeklyCategory = todoController.WeeklyTaskNode;
        if (weeklyCategory is null) return;
        
        var specialCategory = todoController.SpecialTaskNode;
        if (specialCategory is null) return;
        
        var listNode = todoController.TodoListNode;
        if (listNode is null) return;
                        
        ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch, 1.0f);
        ImGui.TableSetupColumn("##config", ImGuiTableColumnFlags.WidthStretch, 2.0f);
                
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.Text(Strings.Position);

        ImGui.TableNextColumn();
        var position = listNode.Position;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.DragFloat2("##position", ref position, 0.75f, 0.0f, 5000.0f)) {
            listNode.Position = position;
        }

        ImGui.TableNextColumn();
        ImGui.Text(Strings.Size);

        ImGui.TableNextColumn();
        var size = listNode.Size;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.DragFloat2("##size", ref size, 0.75f, 0.0f, 5000.0f)) {
            listNode.Size = size;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.CategoryBackgroundColor);

        ImGui.TableNextColumn();
        var backgroundColor = listNode.BackgroundColor;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.ColorEdit4("##BackgroundColor", ref backgroundColor, ImGuiColorEditFlags.AlphaPreviewHalf)) {
            listNode.BackgroundColor = backgroundColor;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.ListOrientation);

        ImGui.TableNextColumn();
        var orientation = listNode.LayoutOrientation;
        ImGuiTweaks.SetFullWidth();
        if (ImGuiTweaks.EnumCombo("##Orientation", ref orientation)) {
            listNode.LayoutOrientation = orientation;
        }

        ImGui.TableNextColumn();
        ImGui.Text(Strings.AnchorCorner);

        ImGui.TableNextColumn();
        var anchor = listNode.LayoutAnchor;
        ImGuiTweaks.SetFullWidth();
        if (ImGuiTweaks.EnumCombo("##Anchor", ref anchor)) {
            listNode.LayoutAnchor = anchor;

            dailyCategory.TaskListNode.LayoutAnchor = anchor;
            weeklyCategory.TaskListNode.LayoutAnchor = anchor;
            specialCategory.TaskListNode.LayoutAnchor = anchor;

            var alignmentDirection = anchor switch {
                LayoutAnchor.TopLeft => AlignmentType.TopLeft,
                LayoutAnchor.TopRight => AlignmentType.TopRight,
                LayoutAnchor.BottomLeft => AlignmentType.BottomLeft,
                LayoutAnchor.BottomRight => AlignmentType.BottomRight,
                _ => AlignmentType.TopLeft,
            };

            dailyCategory.HeaderTextNode.AlignmentType = alignmentDirection;
            weeklyCategory.HeaderTextNode.AlignmentType = alignmentDirection;
            specialCategory.HeaderTextNode.AlignmentType = alignmentDirection;
        }

        ImGui.TableNextColumn();
        ImGui.Text(Strings.CategoryVerticalSpacing);

        ImGui.TableNextColumn();
        var categorySpacing = dailyCategory.Margin.Top;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.DragFloat("##VerticalSpacing", ref categorySpacing, 0.10f, -10.0f, 5000.0f)) {
            dailyCategory.Margin.Top = categorySpacing;
            dailyCategory.Margin.Bottom = 0.0f;
            dailyCategory.HeaderTextNode.Margin.Top = 0.0f;
            dailyCategory.HeaderTextNode.Margin.Bottom = 0.0f;
            
            weeklyCategory.Margin.Top = categorySpacing;
            weeklyCategory.Margin.Bottom = 0.0f;
            weeklyCategory.HeaderTextNode.Margin.Top = 0.0f;
            weeklyCategory.HeaderTextNode.Margin.Bottom = 0.0f;
            
            specialCategory.Margin.Top = categorySpacing;
            specialCategory.Margin.Bottom = 0.0f;
            specialCategory.HeaderTextNode.Margin.Top = 0.0f;
            specialCategory.HeaderTextNode.Margin.Bottom = 0.0f;
        }

        ImGui.TableNextColumn();
        ImGui.Text(Strings.CategoryHorizontalSpacing);

        ImGui.TableNextColumn();
        var horizontalSpacing = dailyCategory.Margin.Left;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.DragFloat("##HorizontalSpacing", ref horizontalSpacing, 0.10f, -10.0f, 5000.0f)) {
            dailyCategory.Margin.Left = horizontalSpacing;
            dailyCategory.Margin.Right = 0.0f;
            dailyCategory.HeaderTextNode.Margin.Left = 0.0f;
            dailyCategory.HeaderTextNode.Margin.Right = 0.0f;
            
            weeklyCategory.Margin.Left = horizontalSpacing;
            weeklyCategory.Margin.Right = 0.0f;
            weeklyCategory.HeaderTextNode.Margin.Left = 0.0f;
            weeklyCategory.HeaderTextNode.Margin.Right = 0.0f;
            
            specialCategory.Margin.Left = horizontalSpacing;
            specialCategory.Margin.Right = 0.0f;
            specialCategory.HeaderTextNode.Margin.Left = 0.0f;
            specialCategory.HeaderTextNode.Margin.Right = 0.0f;
        }
        
        ImGui.TableNextColumn();
        ImGui.Text(Strings.ShowBackground);

        ImGui.TableNextColumn();
        var background = listNode.ShowBackground;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.Checkbox("##BackgroundVisible", ref background)) {
            listNode.ShowBackground = background;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.ShowBorder);

        ImGui.TableNextColumn();
        var border = listNode.ShowBorder;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.Checkbox("##BorderVisible", ref border)) {
            listNode.ShowBorder = border;
        }
    }

    private static void DrawSimpleCategoryConfig(TodoCategoryNode? node) {
        if (node is null) return;
        var listNode = node.TaskListNode;
        
        using var table = ImRaii.Table("simple_mode_table", 2);
        if (!table) return;
        
        ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch, 1.0f);
        ImGui.TableSetupColumn("##config", ImGuiTableColumnFlags.WidthStretch, 2.0f);
                
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.Text(Strings.HeaderColor);

        ImGui.TableNextColumn();
        var headerColor = node.HeaderTextNode.TextColor;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.ColorEdit4("##HeaderColor", ref headerColor, ImGuiColorEditFlags.AlphaPreviewHalf)) {
            node.HeaderTextNode.TextColor = headerColor;
        }
        
        ImGui.TableNextColumn();
        ImGui.Text(Strings.Alignment);

        ImGui.TableNextColumn();
        var alignment = listNode.LayoutOrientation;
        ImGuiTweaks.SetFullWidth();
        if (ImGuiTweaks.EnumCombo("##Alignment", ref alignment)) {
            listNode.LayoutOrientation = alignment;
        }

        ImGui.TableNextColumn();
        ImGui.Text(Strings.FontSize);

        ImGui.TableNextColumn();
        var firstNode = node.TaskNodes.FirstOrDefault();

        if (firstNode is not null) {
            var fontSize = (int) firstNode.FontSize;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            if (ImGui.InputInt("##FontSize", ref fontSize)) {
                foreach (var taskNode in node.TaskNodes.OfType<TodoTaskNode>()) {
                    taskNode.FontSize = (uint) fontSize;
                    taskNode.Text = taskNode.Text;
                }
            }
        }
        
        ImGui.TableNextColumn();
        ImGui.Text(Strings.ShowHeader);

        ImGui.TableNextColumn();
        var showHeader = node.HeaderTextNode.IsVisible;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.Checkbox("##HeaderVisible", ref showHeader)) {
            node.HeaderTextNode.IsVisible = showHeader;
        }
    }

    private static void DrawAdvancedModeConfig() {
        using var advancedMode = ImRaii.TabItem($"{Strings.AdvancedMode}###AdvancedMode");
        if (!advancedMode) return;

        using var tabChild = ImRaii.Child("tab_child", ImGui.GetContentRegionAvail());
        if (!tabChild) return;

        System.TodoListController.DrawConfig();
    }
}

public class TimersConfigTab : ITabItem {
    public string Name => Strings.Timers;
    public bool Disabled => false;
    public void Draw() {
        if (System.TimersController.DailyTimerNode is not { } dailyTimerNode) return;
        if (System.TimersController.WeeklyTimerNode is not { } weeklyTimerNode) return;
        
        var configChanged = false;

        ImGuiTweaks.Header(Strings.TimersConfig);
        using (ImRaii.PushIndent()) {
            configChanged |= ImGui.Checkbox(Strings.Enable, ref System.TimersConfig.Enabled);

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            var enableMoving = dailyTimerNode.EnableMoving;
            if (ImGui.Checkbox(Strings.AllowMoving, ref enableMoving)) {
                dailyTimerNode.EnableMoving = enableMoving;
                weeklyTimerNode.EnableMoving = enableMoving;
            }

            var enableResizing = dailyTimerNode.EnableResizing;
            if (ImGui.Checkbox(Strings.AllowResizing, ref enableResizing)) {
                dailyTimerNode.EnableResizing = enableResizing;
                weeklyTimerNode.EnableResizing = enableResizing;
            }

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            configChanged |= ImGui.Checkbox(Strings.DailyTimerEnable, ref System.TimersConfig.EnableDailyTimer);
            configChanged |= ImGui.Checkbox(Strings.WeeklyTimerEnable, ref System.TimersConfig.EnableWeeklyTimer);

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            configChanged |= ImGui.Checkbox(Strings.HideInDuties, ref System.TimersConfig.HideInDuties);
            configChanged |= ImGui.Checkbox(Strings.HideInQuestEvent, ref System.TimersConfig.HideInQuestEvents);

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));
            configChanged |= ImGui.Checkbox(Strings.HideSeconds, ref System.TimersConfig.HideTimerSeconds);

        }

        ImGui.Dummy(UiScale.Px(10.0f, 10.0f));
        ImGui.Separator();
        ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

        DrawTimersConfig();

        if (configChanged) {
            System.TimersConfig.Save();
        }
    }

    private void DrawTimersConfig() {
        using var table = ImRaii.Table("special_timers_config", 2);
        if (!table) return;
        
        ImGui.TableNextColumn();
        DrawWeeklyConfig();
                
        ImGui.TableNextColumn();
        DrawDailyConfig();
    }

    private void DrawDailyConfig() {
        using var weeklyChild = ImRaii.Child("daily_child", ImGui.GetContentRegionAvail() - ImGui.GetStyle().FramePadding);
        if (!weeklyChild) return;

        using (ImRaii.PushId("Daily")) {
            ImGui.TextUnformatted(Strings.DailyTimer);
            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));
            DrawTimerConfig(System.TimersController.DailyTimerNode);
        }
    }

    private void DrawWeeklyConfig() {
        using var weeklyChild = ImRaii.Child("weekly_child", ImGui.GetContentRegionAvail() - ImGui.GetStyle().FramePadding);
        if (!weeklyChild) return;
        
        using (ImRaii.PushId("Weekly")) {
            ImGui.TextUnformatted(Strings.WeeklyTimer);
            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));
            DrawTimerConfig(System.TimersController.WeeklyTimerNode);
        }
    }

    private void DrawTimerConfig(TimerNode? node) {
        if (node is null) return;

        using var tabBar = ImRaii.TabBar("node_config_tab_bar");
        if (!tabBar) return;

        DrawSimpleModeConfig(node);
        DrawAdvancedModeConfig(node);
    }

    private static void DrawAdvancedModeConfig(TimerNode node) {
        using var advancedMode = ImRaii.TabItem($"{Strings.AdvancedMode}###AdvancedMode");
        if (!advancedMode) return;

        node.DrawConfig();
    }

    private static void DrawSimpleModeConfig(TimerNode node) {
        using var simpleMode = ImRaii.TabItem($"{Strings.SimpleMode}###SimpleMode");
        if (!simpleMode) return;

        using var table = ImRaii.Table("simple_mode_table", 2);
        if (!table) return;

        ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch, 1.0f);
        ImGui.TableSetupColumn("##config", ImGuiTableColumnFlags.WidthStretch, 2.0f);
        
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.Text(Strings.Position);

        ImGui.TableNextColumn();
        var position = node.Position;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.DragFloat2("##Position", ref position, 0.75f, 0.0f, 5000.0f)) {
            node.Position = position;
        }

        ImGui.TableNextColumn();
        ImGui.Text(Strings.Size);

        ImGui.TableNextColumn();
        var size = node.Size;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.DragFloat2("##Size", ref size, 0.50f, 0.0f, 5000.0f)) {
            node.Size = size;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.BarColor);

        ImGui.TableNextColumn();
        var color = node.BarColor;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.ColorEdit4("##BarColor", ref color, ImGuiColorEditFlags.AlphaPreviewHalf)) {
            node.BarColor = color;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.LabelColor);

        ImGui.TableNextColumn();
        var labelColor = node.LabelColor;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.ColorEdit4("##LabelColor", ref labelColor, ImGuiColorEditFlags.AlphaPreviewHalf)) {
            node.LabelColor = labelColor;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.TimerColor);

        ImGui.TableNextColumn();
        var timerColor = node.TimerColor;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.ColorEdit4("##TimerColor", ref timerColor, ImGuiColorEditFlags.AlphaPreviewHalf)) {
            node.TimerColor = timerColor;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.ShowLabel);

        ImGui.TableNextColumn();
        var showText = node.ShowLabel;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.Checkbox("##ShowText", ref showText)) {
            node.ShowLabel = showText;
        }
                
        ImGui.TableNextColumn();
        ImGui.Text(Strings.ShowTimer);

        ImGui.TableNextColumn();
        var showTimer = node.ShowTimer;
        ImGuiTweaks.SetFullWidth();
        if (ImGui.Checkbox("##ShowTimer", ref showTimer)) {
            node.ShowTimer = showTimer;
        }
    }
}

public class CollectableConfigTab : ITabItem {
    public string Name => Strings.CollectableHints;
    public bool Disabled => false;

    public void Draw() {
        var configChanged = false;

        ImGuiTweaks.Header(Strings.CollectableHintsConfig);
        using (ImRaii.PushIndent()) {
            configChanged |= ImGui.Checkbox(Strings.Enable, ref System.CollectableConfig.Enabled);

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            // 「哪些副本還有沒拿到的東西」由獨立視窗承擔(刻意不在原生任務列表逐列標示,理由見 CollectableWindow)。
            if (ImGui.Button(Strings.CollectableOpenWindow, new Vector2(ImGui.GetContentRegionAvail().X, UiScale.Px(23.0f)))) {
                System.WindowManager.OpenOrCreateUnique<CollectableWindow>(WindowFlags.OpenImmediately | WindowFlags.RequireLoggedIn);
            }

            ImGui.Dummy(UiScale.Px(5.0f, 5.0f));

            ImGui.TextUnformatted(Strings.CollectableHintTypesLabel);

            configChanged |= ImGui.Checkbox(Strings.CollectableTypeMount, ref System.CollectableConfig.ShowMounts);
            configChanged |= ImGui.Checkbox(Strings.CollectableTypeMinion, ref System.CollectableConfig.ShowMinions);
            configChanged |= ImGui.Checkbox(Strings.CollectableTypeOrchestrionRoll, ref System.CollectableConfig.ShowOrchestrionRolls);
            configChanged |= ImGui.Checkbox(Strings.CollectableTypeTimewornOrchestrionRoll, ref System.CollectableConfig.ShowTimewornOrchestrionRolls);
            configChanged |= ImGui.Checkbox(Strings.CollectableTypeTripleTriadCard, ref System.CollectableConfig.ShowTripleTriadCards);
            configChanged |= ImGui.Checkbox(Strings.CollectableTypeChocoboBarding, ref System.CollectableConfig.ShowChocoboBarding);
            configChanged |= ImGui.Checkbox(Strings.CollectableTypeOther, ref System.CollectableConfig.ShowOther);
        }

        if (configChanged) {
            System.CollectableConfig.Save();
            System.CollectableController.InvalidateCache();
        }
    }
}

/// <summary>
/// 「重置之後還有沒做完的事就出聲」的開關。
/// </summary>
/// <remarks>
/// 🔴 純通知。這個分頁不會排程、不會代打、不會改任何項目的狀態,只決定要不要請
/// TataruPraise 念一句。實際的判斷與時間閘門在 <see cref="TataruPraiseIpc"/> 與
/// <see cref="ModuleController.ResetModules"/>。
/// </remarks>
public class VoiceConfigTab : ITabItem {
    public string Name => Strings.VoiceNotifications;
    public bool Disabled => false;

    public void Draw() {
        var configChanged = false;

        ImGuiTweaks.Header(Strings.VoiceNotifications);
        using (ImRaii.PushIndent()) {
            configChanged |= ImGuiTweaks.Checkbox(Strings.SpeakOnReset, ref System.SystemConfig.SpeakOnReset, Strings.SpeakOnResetHelp);
        }

        if (configChanged) {
            System.SystemConfig.Save();
        }
    }
}