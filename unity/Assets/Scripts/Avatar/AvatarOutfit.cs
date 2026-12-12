// アバターの服の切り替え。ビルド時に BuildIOS がアバター設定（profile の outfits）からすべての服を同じプレハブに入れ、これを付ける。
// 服ごとに出すメッシュ・消すメッシュ・体のブレンドシェイプを持ち、選んだ服は端末に保存して次の起動でも使う。
// 切り替えのきっかけは会話（LLM の着替えのタグ → Cue の outfit）。
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    public class AvatarOutfit : MonoBehaviour
    {
        [Serializable]
        public class Shape
        {
            public SkinnedMeshRenderer renderer;
            public int index;
            [Tooltip("0〜100（Unity のブレンドシェイプの重み）")] public float weight;
        }

        [Serializable]
        public class MeshSwap
        {
            public SkinnedMeshRenderer renderer;
            [Tooltip("この服のときに使うメッシュ（服に隠れる体のポリゴンを消したもの）")] public Mesh mesh;
        }

        [Serializable]
        public class Outfit
        {
            public string id;
            [Tooltip("LLM に伝える名前")] public string label;
            [Tooltip("この服のときだけ出すもの")] public GameObject[] show = Array.Empty<GameObject>();
            [Tooltip("この服のときは消すもの（元の服など）")] public GameObject[] hide = Array.Empty<GameObject>();
            public Shape[] shapes = Array.Empty<Shape>();
            public MeshSwap[] meshes = Array.Empty<MeshSwap>();
        }

        public List<Outfit> outfits = new List<Outfit>();
        public string defaultOutfit;

        public string Current { get; private set; }
        public event Action<string> Changed;

        // ブレンドシェイプの元の重み（ほかの服に切り替えたら戻す）
        readonly Dictionary<(SkinnedMeshRenderer, int), float> _base = new Dictionary<(SkinnedMeshRenderer, int), float>();
        // 差し替える前のメッシュ
        readonly Dictionary<SkinnedMeshRenderer, Mesh> _baseMesh = new Dictionary<SkinnedMeshRenderer, Mesh>();

        string PrefsKey => "srdc.outfit." + name;

        void Awake()
        {
            foreach (var o in outfits)
                foreach (var s in o.shapes)
                    if (s.renderer != null && !_base.ContainsKey((s.renderer, s.index)))
                        _base[(s.renderer, s.index)] = s.renderer.GetBlendShapeWeight(s.index);
            foreach (var o in outfits)
                foreach (var m in o.meshes)
                    if (m.renderer != null && !_baseMesh.ContainsKey(m.renderer))
                        _baseMesh[m.renderer] = m.renderer.sharedMesh;
            var saved = PlayerPrefs.GetString(PrefsKey, defaultOutfit);
            if (!Apply(saved, save: false)) Apply(defaultOutfit, save: false);
        }

        public OutfitInfo[] Infos()
        {
            var list = new OutfitInfo[outfits.Count];
            for (int i = 0; i < outfits.Count; i++) list[i] = new OutfitInfo { id = outfits[i].id, label = outfits[i].label };
            return list;
        }

        /// <summary>服を着替える。知らない id なら何もしない</summary>
        public bool Apply(string id, bool save = true)
        {
            var target = outfits.Find(o => o.id == id);
            if (target == null) return false;
            // いったん全部の服を外して元に戻し、選んだ服を着せる
            foreach (var o in outfits)
            {
                foreach (var g in o.show) if (g != null) g.SetActive(false);
                foreach (var g in o.hide) if (g != null) g.SetActive(true);
            }
            foreach (var kv in _baseMesh) kv.Key.sharedMesh = kv.Value;
            foreach (var kv in _base) kv.Key.Item1.SetBlendShapeWeight(kv.Key.Item2, kv.Value);
            foreach (var g in target.show) if (g != null) g.SetActive(true);
            foreach (var g in target.hide) if (g != null) g.SetActive(false);
            foreach (var m in target.meshes) if (m.renderer != null && m.mesh != null) m.renderer.sharedMesh = m.mesh;
            foreach (var s in target.shapes) if (s.renderer != null) s.renderer.SetBlendShapeWeight(s.index, s.weight);

            bool changed = Current != id;
            Current = id;
            if (save)
            {
                PlayerPrefs.SetString(PrefsKey, id);
                PlayerPrefs.Save();
            }
            if (changed) Changed?.Invoke(id);
            return true;
        }
    }
}
