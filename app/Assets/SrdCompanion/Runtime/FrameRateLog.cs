using UnityEngine;

namespace SrdCompanion
{
    // 描画の負荷の行を、アクティビティが変わったときと ReportSeconds ごとにログに出す。手前の面を越えた物を平らに描く間（SrdFrontViews.Showing）は
    // 描画回数が増えるので、描く間と描かない間を分けて数える。
    // Sentry の Unity SDK（io.sentry.unity）の C# のコードには、フレームレートを送る機能が見つからなかった。CPU と GPU の時間は、Unity の
    // FrameTimingManager で読む。
    // fps だけにしないのは、iOS の上限の 30 fps に届いている間は、負荷が増えても値が変わらないため。
    public sealed class FrameRateLog : MonoBehaviour
    {
        // sleep は 1 時間以上続くので、終わりを待たずに出す。
        const float ReportSeconds = 300f;
        // これより短い区間は、遷移の途中の値なので出さない。
        const float MinSeconds = 10f;
        // バックグラウンドにいた時間と、アプリを開いたときの読み込みの時間は、次に数えるフレームの長さに入るので数えない。そのあとの停止は、
        // これより長くても数える。
        const float MaxFrameSeconds = 1f;

        [SerializeField] AvatarActivity activity;
        [SerializeField] SrdViewSpaceFit fit;

        struct Load
        {
            public int frames, late, timed;
            public float seconds, longest;
            public double cpu, gpu;

            // 取得できない値は 0 になる。
            readonly string Average(double total) => total > 0 ? $"{total / timed:F1} ms" : "取得できない";

            public override readonly string ToString() => frames == 0 ? "0 秒"
                : $"{seconds:F0} 秒 {frames / seconds:F1} fps、50 ms を超えたフレーム {late}、最長 {longest * 1000f:F0} ms、"
                    + $"CPU {Average(cpu)}、GPU {Average(gpu)}";
        }

        readonly FrameTiming[] timings = new FrameTiming[1];
        Load plain, flattened;
        string current;
        bool onElf, resumed;

        void Update()
        {
            var id = activity.Current?.id;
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
            Add(ref fit.FrontViews.Showing ? ref flattened : ref plain, step);
        }

        void Add(ref Load load, float step)
        {
            load.frames++;
            load.seconds += step;
            load.longest = Mathf.Max(load.longest, step);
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
                Debug.Log($"[Frame] {current} {(onElf ? "ELF-MN1" : "端末の画面")} 平らに描かない間: {plain} / 平らに描く間: {flattened}");
            (plain, flattened) = (default, default);
        }
    }
}
