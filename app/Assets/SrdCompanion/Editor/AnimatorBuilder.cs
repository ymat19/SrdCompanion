using System;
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
    // クリップはライセンス素材で公開リポジトリに置けないので、Controller もビルドのたびに作る。
    public static class AnimatorBuilder
    {
        public const string ParameterName = AnimatorBuilderNames.ParameterName;
        // ChatdollKit の Setup Animator が作る加算のレイヤーの名前。ModelController は Animation の
        // LayeredAnimationLayerName でこの名前を引く。
        public const string AdditiveLayerName = AnimatorBuilderNames.AdditiveLayerName;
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
            var idle = AddState(machine, fallback, "idle", Load(profile.idleClip), 0, FadeLength);
            // Setup Animator は Default から始めるが、それだと起動直後に素の姿勢から待機へ溶ける様子が映るので、
            // 待機から始める。
            machine.defaultState = idle;
            foreach (var motion in profile.idleMixes.Concat(profile.sleepMixes).Concat(profile.gestures.Where(g => !g.layer)))
            {
                // 椅子に座る身振り（seated）へは 0 秒で移る（Item 64）。0.5 秒かけて姿勢を混ぜると、混ぜている途中の立った脚が、
                // AvatarSeat が置いた椅子の座面を貫く。抜けるときは、立っていた位置で 0.5 秒かけて立ち上がる。
                AddState(machine, fallback, motion.name, Load(motion.clip), profile.BaseParamOf(motion), motion.seated ? 0f : FadeLength);
            }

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

            Debug.Log($"[AnimatorBuilder] 待機 1 + {profile.idleMixes.Length}、Sleep のモードの待機 {profile.sleepMixes.Length}、身振り {profile.gestures.Length}（加算 {profile.gestures.Count(g => g.layer)}）");
            return controller;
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

        static AnimatorState AddState(AnimatorStateMachine machine, AnimatorState fallback, string name, AnimationClip clip, int value, float enterDuration)
        {
            var state = machine.AddState(name);
            state.motion = clip;

            var enter = machine.AddAnyStateTransition(state);
            enter.duration = enterDuration;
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
