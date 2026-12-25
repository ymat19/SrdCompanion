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
    // やることリストと、集中した時間。保存先はバックエンドで、端末には、まだ届いていない集中の時間と、最後に読んだ合計だけを置く。
    // 項目の内容は会話の文なので、ログには ID だけを出す。
    public sealed class WorkLog : MonoBehaviour
    {
        const string QueueKey = "WorkLog.Queue";
        const string TotalKey = "WorkLog.TotalSeconds";
        const string RunningKey = "WorkLog.Running";
        const string AnnouncedLevelKey = "WorkLog.AnnouncedLevel";
        const int TimeoutSeconds = 10;
        const float RetrySeconds = 60f;
        const float SignalWaitSeconds = 3f;
        // これより短く止めた集中は、記録しない。
        const int MinimumStoppedSeconds = 60;
        const int ProgressSeconds = 60;

        public sealed class Todo
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("title")] public string Title;
            [JsonProperty("seconds")] public int Seconds;
        }

        public sealed class Day
        {
            [JsonProperty("date")] public DateTime Date;
            [JsonProperty("seconds")] public int Seconds;
            [JsonProperty("sessions")] public int Sessions;
            [JsonProperty("done")] public int Done;
        }

        sealed class View
        {
            [JsonProperty("todos")] public List<Todo> Todos = new();
            [JsonProperty("current")] public string Current;
            [JsonProperty("days")] public List<Day> Days = new();
        }

        sealed class Focus
        {
            [JsonProperty("started_at")] public long StartedAt;
            [JsonProperty("seconds")] public int Seconds;
            [JsonProperty("todo")] public string Todo;
            // 途中で項目を替えたあとの記録。回数に数えない。
            [JsonProperty("part")] public bool Part;
            // バックエンドが、この記録について前に受け付けた秒。
            [JsonProperty("counted")] public int Counted;
        }

        // いま続いている集中の記録。途中の分も 1 分ごとに送り、「終わった」と話したときの合計に入れる。
        sealed class Running
        {
            public string Phase;
            public long StartedAt;
            public string Todo;
            public bool Part;
            // 記録を始めたときの、フェーズの経過秒。
            public float From;
            public int Sent;
        }

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] AIAvatarKitService service;
        [SerializeField] CompanionScreen screen;
        [SerializeField] ProactiveSpeech proactive;

        View view = new();
        List<Focus> queue = new();
        Running running;
        // バックエンドにまだ届いていない、いまの項目の変更。
        bool currentUnsent;
        string unsentCurrent;
        bool working;
        string praisePending;
        bool busy;
        DialogProcessor.DialogStatus previousStatus;
        float retryAt = float.PositiveInfinity;
        float sendingUntil;

        public event Action Changed;
        // 項目を終えたことを褒める合図を送る直前に呼ぶ。
        public event Action Praising;
        public bool Loaded { get; private set; }
        public IReadOnlyList<Todo> Todos => view.Todos;
        public Todo Current => view.Todos.FirstOrDefault(t => t.Id == view.Current);
        public int TotalSeconds => (Loaded ? view.Days.Sum(d => d.Seconds) : PlayerPrefs.GetInt(TotalKey, 0)) + queue.Sum(f => f.Seconds - f.Counted);
        // 終えたばかりの集中を送っている間。休憩の合図を先に送ると、アバターが、その集中を含まない合計を話す。
        public bool Sending => queue.Count > 0 && Time.unscaledTime < sendingUntil;
        public int Level => WorkLevel.Of(TotalSeconds);
        // ポモドーロの間か（AvatarRoutine が知らせる）。
        public bool Working
        {
            get => working;
            set
            {
                if (working == value) return;
                working = value;
                Changed?.Invoke();
            }
        }

        // 日付ごとの集計に、まだ届いていない集中の時間を足す。
        public Day DayOf(DateTime date)
        {
            var saved = view.Days.FirstOrDefault(d => d.Date.Date == date.Date);
            var waiting = queue.Where(f => DateTimeOffset.FromUnixTimeSeconds(f.StartedAt).LocalDateTime.Date == date.Date).ToArray();
            return new Day { Date = date.Date, Seconds = (saved?.Seconds ?? 0) + waiting.Sum(f => f.Seconds - f.Counted), Sessions = (saved?.Sessions ?? 0) + waiting.Count(f => f.Counted == 0 && !f.Part), Done = saved?.Done ?? 0 };
        }

        public DateTime? FirstDay => view.Days.Count > 0 ? view.Days[0].Date : null;

        void Awake()
        {
            queue = JsonConvert.DeserializeObject<List<Focus>>(PlayerPrefs.GetString(QueueKey, "[]"));
            running = JsonConvert.DeserializeObject<Running>(PlayerPrefs.GetString(RunningKey, "null"));
        }

        void Start() => RefreshAsync().Forget();

        void OnApplicationPause(bool paused)
        {
            if (!paused) RefreshAsync().Forget();
        }

        void Update()
        {
            var status = dialogProcessor.Status;
            if (status != previousStatus)
            {
                // 会話で項目が変わる。話し始めと話し終わりに取得する。話し始めにも取得するのは、褒める声と同時に、終えた項目を画面から消すため。
                if (status is DialogProcessor.DialogStatus.Responding or DialogProcessor.DialogStatus.Idling) RefreshAsync().Forget();
                previousStatus = status;
            }
            if (Time.unscaledTime > retryAt) RefreshAsync().Forget();
            if (praisePending != null && status == DialogProcessor.DialogStatus.Idling)
            {
                Debug.Log($"[WorkLog] 合図を送る: {praisePending}");
                var signal = praisePending;
                praisePending = null;
                proactive.NoteUserTouch();
                Praising?.Invoke();
                screen.BeginAvatarMessage();
                aiAvatar.GetComponent<ConversationContextStore>().SendSignal(signal);
            }
        }

        async UniTask<View> SendAsync(string method, string path, object body = null)
        {
            using var request = new UnityWebRequest(service.BaseUrl.TrimEnd('/') + path, method, new DownloadHandlerBuffer(), null);
            if (body != null)
            {
                request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(body)));
                request.SetRequestHeader("Content-Type", "application/json");
            }
            request.SetRequestHeader("Authorization", $"Bearer {service.ApiKey}");
            request.timeout = TimeoutSeconds;
            await request.SendWebRequest();
            return JsonConvert.DeserializeObject<View>(request.downloadHandler.text) ?? new View();
        }

        // 要求は 1 つずつ送る。並べて送ると、先に出した取得の返事が、あとの変更を上書きする。
        async UniTask<bool> ExchangeAsync(Func<UniTask<View>> send)
        {
            await UniTask.WaitWhile(() => busy);
            busy = true;
            try
            {
                Apply(await send());
                return true;
            }
            catch (Exception e)
            {
                // JSON の例外のメッセージには項目の内容が入りうるので、型だけを出す。
                Debug.LogWarning($"[WorkLog] 通信できなかった: {(e is UnityWebRequestException web ? $"{web.Result} {web.ResponseCode}" : e.GetType().Name)}");
                return false;
            }
            finally
            {
                busy = false;
            }
        }

        public async UniTask<bool> RefreshAsync()
        {
            retryAt = float.PositiveInfinity;
            var succeeded = await ExchangeAsync(async () =>
            {
                View latest = null;
                if (currentUnsent)
                {
                    var id = unsentCurrent;
                    try
                    {
                        latest = await SendAsync("POST", "/work/current", new { todo = id });
                    }
                    catch (UnityWebRequestException e) when (e.ResponseCode is >= 400 and < 500)
                    {
                        // 声で先に終えた項目など。送り直しても受け付けられない。
                    }
                    if (id == unsentCurrent) currentUnsent = false;
                }
                while (queue.Count > 0)
                {
                    try
                    {
                        latest = await SendAsync("POST", "/work/focus", queue[0]);
                    }
                    catch (UnityWebRequestException e) when (e.ResponseCode == 422)
                    {
                        // 送り直しても受け付けられない値なので、残りの記録を止めないよう破棄する。
                        Debug.LogWarning($"[WorkLog] 集中の記録を受け付けられなかった（{queue[0].Seconds} 秒）");
                    }
                    if (latest != null) (view, Loaded) = (latest, true);
                    queue.RemoveAt(0);
                    SaveQueue();
                }
                return latest ?? await SendAsync("GET", "/work");
            });
            if (!succeeded && (queue.Count > 0 || currentUnsent)) retryAt = Time.unscaledTime + RetrySeconds;
            return succeeded;
        }

        void Apply(View latest)
        {
            (view, Loaded) = (latest, true);
            if (currentUnsent) view.Current = unsentCurrent;
            PlayerPrefs.SetInt(TotalKey, view.Days.Sum(d => d.Seconds));
            // アプリを入れ直したあとに、前に上がったレベルを、いま上がったように話さない。
            if (!PlayerPrefs.HasKey(AnnouncedLevelKey)) PlayerPrefs.SetInt(AnnouncedLevelKey, WorkLevel.Of(view.Days.Sum(d => d.Seconds)));
            PlayerPrefs.Save();
            Debug.Log($"[WorkLog] 取得した（項目 {view.Todos.Count} 件、いまの項目 {view.Current ?? "無し"}、合計 {TotalSeconds / 60} 分、レベル {Level}）");
            Changed?.Invoke();
        }

        void SaveQueue()
        {
            PlayerPrefs.SetString(QueueKey, JsonConvert.SerializeObject(queue));
            PlayerPrefs.Save();
        }

        // 集中で取り組む項目を決める。null なら、決めない。
        public void SetCurrent(string id)
        {
            view.Current = unsentCurrent = id;
            currentUnsent = true;
            Changed?.Invoke();
            RefreshAsync().Forget();
        }

        public async UniTask<bool> CompleteAsync(string id)
        {
            if (!await ExchangeAsync(() => SendAsync("POST", $"/work/todos/{id}/done"))) return false;
            praisePending = $"$todo_done id={id}";
            return true;
        }

        // 間違えて終えた項目を、一覧に戻す。
        public UniTask<bool> ReopenAsync(string id)
        {
            if (praisePending == $"$todo_done id={id}") praisePending = null;
            return ExchangeAsync(() => SendAsync("POST", $"/work/todos/{id}/reopen"));
        }

        public UniTask<bool> RemoveAsync(string id) => ExchangeAsync(() => SendAsync("DELETE", $"/work/todos/{id}"));

        // 集中の間、毎フレーム呼ぶ。phase はフェーズの番号、elapsed はフェーズの経過秒、present は、人がいるか。
        public void TickFocus(long phase, float elapsed, bool present)
        {
            if (running == null || running.Phase != phase.ToString())
            {
                running = new Running { Phase = phase.ToString(), StartedAt = Now - Mathf.RoundToInt(elapsed), Todo = Current?.Id };
                SaveRunning();
            }
            var todo = Current?.Id;
            if (Loaded && todo != running.Todo)
            {
                // 決めずに始めたあとに答えた項目には、始めからの時間を付ける。始めた時刻は記録の鍵なので、1 秒以内には替えない。
                if (running.Todo == null || elapsed - running.From < 1f) running.Todo = todo;
                else
                {
                    Put(elapsed);
                    running = new Running { Phase = running.Phase, StartedAt = Now, Todo = todo, Part = true, From = elapsed };
                }
                SaveRunning();
            }
            if (present && elapsed - running.From - running.Sent >= ProgressSeconds) Put(elapsed);
        }

        static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // いまの記録を始めたときの、フェーズの経過秒。
        public float FocusFrom => running?.From ?? 0f;

        // 離席の分を戻した。
        public void RewindFocus(float elapsed)
        {
            if (running != null && running.Sent > elapsed - running.From) Put(elapsed);
        }

        // 集中が終わったか、途中で止めた。
        public void EndFocus(float elapsed, bool stopped)
        {
            if (running != null && !(stopped && elapsed < MinimumStoppedSeconds))
            {
                Put(elapsed);
                sendingUntil = Time.unscaledTime + SignalWaitSeconds;
            }
            DropFocus();
        }

        public void DropFocus()
        {
            running = null;
            SaveRunning();
        }

        void SaveRunning()
        {
            PlayerPrefs.SetString(RunningKey, JsonConvert.SerializeObject(running));
            PlayerPrefs.Save();
        }

        // いまの記録を、フェーズの経過秒までの長さにして送る。同じ記録は、バックエンドが新しい値に書き換える。
        void Put(float elapsed)
        {
            var seconds = Mathf.Max(1, Mathf.RoundToInt(elapsed - running.From));
            queue.Add(new Focus { StartedAt = running.StartedAt, Seconds = seconds, Todo = running.Todo, Part = running.Part, Counted = running.Sent });
            running.Sent = seconds;
            SaveRunning();
            SaveQueue();
            Debug.Log($"[WorkLog] 集中 {seconds} 秒を記録した（項目 {running.Todo ?? "無し"}、合計 {TotalSeconds / 60} 分、レベル {Level}）");
            Changed?.Invoke();
            RefreshAsync().Forget();
        }

        // ポモドーロの合図に付ける、取り組む項目と、上がったことをまだ話していないレベル。
        public string SignalArguments(bool resting) => $" todo={Current?.Id ?? "0"}{(resting ? LevelArguments : "")}";

        public string LevelArguments
        {
            get
            {
                var (level, announced) = (Level, PlayerPrefs.GetInt(AnnouncedLevelKey, 1));
                // 2 つ以上のレベルが 1 度に上がったときは、最後に開いた物だけを話す。
                var unlock = WorkLevel.Unlocks.LastOrDefault(u => u.Level <= level && u.Level > announced);
                return unlock == null ? "" : $" level={level} unlock={unlock.Id}";
            }
        }

        // レベルが上がったことを話す合図を送った。
        public void LevelAnnounced()
        {
            PlayerPrefs.SetInt(AnnouncedLevelKey, Mathf.Max(Level, PlayerPrefs.GetInt(AnnouncedLevelKey, 1)));
            PlayerPrefs.Save();
        }
    }
}
