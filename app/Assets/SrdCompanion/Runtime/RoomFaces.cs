using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion
{
    // ELF-MN1 と端末の画面に映す部屋（Room.prefab の根）。部屋は世界に固定し、View Space の箱は、それをのぞく窓として動く
    // （Item 74 の設計の 5 節）。奥の壁と床（Unity の Quad。表は -Z を向く）を、SrdViewSpaceFit が求めた範囲（部屋の根の座標の m）の
    // 奥と下の面に置き、スポットと面ごとの環境光を当てる。左右の壁は置かない（オーナーの「左右の壁そもそもいらねえだろ」）。
    // Sony の PortraitSRDisplayBox（壁 3 面と床。箱と同じ寸法）を使わないのは、そのメッシュに UV が無く、テクスチャを貼れないため。
    public sealed class RoomFaces : MonoBehaviour
    {
        // 立っている倍率のとき、ELF-MN1 の箱の幅に並べる壁紙の枚数（柄の見た目の大きさを、アバターに対する比で決めるため）。
        // SrdViewSpaceFit が、立っている倍率の箱の幅（m）で割り、1 m あたりの枚数にする。
        [SerializeField] float wallpaperTilesAcross;
        public float WallpaperTilesAcross => wallpaperTilesAcross;
        // 床のテクスチャ 1 枚が表す実物の幅（m）。アバターの VRM の実寸に対して並べる。
        [SerializeField] float floorTextureSize;
        // 壁の環境光（暖かい白）。床は色だけをこれにし、明るさはシーンの既定の環境光にそろえる。
        [SerializeField] Color roomAmbient;
        // Built-in の点光源とスポットの減衰は、およそ 1 / (1 + 25 (d / range)^2) である。奥の壁の下端までの距離に
        // 掛けて range にする係数。
        [SerializeField] float spotRangePerDistance;
        // FurnishedCabin の内装（先頭は寝室。Item 86 の 2）。SceneBuilder が根に置く。実寸は人の身長 1.75 m 向けなので、IMERIS の身長に合わせて縮める。
        [SerializeField] RoomInterior[] interiors = System.Array.Empty<RoomInterior>();
        [SerializeField] float cabinScale = 0.83f;
        // 窓の壁から手前の壁の内側の面までの奥行き（cabin の座標、m）。
        [SerializeField] float cabinDepth = 6.1f;
        // 寝るアクティビティの間だけ出すベッド（AvatarPlacement.ShowBed）。立つ場所の窓の前には、アバターがいるので常設しない。
        [SerializeField] Transform sleepBed;
        [SerializeField] MeshCollider blanketSurface;
        // ベッドと同じ形で、色を描かずにデプスだけを、アバターより遠い値に戻す Renderer（SetBedPresence）。
        [SerializeField] Renderer[] bedDepthResets;
        // 出したベッドの範囲に入るとき、ベッドを片づけるまでよける家具と、その移動量（cabin の座標、m）。
        [SerializeField] Transform[] bedYields;
        [SerializeField] Vector3[] bedYieldOffsets;
        // 夜のランプの強さ（時刻が夜のときの Light.intensity）。
        [SerializeField] float lampIntensity = 1.2f;

        RoomInterior interior;
        // いまの内装の、アバターの真後ろに重ねる点。
        Vector3 anchor;
        // 寝室でないとき、anchor を置く点を決める、アバターの立つ位置（世界の座標）と、壁までの距離（m）。ELF-MN1 の部屋の向きは、
        // つなぐまで決まらないので、置く点は、内装を置くときに求める。
        Vector3 standingAt;
        float wallDistance;
        // Fit が受けた範囲。内装を替えたときに、同じ範囲へ置き直す。
        (Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax)? fitted;

        RoomInterior Interior
        {
            get
            {
                if (interior == null && interiors.Length > 0) (interior, anchor) = (interiors[0], interiors[0].Anchor);
                return interior;
            }
        }
        Transform cabin => Interior != null ? Interior.transform : null;
        // 踊る間に、内装を下げる長さ（部屋の根の座標、m）。
        float sink;
        public float Sink
        {
            set
            {
                if (cabin != null) cabin.localPosition += Vector3.up * (sink - value);
                sink = value;
            }
        }
        bool InBedroom => Interior == null || Interior == interiors[0];

        // 内装を替える。寝室のほかは、アバターの立つ位置 standing（世界の座標）から測って置く。手がガラスに届く距離が、
        // アクティビティの範囲（litMax）の変化で変わらないようにするため。
        public void Enter(AvatarProfile.Room place, Vector3 standing)
        {
            var next = System.Array.Find(interiors, i => i.Id == place.name) ?? throw new System.ArgumentException($"内装 {place.name} が無い");
            foreach (var other in interiors) other.gameObject.SetActive(other == next);
            interior = next;
            anchor = InBedroom ? next.Anchor : new Vector3(place.x, next.Anchor.y, next.Anchor.z);
            (standingAt, wallDistance) = (standing, place.wall);
            if (!InBedroom && bedFades != null)
            {
                SetBedPresence(0f);
                sleepBed.gameObject.SetActive(false);
            }
            PrepareFades();
            foreach (var wall in walls) wall.SetAlpha(wallAlpha);
            foreach (var occluder in occluders) occluder.SetAlpha(1f);
            ShowWallParts();
            if (fitted is not var (boxMin, boxMax, litMin, litMax)) return;
            PlaceInterior(boxMin, boxMax, litMin, litMax);
        }

        void PlaceInterior(Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax)
        {
            PlaceCabin(litMin, litMax);
            ApplyAmbient();
            PlaceLamp(boxMin, boxMax, litMin, litMax);
            PlaceDaylight();
            SettleYields();
        }

        // boxMin と boxMax は部屋の根の座標（m）。litMin と litMax は、アバターが動く範囲（同じ座標）で、スポットの向きと届く距離を
        // これで決める。部屋は上と左右へ大きく広げるので、部屋の大きさで決めると、スポットが壁の高い所を向いた。
        // 壁紙は 1 m あたり wallTilesPerMeter 枚、床は floorTextureSize m に 1 枚並べる。
        // 部屋が世界に固定なので、倍率が変わると、壁紙と床の柄もアバターと同じ比で大きさを変える（オーナーの「なんで壁紙は
        // 変化ないんだよ」）。
        public void Fit(Transform watcher, Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax, float wallTilesPerMeter)
        {
            var room = transform;
            var size = boxMax - boxMin;
            var wall = wallTilesPerMeter;
            var floor = 1f / floorTextureSize;
            var center = (boxMin + boxMax) / 2f;
            Place(room.Find("Back"), new Vector3(center.x, center.y, boxMax.z), Quaternion.identity, new Vector2(size.x, size.y), new Vector2(size.x, size.y) * wall);
            Place(room.Find("Floor"), new Vector3(center.x, boxMin.y, center.z), Quaternion.Euler(90f, 0f, 0f), new Vector2(size.x, size.z), new Vector2(size.x, size.z) * floor);

            // スポットは、合わせたときの見る人の位置（SRD の WatcherCamera）から、奥の壁の上から 3 分の 1 の高さへ向け、
            // 壁の上を明るく、下へ暗くする（room-gate2）。箱の手前の
            // 上の辺に置くと、奥の壁の上端に近すぎて、そこだけ白く飛んだ。
            var spot = room.Find("Spot").GetComponent<Light>();
            spot.transform.position = watcher.position;
            var litCenter = (litMin.x + litMax.x) / 2f;
            spot.transform.localRotation = Quaternion.LookRotation(new Vector3(litCenter, litMin.y + 0.7f * (litMax.y - litMin.y), boxMax.z) - spot.transform.localPosition);
            spot.range = spotRangePerDistance * Vector3.Distance(spot.transform.localPosition, new Vector3(litCenter, litMin.y, boxMax.z));

            // 壁は、R3 の暖かい白をそのまま環境光にする。床は、色だけを暖かい白にし、明るさはシーンの既定の環境光（Skybox）にそろえる（床は
            // sun にも照らされ、#E8E0E4 をそのまま足すと白く飛んだ）。Renderer に環境光を保存する欄は無いので、
            // CustomProvided の光のプローブに、つなぐたびに渡す。
            fitted = (boxMin, boxMax, litMin, litMax);
            PlaceInterior(boxMin, boxMax, litMin, litMax);
        }

        // 出し入れする家具（ベッドと、ベッドの範囲に入る家具）。一度に消したり動かしたりすると、寝る遷移と起きる遷移で、見えている
        // 家具が突然消えるので、フェードして消し、見えない間に動かす。
        sealed class Yield
        {
            public Transform Item;
            public CabinFade[] Fades;
            public Vector3 Home, Away;
            public bool ShouldYield, Yielded;
            public float Presence = 1f;

            public void SetPresence(float value)
            {
                Presence = value;
                foreach (var fade in Fades) fade.SetPresence(value);
            }
        }

        const float YieldFadeSeconds = 0.35f;
        Yield[] yields;
        CabinFade[] bedFades;
        // ベッドを使っている（よける家具を片づける）か、ベッドの目標の不透明度と、いまの不透明度。
        bool bedInUse;
        float bedPresenceTarget;
        float bedPresence;
        // ベッドを出す位置。いまの位置からこれより離れるときは、フェードして消し、見えない間に動かす。
        Vector3 bedTarget;
        Quaternion bedTargetRotation;
        const float BedSlideDistance = 0.1f, BedSlideAngle = 1f;

        void PrepareYields()
        {
            if (yields != null) return;
            yields = new Yield[bedYields.Length];
            for (var i = 0; i < yields.Length; i++)
            {
                var home = bedYields[i].localPosition;
                yields[i] = new Yield { Item = bedYields[i], Fades = bedYields[i].GetComponentsInChildren<CabinFade>(true), Home = home, Away = home + bedYieldOffsets[i] };
            }
            bedFades = sleepBed.GetComponentsInChildren<CabinFade>(true);
        }

        // 立つ位置はベッドの範囲の中にあるので、半透明のベッドをアバターのあとに重ねると、脚が透けて見える。消す時間と出す時間を縮めて
        // 避けると、ベッドの無い所に座る時間ができた。そのため、フェードの間は、部屋、ベッド、アバターの順に描く。
        // ベッドは、内側の面が透けないようにデプスを書くので、アバターを描く前に、ベッドの範囲のデプスを戻す。
        const int AvatarSortingOrder = 10;
        Transform avatar;
        Renderer[] raised;

        public void SetAvatar(Transform value) => avatar = value;

        void SetBedPresence(float value)
        {
            bedPresence = value;
            var fading = value > 0f && value < 1f;
            foreach (var fade in bedFades) fade.SetPresence(value, fading);
            // 使っていない側の部屋にも ShowBed が値を渡す。その部屋では Update が動かず、アバターの描画順を戻せない（Item 95）。
            DrawAvatarAfterBed(fading && isActiveAndEnabled);
        }

        public bool BedFading => raised != null;

        void DrawAvatarAfterBed(bool on)
        {
            if (on == (raised != null)) return;
            foreach (var reset in bedDepthResets) reset.enabled = on;
            if (on) raised = avatar != null ? System.Array.FindAll(avatar.GetComponentsInChildren<Renderer>(true), DrawsWithBed) : System.Array.Empty<Renderer>();
            foreach (var renderer in raised) if (renderer != null) renderer.sortingOrder += on ? AvatarSortingOrder : -AvatarSortingOrder;
            if (!on) raised = null;
        }

        // アバターの Renderer を全部は上げない。半透明の服も上げると、フェード中の家具より後に描かれ、家具が書いたデプスで、カメラと
        // アバターの間にある家具の形に欠ける。服は、上げなくても、ベッド（フェードの間は不透明の物と一緒に描く）より後に描かれる。
        // CabinFade を付けた持ち物（お菓子の器）は、フェードを終えると不透明の材質に替わるので、いま半透明でも上げる。
        static bool DrawsWithBed(Renderer renderer) => renderer.TryGetComponent<CabinFade>(out _)
            || System.Array.Exists(renderer.sharedMaterials, m => m != null && m.renderQueue <= (int)UnityEngine.Rendering.RenderQueue.GeometryLast);

        void OnDisable() => DrawAvatarAfterBed(false);

        // ベッドを、床の中心 center（世界の座標）に、rotation（頭の端が -Z の向きを、世界の向きに直したもの）で出す。大きさは寝室と同じ。
        public void ShowBed(bool inUse, float presence, Vector3 center, Quaternion rotation)
        {
            if (sleepBed == null) return;
            PrepareYields();
            (bedInUse, bedPresenceTarget) = (inUse, presence);
            if (!InBedroom) return;
            var bed = default(Bounds);
            if (inUse || presence > 0f)
            {
                (bedTarget, bedTargetRotation) = (center, rotation);
                sleepBed.localScale = Vector3.one * cabinScale;
                SetBedPresence(bedPresence);
                sleepBed.gameObject.SetActive(true);
                var (position, turn) = (sleepBed.position, sleepBed.rotation);
                sleepBed.SetPositionAndRotation(bedTarget, bedTargetRotation);
                bed = FootprintOf(sleepBed);
                if (bedPresence > 0f)
                {
                    sleepBed.SetPositionAndRotation(position, turn);
                    // 寝る遷移では、体を載せて上がるので、高さはその場で合わせる。
                    if (!BedIsAway()) sleepBed.position = new Vector3(position.x, bedTarget.y, position.z);
                }
            }
            foreach (var yield in yields)
            {
                var home = FootprintOf(yield.Item);
                home.center += yield.Item.parent.TransformVector(yield.Home - yield.Item.localPosition);
                yield.ShouldYield = inUse && bed.Intersects(home);
            }
        }

        // 掛け布団の、point の真下か真上の表面の高さ（世界の座標）。
        public bool TryGetBlanketHeight(Vector3 point, out float height)
        {
            height = 0f;
            if (blanketSurface == null || !blanketSurface.gameObject.activeInHierarchy) return false;
            var bounds = blanketSurface.bounds;
            var from = new Vector3(point.x, bounds.max.y + 0.01f, point.z);
            if (!blanketSurface.Raycast(new Ray(from, Vector3.down), out var hit, bounds.size.y + 0.02f)) return false;
            height = hit.point.y;
            return true;
        }

        // 部屋を置き直したあと、ベッドと、よける家具を、いまのアクティビティの位置に出す。ELF-MN1 をつなぐまで、その部屋は無効で、まだ置かれて
        // いない。その間に ShowBed が求めた値は、部屋を置くと使えない。フェードしないのは、つないだ直後の構図を動かさない（SrdViewSpaceFit.Arrange）のと同じ。
        void SettleYields()
        {
            if (yields == null || !InBedroom) return;
            ShowBed(bedInUse, bedPresenceTarget, bedTarget, bedTargetRotation);
            foreach (var yield in yields)
            {
                yield.Yielded = yield.ShouldYield;
                yield.Item.localPosition = yield.Yielded ? yield.Away : yield.Home;
                yield.SetPresence(1f);
            }
            SetBedPresence(bedPresenceTarget);
            if (bedPresence > 0f) sleepBed.SetPositionAndRotation(bedTarget, bedTargetRotation);
            sleepBed.gameObject.SetActive(bedPresence > 0f);
            if (lamp != null) PlaceLampAtSource();
            ApplyLamp();
        }

        void Update() => UpdateYields(Time.deltaTime / YieldFadeSeconds);

        void UpdateYields(float step)
        {
            if (yields == null || !InBedroom) return;
            foreach (var yield in yields)
            {
                var target = yield.Yielded == yield.ShouldYield ? 1f : 0f;
                if (yield.Presence == target) continue;
                yield.SetPresence(Mathf.MoveTowards(yield.Presence, target, step));
                if (yield.Presence == 0f)
                {
                    yield.Yielded = yield.ShouldYield;
                    yield.Item.localPosition = yield.Yielded ? yield.Away : yield.Home;
                    if (lamp != null) PlaceLampAtSource();
                }
                ApplyLamp();
            }
            var wanted = bedPresenceTarget > 0f;
            var away = wanted && BedIsAway();
            if (wanted && !away)
                sleepBed.SetPositionAndRotation(Vector3.MoveTowards(sleepBed.position, bedTarget, BedSlideDistance * step), bedTargetRotation);
            var presence = away ? 0f : bedPresenceTarget;
            if (bedPresence == presence) return;
            SetBedPresence(Mathf.MoveTowards(bedPresence, presence, step));
            if (bedPresence > 0f) return;
            if (wanted) sleepBed.SetPositionAndRotation(bedTarget, bedTargetRotation);
            else sleepBed.gameObject.SetActive(false);
        }

        bool BedIsAway()
        {
            var offset = bedTarget - sleepBed.position;
            offset.y = 0f;
            return offset.magnitude > BedSlideDistance || Quaternion.Angle(sleepBed.rotation, bedTargetRotation) > BedSlideAngle;
        }

        // ランプは、サイドテーブルと一緒にフェードする。
        void ApplyLamp()
        {
            if (lamp == null) return;
            var presence = 1f;
            if (yields != null && Interior?.LampSource != null)
                foreach (var yield in yields) if (Interior.LampSource.IsChildOf(yield.Item)) presence = yield.Presence;
            // dayLevel を掛けるのは、踊る間に、昼も点けておく灯りを消すため。
            var level = Interior != null ? Mathf.Max(lampLevel, Interior.LampByDay * dayLevel) : lampLevel;
            lamp.intensity = level * (Interior != null ? Interior.LampIntensity : lampIntensity) * presence;
        }

        static Bounds FootprintOf(Transform item)
        {
            // 舞台の覆いは、準備のフレームで範囲を広げる（DanceStage.Warm）ので、除く。
            var renderers = System.Array.FindAll(item.GetComponentsInChildren<Renderer>(), r => r.name != DanceStage.CoverName);
            var bounds = renderers[0].bounds;
            foreach (var renderer in renderers) bounds.Encapsulate(renderer.bounds);
            // 寝る遷移の間はベッドが床の下から上がるので、高さは見ない。
            bounds.Expand(new Vector3(0f, 100f, 0f));
            return bounds;
        }

        void PlaceLampAtSource()
        {
            if (Interior?.LampSource != null) lamp.transform.position = Interior.LampSource.position + Vector3.up * 0.2f;
        }

        // 内装を、anchor をアバターの真後ろの壁の面（奥の壁と同じ位置）に、床を立つ床に重ねて置く。cabin は奥へ向かう向き（-Z）に
        // 窓があるので、180 度回して、見る人の側（-Z）へ部屋が広がるようにする。奥の壁と床の面は、寝室の壁と床が代わるので隠す。
        void PlaceCabin(Vector3 litMin, Vector3 litMax)
        {
            if (cabin == null) return;
            foreach (var face in new[] { "Back", "Floor" }) transform.Find(face).GetComponent<Renderer>().enabled = false;
            var rotation = Quaternion.Euler(0f, 180f, 0f);
            var wall = new Vector3((litMin.x + litMax.x) / 2f, litMin.y, litMax.z);
            cabin.localRotation = rotation;
            cabin.localScale = Vector3.one * cabinScale;
            var at = InBedroom ? wall : transform.InverseTransformPoint(standingAt + transform.forward * wallDistance);
            cabin.localPosition = new Vector3(at.x, wall.y - sink, at.z) - rotation * (anchor * cabinScale);
            FrontClipPoint = new Vector3(wall.x, (litMin.y + litMax.y) / 2f, wall.z - cabinDepth * cabinScale);
            HasFrontClip = true;
        }

        // 寝室の手前の壁の内側の面（部屋の根の座標。壁の面の 1 点）。見る人の位置（端末の画面のカメラ）は、寝室の奥行きより手前にあり、
        // 寝室の手前の壁を外側から映すので、SrdViewSpaceFit がカメラの near をこの点の奥にする。寝室が無いときは HasFrontClip が false。
        public Vector3 FrontClipPoint { get; private set; }
        public bool HasFrontClip { get; private set; }

        // カメラ（見る人の位置 eye）が、寝室の奥の壁の裏（壁の外側）にあるときは、壁、窓、カーテン（上へ続けた壁も含む）をフェードして消し、
        // 壁の裏の床を出す（The Sims 4 の Walls Cutaway。EA の公式の文書は見つけられず、EA のフォーラムで利用者が説明している動作として、
        // カメラと人物の間の壁だけを隠す）。一度に消すと、回している途中で壁が突然無くなるので、半透明にして CutawayFadeSeconds で消す
        // （遮るものを半透明にするのは、Unity のゲームで広く使われる。CabinFade）。壁の表は +z。
        const float CutawayFadeSeconds = 0.35f;
        // カメラとアバターの間に入った家具を、この不透明度まで薄くする。0 にすると家具の場所が分からなくなるので、うっすら残す。
        const float OccludedAlpha = 0.2f;
        const float OcclusionFadeSeconds = 0.25f;
        // walls と occluders を集めた内装。
        RoomInterior cutawayFor;
        float wallAlpha = 1f;
        readonly System.Collections.Generic.List<CabinFade> walls = new();
        readonly System.Collections.Generic.List<CabinFade> occluders = new();
        CabinFade floorBehind;
        float floorAlpha;

        void PrepareFades()
        {
            if (cutawayFor == Interior) return;
            cutawayFor = Interior;
            walls.Clear();
            occluders.Clear();
            floorBehind = System.Array.Find(cabin.GetComponentsInChildren<CabinFade>(true), f => f.name == "CabinFloorBehind");
            foreach (var fade in cabin.GetComponentsInChildren<CabinFade>(true)) if (fade != floorBehind) (fade.IsWall ? walls : occluders).Add(fade);
            if (InBedroom) occluders.AddRange(sleepBed.GetComponentsInChildren<CabinFade>(true));
        }

        void ShowWallParts()
        {
            LightShade();
            Interior.SetSkyAlpha(wallAlpha);
            // 壁が薄くなる間は、壁の裏の床を出しておく（壁を透かして、床が見える）。見下ろす視点では、床が窓の外の空より手前に映るので、徐々に入れ替える。
            if (floorBehind != null) floorBehind.SetAlpha(floorAlpha);
        }

        // カメラ（見る人）が、奥の壁の裏にある。
        public bool EyeBehindWall { get; private set; }

        public void UpdateCutaway(Vector3 eye)
        {
            if (cabin == null) return;
            PrepareFades();
            var plane = cabin.TransformPoint(new Vector3(0f, 0f, Interior.WallZ));
            var normal = cabin.TransformDirection(Vector3.forward);
            EyeBehindWall = Vector3.Dot(eye - plane, normal) < 0f;
            var target = EyeBehindWall ? 0f : 1f;
            // 壁は裏から見ると描かれないので、床は、裏へ回ったらすぐに出す。
            var floor = EyeBehindWall ? 1f : Mathf.MoveTowards(floorAlpha, 0f, Time.deltaTime / CutawayFadeSeconds);
            if (Mathf.Approximately(wallAlpha, target) && Mathf.Approximately(floorAlpha, floor)) return;
            floorAlpha = floor;
            wallAlpha = Mathf.MoveTowards(wallAlpha, target, Time.deltaTime / CutawayFadeSeconds);
            foreach (var wall in walls)
            {
                wall.SetBehindAvatar(!EyeBehindWall);
                wall.SetAlpha(wallAlpha);
            }
            ShowWallParts();
        }

        // カメラを回している間（active）、見る人の位置 eye から、アバターの体の点 points へ向かう線に、家具が入るときは、その家具を薄くする。
        // 家具の範囲が点を含むとき（ベッドに寝ているアバターのベッドなど）は、アバターが家具の上にいるので、薄くしない。
        // 実在のゲームのやり方は、CabinFade のコメント。操作していないとき（自動の構図）は、active を false にして、全部を元に戻す。
        public void UpdateOcclusion(Vector3 eye, System.Collections.Generic.IReadOnlyList<Vector3> points, bool active)
        {
            if (cabin == null) return;
            PrepareFades();
            foreach (var fade in occluders)
            {
                var occluding = active && fade.gameObject.activeInHierarchy && IsOccluding(fade.Bounds, eye, points);
                var target = occluding ? OccludedAlpha : 1f;
                if (Mathf.Approximately(fade.Alpha, target)) continue;
                fade.SetAlpha(Mathf.MoveTowards(fade.Alpha, target, Time.deltaTime * (1f - OccludedAlpha) / OcclusionFadeSeconds));
            }
        }

        // 見る人の位置 eye から、アバターの体の点へ向かう線が、点に着く手前で家具の範囲に当たれば、その家具は体を遮る。
        // 家具の範囲が点を含むとき（ベッドに寝ているアバターのベッドなど）は、線が範囲の中から始まらないよう、eye が範囲の外にあるときだけ、手前の面で当たるかを見る。
        // 点が範囲の中にあるとき（寝ているアバターは、ベッドの範囲に体が入る）は、線が範囲に入る位置と点の距離が 0.15 m より長ければ、遮るとする
        // （体の手前に、家具の厚みが 0.15 m 以上あるとき）。
        static bool IsOccluding(Bounds bounds, Vector3 eye, System.Collections.Generic.IReadOnlyList<Vector3> points)
        {
            if (bounds.Contains(eye)) return false;
            for (var i = 0; i < points.Count; i++)
            {
                var toPoint = points[i] - eye;
                var distance = toPoint.magnitude;
                if (distance < 0.01f) continue;
                if (bounds.IntersectRay(new Ray(eye, toPoint / distance), out var hit) && hit < distance - 0.15f) return true;
            }
            return false;
        }

        Color tint = Color.white;
        readonly System.Collections.Generic.List<Transform> furniture = new();
        Light lamp;
        float lampLevel;
        float dayLevel = 1f;

        // sun の色に強さを掛けた値。
        Color sunlight = Color.black;

        // 壁の不透明度と、窓の外の夜の度合い。窓の外の雨（WindowRain）が合わせる。
        public float WallAlpha => wallAlpha;
        // 踊る間の舞台の不透明度（DanceStage）。舞台の光が変わる間、TimeOfDayLight が SetLamp を続けて呼ぶので、そのたびに LightShade が読む。
        public float StageLevel { private get; set; }
        public float NightLevel { get; private set; }

        // 時刻による部屋の環境光の色（TimeOfDayLight）。壁、床、家具に当てる。
        public void SetTint(Color value, Color sun)
        {
            tint = value;
            sunlight = sun;
            ApplyAmbient();
        }

        // 夜のランプの強さ（0〜1）、昼の光に掛ける強さ（雨の日は下げる）、窓の外の夜の度合い（0〜1）。
        // 踊る間は、ランプを消したまま窓の外を夜にするので、ランプの強さとは別に受け取る。
        public void SetLamp(float level, float day, float night)
        {
            NightLevel = night;
            lampLevel = level;
            dayLevel = day;
            ApplyLamp();
            if (daylight != null) daylight.intensity = (1f - level) * day * Interior.DaylightIntensity;
            LightShade();
        }

        // 昼に消えているランプの光を、見えない強さで出す（DanceStage.Warm）。光が 1 つ増えると、家具を描くシェーダーの種類も増える。次の SetLamp で戻る。
        public void WarmLamp()
        {
            if (lamp != null) lamp.intensity = Mathf.Max(lamp.intensity, 0.004f);
        }

        void ApplyAmbient()
        {
            var wallAmbient = new SphericalHarmonicsL2();
            wallAmbient.AddAmbientLight(roomAmbient * tint);
            var floorAmbient = FloorAmbient(roomAmbient * tint);
            foreach (var (face, sh) in new[] { ("Back", wallAmbient), ("Floor", floorAmbient) })
            {
                var block = new MaterialPropertyBlock();
                block.CopySHCoefficientArraysFrom(new[] { sh });
                var renderer = transform.Find(face)?.GetComponent<Renderer>();
                if (renderer != null) renderer.SetPropertyBlock(block);
            }
            foreach (var lit in furniture.ToArray()) LightFurniture(lit);
            if (cabin != null) LightFurniture(cabin);
            if (sleepBed != null) LightFurniture(sleepBed);
            LightShade();
        }

        // 窓の外の空。index と next は TimeOfDayLight.skies の番号で、blend は next を混ぜる割合。
        public void SetSky(int index, int next, float blend)
        {
            foreach (var i in interiors) i.SetSky(index, next, blend);
        }

        // TimeOfDayLight.skies の数。
        public const int SkyCount = 4;

        // 昼も電球の飾りは少し光らせる（消すと、窓の下の茶色の粒にしか見えない）。
        const float DayBulbLevel = 0.45f;

        // ランプのかさ、電球を、灯りの強さに合わせて光らせる（ランプは、昼は光らせない）。LightFurniture が PropertyBlock を作り直すので、そのあとに足す。
        void LightShade()
        {
            var block = new MaterialPropertyBlock();
            void Glow(Renderer renderer, string property, Color color)
            {
                renderer.GetPropertyBlock(block);
                block.SetColor(property, color);
                renderer.SetPropertyBlock(block);
            }
            if (Interior == null) return;
            if (Interior.LampSource != null)
                foreach (var renderer in Interior.LampSource.GetComponentsInChildren<Renderer>(true))
                    Glow(renderer, "_EmissionColor", Color.Lerp(LampColor, Color.white, 0.35f) * lampLevel);
            var level = Mathf.Lerp(DayBulbLevel, 1f, lampLevel);
            foreach (var bulb in Interior.Bulbs) Glow(bulb, "_EmissionColor", Color.white * level);
            // にじむ光は、暗い部屋でだけ目立たせる。壁を消している間は、壁と一緒に消す。踊る間は、舞台の壁より手前にある物の光が
            // 残らないように、舞台が現れるにつれて薄くする。
            foreach (var halo in Interior.Halos)
            {
                Glow(halo, "_Color", new Color(1f, 0.74f, 0.42f, Mathf.Lerp(0.18f, 0.75f, lampLevel) * wallAlpha * (1f - StageLevel)));
                halo.enabled = wallAlpha > 0f;
            }
        }

        static readonly Color LampColor = new Color(1f, 0.68f, 0.38f);

        // 夜のランプ。内装のランプ（RoomInterior.LampSource）の位置から、橙の点光源で照らす。無いときは、アバターが動く範囲の左奥の高い所から、奥の壁と床だけを照らす。
        // 光の当たる層は、スポットと同じ（壁と床と家具。アバターには当てない）。
        void PlaceLamp(Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax)
        {
            if (lamp == null)
            {
                var holder = new GameObject("Lamp");
                holder.transform.SetParent(transform, false);
                lamp = holder.AddComponent<Light>();
                lamp.type = LightType.Point;
                lamp.color = LampColor;
                lamp.shadows = LightShadows.None;
                // 既定（Auto）だと、寝室の外へ続けた大きな壁では、中心がランプから遠いのでピクセルライトに選ばれず、窓の右の壁に明るさの境目が出た。
                lamp.renderMode = LightRenderMode.ForcePixel;
                lamp.cullingMask = transform.Find("Spot").GetComponent<Light>().cullingMask;
            }
            if (Interior?.LampSource != null)
            {
                PlaceLampAtSource();
                lamp.range = Interior.LampRange;
            }
            else
            {
                lamp.transform.localPosition = new Vector3(Mathf.Lerp(litMin.x, litMax.x, 0.15f), Mathf.Lerp(litMin.y, litMax.y, 0.65f), boxMax.z - 0.25f * (boxMax.z - boxMin.z));
                lamp.range = Vector3.Distance(lamp.transform.localPosition, new Vector3(litMax.x, litMin.y, boxMax.z)) * 1.2f;
            }
            ApplyLamp();
        }

        // 昼の寝室の壁と床を照らす点光源。寝室のモデルに付いている天井の照明の代わり。天井の照明は、ピクセル単位で当たるか頂点単位で当たるかが
        // メッシュごとに変わり、寝室の壁と外へ続けた壁の境目に段差が出たので、SceneBuilder が外している。環境光を上げる方法は、壁が
        // ほとんど明るくならず、sun も当たるラグだけが白くなったので採らなかった。位置は内装ごとに決める（RoomInterior.Daylight）。
        Light daylight;

        void PlaceDaylight()
        {
            if (cabin == null) return;
            if (daylight == null)
            {
                var holder = new GameObject("Daylight");
                holder.transform.SetParent(transform, false);
                daylight = holder.AddComponent<Light>();
                daylight.type = LightType.Point;
                daylight.shadows = LightShadows.None;
                daylight.renderMode = LightRenderMode.ForcePixel;
            }
            daylight.range = Interior.DaylightRange;
            daylight.cullingMask = 1 << transform.Find("Back").gameObject.layer | (Interior.FurnitureLit ? 1 << transform.Find("Floor").gameObject.layer : 0);
            daylight.transform.position = cabin.TransformPoint(Interior.Daylight);
            daylight.intensity = (1f - lampLevel) * dayLevel * Interior.DaylightIntensity;
        }

        // 床の環境光。壁の暖かい白の色を、シーンの既定の環境光（Skybox）の明るさにそろえる。
        static SphericalHarmonicsL2 FloorAmbient(Color roomAmbient) => FloorAmbient(roomAmbient, Color.white);

        // scale は、明るさをそろえたあとに掛ける色。
        static SphericalHarmonicsL2 FloorAmbient(Color roomAmbient, Color scale)
        {
            var wallAmbient = new SphericalHarmonicsL2();
            wallAmbient.AddAmbientLight(roomAmbient);
            var scene = RenderSettings.ambientProbe;
            var level = (scene[0, 0] + scene[1, 0] + scene[2, 0]) / (wallAmbient[0, 0] + wallAmbient[1, 0] + wallAmbient[2, 0]);
            var scaled = new SphericalHarmonicsL2();
            for (var channel = 0; channel < 3; channel++)
                for (var i = 0; i < 9; i++) scaled[channel, i] = wallAmbient[channel, i] * level * scale[channel];
            return scaled;
        }

        // 家具の、見る人の側の面は sun の陰になり、床と同じ環境光だけだと壁より暗い灰色に沈む。昼の点光源を家具にも当てる方法は、
        // 家具の数だけ描く回数が増えるので採らず、環境光を上げる。
        static readonly Color FurnitureAmbient = new Color(1.80f, 1.62f, 1.46f);

        // 家具（Item 62 の机と椅子）に、床と同じ色の環境光を当てる。家具はシーンの既定の環境光のままだと、Skybox の青みで
        // Default-Material の白が水色になった（Item 62 回 2 のレビュー）。家具の Renderer は、SceneBuilder が lightProbeUsage を
        // CustomProvided にしてある。部屋が無効の間（端末の画面）も、値は Room.prefab の roomAmbient から決まる。
        public void LightFurniture(Transform lit)
        {
            if (!furniture.Contains(lit)) furniture.Add(lit);
            var block = new MaterialPropertyBlock();
            var level = lit == cabin ? Interior.Ambient : 1f;
            var ambient = FloorAmbient(roomAmbient * tint, Color.white * level);
            var furnitureAmbient = FloorAmbient(roomAmbient * tint, FurnitureAmbient * level);
            var shell = transform.Find("Back").gameObject.layer;
            // VRSuya の抱き枕やノート PC などの lilToon は、sun と環境光の和を _LightMaxLimit（1）で、色ごとに頭打ちにする。和が 1 を超えると、
            // 夕方は赤と緑が 1 に張り付いて青だけが下がり、白い物が黄緑に寄るので、和が 1 に収まる環境光を渡す。
            var limitedAmbient = ambient * AmbientRoom(ambient);
            static bool LimitsLight(Renderer renderer) => System.Array.Exists(renderer.sharedMaterials, m => m != null && m.HasProperty("_LightMaxLimit"));
            foreach (var renderer in lit.GetComponentsInChildren<Renderer>(true))
            {
                block.CopySHCoefficientArraysFrom(new[] { renderer.gameObject.layer == shell ? ambient : LimitsLight(renderer) ? limitedAmbient : furnitureAmbient });
                renderer.SetPropertyBlock(block);
            }
        }

        // sunlight に足しても、どの色も 1 を超えないように、ambient に掛ける割合。このプロジェクトはガンマの色空間なので、シェーダーは
        // 環境光をガンマの値に直してから足す。
        float AmbientRoom(SphericalHarmonicsL2 ambient)
        {
            var color = new Color[1];
            ambient.Evaluate(new[] { Vector3.up }, color);
            var scale = 1f;
            for (var i = 0; i < 3; i++) scale = Mathf.Min(scale, Mathf.GammaToLinearSpace(Mathf.Max(0f, 1f - sunlight[i])) / Mathf.Max(color[0][i], 0.001f));
            return scale;
        }

        static void Place(Transform face, Vector3 position, Quaternion rotation, Vector2 size, Vector2 tiling)
        {
            face.localPosition = position;
            face.localRotation = rotation;
            face.localScale = new Vector3(size.x, size.y, 1f);
            // 面ごとに並べる数が違うので、面ごとのマテリアル（Renderer.material）にする。
            face.GetComponent<Renderer>().material.mainTextureScale = tiling;
        }
    }
}
