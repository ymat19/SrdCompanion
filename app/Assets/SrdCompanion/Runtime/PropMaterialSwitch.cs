using UnityEngine;

namespace SrdCompanion
{
    // アクティビティに入るたびに、家具のマテリアルを、同じ確率でどれかに替える（Item 82。phone のビーズクッションの
    // BeanBag_Fabric と、tools/modeling のリネン）。VRSuya の VRChat 用の設定は、利用者がメニューで選ぶので、アプリでは入るたびに引く。
    // Intro の前のフレームで替えるので、Intro の間に切り替わる様子は映らない。同じ小物（splitProp）を使うアクティビティから移るときは、
    // 手に持ったままなので替えない（読書どうしの遷移）。
    public sealed class PropMaterialSwitch : MonoBehaviour
    {
        [SerializeField] AvatarActivity activity;
        [SerializeField] string activityId;
        // アバターのルートからの Renderer のパス。
        [SerializeField] string rendererPath;
        [SerializeField] Material[] materials;

        Renderer target;
        bool inActivity;
        string previousProp = "";

        public void Setup(GameObject avatar)
        {
            var node = avatar.transform.Find(rendererPath);
            target = node != null ? node.GetComponent<Renderer>() : null;
            if (target == null)
            {
                Debug.LogWarning($"[PropMaterialSwitch] Renderer {rendererPath} が見つからない");
                return;
            }
            activity.Changed.AddListener(OnChanged);
        }

        void OnChanged()
        {
            var now = activity.Is(activityId);
            var prop = activity.Current.splitProp ?? "";
            if (now && !inActivity && (prop == "" || prop != previousProp))
            {
                var pick = materials[Random.Range(0, materials.Length)];
                var all = target.sharedMaterials;
                all[0] = pick;
                target.sharedMaterials = all;
                Debug.Log($"[PropMaterialSwitch] {rendererPath} のマテリアルを {pick.name} にした");
            }
            inActivity = now;
            previousProp = prop;
        }
    }
}
