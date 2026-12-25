using ChatdollKit.Model;
using Animation = ChatdollKit.Model.Animation;
using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    // 端末の画面でアバターに触ると、頭と体で違う身振りと表情を返す（Item 86 の 6。VPet-Simulator の、頭と体を触ると反応する動作）。
    // 当たり判定は、頭と体の骨に付けた SphereCollider（isTrigger）を、Physics.Raycast で調べる。VRM の SkinnedMeshRenderer は
    // 当たり判定を持たず、メッシュで調べると服と髪の枚数で結果が変わるため。SpringBone の判定（VRMSpringBoneColliderGroup）は
    // Unity の Collider ではないので、この Collider は髪や服の揺れに影響しない。
    // CompanionScreen が、アバターの領域のタップを Tap に渡す。ELF-MN1 につないでいる間は、端末の画面に「アバター」を表示したときだけ呼ばれる。
    public sealed class AvatarTouch : MonoBehaviour
    {
        [SerializeField] ModelController modelController;
        [SerializeField] AvatarActivity activity;
        [SerializeField] AvatarRoutine routine;
        [SerializeField] AvatarDoze doze;
        [SerializeField] Camera screenCamera;
        // 反応のあとに、次のタップを受ける間隔（秒）。連打で身振りを頭から切り替え続けない。
        [SerializeField] float cooldown = 2f;
        // 頭の球の半径と、頭の骨からの高さ（アバターの高さに対する比）。体の球は、腰と首の中間に置く。
        [SerializeField] float headRadius = 0.075f;
        [SerializeField] float headCenterHeight = 0.055f;
        [SerializeField] float bodyRadius = 0.15f;

        const string HeadName = "TouchHead";
        const string BodyName = "TouchBody";

        float nextAt;

        // 触れて反応したときに出す（頭なら true、引数は「woke=1」「asleep=1」か空）。TouchSpeech が受けて、返答の合図を送る（Item 89）。
        public event System.Action<bool, string> Touched;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            var head = animator.GetBoneTransform(HumanBodyBones.Head);
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            var neck = animator.GetBoneTransform(HumanBodyBones.Neck) ?? head;
            // 大きさは、アバターの高さ（頭の骨の高さ）に対する比で決める。VRM ごとに体の大きさが違う。
            var height = Mathf.Max(0.1f, head.position.y - avatar.transform.position.y);
            AddSphere(head, HeadName, head.position + avatar.transform.up * height * headCenterHeight, height * headRadius);
            AddSphere(hips, BodyName, Vector3.Lerp(hips.position, neck.position, 0.45f), height * bodyRadius);
            Debug.Log($"[AvatarTouch] 頭と体の当たり判定を付けた（高さ {height:F2} m）");
        }

        static void AddSphere(Transform bone, string name, Vector3 worldCenter, float worldRadius)
        {
            var holder = new GameObject(name).transform;
            holder.SetParent(bone, false);
            holder.position = worldCenter;
            var sphere = holder.gameObject.AddComponent<SphereCollider>();
            sphere.isTrigger = true;
            // 球の半径は、親の拡縮を掛けた大きさで当たる。
            sphere.radius = worldRadius / Mathf.Max(0.0001f, holder.lossyScale.x);
        }

        // 反応の表情を 2.5 秒出す。終わったら、アクティビティの表情に戻す。戻さないと、FaceController が Neutral に戻し、寝顔が外れる。
        void SetReaction(string face)
        {
            var faces = new List<FaceExpression> { new FaceExpression(face, 2.5f) };
            var resting = routine.RestingFace;
            if (resting != null) faces.Add(new FaceExpression(resting, float.MaxValue, string.Empty));
            modelController.FaceController.SetFace(faces);
        }

        // 画面の位置（RenderTexture の左下が原点で、0〜1）のアバターを調べ、触れた部位に応じた反応を返す。反応したら true。
        public bool Tap(Vector2 viewport)
        {
            if (Time.time < nextAt || modelController == null || !activity.Ready || routine.Dancing) return false;
            if (!Physics.Raycast(screenCamera.ViewportPointToRay(viewport), out var hit, 100f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Collide))
            {
                Debug.Log($"[AvatarTouch] 何にも当たらない: viewport {viewport}");
                return false;
            }
            // 最初に当たったものが当たり判定でなければ、手前の物（家具）に隠れている。
            var head = hit.collider.name == HeadName;
            if (!head && hit.collider.name != BodyName)
            {
                Debug.Log($"[AvatarTouch] 当たり判定ではない物に当たった: {hit.collider.name}（距離 {hit.distance:F2} m）");
                return false;
            }
            nextAt = Time.time + cooldown;
            // 寝ている間に触れられたら、起きる（話しかけたときと同じ Outro で立つ）。素材に、寝たまま反応する身振りが無い
            // （AnimeGirlIdleAnimations の加算のレイヤーは立ち姿用）ので、寝たままの反応は表情だけにする。
            var sleeping = activity.Is("sleep") && activity.CurrentPhase == AvatarActivity.Phase.Loop;
            var woke = sleeping && routine.WakeFromTouch();
            if (sleeping)
            {
                // 起きたときの表情は、AvatarRoutine が、アクティビティが替わったときに出す（目を開ける）。ここで出しても上書きされる。
                if (!woke) SetReaction(head ? "Niko" : "Surprised");
                Debug.Log($"[AvatarTouch] {(head ? "頭" : "体")}に触れた: 寝ていた（{(woke ? "起きた" : "寝たまま表情だけ")}）");
                Touched?.Invoke(head, woke ? "woke=1" : "asleep=1");
                return true;
            }
            // うとうとの間は、起こしてから反応する（話しかけたときと同じ）。
            var dozed = doze.Dozing;
            doze.Wake();
            // 立っている間は、頭なら shy（全身）、体なら surprise（加算のレイヤー）。机や床で続けているアクティビティは、全身の
            // 身振りで中断せず、加算のレイヤーの laugh（頭）と surprise（体）だけを重ねる。
            var gesture = head ? (activity.Is("stand") ? "shy" : "laugh") : "surprise";
            var face = head ? "Niko" : "Surprised";
            SetReaction(face);
            var animation = modelController.GetRegisteredAnimation(gesture);
            // 加算のレイヤーの身振りは BaseParam を 0（待機）で登録している。ModelController.UpdateAnimation はそのまま BaseParam に書くので、
            // アクティビティの間は、いまの値で書き直す。0 のままだと、Loop から Outro へ遷移して立ち上がる（AnimatorBuilder）。
            if (!string.IsNullOrEmpty(animation.LayeredAnimationName) && !activity.Is("stand"))
                animation = new Animation(animation.ParameterKey, activity.BaseParam, animation.Duration, animation.LayeredAnimationName, animation.LayeredAnimationLayerName);
            modelController.Animate(new List<Animation> { animation });
            Debug.Log($"[AvatarTouch] {(head ? "頭" : "体")}に触れた: 身振り {gesture}、表情 {face}");
            Touched?.Invoke(head, dozed ? "woke=1" : string.Empty);
            return true;
        }
    }
}
