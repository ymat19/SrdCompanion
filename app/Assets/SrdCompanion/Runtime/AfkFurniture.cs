using UnityEngine;

namespace SrdCompanion
{
    // VRSuya の「VRChat AFK 3種セット」の家具（机、椅子、ノートパソコン）を、VRSuya の FX レイヤー
    // （VRSuya_AFK_FXLayer_Object.controller）のまま動かす（Item 64）。FX レイヤーは、VRChat が AFK のときに立てる組み込みの
    // パラメーター AFK と、メニューの TypeAFK で状態を選ぶ。このアプリには VRChat が無いので、家具が有効になるたびに、
    // 作業のモードの値を設定する。
    [RequireComponent(typeof(Animator))]
    public sealed class AfkFurniture : MonoBehaviour
    {
        // VRSuya の FX レイヤーで、作業のモード（AFK_Working）へ入る TypeAFK の値。
        public const int WorkingType = 1;
        // VRSuya の FX レイヤーの、作業のモードの Intro の状態（サブステートマシン AFK_Working の AFK_Intro）。
        static readonly int WorkingIntro = Animator.StringToHash("AFK/Type3/Object.AFK_Working.AFK_Intro");

        void OnEnable()
        {
            var animator = GetComponent<Animator>();
            animator.SetBool("AFK", true);
            animator.SetInteger("TypeAFK", WorkingType);
            // Intro の最後の姿勢から始め、VRSuya の遷移で Loop へ進ませる。アバターは座った瞬間から Loop の姿勢
            // （VRSuya_AFK_Working_Loop_Action）なので、Intro を頭から再生すると、座ったアバターの下で、椅子、机、ノートパソコンが
            // 大きさ 0 から 5.6 秒かけて現れ、位置と向きを変える（VRSuya_AFK_Working_Intro_Object）。その間に動く
            // 座面の Collider がエプロンの帯をはじき、帯が座面の外へ水平に伸びた（Item 64 の見た目のレビュー）。画面の板を開く
            // 動きは Intro にだけあり、Loop には無いので、Intro を飛ばして Loop から始めると画面の板が閉じたままになる。
            animator.Play(WorkingIntro, 0, 1f);
        }
    }
}
