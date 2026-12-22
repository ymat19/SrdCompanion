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
    // 読む側（AvatarPlacement は -7、PropGrounding は -6、AvatarGrounding は -5、AvatarSeat は -2、SrdViewSpaceFit は -1）より先に、
    // 同じフレームの LateUpdate で決める。Animator は LateUpdate の前に評価し終えているので、どの LateUpdate より前でも、同じフレームの状態を読める
    // （Item 87。-3 のときは、前の 4 つが前のフレームの Weights を読み、遷移の 1 フレーム目に AppliedLift が動かないまま HipsLift が跳ねた）。
    [DefaultExecutionOrder(-8)]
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
        // Intro から Loop への遷移を始めたか（Intro の終わり）。AvatarRoutine は、sleep の寝顔を、Loop に入る前のここから出す
        // （横になり終えてから Loop に入るまでの間、目が開いていた。Item 88）。
        public bool EnteringLoop { get; private set; }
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
        // 食べる腕のレイヤー（AnimatorBuilder.AddEatArmLayers）の番号。
        int eatRightLayer = -1;
        int eatLeftLayer = -1;
        readonly Dictionary<int, (AvatarProfile.Activity activity, Phase phase)> states = new();
        readonly Dictionary<int, AvatarProfile.Activity> byParam = new();
        readonly List<(AvatarProfile.Activity activity, float weight)> weights = new();
        // 割り込まれた遷移の、割り込まれた時点の重み。
        readonly Dictionary<AvatarProfile.Activity, float> carry = new();
        bool wasInTransition;
        float lastProgress;
        int lastFrom;
        int lastTo;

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
                }
                byParam[settings.BaseParamOf(activity)] = activity;
            }
            Current = stand;
            animator = avatar.GetComponent<Animator>();
            eatRightLayer = animator.GetLayerIndex(AnimatorBuilderNames.EatRightLayerName);
            eatLeftLayer = animator.GetLayerIndex(AnimatorBuilderNames.EatLeftLayerName);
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
            UpdateWeights(current.activity, inTransition ? next.activity : current.activity, inTransition, animator.GetCurrentAnimatorStateInfo(0).shortNameHash, inTransition ? animator.GetNextAnimatorStateInfo(0).shortNameHash : 0);
            UpdateEatArm();
            var entering = inTransition && current.phase == Phase.Intro && next.phase == Phase.Loop && next.activity == current.activity;
            if (activity == Current && phase == CurrentPhase && leaving == Leaving && entering == EnteringLoop) return;
            (Current, CurrentPhase, Leaving, EnteringLoop) = (activity, phase, leaving, entering);
            Debug.Log($"[AvatarActivity] {Current.id} {CurrentPhase}{(Leaving ? "（終わり）" : "")}{(EnteringLoop ? "（Loop へ遷移中）" : "")}");
            Changed.Invoke();
        }

        // Loop の間だけに限らない。snack の Intro と Outro の体は、本を持つ姿勢（Motion002）なので、腕のレイヤーが無いと、
        // お菓子が開いた手から浮く。自前の秒数でフェードしないのは、体の遷移より先に 0 になると、本を持つ腕が見えるため。
        void UpdateEatArm()
        {
            if (eatRightLayer < 0 || eatLeftLayer < 0) return;
            var weight = 0f;
            foreach (var (a, w) in weights) if (a.HasEatArm) weight += w;
            if (weight > 0f && animator.GetLayerWeight(eatRightLayer) == 0f)
            {
                // 手前で持つ姿勢（クリップの始め）から見せる。
                animator.Play(AnimatorBuilderNames.EatRightLayerName, eatRightLayer, 0f);
                animator.Play(AnimatorBuilderNames.EatLeftLayerName, eatLeftLayer, 0f);
            }
            animator.SetLayerWeight(eatRightLayer, weight);
            animator.SetLayerWeight(eatLeftLayer, weight);
        }

        // 遷移が別の遷移に割り込まれると、AnimatorTransitionInfo.normalizedTime は 0 から数え直され、遷移元と遷移先も替わる。
        // 重みをそのまま数えなおすと、入りかけていたアクティビティの重みが 1 フレームで 0 に落ち、ルートが 1 フレームで立っていた
        // 位置へ戻る（Item 87 のレビュー。stand から work の Intro の遷移を、stand の別の待機への遷移で割り込むと、ルートの向きが
        // 13.4 度、1 フレームで戻った）。割り込まれた時点の重みを持ち越し、新しい遷移の間に、遷移の進みに合わせて 0 へ下げる。
        // Outro から出る遷移は、Exit Time を過ぎたあとは割り込まれない（Unity の Exit Time は、通り過ぎたときだけ発動する）ので、
        // 持ち越しの対象は、Exit Time の無い、待機から Intro へ入る遷移である。
        void UpdateWeights(AvatarProfile.Activity from, AvatarProfile.Activity to, bool inTransition, int fromHash, int toHash)
        {
            var t = inTransition ? Mathf.Clamp01(animator.GetAnimatorTransitionInfo(0).normalizedTime) : 0f;
            var interrupted = inTransition && wasInTransition && (t < lastProgress || fromHash != lastFrom || toHash != lastTo);
            if (interrupted)
            {
                carry.Clear();
                foreach (var (a, w) in weights) carry[a] = w;
            }
            else if (!inTransition) carry.Clear();
            (wasInTransition, lastProgress, lastFrom, lastTo) = (inTransition, t, fromHash, toHash);
            weights.Clear();
            if (!inTransition || from == to)
            {
                if (from != stand) weights.Add((from, 1f));
            }
            else
            {
                if (from != stand) weights.Add((from, 1f - t));
                if (to != stand) weights.Add((to, t));
            }
            if (carry.Count == 0) return;
            foreach (var (a, w) in carry)
            {
                var index = weights.FindIndex(x => x.activity == a);
                var carried = w * (1f - t);
                if (index < 0) weights.Add((a, carried));
                else weights[index] = (a, Mathf.Min(1f, weights[index].weight + carried));
            }
        }

        (AvatarProfile.Activity activity, Phase phase) Of(int hash) => states.TryGetValue(hash, out var found) ? found : (stand, Phase.Loop);
    }
}
