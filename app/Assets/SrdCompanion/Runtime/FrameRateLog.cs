using System.Linq;
using System.Runtime.InteropServices;
using Unity.Profiling;
using UnityEngine;

namespace SrdCompanion
{
    // 描画の負荷の行を、アクティビティが変わったときと ReportSeconds ごとにログに出す。手前の面を越えた物を平らに描く間（SrdFrontViews.Showing）は
    // 描画回数が増えるので、描く間と描かない間を分けて数える。
    // Sentry の Unity SDK（io.sentry.unity）の C# のコードには、フレームレートを送る機能が見つからなかった。CPU と GPU の時間は、Unity の
    // FrameTimingManager で読む。
    // fps だけにしないのは、iOS の上限の 30 fps に届いている間は、負荷が増えても値が変わらないため。
    // 踊っている間は、アクティビティが stand のままなので、AvatarDance を見て、別の区間として dance の名前で出す。
    // 端末の熱の状態、使えるメモリ、電池の残量は、区間の始まりと終わりの値を出す。Unity の Adaptive Performance の
    // Apple のプロバイダー（com.unity.adaptiveperformance.apple）も thermalState を読むが、同じパッケージの 6.0 のマニュアルの
    // 目次と Requirements のページには、使えるメモリを読む機能の記載が無い。そのため、Apple の API を SrdDeviceLoad.mm で読む。
    // 区間の終わりには、メモリの内訳も出す。使えるメモリが減り続けたときに、C#、描画、音声、そのほかのどれが増えたかを分けるためである。
    // Unity の ProfilerRecorder で、リリースビルドでも読めるカウンター（Profiler counters reference の Availability in release players）を読む。
    // 描画の Gfx Used Memory はリリースビルドで読めないので、Metal の MTLDevice.currentAllocatedSize を SrdDeviceLoad.mm で読む。
    // System Used Memory は常駐メモリで、iOS が上限と比べる値（phys_footprint）とは違う。上限までの残りは「使えるメモリ」で読む。
    public sealed class FrameRateLog : MonoBehaviour
    {
        // sleep は 1 時間以上続くので、終わりを待たずに出す。
        const float ReportSeconds = 300f;
        // これより短い区間は、遷移の途中の値なので出さない。
        const float MinSeconds = 10f;
        // バックグラウンドにいた時間と、アプリを開いたときの読み込みの時間は、次に数えるフレームの長さに入るので数えない。そのあとの停止は、
        // これより長くても数える。
        const float MaxFrameSeconds = 1f;

        // メモリ不足の通知は、毎フレーム続くことがある（ビルド 825）ので、内訳はこの間隔より詰めて出さない。
        const float LowMemorySeconds = 60f;
        static readonly (string counter, string label)[] MemoryCounters =
        {
            ("System Used Memory", "常駐"), ("Total Used Memory", "Unity"), ("GC Used Memory", "C#"), ("GC Reserved Memory", "C# の確保"),
            ("Audio Used Memory", "音声"),
        };

        [SerializeField] AvatarActivity activity;
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] AvatarDance dance;

        struct Load
        {
            public int frames, late, timed;
            public float seconds, longest;
            // 最長のフレームが終わった時刻。数えたフレームだけを足した、区間の始まりからの秒。
            public float longestAt;
            public double cpu, gpu;

            // 取得できない値は 0 になる。
            readonly string Average(double total) => total > 0 ? $"{total / timed:F1} ms" : "取得できない";

            public override readonly string ToString() => frames == 0 ? "0 秒"
                : $"{seconds:F0} 秒 {frames / seconds:F1} fps、50 ms を超えたフレーム {late}、最長 {longest * 1000f:F0} ms（{longestAt:F1} 秒目）、"
                    + $"CPU {Average(cpu)}、GPU {Average(gpu)}";
        }

        readonly FrameTiming[] timings = new FrameTiming[1];
        Load plain, flattened;
        string current, started;
        bool onElf, resumed;
        ProfilerRecorder[] memory;
        float lowMemoryAt = float.NegativeInfinity;

        void OnEnable()
        {
            memory = MemoryCounters.Select(c => ProfilerRecorder.StartNew(ProfilerCategory.Memory, c.counter)).ToArray();
            Application.lowMemory += OnLowMemory;
        }

        void OnDisable()
        {
            Application.lowMemory -= OnLowMemory;
            foreach (var recorder in memory) recorder.Dispose();
        }

        void OnLowMemory()
        {
            if (Time.unscaledTime - lowMemoryAt < LowMemorySeconds) return;
            lowMemoryAt = Time.unscaledTime;
            Debug.Log($"[Frame] メモリ不足の通知: {current} {DeviceLoad()}、{Memory()}");
        }

        string Memory() => "内訳 " + string.Join("、", MemoryCounters.Select((c, i) => $"{c.label} {(memory[i].Valid ? $"{memory[i].LastValue / (1024 * 1024)} MB" : "取得できない")}")) + Graphics();

        static string Graphics()
        {
#if UNITY_IOS && !UNITY_EDITOR
            return $"、描画 {SrdDeviceLoad_GraphicsMemoryMB()} MB";
#else
            return "";
#endif
        }

        void Update()
        {
            var id = dance.Moving ? "dance" : activity.Current?.id;
            if (id != current || fit.OnElf != onElf || plain.seconds + flattened.seconds >= ReportSeconds)
            {
                Report();
                (current, onElf) = (id, fit.OnElf);
            }
            FrameTimingManager.CaptureFrameTimings();
            var step = Time.unscaledDeltaTime;
            if (current == null) resumed = true;
            if (current == null || !Application.isFocused || resumed && step > MaxFrameSeconds) return;
            resumed = false;
            if (plain.frames + flattened.frames == 0) started = DeviceLoad();
            Add(ref fit.FrontViews.Showing ? ref flattened : ref plain, step);
        }

        void Add(ref Load load, float step)
        {
            load.frames++;
            load.seconds += step;
            if (step > load.longest) (load.longest, load.longestAt) = (step, plain.seconds + flattened.seconds);
            if (step > 0.05f) load.late++;
            if (FrameTimingManager.GetLatestTimings(1, timings) == 0) return;
            load.timed++;
            load.cpu += timings[0].cpuMainThreadFrameTime + timings[0].cpuRenderThreadFrameTime;
            load.gpu += timings[0].gpuFrameTime;
        }

        void OnApplicationFocus(bool focused)
        {
            if (focused) resumed = true;
            else Report();
        }

        void Report()
        {
            if (plain.seconds + flattened.seconds >= MinSeconds)
                Debug.Log($"[Frame] {current} {(onElf ? "ELF-MN1" : "端末の画面")} 平らに描かない間: {plain} / 平らに描く間: {flattened} / 始まり: {started} / 終わり: {DeviceLoad()}、{Memory()}");
            (plain, flattened) = (default, default);
        }

        // 電池の減りは、聞き取り方（いつも聞き取るか、ウェイクワードで聞き取るか）ごとに比べる。充電中は比べられないので、状態も出す。
        // batteryLevel は、残量を取得できないとき -1 を返す。
        static string Battery() => SystemInfo.batteryLevel < 0f ? "電池 取得できない" : $"電池 {SystemInfo.batteryLevel * 100f:F0}%（{SystemInfo.batteryStatus}）";

        static string DeviceLoad()
        {
#if UNITY_IOS && !UNITY_EDITOR
            var thermal = SrdDeviceLoad_ThermalState() switch { 0 => "nominal", 1 => "fair", 2 => "serious", 3 => "critical", _ => "unknown" };
            return $"thermalState {thermal}、使えるメモリ {SrdDeviceLoad_AvailableMemoryMB()} MB、{Battery()}";
#else
            return "thermalState、使えるメモリ、電池は、iOS の実機だけで読む";
#endif
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern int SrdDeviceLoad_ThermalState();

        [DllImport("__Internal")]
        static extern int SrdDeviceLoad_AvailableMemoryMB();

        [DllImport("__Internal")]
        static extern int SrdDeviceLoad_GraphicsMemoryMB();
#endif
    }
}
