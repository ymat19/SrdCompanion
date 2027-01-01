using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 胸の大きさ。服装の設定の画面（CompanionScreen の Tray）のスライダーで、胸の揺れ骨の localScale を変える。服も同じ骨に付いているので、
    // 肌と一緒に大きさが変わる。揺れ骨（VRMSpringBone）と Animator は、この骨の localScale を書き換えない。
    // IMERIS の作者のブレンドシェイプ Breast_big を使わないのは、VRM では効かないため。頂点が、はじめから大きい形になっていて、Breast_big は、
    // Imeris_body では胸の骨に付いた頂点を 1 つも動かさず、M_main ではどの頂点も動かさない（IMERIS_outfits.vrm のモーフの差分を読んで
    // 確認した）。ルームウェアの innna_.big は服だけの形なので、肌の大きさは変わらない。
    public sealed class BustSize : MonoBehaviour
    {
        const string PrefsKey = "SrdCompanion.BustSize";

        [SerializeField] TextAsset profile;
        [SerializeField] CompanionScreen screen;

        Transform[] bones = System.Array.Empty<Transform>();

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
            Set(PlayerPrefs.GetFloat(PrefsKey, 1f));
            screen.Bust = this;
            Debug.Log($"[BustSize] 胸の大きさ {Value:F2}（{Min:F2}〜{Max:F2}）");
        }

        public void Set(float value)
        {
            Value = Mathf.Clamp(value, Min, Max);
            foreach (var bone in bones) bone.localScale = Vector3.one * Value;
        }

        public void Save()
        {
            PlayerPrefs.SetFloat(PrefsKey, Value);
            PlayerPrefs.Save();
            Debug.Log($"[BustSize] 胸の大きさを保存した: {Value:F2}");
        }
    }
}
