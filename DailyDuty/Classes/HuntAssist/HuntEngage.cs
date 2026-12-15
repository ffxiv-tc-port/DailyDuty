namespace DailyDuty.Classes.HuntAssist;

internal enum EngageTargetState {
	Missing,
	Present,
	Defeated,
}

internal enum EngageAction {
	None,
	Dismount,

	/// <summary>朝目標送一段步行路徑（第 <see cref="EngageMachine.CloseInLegs"/> 段）；進到射程內那一幀由呼叫端停下。</summary>
	CloseIn,
	Request,
	Engage,
	Done,
	HandBack,
}

internal enum EngageStop {
	None,
	TargetLost,
	TargetDefeated,
	OtherTarget,
	Untargetable,
	RangeUnknown,
	OutOfRange,
	AutoAttackBlocked,
	NoCombat,
	StillMounted,

	/// <summary>走近了 <see cref="EngageMachine.MaxCloseInLegs"/> 段或到時限仍不在射程內。</summary>
	CloseInFailed,
}

/// <summary>
/// 每幀從遊戲讀好的值。<see cref="InRange"/>：遊戲對自動攻擊的射程與視線判定，null＝問不到；
/// <see cref="OtherTargetSelected"/>：目前選著的目標存在、而且不是這隻通緝目標；<see cref="Casting"/>：自己正在詠唱；
/// <see cref="CanDismount"/>：騎乘中、而且「跳下」此刻遊戲允許使用。
/// <see cref="MoveIdle"/>：走近用的路徑已不在跑（尋路中＝false）；<see cref="TargetDrifted"/>：目標離上一段規劃時的位置夠遠；
/// <see cref="Yielding"/>：使用者正在手動操作（走近的時限暫停）。
/// </summary>
internal readonly record struct EngageFrame(
	long Now,
	EngageTargetState Target,
	bool Targetable,
	bool InCombat,
	bool OtherTargetSelected,
	bool? InRange,
	bool AutoAttacking,
	bool Casting = false,
	bool Mounted = false,
	bool CanDismount = false,
	bool MoveIdle = true,
	bool TargetDrifted = false,
	bool Yielding = false);

/// <summary>
/// 遊戲射程與視線判定（<c>ActionManager.GetActionInRangeOrLoS</c>）的回傳碼：0＝可以，其餘是 LogMessage 列號。
/// 判定順序是距離（水平與高度差都算，566）→ 面向（只看水平方向，565）→ 視線（562），所以 565 表示距離已經夠了。
/// </summary>
internal static class EngageRangeCode {
	public const uint LineOfSight = 562;
	public const uint FacingArc = 565;
	public const uint OutOfRange = 566;

	/// <summary>距離夠不夠：沒面向目標（565）算夠，走近解決不了、出招時遊戲會轉向。null＝問不到。</summary>
	public static bool? InRange(uint? code) => code is null ? null : code is 0 or FacingArc;
}

/// <summary>
/// 接近完成後的開打判斷。只出手一次；已在戰鬥中（不論誰開的）就收手交給戰鬥插件。
/// 有戰鬥插件可接手時先 <see cref="EngageAction.Request"/>（選取並發出開打請求），等不到戰鬥才改開自動攻擊；
/// 使用者選了別的目標、目標不可選取都不出手；自動攻擊沒開起來或沒進戰鬥就交還。只依賴 System，離線探針直接編譯。
/// 目標可選取時人在坐騎上就先 <see cref="EngageAction.Dismount"/>（每 1.5 秒最多一次，飛行中第一下只降落），不論射程：
/// 騎乘中的射程判定沒有意義。下來後在射程外就 <see cref="EngageAction.CloseIn"/> 步行走近（最多 <see cref="MaxCloseInLegs"/> 段、
/// 有時限），進射程才出手；已發出請求之後才出射程照舊交還。
/// </summary>
internal sealed class EngageMachine {
	public const long TargetableGraceMilliseconds = 5_000;
	public const long AutoAttackStartMilliseconds = 1_500;
	public const long CombatTimeoutMilliseconds = 5_000;
	public const long CombatPluginHandoffMilliseconds = 4_000;

	/// <summary>請求後一直在詠唱（戰鬥插件的第一招還在讀）最多等到這裡。</summary>
	public const long CombatPluginCastingMilliseconds = 8_000;

	/// <summary>請求後的詠唱結束到戰鬥狀態成立有延遲（招式生效要等伺服器），這段時間不判射程、不判逾時。</summary>
	public const long CombatPluginCastSettleMilliseconds = 2_000;

	public const long DismountPressIntervalMilliseconds = 1_500;
	public const long DismountTimeoutMilliseconds = 6_000;

	/// <summary>走近：段數上限、整段時限（使用者手動操作的時間不算）、送出一段後多久「路徑停了」才算數、目標移動後多久可重新規劃。</summary>
	public const int MaxCloseInLegs = 3;
	public const long CloseInTimeoutMilliseconds = 20_000;
	public const long CloseInLegGraceMilliseconds = 1_500;
	public const long CloseInRepathMilliseconds = 1_500;

	private long startedAt;
	private long actedAt;
	private long requestedAt;
	private bool waitForCombatPlugin;
	private long lastCastSeenAt;
	private long dismountStartedAt;
	private long dismountPressedAt;
	private long closeInStartedAt;
	private long closeInLegAt;
	private long closeInLastSeen;
	private long closeInPausedMilliseconds;

	public bool Active { get; private set; }

	public bool Acted { get; private set; }

	/// <summary>已選取目標並請戰鬥插件開打（之後若改開自動攻擊，<see cref="Acted"/> 也會成立）。</summary>
	public bool Requested { get; private set; }

	/// <summary>請求後看過自己在詠唱（只算詠唱上限內的）：戰鬥插件已經在出招。</summary>
	public bool CastSeenSinceRequest { get; private set; }

	/// <summary>從請求到最近一次判斷經過的毫秒；沒請求過＝0。</summary>
	public long SinceRequestMilliseconds { get; private set; }

	/// <summary>正在等下坐騎；期間不重判射程與可選取（降落中會變）。</summary>
	public bool Dismounting { get; private set; }

	/// <summary>這次開打送過幾次「跳下」；0＝一開始就沒騎乘。</summary>
	public int DismountPresses { get; private set; }

	/// <summary>只在下坐騎完成的那一次 <see cref="Observe"/> 為 true（給呼叫端記一行）。</summary>
	public bool JustDismounted { get; private set; }

	/// <summary>從開始下坐騎到最近一次判斷經過的毫秒。</summary>
	public long DismountElapsedMilliseconds { get; private set; }

	/// <summary>正在步行走近；離開這個狀態（進射程、交還、進戰鬥）那一幀呼叫端要停下路徑。</summary>
	public bool ClosingIn { get; private set; }

	/// <summary>這次開打走近送過幾段（重新規劃同一段不算）；0＝一開始就在射程內。</summary>
	public int CloseInLegs { get; private set; }

	/// <summary>目標移動而重新規劃的次數（不算段數）。</summary>
	public int CloseInRepaths { get; private set; }

	/// <summary>只在走近後進到射程內的那一次 <see cref="Observe"/> 為 true。</summary>
	public bool JustClosedIn { get; private set; }

	/// <summary>從開始走近到最近一次判斷經過的毫秒，扣掉使用者手動操作的時間。</summary>
	public long CloseInElapsedMilliseconds { get; private set; }

	/// <param name="waitForCombatPlugin">有戰鬥插件可接手：先請它開打，等不到才開自動攻擊。</param>
	public void Begin(long now, bool waitForCombatPlugin = false) {
		Active = true;
		Acted = false;
		Requested = false;
		CastSeenSinceRequest = false;
		SinceRequestMilliseconds = 0;
		Dismounting = false;
		DismountPresses = 0;
		JustDismounted = false;
		ClosingIn = false;
		CloseInLegs = 0;
		CloseInRepaths = 0;
		JustClosedIn = false;
		startedAt = now;
		this.waitForCombatPlugin = waitForCombatPlugin;
	}

	public void Reset() => Active = false;

	public EngageAction Observe(in EngageFrame f, out EngageStop stop) {
		stop = EngageStop.None;
		JustDismounted = false;
		JustClosedIn = false;
		if (!Active) return EngageAction.None;

		if (Requested) SinceRequestMilliseconds = f.Now - requestedAt;
		if (f.Target is EngageTargetState.Missing) return HandBack(EngageStop.TargetLost, out stop);
		if (f.Target is EngageTargetState.Defeated) return HandBack(EngageStop.TargetDefeated, out stop);

		if (f.InCombat) {
			Active = false;
			ClosingIn = false;
			return EngageAction.Done;
		}

		if (f.OtherTargetSelected) return HandBack(EngageStop.OtherTarget, out stop);

		if (Acted) {
			if (!f.AutoAttacking && f.Now - actedAt > AutoAttackStartMilliseconds) return HandBack(EngageStop.AutoAttackBlocked, out stop);
			return f.Now - actedAt > CombatTimeoutMilliseconds ? HandBack(EngageStop.NoCombat, out stop) : EngageAction.None;
		}

		if (Requested) {
			var waited = SinceRequestMilliseconds;
			if (f.Casting && waited <= CombatPluginCastingMilliseconds) {
				CastSeenSinceRequest = true;
				lastCastSeenAt = f.Now;
			}

			if (waited <= CombatPluginHandoffMilliseconds || f.Casting && waited <= CombatPluginCastingMilliseconds) return EngageAction.None;
			if (!f.Casting && CastSeenSinceRequest && f.Now - lastCastSeenAt <= CombatPluginCastSettleMilliseconds) return EngageAction.None;
		}

		if (Dismounting) {
			if (f.Mounted) return PollDismount(f, out stop);

			Dismounting = false;
			JustDismounted = true;
			DismountElapsedMilliseconds = f.Now - dismountStartedAt;
		}

		if (!f.Targetable) {
			return f.Now - startedAt > TargetableGraceMilliseconds ? HandBack(EngageStop.Untargetable, out stop) : EngageAction.None;
		}

		if (f.Mounted) {
			Dismounting = true;
			dismountStartedAt = f.Now;
			return PollDismount(f, out stop);
		}

		if (f.InRange is null) return HandBack(EngageStop.RangeUnknown, out stop);
		if (f.InRange is false) return Requested ? HandBack(EngageStop.OutOfRange, out stop) : CloseIn(f, out stop);

		if (ClosingIn) {
			ClosingIn = false;
			JustClosedIn = true;
			CloseInElapsedMilliseconds = f.Now - closeInStartedAt - closeInPausedMilliseconds;
		}

		if (waitForCombatPlugin && !Requested) {
			Requested = true;
			requestedAt = f.Now;
			return EngageAction.Request;
		}

		Acted = true;
		actedAt = f.Now;
		return EngageAction.Engage;
	}

	private EngageAction PollDismount(in EngageFrame f, out EngageStop stop) {
		stop = EngageStop.None;
		DismountElapsedMilliseconds = f.Now - dismountStartedAt;
		if (DismountElapsedMilliseconds >= DismountTimeoutMilliseconds) {
			Dismounting = false;
			return HandBack(EngageStop.StillMounted, out stop);
		}

		if (!f.CanDismount || DismountPresses > 0 && f.Now - dismountPressedAt < DismountPressIntervalMilliseconds) return EngageAction.None;

		DismountPresses++;
		dismountPressedAt = f.Now;
		return EngageAction.Dismount;
	}

	private EngageAction CloseIn(in EngageFrame f, out EngageStop stop) {
		stop = EngageStop.None;
		if (!ClosingIn) {
			ClosingIn = true;
			CloseInLegs = 1;
			closeInStartedAt = f.Now;
			closeInLegAt = f.Now;
			closeInLastSeen = f.Now;
			closeInPausedMilliseconds = 0;
			CloseInElapsedMilliseconds = 0;
			return EngageAction.CloseIn;
		}

		if (f.Yielding) closeInPausedMilliseconds += f.Now - closeInLastSeen;
		closeInLastSeen = f.Now;
		CloseInElapsedMilliseconds = f.Now - closeInStartedAt - closeInPausedMilliseconds;
		if (CloseInElapsedMilliseconds >= CloseInTimeoutMilliseconds) return HandBack(EngageStop.CloseInFailed, out stop);
		if (f.Yielding) return EngageAction.None;

		var sinceLeg = f.Now - closeInLegAt;
		if (f.MoveIdle && sinceLeg >= CloseInLegGraceMilliseconds) {
			if (CloseInLegs >= MaxCloseInLegs) return HandBack(EngageStop.CloseInFailed, out stop);

			CloseInLegs++;
			closeInLegAt = f.Now;
			return EngageAction.CloseIn;
		}

		if (!f.MoveIdle && f.TargetDrifted && sinceLeg >= CloseInRepathMilliseconds) {
			CloseInRepaths++;
			closeInLegAt = f.Now;
			return EngageAction.CloseIn;
		}

		return EngageAction.None;
	}

	private EngageAction HandBack(EngageStop reason, out EngageStop stop) {
		stop = reason;
		Active = false;
		ClosingIn = false;
		return EngageAction.HandBack;
	}
}

/// <summary>
/// 對外的開打請求（IPC <c>DailyDuty.HuntAssist.EngageTargetId</c> 讀這裡）：要求開打的 GameObjectId 與到期時刻。
/// 框架執行緒寫、任何執行緒讀；已發佈的那份不就地修改，整份換參考。沒有請求或已到期一律讀成 0。
/// </summary>
internal sealed class EngageRequestSlot {
	public const long LifetimeMilliseconds = 10_000;

	private sealed record Request(ulong ObjectId, long ExpiresAt);

	private volatile Request? current;

	public void Set(ulong objectId, long now)
		=> current = objectId is 0 ? null : new Request(objectId, now + LifetimeMilliseconds);

	public void Clear() => current = null;

	public bool IsSet => current is not null;

	public ulong Read(long now)
		=> current is { } request && now < request.ExpiresAt ? request.ObjectId : 0;
}
