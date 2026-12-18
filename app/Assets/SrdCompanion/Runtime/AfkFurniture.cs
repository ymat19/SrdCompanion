using UnityEngine;

namespace SrdCompanion
{
    // VRSuya の「VRChat AFK 3種セット」の家具（机、椅子、ノートパソコン）を、VRSuya の FX レイヤー
    // （VRSuya_AFK_FXLayer_Object.controller）のまま動かす（Item 64）。FX レイヤーは、VRChat が AFK のときに立てる組み込みの
    // パラメーター AFK と、メニューの TypeAFK で状態を選ぶ。このアプリには VRChat が無いので、家具が有効になるたびに、
    // 作業のモードの値を設定する。家具は座る身振りの間だけ有効なので、座るたびに VRSuya の Intro（画面の板を開く）から始まる。
    [RequireComponent(typeof(Animator))]
    public sealed class AfkFurniture : MonoBehaviour
    {
        // VRSuya の FX レイヤーで、作業のモード（AFK_Working）へ入る TypeAFK の値。
        public const int WorkingType = 1;

        void OnEnable()
        {
            var animator = GetComponent<Animator>();
            animator.SetBool("AFK", true);
            animator.SetInteger("TypeAFK", WorkingType);
        }
    }
}
