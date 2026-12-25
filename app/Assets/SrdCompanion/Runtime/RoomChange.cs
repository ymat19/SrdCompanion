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
        HemCollider hem;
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
                hidden = Standing || here.name != "";
                if (Standing && darkness == 1f)
                {
                    here = wanted.room;
                    foreach (var room in rooms) room.Enter(here, placement.StandingPose().position);
                    hem.Show(here.name != "");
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
            if (darkness == 1f) fit.SnapView();
        }

        // 持ち物も家具も出ていない、立つ待機か。
        bool Standing => activity.Ready && activity.Weights.Count == 0;

        void LateUpdate()
        {
            if (rooms == null) return;
            foreach (var interior in interiors) if (interior.gameObject.activeSelf) interior.ShowResting(avatar);
            if (darkness <= 0f) return;
            fade.SetFloat(Level, 1f - Mathf.SmoothStep(0f, 1f, darkness));
            Graphics.DrawMesh(screen, Matrix4x4.identity, fade, 0, null, 0, null, false, false, false);
        }
    }
}
