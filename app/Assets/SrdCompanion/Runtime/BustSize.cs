using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 胸の大きさ。服装の設定の画面（CompanionScreen の Tray）のスライダーで、胸の揺れ骨の localScale を変える。服も同じ骨に付いているので、
    // 肌と一緒に大きさが変わる。揺れ骨（VRMSpringBone）と Animator は、この骨の localScale を書き換えない。
    // IMERIS の作者のブレンドシェイプ Breast_big を使わないのは、VRM では効かないため。頂点が、はじめから大きい形になっていて、Breast_big は、
    // Imeris_body では胸の骨に付いた頂点を 1 つも動かさず、M_main ではどの頂点も動かさない（IMERIS_outfits.vrm のモーフの差分を読んで
    // 確認した）。ルームウェアの innna_.big は服だけの形なので、肌の大きさは変わらない。
    // LateUpdate（BustSkin）は、VRMSpringBone（11000）と DanceCloth（11002）が、このフレームの揺れ骨の向きを決めたあとに実行する。先に実行すると、
    // 前のフレームの向きを読み、胸が急に曲がったフレームで、肌が布の前に出る。
    [DefaultExecutionOrder(11003)]
    public sealed class BustSize : MonoBehaviour
    {
        const string PrefsKey = "SrdCompanion.BustSize";

        [SerializeField] TextAsset profile;
        [SerializeField] CompanionScreen screen;
        [SerializeField] DanceArms arms;
        [SerializeField] AvatarLookAt lookAt;

        Transform[] bones = System.Array.Empty<Transform>();
        BustWeights weights;
        BustSkin skin;
        VRMSpringBone[] springs = System.Array.Empty<VRMSpringBone>();

        // 保存と Refit を済ませた値。
        float saved = 1f;

        public float Min { get; private set; }
        public float Max { get; private set; }
        public float Value { get; private set; } = 1f;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var bust = AvatarProfile.Parse(profile.text).bust;
            bones = avatar.GetComponentsInChildren<Transform>(true).Where(t => bust.bones.Contains(t.name)).ToArray();
            if (bones.Length == 0) return;
            (Min, Max) = (bust.min, bust.max);
            BustStraps.Tuck(avatar, bust);
            BustCollar.Blend(avatar, bust);
            weights = new BustWeights(avatar, bust);
            skin = new BustSkin(avatar, bust, lookAt);
            springs = avatar.GetComponentsInChildren<VRMSpringBone>(true).Where(s => s.RootBones.Any(bones.Contains)).ToArray();
            Set(PlayerPrefs.GetFloat(PrefsKey, 1f));
            if (Value != 1f) Refit();
            saved = Value;
            screen.Bust = this;
            Debug.Log($"[BustSize] 胸の大きさ {Value:F2}（{Min:F2}〜{Max:F2}）");
        }

        public void Set(float value)
        {
            Value = Mathf.Clamp(Mathf.Round(value * 100f) / 100f, Min, Max);
            foreach (var bone in bones) bone.localScale = Vector3.one * Value;
            weights?.Apply(Value);
        }

        void LateUpdate() => skin?.Update();

        // 揺れ骨の長さと、踊る間に手を外へ出す体の表面を、いまの大きさに合わせる。VRMSpringBone は長さを Setup のときだけ計算するので、呼び直さないと、
        // 腕との当たり判定が見た目の位置からずれる。
        void Refit()
        {
            foreach (var spring in springs) spring.Setup();
            arms.Resize(bones.Select(b => b.name).ToArray(), Value);
        }

        // スライダーから指を離したときと、設定の画面を閉じたときに呼ぶ。
        public void Save()
        {
            if (Value == saved) return;
            saved = Value;
            Refit();
            PlayerPrefs.SetFloat(PrefsKey, Value);
            PlayerPrefs.Save();
            Debug.Log($"[BustSize] 胸の大きさを保存した: {Value:F2}");
        }
    }
}
