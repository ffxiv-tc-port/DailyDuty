using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using DailyDuty.Localization;
using DailyDuty.Models;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using KamiLib.Extensions;
using MobHunt = FFXIVClientStructs.FFXIV.Client.Game.UI.MobHunt;
using MobHuntOrderType = Lumina.Excel.Sheets.MobHuntOrderType;

namespace DailyDuty.Classes.HuntAssist;

public enum HuntAssistStep {
	Idle,
	Teleporting,
	TeleportingToZone,
	AethernetHop,
	ApproachingAetheryte,
	WaitingForAethernet,
	Walking,
	PreparingPatrol,
	MountingForPatrol,
	Patrolling,
	ApproachingTarget,
	AcceptingBill,
	EngagingTarget,
	Finished,
	Stopped,
}

/// <summary>
/// Drives the "take me to the hunt board" shortcut. User-triggered only: nothing here starts
/// on its own, and one click does one leg of the trip and then stops (the zone teleport may run on
/// into the patrol, see <see cref="HuntAssistConfig.PatrolAfterZoneTeleport"/>).
/// Interruptible at any moment (Cancel, combat, duty, logout, or the player simply walking off -
/// vnavmesh drops the path on user input when its own option is enabled; with <see cref="HuntAssistConfig.YieldToManualInput"/>
/// it pauses instead and only drops the path after 30 seconds of steering). Every external plugin is a
/// soft dependency: no Lifestream falls back to the game's own teleport, no vnavmesh to a map flag.
/// 預設不按視窗、不選取、不攻擊；只有開了 <see cref="HuntAssistConfig.AutoAcceptBill"/>／<see cref="HuntAssistConfig.AutoEngageTarget"/>
/// 才會在使用者起頭的這一趟裡和告示板互動接取、或對這一張的通緝目標開自動攻擊，任何對不上都停下交還。
/// </summary>
public sealed class HuntAssistController {
	private static readonly TimeSpan TeleportTimeout = TimeSpan.FromSeconds(90);
	private static readonly TimeSpan AethernetTimeout = TimeSpan.FromSeconds(60);
	private static readonly TimeSpan NavmeshBuildTimeout = TimeSpan.FromSeconds(90);
	private static readonly TimeSpan WalkTimeout = TimeSpan.FromMinutes(5);

	/// <summary>Grace period after issuing a move before "vnavmesh is idle" means anything.</summary>
	private static readonly TimeSpan MoveStartGrace = TimeSpan.FromSeconds(3);

	/// <summary>How close counts as "at the board" - the board's interaction range is about 4.5y.</summary>
	private const float ArrivalRadius = 6.0f;

	/// <summary>Only hop the aethernet when it saves at least this much walking.</summary>
	private const float AethernetWorthwhileMargin = 30.0f;

	/// <summary>Horizontal distance from the destination shard that counts as "the hop landed".</summary>
	private const float AethernetArrivalRadius = 20.0f;

	/// <summary>How long Lifestream may sit idle without the hop visibly starting before we walk from where we stand.</summary>
	private static readonly TimeSpan AethernetStartTimeout = TimeSpan.FromSeconds(15);

	/// <summary>
	/// 傳送落地點可能在 Lifestream 認得的範圍（水平 11 米）外。告示板在別的區域時，先走到乙太之光
	/// 這個距離內再試城內傳送；只找這個半徑內的乙太之光，走路有時限、整趟最多試這麼多次。
	/// </summary>
	private const float AetheryteApproachRadius = 8.0f;
	private const float AetheryteStandOff = 6.0f;
	private const float AetheryteSearchRadius = 40.0f;
	private const int MaxAetheryteApproaches = 2;
	private static readonly TimeSpan AetheryteApproachTimeout = TimeSpan.FromSeconds(20);

	/// <summary>
	/// Raised before asking vnavmesh for the floor under a destination. PointOnFloor only accepts
	/// surfaces at or below the probe, and the mesh sits slightly above the placement height, so
	/// probing at the placement itself skips its own floor for whatever lies underneath.
	/// </summary>
	private const float FloorProbeLift = 1.0f;

	/// <summary>How long to wait for the spawn point data to become usable.</summary>
	private static readonly TimeSpan SpawnDataTimeout = TimeSpan.FromSeconds(10);

	/// <summary>How long to keep trying to mount before giving up and walking.</summary>
	private static readonly TimeSpan MountTimeout = TimeSpan.FromSeconds(12);

	/// <summary>Gap between mount/take-off attempts, so we do not spam the action every frame.</summary>
	private static readonly TimeSpan MountRetryInterval = TimeSpan.FromSeconds(1.5);

	private static readonly TimeSpan WaypointTimeout = TimeSpan.FromSeconds(120);

	/// <summary>Below this much travel, an idle navmesh means "no path", not "user took over".</summary>
	private const float UnreachableMoveThreshold = 3.0f;

	/// <summary>
	/// 終點不可達時 vnavmesh 照樣飛到最近點、再對著地形推，路徑一直「在跑」。這段時間內移動不到這個距離就跳過該點；
	/// 已巡／已跳過的點跨重按保留一段時間，筆數有上限。
	/// </summary>
	private static readonly TimeSpan PatrolStallWindow = TimeSpan.FromSeconds(6);
	private const float PatrolStallMinimumMove = 2.0f;
	private static readonly TimeSpan PatrolMemoryLifetime = TimeSpan.FromMinutes(10);
	private const int PatrolMemoryCapacity = 512;

	/// <summary>
	/// 手動操作讓位用的 vnavmesh 租約：只當讓位選項的載體、不壓住移動。漏放時最多 60 秒自動失效；
	/// 心跳間隔要遠小於租期（vnavmesh 續約前先掃掉到期的）。讓位結束後這段時間內卡住判斷不計（接續可能在重新尋路）。
	/// </summary>
	private const string MoveLeaseOwner = "DailyDuty";
	private const int MoveLeaseMilliseconds = 60_000;
	private const long MoveLeaseRenewMilliseconds = 15_000;
	private const long InputYieldSettleMilliseconds = 5_000;

	/// <summary>
	/// 發現目標後的接近：整段時限（讓位時暫停）；目標離上次規劃時的位置水平超過這個距離、且距上次送路徑夠久才重新尋路；
	/// 尋路停下時角色離尋路終點這個距離內＝走完了那一段（否則是使用者接手或沒有路）。
	/// </summary>
	private static readonly TimeSpan ApproachTimeout = TimeSpan.FromSeconds(60);
	private const float ApproachRepathMove = 5.0f;
	private const long ApproachRepathMilliseconds = 2_000;
	private const float ApproachLegEndRadius = 5.0f;

	/// <summary>
	/// 開打前走近：第一段停在目標碰撞圈外這麼遠（各職業的自動攻擊至少有近身射程），之後各段直接朝目標中心；
	/// 目標從規劃時水平移動超過這個距離就重新規劃。是否已進射程一律問遊戲。
	/// </summary>
	private const float CloseInReach = 1.5f;
	private const float CloseInRepathMove = 3.0f;

	/// <summary>
	/// 遠處的怪遊戲標成不可選取，不能當成消失。只有離目標「接近距離＋這個餘量」內仍連續不可選取超過寬限才算消失；
	/// 預設接近距離時這圈是 30 米＝遠程技能射程，遊戲在這距離內一定讓人選得到怪；接近距離上限 50 時這圈 60 米是未實測的推估。
	/// </summary>
	private const float NearUntargetableMargin = 10.0f;
	private const long NearUntargetableGraceMilliseconds = 3_000;

	public NavmeshIpc Navmesh { get; } = new();

	public LifestreamIpc Lifestream { get; } = new();

	public WrathComboIpc WrathCombo { get; } = new();

	/// <summary>自動開打時對外發出的開打請求；只在 <see cref="HuntAssistStep.EngagingTarget"/> 期間有值，所有結束路徑都清掉。</summary>
	internal EngageRequestSlot EngageRequest { get; } = new();

	public HuntAssistStep Step { get; private set; } = HuntAssistStep.Idle;

	private string statusText = string.Empty;

	/// <summary>讓位中一律顯示「手動操作中」；其餘照各步驟寫入的文字。</summary>
	public string StatusText {
		get => inputYield.IsYielding ? Strings.HuntAssistStatusYielding : statusText;
		private set => statusText = value;
	}

	public bool IsRunning => Step is HuntAssistStep.Teleporting or HuntAssistStep.TeleportingToZone or HuntAssistStep.AethernetHop or HuntAssistStep.ApproachingAetheryte or HuntAssistStep.WaitingForAethernet or HuntAssistStep.Walking or HuntAssistStep.PreparingPatrol or HuntAssistStep.MountingForPatrol or HuntAssistStep.Patrolling or HuntAssistStep.ApproachingTarget or HuntAssistStep.AcceptingBill or HuntAssistStep.EngagingTarget;

	/// <summary>The weekly bill row the running action belongs to, so the UI can highlight it.</summary>
	public uint ActiveOrderTypeRowId { get; private set; }

	/// <summary>每次成功出發 +1：自動接續用它分辨「這一趟是不是自己或使用者在討伐頁按的」。</summary>
	public int TripSerial { get; private set; }

	/// <summary>每次結束（含沒在跑時的取消）+1，結束方式在 <see cref="LastEnd"/>。</summary>
	public int EndSerial { get; private set; }

	public HuntTripEnd LastEnd { get; private set; }

	/// <summary>結束那一刻角色在戰鬥中。</summary>
	public bool LastEndInCombat { get; private set; }

	private HuntBoardLocation? target;

	/// <summary>狀態文字裡怎麼稱呼 <see cref="target"/>：告示板或 NPC 的遊戲名稱，沒有名稱時是通用說法。</summary>
	private string targetLabel = string.Empty;

	/// <summary>這趟是從通緝令的告示板按鈕出發的（資料缺漏時要講「告示板資料」而不是「目的地資料」）。</summary>
	private bool targetIsHuntBoard;
	private HuntTargetInfo? zoneTarget;

	/// <summary>這趟「前往目標地圖」抵達後接著巡邏；按下當時從設定抄來，中途改設定不影響這一趟。</summary>
	private bool patrolAfterZone;
	private HuntTargetInfo? patrolTarget;
	private readonly List<Vector3> patrolRemaining = [];
	private int patrolTotal;

	/// <summary>這次巡邏是第幾輪（1 起算）；巡完沒發現時照設定再巡。每輪至少 <see cref="PatrolMinimumRoundMilliseconds"/>，巡得比這快就原地等。</summary>
	private int patrolRound;
	private long patrolRoundStartedAt;
	private bool patrolRoundWaitLogged;
	private const long PatrolMinimumRoundMilliseconds = 30_000;
	private Vector3? patrolWaypoint;
	private bool patrolFlying;
	private PatrolPointMemory.Key patrolKey;
	private readonly PatrolPointMemory patrolMemory = new((long)PatrolMemoryLifetime.TotalMilliseconds, PatrolMemoryCapacity);
	private readonly MovementStallWatch patrolStall = new(PatrolStallMinimumMove, (long)PatrolStallWindow.TotalMilliseconds);
	private readonly Stopwatch mountClock = new();
	private readonly Stopwatch mountRetryClock = new();

	/// <summary>Runs only while we are waiting on the navmesh; see <see cref="NavmeshReadyOrWaiting"/>.</summary>
	private readonly Stopwatch navmeshClock = new();
	private Vector3 moveStartPosition;
	private readonly PausableClock stepClock = new();
	private bool teleportIssued;

	// 讓位：租約只在送過移動之後才拿，所有結束路徑都放（EndMovementSupport）。
	private Guid moveLease;
	private long moveLeaseRenewAt;

	/// <summary>這把租約目前押著「讓位」＝true；只在自己送路徑的步驟押（vnavmesh 對所有租約取 OR，押著會改到別的插件的路徑）。</summary>
	private bool leaseYieldOn;
	private bool inputYieldUnavailableLogged;
	private readonly InputYieldTracker inputYield = new(InputYieldSettleMilliseconds);
	private bool moveIssued;

	// The aethernet hop in flight. Ids and positions only - the player object is re-read every frame.
	private uint hopOriginTerritory;
	private uint hopShardId;
	private uint hopShardTerritory;
	private Vector3? hopShardPosition;
	private bool hopTransitionSeen;
	private readonly Stopwatch hopIdleClock = new();

	// 只中止自己請 Lifestream 做的傳送：發出後看過它忙、再看到它閒＝已結束；一直沒看到它忙也不久留，
	// 以免之後中止到別人（使用者或別的插件）發起的 Lifestream 工作。
	private static readonly TimeSpan LifestreamOwnershipGrace = TimeSpan.FromSeconds(5);
	private bool lifestreamOwned;
	private bool lifestreamSeenBusy;
	private readonly Stopwatch lifestreamOwnedClock = new();

	// 走向乙太之光時只記座標與 BaseId（值），不留物件表的包裝。
	private int aetheryteApproaches;
	private Vector3 approachAetherytePosition;
	private uint approachAetheryteBaseId;

	// 接近目標：只記發現當下抄下的 GameObjectId 與座標，每幀從物件表重查（物件表的包裝會就地換人）。
	private ulong approachObjectId;
	private Vector3 approachLastSeen;
	private Vector3 approachPlannedFor;
	private Vector3 approachDestination;
	private long approachIssuedAt;
	private int approachRepaths;
	private long approachNearUntargetableSince;
	private bool approachTargetableSeen;

	/// <summary>找告示板物件的半徑：抵達判定是 6 米，互動距離由遊戲判。</summary>
	private const float BoardSearchRadius = 12.0f;

	/// <summary>
	/// 路徑走完仍不在告示板的互動距離內：朝告示板物件本身（不是記錄的位置）再走，停在離它這麼遠處；最多這麼多次。
	/// 送出後這段時間內尋路還沒開始也不算走完。
	/// </summary>
	private const float BoardNudgeStandOff = 2.0f;
	private const int MaxBoardNudges = 2;
	private const long BoardNudgeGraceMilliseconds = 1_000;
	private int boardNudges;
	private long boardNudgeAt;

	// 自動接取：出發當下決定要不要接、接哪一張（0＝不接）；告示板物件與視窗每幀照編號／名字重找。
	private uint acceptBillRowId;
	private IReadOnlyList<uint> acceptBoardIds = [];
	private HuntBoardMenuExpectation? acceptMenu;
	private readonly BillAcceptMachine acceptMachine = new();
	private readonly HuntYesAlreadyPause yesAlready = new();
	private readonly List<string> menuEntries = [];
	private bool menuListenerRegistered;

	private readonly EngageMachine engageMachine = new();
	private uint engageTerritory;

	// 開打前走近：只記送出路徑時目標的座標（值）；目標每幀照 id 重查。
	private bool engageMoveIssued;
	private Vector3 engageMovePlannedFor;
	private int engageLegLogged;

	/// <summary>開始開打時 WrathCombo 的狀態（log 與交還說明用）；null＝可接手，會先請它開打。</summary>
	private string? engageNoWrathReason;

	/// <summary>開打交還後短時間內盯一下有沒有進戰鬥（戰鬥插件晚一步接手）；只記 log、不改結果。</summary>
	private readonly record struct LateCombatWatch(ulong ObjectId, string Name, long HandedBackAt, uint Territory);

	private const long LateCombatWindowMilliseconds = 5_000;
	private LateCombatWatch? lateCombatWatch;

	/// <summary>
	/// Starts the trip to a hunt board. Returns false (and says why via
	/// <see cref="StatusText"/>) when it could not start.
	/// </summary>
	/// <param name="startingStatus">First line shown to the user; null keeps the board wording.</param>
	public bool GoToHuntBoard(HuntBoardLocation board, uint orderTypeRowId, string? startingStatus = null)
		=> StartTrip(board, orderTypeRowId, startingStatus, board.Name.Length > 0 ? board.Name : Strings.HuntAssistBoard, true, orderTypeRowId);

	/// <summary>到使用者記錄的告示板位置；與 <see cref="GoToLocation"/> 相同，只多記下抵達後要接的通緝令。</summary>
	public bool GoToRecordedHuntBoard(HuntBoardLocation destination, uint orderTypeRowId)
		=> StartTrip(destination, 0, Strings.TravelAssistStatusTeleporting, Strings.HuntAssistBoard, false, orderTypeRowId);

	/// <summary>
	/// The same trip, for a destination that is not a hunt board (a point of interest, or a
	/// position the player recorded themselves). Movement only - nothing is interacted with
	/// on arrival.
	/// </summary>
	/// <param name="destinationName">狀態文字裡的稱呼；null＝用目的地物件的遊戲名稱，再沒有就說「目的地」。</param>
	public bool GoToLocation(HuntBoardLocation destination, string startingStatus, string? destinationName = null)
		=> StartTrip(destination, 0, startingStatus, destinationName ?? (destination.Name.Length > 0 ? destination.Name : Strings.TravelAssistDestination), false, 0);

	/// <param name="billRowId">告示板行程要接的通緝令；開了自動接取才記下。</param>
	private bool StartTrip(HuntBoardLocation board, uint orderTypeRowId, string? startingStatus, string label, bool isHuntBoard, uint billRowId) {
		if (IsRunning) {
			StatusText = Strings.HuntAssistAlreadyRunning;
			return false;
		}

		if (!Service.ClientState.IsLoggedIn || Service.ObjectTable.LocalPlayer is null) return false;

		if (Service.Condition.IsBoundByDuty()) {
			Fail(Strings.HuntAssistStoppedInDuty);
			return false;
		}

		target = board;
		targetLabel = label;
		targetIsHuntBoard = isHuntBoard;
		ActiveOrderTypeRowId = orderTypeRowId;
		teleportIssued = false;
		moveIssued = false;
		aetheryteApproaches = 0;
		boardNudges = 0;
		acceptBillRowId = billRowId is not 0 && System.HuntAssistConfig.AutoAcceptBill ? billRowId : 0;
		acceptBoardIds = acceptBillRowId is 0 ? [] : HuntBoards.GetBoardObjectIds(acceptBillRowId);
		Step = HuntAssistStep.Teleporting;
		StatusText = startingStatus ?? string.Format(Strings.HuntAssistStatusTeleporting, label);
		stepClock.Restart();

		Service.Log.Information($"[HuntAssist] 出發：目的地 {board.EObjectId}（區域 {board.TerritoryId} {board.ZoneName}，{FormatPosition(board.Position)}），" +
		                        $"傳送用乙太之光 {board.PrimaryAetheryteId}（區域 {board.PrimaryTerritoryId}），" +
		                        $"最近的城內乙太之晶 {board.NearestAetheryteId}（離目的地 {board.NearestAetheryteDistance:F0} 米）；目前區域 {Service.ClientState.TerritoryType}。");

		if (acceptBillRowId is not 0) Service.Log.Information($"[HuntAssist] 抵達後自動接取通緝令 {acceptBillRowId}（告示板物件 {string.Join("/", acceptBoardIds)}）。");

		if (!Lifestream.IsInstalled) {
			PrintMessage(Strings.HuntAssistLifestreamMissing);
		}

		TripSerial++;
		return true;
	}

	/// <summary>
	/// Teleports to the zone the currently-held bill's mark lives in. The aetheryte is not
	/// simply the nearest one - <see cref="HuntTargets"/> picks whichever makes the following
	/// patrol shortest, so this step already sets up the next one.
	/// </summary>
	/// <param name="patrolOnArrival">抵達後直接進巡邏（前置條件與 <see cref="StartPatrol"/> 相同，不成立就照它的訊息停下）。</param>
	public bool GoToTargetZone(HuntTargetInfo targetInfo, uint orderTypeRowId, bool patrolOnArrival) {
		if (IsRunning) {
			StatusText = Strings.HuntAssistAlreadyRunning;
			return false;
		}

		if (!Service.ClientState.IsLoggedIn || Service.ObjectTable.LocalPlayer is null) return false;

		if (Service.Condition.IsBoundByDuty()) {
			Fail(Strings.HuntAssistStoppedInDuty);
			return false;
		}

		if (!LaunchTargetZoneTrip(targetInfo, orderTypeRowId, patrolOnArrival)) return false;

		TripSerial++;
		return true;
	}

	/// <summary><see cref="GoToTargetZone"/> 的本體，不算新的一趟（接取後接著出發用）。false 時原因已寫進狀態文字。</summary>
	private bool LaunchTargetZoneTrip(HuntTargetInfo targetInfo, uint orderTypeRowId, bool patrolOnArrival) {
		if (targetInfo.AetheryteId is 0) {
			// Nothing to teleport to (some zones have no aetheryte at all) - flag it instead.
			PlaceMapFlag(targetInfo.TerritoryId, targetInfo.MapId, Vector3.Zero, false);
			StatusText = Strings.HuntAssistNoAetheryte;
			PrintMessage(StatusText);
			return false;
		}

		if (Service.ClientState.TerritoryType == targetInfo.TerritoryId) {
			StatusText = Strings.HuntAssistAlreadyInZone;
			PrintMessage(StatusText);
			return false;
		}

		if (Service.Condition[ConditionFlag.InCombat]) {
			Fail(Strings.HuntAssistStoppedInCombat);
			return false;
		}

		var viaLifestream = Lifestream.IsInstalled;
		var started = viaLifestream
			? Lifestream.Teleport(targetInfo.AetheryteId)
			: TeleportWithGameFunction(targetInfo.AetheryteId);

		if (!started) {
			LogTeleportNotStarted(viaLifestream, targetInfo.AetheryteId);
			Fail(Strings.HuntAssistTeleportFailed);
			return false;
		}

		if (viaLifestream) MarkLifestreamRequested();

		zoneTarget = targetInfo;
		patrolAfterZone = patrolOnArrival;
		target = null;
		ActiveOrderTypeRowId = orderTypeRowId;
		teleportIssued = true;
		moveIssued = false;
		Step = HuntAssistStep.TeleportingToZone;
		StatusText = Strings.HuntAssistStatusTeleportingZone;
		stepClock.Restart();
		return true;
	}

	/// <summary>
	/// Walks the zone's known spawn points for the mark's rank, in a short greedy route from
	/// wherever the player is standing, and stops as soon as the mark shows up.
	///
	/// Finding the mark ends the run (after moving closer, see <see cref="HuntAssistConfig.ApproachFoundTarget"/>) and hands
	/// control back; only <see cref="HuntAssistConfig.AutoEngageTarget"/> goes on to target it and start auto-attack. Manual movement pauses it (or ends it, with the yield option off or an older vnavmesh) -
	/// clicking patrol again re-plans from the new position.
	/// </summary>
	public bool StartPatrol(HuntTargetInfo targetInfo, uint orderTypeRowId) {
		if (IsRunning) {
			StatusText = Strings.HuntAssistAlreadyRunning;
			return false;
		}

		if (!Service.ClientState.IsLoggedIn || Service.ObjectTable.LocalPlayer is not { } player) return false;

		if (Service.Condition.IsBoundByDuty()) {
			Fail(Strings.HuntAssistStoppedInDuty);
			return false;
		}

		if (Service.ClientState.TerritoryType != targetInfo.TerritoryId) {
			StatusText = Strings.HuntAssistPatrolWrongZone;
			PrintMessage(StatusText);
			return false;
		}

		if (!Navmesh.IsInstalled) {
			StatusText = Strings.HuntAssistPatrolNeedsNavmesh;
			PrintMessage(StatusText);
			return false;
		}

		BeginPreparingPatrol(targetInfo, orderTypeRowId);
		TripSerial++;
		return true;
	}

	/// <summary>呼叫端已確認：在目標地圖、角色在、vnavmesh 有裝。</summary>
	private void BeginPreparingPatrol(HuntTargetInfo targetInfo, uint orderTypeRowId) {
		// The point list is deliberately NOT resolved here. Building it needs the zone's Map
		// row, which can still be settling right after a zone change, and nothing about "not
		// ready yet" should look like "there is nothing to patrol". Prepare, with a timeout.
		patrolRemaining.Clear();
		patrolTotal = 0;
		patrolRound = 1;
		patrolRoundStartedAt = Environment.TickCount64;
		patrolRoundWaitLogged = false;
		patrolWaypoint = null;
		patrolTarget = targetInfo;
		target = null;
		zoneTarget = null;
		patrolAfterZone = false;
		ActiveOrderTypeRowId = orderTypeRowId;
		moveIssued = false;
		patrolFlying = false;
		navmeshClock.Reset();

		Step = HuntAssistStep.PreparingPatrol;
		StatusText = Strings.HuntAssistStatusPreparing;
		stepClock.Restart();
	}

	/// <summary>
	/// Waits until the spawn points can actually be placed and the navmesh can answer for this
	/// zone, then starts the run.
	///
	/// The distinction this step exists to protect: zero points is never "finished". Either the
	/// data is not ready (retry, then say so), or the zone genuinely has none (say that
	/// instead) - neither is a completed patrol. The mesh is held to exactly the same rule.
	/// </summary>
	private void UpdatePreparingPatrol() {
		if (patrolTarget is not { } targetInfo) {
			Cancel();
			return;
		}

		if (!HuntSpawnPoints.TryGetSpawnPoints(targetInfo.TerritoryId, targetInfo.Rank, out var spawnPoints)) {
			if (stepClock.Elapsed > SpawnDataTimeout) Fail(Strings.HuntAssistSpawnDataNotReady);
			return;
		}

		if (spawnPoints.Count is 0) {
			Fail(Strings.HuntAssistNoSpawnData);
			return;
		}

		// Checked after the spawn data on purpose: this wait can be much longer than
		// SpawnDataTimeout, and that timeout runs off stepClock, so gating here first would let
		// a slow mesh build expire the *spawn data* deadline and blame the wrong thing.
		if (!NavmeshReadyOrWaiting()) return;

		patrolRemaining.Clear();
		patrolRemaining.AddRange(spawnPoints);
		patrolTotal = patrolRemaining.Count;

		patrolKey = new PatrolPointMemory.Key(targetInfo.TerritoryId, targetInfo.BNpcBaseId, (int)targetInfo.Rank);
		var (visited, skipped) = patrolMemory.Exclude(patrolKey, patrolRemaining, Environment.TickCount64);
		var memoryNote = visited + skipped is 0
			? $"沒有 {PatrolMemoryLifetime.TotalMinutes:F0} 分鐘內巡過或跳過的點"
			: $"{visited} 個 {PatrolMemoryLifetime.TotalMinutes:F0} 分鐘內巡過、{skipped} 個跳過，這次不再去";
		if (patrolRemaining.Count is 0) {
			// 全部都記得＝使用者要再巡一輪，不是「已巡完」。
			patrolMemory.Forget(patrolKey);
			patrolRemaining.AddRange(spawnPoints);
			memoryNote = $"{visited + skipped} 個全在 {PatrolMemoryLifetime.TotalMinutes:F0} 分鐘內巡過或跳過，重新巡一輪";
		}

		patrolFlying = System.HuntAssistConfig.UseFlying && HuntFlight.IsFlyingAvailable();

		LogLeg("巡邏開始", $"目標 {targetInfo.Name}（{targetInfo.BNpcBaseId}，{targetInfo.Rank} 級），出現點共 {patrolTotal} 個；{memoryNote}；" +
		                $"從第 {patrolTotal - patrolRemaining.Count + 1}/{patrolTotal} 點起，{(patrolFlying ? "飛行" : "步行")}，偵測半徑 {DetectionRadius:F0} 米");

		// Coverage is only counted once we are actually under way - never during the mount and
		// take-off, and never before the points exist.
		if (patrolFlying && !HuntFlight.IsFlying) {
			Step = HuntAssistStep.MountingForPatrol;
			StatusText = Strings.HuntAssistStatusMounting;
			mountClock.Restart();
			mountRetryClock.Reset();
			stepClock.Restart();
			return;
		}

		BeginPatrolStep();
	}

	/// <summary>把這趟目的地的稱呼填進狀態文字。只在換步驟時呼叫，不是每幀。</summary>
	private string LabelStatus(string format) => string.Format(format, targetLabel);

	private string WalkingStatus => LabelStatus(Strings.HuntAssistStatusWalking);

	private string PatrolStatusText
		=> $"{Strings.HuntAssistStatusPatrolling} ({patrolTotal - patrolRemaining.Count}/{patrolTotal})";

	/// <summary>
	/// Marks every remaining spawn point the player can currently see as checked.
	///
	/// This is what makes the patrol "covering" rather than "visiting": one pass can sweep up
	/// several points at once, and a point never has to be flown to exactly - being within
	/// detection range of it is the whole test.
	/// </summary>
	private void ConsumeCoveredPoints(Vector3 playerPosition) {
		var radius = DetectionRadius;
		var radiusSquared = radius * radius;
		var now = Environment.TickCount64;
		var playerXZ = new Vector2(playerPosition.X, playerPosition.Z);

		for (var index = patrolRemaining.Count - 1; index >= 0; index--) {
			// Horizontal distance only. Spawn points carry no height at all (their Y is 0, not
			// the terrain height), so a 3D comparison would measure against a coordinate that
			// does not exist and never match. The conservative default radius is what absorbs
			// the altitude gained while flying.
			var point = patrolRemaining[index];
			if (Vector2.DistanceSquared(playerXZ, new Vector2(point.X, point.Z)) > radiusSquared) continue;

			patrolRemaining.RemoveAt(index);
			patrolMemory.Remember(patrolKey, point, false, now);
		}

		if (patrolWaypoint is { } waypoint && !patrolRemaining.Contains(waypoint)) {
			patrolWaypoint = null;
			moveIssued = false;
		}
	}

	private static float DetectionRadius => Math.Clamp(
		System.HuntAssistConfig.DetectionRadius,
		HuntAssistConfig.MinimumDetectionRadius,
		HuntAssistConfig.MaximumDetectionRadius);

	/// <summary>從這趟巡邏拿掉一個到不了的點，並記住它，重按巡邏時不再挑它。</summary>
	private void SkipPatrolPoint(Vector3 point, string reason, Vector3 playerPosition) {
		patrolRemaining.Remove(point);
		patrolMemory.Remember(patrolKey, point, true, Environment.TickCount64);
		if (patrolWaypoint == point) {
			patrolWaypoint = null;
			moveIssued = false;
		}

		StatusText = PatrolStatusText;
		LogLeg("巡邏跳過出現點", $"{FormatPosition(point)}：{reason}；剩 {patrolRemaining.Count}/{patrolTotal} 個", playerPosition);
	}

	/// <summary>Nearest remaining point to the player. Null when everything is covered.</summary>
	private Vector3? NextWaypoint(Vector3 playerPosition) {
		Vector3? best = null;
		var bestDistance = float.MaxValue;
		var playerXZ = new Vector2(playerPosition.X, playerPosition.Z);

		foreach (var point in patrolRemaining) {
			// Horizontal only, for the same reason as ConsumeCoveredPoints.
			var distance = Vector2.DistanceSquared(playerXZ, new Vector2(point.X, point.Z));
			if (distance >= bestDistance) continue;

			bestDistance = distance;
			best = point;
		}

		return best;
	}

	/// <summary>Stops everything this controller started. Safe to call at any time.</summary>
	public void Cancel() {
		NoteEnd(HuntTripEnd.Cancelled);
		EndAutomation();

		if (!IsRunning) {
			EndMovementSupport();
			return;
		}

		// 巡邏與前往目標地圖沒有 target，用通用的說法。
		var status = target is not null ? string.Format(Strings.TravelAssistStatusCancelledTo, targetLabel) : Strings.HuntAssistStatusCancelled;
		LogEnd("取消", status);
		StopMovement();
		EndMovementSupport();
		Step = HuntAssistStep.Stopped;
		StatusText = status;
		stepClock.Reset();
		target = null;
		zoneTarget = null;
		patrolAfterZone = false;
		patrolTarget = null;
		approachObjectId = 0;
		patrolRemaining.Clear();
		patrolTotal = 0;
		patrolWaypoint = null;
		patrolFlying = false;
		mountClock.Reset();
		mountRetryClock.Reset();
		navmeshClock.Reset();
		ActiveOrderTypeRowId = 0;
	}

	/// <summary>Ticked from the framework update. Cheap no-op when nothing is running.</summary>
	public void Update() {
		if (lateCombatWatch is not null) WatchLateCombat();
		if (!IsRunning) return;

		if (!Service.ClientState.IsLoggedIn) {
			Cancel();
			return;
		}

		TrackLifestreamOwnership();

		if (FrameConditions.IsBoundByDuty(Service.Condition)) {
			StopMovement();
			Fail(Strings.HuntAssistStoppedInDuty);
			return;
		}

		UpdateMovementSupport();

		if (Step is HuntAssistStep.TeleportingToZone) {
			UpdateTeleportToZone();
			return;
		}

		if (Step is HuntAssistStep.PreparingPatrol) {
			UpdatePreparingPatrol();
			return;
		}

		if (Step is HuntAssistStep.MountingForPatrol) {
			UpdateMountingForPatrol();
			return;
		}

		if (Step is HuntAssistStep.Patrolling) {
			if (Service.ObjectTable.LocalPlayer is { } patrolPlayer) UpdatePatrol(patrolPlayer.Position);
			return;
		}

		if (Step is HuntAssistStep.ApproachingTarget) {
			if (Service.ObjectTable.LocalPlayer is { } approachPlayer) UpdateApproachingTarget(approachPlayer.Position);
			return;
		}

		if (Step is HuntAssistStep.AcceptingBill) {
			RunHandingBackOnError(UpdateAcceptingBill, "自動接取", Strings.HuntAcceptReasonNotObtained);
			return;
		}

		if (Step is HuntAssistStep.EngagingTarget) {
			RunHandingBackOnError(UpdateEngagingTarget, "自動開打", Strings.HuntEngageReasonNoCombat);
			return;
		}

		if (target is not { } board) {
			Cancel();
			return;
		}

		// Ahead of the local player check: the hop's loading screen is exactly when there is no local player.
		if (Step is HuntAssistStep.WaitingForAethernet) {
			UpdateWaitingForAethernet();
			return;
		}

		if (Service.ObjectTable.LocalPlayer is not { } player) return;

		switch (Step) {
			case HuntAssistStep.Teleporting:
				UpdateTeleport(board);
				break;

			case HuntAssistStep.AethernetHop:
				UpdateAethernetHop(board, player.Position);
				break;

			case HuntAssistStep.ApproachingAetheryte:
				UpdateApproachingAetheryte(player.Position);
				break;

			case HuntAssistStep.Walking:
				UpdateWalking(board, player.Position);
				break;
		}
	}

	private void UpdateTeleport(HuntBoardLocation board) {
		// Arrived (or we were already there to begin with). The teleport can legitimately land
		// in a neighbouring city zone - the Maelstrom board is in Limsa's Upper Decks but the
		// aetheryte is in the Lower Decks - so accept either territory here and let the
		// aethernet hop carry us the rest of the way.
		var territory = Service.ClientState.TerritoryType;
		if (territory == board.TerritoryId || territory == board.PrimaryTerritoryId) {
			// Waits here rather than falling through: from inside the city, falling through would teleport.
			if (PlayerSettled()) {
				LogLeg(teleportIssued ? "傳送完成" : "已在目的城市，不傳送", "區域相符、讀取畫面已結束、角色可操作");
				EnterStep(HuntAssistStep.AethernetHop, Strings.HuntAssistStatusAethernet);
			}
			else if (stepClock.Elapsed > TeleportTimeout) {
				Fail(Strings.HuntAssistStoppedTimeout);
			}

			return;
		}

		if (!teleportIssued) {
			if (Service.Condition[ConditionFlag.InCombat]) {
				Fail(Strings.HuntAssistStoppedInCombat);
				return;
			}

			if (board.PrimaryAetheryteId is 0) {
				Fail(targetIsHuntBoard ? Strings.HuntAssistNoBoardData : Strings.TravelAssistNoDestinationData);
				return;
			}

			var viaLifestream = Lifestream.IsInstalled;
			var started = viaLifestream
				? Lifestream.Teleport(board.PrimaryAetheryteId)
				: TeleportWithGameFunction(board.PrimaryAetheryteId);

			if (!started) {
				LogTeleportNotStarted(viaLifestream, board.PrimaryAetheryteId);
				Fail(Strings.HuntAssistTeleportFailed);
				return;
			}

			if (viaLifestream) MarkLifestreamRequested();

			teleportIssued = true;
			stepClock.Restart();
			return;
		}

		if (stepClock.Elapsed > TeleportTimeout) {
			Fail(Strings.HuntAssistStoppedTimeout);
		}
	}

	private void UpdateAethernetHop(HuntBoardLocation board, Vector3 playerPosition) {
		// Only Lifestream can drive the aethernet menu; without it we just walk further.
		if (!Lifestream.IsInstalled || board.NearestAetheryteId is 0) {
			LogLeg("不搭城內乙太之晶", Lifestream.IsInstalled ? "這個目的地沒有城內乙太之晶資料" : "沒有安裝 Lifestream", playerPosition);
			EnterStep(HuntAssistStep.Walking, WalkingStatus);
			return;
		}

		if (Lifestream.IsBusy) {
			if (stepClock.Elapsed > AethernetTimeout) {
				LogLeg("不搭城內乙太之晶", $"Lifestream 忙碌超過 {AethernetTimeout.TotalSeconds:F0} 秒", playerPosition);
				EnterStep(HuntAssistStep.Walking, WalkingStatus);
			}

			return;
		}

		// The aethernet menu only opens in range of an aetheryte or shard. Asking for the
		// active one is a real state check, not a guess about where the teleport dropped us.
		var activeAetheryte = Lifestream.ActiveAetheryte;

		// 告示板在別的區域時走路到不了，只剩城內傳送一條路（黑渦團告示板就是這樣）。
		if (activeAetheryte is 0 && Service.ClientState.TerritoryType != board.TerritoryId && aetheryteApproaches < MaxAetheryteApproaches && Navmesh.IsInstalled) {
			if (!Navmesh.IsReady) {
				if (stepClock.Elapsed <= NavmeshBuildTimeout) return;
			}
			else if (TryStartAetheryteApproach(playerPosition)) {
				return;
			}
		}

		if (activeAetheryte is 0 || activeAetheryte == board.NearestAetheryteId) {
			LogLeg("不搭城內乙太之晶", activeAetheryte is 0 ? "身邊沒有可用的乙太之光／城內乙太之晶" : $"已在最近的城內乙太之晶 {activeAetheryte} 旁", playerPosition);
			EnterStep(HuntAssistStep.Walking, WalkingStatus);
			return;
		}

		// Distances only compare inside one territory. When the board is in another city zone
		// the hop is the only way in, so take it unconditionally.
		if (Service.ClientState.TerritoryType == board.TerritoryId) {
			// Do not hop when we are already closer to the board than the shard is.
			var currentDistance = Vector2.Distance(
				new Vector2(playerPosition.X, playerPosition.Z),
				new Vector2(board.Position.X, board.Position.Z));

			if (currentDistance <= board.NearestAetheryteDistance + AethernetWorthwhileMargin) {
				LogLeg("不搭城內乙太之晶", $"離目的地 {currentDistance:F0} 米，搭了省不到 {AethernetWorthwhileMargin:F0} 米", playerPosition);
				EnterStep(HuntAssistStep.Walking, WalkingStatus);
				return;
			}
		}

		if (!Lifestream.AethernetTeleport(board.NearestAetheryteId)) {
			LogLeg("不搭城內乙太之晶", $"Lifestream 不受理傳送到 {board.NearestAetheryteId}", playerPosition);
			EnterStep(HuntAssistStep.Walking, WalkingStatus);
			return;
		}

		MarkLifestreamRequested();

		hopOriginTerritory = Service.ClientState.TerritoryType;
		hopShardId = board.NearestAetheryteId;
		hopShardPosition = HuntBoards.TryGetAetheryteLocation(hopShardId, out hopShardTerritory, out var shardPosition) ? shardPosition : null;
		hopTransitionSeen = false;
		hopIdleClock.Reset();

		LogLeg("搭城內乙太之晶", $"從 {activeAetheryte} 傳送到 {hopShardId}", playerPosition);
		EnterStep(HuntAssistStep.WaitingForAethernet, Strings.HuntAssistStatusAethernet);
	}

	/// <summary>
	/// 走到最近的乙太之光旁，之後回到 <see cref="UpdateAethernetHop"/> 重試。
	/// 回 false＝沒有動身（附近找不到乙太之光、旁邊沒有可走的地面），呼叫端照原本的方式收尾。
	/// </summary>
	private bool TryStartAetheryteApproach(Vector3 playerPosition) {
		if (!TryFindNearestAetheryte(playerPosition, out var aetheryte, out var baseId)) {
			LogLeg("不走向乙太之光", $"{AetheryteSearchRadius:F0} 米內找不到乙太之光", playerPosition);
			return false;
		}

		var stand = HuntAssistGeometry.StandPointNear(aetheryte, playerPosition, AetheryteStandOff);
		var destination = Navmesh.PointOnFloor(stand + new Vector3(0.0f, FloorProbeLift, 0.0f))
		                  ?? Navmesh.NearestPoint(stand)
		                  ?? Navmesh.NearestPoint(aetheryte, 10.0f, 10.0f);

		// 城裡短距離一律用走的：沒騎乘時要求飛行路徑，vnavmesh 會停在原地。
		if (destination is null || !MoveWithYield(destination.Value)) {
			LogLeg("不走向乙太之光", $"乙太之光 {baseId} 旁找不到可走的地面", playerPosition);
			return false;
		}

		aetheryteApproaches++;
		approachAetherytePosition = aetheryte;
		approachAetheryteBaseId = baseId;
		var distance = HuntAssistGeometry.HorizontalDistance(playerPosition, aetheryte);
		LogLeg("走向乙太之光", $"離乙太之光 {baseId} 水平 {distance:F0} 米、身邊沒有可用的乙太之光，告示板又在別的區域；先走過去再試城內傳送" +
		                  $"（第 {aetheryteApproaches}/{MaxAetheryteApproaches} 次，尋路終點 {FormatPosition(destination)}）", playerPosition);
		EnterStep(HuntAssistStep.ApproachingAetheryte, Strings.HuntAssistStatusAethernet);
		return true;
	}

	/// <summary>走到乙太之光旁、走太久或尋路停了，都回到城內傳送那一步重新判斷。次數上限在呼叫端。</summary>
	private void UpdateApproachingAetheryte(Vector3 playerPosition) {
		if (Service.Condition[ConditionFlag.InCombat]) {
			StopMovement();
			Fail(Strings.HuntAssistStoppedInCombat);
			return;
		}

		var distance = HuntAssistGeometry.HorizontalDistance(playerPosition, approachAetherytePosition);
		var why = distance <= AetheryteApproachRadius ? "已走到乙太之光旁"
			: stepClock.Elapsed > AetheryteApproachTimeout ? $"走了 {AetheryteApproachTimeout.TotalSeconds:F0} 秒還沒到"
			: stepClock.Elapsed >= MoveStartGrace && !Navmesh.PathfindInProgress && !Navmesh.IsPathRunning ? "尋路已停"
			: null;

		if (why is null) return;

		Navmesh.Stop();
		LogLeg("再試城內傳送", $"{why}（離乙太之光 {approachAetheryteBaseId} 水平 {distance:F0} 米）", playerPosition);
		EnterStep(HuntAssistStep.AethernetHop, Strings.HuntAssistStatusAethernet);
	}

	/// <summary>物件表裡水平最近、可選取的乙太之光。只抄出座標與 BaseId，不留包裝；框架執行緒限定。</summary>
	private static bool TryFindNearestAetheryte(Vector3 playerPosition, out Vector3 position, out uint baseId) {
		position = default;
		baseId = 0;
		var found = false;
		var best = AetheryteSearchRadius;

		foreach (var gameObject in Service.ObjectTable) {
			if (gameObject.ObjectKind is not ObjectKind.Aetheryte || !gameObject.IsTargetable) continue;

			var candidate = gameObject.Position;
			var distance = HuntAssistGeometry.HorizontalDistance(playerPosition, candidate);
			if (distance > best) continue;

			best = distance;
			position = candidate;
			baseId = gameObject.BaseId;
			found = true;
		}

		return found;
	}

	/// <summary>
	/// Waits until the hop has really happened. Lifestream goes idle the moment it clicks the
	/// destination, before the character moves - planning the walk then starts it from the old
	/// spot, and vnavmesh keeps chasing that path after the hop. In-city hops keep the territory,
	/// so the loading screen and the landing spot are the only signals.
	/// </summary>
	private void UpdateWaitingForAethernet() {
		var player = Service.ObjectTable.LocalPlayer;
		var territory = Service.ClientState.TerritoryType;

		// Loading signals only: being untargetable can also just mean the aetheryte menu is still up.
		if (player is null || Service.Condition[ConditionFlag.BetweenAreas] || Service.Condition[ConditionFlag.BetweenAreas51] || territory != hopOriginTerritory) {
			hopTransitionSeen = true;
		}

		if (Lifestream.IsBusy) {
			hopIdleClock.Reset();

			if (stepClock.Elapsed > AethernetTimeout) {
				// 只中止自己發出的；旗標已放掉＝忙的是別人的工作，不碰。
				var ours = lifestreamOwned;
				if (ours) Lifestream.Abort();
				LogLeg("城內傳送放棄", ours
					? $"Lifestream 忙碌超過 {AethernetTimeout.TotalSeconds:F0} 秒，已中止，改用走的"
					: $"Lifestream 忙碌超過 {AethernetTimeout.TotalSeconds:F0} 秒，但忙的不是本插件發出的傳送，不中止，改用走的");
				EnterStep(HuntAssistStep.Walking, WalkingStatus);
			}

			return;
		}

		if (!hopIdleClock.IsRunning) hopIdleClock.Restart();

		if (!PlayerSettled()) {
			if (hopIdleClock.Elapsed > AethernetTimeout) Fail(Strings.HuntAssistStoppedTimeout);
			return;
		}

		float? shardDistance = hopShardPosition is { } shard && territory == hopShardTerritory && player is not null
			? Vector2.Distance(new Vector2(player.Position.X, player.Position.Z), new Vector2(shard.X, shard.Z))
			: null;
		var distanceText = shardDistance is { } known ? $"{known:F0} 米" : "距離不明";

		if (shardDistance <= AethernetArrivalRadius || hopTransitionSeen) {
			var how = shardDistance <= AethernetArrivalRadius ? "已在目的城內乙太之晶附近" : "讀取畫面已結束";
			LogLeg("城內傳送完成", $"{how}（離城內乙太之晶 {hopShardId} {distanceText}）、角色可操作，共等 {stepClock.Elapsed.TotalSeconds:F1} 秒");
			EnterStep(HuntAssistStep.Walking, WalkingStatus);
			return;
		}

		if (hopIdleClock.Elapsed < AethernetStartTimeout) return;

		LogLeg("城內傳送沒有發生", $"Lifestream 閒置 {AethernetStartTimeout.TotalSeconds:F0} 秒仍沒看到讀取畫面（離城內乙太之晶 {hopShardId} {distanceText}），改從原地走");
		EnterStep(HuntAssistStep.Walking, WalkingStatus);
	}

	private void UpdateWalking(HuntBoardLocation board, Vector3 playerPosition) {
		// A navmesh only covers one territory, and world coordinates are only comparable inside
		// one. If the aethernet hop did not (or could not) put us in the board's zone, say so
		// and flag it on the map rather than walking into a wall.
		if (Service.ClientState.TerritoryType != board.TerritoryId) {
			PlaceMapFlag(board);
			Finish(LabelStatus(Strings.HuntAssistWrongZone));
			return;
		}

		var distance = Vector3.Distance(playerPosition, board.Position);

		if (distance <= ArrivalRadius || boardNudges > 0) {
			// 要自動接取時站進遊戲的互動距離才停；路徑走完了還不夠近就朝告示板物件再走，次數用完才交給接取那一步判斷。
			if (acceptBillRowId is not 0 && !BoardInteractable(playerPosition, out var boardPosition, out var boardId)) {
				var now = Environment.TickCount64;
				if (moveIssued && (Navmesh.PathfindInProgress || Navmesh.IsPathRunning || boardNudges > 0 && now - boardNudgeAt < BoardNudgeGraceMilliseconds)) {
					// 頂在告示板前路徑永遠不結束時，也要照走路的戰鬥／時限規則停下。
					StopWalkOnCombatOrTimeout();
					return;
				}
				if (boardPosition is { } boardAt && boardNudges < MaxBoardNudges && TryNudgeTowardBoard(boardAt, boardId, playerPosition, now)) return;
			}

			StopMovement();
			if (acceptBillRowId is not 0) {
				BeginAcceptingBill(playerPosition);
				return;
			}

			Finish(LabelStatus(Strings.HuntAssistStatusArrived));
			return;
		}

		if (!Navmesh.IsInstalled) {
			PlaceMapFlag(board);
			Finish(LabelStatus(Strings.HuntAssistNavmeshMissing));
			return;
		}

		if (!moveIssued) {
			// A path planned during a loading screen starts from where the character was before it.
			if (!PlayerSettled()) {
				if (stepClock.Elapsed > NavmeshBuildTimeout) Fail(Strings.HuntAssistStoppedTimeout);
				return;
			}

			// The mesh for a freshly entered zone can still be building.
			if (!Navmesh.IsReady) {
				if (stepClock.Elapsed > NavmeshBuildTimeout) {
					PlaceMapFlag(board);
					Finish(LabelStatus(Strings.HuntAssistNavmeshNotReady));
				}

				return;
			}

			// The Level sheet position sits on the board model, which may be slightly off-mesh.
			var onFloor = Navmesh.PointOnFloor(board.Position + new Vector3(0.0f, FloorProbeLift, 0.0f));
			var nearest = onFloor is null ? Navmesh.NearestPoint(board.Position, 10.0f, 10.0f) : null;
			var destination = onFloor ?? nearest ?? board.Position;

			if (!MoveWithYield(destination)) {
				PlaceMapFlag(board);
				Finish(LabelStatus(Strings.HuntAssistNavmeshNotReady));
				return;
			}

			var source = onFloor is not null ? "目的地底下的地面" : nearest is not null ? "離目的地最近的網格點" : "目的地原始座標";
			LogLeg("開始走路", $"目的地 {FormatPosition(board.Position)}，尋路終點 {FormatPosition(destination)}（{source}），直線 {distance:F0} 米", playerPosition);

			moveIssued = true;
			stepClock.Restart();
			return;
		}

		if (StopWalkOnCombatOrTimeout()) return;

		// vnavmesh going idle means it either arrived or the player took the controls back
		// (its "cancel path on user input" option). Either way we stop rather than re-issue.
		if (stepClock.Elapsed < MoveStartGrace) return;
		if (Navmesh.PathfindInProgress || Navmesh.IsPathRunning) return;

		Finish(Strings.HuntAssistStatusStopped, HuntTripEnd.UserTookOver);
	}

	/// <summary>走路那一步已送出移動之後才用（<see cref="stepClock"/> 從送出那一刻起算）。回 true＝已停下。</summary>
	private bool StopWalkOnCombatOrTimeout() {
		if (Service.Condition[ConditionFlag.InCombat]) {
			StopMovement();
			Fail(Strings.HuntAssistStoppedInCombat);
			return true;
		}

		if (stepClock.Elapsed > WalkTimeout) {
			StopMovement();
			Fail(Strings.HuntAssistStoppedTimeout);
			return true;
		}

		return false;
	}

	private void UpdateTeleportToZone() {
		if (zoneTarget is not { } targetInfo) {
			Cancel();
			return;
		}

		if (Service.ClientState.TerritoryType == targetInfo.TerritoryId && !Service.Condition[ConditionFlag.BetweenAreas]) {
			if (!patrolAfterZone) {
				Finish(Strings.HuntAssistStatusArrivedZone);
				return;
			}

			// 巡邏要角色可操作、Lifestream 已收手；等不到就照傳送逾時停。
			if (PlayerSettled() && !Lifestream.IsBusy) {
				ContinueWithPatrol(targetInfo);
				return;
			}
		}

		if (stepClock.Elapsed > TeleportTimeout) {
			Fail(Strings.HuntAssistStoppedTimeout);
		}
	}

	/// <summary>抵達目標地圖後接著巡邏。前置條件不成立就用 <see cref="StartPatrol"/> 的訊息停下；生成點與網格的等待在準備步驟裡。</summary>
	private void ContinueWithPatrol(HuntTargetInfo targetInfo) {
		if (!Navmesh.IsInstalled) {
			Fail(Strings.HuntAssistPatrolNeedsNavmesh);
			return;
		}

		LogLeg("抵達目標地圖，接著巡邏", $"傳送共 {stepClock.Elapsed.TotalSeconds:F1} 秒；目標 {targetInfo.Name}（{targetInfo.BNpcBaseId}）");
		BeginPreparingPatrol(targetInfo, ActiveOrderTypeRowId);
	}

	/// <summary>
	/// Gets the character airborne before the patrol starts. Entirely optional - every exit
	/// from here continues the patrol, on foot if need be.
	/// </summary>
	private void UpdateMountingForPatrol() {
		if (patrolTarget is null) {
			Cancel();
			return;
		}

		if (HuntFlight.IsFlying) {
			BeginPatrolStep();
			return;
		}

		// Never fight the game for a mount: combat, a broken lookup or simply running out of
		// patience all mean "walk instead".
		if (Service.Condition[ConditionFlag.InCombat] || mountClock.Elapsed > MountTimeout) {
			patrolFlying = false;
			BeginPatrolStep();
			return;
		}

		if (mountRetryClock.IsRunning && mountRetryClock.Elapsed < MountRetryInterval) return;

		if (HuntFlight.IsMounted) {
			HuntFlight.TryTakeOff();
		}
		else {
			HuntFlight.TryMount();
		}

		mountRetryClock.Restart();
	}

	private void BeginPatrolStep() {
		Step = HuntAssistStep.Patrolling;
		StatusText = PatrolStatusText;
		moveIssued = false;
		patrolWaypoint = null;
		navmeshClock.Reset();
		stepClock.Restart();
	}

	/// <summary>
	/// Gate in front of every navmesh query the patrol makes. A mesh that is still building answers
	/// every query with null, which at the call site is indistinguishable from "that spawn point is
	/// unreachable" - handled by dropping the point, one per frame, so a whole route would empty itself
	/// and report a *completed* patrol the character never walked. Waiting is the only honest answer,
	/// and the timeout turns the wait into an error rather than a success. Checked every leg, not once:
	/// vnavmesh can go back to not-ready mid-run (it reloads the mesh on a zone change or a rebuild).
	/// </summary>
	/// <returns>
	/// True when queries can be trusted. False means "wait" - or, once the timeout is up, that
	/// the run has just been failed, in which case the caller must simply return.
	/// </returns>
	private bool NavmeshReadyOrWaiting() {
		if (Navmesh.IsReady) return true;

		if (!navmeshClock.IsRunning) {
			navmeshClock.Restart();
			StatusText = Strings.HuntAssistStatusNavmeshBuilding;
		}

		if (navmeshClock.Elapsed > NavmeshBuildTimeout) {
			StopMovement();
			Fail(Strings.HuntAssistPatrolNavmeshTimeout);
		}

		return false;
	}

	private void UpdatePatrol(Vector3 playerPosition) {
		if (patrolTarget is not { } targetInfo) {
			Cancel();
			return;
		}

		if (Service.ClientState.TerritoryType != targetInfo.TerritoryId) {
			StopMovement();
			Fail(Strings.HuntAssistPatrolWrongZone);
			return;
		}

		// Finding the mark is the whole point - stop (or move closer) the moment it is in range. We
		// only read the object table; nothing is targeted and nothing is attacked.
		if (FindTargetObject(targetInfo) is { } found) {
			var foundPosition = found.Position;
			if (System.HuntAssistConfig.ApproachFoundTarget) {
				BeginApproach(targetInfo, found.GameObjectId, foundPosition, found.IsTargetable, playerPosition);
				return;
			}

			StopMovement();
			PlaceMapFlag(targetInfo.TerritoryId, targetInfo.MapId, foundPosition, true);
			Finish(string.Format(Strings.HuntAssistTargetFound, targetInfo.Name));
			return;
		}

		if (Service.Condition[ConditionFlag.InCombat]) {
			StopMovement();
			Fail(Strings.HuntAssistStoppedInCombat);
			return;
		}

		// Sweep up everything now within detection range, including points we were not even
		// heading for. This is what lets one flight leg clear several spawn points.
		var remainingBefore = patrolRemaining.Count;
		ConsumeCoveredPoints(playerPosition);
		if (patrolRemaining.Count != remainingBefore) StatusText = PatrolStatusText;

		if (patrolRemaining.Count is 0) {
			EndPatrolRound(targetInfo, playerPosition);
			return;
		}

		if (!moveIssued) {
			// Between legs too, not just at the start: if we should be flying but have landed
			// (a forced dismount, a low ceiling, the player hopping off), get airborne again
			// before the next hop. Giving up in there clears patrolFlying, so this cannot loop.
			if (patrolFlying && !HuntFlight.IsFlying) {
				Step = HuntAssistStep.MountingForPatrol;
				StatusText = Strings.HuntAssistStatusMounting;
				mountClock.Restart();
				mountRetryClock.Reset();
				return;
			}

			// Nothing below here may run against a mesh that cannot answer: the two queries and
			// the MoveTo all report failure the same way an unreachable point does, and that
			// path removes the point. Wait instead - see NavmeshReadyOrWaiting.
			if (!NavmeshReadyOrWaiting()) return;

			if (navmeshClock.IsRunning) {
				navmeshClock.Reset();
				StatusText = PatrolStatusText;
			}

			if (NextWaypoint(playerPosition) is not { } waypoint) {
				EndPatrolRound(targetInfo, playerPosition);
				return;
			}

			// Spawn points carry no height, so seed the query with the player's own Y - they
			// are standing in this zone, which is a far better guess than 0.
			var probe = new Vector3(waypoint.X, playerPosition.Y, waypoint.Z);
			var destination = Navmesh.NearestPoint(probe, 20.0f, 500.0f)
			                  ?? Navmesh.PointOnFloor(probe, 20.0f);

			// A spawn point we cannot path to is skipped, not fatal. This is only a safe reading
			// of the failure because the mesh was confirmed ready just above - otherwise every
			// point looks like this one.
			if (destination is null) {
				SkipPatrolPoint(waypoint, "導航網格上找不到靠近它的落點", playerPosition);
				return;
			}

			var landingOffset = HuntAssistGeometry.HorizontalDistance(waypoint, destination.Value);
			if (HuntAssistGeometry.LandingMissesPoint(waypoint, destination.Value, DetectionRadius)) {
				SkipPatrolPoint(waypoint, $"尋路落點離它水平 {landingOffset:F0} 米，超過偵測半徑 {DetectionRadius:F0} 米", playerPosition);
				return;
			}

			var fly = patrolFlying && HuntFlight.IsFlying;
			if (!MoveWithYield(destination.Value, fly)) {
				SkipPatrolPoint(waypoint, "vnavmesh 不受理移動", playerPosition);
				return;
			}

			LogLeg("巡邏前往出現點", $"{FormatPosition(waypoint)}（第 {patrolTotal - patrolRemaining.Count + 1}/{patrolTotal} 點；" +
			                       $"尋路終點 {FormatPosition(destination)}，水平差 {landingOffset:F0} 米，{(fly ? "飛行" : "步行")}）", playerPosition);

			patrolWaypoint = waypoint;
			moveIssued = true;
			moveStartPosition = playerPosition;
			patrolStall.Reset();
			stepClock.Restart();
			return;
		}

		if (stepClock.Elapsed > WaypointTimeout) {
			if (patrolWaypoint is { } stale) {
				SkipPatrolPoint(stale, $"{WaypointTimeout.TotalSeconds:F0} 秒內沒有巡到", playerPosition);
			}

			patrolWaypoint = null;
			moveIssued = false;
			return;
		}

		if (stepClock.Elapsed < MoveStartGrace) return;

		if (Navmesh.PathfindInProgress) {
			patrolStall.Reset();
			return;
		}

		if (Navmesh.IsPathRunning) {
			// 移動被別的插件的租約壓住、或遊戲本身讓角色停著時本來就不會動，不算卡住。
			if (!Navmesh.MovementAllowed || HeldInPlaceByGame()) {
				patrolStall.Reset();
				return;
			}

			var now = Environment.TickCount64;
			if (patrolStall.Update(playerPosition, now) && patrolWaypoint is { } stuck) {
				var stalledFor = patrolStall.StalledSeconds(now);
				Navmesh.Stop();
				SkipPatrolPoint(stuck, $"停在離它水平 {HuntAssistGeometry.HorizontalDistance(playerPosition, stuck):F0} 米處 {stalledFor:F0} 秒沒有前進（到不了）", playerPosition);
			}

			return;
		}

		// vnavmesh went idle without the point being covered. Two very different causes, told
		// apart by whether the character actually went anywhere:
		//  * barely moved -> no path to that spawn point, skip it and carry on,
		//  * moved -> the player took the controls back, so stop rather than fight them for
		//    the character. While yielding the path stays running, so this only fires once vnavmesh really dropped it.
		if (Vector3.Distance(playerPosition, moveStartPosition) < UnreachableMoveThreshold) {
			if (patrolWaypoint is { } unreachable) SkipPatrolPoint(unreachable, "尋路停了而角色幾乎沒動（沒有路）", playerPosition);
			patrolWaypoint = null;
			moveIssued = false;
			return;
		}

		Finish(Strings.HuntAssistStatusStopped, HuntTripEnd.UserTookOver);
	}

	/// <summary>
	/// 一輪巡完沒發現目標：照設定從目前位置再巡一輪（出現點全部重來，眼前偵測半徑內的下一幀就算巡過），輪數用完才結束。
	/// 0 個點是資料問題、不是巡完，照舊直接結束。路徑不先停：下一段送出的路徑會直接取代它。
	/// </summary>
	private void EndPatrolRound(HuntTargetInfo targetInfo, Vector3 playerPosition) {
		var maxRounds = 1 + Math.Clamp(System.HuntAssistConfig.PatrolRepeatRounds, 0, HuntAssistConfig.MaximumPatrolRepeatRounds);
		if (patrolTotal > 0 && patrolRound < maxRounds
		    && HuntSpawnPoints.TryGetSpawnPoints(targetInfo.TerritoryId, targetInfo.Rank, out var spawnPoints) && spawnPoints.Count > 0) {
			// 偵測半徑蓋住整張圖時一輪瞬間就巡完；再巡是為了等目標出現，所以每輪至少要過這段時間。
			var now = Environment.TickCount64;
			if (now - patrolRoundStartedAt < PatrolMinimumRoundMilliseconds) {
				if (!patrolRoundWaitLogged) {
					patrolRoundWaitLogged = true;
					StopMovement();
					LogLeg("這輪巡得很快，原地等一下再巡", $"第 {patrolRound} 輪只花 {(now - patrolRoundStartedAt) / 1000.0:F1} 秒，等滿 {PatrolMinimumRoundMilliseconds / 1000} 秒再開始下一輪；期間照常偵測目標", playerPosition);
				}

				return;
			}

			patrolRound++;
			patrolRoundStartedAt = now;
			patrolRoundWaitLogged = false;
			patrolMemory.Forget(patrolKey);
			patrolRemaining.Clear();
			patrolRemaining.AddRange(spawnPoints);
			patrolTotal = patrolRemaining.Count;
			patrolWaypoint = null;
			moveIssued = false;
			patrolStall.Reset();
			stepClock.Restart();
			StatusText = PatrolStatusText;
			LogLeg("巡完一輪沒發現目標，再巡一輪", $"第 {patrolRound}/{maxRounds} 輪，目標 {targetInfo.Name}（{targetInfo.BNpcBaseId}），出現點 {patrolTotal} 個全部重來，" +
			                             $"從目前位置最近的點起，{(patrolFlying && HuntFlight.IsFlying ? "飛行" : "步行")}，偵測半徑 {DetectionRadius:F0} 米", playerPosition);
			return;
		}

		StopMovement();

		// Guard the distinction one last time: we only "finished" if there was something
		// to finish. Zero out of zero is a data problem, not a completed patrol.
		if (patrolTotal is 0) {
			Finish(Strings.HuntAssistSpawnDataNotReady);
			return;
		}

		LogLeg("巡邏結束沒發現目標", $"共巡 {patrolRound} 輪（設定再巡 {maxRounds - 1} 輪），目標 {targetInfo.Name}（{targetInfo.BNpcBaseId}）", playerPosition);
		Finish(patrolRound > 1 ? string.Format(Strings.HuntAssistPatrolCompleteRounds, patrolRound) : Strings.HuntAssistPatrolComplete);
	}

	/// <summary>
	/// 詠唱、上下坐騎、被強制移動、無法行動時路徑照樣「在跑」但角色停著；卡住計時在這段重新起算。
	/// 跳躍只在沒在飛時算：飛行中若也亮著跳躍旗標，原本要抓的「飛到最近點後對著地形推」會永遠判不出來。
	/// </summary>
	private static bool HeldInPlaceByGame() {
		var condition = Service.Condition;
		return condition[ConditionFlag.Casting] || condition[ConditionFlag.Casting87]
		       || condition[ConditionFlag.Mounting] || condition[ConditionFlag.Mounting71] || condition[ConditionFlag.MountOrOrnamentTransition]
		       || condition[ConditionFlag.BeingMoved]
		       || condition[ConditionFlag.SufferingStatusAffliction] || condition[ConditionFlag.SufferingStatusAffliction2]
		       || (!HuntFlight.IsFlying && (condition[ConditionFlag.Jumping] || condition[ConditionFlag.Jumping61]));
	}

	/// <summary>Read-only object table scan for the mark. Never targets or attacks anything.</summary>
	private static IGameObject? FindTargetObject(HuntTargetInfo targetInfo) {
		if (targetInfo.BNpcBaseId is 0) return null;

		foreach (var gameObject in Service.ObjectTable) {
			if (gameObject.ObjectKind is not ObjectKind.BattleNpc) continue;
			if (gameObject.BaseId != targetInfo.BNpcBaseId) continue;
			if (!gameObject.IsValid()) continue;

			return gameObject;
		}

		return null;
	}

	private static float ApproachDistance => Math.Clamp(
		System.HuntAssistConfig.ApproachDistance,
		HuntAssistConfig.MinimumApproachDistance,
		HuntAssistConfig.MaximumApproachDistance);

	/// <summary>發現目標後改走接近步驟。巡邏那段路徑不先停：下一幀送的路徑會直接取代它。</summary>
	private void BeginApproach(HuntTargetInfo targetInfo, ulong objectId, Vector3 position, bool targetable, Vector3 playerPosition) {
		approachObjectId = objectId;
		approachLastSeen = position;
		approachRepaths = 0;
		approachNearUntargetableSince = 0;
		approachTargetableSeen = targetable;
		moveIssued = false;
		patrolStall.Reset();
		LogLeg("發現目標，開始接近", $"{targetInfo.Name}（{targetInfo.BNpcBaseId}，物件 {objectId:X}）在 {FormatPosition(position)}，" +
		                     $"直線 {Vector3.Distance(playerPosition, position):F0} 米，{(targetable ? "可選取" : "目前不可選取")}；接近到 {ApproachDistance:F0} 米內再停", playerPosition);
		EnterStep(HuntAssistStep.ApproachingTarget, string.Format(Strings.HuntAssistStatusApproaching, targetInfo.Name));
	}

	/// <summary>
	/// 每幀用發現當下抄下的 GameObjectId 重查目標：物件表裡不見、倒下、或近距離仍持續不可選取就停（遠處不可選取照常接近）。
	/// 只移動，不選取、不攻擊（開了自動開打才在接近完成後交給開打那一步）；戰鬥、時限（讓位時暫停）、卡住與巡邏同一套判斷。
	/// </summary>
	private void UpdateApproachingTarget(Vector3 playerPosition) {
		if (patrolTarget is not { } targetInfo) {
			Cancel();
			return;
		}

		if (Service.ClientState.TerritoryType != targetInfo.TerritoryId) {
			StopMovement();
			Fail(Strings.HuntAssistPatrolWrongZone);
			return;
		}

		var now = Environment.TickCount64;
		var state = ReadApproachTarget(approachObjectId, targetInfo.BNpcBaseId, out var position, out var targetable);
		var distance = state is ApproachTargetState.Missing ? 0.0f : Vector3.Distance(playerPosition, position);
		var nearRange = ApproachDistance + NearUntargetableMargin;
		var verdict = HuntAssistGeometry.JudgeApproachTarget(state is not ApproachTargetState.Missing, state is ApproachTargetState.Defeated, targetable,
			distance, nearRange, now, NearUntargetableGraceMilliseconds, ref approachNearUntargetableSince);

		if (verdict is not ApproachTargetVerdict.Present) {
			var defeated = verdict is ApproachTargetVerdict.Defeated;
			var lostWhy = verdict switch {
				ApproachTargetVerdict.Defeated => "目標已倒下",
				ApproachTargetVerdict.NearUntargetable => $"離目標 {distance:F1} 米（{nearRange:F0} 米內）仍連續 {NearUntargetableGraceMilliseconds / 1000.0:F0} 秒無法選取",
				_ => "物件表裡找不到目標（或物件編號已換成別的怪）",
			};
			StopMovement();
			LogLeg("接近中止", $"{lostWhy}；最後看到在 {FormatPosition(approachLastSeen)}", playerPosition);
			if (!defeated) PlaceMapFlag(targetInfo.TerritoryId, targetInfo.MapId, approachLastSeen, true);
			Finish(string.Format(defeated ? Strings.HuntAssistApproachDefeated : Strings.HuntAssistApproachLost, targetInfo.Name));
			return;
		}

		approachLastSeen = position;
		if (targetable && !approachTargetableSeen) {
			approachTargetableSeen = true;
			LogLeg("目標變成可選取", $"離目標 {distance:F1} 米", playerPosition);
		}

		if (distance <= ApproachDistance) {
			StopMovement();
			LogLeg("接近完成", $"離目標 {distance:F1} 米（門檻 {ApproachDistance:F0} 米，{(targetable ? "可選取" : "目前不可選取")}），" +
			                   $"重新尋路 {approachRepaths} 次，共 {stepClock.Elapsed.TotalSeconds:F1} 秒", playerPosition);
			if (System.HuntAssistConfig.AutoEngageTarget) {
				// 只插旗不開地圖：要開打時地圖會擋住畫面。
				SetMapFlag(targetInfo.TerritoryId, targetInfo.MapId, position);
				BeginEngaging(targetInfo, distance, playerPosition);
				return;
			}

			PlaceMapFlag(targetInfo.TerritoryId, targetInfo.MapId, position, true);
			Finish(string.Format(Strings.HuntAssistTargetReached, targetInfo.Name, distance));
			return;
		}

		if (Service.Condition[ConditionFlag.InCombat]) {
			StopMovement();
			SetMapFlag(targetInfo.TerritoryId, targetInfo.MapId, position);
			Fail(Strings.HuntAssistStoppedInCombat);
			return;
		}

		if (stepClock.Elapsed > ApproachTimeout) {
			StopApproachShort(targetInfo, position, distance, $"{ApproachTimeout.TotalSeconds:F0} 秒內沒接近到", playerPosition);
			return;
		}

		if (!moveIssued) {
			if (!IssueApproachMove(position, playerPosition, now)) {
				StopApproachShort(targetInfo, position, distance, "vnavmesh 不受理移動", playerPosition);
				return;
			}

			LogLeg("接近目標", $"尋路終點 {FormatPosition(approachDestination)}，{(patrolFlying && HuntFlight.IsFlying ? "飛行" : "步行")}，直線 {distance:F0} 米", playerPosition);
			return;
		}

		if (now - approachIssuedAt < (long)MoveStartGrace.TotalMilliseconds) return;

		if (Navmesh.PathfindInProgress) {
			patrolStall.Reset();
			return;
		}

		var targetMoved = HuntAssistGeometry.HorizontalDistance(approachPlannedFor, position) > ApproachRepathMove;

		if (Navmesh.IsPathRunning) {
			if (!Navmesh.MovementAllowed || HeldInPlaceByGame()) {
				patrolStall.Reset();
			}
			else if (patrolStall.Update(playerPosition, now)) {
				StopApproachShort(targetInfo, position, distance, $"{patrolStall.StalledSeconds(now):F0} 秒沒有前進", playerPosition);
				return;
			}

			// 讓位中或剛停手不換路徑：重送會蓋掉 vnavmesh 正在接續的那一條。
			if (targetMoved && now - approachIssuedAt >= ApproachRepathMilliseconds && !inputYield.Unsettled(now)) {
				approachRepaths++;
				if (!IssueApproachMove(position, playerPosition, now)) StopApproachShort(targetInfo, position, distance, "重新尋路不受理", playerPosition);
			}

			return;
		}

		// 尋路停了還沒到：重送只在走完那一段而目標移動過時；使用者接手讓 vnavmesh 停掉時不重送，免得跟他搶。
		var idle = HuntAssistGeometry.ClassifyApproachIdle(playerPosition, approachDestination, moveStartPosition, approachPlannedFor, position,
			ApproachLegEndRadius, ApproachRepathMove, UnreachableMoveThreshold);
		if (idle is ApproachIdleAction.Repath) {
			approachRepaths++;
			if (!IssueApproachMove(position, playerPosition, now)) StopApproachShort(targetInfo, position, distance, "重新尋路不受理", playerPosition);
			return;
		}

		var why = idle switch {
			ApproachIdleAction.StopAtLegEnd => "走到尋路終點仍不夠近",
			ApproachIdleAction.StopNoPath => "尋路停了而角色幾乎沒動（沒有路）",
			_ => "尋路在半途停了（手動接手或 vnavmesh 取消）",
		};
		StopApproachShort(targetInfo, position, distance, why, playerPosition);
	}

	/// <summary>朝目標目前的位置送一段路徑：終點先貼到網格地面，貼不到就用原座標交給 vnavmesh。飛不飛沿用巡邏。</summary>
	private bool IssueApproachMove(Vector3 position, Vector3 playerPosition, long now) {
		var destination = Navmesh.PointOnFloor(position + new Vector3(0.0f, FloorProbeLift, 0.0f))
		                  ?? Navmesh.NearestPoint(position, 10.0f, 10.0f)
		                  ?? position;

		if (!MoveWithYield(destination, patrolFlying && HuntFlight.IsFlying)) return false;

		approachPlannedFor = position;
		approachDestination = destination;
		approachIssuedAt = now;
		moveStartPosition = playerPosition;
		moveIssued = true;
		patrolStall.Reset();
		return true;
	}

	/// <summary>到不了更近（卡住、沒有路、逾時、使用者接手）：停下、插旗，告訴使用者停在多遠。</summary>
	private void StopApproachShort(HuntTargetInfo targetInfo, Vector3 position, float distance, string why, Vector3 playerPosition) {
		StopMovement();
		LogLeg("接近停止", $"{why}；離目標 {distance:F1} 米，重新尋路 {approachRepaths} 次", playerPosition);
		PlaceMapFlag(targetInfo.TerritoryId, targetInfo.MapId, position, true);
		Finish(string.Format(Strings.HuntAssistApproachStopped, targetInfo.Name, distance));
	}

	private enum ApproachTargetState {
		Missing,
		Present,
		Defeated,
	}

	/// <summary>
	/// 框架執行緒限定；只回值，物件表的包裝不離開這一幀。BaseId 也比，防 id 被別的物件沿用。
	/// 可不可選取只回報、不在這裡判消失：遠處的怪本來就不可選取（見 <see cref="NearUntargetableMargin"/>）。
	/// </summary>
	private static ApproachTargetState ReadApproachTarget(ulong objectId, uint baseId, out Vector3 position, out bool targetable) {
		position = default;
		targetable = false;
		if (objectId is 0) return ApproachTargetState.Missing;

		foreach (var gameObject in Service.ObjectTable) {
			if (gameObject.GameObjectId != objectId) continue;
			if (gameObject.BaseId != baseId) return ApproachTargetState.Missing;

			position = gameObject.Position;
			if (gameObject.IsDead || gameObject is IBattleChara { CurrentHp: 0 }) return ApproachTargetState.Defeated;

			targetable = gameObject.IsTargetable;
			return ApproachTargetState.Present;
		}

		return ApproachTargetState.Missing;
	}

	/// <summary>
	/// 抵達判定用：告示板物件在不在遊戲的互動距離內。框架執行緒限定，物件只在這一幀用；
	/// <paramref name="boardPosition"/>／<paramref name="boardId"/> 是找到的那塊告示板的座標與編號（值），找不到是 null／0。
	/// </summary>
	private bool BoardInteractable(Vector3 playerPosition, out Vector3? boardPosition, out uint boardId) {
		boardPosition = null;
		boardId = 0;
		if (Service.ObjectTable.LocalPlayer is not { } player) return false;

		var board = HuntGameUi.FindBoard(acceptBoardIds, playerPosition, BoardSearchRadius);
		if (board is null) return false;

		boardPosition = board.Position;
		boardId = board.BaseId;
		return HuntGameUi.InInteractRange(player, board) is true;
	}

	private bool TryNudgeTowardBoard(Vector3 boardPosition, uint boardId, Vector3 playerPosition, long now) {
		var stand = HuntAssistGeometry.StandPointNear(boardPosition, playerPosition, BoardNudgeStandOff);
		var destination = Navmesh.PointOnFloor(stand + new Vector3(0.0f, FloorProbeLift, 0.0f))
		                  ?? Navmesh.NearestPoint(stand, 3.0f, 3.0f)
		                  ?? stand;
		if (!MoveWithYield(destination)) return false;

		boardNudges++;
		boardNudgeAt = now;
		moveIssued = true;
		LogLeg("走近告示板", $"路徑走完仍不在互動距離：告示板物件 {boardId} 在 {FormatPosition(boardPosition)}，離 {Vector3.Distance(playerPosition, boardPosition):F1} 米；" +
		                    $"第 {boardNudges}/{MaxBoardNudges} 次，尋路終點 {FormatPosition(destination)}（告示板前 {BoardNudgeStandOff:F0} 米）", playerPosition);
		return true;
	}

	private void BeginAcceptingBill(Vector3 playerPosition) {
		var rowId = acceptBillRowId;
		if (IsBillObtained(rowId) is true) {
			LogLeg("抵達告示板，通緝令已在手上", $"通緝令 {rowId} 不再接取", playerPosition);
			ContinueAfterAccept(rowId);
			return;
		}

		acceptMenu = HuntBoardMenu.Resolve(rowId);
		if (acceptMenu is not { } menu) {
			HandBackAccept(Strings.HuntAcceptReasonNoData, $"組不出通緝令 {rowId} 的告示板選單", playerPosition);
			return;
		}

		var now = Environment.TickCount64;
		yesAlready.Renew(now);
		RegisterMenuListener();
		acceptMachine.Begin(now);
		LogLeg("抵達告示板，自動接取", $"通緝令 {rowId}，選單第 {menu.OptionIndex + 1}/{menu.OptionCount + 1} 項「{menu.Option}」；請 YesAlready 暫停 SelectString：{yesAlready.Last}", playerPosition);
		EnterStep(HuntAssistStep.AcceptingBill, Strings.HuntAcceptStatus);
	}

	/// <summary>每幀照名字重找選單與通緝令視窗，讀成值交給 <see cref="BillAcceptMachine"/>；它說要按才在同一幀按。</summary>
	private void UpdateAcceptingBill() {
		if (acceptMenu is not { } menu) {
			HandBackAccept(Strings.HuntAcceptReasonNoData, "沒有告示板選單資料", null);
			return;
		}

		if (Service.ObjectTable.LocalPlayer is not { } player) return;

		var now = Environment.TickCount64;
		var rowId = acceptBillRowId;
		var phase = acceptMachine.Phase;
		var condition = Service.Condition;

		IGameObject? board = null;
		var boardInRange = false;
		if (phase is BillAcceptPhase.Interacting) {
			board = HuntGameUi.FindBoard(acceptBoardIds, player.Position, BoardSearchRadius);
			boardInRange = board is not null && HuntGameUi.InInteractRange(player, board) is true;
		}

		var menuReady = false;
		var menuIndex = -1;
		if (phase is BillAcceptPhase.WaitingMenu && HuntGameUi.TryReadSelectString(menuEntries)) {
			menuReady = true;
			menuIndex = HuntBoardMenuLayout.MatchMenu(menuEntries, menu.Option, menu.Cancel, menu.OptionIndex, menu.OptionCount);
		}

		var windowReady = phase is not (BillAcceptPhase.Interacting or BillAcceptPhase.WaitingMenu) && HuntGameUi.IsBillWindowOpen();
		var windowName = string.Empty;
		var buttonText = string.Empty;
		var buttonUsable = phase is BillAcceptPhase.WaitingBillWindow && windowReady
		                   && HuntGameUi.IsAcceptButtonUsable(HuntBoardMenu.AcceptButtonText, out windowName, out buttonText);

		var frame = new BillAcceptFrame(now, IsBillObtained(rowId) is true, condition[ConditionFlag.InCombat], IsOccupied(condition),
			board is not null, boardInRange, menuReady, menuIndex, windowReady, buttonUsable,
			phase is BillAcceptPhase.WaitingObtained && HuntGameUi.IsSelectYesnoOpen(), yesAlready.IsExclusive(now));

		switch (acceptMachine.Observe(frame, out var stop)) {
			case BillAcceptAction.Interact:
				if (board is null || !HuntGameUi.Interact(board)) {
					HandBackAccept(Strings.HuntAcceptReasonBoard, "互動函式不可用", player.Position);
					return;
				}

				LogLeg("和告示板互動", $"告示板物件 {board.BaseId}，離 {Vector3.Distance(player.Position, board.Position):F1} 米", player.Position);
				return;

			case BillAcceptAction.SelectOption:
				if (!HuntGameUi.SelectStringOption(menuIndex)) {
					HandBackAccept(Strings.HuntAcceptReasonMenu, "SelectString 這一幀不可用或回呼函式不可用", player.Position);
					return;
				}

				LogLeg("選擇通緝令", $"第 {menuIndex + 1}/{menuEntries.Count} 項「{menuEntries[menuIndex]}」", player.Position);
				return;

			case BillAcceptAction.ClickAccept:
				if (!HuntGameUi.ClickAcceptButton()) {
					HandBackAccept(Strings.HuntAcceptReasonWindow, $"通緝令視窗 {windowName} 的接受鈕這一幀按不到（找不到按鈕或點擊事件）", player.Position);
					return;
				}

				LogLeg("按下接受", $"通緝令視窗 {windowName}，按鈕文字「{buttonText}」", player.Position);
				return;

			case BillAcceptAction.Done:
				LogLeg("通緝令已接取", acceptMachine.ObtainedWithoutClick ? $"通緝令 {rowId}（遊戲狀態先變成已接取，不是這邊按的）" : $"通緝令 {rowId}", player.Position);
				ContinueAfterAccept(rowId);
				return;

			case BillAcceptAction.HandBack:
				if (stop is BillAcceptStop.WindowStillOpen) {
					LogLeg("自動接取交還", $"通緝令 {rowId} 已接取，但通緝令視窗或事件 {BillAcceptMachine.CloseTimeoutMilliseconds / 1000} 秒內沒有結束", player.Position);
					Finish(Strings.HuntAcceptWindowStillOpen);
					return;
				}

				var detail = stop switch {
					BillAcceptStop.MenuMismatch => $"開著的選單和預期不同：[{string.Join("｜", menuEntries)}]，預期第 {menu.OptionIndex + 1} 項「{menu.Option}」、最後一項「{menu.Cancel}」",
					BillAcceptStop.AcceptButtonUnusable => $"通緝令視窗 {windowName} 的接受鈕不可按或文字不同（讀到「{buttonText}」，預期「{HuntBoardMenu.AcceptButtonText}」）",
					BillAcceptStop.YesAlreadyUnknown => $"YesAlready 暫停結果 {yesAlready.Last}",
					_ => stop.ToString(),
				};
				HandBackAccept(AcceptStopReason(stop), detail, player.Position);
				return;
		}
	}

	private static string AcceptStopReason(BillAcceptStop stop) => stop switch {
		BillAcceptStop.InCombat => Strings.HuntAcceptReasonCombat,
		BillAcceptStop.Busy => Strings.HuntAcceptReasonBusy,
		BillAcceptStop.NoBoard or BillAcceptStop.OutOfRange => Strings.HuntAcceptReasonBoard,
		BillAcceptStop.YesAlreadyUnknown => Strings.HuntAcceptReasonYesAlready,
		BillAcceptStop.MenuTimeout or BillAcceptStop.MenuMismatch => Strings.HuntAcceptReasonMenu,
		BillAcceptStop.BillWindowTimeout or BillAcceptStop.AcceptButtonUnusable => Strings.HuntAcceptReasonWindow,
		BillAcceptStop.ConfirmShown => Strings.HuntAcceptReasonConfirm,
		_ => Strings.HuntAcceptReasonNotObtained,
	};

	/// <summary>停在告示板前交還使用者：開著的視窗一律不碰。</summary>
	private void HandBackAccept(string reason, string detail, Vector3? playerPosition) {
		LogLeg("自動接取交還", detail, playerPosition);
		Finish(string.Format(Strings.HuntAcceptHandBack, reason));
	}

	/// <summary>接到（或本來就持有）之後：每週通緝令接著去目標（同「前往目標地圖」或巡邏），其餘停在這裡。</summary>
	private void ContinueAfterAccept(uint rowId) {
		ResetAccept();

		var weekly = Service.DataManager.GetExcelSheet<MobHuntOrderType>().GetRowOrDefault(rowId) is { Type: 2 };
		if (!weekly || HuntTargets.GetCurrentTarget(rowId) is not { } targetInfo) {
			Finish(Strings.HuntAcceptDone);
			return;
		}

		if (Service.ClientState.TerritoryType == targetInfo.TerritoryId) {
			if (!Navmesh.IsInstalled) {
				Finish(Strings.HuntAcceptDone);
				return;
			}

			LogLeg("接取後巡邏", $"目標 {targetInfo.Name}（{targetInfo.BNpcBaseId}）就在這張地圖");
			BeginPreparingPatrol(targetInfo, rowId);
			return;
		}

		LogLeg("接取後前往目標地圖", $"目標 {targetInfo.Name}（{targetInfo.BNpcBaseId}），區域 {targetInfo.TerritoryId}");
		if (!LaunchTargetZoneTrip(targetInfo, rowId, System.HuntAssistConfig.PatrolAfterZoneTeleport) && IsRunning) Finish(Strings.HuntAcceptDone);
	}

	private static unsafe bool? IsBillObtained(uint rowId) {
		try {
			var huntData = MobHunt.Instance();
			return huntData is null ? null : huntData->IsMarkBillObtained((int) rowId);
		}
		catch (InvalidOperationException) {
			return null;
		}
	}

	/// <summary>這兩步擲例外時不能每幀重擲卡在原地（它們的時限在狀態機裡）：記一筆就交還使用者。</summary>
	private void RunHandingBackOnError(Action step, string what, string reason) {
		try {
			step();
		}
		catch (Exception ex) {
			Service.Log.Warning(ex, $"[HuntAssist] {what}擲例外，停下交還使用者。");
			if (engageMoveIssued) StopMovement();
			if (IsRunning) Finish(Step is HuntAssistStep.AcceptingBill ? string.Format(Strings.HuntAcceptHandBack, reason) : string.Format(Strings.HuntEngageHandBack, patrolTarget?.Name ?? string.Empty, reason));
		}
	}

	/// <summary>在跟 NPC／物件對話、看過場、用傳喚鈴等：使用者在做別的事，或事件還沒結束。</summary>
	private static bool IsOccupied(ICondition condition)
		=> condition[ConditionFlag.Occupied] || condition[ConditionFlag.OccupiedInEvent] || condition[ConditionFlag.OccupiedInQuestEvent]
		   || condition[ConditionFlag.Occupied30] || condition[ConditionFlag.Occupied33] || condition[ConditionFlag.Occupied38]
		   || condition[ConditionFlag.Occupied39] || condition[ConditionFlag.OccupiedInCutSceneEvent] || condition[ConditionFlag.OccupiedSummoningBell];

	private void RegisterMenuListener() {
		if (menuListenerRegistered) return;

		Service.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, "SelectString", OnSelectStringPreSetup);
		menuListenerRegistered = true;
	}

	private void UnregisterMenuListener() {
		if (!menuListenerRegistered) return;

		Service.AddonLifecycle.UnregisterListener(OnSelectStringPreSetup);
		menuListenerRegistered = false;
	}

	/// <summary>選單出現前那一刻再請 YesAlready 暫停一次：要按時用的是這個答案。</summary>
	private void OnSelectStringPreSetup(AddonEvent type, AddonArgs args) {
		try {
			if (Step is not HuntAssistStep.AcceptingBill || acceptMachine.Phase is not BillAcceptPhase.WaitingMenu) return;

			var result = yesAlready.Renew(Environment.TickCount64);
			Service.Log.Information($"[HuntAssist] 選單開啟前請 YesAlready 暫停 SelectString：{result}。");
		}
		catch (Exception ex) {
			Service.Log.Warning(ex, "[HuntAssist] SelectString PreSetup 處理失敗");
		}
	}

	private void ResetAccept() {
		UnregisterMenuListener();
		acceptMachine.Reset();
		yesAlready.Reset();
		acceptBillRowId = 0;
		acceptBoardIds = [];
		acceptMenu = null;
	}

	/// <summary>每個結束路徑都走：接取與開打的狀態歸零、放掉選單監聽。</summary>
	private void EndAutomation() {
		ResetAccept();
		engageMachine.Reset();
		engageMoveIssued = false;
		EngageRequest.Clear();
	}

	private void BeginEngaging(HuntTargetInfo targetInfo, float distance, Vector3 playerPosition) {
		engageNoWrathReason = WrathCombo.AutoRotationEnabled switch {
			true => null,
			false => "WrathCombo 的自動循環沒開",
			null => "WrathCombo 沒載入或問不到",
		};
		engageTerritory = Service.ClientState.TerritoryType;
		engageMoveIssued = false;
		engageLegLogged = 0;
		lateCombatWatch = null;
		engageMachine.Begin(Environment.TickCount64, engageNoWrathReason is null);
		var plan = engageNoWrathReason is null
			? $"先下坐騎、不在射程內先走近，再選取它並請 WrathCombo 開打，{EngageMachine.CombatPluginHandoffMilliseconds / 1000} 秒內沒進戰鬥才改開自動攻擊"
			: $"{engageNoWrathReason}，先下坐騎、不在射程內先走近，再選取它並開自動攻擊";
		LogLeg("自動開打", $"{targetInfo.Name}（物件 {approachObjectId:X}）離 {distance:F1} 米；{plan}，進入戰鬥後交給戰鬥插件", playerPosition);
		EnterStep(HuntAssistStep.EngagingTarget, string.Format(Strings.HuntEngageStatus, targetInfo.Name));
	}

	/// <summary>每幀用發現當下抄下的 GameObjectId 重查目標，讀成值交給 <see cref="EngageMachine"/>；只對這一隻出手、只出手一次。</summary>
	private void UpdateEngagingTarget() {
		if (patrolTarget is not { } targetInfo) {
			Cancel();
			return;
		}

		if (Service.ObjectTable.LocalPlayer is not { } player) return;

		var now = Environment.TickCount64;
		// 換了區域同一個 id 可能是別的物件，一律當目標不見了。
		var mark = Service.ClientState.TerritoryType == engageTerritory ? FindApproachObject(approachObjectId, targetInfo.BNpcBaseId) : null;
		var state = mark is null ? EngageTargetState.Missing
			: mark.IsDead || mark is IBattleChara { CurrentHp: 0 } ? EngageTargetState.Defeated
			: EngageTargetState.Present;
		var targetable = mark?.IsTargetable ?? false;
		var current = Service.TargetManager.Target;
		var otherTarget = current is not null && current.GameObjectId != approachObjectId;
		uint? rangeCode = null;
		if (!engageMachine.Acted && state is EngageTargetState.Present && targetable) rangeCode = HuntGameUi.AutoAttackRangeCode(player, mark!);
		var inRange = EngageRangeCode.InRange(rangeCode);

		var mounted = HuntFlight.IsMounted;
		var moveIdle = !engageMoveIssued || !(Navmesh.PathfindInProgress || Navmesh.IsPathRunning);
		var drifted = engageMoveIssued && mark is not null && HuntAssistGeometry.HorizontalDistance(engageMovePlannedFor, mark.Position) > CloseInRepathMove;
		var frame = new EngageFrame(now, state, targetable, Service.Condition[ConditionFlag.InCombat], otherTarget, inRange, HuntGameUi.IsAutoAttacking() is true,
			player.IsCasting, mounted, mounted && HuntGameUi.CanDismount(), moveIdle, drifted, inputYield.IsYielding);
		var distance = mark is null ? 0.0f : Vector3.Distance(player.Position, mark.Position);
		var hitbox = mark?.HitboxRadius ?? 0.0f;
		var heightDiff = mark is null ? 0.0f : mark.Position.Y - player.Position.Y;

		var action = engageMachine.Observe(frame, out var stop);
		if (engageMoveIssued && !engageMachine.ClosingIn) {
			StopMovement();
			engageMoveIssued = false;
		}

		if (engageMachine.JustDismounted) {
			LogLeg("已下坐騎", $"送了 {engageMachine.DismountPresses} 次「跳下」，等了 {engageMachine.DismountElapsedMilliseconds / 1000.0:F1} 秒；離目標 {distance:F1} 米，" +
			                $"自動攻擊{HuntGameUi.DescribeRangeCode(rangeCode)}，接著{(inRange is false ? "走近" : "開打")}", player.Position);
		}

		if (engageMachine.JustClosedIn) {
			LogLeg("已走到可開打距離", $"走了 {engageMachine.CloseInLegs} 段、重新規劃 {engageMachine.CloseInRepaths} 次，共 {engageMachine.CloseInElapsedMilliseconds / 1000.0:F1} 秒；" +
			                       $"離目標 {distance:F1} 米（目標碰撞半徑 {hitbox:F1} 米）", player.Position);
		}

		switch (action) {
			case EngageAction.CloseIn:
				var markPosition = mark!.Position;
				var firstLeg = engageMachine.CloseInLegs <= 1;
				var stand = firstLeg ? HuntAssistGeometry.StandPointNear(markPosition, player.Position, hitbox + CloseInReach) : markPosition;
				var closeInDestination = Navmesh.PointOnFloor(stand + new Vector3(0.0f, FloorProbeLift, 0.0f))
				                         ?? Navmesh.NearestPoint(stand, 5.0f, 5.0f)
				                         ?? stand;
				if (!MoveWithYield(closeInDestination)) {
					// 重新規劃被拒時上一段可能還在走（ClosingIn 仍為真，上面沒停）；交還前停掉，與擲例外的交還一致。
					if (engageMoveIssued) StopMovement();
					HandBackEngage(targetInfo, Strings.HuntEngageReasonOutOfRange, $"要走近但 vnavmesh 不受理移動；離目標 {distance:F1} 米，自動攻擊{HuntGameUi.DescribeRangeCode(rangeCode)}", player.Position);
					return;
				}

				engageMoveIssued = true;
				engageMovePlannedFor = markPosition;
				var closeInDetail = $"第 {engageMachine.CloseInLegs}/{EngageMachine.MaxCloseInLegs} 段，離目標 {distance:F1} 米（目標碰撞半徑 {hitbox:F1} 米），" +
				                    $"自動攻擊{HuntGameUi.DescribeRangeCode(rangeCode)}；尋路終點 {FormatPosition(closeInDestination)}（{(firstLeg ? $"碰撞圈外 {CloseInReach:F1} 米" : "目標中心")}），步行";
				if (engageLegLogged == engageMachine.CloseInLegs) {
					Service.Log.Debug($"[HuntAssist] 走近重新規劃（目標移動超過 {CloseInRepathMove:F0} 米）：{closeInDetail}。");
				}
				else {
					engageLegLogged = engageMachine.CloseInLegs;
					LogLeg(firstLeg ? "不在射程內，走近" : "上一段走完仍不在射程內，再走近", $"{closeInDetail}；進射程就停下開打，最多 {EngageMachine.MaxCloseInLegs} 段、{EngageMachine.CloseInTimeoutMilliseconds / 1000} 秒", player.Position);
				}

				return;

			case EngageAction.Dismount:
				var sent = HuntGameUi.Dismount();
				if (engageMachine.DismountPresses is 1) {
					LogLeg("開始下坐騎", $"{targetInfo.Name} 離 {distance:F1} 米（騎乘中自動攻擊{HuntGameUi.DescribeRangeCode(rangeCode)}，不採用），人在坐騎上{(HuntFlight.IsFlying ? "（飛行中，第一下只會降落）" : "")}；" +
					                   $"送「跳下」（遊戲回傳 {sent}），每 {EngageMachine.DismountPressIntervalMilliseconds / 1000.0:F1} 秒最多一次，最多等 {EngageMachine.DismountTimeoutMilliseconds / 1000} 秒", player.Position);
				}
				else {
					Service.Log.Debug($"[HuntAssist] 送「跳下」第 {engageMachine.DismountPresses} 次（遊戲回傳 {sent}）。");
				}

				return;

			case EngageAction.Request:
				Service.TargetManager.Target = mark;
				EngageRequest.Set(approachObjectId, now);
				LogLeg("選取目標並請 WrathCombo 開打", $"{targetInfo.Name}（物件 {approachObjectId:X}）離 {distance:F1} 米（目標比自己高 {heightDiff:F1} 米），自動攻擊判定{HuntGameUi.DescribeRangeCode(rangeCode)}，{(HuntFlight.IsMounted ? "騎乘中（WrathCombo 騎乘時不出招）" : "沒有騎乘")}；請求 {EngageRequestSlot.LifetimeMilliseconds / 1000} 秒後失效", player.Position);
				return;

			case EngageAction.Engage:
				if (!EngageRequest.IsSet) EngageRequest.Set(approachObjectId, now);
				if (!HuntGameUi.StartAutoAttack(mark!)) {
					HandBackEngage(targetInfo, EngageFallbackReason(Strings.HuntEngageReasonAutoAttack), "選取或開自動攻擊的遊戲函式不可用", player.Position);
					return;
				}

				LogLeg("選取目標並開自動攻擊", (engageMachine.Requested ? $"WrathCombo 請求後 {engageMachine.SinceRequestMilliseconds / 1000.0:F1} 秒沒進戰鬥（期間{(engageMachine.CastSeenSinceRequest ? "有" : "沒有")}詠唱），改開自動攻擊；" : $"{engageNoWrathReason}；") +
				                         $"{targetInfo.Name} 離 {distance:F1} 米（目標比自己高 {heightDiff:F1} 米），自動攻擊判定{HuntGameUi.DescribeRangeCode(rangeCode)}", player.Position);
				return;

			case EngageAction.Done:
				var how = engageMachine.Acted ? "自動攻擊開打，之後交給戰鬥插件"
					: engageMachine.Requested ? $"請 WrathCombo 開打後 {engageMachine.SinceRequestMilliseconds / 1000.0:F1} 秒進入戰鬥（期間{(engageMachine.CastSeenSinceRequest ? "有" : "沒有")}詠唱），之後交給戰鬥插件"
					: "出手前就已在戰鬥中（使用者或別的插件開的），不另外出手";
				LogLeg("已進入戰鬥", how, player.Position);
				var done = engageMachine.Acted ? Strings.HuntEngageStarted
					: engageMachine.Requested ? Strings.HuntEngageStartedByWrath
					: Strings.HuntEngageAlreadyInCombat;
				Finish(string.Format(done, targetInfo.Name));
				return;

			case EngageAction.HandBack:
				if (stop is EngageStop.StillMounted) {
					HandBackEngage(targetInfo, string.Format(Strings.HuntEngageReasonStillMounted, EngageMachine.DismountTimeoutMilliseconds / 1000),
						$"沒能下坐騎：等了 {engageMachine.DismountElapsedMilliseconds / 1000.0:F1} 秒仍在坐騎上，送了 {engageMachine.DismountPresses} 次「跳下」，" +
						$"{(HuntFlight.IsFlying ? "還在飛行" : "已在地面")}，「跳下」{(frame.CanDismount ? "可用" : "目前不可用")}；離目標 {distance:F1} 米", player.Position);
					return;
				}

				var reason = stop switch {
					EngageStop.TargetLost or EngageStop.TargetDefeated => null,
					EngageStop.OtherTarget => Strings.HuntEngageReasonOtherTarget,
					EngageStop.Untargetable => Strings.HuntEngageReasonUntargetable,
					EngageStop.RangeUnknown or EngageStop.OutOfRange => Strings.HuntEngageReasonOutOfRange,
					EngageStop.CloseInFailed => string.Format(Strings.HuntEngageReasonCloseInFailed, engageMachine.CloseInLegs, engageMachine.CloseInElapsedMilliseconds / 1000.0),
					EngageStop.AutoAttackBlocked => EngageFallbackReason(Strings.HuntEngageReasonAutoAttack),
					_ => EngageFallbackReason(Strings.HuntEngageReasonNoCombat),
				};

				if (reason is null) {
					LogLeg("自動開打交還", stop is EngageStop.TargetDefeated ? "目標已倒下" : "物件表裡找不到目標", player.Position);
					Finish(string.Format(stop is EngageStop.TargetDefeated ? Strings.HuntAssistApproachDefeated : Strings.HuntAssistApproachLost, targetInfo.Name));
					return;
				}

				var wrath = engageMachine.Requested
					? $"已請 WrathCombo 開打 {engageMachine.SinceRequestMilliseconds / 1000.0:F1} 秒、期間{(engageMachine.CastSeenSinceRequest ? "有" : "沒有")}詠唱，還沒進戰鬥"
					: engageNoWrathReason ?? "還沒請 WrathCombo 開打";
				HandBackEngage(targetInfo, reason, $"{stop}；{wrath}；離目標 {distance:F1} 米（目標碰撞半徑 {hitbox:F1} 米、比自己高 {heightDiff:F1} 米），自動攻擊判定{HuntGameUi.DescribeRangeCode(rangeCode)}，" +
				                                   $"走近 {engageMachine.CloseInLegs} 段，{(HuntFlight.IsMounted ? "騎乘中" : "沒有騎乘")}，自動攻擊{(frame.AutoAttacking ? "開著" : "沒開")}，{(otherTarget ? "選著別的目標" : "沒有選別的目標")}", player.Position);
				return;
		}
	}

	/// <summary>改開自動攻擊之後才失敗的交還說明：前面加上 WrathCombo 是沒接手，還是本來就沒有可接手的。</summary>
	private string EngageFallbackReason(string reason)
		=> engageMachine.Requested
			? string.Format(Strings.HuntEngageReasonWrathNoTakeover, EngageMachine.CombatPluginHandoffMilliseconds / 1000, reason)
			: string.Format(Strings.HuntEngageReasonNoWrath, reason);

	private void HandBackEngage(HuntTargetInfo targetInfo, string reason, string detail, Vector3 playerPosition) {
		var watch = new LateCombatWatch(approachObjectId, targetInfo.Name, Environment.TickCount64, engageTerritory);
		LogLeg("自動開打交還", detail, playerPosition);
		Finish(string.Format(Strings.HuntEngageHandBack, targetInfo.Name, reason));
		lateCombatWatch = watch;
	}

	private void WatchLateCombat() {
		if (lateCombatWatch is not { } watch) return;

		var elapsed = Environment.TickCount64 - watch.HandedBackAt;
		if (elapsed > LateCombatWindowMilliseconds || Service.ClientState.TerritoryType != watch.Territory) {
			lateCombatWatch = null;
			return;
		}

		if (!Service.Condition[ConditionFlag.InCombat]) return;

		lateCombatWatch = null;
		var onMark = Service.TargetManager.Target?.GameObjectId == watch.ObjectId;
		LogLeg("交還後進入戰鬥", $"{watch.Name}（物件 {watch.ObjectId:X}）交還後 {elapsed / 1000.0:F1} 秒進入戰鬥，" +
		                       (onMark ? "選著的就是這隻：戰鬥插件晚一步接手，這次其實開打成功" : "但選著的不是這隻"));
	}

	/// <summary>框架執行緒限定；回傳的物件只在這一幀用。BaseId 也比，防 id 被別的物件沿用。</summary>
	private static IGameObject? FindApproachObject(ulong objectId, uint baseId) {
		if (objectId is 0) return null;

		foreach (var gameObject in Service.ObjectTable) {
			if (gameObject.GameObjectId != objectId) continue;

			return gameObject.BaseId == baseId ? gameObject : null;
		}

		return null;
	}

	private void EnterStep(HuntAssistStep step, string status) {
		Step = step;
		StatusText = status;
		stepClock.Restart();
	}

	/// <summary>Loading screen over and the character can act again. Framework thread only; re-read every frame.</summary>
	private static bool PlayerSettled()
		=> !Service.Condition[ConditionFlag.BetweenAreas]
		   && !Service.Condition[ConditionFlag.BetweenAreas51]
		   && Service.ObjectTable.LocalPlayer is { IsTargetable: true };

	/// <summary>One Information line per leg of a trip - called on step changes only, never per frame.</summary>
	private static void LogLeg(string leg, string condition, Vector3? playerPosition = null) {
		var position = playerPosition ?? Service.ObjectTable.LocalPlayer?.Position;
		Service.Log.Information($"[HuntAssist] {leg}：{condition}；區域 {Service.ClientState.TerritoryType}，座標 {FormatPosition(position)}。");
	}

	private void LogEnd(string kind, string status)
		=> LogLeg($"{kind}（步驟 {Step}）", status);

	private static string FormatPosition(Vector3? position)
		=> position is { } value ? $"<{value.X:F1}, {value.Y:F1}, {value.Z:F1}>" : "?";

	private void Finish(string status, HuntTripEnd kind = HuntTripEnd.Finished) {
		NoteEnd(kind);
		LogEnd("結束", status);
		EndAutomation();
		lifestreamOwned = false;
		EndMovementSupport();
		Step = HuntAssistStep.Finished;
		StatusText = status;
		stepClock.Reset();
		target = null;
		zoneTarget = null;
		patrolAfterZone = false;
		patrolTarget = null;
		approachObjectId = 0;
		patrolRemaining.Clear();
		patrolTotal = 0;
		patrolWaypoint = null;
		patrolFlying = false;
		mountClock.Reset();
		mountRetryClock.Reset();
		navmeshClock.Reset();
		ActiveOrderTypeRowId = 0;
		PrintMessage(status);
	}

	private void Fail(string status) {
		NoteEnd(HuntTripEnd.Stopped);
		LogEnd("停止", status);
		EndAutomation();
		lifestreamOwned = false;
		EndMovementSupport();
		Step = HuntAssistStep.Stopped;
		StatusText = status;
		stepClock.Reset();
		target = null;
		zoneTarget = null;
		patrolAfterZone = false;
		patrolTarget = null;
		approachObjectId = 0;
		patrolRemaining.Clear();
		patrolTotal = 0;
		patrolWaypoint = null;
		patrolFlying = false;
		mountClock.Reset();
		mountRetryClock.Reset();
		navmeshClock.Reset();
		ActiveOrderTypeRowId = 0;
		PrintMessage(status);
	}

	private void NoteEnd(HuntTripEnd kind) {
		LastEnd = kind;
		LastEndInCombat = Service.Condition[ConditionFlag.InCombat];
		EndSerial++;
	}

	private void StopMovement() {
		Navmesh.Stop();
		if (lifestreamOwned && Lifestream.IsInstalled && Lifestream.IsBusy) Lifestream.Abort();
		lifestreamOwned = false;
	}

	private void MarkLifestreamRequested() {
		lifestreamOwned = true;
		lifestreamSeenBusy = false;
		lifestreamOwnedClock.Restart();
	}

	private void TrackLifestreamOwnership() {
		if (!lifestreamOwned) return;

		if (Lifestream.IsBusy) {
			lifestreamSeenBusy = true;
			return;
		}

		if (lifestreamSeenBusy || lifestreamOwnedClock.Elapsed > LifestreamOwnershipGrace) lifestreamOwned = false;
	}

	/// <summary>所有 vnavmesh 移動都從這裡送：先照設定拿租約、設讓位選項，漏掉的呼叫點會靜默維持一碰就結束。</summary>
	private bool MoveWithYield(Vector3 destination, bool fly = false) {
		PrepareMoveLease();
		return Navmesh.MoveTo(destination, fly);
	}

	/// <summary>vnavmesh 換區時會清掉讓位選項，所以每次送移動前都設一次（冪等）。租約已不在就重拿一次。</summary>
	private void PrepareMoveLease() {
		var wanted = System.HuntAssistConfig.YieldToManualInput;
		if (moveLease == Guid.Empty && !wanted) return;

		for (var attempt = 0; attempt < 2; attempt++) {
			if (moveLease == Guid.Empty) {
				moveLease = Navmesh.AcquireLease(MoveLeaseOwner, MoveLeaseMilliseconds);
				if (moveLease == Guid.Empty) {
					LogInputYieldUnavailable(Navmesh.SupportsInputYield ? "vnavmesh 沒有給租約" : "vnavmesh 沒有讓位用的端點（版本較舊或沒裝）");
					return;
				}

				moveLeaseRenewAt = Environment.TickCount64 + MoveLeaseRenewMilliseconds;
			}

			if (Navmesh.SetLeasedYieldOnInput(moveLease, wanted)) {
				leaseYieldOn = wanted;
				return;
			}

			moveLease = Guid.Empty;
			leaseYieldOn = false;
		}
	}

	/// <summary>DailyDuty 自己用 <see cref="MoveWithYield"/> 送路徑的步驟。其餘（傳送、城內傳送、上坐騎）是 Lifestream 或遊戲在動。</summary>
	private bool StepOwnsMovement => Step is HuntAssistStep.ApproachingAetheryte or HuntAssistStep.Walking or HuntAssistStep.Patrolling or HuntAssistStep.ApproachingTarget
	                                 || Step is HuntAssistStep.EngagingTarget && engageMoveIssued;

	/// <summary>放下讓位、保留租約（下一段 <see cref="PrepareMoveLease"/> 再押）。租約已不在就丟掉憑證。</summary>
	private void DropYieldOnInput() {
		leaseYieldOn = false;
		if (!Navmesh.SetLeasedYieldOnInput(moveLease, false)) moveLease = Guid.Empty;
	}

	/// <summary>每幀：租約心跳，並把 vnavmesh 的讓位狀態轉成步驟時鐘暫停／狀態轉換 log。</summary>
	private void UpdateMovementSupport() {
		var now = Environment.TickCount64;
		if (moveLease != Guid.Empty && now >= moveLeaseRenewAt) {
			moveLeaseRenewAt = now + MoveLeaseRenewMilliseconds;
			if (!Navmesh.RenewLease(moveLease)) {
				Service.Log.Information($"[HuntAssist] 移動租約 {moveLease} 已失效（到期或 vnavmesh 重新載入），下一段移動前重新取得。");
				moveLease = Guid.Empty;
				leaseYieldOn = false;
			}
		}

		if (leaseYieldOn && !StepOwnsMovement) DropYieldOnInput();

		// 沒押讓位時，vnavmesh 的讓位是別人的租約造成的，不算我們的。
		var yielding = moveLease != Guid.Empty && leaseYieldOn && Navmesh.IsYieldingToInput;
		switch (inputYield.Observe(yielding, now)) {
			case InputYieldTransition.Started:
				stepClock.Paused = true;
				LogLeg("手動操作，讓位", "vnavmesh 暫停跟隨、路徑保留，停手後接續；這段時間不計入時限");
				break;

			case InputYieldTransition.Ended:
				stepClock.Paused = false;
				var seconds = inputYield.YieldMilliseconds(now) / 1000.0;
				LogLeg("讓位結束", Navmesh.IsPathRunning
					? $"停手，vnavmesh 從目前位置接續（讓位 {seconds:F1} 秒）"
					: $"vnavmesh 已停止路徑（讓位 {seconds:F1} 秒；操作太久或關掉了輸入取消）");
				break;
		}

		if (inputYield.Unsettled(now)) patrolStall.Reset();
	}

	/// <summary>每個結束路徑（完成、停止、取消、插件卸載）都要走：放開租約、讓位狀態歸零。</summary>
	private void EndMovementSupport() {
		inputYield.Reset();
		stepClock.Paused = false;
		leaseYieldOn = false;
		if (moveLease == Guid.Empty) return;

		Navmesh.ReleaseLease(moveLease);
		moveLease = Guid.Empty;
	}

	private void LogInputYieldUnavailable(string why) {
		if (inputYieldUnavailableLogged) return;

		inputYieldUnavailableLogged = true;
		Service.Log.Information($"[HuntAssist] 手動操作讓位無法使用：{why}；照舊一偵測到手動移動就結束（本次載入只記這一次）。");
	}

	/// <summary>傳送沒開始時記下當下可能擋住傳送的狀態，只記不改行為。</summary>
	private void LogTeleportNotStarted(bool viaLifestream, uint aetheryteId) {
		var condition = Service.Condition;
		var flags = new List<string>();
		if (condition[ConditionFlag.WaitingForDutyFinder]) flags.Add("任務搜尋器確認中");
		if (condition[ConditionFlag.WaitingForDuty]) flags.Add("等待進入任務");
		if (condition[ConditionFlag.InDutyQueue]) flags.Add("任務排隊中");
		if (condition[ConditionFlag.InCombat]) flags.Add("戰鬥中");
		if (condition[ConditionFlag.Casting]) flags.Add("詠唱中");
		if (IsOccupied(condition)) flags.Add("對話或事件中");
		if (condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51]) flags.Add("讀取中");
		LogLeg("傳送沒有開始", $"{(viaLifestream ? "Lifestream" : "遊戲傳送")} 不受理乙太之光 {aetheryteId}；當下狀態：{(flags.Count is 0 ? "沒有已知會擋傳送的狀態" : string.Join("、", flags))}");
	}

	/// <summary>Fallback teleport for when Lifestream is not installed - the game's own Telepo.</summary>
	private static bool TeleportWithGameFunction(uint aetheryteId) {
		try {
			System.Teleporter.Teleport(aetheryteId);
			return true;
		}
		catch (Exception ex) {
			Service.Log.Error(ex, "[HuntAssist] Native teleport failed");
			return false;
		}
	}

	private static void PlaceMapFlag(HuntBoardLocation board)
		=> PlaceMapFlag(board.TerritoryId, board.MapId, board.Position, true);

	/// <summary>Degradation path when we cannot walk there: show it on the map instead.</summary>
	private static unsafe void PlaceMapFlag(uint territoryId, uint mapId, Vector3 position, bool withFlag) {
		try {
			var agentMap = AgentMap.Instance();
			if (agentMap is null) return;

			if (withFlag) agentMap->SetFlagMapMarker(territoryId, mapId, position);
			agentMap->OpenMap(mapId, territoryId);
		}
		catch (Exception ex) {
			Service.Log.Error(ex, "[HuntAssist] Failed to place map flag");
		}
	}

	/// <summary>只插旗、不開地圖：戰鬥中開地圖會擋住畫面。</summary>
	private static unsafe void SetMapFlag(uint territoryId, uint mapId, Vector3 position) {
		try {
			var agentMap = AgentMap.Instance();
			if (agentMap is null) return;

			agentMap->SetFlagMapMarker(territoryId, mapId, position);
		}
		catch (Exception ex) {
			Service.Log.Error(ex, "[HuntAssist] Failed to place map flag");
		}
	}

	internal static void PrintMessage(string message) {
		if (message.Length is 0) return;

		Service.Chat.Print(new XivChatEntry {
			Type = XivChatType.Debug,
			Message = new SeStringBuilder()
				.AddUiForeground("[DailyDuty] ", 45)
				.AddText(message)
				.Build(),
		});
	}
}
