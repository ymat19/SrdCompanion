using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Events;

namespace SrdCompanion
{
    // アバターのベースのレイヤーの状態から、いまのアクティビティ（AvatarProfile.activities）とフェーズを決める（Item 74）。
    // AvatarSeat、AvatarLookAt、SrdViewSpaceFit、AvatarRoutine は、この値だけを読み、自分では Animator の状態を読まない。
    // 状態は、StateMachineBehaviour ではなく、毎フレーム shortNameHash で読む。ChatdollKit の ModelController は CrossFade で
    // 身振りを替え、Unity の文書は、割り込みのときに OnStateExit をいつ呼ぶかを書いていない。
    // 読む側（AvatarSeat は -2、SrdViewSpaceFit は -1）より先に、同じフレームの LateUpdate で決める。
    [DefaultExecutionOrder(-3)]
    public sealed class AvatarActivity : MonoBehaviour
    {
        public enum Phase { Intro, Loop, Outro }

        [SerializeField] TextAsset profile;

        // アクティビティかフェーズが変わったフレームで 1 回呼ぶ。
        public UnityEvent Changed = new();

        public AvatarProfile.Activity Current { get; private set; }
        public Phase CurrentPhase { get; private set; } = Phase.Loop;
        // Outro から、次の状態への遷移を始めたか（Outro の終わり）。AvatarSeat は、ここで椅子から戻す。
        public bool Leaving { get; private set; }
        public bool Ready => animator != null;
        // アクティビティごとの重み（0〜1。AvatarSeat と AvatarPlacement が、ルートの補正を混ぜる割合）。ベースのレイヤーの
        // 遷移の進み（AnimatorTransitionInfo.normalizedTime）から決める。立つ待機と身振りは含めない。
        //   組の外から Intro へ入る遷移: 入るアクティビティが t
        //   Outro から組の外へ出る遷移: 出るアクティビティが 1 - t
        //   Outro から別のアクティビティの Intro への遷移: 出る側が 1 - t、入る側が t
        //   遷移していない間と、同じアクティビティの中の遷移: 1
        public IReadOnlyList<(AvatarProfile.Activity activity, float weight)> Weights => weights;
        // Current の重み。
        public float Weight => WeightOf(Current);
        public float WeightOf(AvatarProfile.Activity activity)
        {
            foreach (var (a, w) in weights) if (a == activity) return w;
            return 0f;
        }
        // ベースのレイヤーの Animator のパラメーターの、いまの値。
        public int BaseParam => animator.GetInteger(AnimatorBuilderNames.ParameterName);
        // Outro の間の、次のアクティビティ。Outro から出る遷移は Animator のパラメーターの値を条件にする（AnimatorBuilder）ので、
        // その値のアクティビティにする。Intro、Loop、Outro の無い値（待機と身振り）なら stand。SrdViewSpaceFit は、Outro の
        // 始まりから、この行き先の倍率へ向かう。
        public AvatarProfile.Activity Next => animator != null && byParam.TryGetValue(animator.GetInteger(AnimatorBuilderNames.ParameterName), out var next) && next != Current ? next : stand;

        Animator animator;
        AvatarProfile.Activity stand;
        readonly Dictionary<int, (AvatarProfile.Activity activity, Phase phase)> states = new();
        readonly Dictionary<int, AvatarProfile.Activity> byParam = new();
        readonly List<(AvatarProfile.Activity activity, float weight)> weights = new();

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var settings = AvatarProfile.Parse(profile.text);
            stand = settings.Stand;
            foreach (var activity in settings.Sequences)
            {
                states[Animator.StringToHash(activity.IntroState)] = (activity, Phase.Intro);
                states[Animator.StringToHash(activity.LoopState)] = (activity, Phase.Loop);
                states[Animator.StringToHash(activity.OutroState)] = (activity, Phase.Outro);
                if (activity.HasSkip)
                {
                    states[Animator.StringToHash(activity.IntroBState)] = (activity, Phase.Intro);
                    states[Animator.StringToHash(activity.OutroBState)] = (activity, Phase.Outro);
                }
                byParam[settings.BaseParamOf(activity)] = activity;
            }
            Current = stand;
            animator = avatar.GetComponent<Animator>();
            Debug.Log($"[AvatarActivity] アクティビティ: {string.Join("、", settings.activities.Select(a => a.id))}");
        }

        public bool Is(string id) => Current != null && Current.id == id;

        void LateUpdate()
        {
            if (animator == null) return;
            var current = Of(animator.GetCurrentAnimatorStateInfo(0).shortNameHash);
            var inTransition = animator.IsInTransition(0);
            var next = inTransition ? Of(animator.GetNextAnimatorStateInfo(0).shortNameHash) : current;
            // 遷移中は、Intro へ入る遷移なら遷移先、Outro から出る遷移なら遷移元のアクティビティとする。同じアクティビティの
            // Intro か Loop から Outro への遷移は、Outro とする。
            var (activity, phase) = inTransition && next.phase == Phase.Intro && next.activity != current.activity ? next
                : inTransition && next.phase == Phase.Outro && next.activity == current.activity ? next
                : current;
            var leaving = inTransition && current.phase == Phase.Outro && next.activity != current.activity && activity == current.activity;
            UpdateWeights(current.activity, inTransition ? next.activity : current.activity, inTransition);
            if (activity == Current && phase == CurrentPhase && leaving == Leaving) return;
            (Current, CurrentPhase, Leaving) = (activity, phase, leaving);
            Debug.Log($"[AvatarActivity] {Current.id} {CurrentPhase}{(Leaving ? "（終わり）" : "")}");
            Changed.Invoke();
        }

        void UpdateWeights(AvatarProfile.Activity from, AvatarProfile.Activity to, bool inTransition)
        {
            weights.Clear();
            if (!inTransition || from == to)
            {
                if (from != stand) weights.Add((from, 1f));
                return;
            }
            var t = Mathf.Clamp01(animator.GetAnimatorTransitionInfo(0).normalizedTime);
            if (from != stand) weights.Add((from, 1f - t));
            if (to != stand) weights.Add((to, t));
        }

        (AvatarProfile.Activity activity, Phase phase) Of(int hash) => states.TryGetValue(hash, out var found) ? found : (stand, Phase.Loop);
    }
}
