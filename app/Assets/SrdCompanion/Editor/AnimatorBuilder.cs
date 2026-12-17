using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // ChatdollKit の ModelController が動かせる AnimatorController を作る。形は ChatdollKit の
    // Setup Animator（ModelControllerEditor.cs）と同じで、ベースのレイヤーは整数の BaseParam の値で状態を切り替え、
    // 「Additive Layer」（加算）には、空の Default と、ModelController が CrossFadeInFixedTime で名前で呼ぶ状態を置く。
    // upperClip を書いた身振りがあるときだけ、Setup Animator に無い上半身（頭と腕）の同期レイヤーを、加算のレイヤーの前に足す。
    // ModelController.ResetLayers はこのレイヤーにも Default への CrossFade を呼ぶが、同期レイヤーは自分の状態を持たない
    // ので、状態も姿勢も変わらない（Unity 6000.3.30f1 で、IMERIS の待機と nod のスクリーンショットが、同期レイヤーの無い
    // Controller のものとピクセル単位で一致した。Item 64）。
    // クリップはライセンス素材で公開リポジトリに置けないので、Controller もビルドのたびに作る。
    public static class AnimatorBuilder
    {
        public const string ParameterName = AnimatorBuilderNames.ParameterName;
        // ChatdollKit の Setup Animator が作る加算のレイヤーの名前。ModelController は Animation の
        // LayeredAnimationLayerName でこの名前を引く。
        public const string AdditiveLayerName = AnimatorBuilderNames.AdditiveLayerName;
        const string UpperBodyLayerName = "Upper Body Layer";
        const string ControllerPath = SceneBuilder.GeneratedDirectory + "/AvatarAnimator.controller";
        const float FadeLength = 0.5f;

        public static AnimatorController Build(AvatarProfile profile)
        {
            Directory.CreateDirectory(SceneBuilder.GeneratedDirectory);
            AssetDatabase.DeleteAsset(ControllerPath);
            var controller = AnimatorController.CreateAnimatorControllerAtPath(ControllerPath);
            controller.AddParameter(ParameterName, AnimatorControllerParameterType.Int);

            // ベースのレイヤー: 0 が待機、続いて待機に混ぜるクリップと、加算でない身振り（AvatarProfile.BaseParamOf の順）。
            var machine = controller.layers[0].stateMachine;
            var fallback = machine.AddState("Default");
            var idle = AddState(machine, fallback, "idle", Load(profile.idleClip), 0);
            var baseStates = new Dictionary<AvatarProfile.Motion, AnimatorState>();
            // Setup Animator は Default から始めるが、それだと起動直後に素の姿勢から待機へ溶ける様子が映るので、
            // 待機から始める。
            machine.defaultState = idle;
            foreach (var motion in profile.idleMixes.Concat(profile.gestures.Where(g => !g.layer)))
            {
                baseStates[motion] = AddState(machine, fallback, motion.name, Load(motion.clip), profile.BaseParamOf(motion));
            }

            var uppers = profile.gestures.Where(g => !string.IsNullOrEmpty(g.upperClip)).ToArray();
            var layered = uppers.FirstOrDefault(g => g.layer);
            if (layered != null) throw new InvalidOperationException($"身振り {layered.name} は加算のレイヤーなので、upperClip を使えない");
            if (uppers.Length > 0) AddUpperBodyLayer(controller, idle, baseStates, uppers);

            // 加算のレイヤー（Anime Girl Idle Animations の Readme の「Animation Layers in additive mode」）。
            // AnimatorController.layers は複製を返すので、設定してから配列ごと戻す（Unity の AnimatorController.layers の文書）。
            controller.AddLayer(AdditiveLayerName);
            var layers = controller.layers;
            var additive = layers[layers.Length - 1];
            additive.blendingMode = AnimatorLayerBlendingMode.Additive;
            additive.defaultWeight = 1f;
            controller.layers = layers;
            var layerMachine = additive.stateMachine;
            layerMachine.defaultState = layerMachine.AddState("Default");
            foreach (var motion in profile.gestures.Where(g => g.layer))
            {
                layerMachine.AddState(motion.name).motion = Load(motion.clip);
            }

            Debug.Log($"[AnimatorBuilder] 待機 1 + {profile.idleMixes.Length}、身振り {profile.gestures.Length}（加算 {profile.gestures.Count(g => g.layer)}、上半身 {uppers.Length}）");
            return controller;
        }

        // 上半身のレイヤー（Unity マニュアル「Animation Layers」の Sync と Avatar Mask）。ベースのレイヤーに同期し、
        // upperClip の身振りの状態だけ、頭と腕を upperClip にする。Timing は既定のオフで、upperClip はベースのクリップの長さに
        // 伸縮して再生される（同じマニュアル）。動きの速さを変えないよう、2 本のクリップの区間は同じ長さに切る。
        static void AddUpperBodyLayer(AnimatorController controller, AnimatorState idle,
            Dictionary<AvatarProfile.Motion, AnimatorState> baseStates, AvatarProfile.Motion[] uppers)
        {
            var mask = new AvatarMask { name = UpperBodyLayerName };
            for (var part = AvatarMaskBodyPart.Root; part < AvatarMaskBodyPart.LastBodyPart; part++)
            {
                // Body（Hips、Spine、Chest）は下のクリップのままにする。Body も当てると、座ったクリップの腰の傾きの上に立った
                // クリップの背骨が乗り、上体が前に倒れて顔が髪に隠れた（Item 64 のローカルのスクリーンショット）。
                mask.SetHumanoidBodyPartActive(part, part is AvatarMaskBodyPart.Head
                    or AvatarMaskBodyPart.LeftArm or AvatarMaskBodyPart.RightArm
                    or AvatarMaskBodyPart.LeftFingers or AvatarMaskBodyPart.RightFingers);
            }
            AssetDatabase.AddObjectToAsset(mask, controller);

            controller.AddLayer(UpperBodyLayerName);
            var layers = controller.layers;
            var upper = layers[layers.Length - 1];
            upper.syncedLayerIndex = 0;
            upper.blendingMode = AnimatorLayerBlendingMode.Override;
            upper.defaultWeight = 1f;
            upper.avatarMask = mask;
            // 差し替えを当てない状態の動作を、Unity のマニュアルは書いていない。モーションを持つ状態には、ベースと同じクリップを
            // 当てて、upperClip の無い身振りの見た目を変えない。モーションの無い Default には当てない（下のレイヤーの姿勢を通す）。
            upper.SetOverrideMotion(idle, idle.motion);
            foreach (var (motion, state) in baseStates)
            {
                upper.SetOverrideMotion(state, uppers.Contains(motion) ? Load(motion.upperClip) : state.motion);
            }
            controller.layers = layers;
        }

        // AvatarProfile.Motions の順に、クリップの長さとループかどうか（実行時の AvatarGestures が使う）。
        public static (float[] lengths, bool[] loops) Measure(AvatarProfile profile)
        {
            var clips = profile.Motions().Select(m => Load(m.clip)).ToArray();
            return (clips.Select(c => c.length).ToArray(), clips.Select(c => c.isLooping).ToArray());
        }

        public static AnimationClip Load(string path)
        {
            var clip = AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>()
                .FirstOrDefault(c => !c.name.StartsWith("__preview__"))
                ?? throw new InvalidOperationException($"アニメーションのクリップ {path} を読めない");
            // .meta がコピーされず、ModelImporter の既定（Generic）で取り込まれたクリップは、VRM の Humanoid に当たらず動かない。
            // 身振りが動かないまま TestFlight にデプロイしないよう、ビルドを止める。
            if (!clip.isHumanMotion) throw new InvalidOperationException($"アニメーションのクリップ {path} が Humanoid でない。Unity が書いた .meta を素材リポジトリに置く");
            return clip;
        }

        static AnimatorState AddState(AnimatorStateMachine machine, AnimatorState fallback, string name, AnimationClip clip, int value)
        {
            var state = machine.AddState(name);
            state.motion = clip;

            var enter = machine.AddAnyStateTransition(state);
            enter.duration = FadeLength;
            enter.exitTime = 0;
            enter.canTransitionToSelf = false;
            enter.AddCondition(AnimatorConditionMode.Equals, value, ParameterName);

            var leave = state.AddTransition(fallback);
            leave.duration = FadeLength;
            leave.exitTime = 0;
            leave.AddCondition(AnimatorConditionMode.NotEqual, value, ParameterName);
            return state;
        }
    }
}
