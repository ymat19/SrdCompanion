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
        const string AnnouncedLevelKey = "WorkLog.AnnouncedLevel";
        const int TimeoutSeconds = 10;
        const float RetrySeconds = 60f;
        const float SignalWaitSeconds = 3f;
        // これより短く止めた集中は、記録しない。
        const int MinimumStoppedSeconds = 60;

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
        }

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] AIAvatarKitService service;
        [SerializeField] CompanionScreen screen;
        [SerializeField] ProactiveSpeech proactive;

        View view = new();
        List<Focus> queue = new();
        // 集中の途中で項目を終えると、バックエンドのいまの項目は無くなるので、その集中で取り組んだ項目を残しておく。
        string focusTodo;
        string praisePending;
        bool busy;
        DialogProcessor.DialogStatus previousStatus;
        float retryAt = float.PositiveInfinity;
        float sendingUntil;

        public event Action Changed;
        public bool Loaded { get; private set; }
        public IReadOnlyList<Todo> Todos => view.Todos;
        public Todo Current => view.Todos.FirstOrDefault(t => t.Id == view.Current);
        public int TotalSeconds => (Loaded ? view.Days.Sum(d => d.Seconds) : PlayerPrefs.GetInt(TotalKey, 0)) + queue.Sum(f => f.Seconds);
        // 終えたばかりの集中を送っている間。休憩の合図を先に送ると、アバターが、その集中を含まない合計を話す。
        public bool Sending => queue.Count > 0 && Time.unscaledTime < sendingUntil;
        public int Level => WorkLevel.Of(TotalSeconds);

        // 日付ごとの集計に、まだ届いていない集中の時間を足す。
        public Day DayOf(DateTime date)
        {
            var saved = view.Days.FirstOrDefault(d => d.Date.Date == date.Date);
            var waiting = queue.Where(f => DateTimeOffset.FromUnixTimeSeconds(f.StartedAt).LocalDateTime.Date == date.Date).ToArray();
            return new Day { Date = date.Date, Seconds = (saved?.Seconds ?? 0) + waiting.Sum(f => f.Seconds), Sessions = (saved?.Sessions ?? 0) + waiting.Length, Done = saved?.Done ?? 0 };
        }

        public DateTime? FirstDay => view.Days.Count > 0 ? view.Days[0].Date : null;

        void Awake()
        {
            queue = JsonConvert.DeserializeObject<List<Focus>>(PlayerPrefs.GetString(QueueKey, "[]"));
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
            if (!succeeded && queue.Count > 0) retryAt = Time.unscaledTime + RetrySeconds;
            return succeeded;
        }

        void Apply(View latest)
        {
            (view, Loaded) = (latest, true);
            if (Current != null) focusTodo = view.Current;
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
            (view.Current, focusTodo) = (id, id);
            Changed?.Invoke();
            ExchangeAsync(() => SendAsync("POST", "/work/current", new { todo = id })).Forget();
        }

        public async UniTask<bool> CompleteAsync(string id)
        {
            if (!await ExchangeAsync(() => SendAsync("POST", $"/work/todos/{id}/done"))) return false;
            praisePending = $"$todo_done id={id}";
            return true;
        }

        public UniTask<bool> RemoveAsync(string id) => ExchangeAsync(() => SendAsync("DELETE", $"/work/todos/{id}"));

        // 集中が終わったか、途中で止めた。
        public void AddFocus(DateTime startedAt, float seconds, bool stopped)
        {
            if (stopped && seconds < MinimumStoppedSeconds) return;
            queue.Add(new Focus { StartedAt = new DateTimeOffset(startedAt).ToUnixTimeSeconds(), Seconds = Mathf.RoundToInt(seconds), Todo = focusTodo });
            SaveQueue();
            sendingUntil = Time.unscaledTime + SignalWaitSeconds;
            Debug.Log($"[WorkLog] 集中 {seconds:F0} 秒を記録した（項目 {focusTodo ?? "無し"}、合計 {TotalSeconds / 60} 分、レベル {Level}）");
            Changed?.Invoke();
            RefreshAsync().Forget();
        }

        // ポモドーロの合図に付ける、取り組む項目と、上がったことをまだ話していないレベル。
        public string SignalArguments(bool resting)
        {
            var arguments = $" todo={Current?.Id ?? "0"}";
            if (!resting)
            {
                focusTodo = Current?.Id;
                return arguments;
            }
            var (level, announced) = (Level, PlayerPrefs.GetInt(AnnouncedLevelKey, 1));
            if (level <= announced) return arguments;
            PlayerPrefs.SetInt(AnnouncedLevelKey, level);
            PlayerPrefs.Save();
            // 2 つ以上のレベルが 1 度に上がったときは、最後に開いた物だけを話す。
            var unlock = WorkLevel.Unlocks.LastOrDefault(u => u.Level <= level && u.Level > announced);
            return unlock == null ? arguments : $"{arguments} level={level} unlock={unlock.Id}";
        }
    }
}
