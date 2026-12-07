using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace DailyDuty.Classes;

/// <summary>出廠字級（16 px）下的設計像素換成目前字級的像素。</summary>
/// <remarks>GetFontSize() 已含全域縮放，不再乘 GlobalScale；只能在繪製中、沒推其他字型時呼叫。</remarks>
public static class UiScale {
    // Dalamud 出廠字級；不用 UiBuilder.DefaultFontSizePx：那是使用者改過的字級，當分母會抵銷放大。
    private const float FactoryFontSizePx = 16f;

    public static float Px(float designPixels) => designPixels * ImGui.GetFontSize() / FactoryFontSizePx;

    public static Vector2 Px(float x, float y) => new(Px(x), Px(y));

    /// <summary>給會再乘 GlobalScale 的地方（Dalamud Window 尺寸、KamiLib 清單寬）：先除掉，只留字級比。</summary>
    public static float PxPreGlobalScale(float designPixels) => Px(designPixels) / ImGuiHelpers.GlobalScale;

    /// <summary>給 Dalamud Window 的最小尺寸，要在 PreDraw 呼叫；最大尺寸不限。</summary>
    public static Dalamud.Interface.Windowing.Window.WindowSizeConstraints MinWindowSize(float designX, float designY) => new() {
        MinimumSize = new Vector2(PxPreGlobalScale(designX), PxPreGlobalScale(designY)),
        MaximumSize = new Vector2(float.PositiveInfinity),
    };
}
