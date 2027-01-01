using System;
using System.Collections.Generic;
using System.Linq;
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
            public int Attempts;
            // 合図を送ったときの、吹き出しの数と時刻。
            public int Messages;
            public float SentAt;
            public bool Started;
        }

        // 伝えられなかった回を話し直すまでの秒と、合図を送る回数の上限。上限に達したら、通知センターに残す。
        const float RetellSeconds = 10f;
        const int MaxAttempts = 3;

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
        // 人がいない間に過ぎて、話した回。人が来たときに、もう 1 回だけ話す。
        readonly Queue<Telling> missed = new();
        // 合図を送って、返答の最初の文が鳴り始めるのを待っている回。
        Telling telling;
        // 最初の文が鳴る前に、利用者が話したか失敗して、伝えられなかった回。バックエンドは、合図を受けた時点で話したと保存するので、
        // 一覧からは消えている。
        readonly Queue<Telling> untold = new();
        bool arrived;
        // 通知の許可を求める時機。システムが覚えているので、求めるのはこの起動で 1 回だけにする（許可済みや拒否済みなら、何も出ない）。
        bool authorizationPending;
        bool authorizationAsked;

        void Start()
        {
            presence.Arrived += OnArrived;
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
        async UniTask RefreshAsync()
        {
            if (busy) return;
            busy = true;
            try
            {
                Apply(await FetchAsync());
            }
            catch (Exception e)
            {
                // 通信できないときは、前に取得した一覧のまま続ける。会話の文は含まないので、メッセージをそのまま出す。
                Debug.LogWarning($"[ReminderClock] 一覧を取得できなかった: {e.Message}");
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
            if (telling != null) Watch(idling);
            if (telling != null || !idling || !presence.Ready || busy || Time.unscaledTime < retryAt) return;
            if (authorizationPending)
            {
                RequestAuthorizationAsync().Forget();
                return;
            }
            // 人が来たとき、人がいなくて話した分を、「さっきの件」としてもう 1 回だけ話す。
            if (arrived && missed.Count > 0 && !presence.Absent)
            {
                var again = missed.Dequeue();
                if (missed.Count == 0) arrived = false;
                Tell(again);
                return;
            }
            if (missed.Count == 0) arrived = false;
            if (untold.Count > 0)
            {
                var again = untold.Dequeue();
                // 繰り返しの登録は、止まったあとの会話で取り消されていたら話さない。1 回きりの登録は、話したと保存済みで、取り消せない。
                if (string.IsNullOrEmpty(again.Reminder.Rrule) || reminders.Any(r => r.Id == again.Reminder.Id)) Tell(again);
                return;
            }
            var due = reminders.FirstOrDefault(IsDue);
            if (due != null) SpeakDueAsync(due).Forget();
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
            if (current == null || dialogProcessor.Status != DialogProcessor.DialogStatus.Idling) return;
            var dueAt = DueNow(current).Value;
            sent.Add(Key(current.Id, dueAt));
            Tell(new Telling { Reminder = current, Due = dueAt });
        }

        void Tell(Telling target)
        {
            var id = target.Reminder.Id;
            var away = !target.Repeat && presence.Absent;
            var late = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - target.Due);
            target.Attempts++;
            target.Messages = screen.State.Conversation.Count;
            target.SentAt = Time.unscaledTime;
            target.Started = false;
            Speak($"$reminder id={id} due={target.Due} {(target.Repeat ? "repeat=1" : $"late={late}")}{(away ? " away=1" : "")}{presence.PresenceArguments}");
            if (away)
            {
                // 人がいないので、通知センターに残し、人が来たときにもう 1 回話す。もう 1 回話すので、いまの回が鳴ったかは確認しない。
                missed.Enqueue(new Telling { Reminder = target.Reminder, Due = target.Due, Repeat = true });
                ReminderNotifications.NotifyNow(id, notificationTitle, target.Reminder.Text);
            }
            else
            {
                telling = target;
                ReminderNotifications.RemoveDelivered(id);
            }
        }

        // 送った合図の返答が、1 文でも鳴ったかを確認する。吹き出しは、返答なら文が鳴り始めたとき、利用者の発言なら要求を送るときに増えるので、
        // 合図のあとの最初の吹き出しが返答なら伝わっている。
        void Watch(bool idling)
        {
            var conversation = screen.State.Conversation;
            if (conversation.Count > telling.Messages)
            {
                if (conversation[telling.Messages].Speaker == CompanionState.Speaker.Avatar) telling = null;
                else NoteUntold("利用者が話した");
                return;
            }
            // Chat を呼んだ直後の数フレームは、DialogProcessor がまだ Idling のことがある（AvatarRoutine と同じ）。
            if (!idling) telling.Started = true;
            else if (telling.Started || Time.unscaledTime - telling.SentAt > RetellSeconds) NoteUntold("返答が鳴らずに終わった");
        }

        void NoteUntold(string reason)
        {
            var target = telling;
            telling = null;
            retryAt = Time.unscaledTime + RetellSeconds;
            var again = target.Attempts < MaxAttempts;
            Debug.LogWarning($"[ReminderClock] 伝える前に止まった（{reason}、{target.Attempts} 回目）。{(again ? "話し直す" : "通知センターに残す")}: id={target.Reminder.Id} due={target.Due}");
            if (again) untold.Enqueue(target);
            else ReminderNotifications.NotifyNow(target.Reminder.Id, notificationTitle, target.Reminder.Text);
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
