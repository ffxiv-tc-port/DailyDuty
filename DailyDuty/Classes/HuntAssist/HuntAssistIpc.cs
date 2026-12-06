using System;
using System.Numerics;
using Dalamud.Plugin.Ipc;

namespace DailyDuty.Classes.HuntAssist;

/// <summary>
/// Soft-bound IPC subscribers for the hunt assistant.
///
/// Every entry point checks HasFunction/HasAction before invoking and swallows remote
/// exceptions, so a missing (or older) vnavmesh/Lifestream degrades the feature instead of
/// throwing into DailyDuty's framework tick. Never assume a call succeeded - check the
/// returned bool.
/// </summary>
internal static class IpcGuard {
	internal static T Safe<T>(Func<T> func, T fallback, string label) {
		try {
			return func();
		}
		catch (Exception ex) {
			Service.Log.Warning(ex, $"[HuntAssist] IPC call failed: {label}");
			return fallback;
		}
	}

	internal static bool SafeVoid(Action action, string label) {
		try {
			action();
			return true;
		}
		catch (Exception ex) {
			Service.Log.Warning(ex, $"[HuntAssist] IPC call failed: {label}");
			return false;
		}
	}
}

/// <summary>
/// Subscriber for vnavmesh's IPC surface (prefix "vnavmesh."), as registered by its
/// IPCProvider. Only the handful of endpoints the hunt assistant needs are bound.
/// </summary>
public sealed class NavmeshIpc {
	private const string Prefix = "vnavmesh";

	private readonly ICallGateSubscriber<bool> navIsReady;
	private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> queryPointOnFloor;
	private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> queryNearestPoint;
	private readonly ICallGateSubscriber<Vector3, bool, bool> pathfindAndMoveTo;
	private readonly ICallGateSubscriber<bool> pathfindInProgress;
	private readonly ICallGateSubscriber<object> pathfindCancelAll;
	private readonly ICallGateSubscriber<object> pathStop;
	private readonly ICallGateSubscriber<bool> pathIsRunning;
	private readonly ICallGateSubscriber<bool> pathGetMovementAllowed;
	private readonly ICallGateSubscriber<string, int, Guid> leaseAcquireFor;
	private readonly ICallGateSubscriber<Guid, bool> leaseRenew;
	private readonly ICallGateSubscriber<Guid, bool> leaseRelease;
	private readonly ICallGateSubscriber<Guid, bool, bool> leaseSetYieldOnInput;
	private readonly ICallGateSubscriber<bool> pathIsYieldingToInput;
	private readonly ICallGateSubscriber<Vector3, bool, string, bool> pathfindAndMoveToOwned;
	private readonly ICallGateSubscriber<string, bool> pathfindInProgressOwned;
	private readonly ICallGateSubscriber<string, bool> pathIsRunningOwned;
	private readonly ICallGateSubscriber<string, bool> pathStopIfOwner;
	private bool ownedFallbackNoticed;

	/// <summary>vnavmesh 帶擁有者端點用的擁有者名：只停、只認自己送的路徑。</summary>
	public const string MoveOwner = "DailyDuty.HuntAssist";

	public NavmeshIpc() {
		navIsReady = Service.PluginInterface.GetIpcSubscriber<bool>($"{Prefix}.Nav.IsReady");
		queryPointOnFloor = Service.PluginInterface.GetIpcSubscriber<Vector3, bool, float, Vector3?>($"{Prefix}.Query.Mesh.PointOnFloor");
		queryNearestPoint = Service.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>($"{Prefix}.Query.Mesh.NearestPoint");
		pathfindAndMoveTo = Service.PluginInterface.GetIpcSubscriber<Vector3, bool, bool>($"{Prefix}.SimpleMove.PathfindAndMoveTo");
		pathfindInProgress = Service.PluginInterface.GetIpcSubscriber<bool>($"{Prefix}.SimpleMove.PathfindInProgress");
		pathfindCancelAll = Service.PluginInterface.GetIpcSubscriber<object>($"{Prefix}.Nav.PathfindCancelAll");
		pathStop = Service.PluginInterface.GetIpcSubscriber<object>($"{Prefix}.Path.Stop");
		pathIsRunning = Service.PluginInterface.GetIpcSubscriber<bool>($"{Prefix}.Path.IsRunning");
		pathGetMovementAllowed = Service.PluginInterface.GetIpcSubscriber<bool>($"{Prefix}.Path.GetMovementAllowed");
		leaseAcquireFor = Service.PluginInterface.GetIpcSubscriber<string, int, Guid>($"{Prefix}.Path.AcquireSuppressionFor");
		leaseRenew = Service.PluginInterface.GetIpcSubscriber<Guid, bool>($"{Prefix}.Path.RenewSuppression");
		leaseRelease = Service.PluginInterface.GetIpcSubscriber<Guid, bool>($"{Prefix}.Path.ReleaseSuppression");
		leaseSetYieldOnInput = Service.PluginInterface.GetIpcSubscriber<Guid, bool, bool>($"{Prefix}.Path.SetLeasedYieldOnInput");
		pathIsYieldingToInput = Service.PluginInterface.GetIpcSubscriber<bool>($"{Prefix}.Path.IsYieldingToInput");
		pathfindAndMoveToOwned = Service.PluginInterface.GetIpcSubscriber<Vector3, bool, string, bool>($"{Prefix}.SimpleMove.PathfindAndMoveToOwned");
		pathfindInProgressOwned = Service.PluginInterface.GetIpcSubscriber<string, bool>($"{Prefix}.SimpleMove.PathfindInProgressOwned");
		pathIsRunningOwned = Service.PluginInterface.GetIpcSubscriber<string, bool>($"{Prefix}.Path.IsRunningOwned");
		pathStopIfOwner = Service.PluginInterface.GetIpcSubscriber<string, bool>($"{Prefix}.Path.StopIfOwner");
	}

	/// <summary>
	/// 四支帶擁有者端點都在才用：送出、判斷、停止要對同一個擁有者。缺任一支（舊版 vnavmesh）就整組退回全域端點，
	/// 那時別人的路徑也會被當成自己的、停止也會停到別人的。
	/// </summary>
	private bool OwnedAvailable => IsInstalled && IpcGuard.Safe(
		() => pathfindAndMoveToOwned.HasFunction && pathfindInProgressOwned.HasFunction && pathIsRunningOwned.HasFunction && pathStopIfOwner.HasFunction,
		false, "Owned(probe)");

	/// <summary>vnavmesh 有沒有「手動移動時讓位」需要的全部端點（舊版沒有）。</summary>
	public bool SupportsInputYield => IsInstalled && IpcGuard.Safe(
		() => leaseAcquireFor.HasFunction && leaseRenew.HasFunction && leaseRelease.HasFunction && leaseSetYieldOnInput.HasFunction && pathIsYieldingToInput.HasFunction,
		false, "InputYield(probe)");

	/// <summary>
	/// 拿一把移動租約。只拿、不設 MovementAllowed＝不壓住移動，只當讓位選項的載體。
	/// 回 <see cref="Guid.Empty"/>＝沒拿到；漏放時到期自動失效。
	/// </summary>
	public Guid AcquireLease(string owner, int milliseconds)
		=> !SupportsInputYield ? Guid.Empty : IpcGuard.Safe(() => leaseAcquireFor.InvokeFunc(owner, milliseconds), Guid.Empty, "Path.AcquireSuppressionFor");

	/// <summary>心跳；false＝這把已經不在了（到期、vnavmesh 重新載入）。</summary>
	public bool RenewLease(Guid lease)
		=> IsInstalled && IpcGuard.Safe(() => leaseRenew.HasFunction && leaseRenew.InvokeFunc(lease), false, "Path.RenewSuppression");

	public bool ReleaseLease(Guid lease)
		=> IsInstalled && IpcGuard.Safe(() => leaseRelease.HasFunction && leaseRelease.InvokeFunc(lease), false, "Path.ReleaseSuppression");

	/// <summary>冪等；vnavmesh 換區時會清掉，所以每次送移動前都要設。false＝這把租約已經不在了。</summary>
	public bool SetLeasedYieldOnInput(Guid lease, bool yieldOnInput)
		=> IsInstalled && IpcGuard.Safe(() => leaseSetYieldOnInput.HasFunction && leaseSetYieldOnInput.InvokeFunc(lease, yieldOnInput), false, "Path.SetLeasedYieldOnInput");

	/// <summary>vnavmesh 正因使用者手動移動而暫停跟隨（路徑保留、<see cref="IsPathRunning"/> 仍為 true）。</summary>
	public bool IsYieldingToInput
		=> IsInstalled && IpcGuard.Safe(() => pathIsYieldingToInput.HasFunction && pathIsYieldingToInput.InvokeFunc(), false, "Path.IsYieldingToInput");

	/// <summary>True when vnavmesh is loaded and has registered its IPC.</summary>
	public bool IsInstalled => IpcGuard.Safe(() => navIsReady.HasFunction, false, "Nav.IsReady(probe)");

	/// <summary>True when a navmesh for the current zone has finished building.</summary>
	public bool IsReady => IsInstalled && IpcGuard.Safe(() => navIsReady.InvokeFunc(), false, "Nav.IsReady");

	/// <summary>Snaps an approximate position onto the navmesh floor. Null when off-mesh.</summary>
	public Vector3? PointOnFloor(Vector3 position, float halfExtentXZ = 5.0f)
		=> !IsInstalled ? null : IpcGuard.Safe(() => queryPointOnFloor.InvokeFunc(position, false, halfExtentXZ), null, "Query.Mesh.PointOnFloor");

	/// <summary>Finds the closest point that is actually on the navmesh. Null when too far off-mesh.</summary>
	public Vector3? NearestPoint(Vector3 position, float halfExtentXZ = 5.0f, float halfExtentY = 5.0f)
		=> !IsInstalled ? null : IpcGuard.Safe(() => queryNearestPoint.InvokeFunc(position, halfExtentXZ, halfExtentY), null, "Query.Mesh.NearestPoint");

	/// <summary>
	/// Queues an asynchronous pathfind-and-move. <paramref name="fly"/> asks vnavmesh for a
	/// flying path - its IPC signature really is (Vector3 dest, bool fly) -> bool, checked
	/// against vnavmesh's own IPCProvider. Returns false when it could not be started.
	/// </summary>
	public bool MoveTo(Vector3 destination, bool fly = false) {
		if (!IsInstalled) return false;
		if (OwnedAvailable) return IpcGuard.Safe(() => pathfindAndMoveToOwned.InvokeFunc(destination, fly, MoveOwner), false, "SimpleMove.PathfindAndMoveToOwned");

		NoticeOwnedFallback();
		return IpcGuard.Safe(() => pathfindAndMoveTo.InvokeFunc(destination, fly), false, "SimpleMove.PathfindAndMoveTo");
	}

	/// <summary>退回全域端點時在聊天欄提示一次（本次載入）。</summary>
	private void NoticeOwnedFallback() {
		if (ownedFallbackNoticed) return;

		ownedFallbackNoticed = true;
		Service.Log.Information("[HuntAssist] vnavmesh 沒有帶擁有者的導航端點（舊版），改用全域端點：停止會連別人的路徑一起停。");
		HuntAssistController.PrintMessage(Localization.Strings.HuntAssistNavmeshOwnedFallback);
	}

	/// <summary>True while a pathfind request is still being computed (before walking starts).</summary>
	public bool PathfindInProgress
		=> OwnedAvailable
			? IpcGuard.Safe(() => pathfindInProgressOwned.InvokeFunc(MoveOwner), false, "SimpleMove.PathfindInProgressOwned")
			: IsInstalled && IpcGuard.Safe(() => pathfindInProgress.InvokeFunc(), false, "SimpleMove.PathfindInProgress");

	/// <summary>本插件送的路徑還在走（別人取代掉就是 false）；舊版 vnavmesh 退回「任何路徑在走」。</summary>
	public bool IsPathRunning
		=> OwnedAvailable
			? IpcGuard.Safe(() => pathIsRunningOwned.InvokeFunc(MoveOwner), false, "Path.IsRunningOwned")
			: IsInstalled && IpcGuard.Safe(() => pathIsRunning.InvokeFunc(), false, "Path.IsRunning");

	/// <summary>vnavmesh 實際生效的「允許移動」（含別的插件的租約）。舊版沒有這個端點時當作允許。</summary>
	public bool MovementAllowed
		=> !IsInstalled || IpcGuard.Safe(() => !pathGetMovementAllowed.HasFunction || pathGetMovementAllowed.InvokeFunc(), true, "Path.GetMovementAllowed");

	/// <summary>停掉本插件送出的移動（尋路中與已在走的）；舊版 vnavmesh 退回全停。沒在動時呼叫也安全。</summary>
	public void Stop() {
		if (OwnedAvailable) {
			IpcGuard.Safe(() => pathStopIfOwner.InvokeFunc(MoveOwner), false, "Path.StopIfOwner");
			return;
		}

		// Path.Stop only clears a path already being followed; a pathfind still being computed would
		// start walking once it finishes, so cancel pathfinds first.
		if (IpcGuard.Safe(() => pathfindCancelAll.HasAction, false, "Nav.PathfindCancelAll(probe)"))
			IpcGuard.SafeVoid(() => pathfindCancelAll.InvokeAction(), "Nav.PathfindCancelAll");

		if (!IpcGuard.Safe(() => pathStop.HasAction, false, "Path.Stop(probe)")) return;
		IpcGuard.SafeVoid(() => pathStop.InvokeAction(), "Path.Stop");
	}
}

/// <summary>
/// WrathCombo 的自動循環開關（EzIPC 前綴 "WrathCombo"，提供端是 <c>Func&lt;bool&gt;</c>）。只在開始自動開打那一刻問一次。
/// </summary>
public sealed class WrathComboIpc {
	private const string InternalName = "WrathCombo";

	private readonly ICallGateSubscriber<bool> getAutoRotationState;

	public WrathComboIpc() {
		getAutoRotationState = Service.PluginInterface.GetIpcSubscriber<bool>($"{InternalName}.GetAutoRotationState");
	}

	/// <summary>插件清單裡有載入中的 WrathCombo（每次呼叫即時讀 IsLoaded）。</summary>
	public bool IsLoaded => IpcGuard.Safe(() => {
		foreach (var plugin in Service.PluginInterface.InstalledPlugins) {
			if (plugin.IsLoaded && string.Equals(plugin.InternalName, InternalName, StringComparison.OrdinalIgnoreCase)) return true;
		}

		return false;
	}, false, "WrathCombo(probe)");

	/// <summary>null＝沒載入或問不到；否則是 WrathCombo 回報的自動循環開關（含別的插件的租約）。</summary>
	public bool? AutoRotationEnabled => !IsLoaded ? null : IpcGuard.Safe<bool?>(
		() => getAutoRotationState.HasFunction ? getAutoRotationState.InvokeFunc() : null, null, "WrathCombo.GetAutoRotationState");
}

/// <summary>
/// Subscriber for Lifestream's IPC surface. Lifestream registers via ECommons' EzIPC, which
/// prefixes every tag with the plugin's InternalName ("Lifestream") and uses the method name
/// verbatim.
/// </summary>
public sealed class LifestreamIpc {
	private const string Prefix = "Lifestream";

	private readonly ICallGateSubscriber<bool> isBusy;
	private readonly ICallGateSubscriber<object> abort;
	private readonly ICallGateSubscriber<uint, byte, bool> teleport;
	private readonly ICallGateSubscriber<uint, bool> aethernetTeleportById;
	private readonly ICallGateSubscriber<uint> getActiveAetheryte;

	public LifestreamIpc() {
		isBusy = Service.PluginInterface.GetIpcSubscriber<bool>($"{Prefix}.IsBusy");
		abort = Service.PluginInterface.GetIpcSubscriber<object>($"{Prefix}.Abort");
		teleport = Service.PluginInterface.GetIpcSubscriber<uint, byte, bool>($"{Prefix}.Teleport");
		aethernetTeleportById = Service.PluginInterface.GetIpcSubscriber<uint, bool>($"{Prefix}.AethernetTeleportById");
		getActiveAetheryte = Service.PluginInterface.GetIpcSubscriber<uint>($"{Prefix}.GetActiveAetheryte");
	}

	/// <summary>True when Lifestream is loaded and has registered its IPC.</summary>
	public bool IsInstalled => IpcGuard.Safe(() => isBusy.HasFunction, false, "IsBusy(probe)");

	/// <summary>True while Lifestream is running a task of its own.</summary>
	public bool IsBusy => IsInstalled && IpcGuard.Safe(() => isBusy.InvokeFunc(), false, "IsBusy");

	/// <summary>Aborts Lifestream's current task queue and any movement it owns.</summary>
	public void Abort() {
		if (!IpcGuard.Safe(() => abort.HasAction, false, "Abort(probe)")) return;
		IpcGuard.SafeVoid(() => abort.InvokeAction(), "Abort");
	}

	/// <summary>World teleport to an Aetheryte sheet row.</summary>
	public bool Teleport(uint aetheryteId)
		=> IsInstalled && IpcGuard.Safe(() => teleport.InvokeFunc(aetheryteId, 0), false, "Teleport");

	/// <summary>
	/// Aethernet hop to an Aetheryte sheet row. Requires the character to already be standing
	/// in range of an aetheryte or aethernet shard - check <see cref="ActiveAetheryte"/> first.
	/// </summary>
	public bool AethernetTeleport(uint aetheryteId)
		=> IsInstalled && IpcGuard.Safe(() => aethernetTeleportById.InvokeFunc(aetheryteId), false, "AethernetTeleportById");

	/// <summary>The aetheryte/shard the character is currently in range of, or 0.</summary>
	public uint ActiveAetheryte
		=> !IsInstalled ? 0u : IpcGuard.Safe(() => getActiveAetheryte.InvokeFunc(), 0u, "GetActiveAetheryte");
}
