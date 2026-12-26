using System.Linq;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // 日課のアクティビティを、その内装（寝室かキッチン）で始める。内装が替わるときは、画面を暗くし、立つ姿勢に戻ったあと、暗い間に内装を替えて、
    // 次のアクティビティを始める（The Sims や Animal Crossing の、部屋を移るときの暗転と同じ）。遷移の途中で替えると、前の持ち物と
    // ベッドが、次の内装に一瞬出る。
    // Unity UI の Image で画面を覆わないのは、ELF-MN1 の映像が、SRD プラグインのカメラ（左右の目）の描画で、UI が重ならないため。
    public sealed class RoomChange : MonoBehaviour
    {
        const float FadeOutSeconds = 0.3f, FadeInSeconds = 0.4f;
        // 暗い間に、次のアクティビティの姿勢に入るのを待つ上限。始められないとき（返答が始まったなど）は、立ったまま明るくする。
        const float EnterTimeout = 1.5f;

        [SerializeField] TextAsset profile;
        [SerializeField] ModelController modelController;
        [SerializeField] AvatarActivity activity;
        [SerializeField] AvatarPlacement placement;
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] Material fade;

        static readonly int Level = Shader.PropertyToID("_Level");

        AvatarProfile settings;
        Transform avatar;
        RoomFaces[] rooms;
        RoomInterior[] interiors;
        TimeOfDayLight timeOfDay;
        // アバターが持つ物と、その元の大きさ。
        (Transform node, Vector3 scale)[] held;
        HemCollider hem;
        // 足首の骨と、その座標での、足の裏の前寄りの点と足の向き。
        (Transform ankle, Vector3 ball, Vector3 forward)[] feet;
        // 足首から、足の裏の前寄りの点までの距離（m）。
        const float BallAhead = 0.1f;
        // どのカメラからも、画面の外と判断されない大きさの板。
        Mesh screen;
        AvatarProfile.Activity wanted;
        AvatarProfile.Room here = new();
        string mode;
        float darkness;
        float enteredAt = float.NegativeInfinity;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject instance)
        {
            avatar = instance.transform;
            settings = AvatarProfile.Parse(profile.text);
            rooms = FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            interiors = rooms.SelectMany(r => r.GetComponentsInChildren<RoomInterior>(true)).ToArray();
            timeOfDay = FindFirstObjectByType<TimeOfDayLight>();
            held = interiors.SelectMany(i => i.HeldNames).SelectMany(names => names).Distinct().Select(name => avatar.Find(name)).Where(node => node != null).Select(node => (node, node.localScale)).ToArray();
            var animator = instance.GetComponent<Animator>();
            // IMERIS にはつま先の骨が無いので、足首の骨に付いて動く、足の裏の前寄りの点で代える。ここでは、まだ T ポーズで立っている。
            feet = new[] { HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot }.Select(animator.GetBoneTransform).Select(ankle =>
            {
                var at = avatar.InverseTransformPoint(ankle.position);
                return (ankle, ankle.InverseTransformPoint(avatar.TransformPoint(at.x, 0f, at.z + BallAhead)), ankle.InverseTransformDirection(avatar.forward));
            }).ToArray();
            hem = HemCollider.Create(instance, settings.jacket);
            screen = new Mesh { vertices = new[] { new Vector3(-0.5f, -0.5f), new Vector3(-0.5f, 0.5f), new Vector3(0.5f, 0.5f), new Vector3(0.5f, -0.5f) }, triangles = new[] { 0, 1, 2, 0, 2, 3 } };
            screen.bounds = new Bounds(Vector3.zero, Vector3.one * 1e5f);
        }

        // id のアクティビティを、その内装で始める。
        public void Go(string id)
        {
            wanted = settings.activities.First(a => a.id == id);
            mode = null;
        }

        // 踊る舞台は寝室の壁に合わせて置くので、踊る前に寝室へ移る。
        public bool InBedroom => here.name == "";
        public bool Dark => darkness > 0f;

        // 会話の間。いまの内装のまま立つ。
        public void Stay()
        {
            wanted = null;
            Change("normal");
        }

        void Change(string next)
        {
            if (mode == next) return;
            mode = next;
            _ = modelController.ChangeIdlingModeAsync(next);
        }

        void Update()
        {
            if (rooms == null) return;
            var moving = wanted != null && !wanted.room.Same(here);
            var hidden = false;
            if (moving)
            {
                Change("normal");
                // キッチンから移るときは、立つ姿勢に戻る前から暗くする。持っていた道具は、暗い間に、置き場所へ戻る。
                // 窓から振り向く動作は見せて、終わりから暗くする。始まりから暗くすると、振り向く間（約 3 秒）、真っ暗になる。
                hidden = Standing || here.name != "" && (string.IsNullOrEmpty(activity.Current.outro) || activity.Leaving);
                if (Standing && darkness == 1f)
                {
                    here = wanted.room;
                    foreach (var room in rooms) room.Enter(here, placement.StandingPose().position);
                    hem.Show(here.name != "");
                    timeOfDay.SetRoomRims(settings.roomRims.Where(r => r.room == here.name).ToArray());
                    enteredAt = Time.unscaledTime;
                    Debug.Log($"[RoomChange] {(here.name == "" ? "寝室" : here.name)}へ移った。{wanted.id} を始める");
                    moving = false;
                }
            }
            if (!moving && wanted != null)
            {
                Change(wanted.HasSequence ? wanted.id : "normal");
                hidden = darkness > 0f && Time.unscaledTime - enteredAt < EnterTimeout && !(wanted.HasSequence ? activity.WeightOf(wanted) >= 1f : Standing);
            }
            // 起動の直後の長いフレームで、フェードを飛ばさない。
            var step = Mathf.Min(Time.unscaledDeltaTime, 1f / 15f);
            darkness = Mathf.MoveTowards(darkness, hidden ? 1f : 0f, step / (hidden ? FadeOutSeconds : FadeInSeconds));
            // 寝室では、動作に入ったあとは、ふだんと同じ速さで構図を移す。寝る動作は横になるまで数秒かかり、先に構図を替えると、体が画面からはみ出す。
            if (darkness == 1f && (here.name != "" || Standing)) fit.SnapView();
        }

        // 持ち物も家具も出ていない、立つ待機か。
        bool Standing => activity.Ready && activity.Weights.Count == 0;

        // 話しかけられて動作を終えるときは、画面を暗くしないので、立つ姿勢へ移る前半で、手の中の物を小さくして消し、後半で、置いてある物を出す
        // （VRSuya の AFK の Outro も、手の中の物を小さくして消す）。1 フレームで消すと、手から置き場所へ一瞬で移って見える。
        float HeldWeight(string prop)
        {
            var sum = 0f;
            foreach (var (a, weight) in activity.Weights) if (System.Array.IndexOf(a.props, prop) >= 0) sum += weight;
            return sum;
        }

        void LateUpdate()
        {
            if (rooms == null) return;
            foreach (var interior in interiors) if (interior.gameObject.activeSelf)
            {
                interior.ShowResting(prop => Mathf.Clamp01(1f - 2f * HeldWeight(prop)));
                interior.PlaceFootShadows(System.Array.ConvertAll(feet, foot => (foot.ankle.TransformPoint(foot.ball), foot.ankle.TransformDirection(foot.forward))));
            }
            foreach (var (node, scale) in held) node.localScale = scale * Mathf.Clamp01(2f * HeldWeight(node.name) - 1f);
            if (darkness <= 0f) return;
            fade.SetFloat(Level, 1f - Mathf.SmoothStep(0f, 1f, darkness));
            Graphics.DrawMesh(screen, Matrix4x4.identity, fade, 0, null, 0, null, false, false, false);
        }
    }
}
