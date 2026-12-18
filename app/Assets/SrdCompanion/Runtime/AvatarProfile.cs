using System;
using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // アバターごとの設定。Assets/SrdCompanion/Avatars/<VRM のファイル名>.json に置く。
    // VRM は利用者が用意したファイル（服を足した VRM は tools/outfit の変換で作る）で、アプリは書き換えない。
    // 見せ方の違いはここに書き、読み込んだあとに当てる。
    [Serializable]
    public sealed class AvatarProfile
    {
        // 待機アニメのクリップ（プロジェクトからのパス）。ビルド時に AnimatorController へ組み込む。
        public string idleClip;

        // 普段の待機に混ぜるクリップ（idleClip のほかに）。ModelController.AddIdleAnimation で順に回す。
        public Motion[] idleMixes = Array.Empty<Motion>();

        // ChatdollKit の AIAvatar が Sleep のモード（会話が終わって idleTimeout の秒数が経ったとき）の間に回す待機（Item 69）。
        // ModelController.AddIdleAnimation の mode "sleep" に登録する（ChatdollKit の README の Idle Animations の例）。
        // 表情は登録しない。README の「表情と身振りは、LLM が返答に付けるタグで指定し」のとおり、寝ている間も表情は Neutral の
        // ままにし、ChatdollKit の VRMFaceExpressionProxy が Neutral の間に続けるまばたきを止めない（README の「待機中は、呼吸、
        // まばたき、視線の動きを続ける」）。
        public Motion[] sleepMixes = Array.Empty<Motion>();

        // 返答のタグ [anim:名前] で動かす身振り。layer が true のものは、待機に重ねる加算のレイヤーに置く
        // （Anime Girl Idle Animations の Readme の「Animation Layers in additive mode」の使い方）。
        public Motion[] gestures = Array.Empty<Motion>();

        [Serializable]
        public sealed class Motion
        {
            // [anim:名前] の名前で、Animator のステートの名前にもする。
            public string name;
            // クリップ（プロジェクトからのパス）。
            public string clip;
            public bool layer;
            // true なら、この身振りの間だけ、見る人の方を向く LookAtIK の重みを 0 に下げる（AvatarLookAt。加算のレイヤーと
            // ベースのレイヤーのどちらの身振りでも）。頭や背骨の向きを変える身振り（うなずき、首振り、机に向かう調べ物）は、
            // LookAtIK がアニメーションのあとで頭と背骨を見る人の方へ向け直すと見えなくなる。
            public bool releaseLookAt;
            // 0 より大きければ、クリップの長さではなく、この秒数を身振りの長さとして登録する（AvatarGestures）。
            public float holdSec;
            // true なら、椅子に座って再生する身振り。ビルド時のアバターの範囲（SrdViewSpaceFit.MeasureAnimation）に、clip を
            // 数えない。座った姿勢は椅子の上にあり、ELF-MN1 では、座っている間だけ家具と一緒に View Space に収める（Item 62、Item 64）。
            public bool seated;
            // clip の前後に再生するクリップ。寝るクリップ（sleepMixes）では VRSuya の Sleeping の Intro と Outro（Item 69）、
            // 椅子に座る身振り（seated）では Working の Intro と Outro（Item 64）。空なら clip だけ。
            public string intro;
            public string outro;

            // intro、clip、outro と同時に再生する、VRSuya の家具のクリップ（Sleeping の抱き枕を動かす。Item 69）。
            // AnimatorBuilder が、同期レイヤーで、寝る 3 状態のモーションをこれに差し替える。
            public string introObject;
            public string clipObject;
            public string outroObject;

            public bool HasSequence => !string.IsNullOrEmpty(intro) && !string.IsNullOrEmpty(outro);
            public bool HasProp => HasSequence && !string.IsNullOrEmpty(introObject) && !string.IsNullOrEmpty(clipObject) && !string.IsNullOrEmpty(outroObject);
            public string IntroState => name + "_intro";
            public string OutroState => name + "_outro";
        }

        // 待機（idleClip）、待機に混ぜるクリップ、Sleep のモードの待機、身振りの順の一覧。待機は名前 idle の Motion にする。
        // Parse のたびに作り直すので、同じ AvatarProfile のインスタンスの中で比べる。
        public Motion[] Motions()
        {
            idle ??= new Motion { name = "idle", clip = idleClip };
            var all = new Motion[1 + idleMixes.Length + sleepMixes.Length + gestures.Length];
            all[0] = idle;
            idleMixes.CopyTo(all, 1);
            sleepMixes.CopyTo(all, 1 + idleMixes.Length);
            gestures.CopyTo(all, 1 + idleMixes.Length + sleepMixes.Length);
            return all;
        }

        [NonSerialized] Motion idle;

        // ベースのレイヤーの BaseParam の値。0 が idleClip、続いて idleMixes、sleepMixes、加算でない gestures の順。
        // AnimatorBuilder（ビルド時）と AvatarGestures（実行時）が、同じ値を使う。
        public int BaseParamOf(Motion motion)
        {
            var index = Array.IndexOf(idleMixes, motion);
            if (index >= 0) return 1 + index;
            index = Array.IndexOf(sleepMixes, motion);
            if (index >= 0) return 1 + idleMixes.Length + index;
            var value = 1 + idleMixes.Length + sleepMixes.Length;
            foreach (var gesture in gestures)
            {
                if (gesture.layer) continue;
                if (gesture == motion) return value;
                value++;
            }
            throw new ArgumentException($"{motion.name} はベースのレイヤーに無い");
        }

        // 描画しないノード（glTF のノード名。UniVRM は同じ名前の GameObject を作る）。
        public HiddenNode[] hiddenNodes = Array.Empty<HiddenNode>();

        [Serializable]
        public sealed class HiddenNode
        {
            public string name;
            // 何を、なぜ隠すか。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        // 服装（Item 60）。1 つの VRM に全部の服を入れ、選んだ服のノードだけを描画する。VRM を読み直さないので、切り替えは
        // その場で終わる。outfits が無いか、VRM にノードが全部ある服が 1 着以下なら、服装は選べない。
        public string defaultOutfit;
        public Outfit[] outfits = Array.Empty<Outfit>();

        [Serializable]
        public sealed class Outfit
        {
            public string id;
            // メニューの一覧に出す名前。
            public string label;
            // この服のノード（glTF のノード名）。ほかの服を着ている間は隠す。
            public string[] nodes = Array.Empty<string>();
            // この服を着ている間だけ当てるモーフ。ほかの服のときは 0 に戻す。
            public OutfitMorph[] morphs = Array.Empty<OutfitMorph>();
            // どこから取った値か。読む人のためだけの欄で、コードは使わない。
            public string source;
        }

        [Serializable]
        public sealed class OutfitMorph
        {
            // モーフを持つメッシュのノード名と、モーフの名前、SkinnedMeshRenderer の重み（負の値も当てる）。
            public string mesh;
            public string name;
            public float weight;
        }

        // VRM にノードが全部ある服だけを返す。一部のノードだけを切り替えると、2 着が混ざって見えるので、1 つでも無い服は外す。
        public Outfit[] AvailableOutfits(GameObject avatar)
        {
            return outfits.Where(outfit =>
            {
                var missing = outfit.nodes.Where(node => Find(avatar.transform, node) == null).ToArray();
                if (missing.Length > 0) Debug.Log($"[AvatarProfile] 服 {outfit.id} のノードが VRM に無いので、選べる服から外す: {string.Join(", ", missing)}");
                return missing.Length == 0;
            }).ToArray();
        }

        // outfit のノードだけを描画する。モーフは、available の全部の服のモーフを 0 に戻してから、outfit のものを当てる。
        public void Wear(GameObject avatar, Outfit outfit, Outfit[] available)
        {
            foreach (var other in available)
            {
                foreach (var node in other.nodes)
                {
                    foreach (var renderer in Find(avatar.transform, node).GetComponentsInChildren<Renderer>(true))
                    {
                        renderer.enabled = other == outfit;
                    }
                }
                foreach (var morph in other.morphs)
                {
                    SetMorph(avatar, morph, other == outfit ? morph.weight : 0f);
                }
            }
        }

        static void SetMorph(GameObject avatar, OutfitMorph morph, float weight)
        {
            var renderer = Find(avatar.transform, morph.mesh)?.GetComponent<SkinnedMeshRenderer>();
            var index = renderer != null && renderer.sharedMesh != null ? renderer.sharedMesh.GetBlendShapeIndex(morph.name) : -1;
            if (index < 0)
            {
                Debug.LogWarning($"[AvatarProfile] 服のモーフ {morph.mesh}/{morph.name} が見つからない");
                return;
            }
            renderer.SetBlendShapeWeight(index, weight);
        }

        // 返答のタグ [face:名前] で出す、VRM の BlendShapeAvatar に無い表情。読み込んだあとに BlendShapeClip として足す
        // （VRM 0.x の BlendShapeClip の規格どおり。VRM のファイルは変えない）。名前は作者のモーフの名前をそのまま使う。
        public Face[] faces = Array.Empty<Face>();

        [Serializable]
        public sealed class Face
        {
            public string name;
            // どこから取った組み合わせか。読む人のためだけの欄で、コードは使わない。
            public string source;
            public Morph[] morphs = Array.Empty<Morph>();
        }

        [Serializable]
        public sealed class Morph
        {
            // メッシュのモーフの名前と、BlendShapeClip の Weight（0〜100）。
            public string name;
            public float weight;
        }

        // マテリアルごとの MToon の Render Mode と renderQueue のオフセット。読み込んだあとに、MToon の公式の
        // Utils.GetMToonParametersFromMaterial と SetMToonParametersToMaterial で当てる。
        public MaterialMode[] materials = Array.Empty<MaterialMode>();

        [Serializable]
        public sealed class MaterialMode
        {
            public string name;
            // MToon.RenderMode の名前（Opaque、Cutout、Transparent、TransparentWithZWrite）。
            public string renderMode;
            public int renderQueueOffset;
            // なぜ作者の値から変えるか。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        public static AvatarProfile Parse(string json)
        {
            return JsonUtility.FromJson<AvatarProfile>(json);
        }

        public void Apply(GameObject avatar)
        {
            AddFaces(avatar);
            ApplyMaterials(avatar);
            foreach (var hidden in hiddenNodes)
            {
                var node = Find(avatar.transform, hidden.name);
                if (node == null)
                {
                    Debug.LogWarning($"[AvatarProfile] 隠すノード {hidden.name} が見つからない");
                    continue;
                }
                foreach (var renderer in node.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.enabled = false;
                }
            }
        }

        void ApplyMaterials(GameObject avatar)
        {
            var all = avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m != null).Distinct().ToArray();
            foreach (var setting in materials)
            {
                var targets = all.Where(m => m.name == setting.name).ToArray();
                if (targets.Length == 0)
                {
                    Debug.LogWarning($"[AvatarProfile] マテリアル {setting.name} が見つからない");
                    continue;
                }
                foreach (var material in targets)
                {
                    var parameters = MToon.Utils.GetMToonParametersFromMaterial(material);
                    parameters.Rendering.RenderMode = (MToon.RenderMode)Enum.Parse(typeof(MToon.RenderMode), setting.renderMode);
                    parameters.Rendering.RenderQueueOffsetNumber = setting.renderQueueOffset;
                    MToon.Utils.SetMToonParametersToMaterial(material, parameters);
                    Debug.Log($"[AvatarProfile] {material.name}: {setting.renderMode} renderQueue={material.renderQueue} _ZWrite={material.GetInt("_ZWrite")} keywords={string.Join(",", material.shaderKeywords)}");
                }
            }
        }

        void AddFaces(GameObject avatar)
        {
            var proxy = avatar.GetComponent<VRMBlendShapeProxy>();
            if (proxy == null || faces.Length == 0) return;
            foreach (var face in faces)
            {
                var values = face.morphs.SelectMany(morph => Bindings(avatar, morph)).ToArray();
                if (values.Length != face.morphs.Length)
                {
                    Debug.LogWarning($"[AvatarProfile] 表情 {face.name} のモーフが見つからない");
                    continue;
                }
                // VRM にすでにある名前（プリセットの Angry など）は、新しく足すと ChatdollKit の名前の照合でどちらが出るか
                // 定まらないので、そのクリップの中身を差し替える。
                var clip = proxy.BlendShapeAvatar.Clips.FirstOrDefault(c => c.BlendShapeName == face.name);
                if (clip == null)
                {
                    clip = ScriptableObject.CreateInstance<BlendShapeClip>();
                    clip.BlendShapeName = face.name;
                    clip.Preset = BlendShapePreset.Unknown;
                    proxy.BlendShapeAvatar.Clips.Add(clip);
                }
                clip.Values = values;
            }
            proxy.Reinitialize();
        }

        static BlendShapeBinding[] Bindings(GameObject avatar, Morph morph)
        {
            return avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(r => r.sharedMesh != null && r.sharedMesh.GetBlendShapeIndex(morph.name) >= 0)
                .Select(r => new BlendShapeBinding { RelativePath = PathFrom(avatar.transform, r.transform), Index = r.sharedMesh.GetBlendShapeIndex(morph.name), Weight = morph.weight })
                .ToArray();
        }

        // faces のモーフを、Animator や BlendShapeProxy を通さずに、すべて直接 weight にする。ビルド時に、表情を出したときの範囲を数えるのに使う。
        public void SetFaceMorphs(GameObject avatar, float weight)
        {
            foreach (var morph in faces.SelectMany(f => f.morphs))
            {
                foreach (var r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null))
                {
                    var index = r.sharedMesh.GetBlendShapeIndex(morph.name);
                    if (index >= 0) r.SetBlendShapeWeight(index, weight);
                }
            }
        }

        static string PathFrom(Transform root, Transform node)
        {
            var names = new System.Collections.Generic.List<string>();
            for (var t = node; t != null && t != root; t = t.parent) names.Insert(0, t.name);
            return string.Join("/", names);
        }

        static Transform Find(Transform root, string name)
        {
            if (root.name == name)
            {
                return root;
            }
            foreach (Transform child in root)
            {
                var found = Find(child, name);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }
    }
}
