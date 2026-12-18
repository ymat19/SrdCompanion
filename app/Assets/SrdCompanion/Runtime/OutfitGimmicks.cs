using System.Collections.Generic;
using System.Linq;
using ChatdollKit;
using UnityEngine;

namespace SrdCompanion
{
    // 着ている服の outfits[].gimmicks（Item 81）を動かす。あいかわらぼのルームウェアは、VRChat で利用者が掴む、ジャンプするなどの
    // 操作で、肩紐（innna_.himo_L）とニーハイ（socks_.zurashi）のブレンドシェイプを 0 から 100 へ動かす。アプリにその操作は無いので、
    // 作者が readme.txt に書いた時間（肩紐は 15〜20 分でずれる）と速さ（.anim の長さ）を使い、合図だけをアプリの状態に置き換える。
    //   after の秒数が経ったとき   : ずらす（作者の ShoulderstrapTimer と同じ）
    //   sleep_outro                : 日課の sleep のアクティビティが Outro に入ったとき、ずらす（寝返りのあとのずれ。readme.txt に無い置き換え）
    //   元に戻す                   : 利用者が話し始めたとき（AIAvatar が Sleep のモードを出たか、Conversation のモードに入ったとき）
    // ChatdollKit にも ModelController にも、アプリの状態でブレンドシェイプを動かす機能は無い（FaceController は表情のクリップ用）。
    public sealed class OutfitGimmicks : MonoBehaviour
    {
        [SerializeField] CompanionScreen screen;
        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] AvatarActivity activity;
        // after の秒数にかける値。確認のとき RoutineCheck.ShortenGimmicks が縮める。
        [SerializeField] float afterScale = 1f;

        sealed class Entry
        {
            public AvatarProfile.OutfitGimmick gimmick;
            public SkinnedMeshRenderer renderer;
            public int index;
            public float weight;
            public float target;
            // after のギミックの、ずらすまでの残り秒数。
            public float timer;
        }

        GameObject avatar;
        readonly List<Entry> entries = new();
        AIAvatar.AvatarMode previousMode;
        AvatarActivity.Phase previousPhase;
        string previousActivity;

        // AvatarBootstrap.AvatarReady から受ける。CompanionScreen.SetOutfits のあとに呼ばれるので、いまの服から始める。
        public void Setup(GameObject avatarObject)
        {
            avatar = avatarObject;
            screen.OutfitWorn += Switch;
            if (screen.Outfit != null) Switch(screen.Outfit);
        }

        void OnDestroy()
        {
            if (screen != null) screen.OutfitWorn -= Switch;
        }

        // 服を替えたら、前の服のずれを 0 に戻し、いまの服のギミックを始める。
        void Switch(AvatarProfile.Outfit outfit)
        {
            foreach (var entry in entries) entry.renderer.SetBlendShapeWeight(entry.index, 0f);
            entries.Clear();
            foreach (var gimmick in outfit.gimmicks)
            {
                var renderer = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == gimmick.mesh);
                var index = renderer != null && renderer.sharedMesh != null ? renderer.sharedMesh.GetBlendShapeIndex(gimmick.name) : -1;
                if (index < 0)
                {
                    Debug.LogWarning($"[OutfitGimmicks] ブレンドシェイプ {gimmick.mesh}/{gimmick.name} が見つからない");
                    continue;
                }
                var entry = new Entry { gimmick = gimmick, renderer = renderer, index = index };
                entry.timer = NextTimer(gimmick);
                entries.Add(entry);
            }
            Debug.Log($"[OutfitGimmicks] 服 {outfit.id} のギミック {entries.Count} 個: {string.Join("、", entries.Select(e => $"{e.gimmick.mesh}/{e.gimmick.name}（{(e.gimmick.on == "" || e.gimmick.on == null ? $"{e.timer:F0} 秒後" : e.gimmick.on)}）"))}");
        }

        float NextTimer(AvatarProfile.OutfitGimmick gimmick)
        {
            if (gimmick.after == null || gimmick.after.Length < 2) return float.PositiveInfinity;
            return Random.Range(gimmick.after[0], Mathf.Max(gimmick.after[0], gimmick.after[1])) * afterScale;
        }

        void Update()
        {
            if (entries.Count == 0) return;

            var mode = aiAvatar.Mode;
            var userSpoke = (previousMode == AIAvatar.AvatarMode.Sleep && mode != AIAvatar.AvatarMode.Sleep)
                || (previousMode != AIAvatar.AvatarMode.Conversation && mode == AIAvatar.AvatarMode.Conversation);
            previousMode = mode;

            var activityId = activity.Current?.id;
            var sleepOutro = activityId == "sleep" && activity.CurrentPhase == AvatarActivity.Phase.Outro
                && (previousActivity != activityId || previousPhase != AvatarActivity.Phase.Outro);
            previousActivity = activityId;
            previousPhase = activity.CurrentPhase;

            foreach (var entry in entries)
            {
                var gimmick = entry.gimmick;
                if (userSpoke && entry.target > 0f)
                {
                    entry.target = 0f;
                    entry.timer = NextTimer(gimmick);
                    Debug.Log($"[OutfitGimmicks] {gimmick.mesh}/{gimmick.name} を戻す。次は {entry.timer:F0} 秒後");
                }
                else if (entry.target == 0f && !string.IsNullOrEmpty(gimmick.on) && gimmick.on == "sleep_outro" && sleepOutro)
                {
                    entry.target = 100f;
                    Debug.Log($"[OutfitGimmicks] {gimmick.mesh}/{gimmick.name} をずらす（{gimmick.on}）");
                }
                else if (entry.target == 0f && string.IsNullOrEmpty(gimmick.on))
                {
                    // Time.deltaTime は Time.maximumDeltaTime で頭打ちになるので、バックグラウンドと端末のロックの間の時間は数えない。
                    entry.timer -= Time.deltaTime;
                    if (entry.timer <= 0f)
                    {
                        entry.target = 100f;
                        Debug.Log($"[OutfitGimmicks] {gimmick.mesh}/{gimmick.name} をずらす（時間）");
                    }
                }
                entry.weight = Mathf.MoveTowards(entry.weight, entry.target, 100f / Mathf.Max(gimmick.seconds, 0.01f) * Time.deltaTime);
                entry.renderer.SetBlendShapeWeight(entry.index, entry.weight);
            }
        }
    }
}
