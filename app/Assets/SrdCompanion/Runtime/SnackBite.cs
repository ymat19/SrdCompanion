using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Animations;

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
        bool biting;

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
                biting = false;
                Hold(def.snack.kinds[index]);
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
            // 付属のクリップのように、触れた瞬間に塊を消すと、口の外に見えている分まで一度に消え、口を閉じる前や、手が止まっている間にも減る。
            // 口に触れたあと、上半身のクリップの BiteParameter（0 から 1。口の閉じ方に合わせてある）の割合だけ塊を縮め、1 で次の段にする。
            var bitten = animator.GetFloat(AnimatorBuilderNames.BiteParameter);
            if (!biting)
            {
                if (now < nextBiteAt || bitten < 0.01f || bitten > 0.9f || !Touching()) return;
                biting = true;
            }
            if (bitten < 0.99f)
            {
                Shrink(stages[stage], stages[stage + 1], bitten);
                return;
            }
            biting = false;
            stage++;
            nextBiteAt = now + def.snack.biteInterval;
            Apply(stages[stage]);
            Debug.Log($"[SnackBite] {kind.name} を {stage} 口かじった");
        }

        // 付属の位置は、棒を握るこぶしに合わせてあり、小さいクッキーと大福は、口元で手の陰に隠れる。種類ごとの持ち方（SnackKind.hold*）へ動かす。
        void Hold(AvatarProfile.SnackKind hold)
        {
            var constraint = prop.GetComponent<ParentConstraint>();
            var source = def.constraints.First(c => c.path == def.props[0]);
            var turn = Quaternion.Euler(hold.holdRotation);
            constraint.SetTranslationOffset(0, turn * source.positionOffset + hold.holdPosition);
            constraint.SetRotationOffset(0, (turn * Quaternion.Euler(source.rotationOffset)).eulerAngles);
            // 付属のかけらは、どの種類でも 4 色を混ぜて出し、焦げ茶の粒が肌の上でほくろに見える。種類に合う 1 色だけにする。
            foreach (var crumbs in prop.GetComponentsInChildren<ParticleSystem>(true))
            {
                var sheet = crumbs.textureSheetAnimation;
                sheet.startFrame = (hold.crumbFrame + 0.5f) / (sheet.numTilesX * sheet.numTilesY);
            }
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

        void Shrink(Form from, Form to, float amount)
        {
            foreach (var track in to.tracks)
            {
                if (track.property == Property.Active) continue;
                var start = from.tracks.First(t => t.path == track.path && t.property == track.property);
                if (start.value != track.value) Put(track, Mathf.Lerp(start.value, track.value, amount));
            }
        }

        void Apply(Form form)
        {
            foreach (var track in form.tracks) Put(track, track.value);
        }

        void Put(Track track, float value)
        {
            var node = track.path.Length == 0 ? prop : prop.Find(track.path);
            if (node == null) return;
            if (track.property == Property.Active)
            {
                node.gameObject.SetActive(value > 0.5f);
                return;
            }
            var scale = node.localScale;
            if (track.property == Property.ScaleX) scale.x = value;
            else if (track.property == Property.ScaleY) scale.y = value;
            else scale.z = value;
            node.localScale = scale;
        }
    }
}
