using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;

namespace SrdCompanion
{
    // 着ているルームウェアの outfits[].toggles（Item 81）を、服装の設定の画面（CompanionScreen の Tray）のスイッチで切り替える。
    // あいかわらぼのルームウェアは、VRChat で PhysBone を掴んで動かし、Animator Controller（relax_RoomWear.controller）の状態が .anim
    // （ブレンドシェイプ、メッシュの表示、ParentConstraint の重み）を再生する。見た目を変えるのは .anim だけなので、PhysBone は再現せず、
    // スイッチの入り切りで同じ変化を起こす。時間は .anim の値である（へそ出し 0.5 秒、短パンの重み 0.083 秒、ぱんつの紐 1 秒）。
    // 画面のドラッグで掴む方式は、実機で動かなかったので使わない（オーナーの指示）。作者の Animator Controller と .anim を使わないのは、
    // .anim のパスがプレハブのルートからの相対で、Modular Avatar の Merge Animator が書き換える前提であり、VRM の階層
    // （bake、リネーム、色違いの複製）と一致しないためである。
    public sealed class OutfitToggles : MonoBehaviour
    {
        [SerializeField] CompanionScreen screen;

        const string PrefsKeyPrefix = "SrdCompanion.OutfitToggle.";
        // 短パンの ParentConstraint の source のブレンドの秒数（Pants_ON の .anim）。
        const float PantsBlend = 0.083f;

        sealed class Toggle
        {
            public AvatarProfile.OutfitToggle def;
            // 0〜1。スイッチは 0 か 1。
            public float value;
            public Renderer[] show = new Renderer[0];
            public SkinnedMeshRenderer[] renderers = new SkinnedMeshRenderer[0];
            public int[] indices = new int[0];
            public float weight;
            // pants
            public Renderer[] worn = new Renderer[0];
            public Renderer[] down = new Renderer[0];
            public readonly List<(ParentConstraint constraint, int count)> constraints = new();
            public float sourceWeight;
        }

        GameObject avatar;
        Dictionary<string, Transform> nodes;
        readonly List<Toggle> toggles = new();

        // 設定の画面に出す、いまの服のスイッチ（id、名前、いまの値）。
        public IReadOnlyList<(string id, string label, bool analog, float value)> Items => toggles.Select(t => (t.def.id, t.def.label, t.def.analog, t.value)).ToList();

        // AvatarBootstrap.AvatarReady から受ける。CompanionScreen.SetOutfits のあとに呼ばれるので、いまの服から始める。
        public void Setup(GameObject avatarObject)
        {
            avatar = avatarObject;
            nodes = avatar.GetComponentsInChildren<Transform>(true).GroupBy(t => t.name).ToDictionary(g => g.Key, g => g.First());
            screen.Toggles = this;
            screen.OutfitWorn += Switch;
            if (screen.Outfit != null) Switch(screen.Outfit);
        }

        void OnDestroy()
        {
            if (screen == null) return;
            screen.OutfitWorn -= Switch;
        }

        Transform Node(string name)
        {
            if (nodes.TryGetValue(name, out var node)) return node;
            Debug.LogWarning($"[OutfitToggles] ノード {name} が見つからない");
            return null;
        }

        Renderer[] Renderers(string name) => string.IsNullOrEmpty(name) ? new Renderer[0] : Node(name)?.GetComponentsInChildren<Renderer>(true) ?? new Renderer[0];

        // 服を替えたら、前の服の状態を戻し、いまの服のスイッチを、保存した値で始める。
        void Switch(AvatarProfile.Outfit outfit)
        {
            foreach (var toggle in toggles) Reset(toggle);
            toggles.Clear();
            foreach (var def in outfit.toggles)
            {
                var toggle = new Toggle { def = def, value = PlayerPrefs.GetFloat(PrefsKeyPrefix + def.id, def.defaultValue) };
                toggle.show = def.show.SelectMany(Renderers).ToArray();
                var renderersAndIndices = def.morphs.Select(m =>
                {
                    var renderer = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == m.mesh);
                    var index = renderer != null && renderer.sharedMesh != null ? renderer.sharedMesh.GetBlendShapeIndex(m.name) : -1;
                    if (index < 0) Debug.LogWarning($"[OutfitToggles] ブレンドシェイプ {m.mesh}/{m.name} が見つからない");
                    return (renderer, index);
                }).Where(x => x.index >= 0).ToArray();
                toggle.renderers = renderersAndIndices.Select(x => x.renderer).ToArray();
                toggle.indices = renderersAndIndices.Select(x => x.index).ToArray();
                if (!string.IsNullOrEmpty(def.down)) SetupPants(toggle);
                // 服を替えた直後は、時間をかけずに保存した状態にする。
                toggle.weight = toggle.value * 100f;
                toggle.sourceWeight = toggle.value > 0.5f ? 1f : 0f;
                Apply(toggle);
                toggles.Add(toggle);
            }
            Debug.Log($"[OutfitToggles] 服 {outfit.id} のスイッチ {toggles.Count} 個: {string.Join("、", toggles.Select(t => $"{t.def.id}（{t.value:F2}）"))}");
        }

        void SetupPants(Toggle toggle)
        {
            toggle.worn = Renderers(toggle.def.worn);
            toggle.down = Renderers(toggle.def.down);
            foreach (var cdef in toggle.def.constraints)
            {
                var bone = Node(cdef.bone);
                if (bone == null) continue;
                // 色違いの服に替えると、同じ骨に付け直す。Destroy は次のフレームまで残り、同じ骨に AddComponent すると null になる
                // （ParentConstraint は 1 つしか付けられない）ので、付いている物を再利用する。
                // `??` は、Unity のオブジェクトの「無い」（エディタでは偽の null）を判定できないので、! で比べる。
                var constraint = bone.GetComponent<ParentConstraint>();
                if (!constraint) constraint = bone.gameObject.AddComponent<ParentConstraint>();
                while (constraint.sourceCount > 0) constraint.RemoveSource(0);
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
                toggle.constraints.Add((constraint, constraint.sourceCount));
            }
        }

        // 履いた短パンの表示は、CompanionScreen.Wear（AvatarProfile.Wear）が服のノードで決めるので、ここでは戻さない。
        void Reset(Toggle toggle)
        {
            for (var i = 0; i < toggle.renderers.Length; i++) toggle.renderers[i].SetBlendShapeWeight(toggle.indices[i], 0f);
            foreach (var (constraint, _) in toggle.constraints) if (constraint != null) constraint.constraintActive = false;
            foreach (var r in toggle.down) if (r != null) r.enabled = false;
            foreach (var r in toggle.show) if (r != null) r.enabled = false;
        }

        public void Set(string id, float value)
        {
            var toggle = toggles.FirstOrDefault(t => t.def.id == id);
            if (toggle == null || Mathf.Approximately(toggle.value, value)) return;
            toggle.value = value;
            PlayerPrefs.SetFloat(PrefsKeyPrefix + id, value);
            PlayerPrefs.Save();
            Debug.Log($"[OutfitToggles] {id}: {value:F2}");
        }

        // 短パンは、下ろしたときだけ、履いた短パンを隠して、下ろした短パンを出す（作者の .anim は 0.033 秒で替える）。
        void Apply(Toggle toggle)
        {
            for (var i = 0; i < toggle.renderers.Length; i++) toggle.renderers[i].SetBlendShapeWeight(toggle.indices[i], toggle.weight);
            foreach (var r in toggle.show) if (r != null) r.enabled = toggle.value > 0.5f;
            if (string.IsNullOrEmpty(toggle.def.down)) return;
            var down = toggle.value > 0.5f;
            foreach (var r in toggle.worn) if (r != null) r.enabled = !down;
            foreach (var r in toggle.down) if (r != null) r.enabled = down;
            foreach (var (constraint, count) in toggle.constraints)
            {
                if (constraint == null) continue;
                // source は 0 が腰の PantsL01、1 が太ももの付け根の PantsL02。
                for (var i = 0; i < count && i < 2; i++)
                {
                    var source = constraint.GetSource(i);
                    source.weight = i == 0 ? 1f - toggle.sourceWeight : toggle.sourceWeight;
                    constraint.SetSource(i, source);
                }
            }
        }

        void Update()
        {
            foreach (var toggle in toggles)
            {
                toggle.weight = Mathf.MoveTowards(toggle.weight, toggle.value * 100f, 100f / Mathf.Max(toggle.def.seconds, 0.01f) * Time.deltaTime);
                toggle.sourceWeight = Mathf.MoveTowards(toggle.sourceWeight, toggle.value > 0.5f ? 1f : 0f, Time.deltaTime / PantsBlend);
                Apply(toggle);
            }
        }
    }
}
