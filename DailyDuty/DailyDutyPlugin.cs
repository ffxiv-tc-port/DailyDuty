using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DailyDuty.Classes;
using DailyDuty.Classes.HuntAssist;
using Dalamud.Plugin;
using DailyDuty.Models;
using DailyDuty.Windows;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using KamiLib.Classes;
using KamiLib.CommandManager;
using KamiLib.Window;
using KamiToolKit;

namespace DailyDuty;

public sealed class DailyDutyPlugin : IDalamudPlugin {
    private readonly CancellationTokenSource serializerWarmupCancel = new();

    public DailyDutyPlugin(IDalamudPluginInterface pluginInterface) {
        pluginInterface.Create<Service>();

        // Load placeholder SystemConfig, we will load the correct one for the player once they log in.
        System.SystemConfig = new SystemConfig();
        System.NativeController = new NativeController(Service.PluginInterface);

        System.Teleporter = new Teleporter(Service.PluginInterface);
        
        System.CommandManager = new CommandManager(Service.PluginInterface, "dd", "dailyduty");
        System.LocalizationController = new LocalizationController();
        System.PayloadController = new PayloadController();
        System.ContentsFinderController = new AddonController<AddonContentsFinder>("ContentsFinder");
        System.CollectableConfig = new CollectableConfig();
        System.CollectableController = new CollectableController();
        System.HuntAssistConfig = new HuntAssistConfig();
        System.HuntAssistController = new HuntAssistController();

        // Account-wide, so it loads here rather than in OnLogin: the positions it holds
        // describe the world, not the character.
        System.TravelAssistConfig = TravelAssistConfig.Load();

        System.TrayNotificationController = new TrayNotificationController();
        System.TataruPraiseIpc = new TataruPraiseIpc();
        System.ModuleController = new ModuleController();
        System.StatusIpc = new StatusIpc();
        System.TodoListController = new TodoListController();
        System.TimersController = new TimersController();
        System.OverlayController = new OverlayController();

        System.ConfigurationWindow = new ConfigurationWindow();
        System.WindowManager = new WindowManager(Service.PluginInterface);
        System.WindowManager.AddWindow(System.ConfigurationWindow, WindowFlags.IsConfigWindow | WindowFlags.RequireLoggedIn);

        var loggedInAtLoad = Service.ClientState.IsLoggedIn;
        StartSerializerWarmup(loggedInAtLoad);

        System.CharacterFileWarmup = new CharacterFileWarmup(Service.PluginInterface.ConfigDirectory.FullName);

        if (loggedInAtLoad) {
            Service.Framework.RunOnFrameworkThread(() => {
                OnLogin();

                // 登入中的角色隨時可能存檔，它的目錄不讀；認不出是誰就整個不做。
                var current = Service.PlayerState.ContentId;
                if (current is not 0) {
                    System.CharacterFileWarmup.Start(current);
                }
            });
        }
        else {
            System.CharacterFileWarmup.Start(0);
        }
        
        Service.Framework.Update += OnFrameworkUpdate;
        Service.ClientState.Login += OnLogin;
        Service.ClientState.Logout += OnLogout;
        Service.ClientState.TerritoryChanged += OnZoneChange;
    }

    // 卸載的每一步各自隔離:一步失敗不可以讓後面幾步整批跳過。事件訂閱與原生 hook 漏掉
    // 會活到組件卸載之後,下一幀就是崩潰。順序不動。
    public void Dispose() {
        disposing = true;
        RunStep("SerializerWarmup", "Dispose", () => serializerWarmupCancel.Cancel());
        RunStep("CharacterFileWarmup", "Dispose", static () => System.CharacterFileWarmup.Dispose());
        RunStep("Events", "Dispose", () => {
            Service.Framework.Update -= OnFrameworkUpdate;
            Service.ClientState.Login -= OnLogin;
            Service.ClientState.Logout -= OnLogout;
            Service.ClientState.TerritoryChanged -= OnZoneChange;
        });

        // Never leave vnavmesh walking the character around after we are gone.
        RunStep("HuntAssist", "Dispose", static () => System.HuntAssistController.Cancel());
        RunStep("StatusIpc", "Dispose", static () => System.StatusIpc.Dispose());
        RunStep("WindowManager", "Dispose", static () => System.WindowManager.Dispose());
        RunStep("Localization", "Dispose", static () => System.LocalizationController.Dispose());
        RunStep("Payload", "Dispose", static () => System.PayloadController.Dispose());
        RunStep("Overlay", "Dispose", static () => System.OverlayController.Dispose());
        RunStep("ContentsFinder", "Dispose", static () => System.ContentsFinderController.Dispose());
        RunStep("CollectableController", "Dispose", static () => System.CollectableController.Dispose());
        RunStep("ModuleController", "Dispose", static () => System.ModuleController.Dispose());
        RunStep("CommandManager", "Dispose", static () => System.CommandManager.Dispose());
        RunStep("TodoList", "Dispose", static () => System.TodoListController.Dispose());
        RunStep("Timers", "Dispose", static () => System.TimersController.Dispose());
        RunStep("NativeController", "Dispose", static () => System.NativeController.Dispose());
    }
    
    /// <summary>登入、登出、卸載的每一步都從這裡跑：一步擲例外只賠掉它自己，後面幾步照跑。</summary>
    private static void RunStep(string name, string phase, Action step) {
        try {
            step();
        }
        catch (Exception ex) {
            Service.Log.Warning(ex, $"[{name}] {phase} step failed, continuing with the rest.");
        }
    }

    private static bool warmupSkippedLoggedIn;

    // 已登入時建構子緊接著就在框架執行緒上跑 OnLogin，三個背景暖身準備的東西它當場就要用，
    // 背景來不及先跑完，只會跟它搶 JIT 與 CPU。
    private void StartSerializerWarmup(bool loggedInAtLoad) {
        if (loggedInAtLoad) {
            warmupSkippedLoggedIn = true;
            return;
        }

        List<Type> types = [typeof(SystemConfig), typeof(CollectableConfig), typeof(HuntAssistConfig), typeof(TodoConfig), typeof(TimersConfig)];
        foreach (var module in System.ModuleController.Modules) {
            types.Add(module.GetData().GetType());
            types.Add(module.GetConfig().GetType());
        }

        var token = serializerWarmupCancel.Token;
        Task.Run(() => {
            SerializerWarmup.Run(types, token);
            StyleContractWarmup.Run(token);
            LoginWarmup.Run(token);
        }, token);
    }

    private static void OnFrameworkUpdate(IFramework framework) {
        if (!Service.ClientState.IsLoggedIn) return;

        // 逐步隔離：一步擲例外不可以讓同幀後面的步驟（尤其討伐輔助的停止判斷）整幀跳過。
        FrameStepGuard.Run("ResetModules", static () => System.ModuleController.ResetModules());
        FrameStepGuard.Run("UpdateModules", static () => System.ModuleController.UpdateModules());
        FrameStepGuard.Run("TodoList", static () => System.TodoListController.Update());
        FrameStepGuard.Run("Timers", static () => System.TimersController.Update());
        FrameStepGuard.Run("HuntAssist", static () => System.HuntAssistController.Update());
        FrameStepGuard.Run("StatusIpc", static () => System.StatusIpc.Update());
    }
    
    // 每一步各自隔離:任何一步擲例外只賠掉它自己,後面幾步照跑。
    // 三個設定檔讀取失敗時,欄位留在建構子放的預設實例,不會變成 null。
    private static void OnLogin() {
        var start = Stopwatch.GetTimestamp();
        var mark = start;
        var steps = new List<(string Step, double Milliseconds)>(8);

        void LoginStep(string step, Action action) {
            RunStep(step, "Login", action);

            var now = Stopwatch.GetTimestamp();
            steps.Add((step, Stopwatch.GetElapsedTime(mark, now).TotalMilliseconds));
            mark = now;
        }

        // 必須在任何讀寫角色檔之前:背景還開著檔時,這個角色的存檔會失敗。
        LoginStep("CharacterFileWarmup", static () => System.CharacterFileWarmup.Stop());
        LoginStep("SystemConfig", static () => System.SystemConfig = SystemConfig.Load());
        LoginStep("CollectableConfig", static () => System.CollectableConfig = CollectableConfig.Load());

        // 收藏品解鎖狀態是逐角色的,而總表快取沒有時間到期 —— 換角後不清掉,
        // 新角色會看到上一個角色的收藏進度。剛載入的 CollectableConfig 也會改變
        // 清單內容(類型開關),兩個理由都要求在這裡失效。
        LoginStep("CollectableCache", static () => System.CollectableController.InvalidateCache());
        LoginStep("HuntAssistConfig", static () => System.HuntAssistConfig = HuntAssistConfig.Load());
        LoginStep("LoadModules", static () => System.ModuleController.LoadModules());
        LoginStep("ContentsFinder", static () => System.ContentsFinderController.Enable());
        LoginStep("Overlay", static () => {
            System.TimersController.Load();
            System.TodoListController.Load();
            ScheduleOverlayEnable();
        });

        LogLoginTiming(start, steps);
    }

    // 只在框架執行緒讀寫、登出時加一：排到下一幀的節點建立看到不同的值（或已開始卸載）就放棄。
    private static int overlayGeneration;
    private static volatile bool disposing;

    // 待辦清單與計時器的原生節點（每個節點讀一次樣式檔）延到登入的下一幀才建，不和模組載入擠在同一幀。
    private static void ScheduleOverlayEnable() {
        var generation = overlayGeneration;

        Service.Framework.RunOnTick(() => {
            if (disposing || generation != overlayGeneration || !Service.ClientState.IsLoggedIn) return;

            var start = Stopwatch.GetTimestamp();
            RunStep("Overlay", "Login", static () => System.OverlayController.Enable());
            LogOverlayTiming(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }, delayTicks: 1);
    }

    private static bool firstOverlayTimingLogged;

    private static void LogOverlayTiming(double milliseconds) {
        if (!firstOverlayTimingLogged) {
            firstOverlayTimingLogged = true;
            Service.Log.Information($"[LoginTiming] First overlay attach this session (one frame after login) took {milliseconds:F1} ms");
        }
        else {
            Service.Log.Debug($"[LoginTiming] Overlay attach (one frame after login) took {milliseconds:F1} ms");
        }
    }

    private static bool firstLoginTimingLogged;

    // 這一場第一次登入記 Information（JIT 與第一次開表都付在那一次）；之後每次換角記 Debug，
    // Dalamud 的 PerfDiag 只印最慢的處理器，看不到本插件各步的拆分。
    private static void LogLoginTiming(long start, List<(string Step, double Milliseconds)> steps) {
        try {
            var total = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var stepText = string.Join(", ", steps.Select(step => $"{step.Step} {step.Milliseconds:F1}"));
            var slowest = string.Join(", ", System.ModuleController.LastLoadTimings
                .OrderByDescending(timing => timing.Milliseconds)
                .Take(6)
                .Select(timing => $"{timing.Module} {timing.Milliseconds:F1}"));

            if (firstLoginTimingLogged) {
                Service.Log.Debug($"[LoginTiming] Login took {total:F1} ms: {stepText}; slowest modules: {slowest}");
                return;
            }

            firstLoginTimingLogged = true;

            var warmed = LoginWarmup.FinishedTimestamp;
            var warmupText = warmupSkippedLoggedIn ? "skipped (already logged in when the plugin loaded)"
                : warmed is 0 ? "not finished (still running, failed or cancelled)"
                : warmed > start ? "finished during login"
                : $"finished {Stopwatch.GetElapsedTime(warmed, start).TotalMilliseconds:F0} ms before login";

            Service.Log.Information($"[LoginTiming] First login this session took {total:F1} ms: {stepText}; slowest modules: {slowest}; login warmup {warmupText}");
        }
        catch (Exception ex) {
            Service.Log.Warning(ex, "[LoginTiming] Failed to write the first-login timing line.");
        }
    }
    
    // 同 OnLogin 逐步隔離:早一步失敗不可以讓模組卸載整段跳過,
    // 那會讓上一個角色的狀態活過角色邊界。
    private static void OnLogout(int type, int code) {
        // 登出就丟掉總表快取,不要讓它活過角色邊界(見 OnLogin 的說明)。
        RunStep("CollectableCache", "Logout", static () => System.CollectableController.InvalidateCache());
        RunStep("StatusIpc", "Logout", static () => System.StatusIpc.Clear());
        RunStep("HuntAssist", "Logout", static () => System.HuntAssistController.Cancel());
        RunStep("HuntTargets", "Logout", static () => HuntTargets.InvalidateCache());
        overlayGeneration++;
        RunStep("Overlay", "Logout", static () => System.OverlayController.Disable());
        RunStep("ContentsFinder", "Logout", static () => System.ContentsFinderController.Disable());
        RunStep("UnloadModules", "Logout", static () => System.ModuleController.UnloadModules());

        // 放在最後:模組已卸載、介面節點已釋放,之後到下一次登入之前沒有路徑會寫角色檔。
        // 剛登出的角色這一輪寫過的檔也在內,它下次登入時讀到的就是掃過的檔。
        RunStep("CharacterFileWarmup", "Logout", static () => System.CharacterFileWarmup.Start(0));
    }
    
    private static void OnZoneChange(ushort territoryTypeId) {
        if (Service.ClientState.IsPvP) return;
        if (!Service.ClientState.IsLoggedIn) return;
        
        System.ModuleController.ZoneChange(territoryTypeId);
    }
}