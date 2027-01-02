using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.LLM.AIAvatarKit;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace SrdCompanion
{
    // リマインダーとタイマー（Item 85）の時刻のチェックと合図。バックエンドからアプリへ送る経路は無く、アプリが要求してバックエンドが答えるだけなので
    // （自発的な発話の ProactiveSpeech と同じ）、GET /reminders で一覧を取得し、端末の時計で時刻をチェックして、AIAvatar.Chat("$reminder ...") を送る。
    // バックエンド（server.py の replace_proactive_signal）が、この合図を reminder.md の本文に置き換えて LLM に渡す。
    // 話さない時間帯、ポモドーロの集中、sleepAfter は見ない。利用者が時刻を指定した依頼なので、iOS の時計のアラームや Alexa のリマインダーと同じく、
    // 時刻どおりに話す。登録、一覧、取り消しは、バックエンドの Claude のツール（reminder_add など）で、会話で行う。
    // 既製品の AIAvatar と ChatdollKit には、時刻に話す機能が無い（調べた範囲）ので、時刻のチェックだけを自前にする。
    public sealed class ReminderClock : MonoBehaviour
    {
        [Serializable]
        public sealed class Reminder
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("text")] public string Text;
            [JsonProperty("rrule")] public string Rrule;
            [JsonProperty("next_at")] public long NextAt;
            [JsonProperty("last_fired_at")] public long? LastFiredAt;
            // 一覧を取得した時点で next_at を過ぎていたときの、直近の予定の時刻（何回も過ぎていれば最後の回）。取得のあとに過ぎた回は入らない。
            [JsonProperty("due_at")] public long? DueAt;
            // 一覧を取得した時点で、これから先の予定の時刻（早い順）。ローカル通知の予約と、取得のあとに時刻が来たことの検出に使う。
            [JsonProperty("upcoming")] public List<long> Upcoming = new();
        }

        // 話す 1 回分。
        sealed class Telling
        {
            public Reminder Reminder;
            public long Due;
            public bool Repeat;
            public string Signal;
            // 合図を送った時点の、吹き出しの数と時刻。
            public int Messages;
            public float SentAt;
            public bool Started;
        }

        // 伝えられなかった回を話し直すまでの秒と、合図を送る回数の上限。上限に達したら、通知センターに残す。
        const float RetellSeconds = 10f;
        const int MaxAttempts = 3;
        // 利用者が話している間は合図を待つ。テレビの声が続いても鳴るよう、待つのは長くてもこの秒数にする。
        const float HoldSeconds = 30f;

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] AIAvatarKitService service;
        [SerializeField] CompanionScreen screen;
        // 起動時の合図の判断と、人の状態（ELF-MN1 の顔の追跡）を受ける。
        [SerializeField] ProactiveSpeech presence;
        // ローカル通知のタイトル（キャラの名前）。
        [SerializeField] string notificationTitle = "IMERIS";
        [SerializeField] float requestTimeoutSeconds = 10f;

        List<Reminder> reminders = new();
        // 一覧を 1 回でも取得できたか（失敗しても、最初の取得が終わったら true）。起動時の合図が、期限の過ぎた登録を待つのに使う。
        public bool Loaded { get; private set; }
        public bool HasDue => reminders.Any(IsDue);
        bool busy;
        // 取得に失敗した直後は、毎フレームはリトライしない。
        float retryAt;
        bool wasIdling = true;
        // この起動で合図を送った回（id:予定の時刻）。バックエンドが保存に失敗しても、同じ回を送り続けない。
        readonly HashSet<string> sent = new();
        // 人がいない間に過ぎて、話した回。人が来たときに、もう 1 回だけ話す。戻る前にアプリを開き直しても話せるよう、PlayerPrefs に残す。
        List<Telling> missed = new();
        // この起動で、一覧を取得できたか。
        bool fetchedOnce;
        const string MissedKey = "SrdCompanion.MissedReminders";
        // バックエンドが、話し終えた 1 回きりの登録を残す秒数（reminders.py の FIRED_KEEP_SECONDS）。過ぎると、話す内容を取得できない。
        const long MissedKeepSeconds = 24 * 60 * 60;
        // 合図を送って、返答の声が鳴り始めるのを待っている回。
        Telling telling;
        // 合図を送った回数（キーは sent と同じ）。
        readonly Dictionary<string, int> attempts = new();
        // まだ話していない登録に、戻している途中の回。
        readonly List<Telling> reopening = new();
        float? heldSince;
        bool arrived;
        // 通知の許可を求める時機。システムが覚えているので、求めるのはこの起動で 1 回だけにする（許可済みや拒否済みなら、何も出ない）。
        bool authorizationPending;
        bool authorizationAsked;

        void Start()
        {
            presence.Arrived += OnArrived;
            try
            {
                missed = JsonConvert.DeserializeObject<List<Telling>>(PlayerPrefs.GetString(MissedKey, "[]")) ?? missed;
            }
            catch (JsonException e)
            {
                Debug.LogWarning($"[ReminderClock] 保存した再通知を読めなかった: {e.GetType().Name}");
            }
            // アプリを開き直してから最初に顔を追跡できたときは、Arrived が発生しないので、Absent が false なら話す。
            arrived = missed.Count > 0;
            // AIAvatar が Awake で入れた処理は残したまま重ねる（WaitingVoice と同じ）。
            var previousRequest = dialogProcessor.OnRequestRecievedAsync;
            dialogProcessor.OnRequestRecievedAsync = (text, payloads, token) =>
            {
                if (telling != null && text != telling.Signal) NoteUntold("ほかの要求が始まった");
                return previousRequest?.Invoke(text, payloads, token) ?? UniTask.CompletedTask;
            };
            RefreshAsync().Forget();
        }

        void OnDestroy()
        {
            if (presence != null) presence.Arrived -= OnArrived;
        }

        // 前面に戻ったときも取得する（アプリを開いたときと同じ。バックグラウンドの間に過ぎた分を、話す）。
        void OnApplicationPause(bool paused)
        {
            if (!paused) RefreshAsync().Forget();
            else NotifyPending();
        }

        // 時刻が来たのに声がまだ鳴っていない回を、通知センターに残す。時刻を過ぎた回はローカル通知の予約に入らないので、バックグラウンドへ移ると、
        // 声も通知も出ない。あとで話せたときは、Tell が通知を消す。
        void NotifyPending()
        {
            var pending = reminders.Where(IsDue).Concat(reopening.Select(t => t.Reminder));
            if (telling != null) pending = pending.Append(telling.Reminder);
            foreach (var reminder in pending.ToArray()) ReminderNotifications.NotifyNow(reminder.Id, notificationTitle, reminder.Text);
        }

        void OnArrived() => arrived = true;

        // 端末の時計で、時刻が来た直近の回。一覧を取得するのは、アプリを開いたときと、キャラが話し終えたときなどだけなので、会話の無い間に
        // 時刻が来る回は DueAt に入らない（2027-01-02 に、会話の無い間に時刻が来たタイマーが、次に会話するまで鳴らなかった）。
        static long? DueNow(Reminder reminder)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (var i = reminder.Upcoming.Count - 1; i >= 0; i--)
            {
                if (reminder.Upcoming[i] <= now) return reminder.Upcoming[i];
            }
            return reminder.DueAt;
        }

        bool IsDue(Reminder reminder)
        {
            return DueNow(reminder) is { } due && due != reminder.LastFiredAt && !sent.Contains(Key(reminder.Id, due));
        }

        static string Key(string id, long due) => $"{id}:{due}";

        async UniTask<List<Reminder>> FetchAsync()
        {
            using var request = UnityWebRequest.Get(service.BaseUrl.TrimEnd('/') + "/reminders");
            request.SetRequestHeader("Authorization", $"Bearer {service.ApiKey}");
            request.timeout = Mathf.CeilToInt(requestTimeoutSeconds);
            await request.SendWebRequest();
            return JsonConvert.DeserializeObject<List<Reminder>>(request.downloadHandler.text) ?? new List<Reminder>();
        }

        // 一覧を取得して、ローカル通知を予約し直す。登録の直後を拾うため、キャラが話し終えるたびにも呼ぶ。
        async UniTask<bool> RefreshAsync()
        {
            if (busy) return false;
            busy = true;
            try
            {
                Apply(await FetchAsync());
                return true;
            }
            catch (Exception e)
            {
                // 通信できないときは、前に取得した一覧のまま続ける。会話の文は含まないので、メッセージをそのまま出す。
                Debug.LogWarning($"[ReminderClock] 一覧を取得できなかった: {e.Message}");
                return false;
            }
            finally
            {
                Loaded = true;
                busy = false;
            }
        }

        void Apply(List<Reminder> fetched)
        {
            reminders = fetched;
            fetchedOnce = true;
            Debug.Log($"[ReminderClock] 一覧を取得した（{fetched.Count} 件、期限の過ぎた分 {fetched.Count(IsDue)} 件）");
            ReminderNotifications.Reschedule(fetched, notificationTitle);
            // 許可は、1 件以上が返ったときに求める。アプリを開いた直後には求めない（Update が、キャラが話し終えたあとに求める）。
            if (fetched.Count > 0 && !authorizationAsked) authorizationPending = true;
        }

        async UniTask RequestAuthorizationAsync()
        {
            authorizationPending = false;
            authorizationAsked = true;
            await ReminderNotifications.EnsureAuthorizationAsync();
            // 許可を求める前に予約した通知を、許可のあとの状態で予約し直す。
            ReminderNotifications.Reschedule(reminders, notificationTitle);
        }

        void Update()
        {
            var idling = dialogProcessor.Status == DialogProcessor.DialogStatus.Idling;
            if (idling && !wasIdling)
            {
                // キャラが話し終えた。この会話で登録、取り消しがあったかもしれない。
                RefreshAsync().Forget();
            }
            wasIdling = idling;
            if (!idling) heldSince = null;
            if (telling != null) Watch(idling);
            if (telling != null || !idling || !presence.Ready || busy || Time.unscaledTime < retryAt) return;
            if (authorizationPending)
            {
                RequestAuthorizationAsync().Forget();
                return;
            }
            // 人が来たとき、人がいなくて話した分を、「さっきの件」としてもう 1 回だけ話す。
            // 同じ登録の新しい回の時刻が来ていたら、先にそれを話す（Tell が、古い回を消す）。
            if (arrived && missed.Count > 0 && !presence.Absent && !reminders.Any(r => IsDue(r) && missed.Any(t => t.Reminder.Id == r.Id)))
            {
                var again = missed[0];
                missed.RemoveAt(0);
                if (missed.Count == 0) arrived = false;
                // 繰り返しの登録が一覧に無ければ、取り消されている。1 回きりの登録は、話したあと一覧に出ないので、確認できない。
                var cancelled = fetchedOnce && !string.IsNullOrEmpty(again.Reminder.Rrule) && reminders.All(r => r.Id != again.Reminder.Id);
                if (!cancelled && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - again.Due < MissedKeepSeconds) Tell(again);
                else
                {
                    if (cancelled) ReminderNotifications.RemoveDelivered(again.Reminder.Id);
                    SaveMissed();
                }
                return;
            }
            if (missed.Count == 0) arrived = false;
            var due = reminders.FirstOrDefault(IsDue);
            if (due == null) heldSince = null;
            else if (!HoldForUser()) SpeakDueAsync(due).Forget();
        }

        // 利用者が話している途中に送ると、返答が利用者の声に重なるか、返答の前に止まる。
        bool HoldForUser()
        {
            if (!presence.HeardRecently)
            {
                heldSince = null;
                return false;
            }
            heldSince ??= Time.unscaledTime;
            return Time.unscaledTime - heldSince < HoldSeconds;
        }

        async UniTask SpeakDueAsync(Reminder due)
        {
            // 取り消しは、AIAvatarKit にも ChatdollKit にも、送った要求を止める手段が無い（pipeline.py は on_before_llm のあと必ず LLM を呼ぶ）。
            // 送る直前に一覧を取得し直して、取り消し済みの合図を送らない。
            busy = true;
            try
            {
                Apply(await FetchAsync());
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ReminderClock] 送る前の確認で一覧を取得できなかった。30 秒後にやり直す: {e.Message}");
                retryAt = Time.unscaledTime + 30f;
                return;
            }
            finally
            {
                busy = false;
            }
            var current = reminders.FirstOrDefault(r => r.Id == due.Id && IsDue(r));
            // 確認している間に、会話が始まっていたら、会話が終わってから送る。
            if (current == null || dialogProcessor.Status != DialogProcessor.DialogStatus.Idling || HoldForUser()) return;
            var dueAt = DueNow(current).Value;
            sent.Add(Key(current.Id, dueAt));
            Tell(new Telling { Reminder = current, Due = dueAt });
        }

        void Tell(Telling target)
        {
            var id = target.Reminder.Id;
            var away = !target.Repeat && presence.Absent;
            var late = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - target.Due);
            target.Signal = $"$reminder id={id} due={target.Due} {(target.Repeat ? "repeat=1" : $"late={late}")}{(away ? " away=1" : "")}{presence.PresenceArguments}";
            target.Messages = screen.State.Conversation.Count;
            target.SentAt = Time.unscaledTime;
            target.Started = false;
            // 同じ登録の予定の時刻が 2 回以上過ぎたら、最後の回だけを話す。
            if (!target.Repeat && missed.RemoveAll(t => t.Reminder.Id == id) > 0) SaveMissed();
            if (away)
            {
                // 人がいないので、通知センターに残し、人が来たときにもう 1 回話す。もう 1 回話すので、いまの回が鳴ったかは確認しない。
                missed.Add(new Telling { Reminder = target.Reminder, Due = target.Due, Repeat = true });
                SaveMissed();
                ReminderNotifications.NotifyNow(id, notificationTitle, target.Reminder.Text);
            }
            else
            {
                telling = target;
                ReminderNotifications.RemoveDelivered(id);
            }
            Speak(target.Signal);
        }

        // 合図を送った再通知は、返答の声が鳴るまで PlayerPrefs から消さない。
        void SaveMissed()
        {
            PlayerPrefs.SetString(MissedKey, JsonConvert.SerializeObject(telling is { Repeat: true } ? missed.Prepend(telling) : missed));
            PlayerPrefs.Save();
        }

        // 送った合図の返答の声が鳴ったかを確認する。ChatdollKit の SpeechController.Say は、吹き出しを増やす OnSayStart を音声合成の前に呼ぶので、
        // 吹き出しが増えただけでは、鳴ったとみなさない。
        void Watch(bool idling)
        {
            if (screen.State.Conversation.Count > telling.Messages && aiAvatar.ModelController.SpeechController.AudioSource.isPlaying)
            {
                var repeated = telling.Repeat;
                telling = null;
                if (repeated) SaveMissed();
                return;
            }
            // Chat を呼んだ直後の数フレームは、DialogProcessor がまだ Idling のことがある（AvatarRoutine と同じ）。
            if (!idling) telling.Started = true;
            else if (telling.Started || Time.unscaledTime - telling.SentAt > RetellSeconds) NoteUntold("返答の声が鳴らずに終わった");
        }

        void NoteUntold(string reason)
        {
            var target = telling;
            telling = null;
            retryAt = Time.unscaledTime + RetellSeconds;
            var key = $"{Key(target.Reminder.Id, target.Due)}{(target.Repeat ? ":repeat" : "")}";
            var count = attempts[key] = attempts.GetValueOrDefault(key) + 1;
            Debug.LogWarning($"[ReminderClock] 伝える前に止まった（{reason}、{count} 回目）。{(count < MaxAttempts ? "話し直す" : "通知センターに残す")}: id={target.Reminder.Id} due={target.Due}");
            if (count >= MaxAttempts)
            {
                ReminderNotifications.NotifyNow(target.Reminder.Id, notificationTitle, target.Reminder.Text);
                if (target.Repeat) SaveMissed();
            }
            else if (target.Repeat)
            {
                // 人がいる間に、もう一度話す。
                missed.Add(target);
                arrived = true;
            }
            else
            {
                reopening.Add(target);
                ReopenAsync(target).Forget();
            }
        }

        // バックエンドは、合図を受けた時点で話したと保存する。声が鳴らなかったことを伝えて、まだ話していない登録に戻してもらう。
        // 戻した登録は、一覧に出て、取り消しもでき、アプリを開き直しても残る。
        async UniTask ReopenAsync(Telling target)
        {
            // 止めた合図の保存より先に届かないよう、少し待つ。
            await UniTask.Delay(TimeSpan.FromSeconds(1), ignoreTimeScale: true, cancellationToken: destroyCancellationToken);
            while (true)
            {
                try
                {
                    using var request = new UnityWebRequest($"{service.BaseUrl.TrimEnd('/')}/reminders/{target.Reminder.Id}/untold", "POST", new DownloadHandlerBuffer(), new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { due = target.Due }))));
                    request.SetRequestHeader("Content-Type", "application/json");
                    request.SetRequestHeader("Authorization", $"Bearer {service.ApiKey}");
                    request.timeout = Mathf.CeilToInt(requestTimeoutSeconds);
                    await request.SendWebRequest().WithCancellation(destroyCancellationToken);
                    break;
                }
                catch (UnityWebRequestException e) when (e.ResponseCode == 404)
                {
                    // 止めたあとの会話で、取り消された。
                    reopening.Remove(target);
                    return;
                }
                catch (UnityWebRequestException e)
                {
                    Debug.LogWarning($"[ReminderClock] 伝えていないことを保存できなかった。30 秒後にやり直す: {e.Message}");
                }
                await UniTask.Delay(TimeSpan.FromSeconds(30), ignoreTimeScale: true, cancellationToken: destroyCancellationToken);
            }
            await UniTask.WaitWhile(() => busy, cancellationToken: destroyCancellationToken);
            sent.Remove(Key(target.Reminder.Id, target.Due));
            while (!await RefreshAsync()) await UniTask.Delay(TimeSpan.FromSeconds(30), ignoreTimeScale: true, cancellationToken: destroyCancellationToken);
            reopening.Remove(target);
        }

        void Speak(string signal)
        {
            // 内容は会話の文なので、ログには ID と時刻だけを出す。
            Debug.Log($"[ReminderClock] 合図を送る: {signal}");
            screen.BeginAvatarMessage();
            aiAvatar.GetComponent<ConversationContextStore>().SendSignal(signal);
        }
    }
}
