using System.Collections.Generic;
using System.Text;
using TMPro;
using UniBudouX;
using UnityEngine;

namespace SrdCompanion
{
    // ELF-MN1 の中に立体で置く、時計、ポモドーロのタイマー、字幕。端末の画面には、CompanionScreen の UI があるので出さない。
    // 配置は Chill with You（左上に日付と時刻、右上に円形のタイマー、下に字幕）、字幕の暗い半透明の地は、Fenestra と端末の画面の字幕に倣う。
    // アバターではなくパネルに対して置く。アクティビティが替わっても、いつも同じ場所で読めるようにするためである。
    // 座標の単位は、パネルの幅を 1 とする。
    public sealed class ElfInfo : MonoBehaviour
    {
        const string ClockKey = "SrdCompanion.ElfClock";
        const string CaptionKey = "SrdCompanion.ElfCaption";
        // 時計の上端と、字幕の中ほどの高さ（パネルの下の辺が 0、上の辺が 1）。
        const float ClockTop = 0.975f;
        const float CaptionHeight = 0.105f;
        // 壁と、壁に掛けた物から離す長さ（世界の m）。
        const float WallMargin = 0.1f;
        // 字幕を、箱の手前の面からずらす長さ（世界の m）。
        const float FrontMargin = 0.01f;
        const float RingInner = 0.112f, RingOuter = 0.125f;
        const float FadeSeconds = 0.25f;
        // 声が終わってから、字幕を消すまでの秒数。
        const float HoldSeconds = 2.5f;
        // 声の無い文（エラーと、声を作れなかった返答）を出す時間。日本の映画の字幕の目安の、1 秒に 4 文字。
        const float SilentCharactersPerSecond = 4f;
        const float PillMarginX = 0.035f, PillMarginY = 0.02f;
        const float TodoMarginX = 0.014f, TodoMarginY = 0.013f;
        // 項目名の地を、円の中心からこれより左へ広げない。広げると、左下から見たときに、立ち姿のアバターの目に重なる。
        const float TodoLeft = 0.063f;
        static readonly Color PillColor = new Color(0f, 0f, 0f, 0.6f);
        // 利用者の発話は、字幕の色で話者を分ける。
        static readonly Color UserColor = new Color(0.72f, 0.88f, 1f);

        [SerializeField] Transform clockRoot, dateTimeRoot;
        [SerializeField] TextMeshPro date, time;
        [SerializeField] GameObject timerRoot;
        [SerializeField] TextMeshPro timerCycle, timerLeft, timerPhase, timerTodo;
        [SerializeField] MeshFilter timerDisc, timerTrack, timerRing;
        [SerializeField] Transform captionRoot;
        [SerializeField] TextMeshPro captionText;
        [SerializeField] SpriteRenderer captionPill, timerTodoPill;

        CompanionScreen screen;
        AvatarRoutine routine;
        WorkLog work;
        string timeShown, timerShown, todoShown;
        int ringShown = -1;
        (int id, CompanionScreen.CaptionKind kind, string text) shown;
        bool hearing;
        // captionText には、改行を足した文が入る。
        string captionSource;
        float shownAt, activeAt = float.NegativeInfinity, alpha, clockAlpha = 1f;
        MaterialPropertyBlock timerColor;
        Renderer[] captionRenderers = System.Array.Empty<Renderer>();

        static event System.Action<string> Saved;

        public static bool ClockOn
        {
            get => PlayerPrefs.GetInt(ClockKey, 1) == 1;
            set => Save(ClockKey, value);
        }

        public static bool CaptionOn
        {
            get => PlayerPrefs.GetInt(CaptionKey, 1) == 1;
            set => Save(CaptionKey, value);
        }

        // 見えている字幕。SrdFrontViews が、面より前へ出たアバターの上に描く。
        public IReadOnlyList<Renderer> CaptionRenderers => captionRoot.gameObject.activeInHierarchy ? captionRenderers : System.Array.Empty<Renderer>();

        static void Save(string key, bool value)
        {
            PlayerPrefs.SetInt(key, value ? 1 : 0);
            PlayerPrefs.Save();
            Saved?.Invoke(key);
            Debug.Log($"[ElfInfo] 時計 {ClockOn}、字幕 {CaptionOn}");
        }

        // 字幕のフォントは大きいので、シーンから参照しない。参照すると、ELF-MN1 を使わない端末でも、アプリを開くときに読み込む。
        public static ResourceRequest LoadAsync() => Resources.LoadAsync<GameObject>(nameof(ElfInfo));

        // プレハブは無効にして保存してある。
        public static ElfInfo Create(GameObject prefab, CompanionScreen screen, AvatarRoutine routine, WorkLog work)
        {
            var info = Instantiate(prefab).GetComponent<ElfInfo>();
            (info.screen, info.routine, info.work) = (screen, routine, work);
            return info;
        }

        void Awake()
        {
            timerDisc.mesh = Ring(0f, RingOuter, 1f, new Color(0f, 0f, 0f, 0.5f));
            timerTrack.mesh = Ring(RingInner, RingOuter, 1f, new Color(1f, 1f, 1f, 0.25f));
            timerRing.mesh = new Mesh();
            DrawOnTop(clockRoot.GetComponentsInChildren<Renderer>(true));
            // UniBudouX のモデルと、字幕の 3 つの書体（SceneBuilder の AddElfInfo）は、最初に使うときの準備で描画が止まる。会話の途中に
            // 止まらないよう、どの書体も 1 字ずつ使って、接続したときに済ませる。
            captionRoot.gameObject.SetActive(true);
            captionText.text = BreakLines("字鬱髙");
            captionText.ForceMeshUpdate();
        }

        void Apply(string key)
        {
            if (key == ClockKey)
            {
                clockRoot.gameObject.SetActive(ClockOn);
                ResetTimerText();
            }
            else StartCaption();
        }

        void OnEnable()
        {
            Saved += Apply;
            Apply(ClockKey);
            Apply(CaptionKey);
        }

        void OnDisable()
        {
            Saved -= Apply;
            captionRoot.gameObject.SetActive(false);
        }

        // 接続したときと、字幕を付けたときに、それより前に終わった文を出さない。
        void StartCaption()
        {
            (activeAt, alpha, hearing) = (float.NegativeInfinity, 0f, false);
            captionRoot.gameObject.SetActive(false);
            var caption = screen.CurrentCaption();
            shown = Continues(caption) ? default : (caption.Id, caption.Kind, caption.Text);
        }

        // 利用者の発言は返答を待つ間、返答の文は声が鳴り終わるまで続く。自分から話す返答を待つ間も Phase は Speaking になるので、
        // Phase だけで判断すると、終わった返答が残る。
        bool Continues(CompanionScreen.Caption caption) => caption.Kind switch
        {
            CompanionScreen.CaptionKind.User => screen.State.Current == CompanionState.Phase.Thinking,
            CompanionScreen.CaptionKind.Avatar => caption.Progress < 1f && (caption.Progress > 0f || screen.State.Current == CompanionState.Phase.Speaking),
            _ => false,
        };

        void Update()
        {
            if (clockRoot.gameObject.activeSelf) UpdateClock();
            if (CaptionOn) UpdateCaption();
        }

        // 踊る間は、上げた手が時計とタイマーに重なるので、消す。
        void FadeClock()
        {
            var next = Mathf.MoveTowards(clockAlpha, routine.Dancing ? 0f : 1f, Time.deltaTime / FadeSeconds);
            if (next == clockAlpha) return;
            clockAlpha = next;
            foreach (var label in new[] { date, time, timerCycle, timerLeft, timerPhase, timerTodo }) label.alpha = clockAlpha;
            timerTodoPill.color = TodoPillColor;
            timerColor ??= new MaterialPropertyBlock();
            timerColor.SetColor("_Color", new Color(1f, 1f, 1f, clockAlpha));
            foreach (var shape in new[] { timerDisc, timerTrack, timerRing }) shape.GetComponent<MeshRenderer>().SetPropertyBlock(timerColor);
        }

        Color TodoPillColor => new Color(PillColor.r, PillColor.g, PillColor.b, PillColor.a * clockAlpha);

        void UpdateClock()
        {
            FadeClock();
            var now = System.DateTime.Now;
            var text = now.ToString("HH:mm");
            if (text != timeShown)
            {
                time.text = timeShown = text;
                date.text = $"{now.Month}月{now.Day}日({"日月火水木金土"[(int)now.DayOfWeek]})";
            }
            if (timerRoot.activeSelf != routine.PomodoroActive)
            {
                timerRoot.SetActive(routine.PomodoroActive);
                ResetTimerText();
            }
            if (!routine.PomodoroActive) return;
            var left = Mathf.CeilToInt(routine.PomodoroSecondsLeft);
            var phase = CompanionScreen.PomodoroLabel(routine);
            var todo = work.Current?.Title ?? "";
            text = $"{phase}{left}{todo}";
            if (text != timerShown)
            {
                timerShown = text;
                timerCycle.text = $"{routine.PomodoroCycle}/{routine.PomodoroCycles}";
                timerLeft.text = $"{left / 60}:{left % 60:00}";
                timerPhase.text = phase;
                if (todoShown != todo) ShowTodo(todo);
            }
            // 円は 1 周を 360 に分け、進んだときだけ作り直す。
            var step = Mathf.RoundToInt(routine.PomodoroProgress * 360f);
            if (step == ringShown) return;
            ringShown = step;
            Destroy(timerRing.sharedMesh);
            timerRing.sharedMesh = Ring(RingInner, RingOuter, step / 360f, Color.white);
        }

        // TextMesh Pro は、非表示にするとフォールバックの書体のマテリアルを破棄することがある。表示し直したときに、DrawOnTop をもう一度呼ばせる。
        void ResetTimerText() => (timerShown, todoShown) = (null, null);

        void ShowTodo(string todo)
        {
            timerTodo.text = todoShown = todo;
            timerTodo.ForceMeshUpdate();
            DrawOnTop(timerTodo.GetComponentsInChildren<Renderer>(true));
            var bounds = timerTodo.textBounds;
            timerTodoPill.enabled = todo != "";
            timerTodoPill.color = TodoPillColor;
            timerTodoPill.size = new Vector2(bounds.size.x + TodoMarginX * 2f, bounds.size.y + TodoMarginY * 2f);
            // 短い名前は円の真下に置き、長い名前は右へずらす。
            var position = timerTodo.transform.localPosition;
            timerTodo.transform.localPosition = new Vector3(Mathf.Max(0f, timerTodoPill.size.x / 2f - TodoLeft), position.y, position.z);
            timerTodoPill.transform.localPosition = timerTodo.transform.localPosition + bounds.center;
        }

        void UpdateCaption()
        {
            var caption = screen.CurrentCaption();
            var isHearing = caption.Kind == CompanionScreen.CaptionKind.Hearing;
            // 認識が確定してから発言になるまでの間は、CurrentCaption が前の返答に戻るので、聞き取った文を出したままにする。
            var next = (caption.Id, caption.Kind, caption.Text);
            if (isHearing || next != (shown.id, shown.kind, shown.text))
            {
                // エラーの文が消えると、CurrentCaption が、もう出した返答に戻る。
                var again = !isHearing && shown.kind == CompanionScreen.CaptionKind.Silent && next.Id == shown.id;
                var changed = !again && (isHearing ? caption.Text != captionSource : !string.IsNullOrEmpty(caption.Text));
                if (!isHearing) shown = next;
                hearing = isHearing;
                if (changed) SetText(caption);
                activeAt = again ? float.NegativeInfinity : Time.time;
            }
            else if (!hearing && Time.time - activeAt < HoldSeconds && Continues(caption)) activeAt = Time.time;

            var silent = shown.kind == CompanionScreen.CaptionKind.Silent;
            var length = captionText.textInfo.characterCount;
            var hold = !hearing && silent ? Mathf.Max(HoldSeconds, length / SilentCharactersPerSecond + shownAt - activeAt) : HoldSeconds;
            var visible = !string.IsNullOrEmpty(captionText.text) && Time.time - activeAt < hold;
            alpha = Mathf.MoveTowards(alpha, visible ? 1f : 0f, Time.deltaTime / FadeSeconds);
            if (captionRoot.gameObject.activeSelf != alpha > 0f) captionRoot.gameObject.SetActive(alpha > 0f);
            if (alpha <= 0f) return;
            captionText.alpha = alpha;
            captionPill.color = new Color(PillColor.r, PillColor.g, PillColor.b, PillColor.a * alpha);
            // 聞き取りの途中は最後のページ、返答は声の長さ、声の無い文は読む速さで、ページを進める。
            var pages = captionText.textInfo.pageCount;
            var page = pages;
            if (!hearing && shown.kind != CompanionScreen.CaptionKind.User)
            {
                var reached = silent ? (Time.time - shownAt) * SilentCharactersPerSecond : caption.Progress * length;
                for (page = 1; page < pages && captionText.textInfo.pageInfo[page - 1].lastCharacterIndex < reached;) page++;
            }
            if (visible && page != captionText.pageToDisplay) ShowPage(page);
        }

        void SetText(CompanionScreen.Caption caption)
        {
            shownAt = Time.time;
            captionRoot.gameObject.SetActive(true);
            captionText.color = caption.Kind is CompanionScreen.CaptionKind.Hearing or CompanionScreen.CaptionKind.User ? UserColor : Color.white;
            captionText.alpha = alpha;
            captionSource = caption.Text;
            captionText.text = BreakLines(caption.Text);
            captionText.pageToDisplay = 1;
            captionText.ForceMeshUpdate();
            captionRenderers = captionRoot.GetComponentsInChildren<Renderer>(true);
            DrawOnTop(captionRenderers);
            ShowPage(1);
        }

        // 時計とタイマーがアバターの髪や体に、字幕が面を越えて平らに描いた足（SrdFrontView）に隠れないよう、奥行きに関係なく手前に描く。
        // TMP_Text.isOverlay は、TextMeshPro（3D）では ZTest を変えない。シェーダーが宣言していないプロパティで、アセットに保存できないので、
        // ここで設定する。フォールバックの書体の字は、TextMesh Pro が、子に足した別の Renderer とマテリアルで描くので、文を替えるたびに呼ぶ。
        static void DrawOnTop(Renderer[] parts)
        {
            foreach (var part in parts)
                if (part.sharedMaterial != null) part.sharedMaterial.SetInt(ShaderUtilities.ShaderTag_ZTestMode, (int)UnityEngine.Rendering.CompareFunction.Always);
        }

        // 文節の間で改行する。TextMesh Pro の改行は、日本語では禁則だけを見て、単語の途中でも折り返す。
        string BreakLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var width = captionText.rectTransform.rect.width;
            var (lines, used) = (new StringBuilder(), 0f);
            foreach (var chunk in Parser.Parse(text))
            {
                var length = captionText.GetPreferredValues(chunk).x;
                // BudouX は、絵文字などのサロゲートペアの間でも分ける。
                if (used > 0f && used + length > width && !char.IsLowSurrogate(chunk[0]))
                {
                    lines.Append('\n');
                    used = 0f;
                }
                lines.Append(chunk);
                // 1 行に収まらない文節は、TextMesh Pro が折り返す。
                used = (used + length) % width;
            }
            return lines.ToString();
        }

        // 地の大きさを、そのページの行に合わせる。
        void ShowPage(int page)
        {
            captionText.pageToDisplay = page;
            var info = captionText.textInfo;
            if (info.pageCount < page) return;
            var (first, last) = (info.pageInfo[page - 1].firstCharacterIndex, info.pageInfo[page - 1].lastCharacterIndex);
            var (firstLine, lastLine) = (info.characterInfo[first].lineNumber, info.characterInfo[last].lineNumber);
            var width = 0f;
            for (var i = firstLine; i <= lastLine; i++) width = Mathf.Max(width, info.lineInfo[i].lineExtents.max.x - info.lineInfo[i].lineExtents.min.x);
            var height = info.lineInfo[firstLine].ascender - info.lineInfo[lastLine].descender;
            captionPill.size = new Vector2(width + PillMarginX * 2f, height + PillMarginY * 2f);
        }

        // SrdViewSpaceFit が、箱を置いたあとに毎フレーム呼ぶ。eye は、見る人の既定の位置。顔の追跡の位置を使うと、頭を動かしても文字が
        // 付いてきて、奥行きが分からない。lowerLeft、lowerRight、upperLeft は、パネルの角。clip は、手前の面より前を描かない間。
        public void Place(Vector3 eye, Vector3 lowerLeft, Vector3 lowerRight, Vector3 upperLeft, Plane front, bool clip, Plane wall, Plane floor)
        {
            Vector3 OnPanel(float u, float v) => lowerLeft + (lowerRight - lowerLeft) * u + (upperLeft - lowerLeft) * v;
            var width = Vector3.Distance(lowerLeft, lowerRight);
            // 時計は、視差の無いパネルの面に置く。壁か床に埋もれるときは、見える大きさを変えずに、手前へ寄せる。
            var top = OnPanel(0.5f, ClockTop);
            var nearer = 1f;
            foreach (var plane in new[] { wall, floor })
            {
                var room = plane.GetDistanceToPoint(eye) - WallMargin;
                var reach = plane.GetDistanceToPoint(eye) - plane.GetDistanceToPoint(top);
                if (room > 0f && reach > 0f) nearer = Mathf.Min(nearer, room / reach);
            }
            clockRoot.SetPositionAndRotation(eye + (top - eye) * nearer, Quaternion.LookRotation(Vector3.Cross(lowerRight - lowerLeft, upperLeft - lowerLeft), upperLeft - lowerLeft));
            clockRoot.localScale = Vector3.one * (width * nearer);

            // 字幕は、箱の手前の面に置く。それより奥では、手前の物に重ねて描いたときに、奥行きと重なりの順が食い違う。
            var shift = clip ? FrontMargin : -FrontMargin;
            Vector3 OnFront(float u, float v)
            {
                var ray = OnPanel(u, v) - eye;
                return eye + ray * ((shift - front.GetDistanceToPoint(eye)) / Vector3.Dot(front.normal, ray));
            }
            var (left, right) = (OnFront(0f, CaptionHeight), OnFront(1f, CaptionHeight));
            var panelHeight = Vector3.Distance(lowerLeft, upperLeft) / width;
            const float Half = 0.05f;
            var up = OnFront(0.5f, CaptionHeight + Half) - OnFront(0.5f, CaptionHeight - Half);
            captionRoot.SetPositionAndRotation(OnFront(0.5f, CaptionHeight), Quaternion.LookRotation(front.normal, up));
            // 面を斜めに見下ろすので、縦に縮まない高さにする。
            captionRoot.localScale = new Vector3(Vector3.Distance(left, right), up.magnitude / (2f * Half * panelHeight), 1f);
        }

        // 日時とタイマーを、頭の位置へ向ける。アバターを囲む弧（CHARA³ CLOCK。note.com/yorimiya/n/n5d0bd50064a0）に沿わせて曲げると、
        // 端の文字ほど横に縮み、縮み方が左右の目でも違うので、歪んで見えた。曲げずに弧の上に置くだけでも、パネルの面より手前に出るので、
        // 頭を横へ動かすと大きくずれ、パネルの端で切れる。そのため、日時はパネルの面に置く（Place）。
        public void FaceClock(Vector3 viewer)
        {
            // 上の向きをパネルの横の向きから求め、どこから見ても、字の並びがパネルの横の辺と平行に見えるようにする。clockRoot.up を使うと、
            // 頭を横へ動かしたときに、字の並びが傾く。
            void Face(Transform part)
            {
                var forward = part.position - viewer;
                part.rotation = Quaternion.LookRotation(forward, Vector3.Cross(forward, clockRoot.right));
            }
            Face(dateTimeRoot);
            Face(timerRoot.transform);
        }

        // 12 時から時計回りに share だけ進んだ輪。UI の Image（Filled）は Canvas が要り、SrdFrontView が描く物を選ぶ Renderer にならないので使わない。
        static Mesh Ring(float inner, float outer, float share, Color color)
        {
            const int Segments = 96;
            // 縁を、この幅で透明にして、ギザギザを消す（iPad は MSAA を使わない）。
            const float Feather = 0.003f;
            var radii = new[] { Mathf.Max(0f, inner - Feather), inner, outer, outer + Feather };
            var clear = new Color(color.r, color.g, color.b, 0f);
            var colors = new[] { inner > 0f ? clear : color, color, color, clear };
            var count = Mathf.Max(1, Mathf.CeilToInt(Segments * share));
            var (vertices, tints, triangles) = (new List<Vector3>(), new List<Color>(), new List<int>());
            for (var i = 0; i <= count; i++)
            {
                var angle = 2f * Mathf.PI * share * i / count;
                for (var r = 0; r < radii.Length; r++)
                {
                    vertices.Add(new Vector3(Mathf.Sin(angle), Mathf.Cos(angle)) * radii[r]);
                    tints.Add(colors[r]);
                    if (i == count || r == radii.Length - 1) continue;
                    var v = i * radii.Length + r;
                    triangles.AddRange(new[] { v, v + 1, v + radii.Length, v + 1, v + radii.Length + 1, v + radii.Length });
                }
            }
            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetColors(tints);
            mesh.SetTriangles(triangles, 0);
            return mesh;
        }
    }
}
