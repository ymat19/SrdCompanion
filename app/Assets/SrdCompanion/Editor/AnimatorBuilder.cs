using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // ChatdollKit の ModelController が動かせる AnimatorController を作る。形は ChatdollKit の
    // Setup Animator（ModelControllerEditor.cs）と同じで、整数の BaseParam の値で状態を切り替える。
    // クリップはライセンス素材で公開リポジトリに置けないので、Controller もビルドのたびに作る。
    public static class AnimatorBuilder
    {
        public const string ParameterName = "BaseParam";
        const string ControllerPath = SceneBuilder.GeneratedDirectory + "/AvatarAnimator.controller";
        const float FadeLength = 0.5f;

        // 待機アニメを BaseParam = 0 に置く。ModelController は待機を登録しないと BaseParam = 0 を待機として使う。
        public static AnimatorController Build(AvatarProfile profile)
        {
            var clip = AssetDatabase.LoadAllAssetsAtPath(profile.idleClip).OfType<AnimationClip>()
                .FirstOrDefault(c => !c.name.StartsWith("__preview__"))
                ?? throw new InvalidOperationException($"待機アニメ {profile.idleClip} を読めない");

            Directory.CreateDirectory(SceneBuilder.GeneratedDirectory);
            AssetDatabase.DeleteAsset(ControllerPath);
            var controller = AnimatorController.CreateAnimatorControllerAtPath(ControllerPath);
            controller.AddParameter(ParameterName, AnimatorControllerParameterType.Int);

            var machine = controller.layers[0].stateMachine;
            var fallback = machine.AddState("Default");
            var idle = AddState(machine, fallback, clip, 0);
            // Setup Animator は Default から始めるが、それだと起動直後に素の姿勢から待機へ溶ける様子が映るので、
            // 待機から始める。
            machine.defaultState = idle;

            Debug.Log($"[AnimatorBuilder] 待機アニメ {clip.name}（{clip.length:F1} 秒）");
            return controller;
        }

        static AnimatorState AddState(AnimatorStateMachine machine, AnimatorState fallback, AnimationClip clip, int value)
        {
            var state = machine.AddState(clip.name);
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
