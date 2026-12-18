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
    // クリップはライセンス素材で公開リポジトリに置けないので、Controller もビルドのたびに作る。
    public static class AnimatorBuilder
    {
        public const string ParameterName = AnimatorBuilderNames.ParameterName;
        // ChatdollKit の Setup Animator が作る加算のレイヤーの名前。ModelController は Animation の
        // LayeredAnimationLayerName でこの名前を引く。
        public const string AdditiveLayerName = AnimatorBuilderNames.AdditiveLayerName;
        const string ControllerPath = SceneBuilder.GeneratedDirectory + "/AvatarAnimator.controller";
        const float FadeLength = 0.5f;
        // Intro、Loop、Outro の間の遷移は、VRSuya が配布した Animator Controller（VRSuya_AFK_ActionLayer.controller）の Sleeping の値を
        // そのまま使う（Intro から Loop は Exit Time 0.7、Duration 0.36 秒。Loop から Outro は Duration 0.36 秒。Outro から BlendOut は
        // Exit Time 0.94、Duration 0.56 秒。どれも Fixed Duration）。VRSuya は AFK が切れたときに Loop から Outro へ移るが、ここでは
        // Loop を 1 周したときに移る。
        const float IntroExitTime = 0.7f;
        const float IntroToLoop = 0.36f;
        const float LoopToOutro = 0.36f;
        const float OutroExitTime = 0.94f;
        const float OutroBlendOut = 0.56f;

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
            var sequences = new List<(AnimatorState intro, int value)>();
            foreach (var motion in profile.idleMixes.Concat(profile.sleepMixes).Concat(profile.gestures.Where(g => !g.layer)))
            {
                // 椅子に座る身振り（seated）へは 0 秒で移る（Item 64）。0.5 秒かけて姿勢を混ぜると、混ぜている途中の立った脚が、
                // AvatarSeat が置いた椅子の座面を貫く。抜けるときは、立っていた位置で 0.5 秒かけて立ち上がる。
                if (motion.HasSequence) sequences.Add(AddSequence(machine, fallback, idle, motion, profile.BaseParamOf(motion)));
                else AddState(machine, fallback, motion.name, Load(motion.clip), profile.BaseParamOf(motion), motion.seated ? 0f : FadeLength);
            }

            // Intro へは、ベースのレイヤーのほかの状態から直接移る。Any State から移ると、Intro から Loop、Outro へ進んだあとも
            // 条件（パラメーターが寝る値）が成り立ち続け、Intro へ戻った（サブステートマシンへの Any State の遷移でも同じ）。
            // 状態の遷移は先頭から評価されるので、パラメーターが変わったときに抜ける遷移（Default へ）より前に置く。
            foreach (var (intro, value) in sequences)
            {
                foreach (var child in machine.states)
                {
                    var t = new AnimatorStateTransition { destinationState = intro, duration = FadeLength, exitTime = 0, hasExitTime = false, hideFlags = HideFlags.HideInHierarchy };
                    t.AddCondition(AnimatorConditionMode.Equals, value, ParameterName);
                    AssetDatabase.AddObjectToAsset(t, controller);
                    child.state.transitions = new[] { t }.Concat(child.state.transitions).ToArray();
                }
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
            var motions = profile.Motions();
            // Intro、Loop、Outro の長さは、待機へ戻り終わるまで（Intro の Exit Time まで、Loop の 1 周、Outro の Exit Time まで、
            // Outro から待機への遷移）。ModelController は、この長さが過ぎると待機を選び直す。長すぎると、待機へ戻ったあとも
            // パラメーターが寝る値のままで、待機から Intro へまた移る。
            var lengths = motions.Select(m => m.HasSequence
                ? Load(m.intro).length * IntroExitTime + Load(m.clip).length + Load(m.outro).length * OutroExitTime + OutroBlendOut
                : Load(m.clip).length).ToArray();
            var loops = motions.Select(m => !m.HasSequence && Load(m.clip).isLooping).ToArray();
            return (lengths, loops);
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

        // Intro、clip、Outro を順に再生する。3 つをサブステートマシンにまとめ、Any State からはサブステートマシンへ遷移する。
        static (AnimatorState intro, int value) AddSequence(AnimatorStateMachine machine, AnimatorState fallback, AnimatorState idle, AvatarProfile.Motion motion, int value)
        {
            var sub = machine.AddStateMachine(motion.name + "_sequence");
            var intro = sub.AddState(motion.IntroState);
            intro.motion = Load(motion.intro);
            var loop = sub.AddState(motion.name);
            loop.motion = Load(motion.clip);
            var outro = sub.AddState(motion.OutroState);
            outro.motion = Load(motion.outro);
            sub.defaultState = intro;
            foreach (var (from, to, exitTime, duration) in new[] { (intro, loop, IntroExitTime, IntroToLoop), (loop, outro, 1f, LoopToOutro), (outro, idle, OutroExitTime, OutroBlendOut) })
            {
                var next = from.AddTransition(to);
                next.hasExitTime = true;
                next.exitTime = exitTime;
                next.hasFixedDuration = true;
                next.duration = duration;
            }
            foreach (var state in new[] { intro, loop, outro })
            {
                var leave = state.AddTransition(fallback);
                leave.duration = FadeLength;
                leave.exitTime = 0;
                leave.AddCondition(AnimatorConditionMode.NotEqual, value, ParameterName);
            }
            return (intro, value);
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
