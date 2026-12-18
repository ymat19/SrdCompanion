using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // 着ているルームウェアの outfits[].grabs（Item 81 の設計書 5 節）を、端末の画面のドラッグで動かす。
    // あいかわらぼのルームウェアは、VRChat で PhysBone を掴んで動かし、Animator Controller（relax_RoomWear.controller）の状態が
    // .anim（ブレンドシェイプ、メッシュの表示、ParentConstraint の重み）を再生する。見た目を変えるのは .anim だけなので、PhysBone は再現せず、
    // ドラッグから同じパラメーター（Squish、Stretch）を計算し、同じ遷移を enum で行う。閾値と時間は controller と .anim の値である。
    // 作者の Animator Controller と .anim を使わないのは、.anim のパスがプレハブのルートからの相対で、Modular Avatar の Merge Animator が
    // 書き換える前提であり、VRM の階層（bake、リネーム、色違いの複製）と一致しないためである。
    public sealed class OutfitGrabs : MonoBehaviour
    {
        [SerializeField] CompanionScreen screen;
        [SerializeField] Camera screenCamera;
        // relax_RoomWear の petin.wav（0.167 秒）。SceneBuilder が素材のコピーから渡す。
        [SerializeField] AudioClip petin;
        [SerializeField] AudioSource replyAudio;

        // Apple Human Interface Guidelines の、最小のヒット領域（pt）。
        const float HitPoints = 44f;
        // relax_RoomWear.controller の遷移の閾値（Pants_Squish）と、ParentConstraint の source のブレンドの秒数。
        const float PantsOn = 0.08f, PantsOff = 0.05f, PantsOn2 = 0.4f, PantsOn2Back = 0.36f, PantsOn3 = 0.75f, PantsOn3Back = 0.7f;
        const float PantsOnBlend = 0.083f, PantsStepBlend = 0.2f;
        // ぱんつぺちぺち: 引き延ばした値（Stretch）の閾値と、各状態の .anim の秒数。
        const float PantiesStretch = 0.8f, PantiesRiseSeconds = 1f, PantiesSoundDrop = 0.05f, PantiesSoundSeconds = 0.167f, PantiesSoundStart = 90f;

        enum PantsState { Off, On, On2, On3 }
        enum PantiesState { Off, On, Stretched, Sound }

        sealed class Grab
        {
            public AvatarProfile.OutfitGrab def;
            public Transform[] handle;
            public Transform tip;
            public SkinnedMeshRenderer morphRenderer;
            public int morphIndex = -1;
            // ドラッグの値（belly と pants は 0〜1 の累積。panties は掴んでいる間の Stretch）。
            public float value;
            public float weight;
            public float target;
            public float speed;
            // pants
            public PantsState pants;
            public Renderer[] worn = new Renderer[0];
            public Renderer[] down = new Renderer[0];
            public readonly List<(ParentConstraint constraint, int count)> constraints = new();
            public float[] sourceWeights = { 1f, 0f, 0f };
            public float[] sourceTargets = { 1f, 0f, 0f };
            public float sourceBlend = PantsOnBlend;
            public float height;
            // panties
            public PantiesState panties;
            public float soundTimer;
            public AudioSource audio;
            public float length;
        }

        GameObject avatar;
        Dictionary<string, Transform> nodes;
        readonly List<Grab> grabs = new();
        Grab active;
        Vector2 startViewport;
        float startValue;
        Vector3 startHandle;

        // AvatarBootstrap.AvatarReady から受ける。CompanionScreen.SetOutfits のあとに呼ばれるので、いまの服から始める。
        public void Setup(GameObject avatarObject)
        {
            avatar = avatarObject;
            nodes = avatar.GetComponentsInChildren<Transform>(true).GroupBy(t => t.name).ToDictionary(g => g.Key, g => g.First());
            screen.OutfitWorn += Switch;
            screen.GrabBegan += Begin;
            screen.GrabMoved += Drag;
            screen.GrabEnded += End;
            if (screen.Outfit != null) Switch(screen.Outfit);
        }

        void OnDestroy()
        {
            if (screen == null) return;
            screen.OutfitWorn -= Switch;
            screen.GrabBegan -= Begin;
            screen.GrabMoved -= Drag;
            screen.GrabEnded -= End;
        }

        Transform Node(string name)
        {
            if (nodes.TryGetValue(name, out var node)) return node;
            Debug.LogWarning($"[OutfitGrabs] ノード {name} が見つからない");
            return null;
        }

        Renderer[] Renderers(string name) => string.IsNullOrEmpty(name) ? new Renderer[0] : Node(name)?.GetComponentsInChildren<Renderer>(true) ?? new Renderer[0];

        // 服を替えたら、前の服のずれを戻し、いまの服の掴むギミックを始める。
        void Switch(AvatarProfile.Outfit outfit)
        {
            foreach (var grab in grabs) Reset(grab);
            grabs.Clear();
            active = null;
            foreach (var def in outfit.grabs)
            {
                var grab = new Grab { def = def, handle = def.handle.Select(Node).Where(n => n != null).ToArray(), tip = string.IsNullOrEmpty(def.tip) ? null : Node(def.tip) };
                if (grab.handle.Length == 0) continue;
                if (def.morph != null && !string.IsNullOrEmpty(def.morph.name))
                {
                    grab.morphRenderer = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == def.morph.mesh);
                    grab.morphIndex = grab.morphRenderer != null && grab.morphRenderer.sharedMesh != null ? grab.morphRenderer.sharedMesh.GetBlendShapeIndex(def.morph.name) : -1;
                    if (grab.morphIndex < 0)
                    {
                        Debug.LogWarning($"[OutfitGrabs] ブレンドシェイプ {def.morph.mesh}/{def.morph.name} が見つからない");
                        continue;
                    }
                }
                if (grab.tip != null) grab.length = Vector3.Distance(grab.handle[0].position, grab.tip.position);
                if (def.kind == "pants") SetupPants(grab);
                if (def.kind == "panties" && petin != null)
                {
                    grab.audio = grab.handle[0].gameObject.AddComponent<AudioSource>();
                    grab.audio.playOnAwake = false;
                    grab.audio.clip = petin;
                    // 返答の音声（SceneBuilder が avatar に付けた AudioSource）と同じ 2D にする。VRChat の VRC Spatial Audio は Unity に同じ設定が無い。
                    grab.audio.spatialBlend = replyAudio != null ? replyAudio.spatialBlend : 0f;
                    grab.audio.volume = 1f;
                }
                grabs.Add(grab);
            }
            Debug.Log($"[OutfitGrabs] 服 {outfit.id} の掴むギミック {grabs.Count} 個: {string.Join("、", grabs.Select(g => $"{g.def.id}（{g.def.kind}、掴む点 {string.Join("+", g.handle.Select(h => h.name))}、長さ {g.length:F3} m）"))}");
        }

        void SetupPants(Grab grab)
        {
            grab.worn = Renderers(grab.def.worn);
            grab.down = Renderers(grab.def.down);
            foreach (var cdef in grab.def.constraints)
            {
                var bone = Node(cdef.bone);
                if (bone == null) continue;
                var constraint = bone.gameObject.AddComponent<ParentConstraint>();
                foreach (var source in cdef.sources)
                {
                    var node = Node(source.node);
                    if (node == null) continue;
                    var index = constraint.AddSource(new ConstraintSource { sourceTransform = node, weight = 0f });
                    constraint.SetTranslationOffset(index, source.position);
                    constraint.SetRotationOffset(index, source.rotation);
                }
                constraint.translationAtRest = bone.localPosition;
                constraint.rotationAtRest = bone.localEulerAngles;
                constraint.weight = 1f;
                constraint.locked = true;
                constraint.constraintActive = true;
                grab.constraints.Add((constraint, constraint.sourceCount));
            }
            ApplyPants(grab, true);
        }

        void Reset(Grab grab)
        {
            if (grab.morphRenderer != null && grab.morphIndex >= 0) grab.morphRenderer.SetBlendShapeWeight(grab.morphIndex, 0f);
            foreach (var (constraint, _) in grab.constraints) if (constraint != null) Destroy(constraint);
            foreach (var r in grab.down) if (r != null) r.enabled = false;
            foreach (var r in grab.worn) if (r != null) r.enabled = true;
            if (grab.audio != null) Destroy(grab.audio);
        }

        // 押した位置に最も近い掴む点を掴む。距離は、画面に描いた大きさ（pt）で、44pt より小さいものだけである。
        // 設計書 5.2 は PhysBone の radius の投影との大きい方を使うが、掴む点の radius はどれも 44pt より小さいので、44pt を使う。
        bool Begin(Vector2 viewport, Vector2 shownPoints)
        {
            Grab best = null;
            var bestDistance = HitPoints;
            foreach (var grab in grabs)
            {
                if (grab.def.kind == "panties" && !PantiesGrabbable()) continue;
                var p = screenCamera.WorldToViewportPoint(Handle(grab));
                if (p.z <= 0f) continue;
                var distance = Vector2.Scale(p - (Vector3)viewport, shownPoints).magnitude;
                if (distance >= bestDistance) continue;
                best = grab;
                bestDistance = distance;
            }
            if (best == null) return false;
            active = best;
            startViewport = viewport;
            startValue = best.value;
            startHandle = Handle(best);
            Debug.Log($"[OutfitGrabs] 掴んだ: {best.def.id}（押した位置との距離 {bestDistance:F1} pt、値 {best.value:F2}）");
            return true;
        }

        bool PantiesGrabbable() => grabs.Any(g => g.def.kind == "pants" && g.pants != PantsState.Off);

        Vector3 Handle(Grab grab) => grab.handle.Aggregate(Vector3.zero, (sum, h) => sum + h.position) / grab.handle.Length;

        // 指の移動（正規化座標）を、掴んだ点の深度での、カメラに平行な面のワールドの移動にする。
        Vector3 WorldMove(Vector2 viewportDelta, Vector3 at)
        {
            var depth = screenCamera.WorldToViewportPoint(at).z;
            var height = 2f * depth * Mathf.Tan(screenCamera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            var width = height * screenCamera.aspect;
            return screenCamera.transform.right * (viewportDelta.x * width) + screenCamera.transform.up * (viewportDelta.y * height);
        }

        void Drag(Vector2 viewport)
        {
            if (active == null) return;
            var move = WorldMove(viewport - startViewport, startHandle);
            switch (active.def.kind)
            {
                case "belly":
                    // ONAKA_PB01 から PB02 までの長さで割った、上向きの移動。
                    active.value = Mathf.Clamp01(startValue + Vector3.Dot(move, Vector3.up) / Mathf.Max(active.length, 0.001f));
                    break;
                case "pants":
                    // PantsL01 から PantsL06 までの高さの差で割った、下向きの移動。押した時点の値に足すので、止めた位置から続けて掴める。
                    active.value = Mathf.Clamp01(startValue + Vector3.Dot(move, Vector3.down) / Mathf.Max(active.height, 0.001f));
                    break;
                case "panties":
                    var direction = (active.tip.position - active.handle[0].position).normalized;
                    active.value = Mathf.Clamp01(Vector3.Dot(move, direction) / Mathf.Max(active.length, 0.001f));
                    break;
            }
        }

        void End()
        {
            if (active == null) return;
            Debug.Log($"[OutfitGrabs] 放した: {active.def.id}（値 {active.value:F2}）");
            // allowPosing 0 の掴む点（ぱんつ）は、放すと戻る。
            if (!active.def.pose && active.def.kind == "panties") active.value = 0f;
            active = null;
        }

        void Update()
        {
            if (grabs.Count == 0) return;
            var pants = grabs.FirstOrDefault(g => g.def.kind == "pants");
            foreach (var grab in grabs)
            {
                switch (grab.def.kind)
                {
                    case "belly": UpdateBelly(grab); break;
                    case "pants": UpdatePants(grab); break;
                    case "panties": UpdatePanties(grab, pants); break;
                }
            }
        }

        void UpdateBelly(Grab grab)
        {
            var on = grab.value > grab.def.on;
            var target = on ? 100f : 0f;
            if (target != grab.target) Debug.Log($"[OutfitGrabs] {grab.def.id}: {(on ? "ON" : "OFF")}（値 {grab.value:F2}）");
            grab.target = target;
            grab.weight = Mathf.MoveTowards(grab.weight, grab.target, 100f / Mathf.Max(grab.def.seconds, 0.01f) * Time.deltaTime);
            grab.morphRenderer.SetBlendShapeWeight(grab.morphIndex, grab.weight);
        }

        void UpdatePants(Grab grab)
        {
            var squish = grab.value;
            var before = grab.pants;
            switch (grab.pants)
            {
                case PantsState.Off: if (squish > PantsOn) grab.pants = PantsState.On; break;
                case PantsState.On:
                    if (squish < PantsOff) grab.pants = PantsState.Off;
                    else if (squish > PantsOn2) grab.pants = PantsState.On2;
                    break;
                case PantsState.On2:
                    if (squish < PantsOn2Back) grab.pants = PantsState.On;
                    else if (squish > PantsOn3) grab.pants = PantsState.On3;
                    break;
                case PantsState.On3: if (squish < PantsOn3Back) grab.pants = PantsState.On2; break;
            }
            if (grab.pants != before)
            {
                Debug.Log($"[OutfitGrabs] {grab.def.id}: {before} → {grab.pants}（Squish {squish:F2}）");
                grab.sourceTargets = grab.pants switch
                {
                    PantsState.Off => new[] { 1f, 0f, 0f },
                    PantsState.On3 => new[] { 0f, 0f, 1f },
                    _ => new[] { 0f, 1f, 0f },
                };
                grab.sourceBlend = before == PantsState.Off || grab.pants == PantsState.Off ? PantsOnBlend : PantsStepBlend;
                ApplyPants(grab, false);
            }
            for (var i = 0; i < grab.sourceWeights.Length; i++)
                grab.sourceWeights[i] = Mathf.MoveTowards(grab.sourceWeights[i], grab.sourceTargets[i], Time.deltaTime / grab.sourceBlend);
            foreach (var (constraint, count) in grab.constraints)
            {
                if (constraint == null) continue;
                for (var i = 0; i < count && i < grab.sourceWeights.Length; i++)
                {
                    var source = constraint.GetSource(i);
                    source.weight = grab.sourceWeights[i];
                    constraint.SetSource(i, source);
                }
            }
        }

        // 履いた短パンと、下ろした短パンの表示を切り替える。作者の .anim は 0.033 秒で替える。
        void ApplyPants(Grab grab, bool initial)
        {
            var down = grab.pants != PantsState.Off;
            foreach (var r in grab.worn) if (r != null) r.enabled = !down;
            foreach (var r in grab.down) if (r != null) r.enabled = down;
            if (initial)
            {
                grab.height = grab.def.heightNodes.Length == 2 && Node(grab.def.heightNodes[0]) != null && Node(grab.def.heightNodes[1]) != null
                    ? Mathf.Abs(Node(grab.def.heightNodes[0]).position.y - Node(grab.def.heightNodes[1]).position.y) : 0.5f;
            }
        }

        void UpdatePanties(Grab grab, Grab pants)
        {
            var pantsDown = pants != null && pants.pants != PantsState.Off;
            switch (grab.panties)
            {
                case PantiesState.Off:
                    if (pantsDown) { grab.panties = PantiesState.On; Rise(grab); }
                    break;
                case PantiesState.On:
                    if (!pantsDown) { grab.panties = PantiesState.Off; Fall(grab, 0.5f); }
                    else if (active == grab && grab.value > PantiesStretch) grab.panties = PantiesState.Stretched;
                    break;
                case PantiesState.Stretched:
                    // 引き延ばして放した（IsGrabbed が false になった）ときに、Sound に入る。
                    if (active != grab)
                    {
                        grab.panties = PantiesState.Sound;
                        grab.weight = PantiesSoundStart;
                        grab.speed = PantiesSoundStart / PantiesSoundDrop;
                        grab.target = 0f;
                        grab.soundTimer = PantiesSoundSeconds;
                        if (grab.audio != null) grab.audio.PlayOneShot(petin);
                        Debug.Log($"[OutfitGrabs] {grab.def.id}: Sound（petin {(grab.audio != null ? "を鳴らした" : "の素材が無い")}）");
                    }
                    break;
                case PantiesState.Sound:
                    grab.soundTimer -= Time.deltaTime;
                    if (grab.soundTimer <= 0f) { grab.panties = pantsDown ? PantiesState.On : PantiesState.Off; if (pantsDown) Rise(grab); }
                    break;
            }
            grab.weight = Mathf.MoveTowards(grab.weight, grab.target, grab.speed * Time.deltaTime);
            grab.morphRenderer.SetBlendShapeWeight(grab.morphIndex, grab.weight);
        }

        static void Rise(Grab grab)
        {
            grab.target = 100f;
            grab.speed = 100f / PantiesRiseSeconds;
        }

        static void Fall(Grab grab, float seconds)
        {
            grab.target = 0f;
            grab.speed = 100f / seconds;
        }
    }
}
