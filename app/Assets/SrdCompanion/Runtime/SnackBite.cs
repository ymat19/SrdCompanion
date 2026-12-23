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

        // 器の中の、食べ残しのノードの名前。
        public const string RestName = "Rest";
        // 器の中の、手が次につかむお菓子（SnackKind.pieces の先頭）のノードの名前。
        public const string NextName = "Next";
        // 器を出し入れする秒数。立ち始める前の Outro（約 0.3 秒）の間に消し終える。
        const float BowlFadeSeconds = 0.25f;
        // 器に次のお菓子を足し、食べ残しを片付ける秒数。
        const float RestockSeconds = 0.8f;

        AvatarProfile.Activity def;
        Transform prop;
        Transform bowl;
        // 器と、その中のお菓子（SceneBuilder.AddSnackBowl）。
        CabinFade[] bowlFades;
        float bowlPresence;
        SkinnedMeshRenderer held;
        // 器に置いた食べ残し。
        MeshFilter rest;
        CabinFade restFade;
        float restPresence;
        // 手が次につかむお菓子。つかむと手の側だけに表示し、次の 1 口目のあとに器へ足す。
        CabinFade next;
        float nextPresence;
        float putAt;
        Transform mouth;
        Animator animator;
        Kind kind;
        int stage;
        float nextBiteAt;
        float refillAt;
        bool eating;
        SnackMouthful mouthful;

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
            bowl = prop.Find(def.snack.bowl);
            bowlFades = bowl.GetComponentsInChildren<CabinFade>(true);
            foreach (var fade in bowlFades) fade.SetPresence(0f);
            held = prop.GetComponentInChildren<SkinnedMeshRenderer>(true);
            rest = bowl.Find(RestName).GetComponent<MeshFilter>();
            restFade = rest.GetComponent<CabinFade>();
            // 付属の Mouth（VRC Contact Sender）に当たる。位置は、GmkFit.Retarget を IMERIS に当てた結果（IMERIS.json の snack.mouth）。
            mouth = new GameObject("Mouth").transform;
            mouth.SetParent(head, false);
            mouth.localPosition = def.snack.mouth;
            var body = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            mouthful = avatar.AddComponent<SnackMouthful>();
            mouthful.Setup(head, body);
            activity.Changed.AddListener(OnChanged);
            Debug.Log($"[SnackBite] 種類 {string.Join("、", kinds.Select(k => k.name))}、Mouth {def.snack.mouth}");
        }

        void OnChanged()
        {
            var now = activity.Is(def.id);
            if (now && !eating)
            {
                mouthful.Release();
                // アクティビティに入るたびに、5 種から 1 つを引く（付属のメニューの「お菓子」に当たる）。
                var index = UnityEngine.Random.Range(0, kinds.Length);
                kind = kinds[index];
                animator.SetFloat(AnimatorBuilderNames.SnackKindParameter, index);
                stage = 0;
                refillAt = 0f;
                putAt = 0f;
                nextBiteAt = 0f;
                held.enabled = true;
                restPresence = 0f;
                Hold(def.snack.kinds[index]);
                Apply(kind.form);
                Apply(stages[0]);
                foreach (var k in kinds) bowl.Find(k.name).gameObject.SetActive(k == kind);
                next = bowl.Find($"{kind.name}/{NextName}").GetComponent<CabinFade>();
                nextPresence = 1f;
                Debug.Log($"[SnackBite] {kind.name} を始める");
            }
            eating = now;
        }

        void LateUpdate()
        {
            if (def == null || kind == null || !prop.gameObject.activeInHierarchy) return;
            // お菓子の木と一緒に出すと、座る途中と立つ途中に、膝が無いまま腰の前に浮く。GameObject を無効にして隠すと、ParentConstraint も止まり、
            // 有効にした最初の 1 フレームは、止まる前の位置に描かれる（Item 88）。
            var seated = eating && activity.Weight >= 1f && activity.CurrentPhase != AvatarActivity.Phase.Outro;
            bowlPresence = Mathf.MoveTowards(bowlPresence, seated ? 1f : 0f, Time.deltaTime / BowlFadeSeconds);
            if (stage > 0 && stage < def.snack.bites)
            {
                // 器のお菓子には限りがある。視線が口元に集まる、食べている間に入れ替える。
                nextPresence = Mathf.MoveTowards(nextPresence, 1f, Time.deltaTime / RestockSeconds);
                restPresence = Mathf.MoveTowards(restPresence, 0f, Time.deltaTime / RestockSeconds);
            }
            foreach (var fade in bowlFades) fade.SetPresence(bowlPresence * (fade == next ? nextPresence : fade == restFade ? restPresence : 1f));
            if (!eating) return;
            var now = Time.time;
            if (stage >= def.snack.bites)
            {
                // 立ち始める前に器は消える。そのあとに置くと、手の食べ残しが 1 フレームで消える。
                if (!seated) return;
                if (refillAt == 0f) (putAt, refillAt) = (now + def.snack.putSeconds, now + def.snack.refillSeconds);
                if (held.enabled && now >= putAt) PutDown();
                if (now < refillAt) return;
                held.enabled = true;
                nextPresence = 0f;
                next.SetPresence(0f);
                stage = 0;
                refillAt = 0f;
                Apply(stages[0]);
                Apply(refill);
                Debug.Log($"[SnackBite] {kind.name} のおかわり");
                return;
            }
            // 付属のクリップのように、触れた瞬間に塊を消すと、口を閉じる前に、見えている分まで消える。口に入ったまま、上半身のクリップの
            // BiteParameter が 1 になったとき（唇を閉じ始めるとき）に切り替える。閉じる間に塊を少しずつ縮めると、口元で縮むのが見える（Item 88）。
            if (now < nextBiteAt || animator.GetFloat(AnimatorBuilderNames.BiteParameter) < 0.99f || !Touching()) return;
            stage++;
            nextBiteAt = now + def.snack.biteInterval;
            var form = stages[stage];
            mouthful.Take(prop.Find($"Sweets/Grow/Pop/Sweet_{kind.name}/Bite_{kind.name}_{stage}"), () => Apply(form));
            Debug.Log($"[SnackBite] {kind.name} を {stage} 口かじった");
        }

        // 食べ残しを、いまの位置のまま器に残す。手の中で丸ごとに戻すと、食べ残しが 1 フレームで元に戻るのが見える（Item 88）。
        // 手は、器の中の別の 1 つ（SnackKind.pieces の先頭と同じ位置）で閉じ、refillSeconds で丸ごとを持つ。
        void PutDown()
        {
            if (rest.sharedMesh == null) rest.sharedMesh = new Mesh { name = RestName };
            held.BakeMesh(rest.sharedMesh, true);
            var (from, to) = (held.transform, rest.transform);
            to.SetPositionAndRotation(from.position, from.rotation);
            var (size, parent) = (from.lossyScale, to.parent.lossyScale);
            to.localScale = new Vector3(size.x / parent.x, size.y / parent.y, size.z / parent.z);
            held.enabled = false;
            restPresence = 1f;
            restFade.SetPresence(bowlPresence);
            Debug.Log($"[SnackBite] {kind.name} の食べ残しを器に置いた");
        }

        // 付属の位置は、棒を握るこぶしに合わせてあり、小さいクッキーと大福は、口元で手の陰に隠れる。種類ごとの持ち方（SnackKind.hold*）へ動かす。
        void Hold(AvatarProfile.SnackKind hold)
        {
            var constraint = prop.GetComponent<ParentConstraint>();
            var source = def.constraints.First(c => c.path == def.props[0]);
            var turn = Quaternion.Euler(hold.holdRotation);
            constraint.SetTranslationOffset(0, turn * source.positionOffset + hold.holdPosition);
            constraint.SetRotationOffset(0, (turn * Quaternion.Euler(source.rotationOffset)).eulerAngles);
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
