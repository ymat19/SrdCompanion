using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 食べるお菓子（ちゃんまゆ工房の「【ギミック】食べるお菓子5種」。Item 86）のかじる動作。
    // 付属のプレハブは、VRChat の VRC Contact（口の送り側 Mouth と、お菓子の受け側 Recv_*）が触れると、Animator のパラメーターを
    // 1 つ進め、FX レイヤーのクリップ（Stage0〜3、Refill、Kind_*）が、かじった形と音とかけらを切り替える。
    // このプロジェクトには VRChat の SDK も Modular Avatar も無く、アプリには VR の手が無いので、判定は Unity の距離で行い、
    // 切り替えは、クリップの m_IsActive と m_LocalScale の値（SceneBuilder が読み出した Form）をそのまま当てて行う
    // （クリップは Animator の Controller に入れない。お菓子の木は、アクティビティの間だけ表示する家具の木なので、
    // アクティビティの Animator が動かす同期レイヤーとは別に、かじった形を持つため）。
    // 受け側は、README のとおり、いまの種類の 1 つだけを有効にする。0.5 秒は次の 1 口に進まない。3 口で食べ終わり、3 秒でおかわりが出る。
    [DefaultExecutionOrder(10)]
    public sealed class SnackBite : MonoBehaviour
    {
        [SerializeField] AvatarActivity activity;
        [SerializeField] TextAsset profile;
        // クリップから読み出した値。stages は Stage0（丸ごと）、Stage1〜3（1 口、2 口、3 口）。kinds は種類ごと。
        [SerializeField] Form[] stages = Array.Empty<Form>();
        [SerializeField] Form refill;
        [SerializeField] Kind[] kinds = Array.Empty<Kind>();

        [Serializable]
        public sealed class Track
        {
            // お菓子の木（プレハブの Sweets）からのパス。
            public string path;
            public Property property;
            public float value;
        }

        public enum Property { Active, ScaleX, ScaleY, ScaleZ }

        [Serializable]
        public sealed class Form
        {
            public string name;
            public Track[] tracks = Array.Empty<Track>();
        }

        [Serializable]
        public sealed class Kind
        {
            public string name;
            public Form form;
            // 受け側のノード（お菓子の木からのパス）と、プレハブの VRC Contact Receiver の半径と高さ（カプセル。ノードの Y 軸の向き）。
            public string receiver;
            public float radius;
            public float height;
        }

        // SceneBuilder が、クリップから読み出した値を渡す。
        public void Configure(Form[] stages, Form refill, Kind[] kinds)
        {
            this.stages = stages;
            this.refill = refill;
            this.kinds = kinds;
        }

        AvatarProfile.Activity def;
        Transform prop;
        Transform mouth;
        Animator animator;
        Kind kind;
        int stage;
        float nextBiteAt;
        float refillAt;
        bool eating;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            def = AvatarProfile.Parse(profile.text).Sequences.FirstOrDefault(a => a.HasSnack);
            if (def == null) return;
            prop = avatar.transform.Find(def.props[0]);
            animator = avatar.GetComponent<Animator>();
            var head = animator.GetBoneTransform(HumanBodyBones.Head);
            if (prop == null || head == null)
            {
                Debug.LogWarning($"[SnackBite] お菓子の木 {def.props[0]} か Head が無い");
                def = null;
                return;
            }
            // 付属の Mouth（VRC Contact Sender）に当たる。位置は、GmkFit.Retarget を IMERIS に当てた結果（IMERIS.json の snack.mouth）。
            mouth = new GameObject("Mouth").transform;
            mouth.SetParent(head, false);
            mouth.localPosition = def.snack.mouth;
            activity.Changed.AddListener(OnChanged);
            Debug.Log($"[SnackBite] 種類 {string.Join("、", kinds.Select(k => k.name))}、Mouth {def.snack.mouth}");
        }

        void OnChanged()
        {
            var now = activity.Is(def.id);
            if (now && !eating)
            {
                // アクティビティに入るたびに、5 種から 1 つを引く（付属のメニューの「お菓子」に当たる）。
                var index = UnityEngine.Random.Range(0, kinds.Length);
                kind = kinds[index];
                animator.SetFloat(AnimatorBuilderNames.SnackKindParameter, index);
                stage = 0;
                refillAt = 0f;
                nextBiteAt = 0f;
                Apply(kind.form);
                Apply(stages[0]);
                Debug.Log($"[SnackBite] {kind.name} を始める");
            }
            eating = now;
        }

        void LateUpdate()
        {
            if (def == null || !eating || kind == null || !prop.gameObject.activeInHierarchy) return;
            var now = Time.time;
            if (stage >= def.snack.bites)
            {
                if (refillAt == 0f) refillAt = now + def.snack.refillSeconds;
                if (now < refillAt) return;
                stage = 0;
                refillAt = 0f;
                Apply(stages[0]);
                Apply(refill);
                Debug.Log($"[SnackBite] {kind.name} のおかわり");
                return;
            }
            // 触れている間 0.5 秒ごとに減らすと、口を閉じる前や、手が止まっている間に、お菓子が消えていく。口に触れていて、かつ、
            // 上半身のクリップが口を閉じる瞬間（BiteParameter）に、1 口だけ進める。
            if (now < nextBiteAt || animator.GetFloat(AnimatorBuilderNames.BiteParameter) < 0.5f || !Touching()) return;
            stage++;
            nextBiteAt = now + def.snack.biteInterval;
            Apply(stages[stage]);
            Debug.Log($"[SnackBite] {kind.name} を {stage} 口かじった");
        }

        // 口（球）と、受け側（カプセル）が触れているか。半径と高さは、お菓子の木の大きさ（GmkFit が背の高さの比で当てた値）を掛ける。
        bool Touching()
        {
            var receiver = prop.Find(kind.receiver);
            if (receiver == null) return false;
            var scale = receiver.lossyScale.y;
            var radius = kind.radius * scale;
            var half = Mathf.Max(0f, kind.height * scale / 2f - radius);
            var center = receiver.position;
            var axis = receiver.up;
            var along = Mathf.Clamp(Vector3.Dot(mouth.position - center, axis), -half, half);
            var nearest = center + axis * along;
            return Vector3.Distance(mouth.position, nearest) < radius + def.snack.senderRadius * def.snack.scale;
        }

        void Apply(Form form)
        {
            foreach (var track in form.tracks)
            {
                var node = track.path.Length == 0 ? prop : prop.Find(track.path);
                if (node == null) continue;
                if (track.property == Property.Active)
                {
                    node.gameObject.SetActive(track.value > 0.5f);
                    continue;
                }
                var scale = node.localScale;
                if (track.property == Property.ScaleX) scale.x = track.value;
                else if (track.property == Property.ScaleY) scale.y = track.value;
                else scale.z = track.value;
                node.localScale = scale;
            }
        }
    }
}
