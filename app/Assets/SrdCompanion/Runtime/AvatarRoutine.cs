using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.Model;
using UnityEngine;
using UnityEngine.Events;

namespace SrdCompanion
{
    // 会話の無い間（ChatdollKit の AIAvatar の Sleep のモード）に、アクティビティ（IMERIS.json の activities）を切り替える。
    // AIAvatar は、会話が終わって conversationTimeout と idleTimeout の秒数が経つと Sleep のモードになる（AIAvatar.UpdateMode）。
    // その間だけ、アクティビティを ModelController.ChangeIdlingModeAsync で待機のモードにし、出たら "normal" に戻す。
    // 待機のモードには、AvatarGestures がアクティビティを 1 件だけ登録しているので、ModelController が選び直しても Loop が続く。
    // ChatdollKit にも VRSuya にも、会話の無い間に何をするかの定義は無い（ChatdollKit は待機のモードの API だけ、VRSuya は
    // 利用者がメニューで選ぶモードだけを提供する）ので、次のアクティビティの決め方と残りの時間はここで数える（Item 82）。
    //
    // 2 つのモードがある。
    // - ふだん（既定）: アクティビティが終わるたびに、直前と同じものを除いた候補から、重みに比例した確率で 1 つを引く。長さは候補ごとの
    //   範囲から一様乱数で引く。Shimeji-ee の Configuration.buildBehavior（条件を満たす候補の Frequency の合計に Math.random() を
    //   掛けて引く）と、VPet-Simulator の MainLogic.EventTimer_Elapsed に倣う。
    // - ポモドーロ: 利用者がメニューで始める。選んだ回数の集中と、長い休憩が終わるか、メニューで止めると終わる（Windows のフォーカス
    //   セッションも、選んだ長さで終わる）。集中、休憩、長い休憩を端末の時計（DateTime.UtcNow）で数え、会話の間もバックグラウンドの間も
    //   進む。長さは利用者の時計なので、乱数で引かない。
    public sealed class AvatarRoutine : MonoBehaviour
    {
        public enum PhaseKind { Focus, Break, LongBreak }

        const string RemainingKey = "AvatarRoutine.Remaining";
        const string ActivityKey = "AvatarRoutine.Activity";
        // current のあとに続ける動作（SavedPhase、頼まれたことか、1 つの長さ、残りの id）。
        const string LineKey = "AvatarRoutine.Line";
        const string PomodoroStartKey = "AvatarRoutine.PomodoroStart";
        const string PomodoroPausedKey = "AvatarRoutine.PomodoroPausedAt";
        const string PomodoroAwayKey = "AvatarRoutine.PomodoroAway";
        // 始めるときに選んだ集中の分、休憩の分、回数（"25,5,4"）。次に開いたときの初期値にも、再起動後の続きにも使う。
        const string PomodoroConfigKey = "AvatarRoutine.PomodoroConfig";
        const string PomodoroPickKey = "AvatarRoutine.PomodoroPick";
        // stand（立っている待機）は、AvatarGestures が待機のモード "normal" に登録している。
        const string StandId = "stand";
        // proactive.py の ACTIVITY_LINES と同じ値にする。
        const string DozeId = "doze";
        // server.py の POMODORO_TEMPLATES と同じ値にする。
        const string BreakSignal = "$pomodoro_break";
        const string LongBreakSignal = "$pomodoro_long_break";
        // 集中を途中で止めて、レベルが上がったときだけ送る。
        const string StopSignal = "$pomodoro_stop";
        const string FocusSignal = "$pomodoro_focus";
        // 始めたとき（作業の内容を聞く）。
        const string StartSignal = "$pomodoro_start";
        const string DoneDateKey = "AvatarRoutine.DoneDate";
        const string DoneCountKey = "AvatarRoutine.DoneCount";

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] ModelController modelController;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] CompanionScreen screen;
        [SerializeField] AvatarActivity activity;
        [SerializeField] AvatarDoze doze;
        [SerializeField] AvatarDance dance;
        [SerializeField] RoomChange roomChange;
        [SerializeField] WorkLog work;
        [SerializeField] ProactiveSpeech presence;
        [SerializeField] TextAsset profile;
        // 確認用（RoutineCheck.Shorten）。0 より大きければ、ふだんの長さを、どれもこの秒にする。
        [SerializeField] float fixedSeconds;
        // 確認用（RoutineCheck.ShortenPomodoro）。ポモドーロの 1 分を、この秒で数える。
        [SerializeField] float secondsPerMinute = 60f;

        // ポモドーロを始めた（true）か、終えた（false）ときに 1 回呼ぶ。
        public UnityEvent<bool> PomodoroChanged = new();

        // 設定の範囲（Chill with You の Work、Break、Loop の選択に当たる）。長い休憩は固定にする。
        public static readonly (int min, int max) FocusRange = (5, 60), BreakRange = (1, 30), CycleRange = (1, 8);

        public bool PomodoroActive => pomodoroStart.HasValue;
        // 一時停止の間は、フェーズを数えず、合図も送らない（アバターは、いまのアクティビティの Loop を続ける）。
        public bool PomodoroPaused => pausedAt.HasValue;

        // 今日（端末の日付）終えた集中の回数。日付が替わったら 0 に戻る。
        public int DoneToday => PlayerPrefs.GetString(DoneDateKey, "") == DateTime.Now.ToString("yyyyMMdd") ? PlayerPrefs.GetInt(DoneCountKey, 0) : 0;

        void AddDone()
        {
            PlayerPrefs.SetInt(DoneCountKey, DoneToday + 1);
            PlayerPrefs.SetString(DoneDateKey, DateTime.Now.ToString("yyyyMMdd"));
            PlayerPrefs.Save();
            Debug.Log($"[AvatarRoutine] 集中を終えた。今日 {DoneToday} 回目");
        }

        // 設定ダイアログの初期値。前に選んだ値があればそれ、無ければ IMERIS.json の pomodoro の値。
        public (int focus, int rest, int cycles) PomodoroSetting
        {
            get
            {
                var saved = PlayerPrefs.GetString(PomodoroConfigKey, "").Split(',');
                var p = settings.pomodoro;
                if (saved.Length == 3 && int.TryParse(saved[0], out var f) && int.TryParse(saved[1], out var r) && int.TryParse(saved[2], out var c))
                    return (Mathf.Clamp(f, FocusRange.min, FocusRange.max), Mathf.Clamp(r, BreakRange.min, BreakRange.max), Mathf.Clamp(c, CycleRange.min, CycleRange.max));
                return (Mathf.RoundToInt(p.focusMinutes), Mathf.RoundToInt(p.breakMinutes), p.cycles);
            }
        }
        // 画面のアバターがいましている行動の id。抽選した予定（current）ではなく、Animator の状態から決まる値を返す（会話の間は、予定が work でも立っている）。
        // 行動を始める動作と終える動作（Intro と Outro）の間は、まだしていないか、もう終えているので null を返す。うとうとの間は、姿勢が
        // 元の行動のままでも目を細めるか閉じているので、行動の id ではなく DozeId を返す。
        public string Doing => activity.CurrentPhase != AvatarActivity.Phase.Loop ? null : doze.Current != AvatarDoze.State.Awake ? DozeId : activity.Current?.id ?? StandId;
        // ポモドーロの集中の間。ProactiveSpeech が、この間は合図を送らない。
        public bool Focusing => PomodoroActive && phaseKind == PhaseKind.Focus;
        public string Current => current;
        public bool Dancing => dance.Active || dance.Moving;
        // 踊る動きが姿勢を決めている間。
        public bool Performing => dance.Moving;
        // 踊る間の構図を、立つ構図より引く間。
        public bool PerformingWide => dance.Wide;
        public float PerformingShare => dance.WideShare;
        // いまのフェーズと、その終わりまでの秒（画面の表示が読む）。
        public PhaseKind PomodoroPhase => phaseKind;
        public float PomodoroSecondsLeft => phaseLeft;
        // フェーズの経過の割合（0〜1）と、何回目の集中か（1 から cycles）。休憩は、その前の集中と同じ回にする。
        public float PomodoroProgress => phaseLength > 0f ? Mathf.Clamp01(1f - phaseLeft / phaseLength) : 0f;
        public int PomodoroCycle => (int)(phaseIndex / 2 % Mathf.Max(1, settings.pomodoro.cycles)) + 1;
        public int PomodoroCycles => Mathf.Max(1, settings.pomodoro.cycles);

        AvatarProfile settings;
        readonly QuietState quiet = new();
        float remaining;
        // いまのアクティビティの id。
        string current = "";
        // current のあとに続けてするアクティビティと、1 つの長さ（キッチンの候補と、頼まれたこと）。
        readonly Queue<string> upcoming = new();
        float stepSeconds;
        // ポモドーロのフェーズが選んだアクティビティ。頼まれたことが終わったら、これに戻る。
        string phaseActivity = "";
        // 頼まれたことをしているか。返答が終わってから始めるので、それまでは pendingErrand に置く。
        bool errand;
        AvatarProfile.Errand pendingErrand;
        // 頼まれたことを、Sleep のモードになるのを待たずに始めているか。次に話しかけられるまで。
        bool early;
        bool running;
        // 踊るために、寝室へ移り始めたか。
        bool clearing;
        bool ready;
        string face;
        // タッチの返答の間は、Sleep のモードを出ても、アクティビティを続ける（Item 89）。声で話しかけられたら外す。
        bool keepActivity;
        bool keepReplying;
        // Chat を呼んでから、DialogProcessor が返答を始める（Idling でなくなる）までは、返答が終わったとみなさない。
        bool replyStarted;
        // 合図を送ったか、利用者が話してから、返答が始まったか。
        bool replying;
        float keptAt;
        const float ReplyStartTimeout = 5f;
        // ポモドーロの合図か、ポモドーロの間に項目を終えた合図の返答が終わったら、Sleep のモードを待たずに、フェーズのアクティビティへ
        // 移るか。次に話しかけられるまで。
        bool settle;
        // 開始の合図で、何をするかを尋ねた。答えへの返答のあとも、すぐに移る。
        bool asked;
        // 集中の間に ELF-MN1 がこの秒続けて人を見つけられなければ、離席とみなして一時停止し、離れていた分を集中に数えない（Cherry Tomato は
        // 離席の間だけ時計を止め、TimeMate は離席の分を除く）。実機で前にいる間の途切れは最長 694 秒だった（2026-12-24〜25 の 1000 件。
        // 次に長いものは 2387 秒）ので、机に向かって作業しているだけでは止まらない長さにする。
        const float AwaySeconds = 1200f;
        bool pausedByAbsence;
        DateTime? pomodoroStart;
        DateTime? pausedAt;
        long phaseIndex = -1;
        PhaseKind phaseKind;
        // フェーズの終わりまでの秒。
        float phaseLeft;
        float phaseLength;
        string pendingSignal;
        // 始めた直後の最初のフェーズは、集中の合図ではなく、始めたときの合図を送る。
        bool announceStart;

        // AvatarBootstrap.AvatarReady から受ける。待機のモードを登録し終えたあと（AvatarGestures.Register のあと）に呼ぶ。
        public void Setup(GameObject avatar)
        {
            settings = AvatarProfile.Parse(profile.text);
            if (settings.everyday.Length == 0) return;
            quiet.Draw();
            if (long.TryParse(PlayerPrefs.GetString(PomodoroStartKey, ""), out var ticks)) pomodoroStart = new DateTime(ticks, DateTimeKind.Utc);
            if (pomodoroStart.HasValue && long.TryParse(PlayerPrefs.GetString(PomodoroPausedKey, ""), out var pausedTicks)) pausedAt = new DateTime(pausedTicks, DateTimeKind.Utc);
            if (pomodoroStart.HasValue) ApplySetting(PomodoroSetting);
            // アプリを開いた人がいる。
            if (pausedAt.HasValue && PlayerPrefs.HasKey(PomodoroAwayKey)) Pause(null);
            // アプリを閉じていた間に、選んだ回数が終わった。
            if (pomodoroStart.HasValue && Elapsed >= SetSeconds) ClearPomodoro();
            if (pomodoroStart.HasValue)
            {
                // アプリを開き直しても、同じフェーズから続く。同じフェーズなら、引いたアクティビティも続ける。
                var saved = PlayerPrefs.GetString(PomodoroPickKey, "").Split(':');
                var index = UpdatePhase();
                if (saved.Length == 2 && long.TryParse(saved[0], out var savedIndex) && savedIndex == index && Candidate(saved[1]) != null)
                {
                    current = phaseActivity = saved[1];
                    phaseIndex = index;
                    RestoreLine();
                }
                // アプリを閉じていた間にフェーズが替わっていても、フェーズの切り替えは話さない。いつ替わったかは分からず、
                // 「集中が終わった」を長く閉じたあとに話すことになる。開いたときの発話は、ProactiveSpeech の起動時の合図が担う。
                else EnterPomodoroPhase(announce: false);
            }
            else
            {
                if (!RestoreLine()) (current, remaining) = (PlayerPrefs.GetString(ActivityKey, ""), PlayerPrefs.GetFloat(RemainingKey, -1f));
                var candidate = Candidate(current);
                if (candidate == null || remaining <= 0f || remaining > Mathf.Max(candidate.maxMinutes, candidate.nightMaxMinutes) * 60f + 1f) Draw();
            }
            activity.Changed.AddListener(UpdateFace);
            doze.Changed.AddListener(UpdateFace);
            doze.DeepEntered.AddListener(OnDeepEntered);
            work.Praising += () =>
            {
                if (PomodoroActive) (settle, replying) = (true, false);
            };
            ready = true;
            Debug.Log($"[AvatarRoutine] ふだんの候補 {settings.everyday.Length} 件（{string.Join("、", settings.everyday.Select(e => $"{e.id} 重み {e.dayWeight}/{e.nightWeight} {e.minMinutes:F1}〜{e.maxMinutes:F1} 分"))}）。"
                + (PomodoroActive ? $"ポモドーロ中（フェーズ {phaseIndex} {phaseKind}、残り {phaseLeft:F0} 秒）、{current}" : $"{current}、残り {remaining:F0} 秒から"));
        }

        void Update()
        {
            if (!ready) return;
            TickPomodoro();
            work.Working = PomodoroActive;
            SendPendingSignal();
            // 踊る間は、アクティビティを終えて立ち、踊り終えたら戻る。
            var sleepMode = aiAvatar.Mode == AIAvatar.AvatarMode.Sleep && !Dancing;
            if (Dancing) keepActivity = false;
            if (dialogProcessor.Status != DialogProcessor.DialogStatus.Idling) replying = true;
            // 返答が終わって Sleep のモードに戻ったら、続けるのをやめる（そのまま続いているので、立たない）。
            // Chat を呼んだ直後の数フレームは、DialogProcessor がまだ Idling で、Mode が Sleep のままなので、返答の間（keepReplying）は外さない。
            if (sleepMode && !keepReplying) keepActivity = false;
            // タッチの返答ではない返答（自発的な発話、ポモドーロ、リマインダーの合図）が始まったら、続けるのをやめる。それらは、いままでどおり
            // Sleep のモードを出て立つ（設計書 1.6 節）。
            if (keepActivity && !keepReplying && dialogProcessor.Status != DialogProcessor.DialogStatus.Idling) keepActivity = false;
            // 返答が始まらないまま（Chat が失敗したなど）なら、外す。
            if (keepReplying && !replyStarted && Time.unscaledTime - keptAt > ReplyStartTimeout) keepReplying = false;
            // 返答が終わったら、返答の表情のタグが寝顔や loopFace を上書きしたままにならないよう、アクティビティの表情に戻す。
            if (keepReplying && dialogProcessor.Status != DialogProcessor.DialogStatus.Idling) replyStarted = true;
            if (keepReplying && replyStarted && dialogProcessor.Status == DialogProcessor.DialogStatus.Idling)
            {
                keepReplying = replyStarted = false;
                face = null;
                UpdateFace();
            }
            if (dialogProcessor.Status == DialogProcessor.DialogStatus.Idling)
            {
                // 会話が無いまま Sleep のモードになったら、あとの自発的な発話には使わない。
                if (settle && replying) (settle, early) = (!sleepMode, !sleepMode);
                if (!Dancing) StartPendingErrand(sleepMode);
            }
            else if (!keepActivity) early = false;
            if (sleepMode) early = false;
            // 頼まれたことの途中（early）でも、踊る間は立ち、踊り終えたら続ける。
            var active = (sleepMode || early) && !Dancing;
            if (active && !running)
            {
                running = true;
                Debug.Log($"[AvatarRoutine] {(!early ? "Sleep のモードになった" : settle ? "合図の返答が終わった" : "頼まれたことを始める")}。{current}（{(PomodoroActive ? $"ポモドーロ {phaseKind}" : $"残り {remaining:F0} 秒")}）");
                roomChange.Go(current);
            }
            else if (!active && running && !keepActivity)
            {
                running = false;
                endAfterWake = false;
                // 横になっている間に話しかけられたら、そのアクティビティを終える。会話が途切れるたびに横になるのを避けるためである
                // （オーナーの「70秒経つ度に問答無用で寝るのか?」）。ほかは、残りの時間から続ける。ポモドーロは、フェーズのアクティビティに戻る。
                doze.Wake(gentle: true);
                if (!PomodoroActive && !Dancing && Candidate(current)?.finishOnWake == true) Draw();
                if (FixedSeconds(current) is > 0f and var once) remaining = once;
                Save();
                Debug.Log($"[AvatarRoutine] Sleep のモードを出た。次は {current}（{(PomodoroActive ? $"ポモドーロ {phaseKind}" : $"残り {remaining:F0} 秒")}）");
                roomChange.Stay();
            }
            if (dance.Waiting && !clearing) roomChange.Go(StandId);
            clearing = dance.Waiting;
            if (!running) return;
            var def = settings.activities.FirstOrDefault(a => a.id == current);
            doze.Tick(Time.deltaTime, activity.CurrentPhase == AvatarActivity.Phase.Loop && activity.Is(current), def != null && def.doze && !Focusing && dialogProcessor.Status == DialogProcessor.DialogStatus.Idling, def != null && def.dozeToSleep);
            // 昼の Deep で目を覚まし始めた回は、WakeUp が終わってから終える。WakeUp の途中で話しかけられたら（Sleep のモードを出る
            // ときに endAfterWake を下ろす）、残りの時間から続ける。
            if (endAfterWake && doze.Current == AvatarDoze.State.Awake)
            {
                endAfterWake = false;
                remaining = 0f;
            }
            if (PomodoroActive && !errand && upcoming.Count == 0) return;
            // 1 度だけ見せる動作は、画面を暗くして部屋を移る間を数えない。
            if (FixedSeconds(current) > 0f && !activity.Is(current)) return;
            // Time.deltaTime は Time.maximumDeltaTime で頭打ちになるので、バックグラウンドと端末のロックの間の時間は数えない。
            remaining -= Time.deltaTime;
            if (remaining > 0f) return;
            // うとうとのまま終わるときは、WakeUp で目を開けてから次へ移る（目を閉じたまま立ち上がらない）。
            if (doze.Dozing) doze.Wake();
            if (doze.Current == AvatarDoze.State.Waking) return;
            var finished = errand && upcoming.Count == 0;
            if (upcoming.Count > 0) (current, remaining) = (upcoming.Peek(), StepSeconds(upcoming.Dequeue()));
            else if (PomodoroActive) (current, errand) = (phaseActivity, false);
            else Draw();
            Save();
            Debug.Log($"[AvatarRoutine] 次は {current}（{remaining:F0} 秒）");
            if (finished && early)
            {
                // 会話の続きを待っている間に終わった。寝室に戻って立ち、Sleep のモードになったら次を始める。
                early = running = false;
                roomChange.Go(StandId);
                return;
            }
            Apply();
        }

        // 返答のタグで頼まれたとき（AvatarGestures）。
        public void Request(string tag)
        {
            if (!ready || settings.errands.FirstOrDefault(e => e.tag == tag) is not { } found) return;
            if (found.ids.Length == 0)
            {
                CancelErrand();
                return;
            }
            pendingErrand = found;
            // 踊り始める前なら、踊り終えてから始める（「踊ってから、コーヒーをいれて」）。
            if (Performing) dance.Stop("頼まれごと");
            Debug.Log($"[AvatarRoutine] 頼まれた: {tag}（返答のあとに始める）");
        }

        void CancelErrand()
        {
            Debug.Log($"[AvatarRoutine] 頼まれたことを取り消す（{(pendingErrand != null ? "始める前" : errand ? "途中" : "無い")}）");
            pendingErrand = null;
            if (!errand) return;
            if (PomodoroActive)
            {
                upcoming.Clear();
                (current, errand) = (phaseActivity, false);
            }
            else Draw();
            Save();
            Apply();
        }

        void StartPendingErrand(bool sleepMode)
        {
            if (pendingErrand == null) return;
            var seconds = fixedSeconds > 0f ? fixedSeconds : pendingErrand.minutes * 60f;
            Line(pendingErrand.ids, seconds);
            pendingErrand = null;
            errand = true;
            early = !sleepMode;
            doze.Wake(gentle: true);
            PlanDoze(remaining);
            Save();
            if (running) Apply();
        }

        // ids を順番に、seconds 秒ずつする。
        void Line(string[] ids, float seconds)
        {
            upcoming.Clear();
            foreach (var id in ids.Skip(1)) upcoming.Enqueue(id);
            stepSeconds = seconds;
            (current, remaining) = (ids[0], StepSeconds(ids[0]));
        }

        float FixedSeconds(string id) => settings.activities.FirstOrDefault(a => a.id == id)?.seconds ?? 0f;
        float StepSeconds(string id) => FixedSeconds(id) is > 0f and var once ? once : stepSeconds;

        // 候補を、合わせて seconds 秒する。
        void Take(AvatarProfile.Everyday pick, float seconds)
        {
            errand = false;
            if (pick.inOrder) Line(pick.ids, seconds / Mathf.Max(1, pick.ids.Count(id => FixedSeconds(id) <= 0f)));
            else Line(new[] { pick.Pick() }, seconds);
        }

        // 昼の Deep で WakeUp を再生している。終わったら、アクティビティを終える。
        bool endAfterWake;

        // activities の id から、それを含む候補を引く（読書の 5 つのポーズは、1 つの候補 read）。
        AvatarProfile.Everyday Candidate(string id) => settings.everyday.FirstOrDefault(e => e.Includes(id));

        // ふだんの抽選。直前と同じアクティビティを除いた候補から、重みに比例した確率で 1 つを引き、長さを引く。
        void Draw()
        {
            var night = quiet.Now();
            float Weight(AvatarProfile.Everyday e) => night ? e.nightWeight : e.dayWeight;
            var candidates = settings.everyday.Where(e => !e.Includes(current) && Weight(e) > 0f).ToArray();
            if (candidates.Length == 0) candidates = settings.everyday.Where(e => Weight(e) > 0f).ToArray();
            var pick = candidates.Length > 0 ? candidates[Roulette(candidates.Select(Weight).ToArray())] : settings.everyday.First(e => e.id == StandId);
            var (min, max) = night && pick.nightMaxMinutes > 0f ? (pick.nightMinMinutes, pick.nightMaxMinutes) : (pick.minMinutes, pick.maxMinutes);
            Take(pick, fixedSeconds > 0f ? fixedSeconds * (pick.inOrder ? pick.ids.Length : 1) : UnityEngine.Random.Range(min, Mathf.Max(min, max)) * 60f);
            Debug.Log($"[AvatarRoutine] 抽選（{(night ? "夜" : "昼")}）: {string.Join("、", candidates.Select(c => $"{c.id} {Weight(c)}"))} から {current}、{remaining / 60f:F1} 分");
            PlanDoze(remaining);
        }

        static int Roulette(float[] weights)
        {
            var point = UnityEngine.Random.value * weights.Sum();
            for (var i = 0; i < weights.Length; i++)
            {
                if (point < weights[i]) return i;
                point -= weights[i];
            }
            return weights.Length - 1;
        }

        // phone と work で、うとうとが Deep に入ったとき。夜で、ポモドーロでなければ、アクティビティを終えて sleep へ移る
        // （Animator は、phone の Outro から sleep の Intro へ直接遷移する。Item 87）。昼とポモドーロの間は、sleep を引く重み
        // （昼 0.3、夜 8）を変えないために移らず、はっと目を覚ます。昼は、WakeUp が終わってから次のアクティビティを引く
        // （Update の残り時間が尽きたときと同じ順序）。ポモドーロの休憩は、利用者の時計で数えるので、アクティビティを替えない。
        void OnDeepEntered()
        {
            if (PomodoroActive || !quiet.Now())
            {
                doze.Wake();
                endAfterWake = !PomodoroActive;
                Debug.Log($"[AvatarRoutine] うとうとが深くなったが、{(PomodoroActive ? "ポモドーロ中" : "昼")}なので sleep へ移らず目を覚ます");
                return;
            }
            MoveToSleep();
        }

        void MoveToSleep()
        {
            var sleep = settings.everyday.FirstOrDefault(e => e.id == "sleep");
            if (sleep == null) return;
            doze.Wake(gentle: true);
            var (min, max) = sleep.nightMaxMinutes > 0f ? (sleep.nightMinMinutes, sleep.nightMaxMinutes) : (sleep.minMinutes, sleep.maxMinutes);
            Take(sleep, fixedSeconds > 0f ? fixedSeconds : UnityEngine.Random.Range(min, Mathf.Max(min, max)) * 60f);
            PlanDoze(remaining);
            Save();
            Debug.Log($"[AvatarRoutine] うとうとが深くなったので、{current} へ移る（{remaining / 60f:F1} 分）");
            Apply();
        }

        void PlanDoze(float seconds)
        {
            var def = settings.activities.FirstOrDefault(a => a.id == current);
            doze.Plan(def != null && def.doze && !Focusing, seconds);
        }

        // 引いたアクティビティを待機のモードにする。Sleep のモードの間だけ。
        void Apply()
        {
            if (running) roomChange.Go(current);
        }

        // メニューの「ポモドーロを始める」と「ポモドーロを終える」。
        public void TogglePomodoro()
        {
            if (!ready) return;
            if (PomodoroActive)
            {
                if (phaseKind == PhaseKind.Focus) work.EndFocus(phaseLength - phaseLeft, stopped: true);
                EndPomodoro();
                if (work.LevelArguments != "") pendingSignal = StopSignal + work.SignalArguments(resting: true);
                return;
            }
            StartPomodoro(PomodoroSetting);
        }

        void EndPomodoro()
        {
            ClearPomodoro();
            doze.Wake();
            Draw();
            Save();
            Debug.Log($"[AvatarRoutine] ポモドーロを終えた。次は {current}");
            Apply();
            PomodoroChanged.Invoke(false);
        }

        void ClearPomodoro()
        {
            pomodoroStart = null;
            pausedAt = null;
            phaseIndex = -1;
            pendingSignal = null;
            settle = asked = pausedByAbsence = false;
            work.DropFocus();
            PlayerPrefs.DeleteKey(PomodoroStartKey);
            PlayerPrefs.DeleteKey(PomodoroPausedKey);
            PlayerPrefs.DeleteKey(PomodoroAwayKey);
            PlayerPrefs.DeleteKey(PomodoroPickKey);
        }

        void ApplySetting((int focus, int rest, int cycles) setting)
        {
            settings.pomodoro.focusMinutes = setting.focus;
            settings.pomodoro.breakMinutes = setting.rest;
            settings.pomodoro.cycles = setting.cycles;
        }

        // 設定のダイアログの「始める」。選んだ値を保存し、次の初期値と、再起動後の続きに使う。
        public void StartPomodoro((int focus, int rest, int cycles) setting)
        {
            if (!ready || PomodoroActive) return;
            setting = (Mathf.Clamp(setting.focus, FocusRange.min, FocusRange.max), Mathf.Clamp(setting.rest, BreakRange.min, BreakRange.max), Mathf.Clamp(setting.cycles, CycleRange.min, CycleRange.max));
            ApplySetting(setting);
            PlayerPrefs.SetString(PomodoroConfigKey, $"{setting.focus},{setting.rest},{setting.cycles}");
            announceStart = true;
            pomodoroStart = DateTime.UtcNow;
            PlayerPrefs.SetString(PomodoroStartKey, pomodoroStart.Value.Ticks.ToString());
            PlayerPrefs.Save();
            Debug.Log($"[AvatarRoutine] ポモドーロを始めた（集中 {setting.focus} 分、休憩 {setting.rest} 分、{setting.cycles} 回）");
            PomodoroChanged.Invoke(true);
        }

        // ウィジェットの「一時停止」と「再開」。再開では、止めていた秒だけ始めた時刻を後ろへずらし、同じフェーズの同じ残りから続ける。
        public void TogglePause()
        {
            if (!PomodoroActive) return;
            // 人が操作したので、離席の秒を数え直す（ELF-MN1 から見えない所で作業している人が再開しても、すぐにまた止めない）。
            presence.NoteUserTouch();
            Pause(pausedAt.HasValue ? null : DateTime.UtcNow);
        }

        // at が null なら、再開する。away は、離席による一時停止か。
        void Pause(DateTime? at, bool away = false)
        {
            pausedByAbsence = away;
            if (away) PlayerPrefs.SetInt(PomodoroAwayKey, 1);
            else PlayerPrefs.DeleteKey(PomodoroAwayKey);
            if (at == null)
            {
                pomodoroStart += DateTime.UtcNow - pausedAt.Value;
                pausedAt = null;
                PlayerPrefs.SetString(PomodoroStartKey, pomodoroStart.Value.Ticks.ToString());
                PlayerPrefs.DeleteKey(PomodoroPausedKey);
                Debug.Log("[AvatarRoutine] ポモドーロを再開した");
            }
            else
            {
                pausedAt = at;
                PlayerPrefs.SetString(PomodoroPausedKey, pausedAt.Value.Ticks.ToString());
                Debug.Log("[AvatarRoutine] ポモドーロを一時停止した");
            }
            PlayerPrefs.Save();
        }

        // 始めた時刻と端末の時計の差から、いまのフェーズを数える。集中を cycles 回、その間に休憩、最後は長い休憩。
        // フェーズの番号は、始めてからの通し番号（集中が偶数、休憩が奇数）。終わりを過ぎていれば、最後の長い休憩の 0 秒にする。
        long UpdatePhase()
        {
            var p = settings.pomodoro;
            var focus = p.focusMinutes * secondsPerMinute;
            var rest = p.breakMinutes * secondsPerMinute;
            var longRest = p.longBreakMinutes * secondsPerMinute;
            var cycles = Mathf.Max(1, p.cycles);
            var position = Elapsed;
            for (var i = 0; i < cycles; i++)
            {
                if (position < focus) return Set(i * 2, PhaseKind.Focus, focus - position, focus);
                position -= focus;
                var last = i == cycles - 1;
                var length = last ? longRest : rest;
                if (last || position < length) return Set(i * 2 + 1, last ? PhaseKind.LongBreak : PhaseKind.Break, Math.Max(0.0, length - position), length);
                position -= length;
            }
            throw new InvalidOperationException("最後の長い休憩で返るので、ここには来ない");
        }

        double Elapsed => Math.Max(0.0, ((pausedAt ?? DateTime.UtcNow) - pomodoroStart.Value).TotalSeconds);

        double SetSeconds
        {
            get
            {
                var p = settings.pomodoro;
                var cycles = Mathf.Max(1, p.cycles);
                return (cycles * p.focusMinutes + (cycles - 1) * p.breakMinutes + p.longBreakMinutes) * secondsPerMinute;
            }
        }

        // 集中の間だけ見る。休憩の間に席を離れるのは、ふつうの使い方である。
        void CheckAbsence()
        {
            var unseen = presence.SecondsUnseen;
            if (pausedByAbsence)
            {
                if (presence.SecondsSinceSeen >= 1f) return;
                Debug.Log("[AvatarRoutine] 人が戻ったので、ポモドーロを再開する");
                Pause(null);
            }
            else if (!PomodoroPaused && phaseKind == PhaseKind.Focus && unseen >= AwaySeconds)
            {
                // 前のフェーズか、前の項目まで戻すと、同じ時間を 2 回数えるので、戻すのは、いまの記録の始まりまでにする。
                var back = Mathf.Min(unseen, phaseLength - phaseLeft - work.FocusFrom);
                Debug.Log($"[AvatarRoutine] 人が {unseen:F0} 秒見つからないので、{back:F0} 秒前に戻してポモドーロを一時停止する");
                Pause(DateTime.UtcNow.AddSeconds(-back), away: true);
                work.RewindFocus(phaseLength - phaseLeft - back);
            }
        }

        long Set(long index, PhaseKind kind, double left, float length)
        {
            (phaseKind, phaseLeft, phaseLength) = (kind, (float)left, length);
            return index;
        }

        void TickPomodoro()
        {
            if (!pomodoroStart.HasValue) return;
            var (previousKind, previousIndex, previousLength) = (phaseKind, phaseIndex, phaseLength);
            if (Elapsed >= SetSeconds)
            {
                EndPomodoro();
                return;
            }
            var index = UpdatePhase();
            CheckAbsence();
            if (index == phaseIndex)
            {
                if (phaseKind == PhaseKind.Focus && !PomodoroPaused) work.TickFocus(index, phaseLength - phaseLeft, presence.SecondsUnseen < 60f);
                return;
            }
            // 集中を最後まで終えて、続きのフェーズに入った（アプリを閉じていた間に飛んだときは数えない）ら、今日の回数に足す。
            if (previousIndex >= 0 && previousKind == PhaseKind.Focus && index == previousIndex + 1)
            {
                AddDone();
                work.EndFocus(previousLength, stopped: false);
            }
            // 始めたときと、次のフェーズに入ったときだけ話す。複数のフェーズを飛んだなら、端末がバックグラウンドで止まっていた間の切り替えなので話さない。
            EnterPomodoroPhase(announce: announceStart || (previousIndex >= 0 && index == previousIndex + 1));
            Apply();
        }

        // フェーズに入る。アクティビティは、集中なら work、休憩と長い休憩は、候補から同じ確率で 1 つを引く。
        void EnterPomodoroPhase(bool announce)
        {
            var p = settings.pomodoro;
            var index = UpdatePhase();
            phaseIndex = index;
            var ids = phaseKind switch { PhaseKind.Focus => p.focus, PhaseKind.Break => p.rest, _ => p.longRest };
            var name = ids[UnityEngine.Random.Range(0, ids.Length)];
            // ids を持つ候補（読書、キッチン）の名前も書ける。
            Take(settings.everyday.FirstOrDefault(e => e.id == name && e.ids.Length > 0) ?? new AvatarProfile.Everyday { id = name }, phaseLeft);
            // 順にする動作では、最後の動作をフェーズの終わりまで続ける。
            phaseActivity = upcoming.Count > 0 ? upcoming.Last() : current;
            PlayerPrefs.SetString(PomodoroPickKey, $"{index}:{phaseActivity}");
            Save();
            doze.Wake();
            PlanDoze(phaseLeft);
            if (announce)
            {
                var kindSignal = phaseKind switch { PhaseKind.Focus => FocusSignal, PhaseKind.Break => BreakSignal, _ => LongBreakSignal };
                // バックエンドが、プロンプトの「25 分」「5 分」「4 回」と、今日終えた集中の回数に埋める値。
                var arguments = $" focus={Mathf.RoundToInt(p.focusMinutes)} rest={Mathf.RoundToInt(p.breakMinutes)} cycles={p.cycles}{work.SignalArguments(resting: phaseKind != PhaseKind.Focus)}";
                asked = announceStart && work.Current == null;
                if (announceStart) pendingSignal = StartSignal + arguments;
                else pendingSignal = kindSignal + arguments + (phaseKind == PhaseKind.Focus ? "" : $" done={DoneToday}") + (phaseKind == PhaseKind.LongBreak ? " ends=1" : "");
                announceStart = false;
            }
            Debug.Log($"[AvatarRoutine] ポモドーロのフェーズ {index}（{phaseKind}、残り {phaseLeft:F0} 秒）: {current}");
        }

        // フェーズが替わったことを、アバターが話して知らせる。会話の途中なら、会話が終わってから送る。離席で止めた集中の合図は、人が戻ってから送る。
        void SendPendingSignal()
        {
            if (pendingSignal == null || PomodoroPaused || work.Sending || dialogProcessor.Status != DialogProcessor.DialogStatus.Idling) return;
            Debug.Log($"[AvatarRoutine] 合図を送る: {pendingSignal}");
            var signal = pendingSignal;
            pendingSignal = null;
            if (signal.Contains(" level=")) work.LevelAnnounced();
            (settle, replying) = (true, false);
            // 利用者の吹き出しが出ないので、返答の吹き出しを新しく作るよう、画面に先に知らせる（ProactiveSpeech.Speak と同じ）。
            screen.BeginAvatarMessage();
            aiAvatar.GetComponent<ConversationContextStore>().SendSignal(signal);
        }

        void Save()
        {
            PlayerPrefs.SetFloat(RemainingKey, remaining);
            PlayerPrefs.SetString(ActivityKey, current);
            PlayerPrefs.SetString(LineKey, string.Join(",", new[] { SavedPhase.ToString(), errand ? "1" : "0", stepSeconds.ToString("F1", CultureInfo.InvariantCulture) }.Concat(upcoming)));
            PlayerPrefs.Save();
        }

        long SavedPhase => PomodoroActive ? phaseIndex : -1;

        // 順にする動作の途中でアプリを閉じたとき、残りの動作も続ける。別のフェーズで保存した値か、everyday の候補に無い id なら、戻さない
        // （候補から外した read_stand を、更新前のアプリが保存していることがある）。
        bool RestoreLine()
        {
            var saved = PlayerPrefs.GetString(LineKey, "").Split(',');
            var id = PlayerPrefs.GetString(ActivityKey, "");
            if (saved.Length < 3 || !long.TryParse(saved[0], out var phase) || phase != SavedPhase || saved.Skip(3).Append(id).Any(x => Candidate(x) == null)) return false;
            errand = saved[1] == "1";
            float.TryParse(saved[2], NumberStyles.Float, CultureInfo.InvariantCulture, out stepSeconds);
            foreach (var next in saved.Skip(3)) upcoming.Enqueue(next);
            (current, remaining) = (id, PlayerPrefs.GetFloat(RemainingKey, 0f));
            return true;
        }

        void OnApplicationPause(bool paused)
        {
            if (paused && ready) Save();
        }

        // Loop の間だけ、アクティビティの loopFace（寝顔。Item 74 の e2639 でオーナーが了承）を出す。うとうとの間は、
        // AvatarDoze の表情（emotion_zzZ）を出す。Duration は、ChatdollKit の ModelController.AddIdleFace と同じ float.MaxValue にする
        // （既定の長さでは、FaceController が Neutral に戻す）。
        // AddIdleFace を使わないのは、ChangeIdlingModeAsync を呼んだフレームで表情が替わり、立った姿勢で Intro を始める前に
        // 目を閉じるためである。
        void UpdateFace()
        {
            var want = RestingFace;
            if (want == face) return;
            face = want;
            modelController.FaceController.SetFace(new List<FaceExpression> { face == null ? new FaceExpression("Neutral", 0f, string.Empty) : new FaceExpression(face, float.MaxValue, string.Empty) });
            Debug.Log($"[AvatarRoutine] 表情: {face ?? "Neutral"}");
        }

        // TouchSpeech が、AIAvatar.Chat の直前に呼ぶ。AIAvatar は、返答の間は Mode を Conversation にする（Sleep のまま返答させる API は
        // 無い）ので、タッチの返答だけは、Sleep のモードを出たとみなさない。アクティビティの最中（running）でなければ何もしない。
        public void KeepActivityForTouchReply()
        {
            if (!running) return;
            keepActivity = keepReplying = true;
            replyStarted = false;
            keptAt = Time.unscaledTime;
            Debug.Log($"[AvatarRoutine] タッチの返答の間、{current} を続ける");
        }

        // 利用者が声で話したとき（SpeechAnalyzer の turn）に呼ぶ。次の Update で、いままでどおり Sleep のモードを出る処理をする。
        public void ReleaseKeptActivity()
        {
            (settle, asked, replying) = (asked, false, false);
            if (!keepActivity) return;
            keepActivity = false;
            Debug.Log("[AvatarRoutine] 声で話しかけられたので、タッチの返答のための継続を外す");
        }

        // 寝ている相手に触れられたとき、sleep を終えて次のアクティビティへ移る（話しかけたときの finishOnWake と同じ。Outro で起きて立つ）。
        // ポモドーロ中は、アクティビティをフェーズが決めるので移らない（false を返す）。
        public bool WakeFromTouch()
        {
            if (!running || PomodoroActive || Candidate(current)?.finishOnWake != true) return false;
            doze.Wake();
            Draw();
            Save();
            Debug.Log($"[AvatarRoutine] 触れられて起きた。次は {current}（{remaining:F0} 秒）");
            Apply();
            return true;
        }

        // いま出すべき表情。AvatarTouch が、反応の表情が終わったあとに戻す先にも使う（タップで寝顔が外れたままになる不具合、Item 88）。
        public string RestingFace
        {
            get
            {
                var want = doze.Face ?? (activity.CurrentPhase == AvatarActivity.Phase.Loop || activity.EnteringLoop ? activity.Current.loopFace : null);
                return string.IsNullOrEmpty(want) ? null : want;
            }
        }

        // 夜（QuietHours）の判定。時間帯を出るたびに、境目の幅を引き直す。
        sealed class QuietState
        {
            float startOffset;
            float endOffset;
            bool was;

            public void Draw()
            {
                startOffset = QuietHours.DrawOffset(QuietHours.MarginMinutes);
                endOffset = QuietHours.DrawOffset(QuietHours.MarginMinutes);
            }

            public bool Now()
            {
                var inQuiet = QuietHours.Contains(DateTime.Now, QuietHours.StartHour, QuietHours.EndHour, startOffset, endOffset);
                if (was && !inQuiet) Draw();
                was = inQuiet;
                return inQuiet;
            }
        }
    }
}
