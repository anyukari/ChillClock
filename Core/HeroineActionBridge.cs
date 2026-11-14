using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using UnityEngine;

namespace ChillFocusWhitelist.Core;

/// <summary>
/// 通过游戏原生的接口让聪音配合台词做动作 / 表情 / 口型。
///
/// 关键坑：这里用到的类里，只有 <c>Bulbul.HeroineService</c> 是 MonoBehaviour，
/// 其余全是普通 C# 类（实例挂在 HeroineAI 的私有字段上）：
///     HeroineAI                    MonoBehaviour   ← 唯一的入口
///     HeroineAI._heroineService          Bulbul.HeroineService          MonoBehaviour
///     HeroineAI._heroineVoiceController  HeroineVoiceController         System.Object
///     HeroineAI._heroineFacialController HeroineFacialController        System.Object
///     HeroineAI._scenarioReader          Bulbul.ScenarioReader          System.Object
/// 所以必须从 HeroineAI 的字段里取，用 FindObjectsOfType 是找不到后三个的。
/// </summary>
internal static class HeroineActionBridge
{
    private const BindingFlags Instance =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>总开关：关闭后完全不碰聪音的动作 / 表情 / 口型。</summary>
    public static bool Enabled = true;

    private static readonly System.Random Rng = new System.Random();

    /// <summary>
    /// 情绪 -> 动作（AnimationType 的 id）。
    ///
    /// 这一组是"说话手势"，也只用 Story_SubBase*（1001-1004 / 1101-1103 /
    /// 1201-1202 / 1301-1302）。游戏自己在她说话时的做法就是这个：
    /// FacilityClickHeroine.OneWord 会去挑一个小剧情，小剧情走的就是这套手势。
    ///
    /// 桌面上那些动作（翻页、端茶、翻书……）不在这一组里，见下面的 SceneAnimations：
    /// 那些是"她干活时的动作"，要和她当前那一套基础动作配套播，游戏自己也是这么管的。
    /// </summary>
    private static readonly Dictionary<string, int[]> EmotionAnimations =
        new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Happy"] = new[] { 1001, 1101, 1004 },
            ["Fun"] = new[] { 1003, 1103, 1202 },
            ["Sad"] = new[] { 1002, 1102, 1201 },
            ["Angry"] = new[] { 1302, 1002 },
            ["Agree"] = new[] { 1301 },
            ["Understand"] = new[] { 1301 },
            ["Confused"] = new[] { 1302, 1201 },
            ["Surprise"] = new[] { 1003, 1001 },
            ["Shy"] = new[] { 1001, 1004 },
            ["Think"] = new[] { 1301, 1004 },
            ["Curious"] = new[] { 1004, 1301 },
            ["Relaxed"] = new[] { 1001, 1101 },
            ["Tired"] = new[] { 1201, 1002 },
            ["Sleepy"] = new[] { 1201 },
            ["Working"] = new[] { 1004, 1301 },
            ["Excited"] = new[] { 1004, 1001 },
            ["Greeting"] = new[] { 1001, 1101 },
            ["Nervous"] = new[] { 1302, 1002 },
            ["Idle"] = new[] { 1301, 1001 }
        };

    /// <summary>
    /// 她干活时那一套里的子动作，按"基础动作段"分组。
    ///
    /// 游戏自己的规则就在 HeroineStateWorkPC / WorkBook / WorkReport 的 UpdateAnimation 里：
    ///   当前动作在这个段里  -> 在这段里按权重挑下一个（不会跨段）
    ///   当前动作不在这个段里 -> 整段切回本段的基准动作（200 / 250 / 300）
    /// 而且每段对应一种桌面摆设：200 段=电脑、250 段=书、300 段=写字。
    /// 之前我们拿 desk=Pc 去播 250 段的翻页，就是跨段了 —— 手按"书"的位置伸过去，
    /// 穿过键盘。所以现在只允许用**她当前所在段**里的子动作。
    ///
    /// 只有这些 id 是游戏开放"直接触发"的（ChangeHeroineAnimationForInteger 的白名单），
    /// 200 段（电脑）一个都没有，所以那种情况下只能用说话手势。
    /// </summary>
    private static readonly int[] BookDeskMotions = { 253, 255, 256 };      // 250 段
    private static readonly int[] ReportDeskMotions = { 304, 305 };         // 300 段
    private static readonly int[] BreakBookMotions = { 651, 652 };          // 650 段
    private static readonly int[] BreakTeaTimeMotions = { 755 };            // 750 段


    /// <summary>情绪 -> FacialType（Animator 整数参数 "Facial"）。</summary>
    private static readonly Dictionary<string, int> EmotionFacials =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Happy"] = 5,
            ["Fun"] = 2,
            ["Sad"] = 4,
            ["Angry"] = 3,
            ["Surprise"] = 6,
            ["Shy"] = 1,
            ["Relaxed"] = 1,
            ["Tired"] = 1,
            ["Sleepy"] = 1,
            ["Working"] = 0,
            ["Confused"] = 6
        };

    private static MonoBehaviour _heroineAi;
    private static float _nextHeroineLookup;
    private static FieldInfo _fService;
    private static FieldInfo _fVoiceController;
    private static FieldInfo _fFacialController;
    private static FieldInfo _fScenarioReader;

    private static object _service;
    private static MethodInfo _changeAnimation;
    private static readonly Dictionary<string, MethodInfo> ServiceFlags = new Dictionary<string, MethodInfo>();

    private static object _voiceController;
    private static MethodInfo _changeTalkAnimation;
    private static PropertyInfo _isFinishedVoice;
    private static FieldInfo _isFinishedField;

    private static object _facialController;
    private static MethodInfo _changeFacial;

    private static object _scenarioReader;
    private static MethodInfo _isPlayingScenario;

    private static MethodInfo _getActionState;
    private static MethodInfo _getCurrentAnimation;
    private static MethodInfo _changeLook;
    private static MethodInfo _lookInitSlowly;
    private static MethodInfo _initFacial;
    private static MethodInfo _initFacialAfterDelay;

    /// <summary>这一句台词我们动过她的表情/视线吗（说完要收拾干净）。</summary>
    private static bool _lineTouchedLook;
    private static bool _lineTouchedFacial;
    private static float _lastScenarioLook = -1f;   // 上一次给剧情式台词设过的视线值
    private static float _nextLookResetCheck;

    /// <summary>她这会儿正在端杯子喝水（动作段 740-780）。</summary>
    public static bool IsDrinkingNow()
    {
        var anim = GetCurrentAnimationType();
        return anim >= 740 && anim < 780;
    }

    // ===== 自言自语（她那套"自发闲聊 + 动作小声音"）的开关 =====
    // 游戏里由 HeroineSelfTalkController 管，里面有个 _selfTalkProbability（0 = 完全不发自言自语）。
    // 我们念台词期间把它按成 0，说完再还原 —— 比事后拦声音干净。
    private static int _savedSelfTalkProbability = -1;

    public static void SuppressSelfTalk(bool suppress)
    {
        try
        {
            var ai = _heroineAi;
            if (ai == null)
                return;

            var fCtrl = ai.GetType().GetField("_selfTalkController",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var ctrl = fCtrl?.GetValue(ai);
            if (ctrl == null)
                return;

            var fProb = ctrl.GetType().GetField("_selfTalkProbability",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fProb == null || fProb.FieldType != typeof(int))
                return;

            if (suppress)
            {
                if (_savedSelfTalkProbability < 0)
                    _savedSelfTalkProbability = (int)fProb.GetValue(ctrl);
                fProb.SetValue(ctrl, 0);
            }
            else if (_savedSelfTalkProbability >= 0)
            {
                fProb.SetValue(ctrl, _savedSelfTalkProbability);
                _savedSelfTalkProbability = -1;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] 自言自语开关失败: " + e.Message);
        }
    }

    /// <summary>
    /// 游戏设置（聪音档案那一页）里的「自言自语过滤器」现在会拦掉ChillClock的闲聊
    ///
    /// 先记住极性：过滤器是"静音"开关，和底层的字段正好相反。
    /// 游戏界面上是「过滤器 开 / 关」两个按钮，说明写的是"开启后检测自言自语并静音"；
    /// 而底层的值叫 <c>Bulbul.SettingData.IsPlaySelfTalk</c>（"是否播放"）：
    ///
    ///     过滤器 = 开（静音）  ⟺  IsPlaySelfTalk = false
    ///     过滤器 = 关（允许）  ⟺  IsPlaySelfTalk = true
    ///
    /// 这不是猜的：<c>Bulbul.HeroineProfileView</c> 里就是
    /// <c>_selfTalkFilterOnButton</c> / <c>_selfTalkFilterOffButton</c> 两个按钮，而订阅
    /// <c>IsPlaySelfTalk</c> 的回调干的是 `ApplySelfTalkFilter(isPlaySelfTalk == false)`
    /// —— 值为 false 时点亮「过滤器 = 开」。所以本属性直接读 <c>IsPlaySelfTalk</c>，
    /// 就等价于问"过滤器是不是关着的"（关着 = 允许自语）。
    ///
    /// 原游戏这道闸门只看这一个值，挂在两处：
    ///   <c>HeroineAI</c> 里的 SelfTalkToPlayer —— 不通过就直接 return，她不会自己开口闲聊；
    ///   <c>MotionSoundController.IsCanPlayMotionVoice</c> —— 不通过就连动作小声音都不播。
    /// 但它管不到我们：我们的语音是借游戏 VoiceManager 的 player（或退回自己的
    /// AudioSource）播的，两条路都不经过上面那两个地方，所以这个开关对我们完全无效。
    /// 要跟着它一起安静，就得自己来问一次。
    ///
    /// 读不到（存档 / 场景还没就绪）时返回 true —— 也就是"不拦"：宁可多说一句，
    /// 也别在开局那几秒把该说的话一起吞掉。
    /// </summary>
    public static bool AllowsSelfTalk
    {
        get
        {
            try
            {
                if (!Bulbul.SaveDataManager.HasInstance)
                    return true;

                var setting = Bulbul.SaveDataManager.Instance.SettingData;
                // IsPlaySelfTalk = true 就是"过滤器关着、允许自语"，直接用
                return setting == null || setting.IsPlaySelfTalk.Value;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>她当前动作段的数值（诊断用）。</summary>
    public static int CurrentAnimationId() => GetCurrentAnimationType();

    /// <summary>因为喝水把视线收回去之前，先记下原本想说的时候要看哪边（喝完再转回来）。</summary>
    private static float _lookBeforeDrink = -1f;

    /// <summary>
    /// 她开始做"别的动作"（起身、喝茶、看书、开窗…）时把视线收回去 ——
    /// 一边看着你一边喝水的样子很怪。只在桌前干活（17/18/19）时保留"看着你"。
    /// </summary>
    public static void ResetLookIfActionStarted()
    {
        if (_lastScenarioLook <= 0.01f)
            return;

        // 注意：不要在这里加"只在我们说话时才检查"的优化 —— 试过，
        // 结果是"她已经端起杯子了我们才开始处理"，看着还是边喝边说。
        // 这个检查必须一直跑（0.25 秒节流，开销本来就很小）。

        // 我们正在念这句的时候不要去动她的视线：她在"转头看你"转到一半，
        // 我们这边又判成"该收回去"，就变成转一半立刻弹回去（用户看到的就是这个）。
        // 只在她两句之间、或者我们没在说话时才收。
        if (Time.realtimeSinceStartup < UI.MotionVoiceSuppressPatch.SpeakingUntil)
            return;

        var now = Time.realtimeSinceStartup;
        if (now < _nextLookResetCheck)
            return;
        _nextLookResetCheck = now + 0.25f;

        var anim = GetCurrentAnimationType();
        var drinking = anim >= 740 && anim < 780;

        if (!drinking)
        {
            // 喝完水了：如果刚才因为我们喝水把视线收了，这里再转回来
            if (_lookBeforeDrink > 0.01f && Time.realtimeSinceStartup >= _nextLookResetCheck)
            {
                _nextLookResetCheck = Time.realtimeSinceStartup + 0.25f;
                SetLookScale(_lookBeforeDrink);
                _lastScenarioLook = _lookBeforeDrink;
                _lineTouchedLook = true;
                _lookBeforeDrink = -1f;
            }
            return;
        }

        // 喝水这一个是特殊照顾的：端起杯子 → 头转回去，喝完再转回来。
        _lookBeforeDrink = _lastScenarioLook;

        SetLookScale(0f);
        _lastScenarioLook = 0f;
        _lineTouchedLook = true;
    }
    private static MethodInfo _isGameEndDirection;

    private static MonoBehaviour _clickHeroine;
    private static FieldInfo _fTimeOfDay;
    private static FieldInfo _fClickMainState;
    private static MethodInfo _getTimeOfDay;
    private static object _timeOfDayProvider;
    private static float _nextTimeOfDayLookup;

    /// <summary>"她头上有想说话的气泡吗"用的反射缓存（HeroineAI._wantTalk → HeroineWantTalk._isWantingTalk）。</summary>
    private static FieldInfo _fWantTalk;
    private static FieldInfo _fIsWantingTalk;

    private static object _voiceManager;
    private static IDictionary _voiceClips;
    private static MethodInfo _voiceManagerPlay;

    /// <summary>我们最近一次交给游戏语音系统（VoiceManager）播的那条挂在哪个 player 上。</summary>
    private static object _nativePlayer;

    /// <summary>我们交给那个 player 的 clip：player 是游戏池子里的，放完会被复用，只认 clip 才知道它还是不是我们的。</summary>
    private static AudioClip _nativeClip;

    /// <summary>
    /// 游戏是不是正在放它自己的演出。
    ///
    /// 这一点非常关键：HeroineService.ChangeHeroineAnimationForInteger 开头会调
    /// ResetAllTrigger()，一次性清掉动画器上 22 个 trigger。游戏自己也这么做，
    /// 但只在受控时机；我们要是在开场问候、结束通话告别这类演出里插一脚，
    /// 就会把游戏排好的动作抹掉。
    /// </summary>
    public static bool IsGameSequenceBusy()
    {
        if (IsScenarioPlaying())
            return true;
        if (IsGameEndDirection())
            return true;
        if (InvokeServiceFlag("IsLeaveChair"))
            return true;
        if (InvokeServiceFlag("IsPlayingPomodoroAction"))
            return true;
        if (InvokeServiceFlag("IsPlayingClickReactionAnimation"))
            return true;
        if (InvokeServiceFlag("IsSleeping"))
            return true;

        // 她自己在做"野生动作"（伸懒腰、开窗关窗、喝茶、想事情…）时也算忙：
        // ActionStateType 4-10 = WildStretchFullBody / StretchShoulder / Tea / Guts /
        // Memorie / OpenWindow / CloseWindow。这时候去改她的动作会打断她，
        // 日志里就抓到过"她在开窗、我们却给她切了个说话手势"。
        var actionState = GetActionState();
        if (actionState >= 4 && actionState <= 10)
            return true;

        return false;
    }

    /// <summary>游戏自己的语音是否正在播放。</summary>
    public static bool IsGameVoiceBusy()
    {
        var controller = EnsureVoiceController();
        if (controller == null || _isFinishedVoice == null)
            return false;

        try
        {
            return _isFinishedVoice.GetValue(controller) is bool finished && !finished;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 游戏是不是正处在一段"依赖自己拥有前台焦点"的演出里。
    ///
    /// 只给收窗口用：收别人的窗口会把前台焦点从游戏手里拿走，
    /// 开场问候、结束通话告别这类演出一失焦就会断，所以那几段时间先不收窗口。
    ///
    /// 绝对不要用 IsGameSequenceBusy() 代替它 —— 那个是"她在忙"的宽判据，
    /// 还算上了野生动作（伸懒腰 / 端杯子）、睡觉、番茄钟动作、点击反应，
    /// 那些跟窗口焦点毫无关系，用在这里就会变成"她一想事情就不收窗口了"。
    /// </summary>
    public static bool IsForegroundCritical()
    {
        if (IsScenarioPlaying())
            return true;
        if (IsGameEndDirection())
            return true;
        if (InvokeServiceFlag("IsLeaveChair"))
            return true;

        return false;
    }

    private static object _limitedTimeEventService;
    private static MethodInfo _isContainCurrentEvent;
    private static Array _limitedTimeEventTypes;
    private static float _nextEventLookup;

    /// <summary>
    /// 游戏自己的限时活动是不是正开着（圣诞 / 愚人节）。
    ///
    /// 游戏的 LimitedTimeEventService 用 IsActivateConditionMet() 判断活动期，
    /// 我们直接问它，比按日期猜准 —— 活动起止、装饰、换装都是游戏自己那套。
    /// 游戏里只有这两个节日活动，其它节日由 FestivalCalendar 的日期表兜底。
    /// </summary>
    public static string GameEventFestivalId()
    {
        var service = EnsureLimitedTimeEventService();
        if (service == null || _isContainCurrentEvent == null)
            return null;

        try
        {
            if (IsEventActive("Christmas2025"))
                return "christmas";
            if (IsEventActive("AprilFool2026"))
                return "aprilfool";
        }
        catch
        {
            // 活动系统拿不到就当没有活动
        }

        return null;
    }

    private static bool IsEventActive(string enumName)
    {
        if (_limitedTimeEventTypes == null)
            return false;

        foreach (var value in _limitedTimeEventTypes)
        {
            if (!string.Equals(value.ToString(), enumName, StringComparison.Ordinal))
                continue;

            return _isContainCurrentEvent.Invoke(_limitedTimeEventService, new[] { value }) is bool active && active;
        }

        return false;
    }

    private static object EnsureLimitedTimeEventService()
    {
        if (_limitedTimeEventService != null)
            return _limitedTimeEventService;

        if (Time.realtimeSinceStartup < _nextEventLookup)
            return null;
        _nextEventLookup = Time.realtimeSinceStartup + 3f;

        try
        {
            if (!EnsureHeroineAi())
                return null;

            var field = _heroineAi.GetType().GetField(
                "_limitedTimeEventService", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            var service = field?.GetValue(_heroineAi);
            if (service == null)
                return null;

            _isContainCurrentEvent = service.GetType().GetMethod(
                "IsContainCurrentEvent", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            var enumType = FindType("Bulbul.LimitedTimeEventType");
            if (enumType != null)
                _limitedTimeEventTypes = Enum.GetValues(enumType);

            _limitedTimeEventService = service;
            Plugin.Log.LogInfo("[Chill Clock] 找到游戏限时活动服务（圣诞 / 愚人节按游戏自己的判定走）");
            return _limitedTimeEventService;
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] limited time event lookup failed: " + e.Message);
            _limitedTimeEventService = null;
            return null;
        }
    }

    /// <summary>
    /// 游戏自己正在走"结束通话"演出（HeroineAI._isCurrentGameEndDirection）。
    /// 这段时间不要再拦游戏的退出/收尾，否则它自己的流程会被卡住。
    /// </summary>
    public static bool IsGameEndingCall()
    {
        return EnsureHeroineAi() && IsGameEndDirection();
    }

    /// <summary>
    /// 聪音头上有没有"想说话"的气泡（= 游戏有剧情准备触发）。
    ///
    /// 为什么需要：气泡亮着的时候，点**气泡**（在她头上）会走游戏自己的 UI 流程、直接把剧情接上；
    /// 点**身体**却会走到我们接管的那条路 —— 用户遇到的就是"点身体一直说我们的台词，点头部才能触发剧情"
    /// 这种不对称。气泡亮着就代表游戏自己有话要说，这时候我们一律让路。
    ///
    /// 取值来源：HeroineAI._wantTalk（HeroineWantTalk）的 IsWantingTalk。
    /// </summary>
    public static bool IsWantingTalk()
    {
        try
        {
            if (!EnsureHeroineAi())
                return false;

            if (_fWantTalk == null)
                _fWantTalk = FindField(_heroineAi.GetType(), "_wantTalk");
            if (_fWantTalk == null)
                return false;

            var wantTalk = _fWantTalk.GetValue(_heroineAi);
            if (wantTalk == null)
                return false;

            if (_fIsWantingTalk == null)
                _fIsWantingTalk = FindField(wantTalk.GetType(), "_isWantingTalk");
            if (_fIsWantingTalk == null)
                return false;

            return _fIsWantingTalk.GetValue(wantTalk) is bool wanting && wanting;
        }
        catch
        {
            // 取不到就当"没有气泡"，绝不能因为这个判断把点击卡死
            _fWantTalk = null;
            _fIsWantingTalk = null;
            return false;
        }
    }

    /// <summary>
    /// 游戏当前时段：Morning / Noon / Evening / Night，拿不到返回 null。
    /// 来源是 Bulbul.FacilityClickHeroine._timeOfDayProvider.GetCurrentTimeOfDayType()。
    /// </summary>
    public static string GetTimeOfDay()
    {
        try
        {
            if (_timeOfDayProvider == null || _getTimeOfDay == null)
            {
                if (Time.realtimeSinceStartup < _nextTimeOfDayLookup)
                    return null;

                if (!EnsureClickHeroine())
                {
                    _nextTimeOfDayLookup = Time.realtimeSinceStartup + 2f;
                    return null;
                }

                _timeOfDayProvider = _fTimeOfDay.GetValue(_clickHeroine);
                if (_timeOfDayProvider == null)
                    return null;

                _getTimeOfDay = _timeOfDayProvider.GetType().GetMethod("GetCurrentTimeOfDayType", Instance);
                if (_getTimeOfDay == null)
                    return null;
            }

            var value = _getTimeOfDay.Invoke(_timeOfDayProvider, null);
            return value?.ToString();
        }
        catch
        {
            _clickHeroine = null;
            _timeOfDayProvider = null;
            _getTimeOfDay = null;
            _nextTimeOfDayLookup = Time.realtimeSinceStartup + 2f;
            return null;
        }
    }

    private static bool EnsureClickHeroine()
    {
        if (_clickHeroine != null)
            return true;

        _clickHeroine = FindBehaviour("Bulbul.FacilityClickHeroine");
        if (_clickHeroine == null)
            return false;

        var type = _clickHeroine.GetType();
        _fTimeOfDay = type.GetField("_timeOfDayProvider", Instance);
        _fClickMainState = type.GetField("_mainState", Instance);
        return true;
    }

    /// <summary>点击反应是否空闲（FacilityClickHeroine._mainState == 0）。</summary>
    public static bool IsClickReactionFree()
    {
        return GetClickMainState() == 0;
    }

    /// <summary>
    /// 读取 FacilityClickHeroine._mainState。
    /// 注意它声明成枚举 MainState，反射取出来是**装箱的枚举**，
    /// 一定要走 Convert.ToInt32，不能写 "is int"（那个判断永远为 false）。
    /// 读不到返回 -1。
    /// </summary>
    private static int GetClickMainState()
    {
        if (!EnsureClickHeroine() || _fClickMainState == null)
            return -1;

        try
        {
            var raw = _fClickMainState.GetValue(_clickHeroine);
            return raw == null ? -1 : Convert.ToInt32(raw);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>游戏自己判断"现在能响应点击"。</summary>
    public static bool IsPossibleClickReaction()
    {
        return InvokeServiceFlag("IsPossibleClickHeroineReaction");
    }

    /// <summary>FacilityClickHeroine._mainState 的名字（诊断用，日志里一眼看清她在什么状态）。</summary>
    public static string ClickMainStateName()
    {
        var state = GetClickMainState();
        return state < 0 ? "?" : state + "(" + MainStateName(state) + ")";
    }

    private static string MainStateName(int state)
    {
        // 游戏自己的枚举顺序（FacilityClickHeroine.MainState）
        switch (state)
        {
            case 0: return "None";
            case 1: return "Idle";
            case 2: return "Wait";
            case 3: return "Story";
            default: return "其它";
        }
    }

    /// <summary>
    /// 游戏自己是不是"这会儿正准备播它那段剧情/反应"（FacilityClickHeroine.IsReactionStartReady）。
    /// 是的话我们要让路：那种时候点她，该出来的是游戏自己的剧情，
    /// 而不是我们的扩充台词。
    /// </summary>
    public static bool IsGameClickScenarioReady()
    {
        if (!EnsureClickHeroine())
            return false;

        try
        {
            var method = _clickHeroine.GetType().GetMethod("IsReactionStartReady", Instance);
            if (method == null)
                return false;
            var value = method.Invoke(_clickHeroine, null);
            return value is bool ready && ready;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 接管这次点击反应：播放我们池子里的台词。
    /// 返回 true 表示已经接管（调用方跳过游戏原本的反应流程）。
    /// </summary>
    public static bool CanTakeOverClickReaction()
    {
        if (IsGameSequenceBusy() || IsGameVoiceBusy())
            return false;
        if (!IsClickReactionFree())
            return false;
        if (!IsPossibleClickReaction())
            return false;
        return true;
    }

    /// <summary>她当前正在播的整套基础动作（AnimationType 的数值），读不到返回 -1。</summary>
    private static int GetCurrentAnimationType()
    {
        try
        {
            if (_getCurrentAnimation == null && EnsureService() == null)
                return -1;
            if (_getCurrentAnimation == null || _service == null)
                return -1;

            var raw = _getCurrentAnimation.Invoke(_service, null);
            return raw == null ? -1 : Convert.ToInt32(raw);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 照着游戏自己的规则挑动作：只在**她当前所在的那一套基础动作**里挑子动作。
    ///
    /// 游戏就是这么做的（HeroineStateWorkPC/WorkBook/WorkReport 的 UpdateAnimation：
    /// 「当前动作在本段里 → 在本段里按权重挑下一个；不在 → 整段切回本段基准」）。
    /// 跨段播的代价就是穿模：她坐在电脑前（200 段）时去播 250 段的翻页，
    /// 手会按"书"的桌面位置伸过去；播 300 段的动作则会把她整个换成伏案写字的姿势。
    ///
    /// 当前这一段没有开放触发的子动作（比如 200 段电脑桌）时返回 null，
    /// 调用方退回"坐着说话"的手势。
    /// </summary>
    private static int[] SceneAnimations()
    {
        var current = GetCurrentAnimationType();
        if (current < 0)
            return null;

        if (current >= 250 && current <= 256) // WorkBase002：桌上是书
            return BookDeskMotions;
        if (current >= 300 && current <= 305) // WorkBase003：伏案写字
            return ReportDeskMotions;
        if (current >= 650 && current <= 653) // BreakBase002：休息时看书
            return BreakBookMotions;
        if (current >= 750 && current <= 755) // BreakBase004：休息时喝茶
            return BreakTeaTimeMotions;

        // 200 段（电脑桌）和其它段一律不碰桌面上的东西
        return null;
    }

    /// <summary>
    /// 她此刻在做什么（HeroineAI.ActionStateType 的数值），读不到返回 -1，只用于日志。
    /// 17 WorkPC / 18 WorkBook / 19 WorkReport / 21 BreakReadBook / 23 BreakTeaTime …
    /// </summary>
    private static int GetActionState()
    {
        if (_getActionState == null && !EnsureHeroineAi())
            return -1;
        if (_getActionState == null)
            return -1;

        try
        {
            var value = _getActionState.Invoke(_heroineAi, null);
            return value == null ? -1 : Convert.ToInt32(value);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 点击时转头的幅度。游戏自己的数据里就是三种（实测日志）：
    ///   look = 1    整个头转过来看你
    ///   look = 0.5  转一半
    ///   look = 0    不转，就一边干活一边说
    /// 权重照"大部分会回头"来配。
    /// </summary>
    private static readonly float[] ClickLookScales = { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 0.5f, 0.5f, 0f };

    /// <summary>
    /// 让她转头看向玩家 / 转回去。参数照游戏自己的数：
    /// 看过去用 scale(1 / 0.5 / 0) + 1 秒、ease = Unset；
    /// 转回来固定 scale 0 + 2 秒（日志里游戏自己回头也是 0/2/Unset）。
    ///
    /// 走 HeroineService.ChangeLookScaleByManual（她自己的 LookAt IK），
    /// 也就是游戏 ScenarioReader.CommandChangeMotion 调的同一个服务：
    /// 只改头部和眼神的权重，身体动画照旧，所以她还在敲键盘、翻书、写字，
    /// 只是转过头来跟你说话 —— 就是"一边干活一边回头"。
    /// </summary>
    /// <summary>
    /// 把视线**固定**在一个值上（0 = 看着别处，1 = 看着你），不做跟随。
    /// 剧情和小课堂就是这么做的：NovelData.LookScale 给一个数，设一次就不动。
    /// </summary>
    public static void SetLookScale(float scale)
    {
        try
        {
            if (EnsureService() == null || _changeLook == null)
                return;

            // 游戏这个方法的签名是 (float scale, float seconds, DG.Tweening.Ease ease) ——
            // 以前只传了一个参数，Invoke 直接抛异常（而且异常里还把 _changeLook 置空了，
            // 于是"要看屏幕"的台词全都没反应）。这里按真实签名传三个。
            var ps = _changeLook.GetParameters();
            if (ps.Length >= 3)
            {
                // 时长用游戏自己的值（NovelData.LookSpeedSeconds 通常是 1.0 秒）——
                // 之前 0.4 秒转得太快，看着吓人。
                var ease = Enum.Parse(ps[2].ParameterType, "OutQuad");
                _changeLook.Invoke(_service, new[] { (object)scale, 1.0f, ease });
            }
            else
            {
                _changeLook.Invoke(_service, new object[] { scale });
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] look scale failed: " + e.Message);
        }
    }

    public static void SetLookAtPlayer(bool look)
    {
        if (!Enabled || IsGameSequenceBusy())
            return;

        if (_changeLook == null && EnsureService() == null)
            return;
        if (_changeLook == null)
            return;

        var scale = look ? ClickLookScales[Rng.Next(ClickLookScales.Length)] : 0f;
        var seconds = look ? 1f : 2f;

        try
        {
            // 第 3 个参数是 DG.Tweening.Ease，游戏那边下发的是 Unset(0)
            var parameters = _changeLook.GetParameters();
            var ease = parameters.Length > 2
                ? Enum.ToObject(parameters[2].ParameterType, 0)
                : null;

            _changeLook.Invoke(_service, new object[] { scale, seconds, ease });
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] look at player failed: " + e.Message);
            _changeLook = null;
        }
    }

    /// <summary>
    /// 念一句台词时她的反应。**只有她正坐在桌前干活时才动她的动作和视线** ——
    /// 那时候规则和游戏自己一样（ScenarioReader.CommandChangeMotion 在点击台词里
    /// 下发的就是这套）：身体动作不改（继续干活）、表情按情绪给、头按 look 转过来。
    ///
    /// 休息、听音乐、在沙发上、离席这些时候她手里有别的事（看书、喝茶、发呆），
    /// 我们只换表情，不去碰她的动作和视线。
    ///
    /// setLook 只在连播组的第一句为 true —— 每句都转头会看着像来回扭头。
    /// gestureChancePercent 由调用方按池子给：提醒类台词（走神/任务管理器/退出）一律 0。
    /// 返回值表示这次有没有动过她的视线（调用方负责说完再放回去）。
    /// </summary>
    public static bool Play(string emotion, bool isClickReaction, bool setLook, int gestureChancePercent,
                            string action = null)
    {
        if (!Enabled || IsGameSequenceBusy())
            return false;

        // ActionStateType 17/18/19 = WorkPC / WorkBook / WorkReport，也就是"在桌前干活"
        var atDesk = IsWorkingAtDesk();

        // 目录里配了动作的（小课堂那批）照剧情走：剧情里她说话该转身就转身、
        // 该换姿势就换姿势，不会"一边干活一边回头跟你说话"。
        // 那批台词本来就只在她不专注 / 休息时说，所以不受"桌前工作优先"那套限制。
        var scenarioLike = !string.IsNullOrEmpty(action);

        if (scenarioLike)
        {
            // 目录里给的是剧情那套数值："body:face:look"，-1 = 保持现状。
            // 照抄游戏 SmallTalk 的做法：多数句子 body=-1、look=0（安静坐着、不转头），
            // 少数才动身体 / 换表情 / 看你。这里就是按这三个数办事，不做随机。
            var parts = action.Split(':');
            if (parts.Length >= 3 &&
                int.TryParse(parts[0], out var body) &&
                int.TryParse(parts[1], out var face) &&
                float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var look))
            {
                // 身体动作**只在连播的第一句**做：每一句都设一次，她会把同一个动作
                // 从头做一遍 —— 看着就是"反复拿起书、放下书"。setLook 正好代表
                // "这是连播的第一句"（调用方只在第一句传 true）。
                // 连播第一句一定做；后面的句子只在"笑 / 惊叹"这类**表情型小动作**时做。
                // 桌面型动作（750 / 1200 / 200…）每句重做一次就会变成"反复拿起书放下书"。
                // 剧情里的"说话手势"（Story_SubBase，1001-1302）在连播中间也照做；
                // 1200/750/200 那种带场景音效的动作只在第一句做。
                var expressive = (body >= 1000 && body < 1400) ||
                                 body == 12 || body == 3 || body == 6 || body == 8 ||
                                 body == 9 || body == 14;
                if (body >= 0 && (setLook || expressive) && EnsureService() != null && _changeAnimation != null)
                {
                    try
                    {
                        _changeAnimation.Invoke(_service, new object[] { body });
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning("[Chill Clock] body motion failed: " + e.Message);
                    }
                }

                // 表情只在她本来就自然的档位上换（1=微笑 / 2 / 5=笑），
                // 12、13 那种是剧情演出用的夸张表情，长时间挂着会出现
                // "眼睛闭着不睁"这种怪状态 —— 所以这里过滤掉。
                if (face == 1 || face == 2 || face == 5)
                {
                    ChangeFacial(face);
                    _lineTouchedFacial = true;
                }

                // 视线：只有"邀请互动"那种句子才需要看屏幕（look=1），其余一律不碰。
                // 而且只在**数值真的变了**的时候设一次 —— 每句都设同样的值会让她的头
                // 一句一回正，看着像左右扭个不停（这就是之前的毛病）。
                // 端着杯子/拿着书**也要转头看你**（用户要求：说话时就该看着你）。
                // 之前这里跳过"端杯子"的情况，结果她端着杯子讲半天都不回头。
                if (look > 0.01f && Mathf.Abs(look - _lastScenarioLook) > 0.01f)
                {
                    SetLookScale(look);
                    _lastScenarioLook = look;
                    _lineTouchedLook = true;
                }
                else if (look <= 0.01f && _lastScenarioLook > 0.01f)
                {
                    // 互动结束，视线放回去
                    SetLookScale(look);
                    _lastScenarioLook = look;
                    _lineTouchedLook = true;
                }

                return true;
            }
        }
        else if ((atDesk || isClickReaction) &&
                 gestureChancePercent > 0 && Rng.Next(100) < gestureChancePercent)
        {
            PlayGesture(emotion, null);
        }

        if (emotion != null && EmotionFacials.TryGetValue(emotion, out var facial))
        {
            ChangeFacial(facial);
            _lineTouchedFacial = true;
        }

        if (!setLook || (!atDesk && !isClickReaction && !scenarioLike))
            return false;

        if (scenarioLike)
        {
            // 剧情/小课堂那套：视线是**一个固定值**（游戏里由 NovelData.LookScale 给定，
            // CommandChangeMotion 设一次就不动了）。用 LookAt 跟随玩家/鼠标会让她的
            // 眼神一直飘 —— 剧情里不是这样。
            SetLookScale(1f);
        }
        else
        {
            SetLookAtPlayer(true);
        }
        _lineTouchedLook = true;
        return true;
    }

    /// <summary>
    /// 一句台词说完的收尾 —— 照游戏自己的做法（RoomGameManager.OnEndPlayedReaction）：
    ///   _heroineService.LookInitSlowly();                    // 视线慢慢回正（1.5 速、OutQuad）
    ///   _heroineService.InitHeroineFacialAfterDelay(0.77f);  // 表情 0.77 秒后复位
    ///
    /// 之前我们只关了口型，表情一直留在台词那副（生气说完就一直板着脸）。
    /// 只收拾我们自己动过的东西，她本来就有的表情/视线不去碰。
    /// </summary>
    public static void EndLineReaction()
    {
        var touchedLook = _lineTouchedLook;
        var touchedFacial = _lineTouchedFacial;
        _lineTouchedLook = false;
        _lineTouchedFacial = false;

        if (!touchedLook && !touchedFacial)
            return;
        if (EnsureService() == null)
            return;

        if (touchedLook && _lookInitSlowly != null)
        {
            try
            {
                _lookInitSlowly.Invoke(_service, null);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("[Chill Clock] look init failed: " + e.Message);
            }
        }

        if (touchedFacial && _initFacialAfterDelay != null)
        {
            try
            {
                _initFacialAfterDelay.Invoke(_service, new object[] { 0.77f });
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("[Chill Clock] facial init failed: " + e.Message);
            }
        }
    }

    /// <summary>她此刻是不是坐在桌前干活（电脑/看书/写字三种工作状态）。</summary>
    private static bool IsWorkingAtDesk()
    {
        var state = GetActionState();
        return state == 17 || state == 18 || state == 19;
    }

    /// <summary>
    /// 播放一个情绪对应的身体动作。会把她手头的活打断（换到别的动作段），
    /// 所以只在少数时候用（走神/任务管理器/退出这几个池子完全不碰）。
    /// </summary>
    private static void PlayGesture(string emotion, string action = null)
    {
        int[] ids = null;

        // 她离席、睡着了的时候不在桌前，动身体只会更奇怪：只动嘴和表情
        if (!InvokeServiceFlag("IsLeaveChair") && !InvokeServiceFlag("IsSleeping"))
        {
            // 目录里给这一句写了动作就用它（台词本身挑的，比按情绪随机更贴合内容）：
            //   数字   = AnimationType 的 id，直接播
            //   名字   = EmotionAnimations 里的键（Happy / Think / Curious …）
            if (!string.IsNullOrEmpty(action))
            {
                if (int.TryParse(action.Trim(), out var explicitId))
                    ids = new[] { explicitId };
                else if (EmotionAnimations.TryGetValue(action.Trim(), out var byAction))
                    ids = byAction;
            }

            // 场景对得上就用她当前那一套里的桌面子动作；没有就用手势
            if (ids == null)
                ids = SceneAnimations();
            if (ids == null && EmotionAnimations.TryGetValue(emotion ?? "Idle", out var byEmotion))
                ids = byEmotion;
        }

        if (ids != null &&
            ids.Length > 0 &&
            EnsureService() != null)
        {
            var id = ids[Rng.Next(ids.Length)];
            try
            {
                _changeAnimation.Invoke(_service, new object[] { id });
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("[Chill Clock] heroine animation failed: " + e.Message);
                ResetService();
            }
        }
    }

    /// <summary>设置游戏表情（Animator 整数参数 "Facial"）。</summary>
    public static void ChangeFacial(int facialType)
    {
        if (!Enabled || facialType < 0 || IsGameSequenceBusy())
            return;

        var controller = EnsureFacialController();
        if (controller == null || _changeFacial == null)
            return;

        try
        {
            _changeFacial.Invoke(controller, new object[] { facialType });
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] facial change failed: " + e.Message);
            ResetFacialController();
        }
    }

    /// <summary>口型现在是不是我们开着的（看门狗用：连播都结束了还开着就是没人管了）。</summary>
    public static bool MouthTalkOn { get; private set; }

    /// <summary>我们最后一次动口型的时刻。</summary>
    public static float MouthTalkChangedAt { get; private set; }

    /// <summary>
    /// 开/关说话口型（Animator 布尔参数 "Enable_Talk"）。
    ///
    /// <paramref name="force"/>=true 表示"不管游戏那边报不报正在说话，都照做"。
    /// 必须留这么一条强制路径：游戏那边的语音标志一旦卡在"正在说话"上
    /// （它自己流程被打断就会这样），普通路径会在下面第一道检查里一直提前返回，
    /// 我们的口型就再也关不掉了 —— 用户看到的就是"嘴巴一直开合、怎么点都没反应"。
    /// </summary>
    public static void SetMouthTalk(bool enabled, bool force = false)
    {
        if (!Enabled)
            return;

        // 关口型前先确认游戏自己没有在说话（游戏自己的 EndNoVoiceTalk 也是这么判的）
        if (!enabled && !force && IsGameVoiceBusy())
            return;

        var controller = EnsureVoiceController();
        if (controller == null || _changeTalkAnimation == null)
            return;

        try
        {
            _changeTalkAnimation.Invoke(controller, new object[] { enabled });
            MouthTalkOn = enabled;
            MouthTalkChangedAt = UnityEngine.Time.realtimeSinceStartup;
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] talk animation failed: " + e.Message);
            ResetVoiceController();
        }
    }

    /// <summary>
    /// 把外部加载的语音交给游戏自己的语音系统播放。
    /// 只调 VoiceManager.Play，绝不调 HeroineVoiceController.PlayVoice：
    /// 后者会先把 _isFinishedVoice 置 false 再调 Play，一旦 Play 返回 null 就直接
    /// return、标志永远卡在 false，之后游戏所有非剧情语音都会被它的守卫静默丢掉。
    /// </summary>
    public static bool TryPlayNative(string clipName, AudioClip clip)
    {
        if (!Enabled || clip == null || string.IsNullOrEmpty(clipName) || !EnsureVoiceManager())
            return false;

        // 她自己的台词正在等回调（_isFinishedVoice=false）时不借游戏的 player：池子满了 Play 会挑一个
        // 正在用的 player 重放，而 AudioPlayer.Play/Stop 会先清掉它的回调 → 她那句永远"没说完"，
        // 一直张嘴、点不动（实测卡死）。这时退回我们自己的 AudioSource。
        if (IsGameVoiceBusy())
        {
            Plugin.Log.LogInfo("[Chill Clock] 游戏语音还没收尾，这句不走游戏语音系统：" + clipName);
            return false;
        }

        var injected = false;
        try
        {
            _voiceClips[clipName] = clip;
            injected = true;
            var player = PlayThroughVoiceManager(clipName);
            if (player != null)
            {
                _nativePlayer = player;
                _nativeClip = clip;
                return true;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] native voice failed: " + e.Message);
            ResetVoiceManager();
        }

        if (injected)
        {
            try
            {
                _voiceClips.Remove(clipName);
            }
            catch
            {
                // ignore
            }
        }

        return false;
    }

    private static object PlayThroughVoiceManager(string clipName)
    {
        if (_voiceManagerPlay == null || _voiceManager == null)
            return null;

        return _voiceManagerPlay.Invoke(
            _voiceManager,
            new object[] { clipName, 1f, 0f, 1f, false, null, string.Empty, null });
    }

    /// <summary>
    /// 立刻停掉我们那条走游戏语音系统播的语音。
    ///
    /// 为什么需要它：游戏每次自己开口（剧情台词、野生动作的碎碎念……）都会先
    /// VoiceManager.Stop()，那一下会把它自己管理的所有 voice player 一起停掉 ——
    /// 我们借它播的语音也在里面。我们自己那边只有一个 AudioSource，停它没用，
    /// 必须把拿到手的这个 player 也停掉，否则会出现"音频已经被游戏掐断，
    /// 我们却还在等它放完 / 接着念下一句"的情况。
    /// </summary>
    public static void StopNativeVoice()
    {
        var player = _nativePlayer;
        var ours = NativePlayerIsOurs(player);
        _nativePlayer = null;
        _nativeClip = null;
        if (player == null)
            return;

        // 句柄是旧的：我们那句早放完了，player 已被游戏拿去放她自己的台词。
        // 这时 Stop() 会清掉游戏的回调，她就卡在"一直在说话"的状态里出不来。
        if (!ours)
        {
            Plugin.Log.LogInfo("[Chill Clock] 游戏 player 上已经不是我们的语音，不去停它" + DescribePlayer(player));
            return;
        }

        try
        {
            var stop = player.GetType().GetMethod(
                "Stop", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            stop?.Invoke(player, null);
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] stop native voice failed: " + e.Message);
        }
    }

    /// <summary>
    /// 我们那条语音在游戏语音系统里是不是还在响。
    ///
    /// 游戏自己开口时会把它 Stop 掉，这时候 isPlaying 就变 false —— 用它来判断
    /// "我们的话被游戏掐了"，比按时间估准得多。问不出来时按"还在放"处理，
    /// 免得误伤正常播放。
    /// </summary>
    public static bool IsNativeVoicePlaying()
    {
        var player = _nativePlayer;
        if (player == null)
            return false;

        try
        {
            var source = PlayerSource(player);
            if (source != null)
                return source.clip == _nativeClip && source.isPlaying;
        }
        catch
        {
            // ignore
        }

        return true;
    }

    private static string DescribePlayer(object player)
    {
        try
        {
            var s = PlayerSource(player);
            return s == null ? "（source=null）" : "（现在挂的 clip=" + (s.clip != null ? s.clip.name : "null") + "，isPlaying=" + s.isPlaying + "）";
        }
        catch (Exception e)
        {
            return "（读不到：" + e.Message + "）";
        }
    }

    private static AudioSource PlayerSource(object player)
    {
        var prop = player.GetType().GetProperty("AudioSource", BindingFlags.Instance | BindingFlags.Public);
        return prop?.GetValue(player) as AudioSource;
    }

    /// <summary>这个 player 上挂的还是不是我们那条 clip（问不出来时按"是"处理，保持原来的行为）。</summary>
    private static bool NativePlayerIsOurs(object player)
    {
        if (player == null || _nativeClip == null)
            return false;

        try
        {
            var source = PlayerSource(player);
            return source == null || source.clip == _nativeClip;
        }
        catch
        {
            return true;
        }
    }

    // ---------- 解析 ----------

    /// <summary>HeroineAI 是唯一能扫到的组件，其余几个纯 C# 类只能从它的字段里取。</summary>
    private static bool EnsureHeroineAi()
    {
        if (_heroineAi != null)
            return true;

        // 场景里没有 HeroineAI 时（标题画面 / 读盘 / 结算）不要每次调用都全场景扫一遍：
        // 这个方法会被演出闸门每秒调用好几次，FindObjectsOfType<MonoBehaviour>() 很贵。
        // 失败后隔 2 秒再试；成功时不设退避，这样换场景后能立刻重新解析。
        if (Time.realtimeSinceStartup < _nextHeroineLookup)
            return false;

        _heroineAi = FindBehaviour("HeroineAI");
        if (_heroineAi == null)
        {
            _nextHeroineLookup = Time.realtimeSinceStartup + 2f;
            return false;
        }

        var type = _heroineAi.GetType();
        _fService = type.GetField("_heroineService", Instance);
        _fVoiceController = type.GetField("_heroineVoiceController", Instance);
        _fFacialController = type.GetField("_heroineFacialController", Instance);
        _fScenarioReader = type.GetField("_scenarioReader", Instance);
        _isGameEndDirection = type.GetMethod("get_IsCurrentGameEndDirection", Instance);
        _getActionState = type.GetMethod("GetCurrentState", Instance);
        return true;
    }

    private static object ReadField(FieldInfo field)
    {
        try
        {
            return field?.GetValue(_heroineAi);
        }
        catch
        {
            return null;
        }
    }

    private static object EnsureService()
    {
        if (_service != null && _changeAnimation != null)
            return _service;

        if (!EnsureHeroineAi())
            return null;

        var service = ReadField(_fService);
        var method = service?.GetType().GetMethod("ChangeHeroineAnimationForInteger", Instance);
        if (service == null || method == null)
            return null;

        _service = service;
        _changeAnimation = method;

        var serviceType = service.GetType();
        _getCurrentAnimation = serviceType.GetMethod("GetCurrentAnimationType", Instance);
        _changeLook = serviceType.GetMethod("ChangeLookScaleByManual", Instance);
        _lookInitSlowly = serviceType.GetMethod("LookInitSlowly", Instance);
        _initFacial = serviceType.GetMethod("InitHeroineFacial", Instance);
        _initFacialAfterDelay = serviceType.GetMethod("InitHeroineFacialAfterDelay", Instance);

        return _service;
    }

    private static object EnsureVoiceController()
    {
        if (_voiceController != null && _changeTalkAnimation != null)
            return _voiceController;

        if (!EnsureHeroineAi())
            return null;

        var controller = ReadField(_fVoiceController);
        if (controller == null)
            return null;

        var type = controller.GetType();
        var method = type.GetMethod("ChangeEnableHeroineTalkAnimation", Instance);
        if (method == null)
            return null;

        _voiceController = controller;
        _changeTalkAnimation = method;
        _isFinishedVoice = type.GetProperty("IsFinishedVoice", Instance);
        _isFinishedField = type.GetField("_isFinishedVoice", Instance);
        return _voiceController;
    }

    private static object EnsureFacialController()
    {
        if (_facialController != null && _changeFacial != null)
            return _facialController;

        if (!EnsureHeroineAi())
            return null;

        var controller = ReadField(_fFacialController);
        var method = controller?.GetType().GetMethod("ChangeFacial", Instance);
        if (controller == null || method == null)
            return null;

        _facialController = controller;
        _changeFacial = method;
        return _facialController;
    }

    private static bool IsScenarioPlaying()
    {
        if (_scenarioReader == null || _isPlayingScenario == null)
        {
            if (!EnsureHeroineAi())
                return false;

            _scenarioReader = ReadField(_fScenarioReader);
            _isPlayingScenario = _scenarioReader?.GetType().GetMethod("IsPlayingScenario", Instance);
            if (_scenarioReader == null || _isPlayingScenario == null)
                return false;
        }

        try
        {
            return _isPlayingScenario.Invoke(_scenarioReader, null) is bool playing && playing;
        }
        catch
        {
            _scenarioReader = null;
            _isPlayingScenario = null;
            return false;
        }
    }

    private static bool IsGameEndDirection()
    {
        if (_isGameEndDirection == null)
            return false;

        try
        {
            return _isGameEndDirection.Invoke(_heroineAi, null) is bool ending && ending;
        }
        catch
        {
            return false;
        }
    }

    private static bool InvokeServiceFlag(string methodName)
    {
        var service = EnsureService();
        if (service == null)
            return false;

        if (!ServiceFlags.TryGetValue(methodName, out var method) || method == null)
        {
            method = service.GetType().GetMethod(methodName, Instance);
            ServiceFlags[methodName] = method;
            if (method == null)
                return false;
        }

        try
        {
            return method.Invoke(service, null) is bool busy && busy;
        }
        catch
        {
            return false;
        }
    }

    private static bool EnsureVoiceManager()
    {
        if (_voiceManager != null && _voiceClips != null && _voiceManagerPlay != null)
            return true;

        try
        {
            var type = FindType("KanKikuchi.AudioManager.VoiceManager");
            if (type == null)
                return false;

            object instance = null;
            var instanceProperty = type.GetProperty(
                "Instance",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy);
            if (instanceProperty != null)
                instance = instanceProperty.GetValue(null);
            if (instance == null)
                instance = UnityEngine.Object.FindObjectOfType(type);
            if (instance == null)
                return false;

            var dictField = FindField(type, "_audioClipDict");
            var play = type.GetMethod("Play", Instance);
            var dict = dictField?.GetValue(instance) as IDictionary;
            if (dict == null || play == null)
                return false;

            _voiceManager = instance;
            _voiceClips = dict;
            _voiceManagerPlay = play;
            return true;
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] voice manager lookup failed: " + e.Message);
            ResetVoiceManager();
            return false;
        }
    }

    private static MonoBehaviour FindBehaviour(string typeFullName)
    {
        try
        {
            foreach (var component in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (component != null && component.GetType().FullName == typeFullName)
                    return component;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.LogWarning("[Chill Clock] " + typeFullName + " lookup failed: " + e.Message);
        }

        return null;
    }

    private static Type FindType(string typeFullName)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var type = assembly.GetType(typeFullName, false);
                if (type != null)
                    return type;
            }
            catch
            {
                // 动态程序集可能不允许查询
            }
        }

        return null;
    }

    private static FieldInfo FindField(Type type, string fieldName)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            var field = current.GetField(fieldName, Instance);
            if (field != null)
                return field;
        }

        return null;
    }

    private static void ResetService()
    {
        _service = null;
        _changeAnimation = null;
    }

    private static void ResetVoiceController()
    {
        _voiceController = null;
        _changeTalkAnimation = null;
        _isFinishedVoice = null;
        _isFinishedField = null;
    }

    private static void ResetFacialController()
    {
        _facialController = null;
        _changeFacial = null;
    }

    private static void ResetVoiceManager()
    {
        _voiceManager = null;
        _voiceClips = null;
        _voiceManagerPlay = null;
    }
}
