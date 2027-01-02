using System;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.LLM.AIAvatarKit;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using SRD.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace SrdCompanion
{
    // 利用者の発話が無い間に、キャラが自分から話す（Item 79）。Open-LLM-VTuber の Proactive Speak（AI の状態が IDLE になってから
    // 一定の秒数が経つと合図を送り、返答が終わるたびに数え直す）と、Amica の Amica Life の sleep（最後の入力から一定の秒数が
    // 経つと自発的な動作を止める）に倣う。合図は AIAvatar.Chat("$proactive") で送る。"$" で始まる要求は、ChatdollKit の
    // BackgroundRequestPrefix により、利用者の吹き出しが出ない。バックエンド（server.py の replace_proactive_signal）が、
    // この合図を、話題ごとのプロンプトに置き換えて LLM に渡す。
    // 既製品の AIAvatar には、利用者の発話が無い間に話しかける機能が無い（調べた範囲では、Mode の Sleep は動作の切り替えだけ）ので、
    // 数える処理だけを自前にする。
    // 短い間隔（120〜240 秒）の合図 $proactive に加えて、長い間隔（60〜120 分）の合図 $proactive_long も送る（Item 79）。
    public sealed class ProactiveSpeech : MonoBehaviour
    {
        // 合図の文字列。server.py の PROACTIVE_SIGNAL と PROACTIVE_LONG_SIGNAL と同じ値にする。
        const string Signal = "$proactive";
        const string LongSignal = "$proactive_long";
        const string StartupSignal = "$proactive_startup";
        // 最後の利用者の発話の時刻（UTC の ticks）。前回の会話からの経過時間を、起動時の合図に付けるために保存する。
        const string LastSpeechKey = "ProactiveSpeech.LastUserSpeechUtcTicks";
        // AvatarReady のあと、リスナーが設定した姿勢と配置が描画に反映されるまで待つフレーム数。
        const int FramesAfterReady = 3;

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] PortraitSRDManager srdManager;
        [SerializeField] CompanionScreen screen;
        // ポモドーロの集中の間は、合図を送らない（Item 82。Focus Friend の豆は、集中の間は話さずに編み物をする）。
        [SerializeField] AvatarRoutine routine;
        // リマインダー（Item 85）。起動時の合図の前に、時刻を過ぎた登録があるかを聞く。
        [SerializeField] ReminderClock reminders;
        // 最後に顔を追跡できてから、この秒の間は人がいるとみなす。AITuberKit の presence（usePresenceDetection.ts）の
        // presenceDepartureTimeout の既定値 7 秒。顔を一瞬見失ったときに「いない」とみなさないための値で、発話の間隔ではないので、
        // ランダムな幅は持たせない。
        [SerializeField] float presenceTimeout = 7f;
        // 顔の追跡が途切れていた時間（最後の true から、次の true まで）がこの秒以上のときだけ、人が「来た」とみなす。Windows 11 の
        // Presence sensing（Lock on leave）は、Present から NotPresent に変わったあと、利用者が選んだ timeout（文書の例は 2 分）が経ってから
        // lock する。前にいる間の途切れは、顔の向きなどで数秒〜数十秒起きる（実機のログで最長 44 秒）ので、120 秒で吸収する。
        [SerializeField] float arrivalAbsence = 120f;
        // 時間は、どれもオーナーの「時間周りはランダム性を持たせろ」により、一様乱数で引く（UnityEngine.Random.Range）。
        // 短い間隔: Idling が続いてから合図を送るまでの秒。最小値は伺か（sanajk）の既定値 120 秒。部屋に置くデスクトップマスコットと
        // 同じ使い方のため、配信向けの Open-LLM-VTuber（5 秒）と AITuberKit（30 秒）の値は使わない。幅は、SillyTavern の
        // Extension-Idle（randomTime）と astrbot_proactive_reply が、どちらも最大値を最小値の 2 倍にしているのに倣う。数え直すたびに引き直す。
        [SerializeField] float intervalMin = 120f;
        [SerializeField] float intervalMax = 240f;
        // 最後の利用者の発話からこの秒が経ったら、短い間隔の合図を送らない。最小値は ChatdollKit の LLMServiceBase.contextTimeout
        // （600 秒）。利用者が話すたびに引き直す。
        [SerializeField] float sleepAfterMin = 600f;
        [SerializeField] float sleepAfterMax = 1200f;
        // 長い間隔（astrbot_proactive_reply の random_interval に倣う）。キャラが話し終えるたびに、次に話す時刻を引き直す。
        [SerializeField] float longIntervalMinSeconds = 3600f;
        [SerializeField] float longIntervalMaxSeconds = 7200f;
        // 話さない時間帯（astrbot_proactive_reply の sleep_hours の既定値 22:00-8:00）。境目は、オーナーの指示で、
        // 開始と終了のそれぞれに ±quietMarginMinutes 分の幅を持たせる（調べた実装は、どれも固定の時刻で、幅の手本が無い）。
        // 幅は引き直すと境目が動いて、時間帯の途中で外れるので、時間帯を出るたびに引き直す。
        [SerializeField] bool quietEnabled = true;
        [SerializeField] int quietStartHour = QuietHours.StartHour;
        [SerializeField] int quietEndHour = QuietHours.EndHour;
        [SerializeField] float quietMarginMinutes = QuietHours.MarginMinutes;

        // Idling になった時刻（Idling でない間は、毎フレーム現在の時刻に更新して、Idling になった時点から数える）。
        float idleSince;
        float lastUserSpeech;
        float interval;
        float sleepAfter;
        // 最後に利用者の発話（途中結果）を受けた時刻。
        float lastPartial = float.MinValue;
        // 端末の時計で数える。Time.unscaledTime は、アプリがバックグラウンドにいる間に進まない。
        DateTime nextLong;
        bool wasIdling = true;
        // SRDManagerBase.OnFaceTrackStateEvent が true を通知した最後の時刻。
        float lastFaceTracked = float.MinValue;
        bool? wasPresent;
        // 人の状態を LLM に渡すための記録（ELF-MN1 に接続している間だけ）。接続が変わるたびに数え直す。
        // 起動時の発話（オーナーの「起動した瞬間ではなくモデルのレンダリングとか全部完了したタイミングね」）。AvatarBootstrap.AvatarReady の
        // 全リスナー（姿勢、視線、配置、服、ELF-MN1 の構図）が済んでから、数フレーム待って 1 回だけ送る。それまでは、短い間隔も長い間隔も送らない。
        bool avatarReady;
        bool startupPending;
        int readyFrame;
        DateTime lastUserSpeechUtc;
        bool hasLastUserSpeech;
        bool wasConnected;
        // 人が来た（顔の追跡が arrivalAbsence 以上途切れて戻った）時刻。
        float presentSince;
        // 人が来る前にいなかった秒（最後に顔を追跡できてから、戻るまで）。接続してから最初の顔では分からないので -1 にして、合図に付けない。
        float lastAbsentSeconds = -1f;
        bool wasQuiet;
        float quietStartOffset;
        float quietEndOffset;

        // ReminderClock が、時刻どおりのリマインダーを話してよい時点（起動時の合図の判断が済んだあと）か。
        public bool Ready => avatarReady && !startupPending;
        // ELF-MN1 に接続していて、顔の追跡が presenceTimeout を超えて途切れている。接続していない間は、人がいるものとして扱う。
        public bool Absent { get; private set; }
        // 人が来た（顔の追跡が arrivalAbsence 以上途切れて戻った）。ReminderClock が、人がいない間に過ぎたリマインダーの再通知に使う。
        public event Action Arrived;
        // 利用者の発話の途中結果を、直前まで受けていたか。
        public bool HeardRecently => Time.unscaledTime - lastPartial < 3f;
        bool connectedNow;
        float connectedAt;
        // 最後に人がいると分かって（ELF-MN1 が顔を見つけたか、話したか、触れて）からの秒。接続していない間は、離席が分からないので 0。
        // 離席の間に ELF-MN1 を外したら、外した人がいる（実機の 2026-12-23〜25 の 1519 行に、離席の間にひとりでに切れたことは無い）。
        public float SecondsSinceSeen => connectedNow ? Time.unscaledTime - Mathf.Max(lastFaceTracked, lastUserSpeech) : 0f;
        // ELF-MN1 が人を見つけられずにいる秒。
        public float SecondsUnseen => Mathf.Min(SecondsSinceSeen, Time.unscaledTime - connectedAt);

        // 利用者がアバターに触れた（TouchSpeech）。触れた人がいるので、最後の発話から sleepAfter が過ぎて自発的な発話が止まったままに
        // ならないよう、利用者の発話と同じ扱いで時刻を更新する（Item 89）。
        public void NoteUserTouch()
        {
            lastUserSpeech = idleSince = Time.unscaledTime;
            sleepAfter = UnityEngine.Random.Range(sleepAfterMin, sleepAfterMax);
        }

        // 合図に付ける " present=... absent=..."。ELF-MN1 に接続していない間は空。
        public string PresenceArguments => PresenceSuffix(Time.unscaledTime, connectedNow);

        void Start()
        {
            idleSince = lastUserSpeech = Time.unscaledTime;
            interval = UnityEngine.Random.Range(intervalMin, intervalMax);
            sleepAfter = UnityEngine.Random.Range(sleepAfterMin, sleepAfterMax);
            DrawQuietOffsets();
            ArmLong();
            if (long.TryParse(PlayerPrefs.GetString(LastSpeechKey, ""), out var ticks) && ticks > 0)
            {
                lastUserSpeechUtc = new DateTime(ticks, DateTimeKind.Utc);
                hasLastUserSpeech = true;
            }
            listener.NativeEventReceived += OnNativeEvent;
            listener.TurnAccepted += OnTurn;
            srdManager.OnFaceTrackStateEvent ??= new SRDManagerBase.SRDFaceTrackStateEvent();
            srdManager.OnFaceTrackStateEvent.AddListener(OnFaceTrackState);
            Debug.Log($"[ProactiveSpeech] {interval:F0} 秒の無音で話す。最後の発話から {sleepAfter:F0} 秒で止める。長い間隔は {nextLong:HH:mm:ss}。話さない時間帯 {(quietEnabled ? $"{quietStartHour}:00 {quietStartOffset:+0;-0}分 〜 {quietEndHour}:00 {quietEndOffset:+0;-0}分" : "なし")}");
        }

        // AvatarBootstrap.AvatarReady から受ける。SceneBuilder は、このリスナーを AvatarReady の最後に登録する。
        public void OnAvatarReady(GameObject avatar)
        {
            avatarReady = startupPending = true;
            readyFrame = Time.frameCount;
            Debug.Log($"[ProactiveSpeech] アバターの準備が済んだ。{FramesAfterReady} フレーム後に、起動時の合図を送る");
        }

        void OnApplicationPause(bool paused)
        {
            if (paused) SaveLastUserSpeech();
        }

        void OnApplicationQuit()
        {
            SaveLastUserSpeech();
        }

        void SaveLastUserSpeech()
        {
            if (!hasLastUserSpeech) return;
            PlayerPrefs.SetString(LastSpeechKey, lastUserSpeechUtc.Ticks.ToString());
            PlayerPrefs.Save();
        }

        void OnDestroy()
        {
            if (listener != null)
            {
                listener.NativeEventReceived -= OnNativeEvent;
                listener.TurnAccepted -= OnTurn;
            }
            if (srdManager != null && srdManager.OnFaceTrackStateEvent != null) srdManager.OnFaceTrackStateEvent.RemoveListener(OnFaceTrackState);
        }

        // SRDManagerBase.OnFaceTrackStateEvent から、毎フレーム受ける。
        void OnFaceTrackState(bool tracked)
        {
            if (!tracked) return;
            var now = Time.unscaledTime;
            if (lastFaceTracked == float.MinValue)
            {
                // 接続してから最初に顔を追跡できた。接続の前に人がいたかは分からない。アプリを開いた人はすでに前にいるので、
                // 「来た」とみなさない値（arrivalAbsence）から数え、来る前にいなかった秒は付けない。
                presentSince = now - arrivalAbsence;
                lastAbsentSeconds = -1f;
            }
            else
            {
                var gap = now - lastFaceTracked;
                if (gap >= 1f) Debug.Log($"[ProactiveSpeech] 顔の追跡が {gap:F0} 秒途切れた（{(gap >= arrivalAbsence ? "来たとみなす" : "前からいたとみなす")}）");
                if (gap >= arrivalAbsence)
                {
                    presentSince = now;
                    lastAbsentSeconds = gap;
                    Arrived?.Invoke();
                }
            }
            lastFaceTracked = now;
        }

        void DrawQuietOffsets()
        {
            quietStartOffset = QuietHours.DrawOffset(quietMarginMinutes);
            quietEndOffset = QuietHours.DrawOffset(quietMarginMinutes);
        }

        void ArmLong()
        {
            nextLong = DateTime.Now.AddSeconds(UnityEngine.Random.Range(longIntervalMinSeconds, longIntervalMaxSeconds));
        }

        bool InQuiet(DateTime now)
        {
            return quietEnabled && QuietHours.Contains(now, quietStartHour, quietEndHour, quietStartOffset, quietEndOffset);
        }

        // 利用者が話している間に合図を送らないよう、SpeechAnalyzer の途中結果（partial）と、話し終えたとみなした文（turn）を見る。
        // 空の partial は区切りの合図。句読点だけの文は、物音から認識したものなので、発話とみなさない（ビルド 825 で、深夜に止めていた
        // 自発的な発話が、物音から認識した句読点で再開した）。
        void OnNativeEvent(SrdSpeechEvent e)
        {
            if ((e.kind != "partial" && e.kind != "turn") || SpeechAnalyzerListener.WordLength(e.text) == 0) return;
            lastPartial = idleSince = Time.unscaledTime;
        }

        // 止めた発話の再開と、最後の発話の時刻は、返答のエコーを除き、AIAvatar に渡した文だけで決める。止めている間は、物音から認識した疑いの
        // ある文でも再開しない（ビルド 825 で、深夜に物音の文で再開した）。ウェイクワードのモードの文は、呼ばれたあとの文なので、疑わない。
        void OnTurn(string text)
        {
            if (SpeechAnalyzerListener.WordLength(text) == 0) return;
            var wasSleeping = Time.unscaledTime - lastUserSpeech >= sleepAfter;
            if (wasSleeping && listener.TurnLikelyNoise && !listener.WakeWordMode)
            {
                Debug.Log("[ProactiveSpeech] 物音から認識した疑いのある文なので、自発的な発話を再開しない");
                return;
            }
            lastUserSpeech = Time.unscaledTime;
            lastUserSpeechUtc = DateTime.UtcNow;
            hasLastUserSpeech = true;
            // 話し終えた文（turn）の時点でも保存する。強制終了で OnApplicationPause が来ないことがあるため。
            SaveLastUserSpeech();
            sleepAfter = UnityEngine.Random.Range(sleepAfterMin, sleepAfterMax);
            if (wasSleeping) Debug.Log("[ProactiveSpeech] 利用者が話したので、自発的な発話を再開する");
        }

        // server.py の PROACTIVE_SIGNAL_PATTERN が読む " present=<人が来てからの秒> absent=<来る前にいなかった秒>"。人が来たのか、前から
        // いたのかを、LLM に伝える（オーナーの「人が今来たのか、元からいたのか」）。ELF-MN1 に接続していない間は、人の検出が無いので付けない。
        string PresenceSuffix(float now, bool connected)
        {
            if (!connected) return "";
            var text = $" present={Mathf.RoundToInt(now - presentSince)}";
            return lastAbsentSeconds >= 0f ? text + $" absent={Mathf.RoundToInt(lastAbsentSeconds)}" : text;
        }

        // 合図を送る。利用者の吹き出しが出ないので、返答の吹き出しを新しく作るよう、画面に先に知らせる。
        // 話し始めると行動をやめて立つので、いましている行動を先に読み、" act=<id>" で付ける。LLM が、していないことを話さないようにするため
        // （オーナーの「まるで実態とあってない嘘ばかりついてるんだが」）。proactive.py の ACTIVITY_LINES が、この id を文にする。行動が決まらない間（Doing が null）は付けない。
        void Speak(string signal)
        {
            if (routine != null && routine.Doing is { } doing) signal += $" act={doing}";
            Debug.Log($"[ProactiveSpeech] 合図: {signal}");
            screen.BeginAvatarMessage();
            aiAvatar.GetComponent<ConversationContextStore>().SendSignal(signal);
        }

        // 「そっとしておいて」「回数を減らして」と頼まれている間は、合図を送らない。送ると、返事が無言でも、行動をやめて立つ。
        async UniTaskVoid SpeakIfAllowedAsync(string signal)
        {
            try
            {
                var service = aiAvatar.GetComponent<AIAvatarKitService>();
                using var request = UnityWebRequest.Get($"{service.BaseUrl.TrimEnd('/')}/proactive?user_id={UnityWebRequest.EscapeURL(service.User)}");
                request.SetRequestHeader("Authorization", $"Bearer {service.ApiKey}");
                request.timeout = 5;
                await request.SendWebRequest();
                if (JObject.Parse(request.downloadHandler.text).Value<bool>("speaks") == false)
                {
                    Debug.Log("[ProactiveSpeech] 利用者の頼みで、合図を送らない");
                    return;
                }
            }
            catch (Exception e)
            {
                // 頼みは、バックエンドが合図を受けたときにも守るので、確認できなくても送る。
                Debug.LogWarning($"[ProactiveSpeech] 話してよいかを確認できなかったので、合図を送る: {e.Message}");
            }
            // 確認している間に、会話か、集中か、踊りが始まっていたら送らない。
            var now = Time.unscaledTime;
            if (this == null || dialogProcessor.Status != DialogProcessor.DialogStatus.Idling || now - lastPartial < 3f) return;
            if (routine != null && (routine.Focusing || routine.Dancing))
            {
                // 長い間隔は、確認の前に次の予定（1〜2 時間後）を引いているので、過ぎた予定に戻し、集中か踊りが終わってから送る。
                if (signal == LongSignal) nextLong = DateTime.Now;
                return;
            }
            Speak(signal + PresenceSuffix(now, connectedNow));
        }

        void Update()
        {
            var now = Time.unscaledTime;
            var clock = DateTime.Now;
            var inQuietTime = InQuiet(clock);
            if (wasQuiet && !inQuietTime)
            {
                DrawQuietOffsets();
                Debug.Log($"[ProactiveSpeech] 話さない時間帯を出た。次の境目 開始 {quietStartOffset:+0;-0}分、終了 {quietEndOffset:+0;-0}分");
            }
            wasQuiet = inQuietTime;
            // ELF-MN1 に接続している間は、時間帯の代わりに顔の追跡で人がいるかを見る。接続していない間（端末の画面に表示している間）は、
            // 顔の追跡が無いので、時間帯を使い、人はいるものとして扱う。
            var connected = srdManager.IsConnectionActive;
            var present = !connected || now - lastFaceTracked <= presenceTimeout;
            var quiet = !connected && inQuietTime;
            if (connected && !connectedNow) connectedAt = now;
            connectedNow = connected;
            Absent = connected && !present;
            // 切断したら、次の接続の最初の顔を「接続の前から人がいたかは分からない」ものとして扱う（OnFaceTrackState）。
            if (!connected && wasConnected)
            {
                lastFaceTracked = float.MinValue;
                lastAbsentSeconds = -1f;
            }
            wasConnected = connected;
            if (wasPresent != present)
            {
                if (connected || wasPresent != null) Debug.Log($"[ProactiveSpeech] {(present ? "人がいる" : "人がいない")} {clock:HH:mm:ss}（ELF-MN1 に接続 {connected}）");
                wasPresent = present;
            }
            var idling = dialogProcessor.Status == DialogProcessor.DialogStatus.Idling;
            // キャラが話し終えた（Idling に戻った）ら、長い間隔を数え直す。通常の返答も、自発的な発話も含む。
            if (idling && !wasIdling) ArmLong();
            wasIdling = idling;
            if (!idling)
            {
                idleSince = now;
                return;
            }
            if (listener.SpeakingInWakeWordMode) lastPartial = idleSince = now;
            // 利用者が話している間は送らない。
            if (now - lastPartial < 3f) return;
            if (!avatarReady) return;
            if (startupPending)
            {
                if (Time.frameCount < readyFrame + FramesAfterReady) return;
                // 時刻を過ぎたリマインダーがあれば、起動時の合図の代わりに、ReminderClock がそれを話す。一覧の取得が済むまで待つ。
                if (reminders != null && !reminders.Loaded) return;
                if (reminders != null && reminders.HasDue)
                {
                    startupPending = false;
                    idleSince = now;
                    ArmLong();
                    Debug.Log("[ProactiveSpeech] 時刻を過ぎたリマインダーがあるので、起動時の合図の代わりに、リマインダーを話す");
                    return;
                }
                // 一覧の取得を待つ間に踊り始めたら、踊り終えてから送る。
                if (routine != null && routine.Dancing) return;
                startupPending = false;
                // 前回の会話からの経過時間（アプリを閉じていた間も含む）を、LLM に渡す。記録が無い（初回の起動）ときは付けない。
                var last = hasLastUserSpeech ? $" last={Mathf.Max(0, (int)(DateTime.UtcNow - lastUserSpeechUtc).TotalSeconds)}" : "";
                Debug.Log($"[ProactiveSpeech] 起動時の合図を送る（アバターの準備から {Time.frameCount - readyFrame} フレーム、起動から {now:F1} 秒。人の状態「{PresenceSuffix(now, connected).Trim()}」、前回の会話「{last.Trim()}」）");
                idleSince = now;
                ArmLong();
                Speak(StartupSignal + PresenceSuffix(now, connected) + last);
                return;
            }
            if (routine != null && (routine.Focusing || routine.Dancing))
            {
                // 集中と踊りの間に過ぎた分は、終わってから 1 回だけ送る（長い間隔の予定時刻は、過ぎたままにする）。短い間隔は、集中を出てから数え直す。
                idleSince = now;
                return;
            }
            if (clock >= nextLong && !quiet && present)
            {
                // 話さない時間帯に過ぎた分は、時間帯を出てから、この 1 回だけ話す。
                Debug.Log($"[ProactiveSpeech] 長い間隔が来たので、合図を送る（予定 {nextLong:HH:mm:ss}、現在 {clock:HH:mm:ss}。人の状態「{PresenceSuffix(now, connected).Trim()}」）");
                ArmLong();
                idleSince = now;
                SpeakIfAllowedAsync(LongSignal).Forget();
                return;
            }
            if (now - idleSince < interval) return;
            // 人がいない間は、送らずに待つ（idleSince は進めない）。人がいる状態になったら、すぐ送る。
            if (!present) return;
            idleSince = now;
            interval = UnityEngine.Random.Range(intervalMin, intervalMax);
            if (now - lastUserSpeech >= sleepAfter) return;
            Debug.Log($"[ProactiveSpeech] 無音が続いたので、合図を送る（最後の発話から {now - lastUserSpeech:F0} 秒。次の間隔 {interval:F0} 秒。人の状態「{PresenceSuffix(now, connected).Trim()}」）");
            SpeakIfAllowedAsync(Signal).Forget();
        }
    }
}
