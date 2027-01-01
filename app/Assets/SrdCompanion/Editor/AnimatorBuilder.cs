using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // ChatdollKit の ModelController が動かせる AnimatorController を作る。ChatdollKit の Setup Animator（ModelControllerEditor.cs）
    // と同じく、ベースのレイヤーは整数の BaseParam の値で状態を切り替え、「Additive Layer」（加算）には、空の Default と、
    // ModelController が CrossFadeInFixedTime で名前で呼ぶ状態を置く。Setup Animator と違い、ベースのレイヤーの状態へは
    // Any State からではなく、各状態から直接移る（Build のコメント。アクティビティの Outro を再生するため）。
    // クリップはライセンス素材で公開リポジトリに置けないので、Controller もビルドのたびに作る。
    public static class AnimatorBuilder
    {
        public const string ParameterName = AnimatorBuilderNames.ParameterName;
        // ChatdollKit の Setup Animator が作る加算のレイヤーの名前。ModelController は Animation の
        // LayeredAnimationLayerName でこの名前を引く。
        public const string AdditiveLayerName = AnimatorBuilderNames.AdditiveLayerName;
        const string ControllerPath = SceneBuilder.GeneratedDirectory + "/AvatarAnimator.controller";
        const float FadeLength = 0.5f;
        const string PropLayerName = "AFK Object";
        const string PropMaskPath = SceneBuilder.GeneratedDirectory + "/AfkObject.mask";

        // Build が決めた、アクティビティごとの遷移の長さ。SplitPropClip と AddSequence が読む。
        static Timings timings;

        public static AnimatorController Build(AvatarProfile profile)
        {
            Directory.CreateDirectory(SceneBuilder.GeneratedDirectory);
            AssetDatabase.DeleteAsset(ControllerPath);
            var controller = AnimatorController.CreateAnimatorControllerAtPath(ControllerPath);
            copies.Clear();
            skips.Clear();
            controller.AddParameter(ParameterName, AnimatorControllerParameterType.Int);
            if (profile.Sequences.Any(a => a.lying))
                controller.AddParameter(AnimatorBuilderNames.BedRiseParameter, AnimatorControllerParameterType.Float);
            if (profile.Sequences.Any(a => !string.IsNullOrEmpty(a.groundBone)))
            {
                controller.AddParameter(AnimatorBuilderNames.PropDropParameter, AnimatorControllerParameterType.Float);
                controller.AddParameter(AnimatorBuilderNames.PropHipsParameter, AnimatorControllerParameterType.Float);
            }

            // ベースのレイヤー: 立っている待機のクリップ、Intro と Loop と Outro のあるアクティビティ、加算でない身振り
            // （AvatarProfile.BaseParamOf の順）。
            var machine = controller.layers[0].stateMachine;
            var fallback = machine.AddState("Default");
            // 行き先（BaseParam の値ごとに、入る状態と、入るときの遷移の長さ）。
            var entries = new List<Entry>();
            foreach (var motion in profile.Stand.clips.Concat(profile.gestures.Where(g => !g.layer)))
            {
                var value = profile.BaseParamOf(motion);
                entries.Add(new Entry(AddState(machine, fallback, motion.name, Fitted(Load(motion.clip), motion.fit), value), value, FadeLength, null, false, null));
            }
            // Setup Animator は Default から始めるが、それだと起動直後に素の姿勢から待機へ溶ける様子が映るので、
            // 立っている待機の先頭から始める。
            var idle = entries[0].State;
            machine.defaultState = idle;
            timings = DecideTimings(profile);
            var sequences = new List<(AnimatorState intro, AnimatorState loop, AnimatorState outro, AvatarProfile.Activity activity)>();
            // Outro から出る遷移の Exit Time と、立つ状態へ移る長さ、別のアクティビティの Intro へ移る長さ（状態ごと）。
            var outros = new Dictionary<AnimatorState, (AvatarProfile.Activity activity, float exitTime)>();
            var locked = new HashSet<AnimatorState>();
            foreach (var activity in profile.Sequences)
            {
                var value = profile.BaseParamOf(activity);
                var (sub, intro, loop, outro) = AddSequence(machine, idle, activity, value);
                entries.Add(new Entry(intro, value, timings.Enter(activity), sub, true, activity));
                sequences.Add((intro, loop, outro, activity));
                locked.UnionWith(new[] { intro, loop });
                if (skips.TryGetValue(activity, out var skip)) locked.Add(skip.IntroB);
                outros[outro] = (activity, activity.transitions.outroExitTime);
            }

            // Any State の遷移は使わず、各状態から各行き先へ直接移る。Any State の遷移は、いまいる状態の遷移より先に評価されるので、
            // アクティビティの Loop から Outro へ移る前に、次の行き先へ移ってしまう。Intro、Loop、Outro の組へは、組の外からだけ
            // 移る（組の中から Intro へ移ると、Loop、Outro へ進んだあとも条件が成り立ち続け、Intro へ戻る）。Intro と Loop からは、
            // VRSuya の AFK_Intro、AFK と同じく、Outro を経てからだけ出る。
            // 状態の遷移は先頭から評価されるので、パラメーターが変わったときに抜ける遷移より前に置く。
            var all = machine.states.Select(s => (s.state, (AnimatorStateMachine)null))
                .Concat(machine.stateMachines.SelectMany(m => m.stateMachine.states.Select(s => (s.state, m.stateMachine))));
            foreach (var (state, owner) in all)
            {
                if (locked.Contains(state)) continue;
                var added = entries.Where(e => e.State != state && (e.Owner == null || e.Owner != owner)).Select(e =>
                {
                    // Interruption Source を Source にし、遷移の途中で BaseParam が替わっても、遷移元の状態の遷移で次の行き先へ
                    // 移れるようにする（Any State の遷移が遷移の途中でも評価されるのに合わせる）。
                    var t = new AnimatorStateTransition { destinationState = e.State, duration = e.EnterDuration, hasFixedDuration = true, exitTime = 0, hasExitTime = false, interruptionSource = TransitionInterruptionSource.Source, hideFlags = HideFlags.HideInHierarchy };
                    // Outro からは、VRSuya の Animator Controller と同じく、Exit Time まで再生してから移る。立つ状態へは
                    // Outro から BlendOut AFK への長さで、別のモードの Intro へは Outro から次の AFK_Intro への長さで移る。
                    if (outros.TryGetValue(state, out var from))
                        (t.hasExitTime, t.exitTime, t.duration) = (HasOutroClip(from.activity), from.exitTime, e.Sequence ? timings.OutroToNextIntro(from.activity, e.Activity) : timings.BlendOut(from.activity));
                    t.AddCondition(AnimatorConditionMode.Equals, e.Value, ParameterName);
                    AssetDatabase.AddObjectToAsset(t, controller);
                    return t;
                }).ToArray();
                state.transitions = added.Concat(state.transitions).ToArray();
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
                var state = layerMachine.AddState(motion.name);
                var clip = Load(motion.clip);
                state.motion = clip;
                // ModelController は、次に別のクリップを出すまでこのレイヤーを戻さないので、クリップの最後の姿勢と、AvatarLookAt が
                // 視線を外した状態が、数秒残る。クリップが終わるところで、自分で Default に戻す。
                if (!clip.isLooping) Next(state, layerMachine.defaultState, true, Mathf.Max(0f, 1f - FadeLength / clip.length), FadeLength);
            }

            AddPropLayer(controller, sequences.Where(s => s.activity.HasProp).ToArray());
            AddFacialLayer(controller, sequences.Where(s => s.activity.HasFacial).ToArray());
            AddDozeLayer(controller, profile.doze);
            AddUpperBodyLayer(controller, profile.Sequences.Where(s => s.HasUpperBody).ToArray());

            Debug.Log($"[AnimatorBuilder] 立っている待機 {profile.Stand.clips.Length}、アクティビティ {string.Join("、", profile.Sequences.Select(a => a.id))}、身振り {profile.gestures.Length}（加算 {profile.gestures.Count(g => g.layer)}）");
            return controller;
        }

        // VRSuya の家具のクリップ（Sleeping の抱き枕。Item 69。Working の机、椅子、ノートパソコン。Item 64）を、ベースのレイヤーと
        // 同期するレイヤーで再生する。VRChat では
        // VRSuya の FX レイヤーがアバターの Animator のレイヤーとして評価されるのと同じく、家具をアバターの Animator で動かす。
        // 同期レイヤーは、ベースのレイヤーと同じ状態、時刻、遷移で動き、Intro、Loop、Outro の 3 状態のモーションだけを差し替える
        // （Unity の AnimatorControllerLayer.syncedLayerIndex と AnimatorController.SetStateEffectiveMotion）。
        // AvatarMask で家具の木の下のパスだけを有効にし、Humanoid の部位を全部外す。モーションの無い状態の Write Defaults が、
        // 下のレイヤーの姿勢と呼吸を既定の値に戻さないようにするためである。
        static void AddPropLayer(AnimatorController controller, (AnimatorState intro, AnimatorState loop, AnimatorState outro, AvatarProfile.Activity activity)[] sequences)
        {
            if (sequences.Length == 0) return;
            var roots = sequences.SelectMany(s => s.activity.props).Distinct().ToArray();
            var propClips = HideOtherProps(sequences.Select(s => (s.activity, PropClips(s.activity))).ToArray());
            var clips = propClips.SelectMany(c => new[] { c.intro, c.loop, c.outro }).ToArray();
            var paths = clips
                .SelectMany(c => AnimationUtility.GetCurveBindings(c).Concat(AnimationUtility.GetObjectReferenceCurveBindings(c)))
                .Select(b => b.path)
                .Where(p => roots.Any(root => p == root || p.StartsWith(root + "/")))
                .SelectMany(p => Enumerable.Range(1, p.Split('/').Length).Select(n => string.Join("/", p.Split('/').Take(n))))
                .Distinct()
                .OrderBy(p => p)
                .ToArray();
            var mask = new AvatarMask();
            for (var part = AvatarMaskBodyPart.Root; part < AvatarMaskBodyPart.LastBodyPart; part++) mask.SetHumanoidBodyPartActive(part, false);
            mask.transformCount = paths.Length;
            for (var i = 0; i < paths.Length; i++)
            {
                mask.SetTransformPath(i, paths[i]);
                mask.SetTransformActive(i, true);
            }
            AssetDatabase.DeleteAsset(PropMaskPath);
            AssetDatabase.CreateAsset(mask, PropMaskPath);

            var machine = new AnimatorStateMachine { name = PropLayerName, hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(machine, controller);
            controller.AddLayer(new AnimatorControllerLayer { name = PropLayerName, defaultWeight = 1f, syncedLayerIndex = 0, avatarMask = mask, stateMachine = machine });
            var layerIndex = controller.layers.Length - 1;
            for (var i = 0; i < sequences.Length; i++)
            {
                var s = sequences[i];
                SetSyncedMotions(controller, s.activity, s.intro, s.loop, s.outro, propClips[i].intro, propClips[i].loop, propClips[i].outro, layerIndex);
            }
            Debug.Log($"[AnimatorBuilder] 家具の同期レイヤー {PropLayerName}（レイヤー {layerIndex}）: マスクのパス {paths.Length} 個（{string.Join("、", paths)}）");
        }

        // 各アクティビティの家具のクリップに、ほかのアクティビティの家具を隠す m_IsActive の曲線を足す。Write Defaults に任せないのは、
        // 家具のアクティビティに入る遷移を snack（曲線は Sweets の 1 本だけ）への遷移で中断すると、中断した側の家具が既定の値（非表示）に
        // 戻らず、ゲーム機や本が残ったため（Item 88）。VRSuya の Drinking、Working、Sleeping のクリップも、互いの家具を隠す曲線を持つ。
        static (AnimationClip intro, AnimationClip loop, AnimationClip outro)[] HideOtherProps((AvatarProfile.Activity activity, (AnimationClip intro, AnimationClip loop, AnimationClip outro) clips)[] props)
        {
            static IEnumerable<string> Shown(AnimationClip clip) => AnimationUtility.GetCurveBindings(clip)
                .Where(b => b.type == typeof(GameObject) && b.propertyName == "m_IsActive").Select(b => b.path);
            var all = props.SelectMany(p => new[] { p.clips.intro, p.clips.loop, p.clips.outro }).SelectMany(Shown).Distinct().ToArray();
            return props.Select(p =>
            {
                AnimationClip Hide(AnimationClip clip)
                {
                    var own = Shown(clip).ToHashSet();
                    var others = all.Where(path => !own.Contains(path) && !p.activity.props.Any(root => path == root || path.StartsWith(root + "/"))).ToArray();
                    if (others.Length == 0) return clip;
                    var key = $"hide:{clip.GetInstanceID()}:{string.Join(",", others)}";
                    if (copies.TryGetValue(key, out var cached)) return cached;
                    var copy = UnityEngine.Object.Instantiate(clip);
                    copy.name = $"{clip.name}_HideOthers";
                    foreach (var path in others)
                        AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve(path, typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0f, clip.length, 0f));
                    var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
                    AssetDatabase.DeleteAsset(assetPath);
                    AssetDatabase.CreateAsset(copy, assetPath);
                    return copies[key] = copy;
                }
                return (Hide(p.clips.intro), Hide(p.clips.loop), Hide(p.clips.outro));
            }).ToArray();
        }

        // アクティビティの Intro、Loop、Outro で、同期レイヤーが再生する家具のクリップ。
        static (AnimationClip intro, AnimationClip loop, AnimationClip outro) PropClips(AvatarProfile.Activity activity)
        {
            if (activity.SplitsProp)
                return (SplitPropClip(activity, PropPhase.Intro), SplitPropClip(activity, PropPhase.Loop), SplitPropClip(activity, PropPhase.Outro));
            AnimationClip Object(string path)
            {
                var clip = Fitted(LoadObject(path), path == activity.introObject ? activity.introObjectFit : path == activity.outroObject ? activity.outroObjectFit : null);
                return Rebound(activity.objectRenames.Length > 0 ? RenameObject(clip, activity) : clip, activity);
            }
            var intro = Object(activity.introObject);
            var loop = Object(activity.loopObject);
            return (intro, activity.introScales ? WithIntroEnd(loop, intro) : loop, Object(activity.outroObject));
        }

        // Intro が動かした家具の大きさと位置を、Loop の間も保つ曲線を足した複製。VRSuya の Working の Loop のクリップには、机の大きさと位置の
        // 曲線が無く、Write Defaults がシーンに置いた値（introScales では大きさ 0、位置はプレハブの値）に戻すので、机が消え、差分で
        // ずらした位置も戻るため。
        static AnimationClip WithIntroEnd(AnimationClip loop, AnimationClip intro)
        {
            var copy = UnityEngine.Object.Instantiate(loop);
            copy.name = $"{loop.name}_IntroEnd";
            var existing = AnimationUtility.GetCurveBindings(loop).ToHashSet();
            foreach (var binding in AnimationUtility.GetCurveBindings(intro).Where(b => (b.propertyName.StartsWith("m_LocalScale.") || b.propertyName.StartsWith("m_LocalPosition.")) && !existing.Contains(b)))
                AnimationUtility.SetEditorCurve(copy, binding, AnimationCurve.Constant(0f, loop.length, AnimationUtility.GetEditorCurve(intro, binding).Evaluate(intro.length)));
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            return copy;
        }

        enum PropPhase { Intro, Loop, Outro }

        // ベースのレイヤーに置く、アクションのクリップ。家具を分割するアクティビティ（読書）は、Loop のクリップの Humanoid の曲線だけを
        // 残した複製にする（本の骨の曲線は、同期レイヤーが動かす）。
        static AnimationClip ActionClip(AvatarProfile.Activity activity, string path)
        {
            var clip = Fitted(Load(path), path == activity.intro ? activity.introFit : path == activity.loop ? activity.loopFit : path == activity.outro ? activity.outroFit : null);
            clip = WithFingers(clip, activity);
            if (!activity.SplitsProp) return clip;
            var key = "action:" + path;
            if (copies.TryGetValue(key, out var cached)) return cached;
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = clip.name;
            var removed = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => b.path != ""))
            {
                AnimationUtility.SetEditorCurve(copy, binding, null);
                removed++;
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.path != ""))
                AnimationUtility.SetObjectReferenceCurve(copy, binding, null);
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{clip.name}_Action.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            Debug.Log($"[AnimatorBuilder] {clip.name}: パスのある曲線 {removed} 本を外し、Humanoid の曲線だけの複製を作った（残り {AnimationUtility.GetCurveBindings(copy).Length} 本、Humanoid {copy.isHumanMotion}）");
            return copies[key] = copy;
        }

        // Loop のクリップの Humanoid でない曲線（パスが空でない曲線。本の骨）を、splitProp のノードの下へ付け替えた複製。
        // 家具のノードは、Intro の始まりで表示し、Outro の終わりで隠す（m_IsActive の曲線。Outro のクリップはループしない）。
        // 付け替えるのは、アバターの骨の木（Armature）の名前と衝突させないため。
        static AnimationClip SplitPropClip(AvatarProfile.Activity activity, PropPhase phase)
        {
            var key = $"prop:{activity.loop}:{phase}";
            if (copies.TryGetValue(key, out var cached)) return cached;
            var clip = Load(activity.loop);
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = $"{clip.name}_Prop{phase}";
            var moved = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var curve = AnimationUtility.GetEditorCurve(copy, binding);
                AnimationUtility.SetEditorCurve(copy, binding, null);
                if (binding.path == "") continue;
                AnimationUtility.SetEditorCurve(copy, new EditorCurveBinding { path = SplitPath(activity, binding.path), type = binding.type, propertyName = binding.propertyName }, curve);
                moved++;
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var curve = AnimationUtility.GetObjectReferenceCurve(copy, binding);
                AnimationUtility.SetObjectReferenceCurve(copy, binding, null);
                if (binding.path == "") continue;
                AnimationUtility.SetObjectReferenceCurve(copy, new EditorCurveBinding { path = SplitPath(activity, binding.path), type = binding.type, propertyName = binding.propertyName }, curve);
            }
            // 表示の曲線。階段（Constant）で、Outro は、Outro から出る遷移（Exit Time のあとの遷移の長さ）が終わる時刻に 0 にする。
            // 最後のキーは、クリップの長さを保つ（同期レイヤーは、ベースのレイヤーと同じ正規化した時刻で再生する）。
            var turns = phase == PropPhase.Outro && HasOutroClip(activity);
            var length = turns ? Load(activity.outro).length : clip.length;
            var step = float.PositiveInfinity;
            // キッチンの動作は、窓拭きのほかは Outro のクリップが無いので、Loop から Outro への遷移の長さも足し、立つ姿勢に戻ってから隠す。使っていない間は
            // 部屋の中に置くので、途中で隠すと、道具が手から壁ぎわへ一瞬で移る。寝室の動作は、小物を部屋に置かないので、足さない。
            var settle = activity.room.name != "" && !turns ? activity.transitions.loopToOutro : 0f;
            var hideAt = Mathf.Clamp(activity.transitions.outroExitTime * length + settle + timings.BlendOut(activity), 0.01f, length);
            var active = phase == PropPhase.Outro
                ? new AnimationCurve(new Keyframe(0f, 1f, step, step), new Keyframe(hideAt, 0f, step, step), new Keyframe(length, 0f, step, step))
                : new AnimationCurve(new Keyframe(0f, 1f, step, step), new Keyframe(length, 1f, step, step));
            AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve(activity.splitProp, typeof(GameObject), "m_IsActive"), active);
            var settings = AnimationUtility.GetAnimationClipSettings(copy);
            settings.startTime = 0f;
            settings.stopTime = length;
            settings.loopTime = phase != PropPhase.Outro;
            AnimationUtility.SetAnimationClipSettings(copy, settings);
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            Debug.Log($"[AnimatorBuilder] {clip.name} の曲線 {moved} 本を {activity.splitProp} の下へ付け替えた複製（{phase}）を作った");
            return copies[key] = copy;
        }

        // splitProp のノードそのものの曲線（TwoHandProp が読むずれ）は、付け替えない。
        static string SplitPath(AvatarProfile.Activity activity, string path) =>
            path == activity.splitProp ? path : activity.splitProp + "/" + (string.IsNullOrEmpty(activity.splitRoot) ? "" : activity.splitRoot + "/") + path;

        // 家具のクリップから、objectRenames の from のノードの m_IsActive の曲線だけを、to のノードの曲線にした複製を作る。
        static AnimationClip RenameObject(AnimationClip clip, AvatarProfile.Activity activity)
        {
            var key = $"rename:{AssetDatabase.GetAssetPath(clip)}:{activity.id}";
            if (copies.TryGetValue(key, out var cached)) return cached;
            var copy = new AnimationClip { name = $"{clip.name}_{activity.id}", frameRate = clip.frameRate };
            foreach (var rename in activity.objectRenames)
            {
                var from = EditorCurveBinding.FloatCurve(rename.from, typeof(GameObject), "m_IsActive");
                var curve = AnimationUtility.GetEditorCurve(clip, from)
                    ?? throw new InvalidOperationException($"家具のクリップ {clip.name} に {rename.from} の m_IsActive の曲線が無い");
                AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve(rename.to, typeof(GameObject), "m_IsActive"), curve);
            }
            // 長さは元のクリップに合わせる（同期レイヤーは、ベースのレイヤーと同じ正規化した時刻で再生する）。
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.startTime = 0f;
            settings.stopTime = clip.length;
            AnimationUtility.SetAnimationClipSettings(copy, settings);
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            Debug.Log($"[AnimatorBuilder] {clip.name} の {string.Join("、", activity.objectRenames.Select(r => $"{r.from} → {r.to}"))} の m_IsActive の曲線だけの複製を作った");
            return copies[key] = copy;
        }

        // Build のたびに作る複製のキャッシュ（同じクリップから作る複製を、アクティビティごとに作り直すと、前の複製が壊れる）。
        static readonly Dictionary<string, AnimationClip> copies = new();

        const string FacialLayerName = AnimatorBuilderNames.FacialLayerName;
        const string DozeLayerName = AnimatorBuilderNames.DozeLayerName;
        const string FacialMaskPath = SceneBuilder.GeneratedDirectory + "/Facial.mask";
        // VRSuya の表情のクリップが動かす BlendShape を持つメッシュのノード（アバターのルートの直下）。
        const string FacialMesh = "Body";
        // ChatdollKit の自動のまばたきを残すため、表情のクリップから外す BlendShape（MMD の「まばたき」と「まばたき2」）。
        static readonly string[] BlinkShapes = { "まばたき", "まばたき2" };

        // VRSuya の表情のクリップ（Phone_*_Facial。Body の MMD の BlendShape の曲線）を、ベースのレイヤーと同期するレイヤーで
        // 再生する（家具の同期レイヤーと同じ。VRChat では FX レイヤーが、アバターの Animator のレイヤーとして評価される）。
        // 表情のクリップから、まばたきの曲線を外し、IMERIS 用の BlendShape の名前の置き換えを当てた複製を使う（README の
        // 「待機中は、呼吸、まばたき、視線の動きを続ける」を守る）。マスクは、Humanoid の部位を全部外し、Body だけを有効にする。
        static void AddFacialLayer(AnimatorController controller, (AnimatorState intro, AnimatorState loop, AnimatorState outro, AvatarProfile.Activity activity)[] sequences)
        {
            if (sequences.Length == 0) return;
            var mask = BodyMask(FacialMaskPath);
            var machine = new AnimatorStateMachine { name = FacialLayerName, hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(machine, controller);
            controller.AddLayer(new AnimatorControllerLayer { name = FacialLayerName, defaultWeight = 1f, syncedLayerIndex = 0, avatarMask = mask, stateMachine = machine });
            var layerIndex = controller.layers.Length - 1;
            foreach (var s in sequences)
            {
                SetSyncedMotions(controller, s.activity, s.intro, s.loop, s.outro,
                    FacialCopy(LoadObject(s.activity.IntroFacial), s.activity), FacialCopy(LoadObject(s.activity.loopFacial), s.activity), FacialCopy(LoadObject(s.activity.OutroFacial), s.activity), layerIndex);
            }
            Debug.Log($"[AnimatorBuilder] 表情の同期レイヤー {FacialLayerName}（レイヤー {layerIndex}）: {string.Join("、", sequences.Select(s => s.activity.id))}");
        }

        static AvatarMask BodyMask(string path)
        {
            var mask = new AvatarMask();
            for (var part = AvatarMaskBodyPart.Root; part < AvatarMaskBodyPart.LastBodyPart; part++) mask.SetHumanoidBodyPartActive(part, false);
            mask.transformCount = 1;
            mask.SetTransformPath(0, FacialMesh);
            mask.SetTransformActive(0, true);
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(mask, path);
            return mask;
        }

        // 表情のクリップから、まばたきの BlendShape の曲線を外し、名前を置き換えた複製を作る。
        static AnimationClip FacialCopy(AnimationClip clip, AvatarProfile.Activity activity)
        {
            // 読書の 6 つのアクティビティは同じクリップを使うので、複製を 1 つだけ作る。
            var key = $"facial:{AssetDatabase.GetAssetPath(clip)}:{string.Join(",", activity.facialRenames.Select(r => r.before + ">" + r.after))}";
            if (copies.TryGetValue(key, out var cached)) return cached;
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = clip.name;
            var removed = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => b.path == FacialMesh && b.propertyName.StartsWith("blendShape.")))
            {
                var shape = binding.propertyName.Substring("blendShape.".Length);
                var rename = activity.facialRenames.FirstOrDefault(r => r.before == shape);
                var blink = BlinkShapes.Contains(shape);
                if (!blink && rename == null) continue;
                var curve = AnimationUtility.GetEditorCurve(copy, binding);
                AnimationUtility.SetEditorCurve(copy, binding, null);
                if (blink) removed++;
                else AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve(binding.path, binding.type, "blendShape." + rename.after), curve);
            }
            var path = $"{SceneBuilder.GeneratedDirectory}/{clip.name}_Facial.anim";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(copy, path);
            Debug.Log($"[AnimatorBuilder] {clip.name}: まばたきの曲線 {removed} 本を外し、名前を {activity.facialRenames.Length} 件置き換えた複製を作った");
            return copies[key] = copy;
        }

        // うとうと（すやすや〜アニメーション〜）の BlendShape だけを動かすレイヤー。Facial のレイヤーより上に置き、うとうとの間は
        // Phone_Loop_Facial の目の曲線より、このレイヤーの値を優先する。状態は Write Defaults を切り、うとうとしていない間は
        // 何も書かない。AvatarDoze が、状態の名前で CrossFade する。クリップは、パス Body 以外の曲線（パス Face の英語名の
        // BlendShape と、Selestia と Rindo の頭のパーティクル）を外した複製を使う。
        static void AddDozeLayer(AnimatorController controller, AvatarProfile.Doze doze)
        {
            if (!doze.Has) return;
            var mask = BodyMask(SceneBuilder.GeneratedDirectory + "/Doze.mask");
            var machine = new AnimatorStateMachine { name = DozeLayerName, hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(machine, controller);
            var empty = machine.AddState("Empty");
            empty.writeDefaultValues = false;
            machine.defaultState = empty;
            controller.AddLayer(new AnimatorControllerLayer { name = DozeLayerName, defaultWeight = 0f, avatarMask = mask, stateMachine = machine });
            foreach (var (name, source) in new[] { (AnimatorBuilderNames.DozeLight, doze.sleeping50), (AnimatorBuilderNames.DozeDeep, doze.sleeping100), (AnimatorBuilderNames.WakeLight, doze.wakeUp50), (AnimatorBuilderNames.WakeDeep, doze.wakeUp100) })
            {
                var state = machine.AddState(name);
                state.writeDefaultValues = false;
                state.motion = BodyOnlyCopy(LoadObject(source));
            }
            Debug.Log($"[AnimatorBuilder] うとうとのレイヤー {DozeLayerName}（レイヤー {controller.layers.Length - 1}）");
        }

        // 上半身のレイヤー。脚と腰は、ベースのレイヤーの Loop のクリップ（座る）のままで、背骨、首、頭、両腕、指と、顔のメッシュの BlendShape を
        // お菓子の種類ごとのクリップ（snack.kinds の upperBody）にする。VRSuya の Drinking の体のクリップは、立って歩き、頭を垂らしてふらつく（Item 88）ので、snack では使わない。
        // 腕だけのレイヤーにしないのは、人は、かじるときに頭と背骨を食べ物へ近づけるため（腕だけを動かすと、止まった顔に手が当たる）。
        // 重みは AvatarActivity が決める。Write Defaults は切り、重みが 0 の間は何も書かない。
        static void AddUpperBodyLayer(AnimatorController controller, AvatarProfile.Activity[] activities)
        {
            if (activities.Length == 0) return;
            if (activities.Length > 1) throw new InvalidOperationException("upperBody のレイヤーは、1 つのアクティビティだけに対応する");
            const string Name = AnimatorBuilderNames.UpperBodyLayerName;
            controller.AddParameter(AnimatorBuilderNames.BiteParameter, AnimatorControllerParameterType.Float);
            controller.AddParameter(AnimatorBuilderNames.EyesClosedParameter, AnimatorControllerParameterType.Float);
            controller.AddParameter(AnimatorBuilderNames.SnackKindParameter, AnimatorControllerParameterType.Float);
            var mask = BodyMask($"{SceneBuilder.GeneratedDirectory}/{Name.Replace(' ', '_')}.mask");
            foreach (var part in new[] { AvatarMaskBodyPart.Body, AvatarMaskBodyPart.Head, AvatarMaskBodyPart.LeftArm, AvatarMaskBodyPart.RightArm, AvatarMaskBodyPart.LeftFingers, AvatarMaskBodyPart.RightFingers })
                mask.SetHumanoidBodyPartActive(part, true);
            EditorUtility.SetDirty(mask);
            var machine = new AnimatorStateMachine { name = Name, hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(machine, controller);
            var state = machine.AddState(Name);
            state.writeDefaultValues = false;
            var tree = new BlendTree { name = Name, hideFlags = HideFlags.HideInHierarchy, blendType = BlendTreeType.Simple1D, blendParameter = AnimatorBuilderNames.SnackKindParameter, useAutomaticThresholds = false };
            AssetDatabase.AddObjectToAsset(tree, controller);
            var kinds = activities[0].snack.kinds;
            for (var i = 0; i < kinds.Length; i++) tree.AddChild(Load(kinds[i].upperBody), i);
            state.motion = tree;
            machine.defaultState = state;
            controller.AddLayer(new AnimatorControllerLayer { name = Name, defaultWeight = 0f, avatarMask = mask, stateMachine = machine });
            Debug.Log($"[AnimatorBuilder] 上半身のレイヤー {Name}（レイヤー {controller.layers.Length - 1}）: {string.Join("、", kinds.Select(k => k.name))}");
        }

        static AnimationClip BodyOnlyCopy(AnimationClip clip)
        {
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = clip.name;
            var removed = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => b.path != FacialMesh))
            {
                AnimationUtility.SetEditorCurve(copy, binding, null);
                removed++;
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.path != FacialMesh))
                AnimationUtility.SetObjectReferenceCurve(copy, binding, null);
            var path = $"{SceneBuilder.GeneratedDirectory}/{clip.name}_Body.anim";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(copy, path);
            Debug.Log($"[AnimatorBuilder] {clip.name}: パス Body 以外の曲線 {removed} 本を外した複製を作った（残り {AnimationUtility.GetCurveBindings(copy).Length} 本）");
            return copy;
        }

        // VRChat の Parent Constraint（このプロジェクトに無い）を動かす曲線（IsActive と m_Enabled）を、AvatarBootstrap が同じノードに
        // 付ける Unity の ParentConstraint の m_Active と m_Enabled に結び付け直した複製を、Generated に作る（設計 7a48b45f の 6）。
        // キーの時刻と値は変えない。素材リポジトリのクリップは変えない。結び付け直す曲線が無ければ、元のクリップを返す。
        static AnimationClip Rebound(AnimationClip clip, AvatarProfile.Activity activity)
        {
            var paths = activity.constraints.Select(c => c.path).ToHashSet();
            var targets = AnimationUtility.GetCurveBindings(clip)
                .Where(b => paths.Contains(b.path) && b.type != typeof(Transform) && b.type != typeof(GameObject) && (b.propertyName == "IsActive" || b.propertyName == "m_Enabled"))
                .ToArray();
            if (targets.Length == 0) return clip;
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = clip.name;
            foreach (var binding in targets)
            {
                var curve = AnimationUtility.GetEditorCurve(copy, binding);
                AnimationUtility.SetEditorCurve(copy, binding, null);
                var to = EditorCurveBinding.FloatCurve(binding.path, typeof(UnityEngine.Animations.ParentConstraint), binding.propertyName == "IsActive" ? "m_Active" : "m_Enabled");
                AnimationUtility.SetEditorCurve(copy, to, curve);
            }
            var path = $"{SceneBuilder.GeneratedDirectory}/{clip.name}_Rebound.anim";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(copy, path);
            Debug.Log($"[AnimatorBuilder] {clip.name} の曲線 {targets.Length} 本（{string.Join("、", targets.Select(b => $"{b.path} {b.type.Name}.{b.propertyName}"))}）を ParentConstraint に結び付け直した");
            return copy;
        }

        // 家具のクリップは Humanoid ではない（Transform と GameObject の m_IsActive の曲線）ので、Load の Humanoid の検査を当てない。
        public static AnimationClip LoadObject(string path)
        {
            return AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>()
                .FirstOrDefault(c => !c.name.StartsWith("__preview__"))
                ?? throw new InvalidOperationException($"家具のクリップ {path} を読めない（assets.txt と素材リポジトリの booth/）");
        }

        // AvatarProfile.Motions の順に、クリップの長さとループかどうか（実行時の AvatarGestures が使う）。
        public static (float[] lengths, bool[] loops) Measure(AvatarProfile profile)
        {
            var motions = profile.Motions();
            return (motions.Select(m => Load(m.clip).length).ToArray(), motions.Select(m => Load(m.clip).isLooping).ToArray());
        }

        // アクティビティごとに、AvatarGestures が、Outro が終わるまでの秒を求めるための値（Item 88）。Build が決めた遷移の長さを使う
        // ので、Build のあとに呼ぶ。tag を持つアクティビティ（research の work）へ、Outro から直接移る遷移の長さも添える。
        public static AvatarGestures.SequenceTiming[] MeasureSequences(AvatarProfile profile)
        {
            // timings の辞書は、Build が使った AvatarProfile.Activity の実体をキーにする。Parse し直した実体では引けないので、id で探す。
            AvatarProfile.Activity Original(AvatarProfile.Activity a) => timings.BlendOuts.Keys.First(k => k.id == a.id);
            var tagged = profile.Sequences.FirstOrDefault(a => !string.IsNullOrEmpty(a.tag));
            return profile.Sequences.Select(a =>
            {
                var original = Original(a);
                var intro = string.IsNullOrEmpty(a.intro) ? 0f : Load(a.intro).length;
                var outro = HasOutroClip(a) ? Load(a.outro).length : 0f;
                return new AvatarGestures.SequenceTiming
                {
                    id = a.id,
                    introLength = intro,
                    introExit = intro * a.transitions.introExitTime,
                    loopToOutro = a.transitions.loopToOutro,
                    outroLength = outro,
                    outroExit = outro * a.transitions.outroExitTime,
                    blendOut = timings.BlendOut(original),
                    toTag = tagged != null && tagged.id != a.id ? timings.OutroToNextIntro(original, Original(tagged)) : timings.BlendOut(original),
                };
            }).ToArray();
        }

        // ベースのレイヤーの、Intro、Loop、Outro の状態のクリップ（読書の Humanoid だけの複製を含む）。立っている範囲を数えるとき、
        // アクティビティのクリップを外すのに使う（SceneBuilder.MeasureAvatar）。
        public static AnimationClip[] ActivityClips(RuntimeAnimatorController runtime)
        {
            var controller = (AnimatorController)runtime;
            return controller.layers[0].stateMachine.stateMachines
                .SelectMany(m => m.stateMachine.states)
                .Select(s => s.state.motion as AnimationClip)
                .Where(c => c != null)
                .ToArray();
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

        // 遷移の長さを、姿勢の差から決める（Item 87）。
        //   長さ = max(IMERIS.json の値, 姿勢の差 / 上限の速さ)
        // IMERIS.json の値は、VRSuya_AFK_ActionLayer.controller の値で、VRChat の立ち姿（腕を下ろした姿勢）から Intro に入る前提である。
        // このアプリの待機（Anime Girl Idle Animations の 3 本）は腕の姿勢が違うので、その値では、Intro の最初の姿勢との差を短い時間で
        // 混ぜていた。姿勢の差は、Humanoid の muscle の曲線の、最初と最後のキーの値の差の最大にする。上限の速さは、待機の選び直し
        // （FadeLength）で使われる、待機のクリップ同士の差の最大を、FadeLength で割った値である。この速さの動きは、オーナーから
        // 報告が無い。対象は enter、outroBlendOut、outroToNextIntro だけで、introToLoop と loopToOutro は、VRSuya が同じクリップの
        // 続きとして作った値なので変えない。
        // 遷移元は、立つ待機のクリップと、ベースのレイヤーの身振りの最初のキー。どの待機から入るかはビルド時に決まらないので、最大を取る。
        sealed class Timings
        {
            public Dictionary<AvatarProfile.Activity, float> Enters = new();
            public Dictionary<AvatarProfile.Activity, float> BlendOuts = new();
            public Func<AvatarProfile.Activity, AvatarProfile.Activity, float> NextIntro;
            public float Enter(AvatarProfile.Activity a) => Enters.TryGetValue(a, out var v) ? v : a.transitions.enter;
            public float BlendOut(AvatarProfile.Activity a) => BlendOuts.TryGetValue(a, out var v) ? v : a.transitions.outroBlendOut;
            public float OutroToNextIntro(AvatarProfile.Activity from, AvatarProfile.Activity to) => NextIntro(from, to);
        }

        static Timings DecideTimings(AvatarProfile profile)
        {
            var result = new Timings();
            var standing = profile.Stand.clips.Concat(profile.gestures.Where(g => !g.layer)).Select(m => (name: m.name, pose: Muscles(Fitted(Load(m.clip), m.fit), false))).ToArray();
            var idles = profile.Stand.clips.Select(m => Muscles(Fitted(Load(m.clip), m.fit), false)).ToArray();
            var standDifference = idles.SelectMany((a, i) => idles.Skip(i + 1).Select(b => Difference(a, b))).DefaultIfEmpty(0f).Max();
            var speed = standDifference / FadeLength;
            Debug.Log($"[AnimatorBuilder] 遷移の長さの上限の速さ: 待機のクリップ同士の差の最大 {standDifference:F3} を {FadeLength} 秒で混ぜる = {speed:F3}/秒");
            // ルートの動きの上限の速さ。stand との間の遷移のうち、オーナーから報告の無いものの速さにした（Item 87 の設計書 7.1 節）。
            // 位置（lift、x、z）は stand → sleep の Intro（lift 0.46 m を enter 0.5 秒）、向きは stand → work の Intro（45 度を 0.5 秒）。
            const float RootSpeed = 0.92f;
            const float YawSpeed = 90f;
            float Decide(string label, float original, float difference, (Vector3 position, float yaw) from, (Vector3 position, float yaw) to)
            {
                var terms = new[]
                {
                    ("IMERIS.json", original),
                    ("姿勢の差", speed > 0f ? difference / speed : 0f),
                    ("ルートの位置の差", (to.position - from.position).magnitude / RootSpeed),
                    ("ルートの向きの差", Mathf.Abs(Mathf.DeltaAngle(from.yaw, to.yaw)) / YawSpeed),
                };
                var (name, decided) = terms.Aggregate((a, b) => b.Item2 > a.Item2 ? b : a);
                Debug.Log($"[AnimatorBuilder] 遷移の長さ {label}: {decided:F3} 秒（決めた項: {name}。IMERIS.json {original:F3} 秒、姿勢の差 {difference:F3}、"
                    + $"ルートの位置の差 {(to.position - from.position).magnitude:F3} m、向きの差 {Mathf.Abs(Mathf.DeltaAngle(from.yaw, to.yaw)):F1} 度）");
                return decided;
            }
            // アクティビティの、Loop の間のルートの姿勢（立っていた姿勢からの差。位置は x、lift、z）。座るアクティビティは SeatPoint の向きにする
            // （SceneBuilder.AddSeatPoint。位置は立っていた位置に重ねる）。
            (Vector3 position, float yaw) RootPose(AvatarProfile.Activity activity) =>
                activity == null ? (Vector3.zero, 0f)
                : activity.seated ? (Vector3.zero, 90f - SceneBuilder.SeatTurnTowardViewer)
                : activity.placement == null ? (Vector3.zero, 0f)
                : (new Vector3(activity.placement.x, activity.placement.lift, activity.placement.z), activity.placement.yaw);
            var introFirst = new Dictionary<AvatarProfile.Activity, Dictionary<string, float>>();
            var outroLast = new Dictionary<AvatarProfile.Activity, Dictionary<string, float>>();
            foreach (var activity in profile.Sequences)
            {
                introFirst[activity] = Muscles(ActionClip(activity, activity.IntroClip), false);
                outroLast[activity] = Muscles(ActionClip(activity, activity.OutroClip), true);
            }
            foreach (var activity in profile.Sequences)
            {
                var enter = standing.Max(s => Difference(s.pose, introFirst[activity]));
                result.Enters[activity] = Decide($"待機・身振り → {activity.id} の Intro（enter）", activity.transitions.enter, enter, RootPose(null), RootPose(activity));
                var blendOut = standing.Max(s => Difference(outroLast[activity], s.pose));
                result.BlendOuts[activity] = Decide($"{activity.id} の Outro → 待機・身振り（outroBlendOut）", activity.transitions.outroBlendOut, blendOut, RootPose(activity), RootPose(null));
            }
            var nextIntros = new Dictionary<(AvatarProfile.Activity, AvatarProfile.Activity), float>();
            foreach (var from in profile.Sequences)
                foreach (var to in profile.Sequences.Where(a => a != from))
                    nextIntros[(from, to)] = Decide($"{from.id} の Outro → {to.id} の Intro（outroToNextIntro）", from.transitions.outroToNextIntro, Difference(outroLast[from], introFirst[to]), RootPose(from), RootPose(to));
            result.NextIntro = (from, to) => nextIntros[(from, to)];
            return result;
        }

        // Humanoid の muscle の曲線の、最初（または最後）のキーの値。Root の位置と向き（RootT、RootQ）、MotionT、MotionQ、IK の曲線は
        // muscle ではないので除く。
        static Dictionary<string, float> Muscles(AnimationClip clip, bool last)
        {
            var values = new Dictionary<string, float>();
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(Animator) && b.path == ""))
            {
                var name = binding.propertyName;
                if (name.StartsWith("RootT") || name.StartsWith("RootQ") || name.StartsWith("MotionT") || name.StartsWith("MotionQ") || name.Contains(" IK ")) continue;
                var keys = AnimationUtility.GetEditorCurve(clip, binding).keys;
                if (keys.Length > 0) values[name] = last ? keys[keys.Length - 1].value : keys[0].value;
            }
            return values;
        }

        // 両方の姿勢にある muscle の差の最大。
        static float Difference(Dictionary<string, float> a, Dictionary<string, float> b)
        {
            var max = 0f;
            foreach (var (name, value) in a)
                if (b.TryGetValue(name, out var other)) max = Mathf.Max(max, Mathf.Abs(value - other));
            return max;
        }

        // 行き先。Owner は、Intro、Loop、Outro の組のサブステートマシン（組の中からは移らない）。Sequence は、行き先が
        // アクティビティの Intro か。
        sealed class Entry
        {
            public readonly AnimatorState State;
            public readonly int Value;
            public readonly float EnterDuration;
            public readonly AnimatorStateMachine Owner;
            public readonly bool Sequence;
            // 行き先がアクティビティの Intro のとき、そのアクティビティ。
            public readonly AvatarProfile.Activity Activity;

            public Entry(AnimatorState state, int value, float enterDuration, AnimatorStateMachine owner, bool sequence, AvatarProfile.Activity activity)
            {
                (State, Value, EnterDuration, Owner, Sequence, Activity) = (state, value, enterDuration, owner, sequence, activity);
            }
        }

        // phone の Intro を 2 つの状態に分けたときの、2 つ目の状態。
        sealed class Skip
        {
            public AnimatorState IntroB;
        }

        static readonly Dictionary<AvatarProfile.Activity, Skip> skips = new();

        // Intro、Loop、Outro を順に再生する。3 つをサブステートマシンにまとめる。VRSuya の AFK が切れたときと同じく、パラメーターが
        // 変わったら Outro へ移り、Outro を Exit Time まで再生してから抜ける（行き先への遷移は Build が Exit Time 付きで置く）。
        // HasSkip のアクティビティ（phone）は、Intro を 2 つの状態に分け、間の区間を、前の状態の最後の姿勢から後の状態の
        // 最初の姿勢への遷移（Fixed Duration は、飛ばす区間のクリップの時間）で置き換える（Item 87）。足が床より下に入る区間を
        // クリップのとおりに再生すると、AvatarGrounding が Hips を持ち上げて、世界の座標で Hips が 0.5 m 近く跳ねる。
        // Intro から出る遷移は、2 つ目の状態に置く（Exit Time は区間に合わせて換算する）。
        // Outro は分けない。分けると、遷移の間に Hips が 0.263 → 0.457 → 0.353 m と動き、HipsLift が 0.136 m になった。
        static (AnimatorStateMachine sub, AnimatorState intro, AnimatorState loop, AnimatorState outro) AddSequence(AnimatorStateMachine machine, AnimatorState idle, AvatarProfile.Activity activity, int value)
        {
            var timing = activity.transitions;
            var sub = machine.AddStateMachine(activity.id + "_sequence");
            var intro = sub.AddState(activity.IntroState);
            var loop = sub.AddState(activity.LoopState);
            var outro = sub.AddState(activity.OutroState);
            var introClip = ActionClip(activity, activity.IntroClip);
            var introFrom = intro;
            var introExitTime = timing.introExitTime;
            var grounded = !string.IsNullOrEmpty(activity.groundBone);
            if (grounded && !activity.HasSkip) throw new InvalidOperationException($"{activity.id} は groundBone があるので、introSkip が要る");
            if (activity.HasSkip)
            {
                var (i0, i1) = (activity.introSkip[0], activity.introSkip[1]);
                var introB = sub.AddState(activity.IntroBState);
                // PropDrop（PropGrounding がルートを下げる量）は、状態ごとに一定の値にする。Animator が遷移の間に混ぜるので、
                // 姿勢と同じ割合で変わる。
                intro.motion = Segment(introClip, 0f, i0, grounded ? 0f : null, 0f);
                introB.motion = Segment(introClip, i1, 1f, grounded ? activity.loopDrop : null, 0f);
                Next(intro, introB, true, 1f, (i1 - i0) * introClip.length);
                introFrom = introB;
                introExitTime = Mathf.Clamp01((introExitTime - i1) / (1f - i1));
                skips[activity] = new Skip { IntroB = introB };
            }
            else intro.motion = introClip;
            var outroClip = ActionClip(activity, activity.OutroClip);
            // Outro は PropHips を 1 にして、クリップの Hips の高さで下げる量を決める（PropGrounding）。
            outro.motion = grounded ? Segment(outroClip, 0f, 1f, activity.loopDrop, 1f, true) : outroClip;
            loop.motion = grounded ? Segment(ActionClip(activity, activity.loop), 0f, 1f, activity.loopDrop, 0f, loop: true) : ActionClip(activity, activity.loop);
            if (activity.lying)
            {
                intro.motion = WithBedRise(activity, (AnimationClip)intro.motion, BedRisePhase.Intro);
                outro.motion = WithBedRise(activity, (AnimationClip)outro.motion, BedRisePhase.Outro);
                loop.motion = WithBedRise(activity, (AnimationClip)loop.motion, BedRisePhase.Loop);
            }
            // 複製が、元の Loop のクリップと違う loopTime になると、Loop が 1 周で止まる（phone。9b0029f から）。同じ取り違えを止める。
            var loopSource = ActionClip(activity, activity.loop);
            if (((AnimationClip)loop.motion).isLooping != loopSource.isLooping)
                throw new InvalidOperationException($"{activity.id} の Loop のクリップ {loop.motion.name} の loopTime が、元のクリップ {loopSource.name} と違う");
            sub.defaultState = intro;
            // VRSuya の AFK_Intro の遷移の順（Outro が先）。AFK が切れたら Exit Time で Outro へ、切れていなければ Loop へ移る。
            // Intro のクリップが無いアクティビティ（読書、寝落ちゲーム。Loop のクリップを Intro にも置く）は、Intro の間も Loop と
            // 同じく、すぐ Outro へ移る。Exit Time まで待つと、Intro の長さ（寝落ちゲームは 18 秒）の間、話しかけられても座ったままだった
            // （Item 87 のレビュー）。VRSuya のクリップのような短い Intro は、導入の動きを最後まで見せるので、待つ。
            Next(introFrom, outro, !string.IsNullOrEmpty(activity.intro), string.IsNullOrEmpty(activity.intro) ? 0f : introExitTime, timing.loopToOutro).AddCondition(AnimatorConditionMode.NotEqual, value, ParameterName);
            Next(introFrom, loop, true, introExitTime, timing.introToLoop);
            Next(loop, outro, false, 0f, timing.loopToOutro).AddCondition(AnimatorConditionMode.NotEqual, value, ParameterName);
            // 行き先のどれにも当たらない値（ModelController が設定しない値）のときに、立つ状態へ戻る。
            // Outro のクリップが無いアクティビティ（game と読書。Loop のクリップを Outro にも置く）は、Exit Time を使わず、Outro に入るとすぐ
            // 混ぜ始める。Exit Time が 0 のままだと、Loop のクリップの終わり（game は約 19 秒）まで待ち、小物が消えたあとも、
            // 物を持つ手の形のまま座り続けた（Item 88）。
            Next(outro, idle, HasOutroClip(activity), timing.outroExitTime, timings.BlendOut(activity));
            return (sub, intro, loop, outro);
        }

        // 同期レイヤー（家具、表情）の、Intro、Loop、Outro の状態のモーション。Intro を 2 つに分けた状態は、ベースのレイヤーと
        // 同じ区間のクリップを当てる（同期レイヤーは、ベースのレイヤーと同じ正規化した時刻で再生する）。
        static void SetSyncedMotions(AnimatorController controller, AvatarProfile.Activity activity, AnimatorState intro, AnimatorState loop, AnimatorState outro,
            AnimationClip introClip, AnimationClip loopClip, AnimationClip outroClip, int layerIndex)
        {
            if (skips.TryGetValue(activity, out var skip))
            {
                var (i0, i1) = (activity.introSkip[0], activity.introSkip[1]);
                controller.SetStateEffectiveMotion(intro, Segment(introClip, 0f, i0, null, null), layerIndex);
                controller.SetStateEffectiveMotion(skip.IntroB, Segment(introClip, i1, 1f, null, null), layerIndex);
            }
            else controller.SetStateEffectiveMotion(intro, introClip, layerIndex);
            controller.SetStateEffectiveMotion(loop, loopClip, layerIndex);
            controller.SetStateEffectiveMotion(outro, outroClip, layerIndex);
        }

        // クリップの正規化した時刻 [from, to] の区間の複製。各曲線から、区間の中のキーを取り、区間の端の値をキーとして足し、
        // 時刻を区間の始まりからの秒にずらす。drop と bone があれば、PropGrounding がルートを下げる量（PropDrop。Animator の float の
        // パラメーター）を、区間の間ずっとその値にする曲線を足す。
        static AnimationClip Segment(AnimationClip clip, float from, float to, float? drop, float? bone, bool fadeDrop = false, bool loop = false)
        {
            var key = $"segment:{clip.GetInstanceID()}:{from}:{to}:{drop}:{bone}:{fadeDrop}:{loop}";
            if (copies.TryGetValue(key, out var cached)) return cached;
            var (t0, t1) = (from * clip.length, to * clip.length);
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = $"{clip.name}_{from:0.000}-{to:0.000}{(drop.HasValue ? "_PropDrop" : "")}";
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                AnimationUtility.SetEditorCurve(copy, binding, CutCurve(AnimationUtility.GetEditorCurve(clip, binding), t0, t1));
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                var head = keys.Where(k => k.time <= t0).DefaultIfEmpty(keys[0]).Last();
                var cut = new List<ObjectReferenceKeyframe> { new ObjectReferenceKeyframe { time = 0f, value = head.value } };
                cut.AddRange(keys.Where(k => k.time > t0 && k.time <= t1).Select(k => new ObjectReferenceKeyframe { time = k.time - t0, value = k.value }));
                AnimationUtility.SetObjectReferenceCurve(copy, binding, cut.ToArray());
            }
            if (drop.HasValue)
                AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve("", typeof(Animator), AnimatorBuilderNames.PropDropParameter),
                    fadeDrop ? FadeOut(drop.Value, t1 - t0) : AnimationCurve.Constant(0f, t1 - t0, drop.Value));
            if (bone.HasValue)
                AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve("", typeof(Animator), AnimatorBuilderNames.PropHipsParameter),
                    AnimationCurve.Constant(0f, t1 - t0, bone.Value));
            var settings = AnimationUtility.GetAnimationClipSettings(copy);
            settings.startTime = 0f;
            settings.stopTime = t1 - t0;
            // Loop の複製（loop が true）は、元のクリップの loopTime と loopBlend を残す。常に false にすると、phone の Loop（46.97 秒）が
            // 1 周で止まり、最後の姿勢のまま動かなかった（9b0029f から。オーナーの報告）。Intro と Outro、Intro を分けた区間は、途中で切る、または
            // 1 回だけ再生するので false。
            if (!loop) settings.loopTime = false;
            AnimationUtility.SetAnimationClipSettings(copy, settings);
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            Debug.Log($"[AnimatorBuilder] {clip.name} の区間 {t0:F3}〜{t1:F3} 秒（正規化 {from:F3}〜{to:F3}）の複製を作った（PropDrop {(drop.HasValue ? drop.Value.ToString("F3") : "なし")}、Humanoid {copy.isHumanMotion}）");
            return copies[key] = copy;
        }

        // 値を 0.35 秒保ち、0.6 秒までに 0 へ下げる曲線。Outro の PropDrop。Outro は PropHips が 1 で、下げる量はクリップの Hips の高さで
        // 決まる。Loop から Outro への遷移（0.3 秒）の間は、Animator が PropDrop と PropHips を混ぜるので、遷移の間 PropDrop を
        // Loop と同じ値にして、下げる量を保つ。0 に戻すのは、次に phone へ入るとき、PropDrop の値が残らないようにするため。
        static AnimationCurve FadeOut(float value, float length)
        {
            var fade = Mathf.Min(0.6f, length);
            return new AnimationCurve(new Keyframe(0f, value), new Keyframe(Mathf.Min(0.35f, fade), value), new Keyframe(fade, 0f), new Keyframe(length, 0f));
        }

        static AnimationCurve CutCurve(AnimationCurve curve, float t0, float t1)
        {
            // m_IsActive など、階段（Constant）の曲線は、端のキーも階段にする。
            var stepped = curve.keys.Any(k => float.IsInfinity(k.inTangent) || float.IsInfinity(k.outTangent));
            // 端のキーの傾きは、区間の内側の側だけで求める。端を中心にして両側で求めると、クリップの端（時刻 0）では、外側が端の値で
            // 止まるので、傾きが半分になり、区間の中の曲線が元と違った（Item 87 のレビュー。phone の Intro の前半で、BeanBag_Explode が
            // 最大 0.15 ずれた）。
            Keyframe Edge(float t, float at, bool left)
            {
                // 3 点の片側差分（誤差は e の 2 乗）。2 点の片側差分は、傾きの変わる所で 0.2% ずれた。
                const float e = 0.0005f;
                var slope = stepped ? float.PositiveInfinity
                    : left ? (-3f * curve.Evaluate(t) + 4f * curve.Evaluate(t + e) - curve.Evaluate(t + 2f * e)) / (2f * e)
                    : (3f * curve.Evaluate(t) - 4f * curve.Evaluate(t - e) + curve.Evaluate(t - 2f * e)) / (2f * e);
                return new Keyframe(at, curve.Evaluate(t), slope, slope);
            }
            var keys = new List<Keyframe> { Edge(t0, 0f, true) };
            keys.AddRange(curve.keys.Where(k => k.time > t0 && k.time < t1).Select(k => new Keyframe(k.time - t0, k.value, k.inTangent, k.outTangent)));
            keys.Add(Edge(t1, t1 - t0, false));
            return new AnimationCurve(keys.ToArray());
        }

        // 素材のクリップに、差分のクリップ（Avatars/ の自作。muscle、RootT、家具の位置に足す量だけを持つ）を足した複製。素材は、作者のアバターの
        // 体型で作られているので、IMERIS の体では、手や胸が物とずれる（Item 88）。直したクリップそのものをリポジトリに置かないのは、
        // 購入した素材を含み、このリポジトリは公開されているため。実行時の IK にしないのは、待機と家具の遷移の割合に、手の補正を
        // 合わせる処理が別に要るため。
        static AnimationClip Fitted(AnimationClip clip, string fitPath)
        {
            if (string.IsNullOrEmpty(fitPath)) return clip;
            var key = $"fit:{clip.GetInstanceID()}:{fitPath}";
            if (copies.TryGetValue(key, out var cached)) return cached;
            var fit = clip.isHumanMotion ? Load(fitPath) : LoadObject(fitPath);
            if (Mathf.Abs(fit.length - clip.length) > 0.02f) throw new InvalidOperationException($"差分のクリップ {fitPath}（{fit.length:F3} 秒）の長さが、{clip.name}（{clip.length:F3} 秒）と違う");
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = $"{clip.name}_Fit";
            const float Step = 1f / 60f;
            foreach (var binding in AnimationUtility.GetCurveBindings(fit))
            {
                var source = AnimationUtility.GetEditorCurve(clip, binding) ?? AnimationCurve.Constant(0f, clip.length, 0f);
                var add = AnimationUtility.GetEditorCurve(fit, binding);
                var count = Mathf.CeilToInt(clip.length / Step);
                var keys = Enumerable.Range(0, count + 1).Select(i => Mathf.Min(i * Step, clip.length)).Select(t => new Keyframe(t, source.Evaluate(t) + add.Evaluate(t))).ToArray();
                var curve = new AnimationCurve(keys);
                for (var i = 0; i < curve.length; i++) curve.SmoothTangents(i, 0f);
                AnimationUtility.SetEditorCurve(copy, binding, curve);
            }
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            Debug.Log($"[AnimatorBuilder] {clip.name} に差分 {fit.name} を足した（曲線 {AnimationUtility.GetCurveBindings(fit).Length} 本）");
            return copies[key] = copy;
        }

        // 指の動きが無いモーションキャプチャーのクリップに、導入済みのクリップの、物を握った右手の指の値を足した複製。左手にも、右手の値を使う。
        // 足したクリップをリポジトリに置かないのは、購入した素材の値を含み、このリポジトリは公開されているため。
        static AnimationClip WithFingers(AnimationClip clip, AvatarProfile.Activity activity)
        {
            if (string.IsNullOrEmpty(activity.fingers)) return clip;
            var key = "fingers:" + clip.name;
            if (copies.TryGetValue(key, out var cached)) return cached;
            const string Right = "RightHand.";
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = $"{clip.name}_Fingers";
            void Hold(string path, string hand)
            {
                var source = Load(path);
                var closed = string.IsNullOrEmpty(activity.closedFingers) ? source : Load(activity.closedFingers);
                foreach (var binding in AnimationUtility.GetCurveBindings(source).Where(b => b.path == "" && b.propertyName.StartsWith(Right)))
                {
                    float Value(AnimationClip from) => (AnimationUtility.GetEditorCurve(from, binding) ?? throw new InvalidOperationException($"{from.name} に {binding.propertyName} が無い")).Evaluate(0f);
                    AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve("", typeof(Animator), hand + binding.propertyName.Substring(Right.Length)),
                        AnimationCurve.Constant(0f, clip.length, Mathf.Lerp(Value(source), Value(closed), activity.closedFingersWeight)));
                }
            }
            if (!activity.fingersOfRightOnly) Hold(activity.fingers, "LeftHand.");
            Hold(string.IsNullOrEmpty(activity.rightFingers) ? activity.fingers : activity.rightFingers, Right);
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            return copies[key] = copy;
        }

        enum BedRisePhase { Intro, Loop, Outro }

        // 横になるアクティビティ（lying）のクリップの複製に、ベッドを上げる割合（BedRise。0〜1）の曲線を足す。AvatarPlacement が、
        // lift とベッドの高さに掛ける。AvatarActivity の重み（遷移の進み）だけで上げると、Intro の遷移（enter 0.5 秒）は、クリップの
        // 立った姿勢の間（正規化した時刻 0.15 まで）に終わり、重みが 1 になってから膝をつくまで、靴でマットレスの上に立った（Item 88）。
        // 割合は、クリップの RootT.y（Humanoid の体の中心の高さ。測った Hips の高さと、Intro の 0.24 までで比例した）から決める。
        // 立つ高さ（Intro の最初、Outro の最後）で 0、膝をつく高さ（Intro の kneelAt の時刻）まで下がった時点で 1、その間は比例する。
        // Loop は 1。Outro は、立ち上がりきるまで 1 から 0 へ下がる。
        static AnimationClip WithBedRise(AvatarProfile.Activity activity, AnimationClip clip, BedRisePhase phase)
        {
            var key = $"bedrise:{clip.GetInstanceID()}:{phase}";
            if (copies.TryGetValue(key, out var cached)) return cached;
            var binding = EditorCurveBinding.FloatCurve("", typeof(Animator), "RootT.y");
            var intro = AnimationUtility.GetEditorCurve(ActionClip(activity, activity.IntroClip), binding);
            var kneelAt = activity.placement.bedRiseKneel;
            if (intro == null || kneelAt <= 0f) throw new InvalidOperationException($"{activity.id} は lying なので、Intro のクリップの RootT.y と placement.bedRiseKneel が要る");
            var introLength = ActionClip(activity, activity.IntroClip).length;
            var standHeight = intro.Evaluate(0f);
            var kneelDrop = standHeight - intro.Evaluate(kneelAt * introLength);
            var copy = UnityEngine.Object.Instantiate(clip);
            copy.name = $"{clip.name}_BedRise{phase}";
            var height = AnimationUtility.GetEditorCurve(clip, binding);
            var length = clip.length;
            var keys = new List<Keyframe>();
            var endHeight = height.Evaluate(length);
            const float Step = 1f / 60f;
            float Rise(float t) => phase == BedRisePhase.Loop ? 1f
                : Mathf.Clamp01(((phase == BedRisePhase.Intro ? standHeight : endHeight) - height.Evaluate(t)) / kneelDrop);
            for (var t = 0f; t < length + Step * 0.5f; t += Step)
            {
                var at = Mathf.Min(t, length);
                var slope = (Rise(Mathf.Min(at + Step, length)) - Rise(Mathf.Max(at - Step, 0f))) / (Mathf.Min(at + Step, length) - Mathf.Max(at - Step, 0f));
                keys.Add(new Keyframe(at, Rise(at), slope, slope));
            }
            AnimationUtility.SetEditorCurve(copy, EditorCurveBinding.FloatCurve("", typeof(Animator), AnimatorBuilderNames.BedRiseParameter), new AnimationCurve(keys.ToArray()));
            var assetPath = $"{SceneBuilder.GeneratedDirectory}/{copy.name}.anim";
            AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(copy, assetPath);
            Debug.Log($"[AnimatorBuilder] {clip.name} の複製に BedRise を足した（{phase}。立つ高さ {standHeight:F3}、膝をつくまでの下がり {kneelDrop:F3}）");
            return copies[key] = copy;
        }

        static bool HasOutroClip(AvatarProfile.Activity activity) => !string.IsNullOrEmpty(activity.outro);

        static AnimatorStateTransition Next(AnimatorState from, AnimatorState to, bool hasExitTime, float exitTime, float duration)
        {
            var next = from.AddTransition(to);
            next.hasExitTime = hasExitTime;
            next.exitTime = exitTime;
            next.hasFixedDuration = true;
            next.duration = duration;
            return next;
        }

        static AnimatorState AddState(AnimatorStateMachine machine, AnimatorState fallback, string name, AnimationClip clip, int value)
        {
            var state = machine.AddState(name);
            state.motion = clip;

            var leave = state.AddTransition(fallback);
            leave.duration = FadeLength;
            leave.exitTime = 0;
            leave.AddCondition(AnimatorConditionMode.NotEqual, value, ParameterName);
            return state;
        }
    }
}
