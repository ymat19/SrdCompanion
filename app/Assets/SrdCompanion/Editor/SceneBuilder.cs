using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.Extension.VRM;
using ChatdollKit.LLM;
using ChatdollKit.LLM.AIAvatarKit;
using ChatdollKit.Model;
using ChatdollKit.SpeechListener;
using ChatdollKit.SpeechSynthesizer;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;
using TMPro;
using UniGLTF;
using VRM;
using uLipSync;

namespace SrdCompanion.Editor
{
    // アプリのシーンをビルドのたびに組み立てる。シーンはコミットしない。
    // ChatdollKit のコンポーネント（AIAvatar、ModelController など）は、シーン上の 1 つの GameObject に並べ、
    // 非公開の SerializeField で設定する前提で書かれている。Inspector では設定しないので、ここで SerializedObject を使う。
    public static partial class SceneBuilder
    {
        // CI がビルドのたびに作る物の置き場所。app/.gitignore で外す。
        public const string GeneratedDirectory = "Assets/Generated";
        const string ScenePath = GeneratedDirectory + "/Main.unity";
        const string ThemePath = "Assets/SrdCompanion/UI/CompanionTheme.tss";
        const string VoicesPath = "Assets/SrdCompanion/Voices.json";
        const string VoiceSamplesDirectory = "Assets/VoiceSamples";
        const string InterjectionsPath = "Assets/SrdCompanion/Interjections.json";
        const string InterjectionsDirectory = "Assets/Interjections";
        const string AmbiencePath = "Assets/SrdCompanion/Ambience.json";
        const string AmbienceDirectory = "Assets/Ambience";
        const string DancePath = "Assets/SrdCompanion/Dance.json";
        const string DanceDirectory = "Assets/Dance";
        const string InfoFontPath = "Assets/SrdCompanion/Fonts/NotoSansJP-Regular.otf";
        const string LipSyncProfilePath = "Packages/com.hecomi.ulipsync/Assets/Profiles/uLipSync-Profile-Sample-Female.asset";
        const string SrdManagerPrefabPath = "Packages/jp.co.sony.srd/Runtime/Prefabs/PortraitSRDisplayManager.prefab";
        // ELF-MN1 の中の部屋（奥と左右の壁、床、スポット）。面のレイヤー、マテリアル、スポットと部屋の光の値は Prefab が持つ
        // （値の理由は docs/architecture.md の部屋の行）。
        const string RoomPrefabPath = "Assets/SrdCompanion/Room/Room.prefab";
        const string RoomLayer = "Room";
        // 家具は床と同じレイヤーにする（既定のライトとスポットで照らし、床に影を落とす）。
        const string FurnitureLayer = "RoomFloor";
        const float SunShadowStrength = 0.4f;
        // テクスチャを検査する家具の木（抱き枕）。作業のモードのノートパソコンの画面の .mat には、VRSuya のまま _MainTex が無い（AddProp）。
        const string TexturedPropRoot = "Sleeping";

        public sealed class Settings
        {
            public string AvatarName;
            public TextAsset Profile;
            public RuntimeAnimatorController Controller;
            public string BuildInfo;
            public string BackendUrl;
            public string AppToken;
        }

        public static string Build(Settings settings)
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            // 端末の画面のカメラ。位置と投影は、SrdViewSpaceFit が、端末の画面の部屋の見る人の位置から決める（Item 74 の設計の 5 節）。
            // 箱の中だけを描くので、部屋の面より外は映らない。
            var camera = Camera.main;
            camera.clearFlags = CameraClearFlags.SolidColor;

            Set(new GameObject(nameof(StartupLog)).AddComponent<StartupLog>(), ("buildInfo", settings.BuildInfo));
            new GameObject(nameof(SentryFlushOnBackground)).AddComponent<SentryFlushOnBackground>();

            // 並びは、本家 eb5ad8f の Extension/VRM/AIAvatarVRM.prefab（この repo には写していない）と同じく、AIAvatar、
            // ModelController、FaceController、SpeechController、DialogProcessor、LLMContentProcessor、マイク、AudioSource、
            // uLipSync、VRM の表情とまばたきの順にする。ただし Awake の順は並びでは決まらないので、
            // ModelControllerWiring がほかより先に ModelController の参照を入れる。
            var avatar = new GameObject("AIAvatar");
            avatar.AddComponent<ModelControllerWiring>();
            var aiAvatar = avatar.AddComponent<AIAvatar>();
            var modelController = avatar.AddComponent<ModelController>();
            avatar.AddComponent<FaceController>();
            var speechController = avatar.AddComponent<SpeechController>();
            var dialogProcessor = avatar.AddComponent<DialogProcessor>();
            var contentProcessor = avatar.AddComponent<LLMContentProcessor>();
            // マイクは Swift 側の AVAudioEngine が持つ。AIAvatar は IMicrophoneManager がないと Awake で落ちるので、
            // 何もしない DummyMicrophoneManager を置く。
            avatar.AddComponent<DummyMicrophoneManager>();
            var audioSource = avatar.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            Set(speechController, ("AudioSource", audioSource));
            var mouth = AddLipSync(avatar);
            // スピーカーオフは uLipSync が音を 0 にするので、uLipSync より後ろに置く。
            avatar.AddComponent<VoiceSignal>();
            // FaceController は GetComponent<IFaceExpressionProxy> で最初の 1 つを使うので、VRMFaceExpressionProxy より先に付ける。
            var sleepMark = avatar.AddComponent<SleepMark>();
            Set(sleepMark, ("profile", settings.Profile));
            avatar.AddComponent<VRMFaceExpressionProxy>();
            avatar.AddComponent<VRMBlink>();
            avatar.AddComponent<FaceBlendShapeSum>();

            Set(avatar.AddComponent<AIAvatarKitService>(),
                ("_IsEnabled", true),
                ("BaseUrl", settings.BackendUrl),
                ("ApiKey", settings.AppToken),
                ("User", "owner"));
            avatar.AddComponent<ConversationContextStore>();
            var listener = avatar.AddComponent<SpeechAnalyzerListener>();
            var (screen, userWindow, characterWindow) = AddScreen(settings, camera, aiAvatar, listener);
            var synthesizer = avatar.AddComponent<ReportingSpeechSynthesizer>();
            Set(synthesizer,
                ("EndpointUrl", settings.BackendUrl + "/synthesize"),
                ("ApiKey", settings.AppToken),
                ("Language", "ja-JP"),
                ("screen", screen),
                ("dialogProcessor", dialogProcessor));
            var voices = AssetDatabase.LoadAssetAtPath<TextAsset>(VoicesPath)
                ?? throw new InvalidOperationException($"声の一覧 {VoicesPath} を読めない");
            Set(screen,
                ("synthesizer", synthesizer),
                ("voices", voices),
                ("voiceSamples", VoiceSamples(voices)));
            var interjections = AddInterjections(avatar, mouth, speechController, synthesizer, voices);
            Set(screen, ("interjections", interjections));
            Set(listener, ("interjections", interjections), ("profile", settings.Profile));
            Set(avatar.AddComponent<WaitingVoice>(), ("dialogProcessor", dialogProcessor), ("contentProcessor", contentProcessor), ("listener", listener), ("voice", interjections));
            var bootstrap = avatar.AddComponent<AvatarBootstrap>();
            Set(bootstrap,
                ("avatarName", settings.AvatarName),
                ("profile", settings.Profile),
                ("modelController", modelController),
                ("animatorController", settings.Controller),
                ("screen", screen));
            var activity = avatar.AddComponent<AvatarActivity>();
            Set(sleepMark, ("activity", activity));
            Set(activity, ("profile", settings.Profile));
            var ambience = AddAmbience(listener, screen, activity);
            Set(screen, ("ambience", ambience));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, ambience.Setup);
            var reactions = avatar.AddComponent<ListeningReactions>();
            Set(reactions, ("listener", listener), ("dialogProcessor", dialogProcessor), ("activity", activity), ("voice", interjections));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, reactions.Setup);
            var (routine, doze) = AddRoutine(settings, avatar, aiAvatar, modelController, dialogProcessor, screen, activity);
            Set(screen, ("routine", routine));
            var dance = avatar.AddComponent<AvatarDance>();
            Set(screen, ("dance", dance), ("danceLicenseLogo", LoadDance<Texture2D>("license_logo.png")));
            Set(routine, ("dance", dance));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, dance.Setup);
            var screenRoom = AddScreenRoom();
            var (srdManager, srdSwitch, fit, seatParts) = AddSpatialRealityDisplay(camera, settings, activity, screenRoom);
            Set(ambience, ("daylight", UnityEngine.Object.FindFirstObjectByType<TimeOfDayLight>() ?? throw new InvalidOperationException("TimeOfDayLight が無い")));
            // 利用者の発話が無い間に、自分から話す（Item 79）。値は ProactiveSpeech の既定値。ELF-MN1 に接続している間は、
            // srdManager の顔の追跡で人がいるかを検出する。
            var proactive = avatar.AddComponent<ProactiveSpeech>();
            Set(proactive, ("aiAvatar", aiAvatar), ("dialogProcessor", dialogProcessor), ("listener", listener), ("srdManager", srdManager), ("screen", screen), ("routine", routine));
            // リマインダーとタイマー（Item 85）。バックエンドの一覧を取得し、時刻になったら合図を送る。起動時の合図の前に、期限の過ぎた登録を確認する。
            var reminderClock = avatar.AddComponent<ReminderClock>();
            Set(reminderClock, ("aiAvatar", aiAvatar), ("dialogProcessor", dialogProcessor), ("service", avatar.GetComponent<AIAvatarKitService>()), ("screen", screen), ("presence", proactive));
            Set(proactive, ("reminders", reminderClock));
            var work = avatar.AddComponent<WorkLog>();
            Set(work, ("aiAvatar", aiAvatar), ("dialogProcessor", dialogProcessor), ("service", avatar.GetComponent<AIAvatarKitService>()), ("screen", screen), ("proactive", proactive));
            Set(routine, ("work", work), ("presence", proactive));
            Set(screen, ("work", work));
            // 寝る間とスマホの間の、アバターのルートの姿勢（IMERIS.json の placement）。SrdViewSpaceFit は、立っていた姿勢をここから受ける。
            var placement = avatar.AddComponent<AvatarPlacement>();
            var roomChange = avatar.AddComponent<RoomChange>();
            Set(roomChange, ("profile", settings.Profile), ("modelController", modelController), ("activity", activity), ("placement", placement), ("fit", fit), ("fade", RoomFadeMaterial()));
            Set(routine, ("roomChange", roomChange));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, roomChange.Setup);
            Set(placement, ("profile", settings.Profile), ("activity", activity), ("bedActivityId", bedMeasure.activity), ("bedCenter", bedMeasure.center), ("bedYaw", bedMeasure.yaw));
            Set(fit, ("placement", placement));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, placement.Setup);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, screen.OnDisplayConnectionChanged);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, fit.OnDisplayConnectionChanged);
            AddElfInfo();
            Set(fit, ("screen", screen), ("routine", routine), ("work", work));
            SetupDance(dance, settings, ambience, activity, dialogProcessor, speechController, modelController, listener, mouth);
            Set(dance, ("fit", fit), ("roomChange", roomChange));
            var danceArms = avatar.AddComponent<DanceArms>();
            Set(danceArms, ("profile", settings.Profile), ("dance", dance), ("activity", activity));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, danceArms.Setup);
            var transitionArms = avatar.AddComponent<TransitionArms>();
            Set(transitionArms, ("profile", settings.Profile), ("dance", dance));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, transitionArms.Setup);
            var danceCloth = avatar.AddComponent<DanceCloth>();
            Set(danceCloth, ("profile", settings.Profile), ("dance", dance), ("body", danceArms), ("activity", activity));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, danceCloth.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, AddDanceStage(dance, fit, roomChange).Setup);
            Set(screen, ("fit", fit), ("displaySwitch", srdSwitch), ("service", avatar.GetComponent<AIAvatarKitService>()));
            var seat = AddSeat(seatParts, activity);
            // アクティビティの家具の木（VRSuya の Working、Sleeping など）。アバターのルートの直下に置き、同期レイヤーで動かす。
            // 座っている間は、ParentConstraint がアバターのルートを SeatPoint に置くので、家具もそこに描かれる。
            var props = new System.Collections.Generic.List<Transform>();
            var placed = new System.Collections.Generic.HashSet<string>();
            var unlocked = new List<Transform>();
            foreach (var withProp in AvatarProfile.Parse(settings.Profile.text).Sequences.Where(a => a.HasProp))
            {
                foreach (var root in withProp.props)
                {
                    // 読書の 6 つのアクティビティは、同じ本の木を使う。
                    if (!placed.Add(withProp.prefab + "|" + root)) continue;
                    var prop = AddProp(settings.AvatarName, LayerMask.NameToLayer(FurnitureLayer), root, withProp.prefab, withProp.PropStartsActive, withProp.SplitsProp);
                    props.Add(prop.transform);
                    // 飲み物の缶は、ビールの黒いラベルだけを自作のラベルで覆う。飲み口を開ける動作が缶のブレンドシェイプなので、メッシュは替えない。
                    var can = prop.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == "Can");
                    if (can != null) AddRoomProp("CanLabel", can.transform, can.gameObject.layer);
                    ApplyIntroActiveStates(prop, root, withProp);
                    if (withProp.seated)
                    {
                        Set(seat, ("workProp", prop.transform));
                        // 机と椅子は、VRSuya の黒いスチール管のメッシュを、寝室のオークの家具に合わせて作ったものに替える。天板と座面の外形は
                        // VRSuya と同じで、家具のクリップは Transform だけを動かすので、手と腰の位置は変わらない。
                        ReplaceMesh(prop, "Desk", "Desk");
                        ReplaceMesh(prop, "Chair", "Stool");
                        unlocked.AddRange(AddDeskItems(prop));
                        // VRSuya の椅子は、座面の高さをブレンドシェイプで下げているので、メッシュの頂点から Collider を作ると、描かれる座面より
                        // 高くなる。ブレンドシェイプの無い、替えたあとのメッシュから作る。
                        AddSeatCollider(prop);
                    }
                    if (withProp.introScales) ApplyIntroScales(prop, root, withProp);
                    if (withProp.propGrowSec > 0f) Set(prop.AddComponent<PropReveal>(), ("activity", activity), ("prop", withProp.splitProp), ("seconds", withProp.propGrowSec));
                }
            }
            Set(bootstrap, ("props", props.ToArray()));
            foreach (var room in UnityEngine.Object.FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                unlocked.Add(room.transform.Find("Cabin").Find(MoonLamp));
            Set(avatar.AddComponent<WorkUnlocks>(), ("work", work), ("items", unlocked.ToArray()));
            var snackActivity = AvatarProfile.Parse(settings.Profile.text).Sequences.FirstOrDefault(a => a.HasSnack);
            if (snackActivity != null)
            {
                var bite = AddSnack(avatar, settings, snackActivity, activity, props.First(p => p.name == snackActivity.props[0]).gameObject);
                UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, bite.Setup);
            }
            UnityEventTools.AddPersistentListener(srdSwitch.DeviceModelUnreadable, screen.OnDeviceModelUnreadable);
            UnityEventTools.AddPersistentListener(srdSwitch.LowResolutionChanged, screen.OnLowResolutionChanged);
            Set(new GameObject(nameof(DeviceHealth)).AddComponent<DeviceHealth>(),
                ("buildInfo", settings.BuildInfo), ("manager", srdManager), ("listener", listener), ("screen", screen));
            Set(new GameObject(nameof(FrameRateLog)).AddComponent<FrameRateLog>(), ("activity", activity), ("fit", fit), ("dance", dance));
            var lookAt = AddLookAt(camera, srdManager, settings, activity);
            var gestures = avatar.AddComponent<AvatarGestures>();
            Set(gestures, ("profile", settings.Profile), ("modelController", modelController), ("dialogProcessor", dialogProcessor), ("activity", activity), ("routine", routine), ("dance", dance));
            var (lengths, loops) = AnimatorBuilder.Measure(AvatarProfile.Parse(settings.Profile.text));
            var serializedGestures = new SerializedObject(gestures);
            var lengthsProperty = serializedGestures.FindProperty("lengths");
            var loopsProperty = serializedGestures.FindProperty("loops");
            lengthsProperty.arraySize = lengths.Length;
            loopsProperty.arraySize = loops.Length;
            for (var i = 0; i < lengths.Length; i++)
            {
                lengthsProperty.GetArrayElementAtIndex(i).floatValue = lengths[i];
                loopsProperty.GetArrayElementAtIndex(i).boolValue = loops[i];
            }
            var sequences = AnimatorBuilder.MeasureSequences(AvatarProfile.Parse(settings.Profile.text));
            var sequencesProperty = serializedGestures.FindProperty("sequences");
            sequencesProperty.arraySize = sequences.Length;
            for (var i = 0; i < sequences.Length; i++)
                sequencesProperty.GetArrayElementAtIndex(i).boxedValue = sequences[i];
            serializedGestures.ApplyModifiedPropertiesWithoutUndo();
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, gestures.Register);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, activity.Setup);
            // 待機のモードは gestures.Register が登録するので、そのあとに日課を始める。
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, doze.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, routine.Setup);
            foreach (var materialSwitch in AddMaterialSwitches(settings, avatar, activity))
                UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, materialSwitch.Setup);
            // 服のギミック（Item 81）は、AvatarBootstrap が CompanionScreen.SetOutfits で服を選んだあとに、AvatarReady で始める。
            var gimmicks = avatar.AddComponent<OutfitGimmicks>();
            Set(gimmicks, ("screen", screen), ("aiAvatar", aiAvatar), ("activity", activity));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, gimmicks.Setup);
            // 服の見た目のスイッチ（Item 81。へそ出し、短パンおろし、ぱんつの紐）。設定の画面（CompanionScreen）から切り替える。
            var toggles = avatar.AddComponent<OutfitToggles>();
            Set(toggles, ("screen", screen));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, toggles.Setup);
            // danceArms.Setup のあと、揺れ骨の長さを決める seat.Setup の前に、大きさを当てる。
            var bust = avatar.AddComponent<BustSize>();
            Set(bust, ("profile", settings.Profile), ("screen", screen), ("arms", danceArms), ("lookAt", lookAt));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, bust.Setup);
            Set(lookAt, ("fit", fit), ("dance", dance));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, lookAt.Setup);
            var touch = avatar.AddComponent<AvatarTouch>();
            Set(touch, ("modelController", modelController), ("activity", activity), ("routine", routine), ("doze", doze), ("screenCamera", camera));
            Set(screen, ("avatarTouch", touch));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, touch.Setup);
            // 触れたときに、Claude の短い一言も返す（Item 89）。ProactiveSpeech と同じ合図の方式で送る。
            var touchSpeech = avatar.AddComponent<TouchSpeech>();
            Set(touchSpeech, ("aiAvatar", aiAvatar), ("dialogProcessor", dialogProcessor), ("screen", screen), ("routine", routine), ("touch", touch), ("proactive", proactive), ("listener", listener));
            var headPitch = avatar.AddComponent<AvatarHeadPitch>();
            Set(headPitch, ("activity", activity));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, headPitch.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, fit.Fit);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, seat.Setup);
            var grounding = avatar.AddComponent<AvatarGrounding>();
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, grounding.Setup);
            Set(fit, ("grounding", grounding));
            var propGrounding = avatar.AddComponent<PropGrounding>();
            Set(propGrounding, ("profile", settings.Profile));
            Set(grounding, ("propGrounding", propGrounding), ("placement", placement), ("activity", activity), ("profile", settings.Profile));
            Set(seat, ("placement", placement), ("propGrounding", propGrounding));
            Set(placement, ("seat", seat), ("propGrounding", propGrounding));
            // 座る途中と立ち上がる途中の指先と、揺れ骨を、床より下に入れない（Item 82）。
            var handGrounding = avatar.AddComponent<HandGrounding>();
            Set(handGrounding, ("grounding", grounding), ("placement", placement), ("activity", activity));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, handGrounding.Setup);
            // phone の Outro の間、Hips を上げずに足を持ち上げる（Item 87）。
            var footGrounding = avatar.AddComponent<FootGrounding>();
            Set(footGrounding, ("grounding", grounding));
            Set(avatar.AddComponent<GroundingAfterIk>(), ("grounding", grounding));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, footGrounding.Setup);
            var foldedOutline = avatar.AddComponent<FoldedOutline>();
            Set(foldedOutline, ("profile", settings.Profile));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, foldedOutline.Setup);
            var floorSpring = avatar.AddComponent<FloorSpringCollider>();
            Set(floorSpring, ("propGrounding", propGrounding));
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, floorSpring.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, propGrounding.Setup);
            // 起動時の発話は、アバターを待つ他のリスナーが全部済んだあとに知らせるため、最後に登録する。
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, proactive.OnAvatarReady);

            // 合図の言葉なしで、1 文字でも聞き取れたら会話を始める。MicrophoneMuteBy は、ChatdollKit の作者のプレハブの
            // 既定値（Mute）ではなく None にする。マイクは Swift の AVAudioEngine が持ち、DummyMicrophoneManager には Mute が
            // 効かない。StopListener にすると、要求を受けてから対話の終わりまで聞き取りを止め、後続の発話を破棄する（Item 47）。
            // None は ChatdollKit の README の Echo Cancelling の設定だが、ELF-MN1 の経路には voice processing が無いので、
            // 返答の音声が鳴っている間は、SpeechAnalyzerListener と SrdSpeech.swift が SpeechAnalyzer に音声を渡さない
            // （AIAvatarKit の cancel_echo と同じ条件）。
            Set(aiAvatar,
                ("ModelController", modelController),
                ("DialogProcessor", dialogProcessor),
                ("LLMContentProcessor", contentProcessor),
                ("UserMessageWindow", userWindow),
                ("CharacterMessageWindow", characterWindow),
                ("WakeLength", 1),
                ("MicrophoneMuteBy", (int)AIAvatar.MicrophoneMuteStrategy.None));

            if (!EditorSceneManager.SaveScene(scene, ScenePath))
            {
                throw new InvalidOperationException($"シーンを {ScenePath} に保存できない");
            }
            return ScenePath;
        }

        // ELF-MN1 の表示は Sony の SRD プラグインの PortraitSRDisplayManager に任せる（同梱の Quickstart のとおり、プレハブを
        // そのまま置く）。接続はサンプルと同じく手で行うので IsAutoConnectEnabled を切り、つながるまでは無効にしておく
        // （SrdDisplaySwitch）。アバターの大きさと位置は、読み込まれたときに SrdViewSpaceFit が View Space に合わせる。
        // 寝るアクティビティの体の中心とベッドの向き（MeasureAvatar の結果。AvatarPlacement に渡す）。
        static (string activity, Vector3 center, float yaw) bedMeasure;
        static float humanScale;
        static Vector3[][] danceTracks;

        static (SRD.Core.PortraitSRDManager, SrdDisplaySwitch, SrdViewSpaceFit, SeatParts) AddSpatialRealityDisplay(Camera camera, Settings settings, AvatarActivity activity, ScreenRoom screenRoom)
        {
            var srdPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(SrdManagerPrefabPath)
                ?? throw new InvalidOperationException($"SRD プラグインのプレハブ {SrdManagerPrefabPath} を読めない");
            var srdManager = ((GameObject)PrefabUtility.InstantiatePrefab(srdPrefab)).GetComponent<SRD.Core.PortraitSRDManager>();
            // Sony のプレハブの 3 つのカメラには URP の UniversalAdditionalCameraData が付いている。このプロジェクトは
            // Built-in RP で URP を入れていないので、そのスクリプトが欠け、起動のたびに「referenced script is missing」が出た。
            // Built-in では読まれないコンポーネントなので、パッケージの中のプレハブは変えず、置いたインスタンスから外す。
            foreach (var cam in srdManager.GetComponentsInChildren<Camera>(true).Where(c => c.name is "WatcherCamera" or "LeftEyeCamera" or "RightEyeCamera"))
            {
                var removed = GameObjectUtility.RemoveMonoBehavioursWithMissingScript(cam.gameObject);
                Debug.Log($"[SceneBuilder] {cam.name} から欠けたスクリプトを {removed} 個外した");
            }
            Set(srdManager, ("IsAutoConnectEnabled", false));
            srdManager.gameObject.SetActive(false);
            var srdSwitch = new GameObject(nameof(SrdDisplaySwitch)).AddComponent<SrdDisplaySwitch>();
            Set(srdSwitch,
                ("manager", srdManager),
                ("screenCamera", camera));
            var fit = new GameObject(nameof(SrdViewSpaceFit)).AddComponent<SrdViewSpaceFit>();
            var (furniture, seatPoint) = AddFurniture(settings);
            var measured = MeasureAvatar(settings, furniture, seatPoint);
            bedMeasure = (measured.BedActivity, measured.BedCenter, measured.BedYaw);
            (humanScale, danceTracks) = (measured.HumanScale, measured.DanceTracks);
            // 家具の根は、SrdViewSpaceFit が、座るアクティビティの間だけ有効にする。
            furniture.gameObject.SetActive(false);
            var room = AddRoom(srdManager);
            Set(fit,
                ("manager", srdManager),
                ("extent", measured.Extent),
                ("room", room),
                ("furniture", furniture),
                ("activity", activity),
                ("activityIds", measured.Ids),
                ("screenPresence", screenRoom.Presence),
                ("screenRoom", screenRoom.Room),
                ("screenWatcher", screenRoom.Watcher),
                ("screenBoxMin", screenRoom.BoxMin),
                ("screenBoxMax", screenRoom.BoxMax),
                ("screenCamera", camera));
            var serialized = new SerializedObject(fit);
            void Fill<T>(string name, T[] values, Action<SerializedProperty, T> set)
            {
                var property = serialized.FindProperty(name);
                property.arraySize = values.Length;
                for (var i = 0; i < values.Length; i++) set(property.GetArrayElementAtIndex(i), values[i]);
            }
            Fill("activityExtents", measured.Extents, (p, v) => p.boundsValue = v);
            Fill("activityLoopExtents", measured.LoopExtents, (p, v) => p.boundsValue = v);
            Fill("activitySeated", measured.Seated, (p, v) => p.boolValue = v);
            Fill("activityFramingWidth", measured.FramingWidth, (p, v) => p.floatValue = v);
            Fill("activityFramingTop", measured.FramingTop, (p, v) => p.floatValue = v);
            Fill("activityPropLoopExtents", measured.PropLoopExtents, (p, v) => p.boundsValue = v);
            void SetPoints(SerializedProperty property, SrdViewSpaceFit.FramingPoints points)
            {
                foreach (var (name, values) in new[] { ("face", points.face), ("hands", points.hands), ("shoes", points.shoes), ("body", points.body) })
                {
                    var array = property.FindPropertyRelative(name);
                    array.arraySize = values.Length;
                    for (var i = 0; i < values.Length; i++) array.GetArrayElementAtIndex(i).vector3Value = values[i];
                }
            }
            SetPoints(serialized.FindProperty("standPoints"), measured.StandPoints);
            Fill("activityPoints", measured.Points, SetPoints);
            Fill("activityPostures", measured.Postures, (p, v) => p.stringValue = v);
            serialized.ApplyModifiedPropertiesWithoutUndo();
            return (srdManager, srdSwitch, fit, new SeatParts(measured.Seated.Any(s => s), furniture, seatPoint));
        }

        sealed class SeatParts
        {
            public readonly bool HasSeat;
            public readonly Transform Furniture, SeatPoint;

            public SeatParts(bool hasSeat, Transform furniture, Transform seatPoint)
            {
                (HasSeat, Furniture, SeatPoint) = (hasSeat, furniture, seatPoint);
            }
        }

        // 座るアクティビティの処理（Item 64）。
        static AvatarSeat AddSeat(SeatParts parts, AvatarActivity activity)
        {
            var seat = new GameObject(nameof(AvatarSeat)).AddComponent<AvatarSeat>();
            Set(seat,
                ("hasSeat", parts.HasSeat),
                ("activity", activity),
                ("furniture", parts.Furniture),
                ("seatPoint", parts.SeatPoint));
            return seat;
        }

        // 端末の画面の部屋（Item 74 の設計の 5 節）。ELF-MN1 と同じ部屋（Room.prefab の 2 つ目のインスタンス）を、接続していない間
        // いつも出し、SrdViewSpaceFit が ELF-MN1 と同じ計算で置く。接続していない間はプラグインから箱の寸法が得られないので、Sony のプラグインの
        // Portrait の既定の寸法（SRDSettings.SRDDeviceInfo.GetDefaultBodyBounds）をここで読む。SRDSettings は internal なので、
        // リフレクションで読む（公開の API に、接続の前に寸法を返すものが無い）。見る人の位置は、PortraitSRDisplayManager の
        // プレハブの WatcherAnchor（マネージャーの子）の位置と向きを、そのまま screenPresence の子に置く。
        sealed class ScreenRoom
        {
            public Transform Presence, Watcher;
            public RoomFaces Room;
            public Vector3 BoxMin, BoxMax;
        }

        static ScreenRoom AddScreenRoom()
        {
            var srd = typeof(SRD.Core.PortraitSRDManager).Assembly;
            var deviceInfo = srd.GetType("SRD.Utils.SRDSettings+SRDDeviceInfo", true);
            var bounds = deviceInfo.GetMethod("GetDefaultBodyBounds", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, new object[] { SRD.Utils.DisplayVariant.Portrait });
            var corners = new[] { "LeftUp", "LeftBottom", "RightUp", "RightBottom" }
                .Select(name => (Vector3)bounds.GetType().GetProperty(name).GetValue(bounds)).ToArray();
            var boxMin = corners.Aggregate(Vector3.Min);
            var boxMax = corners.Aggregate(Vector3.Max);
            var srdPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(SrdManagerPrefabPath);
            var root = srdPrefab.transform;
            var anchor = root.GetComponentsInChildren<Transform>(true).FirstOrDefault(x => x.name == "WatcherAnchor")
                ?? throw new InvalidOperationException("SRD のプレハブに WatcherAnchor がない");
            // WatcherAnchor はマネージャーの子孫なので、マネージャー（プレハブの根）に対する位置と向きにする。
            var anchorPosition = root.InverseTransformPoint(anchor.position);
            var anchorRotation = Quaternion.Inverse(root.rotation) * anchor.rotation;

            var screenPresence = new GameObject("ScreenRoomPresence").transform;
            var screenRoom = InstantiateRoom(screenPresence);
            var screenWatcher = new GameObject("ScreenWatcher").transform;
            screenWatcher.SetParent(screenPresence, false);
            screenWatcher.SetLocalPositionAndRotation(anchorPosition, anchorRotation);
            screenPresence.gameObject.SetActive(false);
            Debug.Log($"[SceneBuilder] 端末の画面の部屋: 箱 {boxMin:F4}〜{boxMax:F4}（Sony の Portrait の既定の寸法）、見る人 {anchorPosition:F3} {anchorRotation.eulerAngles:F1}");
            return new ScreenRoom { Presence = screenPresence, Room = screenRoom, Watcher = screenWatcher, BoxMin = boxMin, BoxMax = boxMax };
        }

        // ELF-MN1 の中の部屋（Room.prefab）を、マネージャーの Presence の子に置く（大きさと位置は SrdViewSpaceFit が箱から
        // 決める）。マネージャーはつないでいる間だけ有効なので、部屋も ELF-MN1 の側にだけ出る。
        static RoomFaces InstantiateRoom(Transform parent)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(RoomPrefabPath)
                ?? throw new InvalidOperationException($"部屋のプレハブ {RoomPrefabPath} を読めない");
            var room = ((GameObject)PrefabUtility.InstantiatePrefab(prefab, parent)).GetComponent<RoomFaces>()
                ?? throw new InvalidOperationException($"部屋のプレハブ {RoomPrefabPath} の根に RoomFaces がない");
            // 壁紙は CI が素材リポジトリから .meta ごと写す。.meta が無いか guid が違うと、マテリアルの参照が切れたままビルドが
            // 進むので、ここで止める。
            foreach (var face in room.GetComponentsInChildren<Renderer>(true))
                if (face.sharedMaterial == null || face.sharedMaterial.mainTexture == null)
                    throw new InvalidOperationException($"部屋の面 {face.name} のマテリアル {face.sharedMaterial?.name ?? "（無し）"} にテクスチャが無い（壁紙の .meta が写されていないか、guid が違う）");
            AddCabin(room);
            return room;
        }

        // 寝室の家具。FurnishedCabin の寝室（窓、カーテン、ベッド、ベッドサイドのランプ、椅子、ラグ）を、窓の中心の壁の面が
        // アバターの真後ろの壁の面に重なるように、部屋の根に置く（配置は RoomFaces.Fit）。アバターの立つ場所（窓の中心の正面）は、
        // ベッドサイドのテーブル、ランプ、椅子を左右へ動かして空ける。
        // TimeOfDayLight.skies の並び。
        static readonly string[] SkyNames = { "01_Midday", "03_Midnight", "04_Sunset", "05_Daybreak" };
        // 窓の外の絵を下へずらす量（絵の高さに対する比）。夜の絵は下の雲が明るく、そのままだと窓が部屋より明るくなる。
        static readonly float[] SkyShifts = { 0f, 0.10f, 0f, 0f };
        const string SkyDirectory = "Assets/FarlandSkies/Skyboxes/CloudyCrown_";
        const string CabinPrefabs = "Assets/FurnishedCabin/Prefabs/";
        const float CabinWallZ = -9.45f;
        const float CabinFloorY = 0.11f;
        const float CabinAnchorX = 1.2f;

        const string LampProp = "Lamp";
        const string StringLightsProp = "StringLights";

        const string BedMaterial = "Bed_Sink_MAT";

        // 灰色の寝室に掛ける暖色（Item 94 の案 A）。アバターの髪と服は青と灰色なので、部屋を暖色にすると輪郭が分かれる
        // （Animates がキャラクターごとに部屋の色を決めているのと同じ考え方）。元のテクスチャが暗いので、1 を超える値を掛ける。
        static readonly (string material, Color color)[] WarmColors =
        {
            ("BuildingB_MAT", new Color(1.40f, 1.05f, 0.92f)),
            ("BuildingA_MAT", new Color(1.20f, 1.00f, 0.85f)),
            ("Rug_Curtains_MAT", new Color(0.72f, 0.60f, 0.53f)),
            (BedMaterial, new Color(0.88f, 0.84f, 0.80f)),
            // 椅子（SofaProp）。色もテクスチャもほぼ白なので、昼は日光と家具の環境光の和が 1 を超えて、布の模様が白く飛ぶ。
            ("Chairs_MAT", new Color(0.85f, 0.85f, 0.85f)),
        };

        const string ShelfProp = "Shelf", PlantProp = "Plant", WallShelfProp = "WallShelf";

        // tools/modeling で作った小物の置き場所（小屋の座標、Y の回転、大きさ）。サイドテーブルの天板は y 0.62、床は y 0.12。
        // 壁に付ける物（WallShelf、額）の下端は、壁ぎわに出すベッドの枕と掛け布団の上端（y 0.81）より上にする。
        static readonly (string name, Vector3 position, float yaw, float scale)[] RoomProps =
        {
            ("Mug", new Vector3(0.36f, 0.622f, -8.98f), 35f, 1.1f),
            ("Books", new Vector3(0.02f, 0.622f, -8.95f), 80f, 1f),
            (PlantProp, new Vector3(1.48f, 0.12f, -9.11f), 100f, 1f),
            (ShelfProp, new Vector3(2.07f, 0.12f, -9.335f), 0f, 1f),
            (WallShelfProp, new Vector3(2.07f, 0.86f, -9.335f), 0f, 1f),
            ("Pothos", new Vector3(2.22f, 1.142f, -9.24f), 30f, 0.8f),
            ("PictureMountain", new Vector3(0.82f, 1.033f, -9.474f), 0f, 0.77f),
            ("PictureLeaf", new Vector3(0.42f, 1.033f, -9.474f), 0f, 0.77f),
            (LampProp, new Vector3(0.16f, 0.622f, -9.12f), 0f, 1f),
        };

        // 電球の飾り。窓の下の枠に沿って渡し、両端を左右のカーテンの後ろに入れる。
        static readonly Vector3 StringLightsPosition = new Vector3(1.47f, 1.345f, -9.46f);

        // レベルが上がると出す、床に置く月のランプ（WorkUnlocks）。iPad の縦でも ELF-MN1 でも、立つアバターと机の横に見える位置に置く。
        const string MoonLampProp = "MoonLamp", MoonLamp = MoonLampProp + "_moon";
        static readonly Vector3 MoonLampPosition = new Vector3(0.72f, 0.12f, -9.25f);

        // ベッドの範囲に入る家具と、そのときの移動量（寝室の座標、m）。ベッドの足元の側（x の小さい側）の壁ぎわに、重ならない順に並べる。
        static readonly (string name, float x)[] BedYields = { (Bedside, -0.65f), (MoonLamp, -1.73f), (PlantProp, -2.92f), (ShelfProp, -4.30f) };
        // サイドテーブルと、上に載せた物。まとめて動かす。
        const string Bedside = "Bedside", SofaProp = "PFB_BedroomSofa";
        static readonly string[] BedsideItems = { "PFB_BedsideTable", LampProp, "Mug", "Books" };

        static void AddCabin(RoomFaces room)
        {
            var roomLayer = LayerMask.NameToLayer(RoomLayer);
            var furnitureLayer = LayerMask.NameToLayer(FurnitureLayer);
            var cabin = new GameObject("Cabin").transform;
            GameObject Place(string prefabName, Vector3 position, float yaw)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>($"{CabinPrefabs}{prefabName}.prefab")
                    ?? throw new InvalidOperationException($"寝室のプレハブ {CabinPrefabs}{prefabName}.prefab を読めない");
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, cabin);
                instance.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
                return instance;
            }
            // 位置は、PFB_Building_Full の寝室の置き方（床の高さ 0.11 m）。椅子は、PFB_Building_Full の向き（237 度）だと背がカメラを向くので、逆にする。ベッドサイドのテーブルとランプと椅子は、窓の中心
            // （CabinAnchorX）の正面のアバターの立つ場所を空けるため、窓の中心の左右へ動かした位置にする。ラグはアバターの足元に敷く。
            var shellObject = Place("PFB_Building_Base", Vector3.zero, 0f);
            TrimShell(shellObject.GetComponent<MeshFilter>());
            Place("PFB_BedsideTable", new Vector3(0.17f, 0.11f, -9.08f), 0f);
            Place(SofaProp, new Vector3(3.4f, BedroomFloorY, -8.83f), 57f);
            foreach (var (name, position, yaw, scale) in RoomProps)
            {
                var prop = (GameObject)PrefabUtility.InstantiatePrefab(LoadRoomProp(name), cabin);
                prop.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, yaw, 0f));
                prop.transform.localScale = Vector3.one * scale;
            }
            ((GameObject)PrefabUtility.InstantiatePrefab(LoadRoomProp(StringLightsProp), cabin)).transform.position = StringLightsPosition;
            var moon = ((GameObject)PrefabUtility.InstantiatePrefab(LoadRoomProp(MoonLampProp), cabin)).transform;
            (moon.name, moon.position) = (MoonLamp, MoonLampPosition);
            var bedside = new GameObject(Bedside).transform;
            bedside.SetParent(cabin, false);
            foreach (var item in BedsideItems) cabin.Find(item).SetParent(bedside, true);
            Place("PFB_Carpet", new Vector3(CabinAnchorX, 0.12f, CabinWallZ + 1.0f), 0f);
            foreach (var renderer in cabin.GetComponentsInChildren<Renderer>(true))
            {
                var shell = renderer.transform.IsChildOf(cabin.Find("PFB_Building_Base"));
                renderer.gameObject.layer = shell ? roomLayer : furnitureLayer;
                // 環境光は、RoomFaces が面と同じ値を渡す。
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
            }
            // 寝室の当たり判定は、アバターへのタップの Raycast（AvatarTouch）を遮るので外す。反射プローブとライトプローブも使わない。
            foreach (var collider in cabin.GetComponentsInChildren<Collider>(true)) UnityEngine.Object.DestroyImmediate(collider);
            foreach (var probe in cabin.GetComponentsInChildren<ReflectionProbe>(true)) UnityEngine.Object.DestroyImmediate(probe.gameObject);
            // 天井の照明（Point light）も外す。器具は隠してあるのに光だけが残り、ピクセル単位で当たるか頂点単位で当たるかが
            // メッシュごとに変わるので、寝室の壁と外へ続けた壁の境目に明るさの段差が出た。代わりの光は RoomFaces.PlaceDaylight が置く。
            foreach (var light in cabin.GetComponentsInChildren<Light>(true)) UnityEngine.Object.DestroyImmediate(light);
            // 寝るアクティビティの間だけ出すベッド（アバターの真下。AvatarPlacement.ShowBed）。
            var bed = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(CabinPrefabs + "PFB_Bed.prefab")
                ?? throw new InvalidOperationException($"寝室のプレハブ {CabinPrefabs}PFB_Bed.prefab を読めない"), room.transform);
            bed.name = "SleepBed";
            foreach (var renderer in bed.GetComponentsInChildren<Renderer>(true))
            {
                renderer.gameObject.layer = furnitureLayer;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
            }
            foreach (var collider in bed.GetComponentsInChildren<Collider>(true)) UnityEngine.Object.DestroyImmediate(collider);
            var blanket = bed.GetComponentsInChildren<MeshFilter>(true).FirstOrDefault(f => f.name == "BedBlanket")
                ?? throw new InvalidOperationException("PFB_Bed に、掛け布団（BedBlanket）のメッシュが無い");
            var blanketSurface = new GameObject("BlanketSurface") { layer = LayerMask.NameToLayer("Ignore Raycast") }.AddComponent<MeshCollider>();
            blanketSurface.transform.SetParent(blanket.transform, false);
            blanketSurface.sharedMesh = blanket.sharedMesh;
            bed.SetActive(false);
            cabin.SetParent(room.transform, false);
            var warm = WarmMaterials(room);
            KeepBedroomOnly(shellObject, cabin);
            static Renderer[] Renderers(Transform parent, params string[] names) => names.SelectMany(n => parent.Find(n).GetComponentsInChildren<Renderer>(true)).ToArray();
            RoomPropMerge.Merge(GeneratedDirectory, "WallProps", Renderers(cabin, "WallShelf", "Pothos", "PictureMountain", "PictureLeaf"));
            // 灯りの強さに合わせて光らせるランプ（RoomFaces.lampSource）を先頭にする。ほかの小物は、発光のテクスチャが黒なので光らない。
            RoomPropMerge.Merge(GeneratedDirectory, "BedsideProps", Renderers(bedside, LampProp, "Mug", "Books"));
            RoomPropMerge.Merge(GeneratedDirectory, "BedsideTable", Renderers(bedside, "PFB_BedsideTable"));
            var windowSky = AddWindowSky(cabin, CabinAnchorX, BedroomWallOuterZ);
            var skies = SkyMaterials();
            windowSky.sharedMaterials = skies.Take(SkySides.Length).ToArray();
            AttachFades(shellObject.transform, cabin, bed);
            // 床は sun を受けないレイヤーなので、椅子の影が出ず、浮いて見える。CabinFade は材質の不透明度を上書きするので、AttachFades のあとに足す。
            var sofaShadow = AddContactShadow(cabin.Find(SofaProp), ContactShadowMaterial("SofaContactShadow" + bedroomCount));
            var under = cabin.InverseTransformPoint(sofaShadow.transform.position);
            sofaShadow.transform.position = cabin.TransformPoint(new Vector3(under.x, BedroomFloorY + 0.008f, under.z));
            AddWindowRain(room, cabin, CabinAnchorX, BedroomWallOuterZ, 6f);
            var bedroom = cabin.gameObject.AddComponent<RoomInterior>();
            Set(bedroom,
                ("anchor", new Vector3(CabinAnchorX, CabinFloorY, CabinWallZ)),
                ("wallZ", BedroomWallInnerZ),
                ("daylight", new Vector3(1.2f, 2.6f, -6.5f)),
                ("lampSource", bedside.Find(LampProp)),
                ("bulbs", BulbRenderers(cabin, false)),
                ("halos", BulbRenderers(cabin, true)),
                ("windowSky", windowSky),
                ("windowSkies", skies));
            Set(room,
                ("sleepBed", bed.transform),
                ("blanketSurface", blanketSurface),
                ("bedDepthResets", AddDepthResets(bed)),
                ("bedYields", BedYields.Select(y => cabin.Find(y.name)).ToArray()),
                ("bedYieldOffsets", BedYields.Select(y => Vector3.right * y.x).ToArray()),
                ("interiors", new[] { bedroom, AddKitchen(room, warm, skies) }));
        }

        static bool IsHalo(Renderer renderer) => renderer.name.EndsWith(RoomPropImport.HaloSuffix);

        static Renderer[] BulbRenderers(Transform cabin, bool halo) => cabin.Cast<Transform>().Where(t => t.name.StartsWith(StringLightsProp) || t.name == MoonLamp)
            .SelectMany(t => t.GetComponentsInChildren<Renderer>(true)).Where(r => IsHalo(r) == halo).ToArray();

        // 素材のマテリアルは変えず、暖色を掛けた複製に差し替える。
        static System.Collections.Generic.Dictionary<Material, Material> WarmMaterials(RoomFaces room)
        {
            var warm = new System.Collections.Generic.Dictionary<Material, Material>();
            Warm(room.transform, warm);
            var missing = WarmColors.Where(w => warm.Keys.All(m => m.name != w.material)).Select(w => w.material).ToArray();
            if (missing.Length > 0) throw new InvalidOperationException($"寝室に無いマテリアル: {string.Join("、", missing)}");
            return warm;
        }

        static void Warm(Transform root, System.Collections.Generic.Dictionary<Material, Material> warm)
        {
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                renderer.sharedMaterials = renderer.sharedMaterials.Select(source =>
                {
                    var color = WarmColors.Append(KitchenColor).FirstOrDefault(w => source != null && w.material == source.name).color;
                    if (color == default) return source;
                    if (warm.TryGetValue(source, out var existing)) return existing;
                    var copy = new Material(source) { color = color };
                    if (source.name == BedMaterial) copy.mainTexture = WarmBedTexture(source.mainTexture);
                    AssetDatabase.CreateAsset(copy, $"{GeneratedDirectory}/{source.name}_Warm{warmCount}.mat");
                    return warm[source] = copy;
                }).ToArray();
            warmCount++;
        }

        static int warmCount;

        // ベッドの掛け布団（青）と土台（黒に近い紺）を、暖色に描き直したテクスチャ。色を掛けるだけだと、枕と敷布まで同じ割合で赤くなり、
        // 黒い土台は黒いまま残る（掛けても明るくならない）。青みのある画素だけを、明るさに応じて 2 色の間に置き換える。
        static readonly Color BedDark = new Color(0.30f, 0.205f, 0.165f), BedLight = new Color(0.60f, 0.445f, 0.395f);

        static Texture2D WarmBedTexture(Texture source)
        {
            var path = $"{GeneratedDirectory}/BedWarm.png";
            var texture = new Texture2D(2, 2);
            texture.LoadImage(System.IO.File.ReadAllBytes(AssetDatabase.GetAssetPath(source)));
            var pixels = texture.GetPixels();
            for (var i = 0; i < pixels.Length; i++)
            {
                var c = pixels[i];
                // 白い布（明るさ 0.75 以上）は残す。
                var blue = Mathf.Clamp01((c.b - c.r) / 0.04f) * Mathf.Clamp01((0.75f - c.grayscale) / 0.1f);
                var warm = Color.LerpUnclamped(BedDark, BedLight, (c.grayscale - 0.16f) / 0.29f);
                warm.a = c.a;
                pixels[i] = Color.Lerp(c, warm, blue);
            }
            texture.SetPixels(pixels);
            System.IO.File.WriteAllBytes(path, texture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(texture);
            AssetDatabase.ImportAsset(path);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // 窓の外の空。FarlandSkies の空は下半分が単色で、カメラは窓を上から見下ろすので、スカイボックスのままだと雲が窓に入らない。
        // 空の側面 4 枚を横につないだ板を窓の外に立て、雲の帯を窓の高さに合わせる。スカイボックスを回して合わせる方法は、
        // 6 面のシェーダー（Skybox/6 Sided）が上下に回せないので採れない。距離を取るのは、ELF-MN1 で窓より遠くに見せるため。
        // 値は寝室の座標（m）。面の順は、隣り合う端の画素が一致する並び。
        static readonly string[] SkySides = { "Front", "Left", "Back", "Right" };
        const float SkyDistance = 5f, SkyTile = 2.4f, SkyTop = 1.45f;
        // 空の板を左右へ広げる長さ（m）。板は壁より奥にあるので、壁と同じ幅だと、斜めから見たときに壁の端まで届かない。
        const float SkyReach = 3f * BedroomReach;

        static Renderer AddWindowSky(Transform cabin, float centerX, float outerZ, float tile = SkyTile, float top = SkyTop)
        {
            // 板の端が、半透明の壁越しに見えない幅まで並べる。奇数回にするのは、窓の正面に来る絵を変えないため。
            var count = SkySides.Length * (Mathf.CeilToInt(2f * SkyReach / (SkySides.Length * tile)) | 1);
            var positions = new System.Collections.Generic.List<Vector3>();
            var uvs = new System.Collections.Generic.List<Vector2>();
            var triangles = SkySides.Select(_ => new System.Collections.Generic.List<int>()).ToArray();
            // 絵の上と下は単色なので、端の画素を伸ばして、窓のどの高さから見ても空で埋める。
            var extend = BedroomReach / tile;
            for (var i = 0; i < count; i++)
            {
                var at = positions.Count;
                // 見る人は -z を向くので、右が -x になる。
                var left = centerX + (count / 2f - i) * tile;
                foreach (var (x, v) in new[] { (0f, -extend), (1f, -extend), (1f, 1f + extend), (0f, 1f + extend) })
                {
                    positions.Add(new Vector3(left - x * tile, top - (1f - v) * tile, 0f));
                    uvs.Add(new Vector2(x, v));
                }
                triangles[i % SkySides.Length].AddRange(new[] { at, at + 2, at + 1, at, at + 3, at + 2 });
            }
            var mesh = new Mesh { name = "WindowSky", subMeshCount = SkySides.Length };
            mesh.SetVertices(positions);
            mesh.SetUVs(0, uvs);
            for (var i = 0; i < triangles.Length; i++) mesh.SetTriangles(triangles[i], i);
            mesh.RecalculateBounds();
            AssetDatabase.CreateAsset(mesh, $"{GeneratedDirectory}/WindowSky{warmCount}.asset");
            var sky = new GameObject("WindowSky");
            sky.transform.SetParent(cabin, false);
            sky.transform.localPosition = new Vector3(0f, 0f, outerZ - SkyDistance);
            sky.layer = LayerMask.NameToLayer(RoomLayer);
            sky.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = sky.AddComponent<MeshRenderer>();
            (renderer.shadowCastingMode, renderer.receiveShadows) = (UnityEngine.Rendering.ShadowCastingMode.Off, false);
            return renderer;
        }

        static Material[] SkyMaterials()
        {
            if (SkyNames.Length != RoomFaces.SkyCount) throw new InvalidOperationException("空の数が RoomFaces.SkyCount と違う");
            return SkyNames.SelectMany((name, index) => SkySides.Select(side =>
            {
                var path = $"{SkyDirectory}{name}/Textures/CloudyCrown_{name.Substring(3)}_{side}.png";
                // 遠くまで続く板を斜めから見ると、既定（1）では、遠い所ほど粗いミップマップに替わり、その境目が縦の段に見える。
                const int SkyAniso = 16;
                var importer = AssetImporter.GetAtPath(path) as TextureImporter ?? throw new InvalidOperationException($"空の絵 {path} を読めない");
                if (importer.anisoLevel != SkyAniso)
                {
                    importer.anisoLevel = SkyAniso;
                    importer.SaveAndReimport();
                }
                // Unlit/Texture は、踊る間に夜の空と混ぜられない。
                var material = new Material(Shader.Find("SrdCompanion/RoomUnlit") ?? throw new InvalidOperationException("SrdCompanion/RoomUnlit のシェーダーを読めない")) { mainTextureOffset = Vector2.up * SkyShifts[index], mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(path) ?? throw new InvalidOperationException($"空の絵 {path} を読めない") };
                AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/WindowSky{warmCount}_{name}_{side}.mat");
                return material;
            })).ToArray();
        }

        // 雨の描画順（霧、雨粒、水滴の順に重ねる）。半透明の既定の順（Transparent）にしないのは、あとから描くと、フェードしているベッド
        // （AttachFades）の範囲を、雨が塗るため。空の板と壁のあと、ベッドの前に描く。
        const int MistQueue = (int)UnityEngine.Rendering.RenderQueue.GeometryLast - 2;
        const int DropQueue = MistQueue + 1, BeadQueue = MistQueue + 2;

        // 窓の外の雨。窓の壁の外側と空の板の間に、雨粒と、空を曇らせる霧の板を置き、窓の壁の外側の面に、ガラスに付く水滴と流れ落ちる水滴を置く。
        // 値は寝室の座標（m）。
        static void AddWindowRain(RoomFaces room, Transform cabin, float centerX, float outerZ, float width)
        {
            const float Depth = 2.4f, DropSpeed = 8f, Top = 3.2f;
            var root = new GameObject("WindowRain").transform;
            root.SetParent(cabin, false);
            root.localPosition = new Vector3(centerX, 0f, outerZ);
            // 空の色と重ねるので、頂点の色と透明度を使う Sprites/Default で描く。ELF-MN1 の部屋では、ClipAtFront が差し替える。
            var mistMaterial = new Material(Shader.Find("Sprites/Default")) { renderQueue = MistQueue };
            AssetDatabase.CreateAsset(mistMaterial, $"{GeneratedDirectory}/WindowMist{warmCount}.mat");
            // 雨粒の筋の、端へ向かって薄くなる絵。
            const int StreakSize = 32;
            var streak = new Texture2D(StreakSize, StreakSize, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            float Soft(int i) => Mathf.Sin(Mathf.PI * (i + 0.5f) / StreakSize);
            streak.SetPixels(Enumerable.Range(0, StreakSize * StreakSize).Select(i => new Color(1f, 1f, 1f, Soft(i % StreakSize) * Soft(i / StreakSize))).ToArray());
            streak.Apply();
            AssetDatabase.CreateAsset(streak, $"{GeneratedDirectory}/WindowRain{warmCount}.asset");
            var dropMaterial = new Material(Shader.Find("Sprites/Default")) { mainTexture = streak, renderQueue = DropQueue };
            AssetDatabase.CreateAsset(dropMaterial, $"{GeneratedDirectory}/WindowRain{warmCount}.mat");
            var mistMesh = new Mesh { name = "WindowMist" };
            // 空の板と同じ幅まで広げる。
            mistMesh.SetVertices(new[] { new Vector3(-SkyReach, -BedroomReach), new Vector3(-SkyReach, BedroomReach), new Vector3(SkyReach, BedroomReach), new Vector3(SkyReach, -BedroomReach) });
            mistMesh.SetUVs(0, new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right });
            mistMesh.SetColors(Enumerable.Repeat(Color.white, 4).ToArray());
            mistMesh.SetTriangles(new[] { 0, 1, 2, 0, 2, 3 }, 0);
            mistMesh.RecalculateBounds();
            AssetDatabase.CreateAsset(mistMesh, $"{GeneratedDirectory}/WindowMist{warmCount}.asset");
            var mist = new GameObject("Mist");
            mist.transform.SetParent(root, false);
            mist.transform.localPosition = Vector3.back * (SkyDistance - 0.5f);
            mist.AddComponent<MeshFilter>().sharedMesh = mistMesh;
            var mistRenderer = mist.AddComponent<MeshRenderer>();
            mistRenderer.sharedMaterial = mistMaterial;

            var dropObject = new GameObject("Drops");
            dropObject.transform.SetParent(root, false);
            dropObject.transform.localPosition = new Vector3(0f, Top, -0.2f - Depth / 2f);
            var drops = dropObject.AddComponent<ParticleSystem>();
            var main = drops.main;
            // 部屋は、箱の倍率と一緒に大きさが変わる。
            (main.scalingMode, main.simulationSpace) = (ParticleSystemScalingMode.Hierarchy, ParticleSystemSimulationSpace.Local);
            (main.startLifetime, main.startSpeed, main.startSize, main.maxParticles) = (0.6f, new ParticleSystem.MinMaxCurve(DropSpeed * 0.85f, DropSpeed * 1.15f), new ParticleSystem.MinMaxCurve(0.004f, 0.009f), 2000);
            // 下（少し斜め）へ落とす。ShapeModule.rotation では、厚さ 0 の箱から出す向きが変わらなかった。
            dropObject.transform.localRotation = Quaternion.Euler(90f, 0f, 0f) * Quaternion.Euler(0f, 4f, 0f);
            var shape = drops.shape;
            (shape.shapeType, shape.scale) = (ParticleSystemShapeType.Box, new Vector3(width, Depth, 0f));
            var dropRenderer = dropObject.GetComponent<ParticleSystemRenderer>();
            (dropRenderer.renderMode, dropRenderer.velocityScale, dropRenderer.lengthScale) = (ParticleSystemRenderMode.Stretch, 0.03f, 1f);
            dropRenderer.sharedMaterial = dropMaterial;
            var beadMaterial = GlassDropMaterial();
            var beads = AddGlassDrops("Beads", root, width, beadMaterial, dropMaterial);
            var runs = AddGlassDrops("Runs", root, width, beadMaterial, dropMaterial);
            foreach (var renderer in new Renderer[] { mistRenderer, dropRenderer, beads.GetComponent<Renderer>(), runs.GetComponent<Renderer>() })
            {
                renderer.gameObject.layer = LayerMask.NameToLayer(RoomLayer);
                (renderer.shadowCastingMode, renderer.receiveShadows) = (UnityEngine.Rendering.ShadowCastingMode.Off, false);
            }
            Set(root.gameObject.AddComponent<WindowRain>(), ("room", room), ("drops", drops), ("beads", beads), ("runs", runs), ("mist", mistRenderer));
        }

        // 窓ガラスの水滴（Spirit City の雨の窓の、縁の明るい水滴と、流れ落ちた跡）。GitHub と Unity Asset Store には、ビルトインの
        // レンダーパイプラインで使える無料の窓の雨が見つからなかった（Window Rain VFX は有料、Heartfelt の移植は非営利のライセンス）。
        // Unity の ParticleSystem で、水滴の絵を散らす。向こう側の景色はゆがませない。Spirit City の水滴も、縁と光だけで描いている。
        static ParticleSystem AddGlassDrops(string name, Transform root, float width, Material bead, Material trail)
        {
            const float Bottom = 1.25f, Top = 3.2f;
            var running = name == "Runs";
            var item = new GameObject(name);
            item.transform.SetParent(root, false);
            item.transform.localPosition = new Vector3(0f, running ? Top - 0.4f : (Bottom + Top) / 2f, -0.02f);
            var system = item.AddComponent<ParticleSystem>();
            var main = system.main;
            (main.scalingMode, main.simulationSpace) = (ParticleSystemScalingMode.Hierarchy, ParticleSystemSimulationSpace.Local);
            (main.startSpeed, main.maxParticles) = (0f, 6000);
            (main.startLifetime, main.startSize) = running
                ? (new ParticleSystem.MinMaxCurve(3f, 6f), new ParticleSystem.MinMaxCurve(0.016f, 0.026f))
                : (new ParticleSystem.MinMaxCurve(4f, 9f), new ParticleSystem.MinMaxCurve(0.008f, 0.024f));
            main.startRotation = new ParticleSystem.MinMaxCurve(-0.35f, 0.35f);
            var shape = system.shape;
            (shape.shapeType, shape.scale) = (ParticleSystemShapeType.Box, new Vector3(width, running ? 0.8f : Top - Bottom, 0f));
            var fade = system.colorOverLifetime;
            fade.enabled = true;
            var gradient = new Gradient();
            gradient.SetKeys(new[] { new GradientColorKey(Color.white, 0f) }, new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.04f), new GradientAlphaKey(1f, 0.75f), new GradientAlphaKey(0f, 1f) });
            fade.color = gradient;
            var sheet = system.textureSheetAnimation;
            (sheet.enabled, sheet.numTilesX, sheet.numTilesY) = (true, 2, 2);
            sheet.frameOverTime = 0f;
            sheet.startFrame = new ParticleSystem.MinMaxCurve(0f, 0.999f);
            var renderer = item.GetComponent<ParticleSystemRenderer>();
            renderer.sharedMaterial = bead;
            if (!running) return system;
            // 止まりながら落ちる。
            var velocity = system.velocityOverLifetime;
            velocity.enabled = true;
            (velocity.x, velocity.z) = (new ParticleSystem.MinMaxCurve(-0.01f, 0.01f), new ParticleSystem.MinMaxCurve(0f, 0f));
            velocity.y = new ParticleSystem.MinMaxCurve(-0.6f, -0.25f);
            velocity.speedModifier = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(new Keyframe(0f, 0.05f), new Keyframe(0.2f, 0.6f), new Keyframe(0.35f, 0.1f), new Keyframe(0.6f, 1f), new Keyframe(0.75f, 0.2f), new Keyframe(1f, 1f)));
            var trails = system.trails;
            (trails.enabled, trails.dieWithParticles, trails.inheritParticleColor, trails.sizeAffectsWidth) = (true, false, true, true);
            trails.lifetime = 0.5f;
            trails.widthOverTrail = 0.5f;
            var tail = new Gradient();
            tail.SetKeys(new[] { new GradientColorKey(Color.white, 0f) }, new[] { new GradientAlphaKey(0.8f, 0f), new GradientAlphaKey(0f, 1f) });
            trails.colorOverTrail = tail;
            renderer.trailMaterial = trail;
            return system;
        }

        // 水滴の形の違う絵を 2 × 2 に並べる。水滴は景色を上下逆に映すので、上の縁を暗く、下の縁を明るくする。明るい空でも暗い空でも縁が見える。
        static Material GlassDropMaterial()
        {
            const int Cell = 64;
            var random = new System.Random(7);
            var lobes = Enumerable.Range(0, 4).Select(_ => Enumerable.Range(0, 3).Select(_ => (float)random.NextDouble()).ToArray()).ToArray();
            var texture = new Texture2D(Cell * 2, Cell * 2, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            for (var y = 0; y < Cell * 2; y++)
            {
                for (var x = 0; x < Cell * 2; x++)
                {
                    var lobe = lobes[x / Cell + y / Cell * 2];
                    var p = new Vector2((x % Cell + 0.5f) / Cell * 2f - 1f, (y % Cell + 0.5f) / Cell * 2f - 1f);
                    var angle = Mathf.Atan2(p.y, p.x);
                    var edge = 0.72f + 0.1f * Mathf.Sin(angle * 2f + lobe[0] * 6.28f) + 0.07f * Mathf.Sin(angle * 3f + lobe[1] * 6.28f);
                    var r = p.magnitude / edge;
                    var inside = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.88f, 1.05f, r));
                    var rim = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.5f, 0.9f, r));
                    var shine = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.08f, 0.24f, (p - new Vector2(-0.25f + 0.1f * lobe[2], 0.28f)).magnitude));
                    var light = Mathf.Lerp(0.55f, 1f, Mathf.InverseLerp(0.35f, -0.35f, p.y));
                    texture.SetPixel(x, y, Color.Lerp(new Color(light, light, light, inside * Mathf.Lerp(0.12f, 0.9f, rim)), Color.white, shine));
                }
            }
            texture.Apply();
            AssetDatabase.CreateAsset(texture, $"{GeneratedDirectory}/WindowBead{warmCount}.asset");
            var material = new Material(Shader.Find("Sprites/Default")) { mainTexture = texture, renderQueue = BeadQueue };
            AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/WindowBead{warmCount}.mat");
            return material;
        }

        // 寝室の天井と梁、寝室の手前（寝室の外の廊下と居間）の三角形を、メッシュから外す。端末の画面と ELF-MN1 のカメラは、寝室の外の上と手前に
        // あり、残すと、天井の梁が画面を斜めに横切り、天井の裏が映った。外した跡は、窓の外と同じ空（Skybox）が映る。
        // 三角形の重心の高さが CabinCeilingY より上か、重心が寝室の手前の壁より手前（z が CabinFrontZ より大きい）なら外す。
        const float CabinCeilingY = 2.7f;
        const float CabinFrontZ = -3.0f;

        static void TrimShell(MeshFilter filter)
        {
            var source = RoomPropMerge.ReadableMesh(filter.sharedMesh);
            var vertices = source.vertices;
            var trimmed = UnityEngine.Object.Instantiate(source);
            trimmed.name = "CabinShell";
            var removed = 0;
            for (var sub = 0; sub < source.subMeshCount; sub++)
            {
                var triangles = source.GetTriangles(sub);
                var kept = new System.Collections.Generic.List<int>(triangles.Length);
                for (var t = 0; t < triangles.Length; t += 3)
                {
                    var centroid = (vertices[triangles[t]] + vertices[triangles[t + 1]] + vertices[triangles[t + 2]]) / 3f;
                    if (centroid.y > CabinCeilingY || centroid.z > CabinFrontZ) { removed++; continue; }
                    kept.AddRange(new[] { triangles[t], triangles[t + 1], triangles[t + 2] });
                }
                trimmed.SetTriangles(kept, sub);
            }
            AssetDatabase.CreateAsset(trimmed, GeneratedDirectory + "/CabinShell" + (cabinShellCount++) + ".asset");
            filter.sharedMesh = trimmed;
            Debug.Log($"[SceneBuilder] 寝室のメッシュから三角形 {removed} 枚を外した（残り {trimmed.triangles.Length / 3} 枚）");
        }

        // 寝室のモデル（PFB_Building_Base）は、建物 1 棟の一部で、寝室の側壁、隣の部屋、扉や照明のスイッチを含む。引いたとき、回したとき、
        // 動かしたときに、それらが映る（部屋の外、側壁の断面、浮いた照明のスイッチ）。そこで、寝室の奥の壁の内側の面、窓、床だけを残し、
        // 壁と床を、寝室と同じ材質の、同じアトラスの領域を同じ実寸で貼った四角形の格子で、左右と手前へ続ける（Item 89 の 3.4.2）。
        // 寝室の外に別の材質の板を足す方式（54721f2 まで）は、色が合わず、側壁と隣の部屋も残ったので採らなかった。
        // 値は、寝室のモデルの座標（m）で、三角形を数えて決めた。
        const float BedroomWallInnerZ = -9.48f;
        const float BedroomWallOuterZ = -9.61f;
        const float BedroomLeft = -0.40f, BedroomRight = 5.03f, BedroomWallRight = 4.91f;
        const float BedroomFront = -3.10f;
        const float BedroomFloorY = 0.12f, BedroomWallTop = 2.59f;
        const float BedroomReach = 120f;
        // 壁を上へ続ける高さ（m）。
        const float BedroomUp = 100f;
        // 寝室の壁と床の端との重なり（すき間に空が映らないように）と、重なった所で Z ファイティングを避けるずらし。
        const float BedroomOverlap = 0.05f, BedroomWallBehind = 0.005f, BedroomFloorBelow = 0.003f;
        static int bedroomCount;

        static void KeepBedroomOnly(GameObject shellObject, Transform cabin)
        {
            var filter = shellObject.GetComponent<MeshFilter>();
            var source = filter.sharedMesh;
            var vertices = source.vertices;
            // 床（PFB_Building_Base のメッシュに残す）と、壁と窓（子の CabinBedroomWall）を分ける。カメラが奥の壁の裏へ動いたとき、壁だけを隠す（RoomFaces.UpdateCutaway）。
            var floorKept = new System.Collections.Generic.List<int>[source.subMeshCount];
            var wallKept = new System.Collections.Generic.List<int>[source.subMeshCount];
            var removed = 0;
            for (var sub = 0; sub < source.subMeshCount; sub++)
            {
                floorKept[sub] = new System.Collections.Generic.List<int>();
                wallKept[sub] = new System.Collections.Generic.List<int>();
                var triangles = source.GetTriangles(sub);
                for (var t = 0; t < triangles.Length; t += 3)
                {
                    var (a, b, c) = (vertices[triangles[t]], vertices[triangles[t + 1]], vertices[triangles[t + 2]]);
                    var normal = Vector3.Cross(b - a, c - a).normalized;
                    var m = (a + b + c) / 3f;
                    var wall = normal.z > 0.9f && Mathf.Abs(m.z - BedroomWallInnerZ) < 0.03f && m.x > BedroomLeft && m.x < BedroomWallRight;
                    // 天井の梁の下面は、重心が窓の範囲に入るが、左右に長いので、頂点の x で外す。
                    var window = m.x > 0.2f && m.x < 2.7f && m.y > 1.2f && m.y < 2.7f && m.z > -9.7f && m.z < -9.3f
                        && Mathf.Min(a.x, b.x, c.x) > -0.1f && Mathf.Max(a.x, b.x, c.x) < 3.0f;
                    var floor = normal.y > 0.9f && Mathf.Abs(m.y - BedroomFloorY) < 0.03f && m.x > BedroomLeft && m.x < BedroomRight
                        && m.z > BedroomWallOuterZ && m.z < BedroomFront + 0.05f;
                    if (floor) floorKept[sub].AddRange(new[] { triangles[t], triangles[t + 1], triangles[t + 2] });
                    else if (wall || window) wallKept[sub].AddRange(new[] { triangles[t], triangles[t + 1], triangles[t + 2] });
                    else removed++;
                }
            }
            Mesh Subset(System.Collections.Generic.List<int>[] kept, string name)
            {
                var mesh = UnityEngine.Object.Instantiate(source);
                mesh.name = name;
                for (var sub = 0; sub < source.subMeshCount; sub++) mesh.SetTriangles(kept[sub], sub);
                AssetDatabase.CreateAsset(mesh, GeneratedDirectory + "/" + name + bedroomCount + ".asset");
                return mesh;
            }
            filter.sharedMesh = Subset(floorKept, "CabinBedroom");
            GameObject Child(string name, Mesh mesh, bool enabled)
            {
                var child = new GameObject(name);
                child.transform.SetParent(shellObject.transform, false);
                child.layer = shellObject.layer;
                child.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = child.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = shellObject.GetComponent<MeshRenderer>().sharedMaterials;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
                renderer.enabled = enabled;
                return child;
            }
            var created = new System.Collections.Generic.List<GameObject> { Child("CabinBedroomWall", Subset(wallKept, "CabinBedroomWall"), true) };

            // 外へ続ける格子。
            var grid = new ShellGrid();
            var floorTriangles = new System.Collections.Generic.List<int>();
            var wallTriangles = new System.Collections.Generic.List<int>();
            // 床: 寝室の床の外の 3 つの矩形（左、右、手前）。x と z の範囲。
            void FloorRect(float x0, float x1, float z0, float z1) =>
                grid.Floor(x0, x1, z0, z1, BedroomFloorY - BedroomFloorBelow, floorTriangles);
            // 寝室の床の左端は、斜めに欠けている所がある。左の床をその下まで延ばさないと、すき間に空が映る。手前の床は、左右の床と同じ高さなので、
            // 重ねない（重ねると、横縞が出る）。
            const float FloorLeft = BedroomLeft + 2f * BedroomOverlap, FloorRight = BedroomRight - BedroomOverlap;
            FloorRect(BedroomLeft - BedroomReach, FloorLeft, BedroomWallInnerZ - BedroomWallBehind, BedroomFront + BedroomReach);
            FloorRect(FloorRight, BedroomRight + BedroomReach, BedroomWallInnerZ - BedroomWallBehind, BedroomFront + BedroomReach);
            FloorRect(FloorLeft, FloorRight, BedroomFront - BedroomOverlap, BedroomFront + BedroomReach);
            // 壁: 寝室の奥の壁の左右。x と y の範囲。表は +z。
            void WallRect(float x0, float x1, float y0, float y1, bool right) =>
                grid.Wall(x0, x1, y0, y1, BedroomWallInnerZ - BedroomWallBehind, right, wallTriangles);
            WallRect(BedroomLeft - BedroomReach, BedroomLeft + BedroomOverlap, BedroomFloorY - 0.01f, BedroomWallTop - BedroomOverlap, false);
            WallRect(BedroomWallRight - BedroomOverlap, BedroomWallRight + BedroomReach, BedroomFloorY - 0.01f, BedroomWallTop - BedroomOverlap, true);
            // 壁の上端より上にも、寝室と同じ材質の壁を、左右の全部の幅で BedroomUp だけ続ける。天井は外してあるので、続けないと、引いたとき、回したとき、
            // 動かしたときに、壁より上が全部空になる（部屋が天井の無い仕切りに映る）。上端の蓋は、壁の裏に隠れるので置かない。
            // 寝室の壁の三角形との重なり（BedroomOverlap）を取り、境目にすき間を作らない。左右の壁とは同じ面にあるので、重ねない（重ねると、
            // ピクセル単位の光が 2 回足されて、明るい横線が出る）。
            WallRect(BedroomLeft - BedroomReach, ShellGrid.WallOriginRight.x, BedroomWallTop - BedroomOverlap, BedroomWallTop + BedroomUp, false);
            WallRect(ShellGrid.WallOriginRight.x, BedroomWallRight + BedroomReach, BedroomWallTop - BedroomOverlap, BedroomWallTop + BedroomUp, true);

            Mesh Build(string name, System.Collections.Generic.List<int> floor, System.Collections.Generic.List<int> wall) =>
                grid.Build(name, floor, wall, GeneratedDirectory + "/" + name + bedroomCount + ".asset");
            var empty = new System.Collections.Generic.List<int>();
            created.Add(Child("CabinExtension", Build("CabinExtension", floorTriangles, empty), true));
            created.Add(Child("CabinExtensionWall", Build("CabinExtensionWall", empty, wallTriangles), true));
            // 壁の裏の床。カメラが壁の裏に回って壁を隠している間だけ描く（窓の外に床が映らないように）。
            var behindTriangles = new System.Collections.Generic.List<int>();
            grid.Floor(BedroomLeft - BedroomReach, BedroomRight + BedroomReach, BedroomWallInnerZ - BedroomReach, BedroomWallInnerZ - BedroomWallBehind + BedroomOverlap, BedroomFloorY - BedroomFloorBelow, behindTriangles);
            created.Add(Child("CabinFloorBehind", Build("CabinFloorBehind", behindTriangles, empty), false));
            foreach (var part in created.Append(shellObject)) DropEmptySubmeshes(part);
            bedroomCount++;
            // 寝室の外の子（隣の部屋の物、側壁に付いた物、天井の照明、手前の扉）は描かない。窓のカーテンは、寝室の奥の壁の中なので残る。
            var hidden = 0;
            foreach (var child in shellObject.GetComponentsInChildren<Renderer>(true))
            {
                if (created.Contains(child.gameObject) || child.gameObject == shellObject) continue;
                var m = cabin.InverseTransformPoint(child.bounds.center);
                var inBedroomWall = m.x > BedroomLeft + 0.2f && m.x < BedroomWallRight - 0.2f && m.z < -9.0f && m.y < BedroomWallTop;
                if (!inBedroomWall) { child.enabled = false; hidden++; }
            }
            Debug.Log($"[SceneBuilder] 寝室のメッシュから三角形 {removed} 枚を外し、外へ続ける格子 {grid.Count} 枚を足し、子の Renderer {hidden} 個を描かないようにした（壁と床を分けた）");
        }


        // 三角形の無いサブメッシュも、Unity は光の数だけ描くので、マテリアルと一緒に外す。
        static void DropEmptySubmeshes(GameObject part)
        {
            var mesh = part.GetComponent<MeshFilter>().sharedMesh;
            var renderer = part.GetComponent<MeshRenderer>();
            var used = Enumerable.Range(0, mesh.subMeshCount).Where(i => mesh.GetIndexCount(i) > 0).ToArray();
            var triangles = used.Select(i => mesh.GetTriangles(i)).ToArray();
            renderer.sharedMaterials = used.Select(i => renderer.sharedMaterials[i]).ToArray();
            for (var i = 0; i < used.Length; i++) mesh.SetTriangles(triangles[i], i);
            mesh.subMeshCount = used.Length;
            EditorUtility.SetDirty(mesh);
            // 保存しないまま、あとの処理がアセットを読み直すと、外したサブメッシュが戻り、マテリアルの数と合わず、壁が描かれない。
            AssetDatabase.SaveAssetIfDirty(mesh);
        }

        static readonly string[] WallProps = { "Picture", StringLightsProp, "WallShelf", "Pothos" };

        // Standard シェーダーの Fade モード（StandardShaderGUI の SetupMaterialWithBlendMode の Fade と同じ設定）の複製。
        static Material FadeMaterial(Material source, string name)
        {
            var copy = new Material(source) { name = name };
            copy.SetFloat("_Mode", 2f);
            copy.SetOverrideTag("RenderType", "Transparent");
            copy.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            copy.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            copy.SetInt("_ZWrite", 0);
            copy.DisableKeyword("_ALPHATEST_ON");
            copy.EnableKeyword("_ALPHABLEND_ON");
            copy.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            copy.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            AssetDatabase.CreateAsset(copy, $"{GeneratedDirectory}/{name}.mat");
            return copy;
        }

        // 画素を間引ける材質（StageDither.cginc）の複製。
        static readonly System.Collections.Generic.Dictionary<Material, Material> ditheredMaterials = new();
        static Material Dithered(Material source)
        {
            if (source.shader.name == "SrdCompanion/RoomStandard") return source;
            if (source.shader.name != "Standard") throw new InvalidOperationException($"部屋の材質 {source.name} のシェーダー {source.shader.name} は、画素を間引けない");
            if (ditheredMaterials.TryGetValue(source, out var existing) && existing != null) return existing;
            // シェーダーを替えると、材質の renderQueue は残らない。
            var copy = new Material(source) { shader = Shader.Find("SrdCompanion/RoomStandard"), renderQueue = source.renderQueue };
            AssetDatabase.CreateAsset(copy, AssetDatabase.GenerateUniqueAssetPath($"{GeneratedDirectory}/Dithered.mat"));
            return ditheredMaterials[source] = copy;
        }

        // 壁と家具の Renderer に、フェード用の CabinFade を付ける。Fade モードの材質の複製は、材質アセットとして作る。実行時に作ると、
        // プレイヤーのビルドで、Standard シェーダーの _ALPHABLEND_ON の種類（variant）が含まれない。壁は、寝室の外へ続けた床と、壁の裏の床を除く。
        static void AttachFades(Transform shell, Transform cabin, GameObject bed)
        {
            var fadeMaterials = new System.Collections.Generic.Dictionary<Material, Material>();
            Material FadeOf(Material source)
            {
                if (fadeMaterials.TryGetValue(source, out var existing)) return existing;
                var copy = FadeMaterial(source, "CabinFade" + bedroomCount + "_" + fadeMaterials.Count);
                fadeMaterials[source] = copy;
                return copy;
            }
            void Attach(Renderer renderer, bool wall, int queueOffset = 0, bool? writeDepth = null)
            {
                var originals = renderer.sharedMaterials;
                var fades = new Material[originals.Length];
                for (var i = 0; i < originals.Length; i++) fades[i] = FadeOf(originals[i]);
                renderer.gameObject.AddComponent<CabinFade>().Setup(renderer, originals, fades, wall, queueOffset, writeDepth ?? !wall);
            }
            foreach (var renderer in shell.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer.name == "CabinFloorBehind")
                {
                    // 半透明の間はデプスを書かない。書くと、床より奥にある雨の霧が、床の裏に隠れる。
                    Attach(renderer, false, writeDepth: false);
                    renderer.sortingOrder = -5;
                }
                if (renderer.transform == shell || !renderer.enabled || renderer.name == "CabinExtension" || renderer.name == "CabinFloorBehind") continue;
                // 窓とタイルのある壁は、外へ続けた壁と端が重なる。先にデプスを書いて描かないと、半透明の間、重なった所だけ二重に塗られて、縦の帯が出る。
                if (renderer.name is "CabinBedroomWall" or "KitchenWindows" or "KitchenTiles")
                {
                    Attach(renderer, true, -1, true);
                    continue;
                }
                // カーテンは、壁の面より手前にある。
                Attach(renderer, true, renderer.GetComponentsInParent<Transform>(true).Any(t => t.name.StartsWith("PFB_Curtain")) ? 1 : 0);
            }
            foreach (var renderer in cabin.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer.transform.IsChildOf(shell) || !renderer.enabled || renderer.name == "WindowSky" || IsHalo(renderer)) continue;
                // 壁に掛けた物は、壁と一緒に消す。sun は壁の裏から差し、壁は影を落とさないので、額や棚だけの影がベッドに落ちないように切る。
                var onWall = WallProps.Any(renderer.transform.name.StartsWith);
                if (onWall) renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                // 壁は、半透明の間はデプスを書かないので、壁より先に描くと、壁に塗られて見えない。
                Attach(renderer, onWall, onWall ? 1 : 0);
            }
            // 家具は、Fade モードの既定（デプスを書かない）だと、フェードの間に内側の面が透ける（布団の下の白いマットレスなど）ので、デプスを書く。
            // ベッドは、外側の布団から順に描く。アバターの半透明の服（ニーソックスと靴）が、ベッドのデプスで消えないように、服のあとに描く。
            foreach (var renderer in bed != null ? bed.GetComponentsInChildren<Renderer>(true) : Array.Empty<Renderer>())
            {
                Attach(renderer, false);
                renderer.sortingOrder = renderer.name.StartsWith("BedBlanket") ? 1 : renderer.name.StartsWith("BedPillow") ? 2 : 3;
            }
            bedroomCount++;
        }

        // ベッドの Renderer ごとに、同じメッシュでデプスだけを戻す子を付ける（RoomFaces.SetBedPresence）。
        static Renderer[] AddDepthResets(GameObject bed)
        {
            var path = $"{GeneratedDirectory}/DepthReset.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(Shader.Find("SrdCompanion/DepthReset") ?? throw new InvalidOperationException("SrdCompanion/DepthReset のシェーダーを読めない"));
                AssetDatabase.CreateAsset(material, path);
            }
            return bed.GetComponentsInChildren<MeshRenderer>(true).Select(source =>
            {
                var child = new GameObject("DepthReset") { layer = source.gameObject.layer };
                child.transform.SetParent(source.transform, false);
                var mesh = source.GetComponent<MeshFilter>().sharedMesh;
                child.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = child.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = Enumerable.Repeat(material, mesh.subMeshCount).ToArray();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                // ベッド（AttachFades の 1〜3）のあと、フェードの間のアバター（RoomFaces.AvatarSortingOrder）の前。
                renderer.sortingOrder = 4;
                renderer.enabled = false;
                return (Renderer)renderer;
            }).ToArray();
        }

        static int cabinShellCount;

        // ELF-MN1 の部屋の材質を、箱の手前の面で切るシェーダーの複製に差し替える。端末の画面の部屋は、元の材質のままにする。
        // SRD プラグインの Spatial Clipping を使わないのは、手前の面より前へ出たアバターと、持っている物も切るため。
        static void ClipAtFront(RoomFaces room)
        {
            var copies = new System.Collections.Generic.Dictionary<Material, Material>();
            Material Clipped(Material source)
            {
                if (source.shader.name is "SrdCompanion/DepthReset" or "SrdCompanion/StageCover" or "SrdCompanion/RoomUnlit") return source;
                if (copies.TryGetValue(source, out var existing)) return existing;
                var standard = source.shader.name == "Standard";
                var sprite = source.shader.name == "Sprites/Default";
                if (!standard && !sprite && source.shader.name != "Unlit/Texture") throw new InvalidOperationException($"部屋の材質 {source.name} のシェーダー {source.shader.name} を、箱の手前の面で切れない");
                var name = standard ? "SrdCompanion/RoomStandard" : "SrdCompanion/RoomUnlit";
                // シェーダーを替えると、材質の renderQueue は残らない。
                var copy = new Material(source) { shader = Shader.Find(name) ?? throw new InvalidOperationException($"{name} のシェーダーを読めない"), renderQueue = source.renderQueue };
                if (sprite)
                {
                    copy.SetFloat("_Tinted", 1f);
                    copy.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    copy.SetFloat("_ZWrite", 0f);
                    copy.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
                }
                AssetDatabase.CreateAsset(copy, $"{GeneratedDirectory}/RoomFront{copies.Count}.mat");
                return copies[source] = copy;
            }
            foreach (var renderer in room.GetComponentsInChildren<Renderer>(true)) renderer.sharedMaterials = renderer.sharedMaterials.Select(Clipped).ToArray();
            foreach (var (target, names) in room.GetComponentsInChildren<CabinFade>(true).Select(f => ((UnityEngine.Object)f, new[] { "originals", "fades" }))
                .Concat(room.GetComponentsInChildren<RoomInterior>(true).Select(i => ((UnityEngine.Object)i, new[] { "windowSkies" }))))
            {
                var serialized = new SerializedObject(target);
                foreach (var property in names.Select(serialized.FindProperty))
                    for (var i = 0; i < property.arraySize; i++)
                    {
                        var element = property.GetArrayElementAtIndex(i);
                        element.objectReferenceValue = Clipped((Material)element.objectReferenceValue);
                    }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            AddFloorUnder(room);
        }

        // 箱の下の辺は、アバターが立つ床（CabinFloorY）の高さにあり、映る床の面（BedroomFloorY）は、それより少し高い。パネルの下の辺を通る視線は、
        // 箱の手前の面より手前で床に当たるので、床をその面で切ると、下の辺に沿って空が映る。切った床の下を通った視線が当たるように、
        // 同じ床を、箱の下の辺より下にもう 1 枚置く。床だけを切らずに残さないのは、SrdFrontView が目のカメラを同じ面で切る間に、また欠けるため。
        const float FloorUnderDepth = 0.02f;
        static void AddFloorUnder(RoomFaces room)
        {
            var copies = new System.Collections.Generic.Dictionary<Material, Material>();
            Material Under(Material source)
            {
                if (copies.TryGetValue(source, out var existing)) return existing;
                // ほとんどが上の床に隠れるので、上の床のあとに描いて、隠れた分の塗りを省く。
                var copy = new Material(source) { renderQueue = source.renderQueue + 1 };
                AssetDatabase.CreateAsset(copy, $"{GeneratedDirectory}/FloorUnder{copies.Count}.mat");
                return copies[source] = copy;
            }
            foreach (var interior in room.GetComponentsInChildren<RoomInterior>(true))
                foreach (var source in interior.GetComponentsInChildren<MeshRenderer>(true).Where(r => r.name is "PFB_Building_Base" or "CabinExtension").ToArray())
                {
                    var under = new GameObject("CabinFloorUnder") { layer = source.gameObject.layer };
                    under.transform.SetParent(source.transform, false);
                    under.transform.position -= interior.transform.up * (FloorUnderDepth * interior.transform.lossyScale.y);
                    under.AddComponent<MeshFilter>().sharedMesh = source.GetComponent<MeshFilter>().sharedMesh;
                    var renderer = under.AddComponent<MeshRenderer>();
                    renderer.sharedMaterials = source.sharedMaterials.Select(Under).ToArray();
                    renderer.lightProbeUsage = source.lightProbeUsage;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                }
        }

        static RoomFaces AddRoom(SRD.Core.PortraitSRDManager srdManager)
        {
            // Presence は接続のときに作られる（SRDManagerBase の初期化が、マネージャーの子の Presence を探し、無ければ作る）ので、
            // ビルドのときは Presence のプロパティが空で、プレハブの子の Presence を名前で取る。
            var presence = srdManager.transform.Find("Presence") ?? throw new InvalidOperationException("SRD のプレハブに Presence がない");
            var room = InstantiateRoom(presence);
            ClipAtFront(room);
            // 部屋の光は、アバターに当てない（アバター（MToon）の見え方を変えない）。シーンの既定のライト（sun）は奥の低い
            // 角度から当たり、壁は影の側で暗く沈むので、壁から外す。見る人の側からの平行光は、左右の壁にはほとんど
            // 当たらず、奥の壁だけが白く飛んだ。壁の明るさは環境光（RoomFaces）で決め、上下の差だけをスポットで付ける。
            var wallLayer = LayerMask.NameToLayer(RoomLayer);
            if (wallLayer < 0) throw new InvalidOperationException($"レイヤー {RoomLayer} が ProjectSettings/TagManager.asset にない");
            var sun = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None).Single(l => l.type == LightType.Directional);
            sun.cullingMask &= ~(1 << wallLayer);
            // 床の影を淡くする（R1。レビューの範囲 0.3〜0.45 から）。仰角は変えない（アバターの MToon の陰の向きが変わる）。
            // Strength はアバターが受ける影も薄くするが、トゥーンの陰は変わらないことを、前後の比較で確認した。
            sun.shadowStrength = SunShadowStrength;
            AddTimeOfDay(sun, srdManager);
            AddOpaqueTarget(Camera.main);
            return room;
        }

        static void AddOpaqueTarget(Camera camera)
        {
            // Unity の GL クラスの文書の例が使う、組み込みのシェーダー。
            var material = new Material(Shader.Find("Hidden/Internal-Colored"));
            material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
            material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);
            material.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            material.SetInt("_ZWrite", 0);
            material.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
            AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/OpaqueTarget.mat");
            Set(camera.gameObject.AddComponent<OpaqueTarget>(), ("material", material));
        }

        static void AddTimeOfDay(Light sun, SRD.Core.PortraitSRDManager srdManager)
        {
            // 光は端末の時刻で変える（Item 86 の 3）。sun の向きは変えない。
            // 窓の外の空は、FarlandSkies の CloudyCrown の 6 面のスカイボックスを、各カメラの Skybox コンポーネントで背景にする。
            // RenderSettings.skybox は、アバターの環境光（Skybox から求める）が時刻で変わるので使わない。
            var skyboxes = new[] { Camera.main }.Concat(srdManager.GetComponentsInChildren<Camera>(true).Where(c => c.name is "WatcherCamera" or "LeftEyeCamera" or "RightEyeCamera"))
                .Select(c =>
                {
                    c.clearFlags = CameraClearFlags.Skybox;
                    // GetComponent は、無いと、エディタでは == null が真の別のオブジェクトを返すので、?? では足せない。
                    return c.gameObject.TryGetComponent<Skybox>(out var existing) ? existing : c.gameObject.AddComponent<Skybox>();
                }).ToArray();
            var skies = SkyNames.Select(n => AssetDatabase.LoadAssetAtPath<Material>($"{SkyDirectory}{n}/CloudyCrown_{n.Substring(3)}.mat")
                ?? throw new InvalidOperationException($"空のマテリアル {n} を読めない")).ToArray();
            Debug.Log($"[SceneBuilder] 空を背景にするカメラ {skyboxes.Length} 台（欠け {skyboxes.Count(k => k == null)}）: {string.Join("、", skyboxes.Where(k => k != null).Select(k => k.name))}");
            var rooms = UnityEngine.Object.FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var skybox in skyboxes) Set(skybox.gameObject.AddComponent<SkyBeforeBed>(), ("rooms", rooms));
            var timeOfDay = sun.gameObject.AddComponent<TimeOfDayLight>();
            var skyBlend = new Material(Shader.Find("SrdCompanion/SkyBlend") ?? throw new InvalidOperationException("SrdCompanion/SkyBlend のシェーダーを読めない"));
            AssetDatabase.CreateAsset(skyBlend, $"{GeneratedDirectory}/SkyBlend.mat");
            Set(timeOfDay, ("skyBlend", skyBlend), ("sun", sun), ("skyboxes", skyboxes), ("skies", skies), ("screen", UnityEngine.Object.FindFirstObjectByType<CompanionScreen>(FindObjectsInactive.Include) ?? throw new InvalidOperationException("CompanionScreen が無い")));
            UnityEventTools.AddPersistentListener(UnityEngine.Object.FindFirstObjectByType<AvatarBootstrap>().AvatarReady, timeOfDay.SetupAvatar);
        }

        internal const float SeatTurnTowardViewer = 45f;
        // VRSuya の「VRChat AFK 3種セット」（素材リポジトリの booth/。assets.txt が要る物だけを写す）。
        const string AfkDirectory = "Assets/VRSuya/AFK";

        // 机と椅子のモック（Item 62）。素材を選ぶ前なので、Unity の Cube（マニュアル「Primitive and placeholder objects」）で作り、
        // 寸法を IKEA の製品ページの値に合わせる。机は TORALD（幅 0.65 m、奥行 0.40 m、高さ 0.75 m、天板の下の空き 0.65 m）、
        // 椅子は ADDE（座面の高さ 0.45 m、座面の奥行 0.34 m、幅 0.39 m、高さ 0.77 m）。脚と板の太さ（0.03〜0.04 m）は、製品の寸法に
        // 無いモックの値である。子の座標は m で、家具の根から +X に椅子、机の順に並べ、椅子は机を向く。根の位置は、接続のときに
        // SrdViewSpaceFit が決める。Room.prefab の子にしないのは、部屋が箱（Presence）に付いて動くのに対し、家具は世界に
        // 固定し、座る身振りの間に箱のほうを家具へ移すためである。
        static (Transform furniture, Transform seatPoint) AddFurniture(Settings settings)
        {
            var layer = LayerMask.NameToLayer(FurnitureLayer);
            if (layer < 0) throw new InvalidOperationException($"レイヤー {FurnitureLayer} が ProjectSettings/TagManager.asset にない");
            var furniture = new GameObject("Furniture").transform;
            if (AvatarProfile.Parse(settings.Profile.text).Sequences.Any(a => a.seated))
                return (furniture, AddSeatPoint(furniture, layer));
            var chair = Child(furniture, "Chair", layer);
            Cube(chair, "Seat", new Vector3(0.3f, 0.435f, 0f), new Vector3(0.34f, 0.03f, 0.39f), layer);
            Cube(chair, "Back", new Vector3(0.145f, 0.61f, 0f), new Vector3(0.03f, 0.32f, 0.39f), layer);
            foreach (var (name, x, z) in new[] { ("LegBL", 0.145f, -0.18f), ("LegBR", 0.145f, 0.18f), ("LegFL", 0.455f, -0.18f), ("LegFR", 0.455f, 0.18f) })
                Cube(chair, name, new Vector3(x, 0.21f, z), new Vector3(0.03f, 0.42f, 0.03f), layer);
            // 座面の中ほどの真下の床。向きは机の方向（+X）。Item 64 の AvatarSeat が、ParentConstraint の source にする。床に置くのは、
            // 座るクリップの腰の高さ（Root Transform Position (Y) の Based Upon Original）を、そのまま座面の高さに当てるためである。
            var seatPoint = Child(chair, "SeatPoint", layer);
            seatPoint.SetLocalPositionAndRotation(new Vector3(0.3f, 0f, 0f), Quaternion.Euler(0f, 90f, 0f));
            var desk = Child(furniture, "Desk", layer);
            Cube(desk, "Top", new Vector3(0.67f, 0.7f, 0f), new Vector3(0.4f, 0.1f, 0.65f), layer);
            foreach (var (name, x, z) in new[] { ("LegNL", 0.49f, -0.305f), ("LegNR", 0.49f, 0.305f), ("LegFL", 0.85f, -0.305f), ("LegFR", 0.85f, 0.305f) })
                Cube(desk, name, new Vector3(x, 0.325f, z), new Vector3(0.04f, 0.65f, 0.04f), layer);
            // 椅子と机を、SeatPoint の真上を軸に、見る人の側（家具の根の +Z。立っているアバターが向く側）へ SeatTurnTowardViewer 度
            // 回す。家具の根の +X（横）を向いて座ると、ELF-MN1 でも端末の画面でも、見る人には横顔か後頭部しか映らなかった
            // （croaker の見た目のレビュー）。角度は App Store の gogh の掲載の 1 枚目（斜め前から、顔と両手とキーボードを撮る）に
            // 合わせた値で、既製品の既定値ではない。
            var turn = Child(furniture, "Turn", layer);
            turn.localPosition = seatPoint.localPosition;
            chair.SetParent(turn, true);
            desk.SetParent(turn, true);
            turn.localRotation = Quaternion.Euler(0f, -SeatTurnTowardViewer, 0f);
            return (furniture, seatPoint);
        }

        // VRSuya の「VRChat AFK 3種セット」の、アバター別の配置のプレハブを置き、このプロジェクトで描けるように整える。作業のモードの
        // 作業のモードの家具と、寝るモードの抱き枕（AddProp）が使う。
        static (GameObject afk, string path) InstantiateAfk(string avatarName, int layer, string prefabPath = null)
        {
            var path = string.IsNullOrEmpty(prefabPath) ? $"{AfkDirectory}/Prefab/VRSuya_AFK_Modular_{avatarName}.prefab" : prefabPath;
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path)
                ?? throw new InvalidOperationException($"VRSuya の家具のプレハブ {path} を読めない（assets.txt と素材リポジトリの booth/）");
            var afk = (GameObject)PrefabUtility.InstantiatePrefab(prefab);
            PrefabUtility.UnpackPrefabInstance(afk, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            foreach (var t in afk.GetComponentsInChildren<Transform>(true))
            {
                // VRChat の SDK と Modular Avatar のコンポーネントは、このプロジェクトに無い（スクリプトが見つからない）。
                GameObjectUtility.RemoveMonoBehavioursWithMissingScript(t.gameObject);
                t.gameObject.layer = layer;
            }
            foreach (var renderer in afk.GetComponentsInChildren<Renderer>(true))
            {
                // 環境光は、RoomFaces.LightFurniture が床と同じ値を渡す。
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
                // プレハブの SkinnedMeshRenderer の bounds は 2 m 角で、座る範囲（MeasureSeated）を大きく数えた。メッシュの bounds にする。
                if (renderer is SkinnedMeshRenderer skinned && skinned.sharedMesh != null) skinned.localBounds = skinned.sharedMesh.bounds;
            }
            return (afk, path);
        }

        // VRSuya のプレハブから、子のモードの木（寝るモードの抱き枕 Sleeping。Item 69。作業のモードの机、椅子、ノートパソコン
        // Working。Item 64）だけを取り出す。VRChat では、VRSuya の家具のクリップ（*_Object）は、モードの木をアバターの根からの
        // パスで動かす。そこで、AvatarBootstrap が、アバターの Animator にコントローラーを設定する前に、木をアバターのルートの
        // 直下に置き、AnimatorBuilder の同期レイヤーで動かす。位置と向きは、プレハブの根（VRChat ではアバターの根）に対する値のまま。
        // 無効にしておき、家具のクリップが有効にする。
        public static GameObject AddProp(string avatarName, int layer, string root, string prefab = null, bool? startActive = null, bool wholePrefab = false)
        {
            var prop = InstantiateProp(avatarName, layer, root, prefab, startActive, wholePrefab);
            // 抱き枕のマテリアルは、FBX（VRSuya_AFK_Model_Dakimakura.fbx）の .meta の externalObjects が GUID で指す .mat である。
            // CI が復元する Library のキャッシュに、.mat が無かったときにインポートした FBX が残っていると、.mat が増えても
            // Unity は FBX を再インポートせず、マテリアルが null のままになった（run 50240548373）。そのときは、FBX を
            // 再インポートしてから置き直す。
            var stale = MissingMaterialModels(prop);
            if (stale.Length > 0)
            {
                foreach (var model in stale)
                {
                    Debug.Log($"[SRD] 家具（{root}）のマテリアルが無いので、{model} を再インポートする");
                    AssetDatabase.ImportAsset(model, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                }
                UnityEngine.Object.DestroyImmediate(prop);
                prop = InstantiateProp(avatarName, layer, root, prefab, startActive, wholePrefab);
            }
            // 家具のマテリアルとテクスチャは、CI が素材リポジトリからコピーする。欠けると家具が描けないので、ビルドを止める。
            // テクスチャは抱き枕でだけ見る。作業のモードのノートパソコンの画面（VRSuya_AFK_Notebook_Screen_Black.mat など）は、
            // VRSuya の .mat のまま _MainTex が無い。
            foreach (var renderer in prop.GetComponentsInChildren<Renderer>(true))
                foreach (var material in renderer.sharedMaterials)
                    if (material == null || (root == TexturedPropRoot && material.mainTexture == null))
                        throw new InvalidOperationException($"家具（{root}）の {renderer.name} のマテリアル {material?.name ?? "（無し）"} にテクスチャが無い（assets.txt と素材リポジトリの booth/）");
            return prop;
        }

        static GameObject InstantiateProp(string avatarName, int layer, string root, string prefab, bool? startActive, bool wholePrefab)
        {
            var (afk, path) = InstantiateAfk(avatarName, layer, prefab);
            Transform prop;
            if (wholePrefab)
            {
                // 読書の本（Book_Red.prefab）とゲーム機（Console.prefab）は、プレハブの根そのものが家具の木である。
                prop = afk.transform;
                prop.name = root;
                prop.SetParent(null, false);
                // Book_Red.prefab の Emote は、VRChat のメニューのプレハブ（assets.txt に写さない）への参照で、アプリでは使わない。
                foreach (var emote in prop.Cast<Transform>().Where(c => c.name.StartsWith("Emote")).ToArray()) UnityEngine.Object.DestroyImmediate(emote.gameObject);
                // 本の FBX の根の Animator は、Controller が設定されていない。アバターの Animator が動かす木の中に、別の Animator を残さない。
                foreach (var animator in prop.GetComponentsInChildren<Animator>(true)) UnityEngine.Object.DestroyImmediate(animator);
            }
            else
            {
                prop = afk.transform.Find(root)
                    ?? throw new InvalidOperationException($"VRSuya の家具のプレハブ {path} に {root} がない");
                prop.SetParent(null, false);
                UnityEngine.Object.DestroyImmediate(afk);
            }
            // 木のルート（VRSuya の VRChat AFK 3種セットの Working など）は、無効にしておき、家具のクリップが有効にする。
            // prefab を指定した木（phone の RightHand と Offset）は、ルートに IsActive の曲線が無く、子のスマホとビーズクッションが
            // プレハブの時点で無効なので、ルートはプレハブのまま有効にする。
            prop.gameObject.SetActive(startActive ?? !string.IsNullOrEmpty(prefab));
            return prop.gameObject;
        }

        // 小物の木の中で、Intro の家具のクリップが m_IsActive を動かすノード（sleep の Sleeping/Offset/Dakimakura）を、そのクリップの
        // 最初のキーの値にして置く。遷移元の状態（待機、phone の Outro）のクリップには、そのノードの曲線が無く、Write Defaults の
        // 既定値（シーンに置いた値。プレハブの 1）になるので、遷移の間（enter の 0.5 秒）、遷移元の 1 が混ざり、抱き枕が床の上に出た（Item 88）。
        static void ApplyIntroActiveStates(GameObject prop, string root, AvatarProfile.Activity activity)
        {
            if (string.IsNullOrEmpty(activity.introObject)) return;
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(activity.introObject);
            if (clip == null) return;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(GameObject) && b.propertyName == "m_IsActive" && b.path.StartsWith(root + "/")))
            {
                var node = prop.transform.Find(binding.path.Substring(root.Length + 1));
                var keys = AnimationUtility.GetEditorCurve(clip, binding).keys;
                if (node == null || keys.Length == 0) continue;
                node.gameObject.SetActive(keys[0].value != 0f);
                Debug.Log($"[SceneBuilder] {binding.path} を、{activity.id} の Intro の最初の値 {keys[0].value} で置いた");
            }
        }

        // 小物の木の中のノードの大きさを、Intro の家具のクリップの最初の値にして置く。ApplyIntroActiveStates と同じく、シーンに置いた値が
        // 遷移の間に混ざる。プレハブの 1 のままだと、work では、Intro で 0 から大きくなる机が、入る遷移の始めから出て、体を横切った（Item 88）。
        static void ApplyIntroScales(GameObject prop, string root, AvatarProfile.Activity activity)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(activity.introObject);
            foreach (var group in AnimationUtility.GetCurveBindings(clip).Where(b => b.propertyName.StartsWith("m_LocalScale.") && b.path.StartsWith(root + "/")).GroupBy(b => b.path))
            {
                var node = prop.transform.Find(group.Key.Substring(root.Length + 1));
                if (node == null) continue;
                var scale = node.localScale;
                foreach (var binding in group) scale["xyz".IndexOf(binding.propertyName[^1])] = AnimationUtility.GetEditorCurve(clip, binding).Evaluate(0f);
                node.localScale = scale;
            }
        }

        // 食べるお菓子の判定（SnackBite）を置く。クリップ（Stage0〜3、Refill、Kind_*）の m_IsActive と m_LocalScale の値を、お菓子の木からの
        // パスで読み出して渡す。付属の「？？？」（Party）の木（Party と Sound）は使わないので、木から外す。
        static SnackBite AddSnack(GameObject avatar, Settings settings, AvatarProfile.Activity def, AvatarActivity activity, GameObject prop)
        {
            foreach (var unused in new[] { "Party", "Sound" })
            {
                var node = prop.transform.Find(unused);
                if (node != null) UnityEngine.Object.DestroyImmediate(node.gameObject);
            }
            SnackBite.Form Form(string clipPath)
            {
                var clip = AnimatorBuilder.LoadObject(clipPath);
                var tracks = new System.Collections.Generic.List<SnackBite.Track>();
                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    // クリップのパスは、付属のプレハブの根（Gimmick_Sweets）からで、お菓子の木はその子の Sweets である。
                    var relative = binding.path == prop.name ? "" : binding.path.StartsWith(prop.name + "/") ? binding.path.Substring(prop.name.Length + 1) : null;
                    if (relative == null) continue;
                    SnackBite.Property? property = null;
                    if (binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive") property = SnackBite.Property.Active;
                    else if (binding.type == typeof(Transform) && binding.propertyName == "m_LocalScale.x") property = SnackBite.Property.ScaleX;
                    else if (binding.type == typeof(Transform) && binding.propertyName == "m_LocalScale.y") property = SnackBite.Property.ScaleY;
                    else if (binding.type == typeof(Transform) && binding.propertyName == "m_LocalScale.z") property = SnackBite.Property.ScaleZ;
                    if (property == null) continue;
                    if (relative.Length > 0 && prop.transform.Find(relative) == null) throw new InvalidOperationException($"食べるお菓子のクリップ {clip.name} のパス {binding.path} が、お菓子の木に無い");
                    tracks.Add(new SnackBite.Track { path = relative, property = property.Value, value = AnimationUtility.GetEditorCurve(clip, binding).Evaluate(clip.length) });
                }
                Debug.Log($"[SceneBuilder] 食べるお菓子のクリップ {clip.name}: 値 {tracks.Count} 個");
                return new SnackBite.Form { name = clip.name, tracks = tracks.ToArray() };
            }
            var snack = def.snack;
            var stages = snack.stages.Select(Form).ToArray();
            SnackCut.Apply(prop, snack.kinds);
            ShadeSnack(prop);
            AddSnackBowl(prop, snack);
            var bite = avatar.AddComponent<SnackBite>();
            Set(bite, ("activity", activity), ("profile", settings.Profile));
            bite.Configure(
                stages,
                Form(snack.refill),
                snack.kinds.Select(k => new SnackBite.Kind { name = k.name, form = Form(k.clip), receiver = k.receiver, radius = k.radius, height = k.height }).ToArray());
            return bite;
        }

        // 付属のおかわりは、手の中で小さい状態から膨らむ演出（Refill のクリップ）で、新しいお菓子を取る動作が無い。体の後ろで持ち替えると、
        // 食べるたびにお菓子を隠すように見えた（Item 88）。膝の上の器から取る。器の中身は、手に持つお菓子と同じメッシュにする。
        static void AddSnackBowl(GameObject prop, AvatarProfile.Snack snack)
        {
            var renderer = prop.GetComponentInChildren<SkinnedMeshRenderer>(true);
            var layer = renderer.gameObject.layer;
            var bowl = new GameObject(snack.bowl).transform;
            bowl.SetParent(prop.transform, false);
            AddRoomProp("Bowl", bowl, layer);
            // Standard シェーダー用の複製（AttachFades）で描くと、消え始めたフレームで、お菓子の色と陰影が変わる。
            // lilToon.Editor の SetupMaterialWithRenderingMode は、自動参照の対象外なので呼べない。その Transparent と同じ値を設定する。
            var fade = new Material(renderer.sharedMaterial) { shader = Shader.Find("Hidden/lilToonTransparent"), renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent + 1 };
            fade.SetOverrideTag("RenderType", "TransparentCutout");
            fade.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
            fade.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            fade.SetInt("_ZWrite", 1);
            // 不透明用の 0.5 のままだと、不透明度が 0.5 を下回る間は描かれず、フェードの途中で 1 フレームで消える。0.001 は lilToon のインスペクターの値。
            fade.SetFloat("_Cutoff", 0.001f);
            AssetDatabase.CreateAsset(fade, GeneratedDirectory + "/SnackFade.mat");
            var rest = new GameObject(SnackBite.RestName, typeof(MeshFilter), typeof(MeshRenderer)) { layer = layer };
            rest.transform.SetParent(bowl, false);
            rest.GetComponent<MeshRenderer>().sharedMaterial = renderer.sharedMaterial;
            foreach (var kind in snack.kinds)
            {
                var whole = SnackCut.Whole(renderer, kind.name);
                var pieces = AddSnackPieces(bowl, kind.name, whole, kind.pieces.Skip(1).ToArray(), renderer);
                AddSnackPieces(pieces, SnackBite.NextName, whole, kind.pieces.Take(1).ToArray(), renderer);
                UnityEngine.Object.DestroyImmediate(whole);
            }
            foreach (var part in bowl.GetComponentsInChildren<Renderer>(true))
            {
                var original = part.sharedMaterials;
                part.gameObject.AddComponent<CabinFade>().Setup(part, original, original.Select(m => m == renderer.sharedMaterial ? fade : FadeMaterial(m, "SnackBowlFade")).ToArray(), false, 0, true);
            }
        }

        static Transform AddSnackPieces(Transform parent, string name, Mesh whole, AvatarProfile.SnackPiece[] places, SkinnedMeshRenderer source)
        {
            var mesh = new Mesh { name = $"SnackBowl_{parent.name}_{name}" };
            mesh.CombineMeshes(places.Select(p => new CombineInstance { mesh = whole, transform = Matrix4x4.TRS(p.position, Quaternion.Euler(p.rotation), Vector3.one) }).ToArray());
            AssetDatabase.CreateAsset(mesh, $"{GeneratedDirectory}/{mesh.name}.asset");
            var node = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer)) { layer = source.gameObject.layer };
            node.transform.SetParent(parent, false);
            node.GetComponent<MeshFilter>().sharedMesh = mesh;
            node.GetComponent<MeshRenderer>().sharedMaterial = source.sharedMaterial;
            return node.transform;
        }

        // 付属のマテリアル（lilToon）は影を使わない設定で、白い大福が、陰影の無い平らな円に見える。素材のファイルは変えず、複製で影を使う。
        // 影の色は、lilToon の既定が紫で、白い生地が青く沈む。アバターの光は奥から当たり、見える側はほとんど影になるので、白に近い色にする。
        static void ShadeSnack(GameObject prop)
        {
            var renderer = prop.GetComponentInChildren<SkinnedMeshRenderer>(true);
            var material = new Material(renderer.sharedMaterial);
            material.SetFloat("_UseShadow", 1f);
            material.SetFloat("_ShadowBorder", 0.6f);
            material.SetFloat("_ShadowBlur", 0.4f);
            material.SetColor("_ShadowColor", new Color(0.94f, 0.91f, 0.92f));
            material.SetFloat("_Shadow2ndBorder", 0.35f);
            material.SetFloat("_Shadow2ndBlur", 0.4f);
            material.SetColor("_Shadow2ndColor", new Color(0.82f, 0.78f, 0.80f));
            AssetDatabase.CreateAsset(material, GeneratedDirectory + "/Snack.mat");
            renderer.sharedMaterial = material;
            // 付属のかけら（Particles/Standard Unlit）は光を受けず、夜の部屋で光る粒に見える。Particles/Standard Surface は、奥からの光で昼に黒い粒になる。
            // お菓子の本体や肌と同じ明るさになるよう、同じ lilToon にする。
            var crumb = new Material(Shader.Find("Hidden/lilToonCutout")) { mainTexture = SnackCrumb(prop.GetComponentInChildren<ParticleSystemRenderer>(true).sharedMaterial.mainTexture) };
            crumb.SetColor("_Color", new Color(1f, 0.94f, 0.84f));
            AssetDatabase.CreateAsset(crumb, GeneratedDirectory + "/SnackCrumb.mat");
            foreach (var crumbs in prop.GetComponentsInChildren<ParticleSystem>(true))
            {
                var sheet = crumbs.textureSheetAnimation;
                sheet.enabled = false;
                crumbs.GetComponent<ParticleSystemRenderer>().sharedMaterial = crumb;
            }
        }

        // 付属のかけらのテクスチャーは、1 枚に 4 色を 2 列 2 行で並べてある。かけらは画面で 2 px ほどになり、縮小したミップマップで
        // 隣の焦げ茶が混ざって、肌の上でほくろに見える。Texture Sheet Animation でコマを選んでも混ざるので、白いコマ（右下）だけを切り出す。
        static Texture2D SnackCrumb(Texture source)
        {
            var sheet = new Texture2D(2, 2);
            sheet.LoadImage(System.IO.File.ReadAllBytes(AssetDatabase.GetAssetPath(source)));
            var (width, height) = (sheet.width / 2, sheet.height / 2);
            var pixels = sheet.GetPixels(width, 0, width, height);
            UnityEngine.Object.DestroyImmediate(sheet);
            var opaque = pixels.Where(c => c.a > 0.99f).ToArray();
            var fill = opaque.Aggregate(Color.clear, (sum, c) => sum + c) / opaque.Length;
            for (var i = 0; i < pixels.Length; i++)
                if (pixels[i].a < 0.99f) pixels[i] = new Color(fill.r, fill.g, fill.b, pixels[i].a);
            var crumb = new Texture2D(width, height, TextureFormat.RGBA32, true) { name = "SnackCrumb", wrapMode = TextureWrapMode.Clamp };
            crumb.SetPixels(pixels);
            crumb.Apply(true);
            AssetDatabase.CreateAsset(crumb, GeneratedDirectory + "/SnackCrumb.asset");
            return crumb;
        }

        // tools/modeling で作った部屋の小物のプレハブ。
        static GameObject LoadRoomProp(string name) => AssetDatabase.LoadAssetAtPath<GameObject>($"{RoomPropImport.Directory}/{name}/{name}.prefab")
            ?? throw new InvalidOperationException($"部屋の小物 {name} のプレハブが {RoomPropImport.Directory} に無い");

        static void AddRoomProp(string name, Transform parent, int layer)
        {
            var prop = (GameObject)PrefabUtility.InstantiatePrefab(LoadRoomProp(name), parent);
            foreach (var renderer in prop.GetComponentsInChildren<Renderer>(true))
            {
                renderer.gameObject.layer = layer;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
            }
        }

        // レベルが上がると仕事の机に出す小物（WorkUnlocks）。位置は、机のメッシュの天板の上（右、奥、m）。
        static readonly (string id, string prop, float x, float z, float yaw, float scale)[] DeskItems =
        {
            ("clock", "AlarmClock", 0f, 0.165f, 0f, 0.8f),
            ("elephant", "Elephant", -0.29f, 0.16f, 0f, 1f),
            ("duck", "RubberDuck", -0.15f, 0.17f, 0f, 0.25f),
        };

        const string ContactShadow = "Contact";

        // sun の影は斜めに落ち、強さも 0.4（SunShadowStrength）なので、小さな物は机から浮いて見える。物の真下に、丸くぼけた影の板を敷く
        // （Unity の Standard Assets の Blob Shadow と同じ方式。Projector は受ける面をもう 1 回描くので使わない）。
        const float ContactShadowAlpha = 0.45f, ContactShadowSpread = 1.4f;

        static Material ContactShadowMaterial(string name = "ContactShadow", float alpha = ContactShadowAlpha)
        {
            // 物の底の範囲は同じ濃さにし、その外側だけをぼかす。
            const int size = 64;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            texture.SetPixels(Enumerable.Range(0, size * size).Select(i =>
            {
                var radius = new Vector2(i % size + 0.5f - size / 2f, i / size + 0.5f - size / 2f).magnitude / (size / 2f);
                return new Color(1f, 1f, 1f, Mathf.SmoothStep(1f, 0f, Mathf.InverseLerp(0.35f, 1f, radius)));
            }).ToArray());
            texture.Apply();
            AssetDatabase.CreateAsset(texture, $"{GeneratedDirectory}/{name}Texture.asset");
            var material = new Material(Shader.Find("Sprites/Default")) { mainTexture = texture, color = new Color(0f, 0f, 0f, alpha) };
            AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/{name}.mat");
            return material;
        }

        static Renderer AddContactShadow(Transform item, Material material)
        {
            var body = item.GetComponentsInChildren<MeshFilter>(true).Select(f => f.sharedMesh.bounds).OrderByDescending(b => b.size.y).First();
            var shadow = new GameObject(ContactShadow, typeof(MeshFilter), typeof(MeshRenderer)) { layer = item.GetComponentInChildren<Renderer>(true).gameObject.layer };
            shadow.transform.SetParent(item, false);
            // 机の面と重なってちらつかないよう、1 mm 浮かせる。
            shadow.transform.localPosition = new Vector3(body.center.x, 0.001f / item.localScale.y, body.center.z);
            shadow.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            shadow.transform.localScale = new Vector3(body.size.x, body.size.z, 1f) * ContactShadowSpread;
            shadow.GetComponent<MeshFilter>().sharedMesh = Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            var renderer = shadow.GetComponent<MeshRenderer>();
            (renderer.sharedMaterial, renderer.shadowCastingMode, renderer.receiveShadows) = (material, UnityEngine.Rendering.ShadowCastingMode.Off, false);
            return renderer;
        }

        static IEnumerable<Transform> AddDeskItems(GameObject workProp)
        {
            var desk = workProp.GetComponentsInChildren<SkinnedMeshRenderer>(true).First(r => r.name == "Desk");
            var contact = ContactShadowMaterial();
            foreach (var (id, name, x, z, yaw, scale) in DeskItems)
            {
                AddRoomProp(name, desk.transform, desk.gameObject.layer);
                var item = desk.transform.GetChild(desk.transform.childCount - 1);
                item.name = "Desk_" + id;
                var bounds = desk.sharedMesh.bounds;
                item.localPosition = new Vector3(bounds.center.x + x, bounds.max.y, bounds.center.z + z);
                item.localRotation = Quaternion.Euler(0f, yaw, 0f);
                item.localScale = Vector3.one * scale;
                if (id == "clock") Set(item.gameObject.AddComponent<DeskClock>(), ("hourHand", item.Find("HourHand")), ("minuteHand", item.Find("MinuteHand")), ("secondHand", item.Find("SecondHand")));
                AddContactShadow(item, contact);
                yield return item;
            }
        }

        static void ReplaceMesh(GameObject prop, string rendererName, string propName)
        {
            var target = prop.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == rendererName)
                ?? throw new InvalidOperationException($"家具（{prop.name}）に {rendererName} の SkinnedMeshRenderer が無い");
            var source = LoadRoomProp(propName);
            target.sharedMesh = source.GetComponentInChildren<MeshFilter>().sharedMesh;
            target.sharedMaterials = source.GetComponentInChildren<MeshRenderer>().sharedMaterials;
            target.localBounds = target.sharedMesh.bounds;
        }

        // マテリアルの枠が null の Renderer について、メッシュを持つモデル（FBX）のパスを返す。
        static string[] MissingMaterialModels(GameObject prop) => prop.GetComponentsInChildren<Renderer>(true)
            .Where(r => r.sharedMaterials.Any(m => m == null))
            .Select(r => r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh)
            .Where(mesh => mesh != null)
            .Select(AssetDatabase.GetAssetPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct()
            .ToArray();

        // 座る身振り（IMERIS.json の seated）があれば、Cube のモックの代わりに、VRSuya の「VRChat AFK 3種セット」の、アバター別の
        // 配置のプレハブ（机、椅子、ノートパソコン。Offset の位置と大きさは、VRSuya がそのアバターに合わせてある）を使う（Item 64）。
        // 座るクリップは、このプレハブの机と椅子に合わせて作られていて、Cube の机と椅子では体が座面から約 0.3 m 浮いた。
        // 家具の木（Working）は、AddProp がアバターのルートの直下に置き、同期レイヤーで動かす。ここでは、座る位置の SeatPoint
        // （プレハブの根。VRChat ではアバターの根に重なる位置）だけを置き、見る人の側（家具の根の +Z）へ SeatTurnTowardViewer 度向ける。
        static Transform AddSeatPoint(Transform furniture, int layer)
        {
            var seatPoint = Child(furniture, "SeatPoint", layer);
            seatPoint.SetLocalPositionAndRotation(new Vector3(0.3f, 0f, 0f), Quaternion.Euler(0f, 90f - SeatTurnTowardViewer, 0f));
            return seatPoint;
        }

        // 椅子の座面を、UniVRM の SpringBone の Collider（VRMSpringBoneColliderGroup）にする。座っている間、アバターの
        // VRMSpringBone（エプロンの帯、スカートなど）が座面を突き抜けていた（Item 64 の見た目のレビュー）。VRSuya の椅子には、
        // VRChat の PhysBone の Collider が無い（プレハブにあるのは床の平面だけ）。UniVRM 0.x の Collider は球だけなので、
        // 座面の板（椅子のメッシュの上面から縁の下端まで）を、板の厚みを直径にした球を並べて埋める。球の上端は、その位置の
        // 座面の上面に合わせる。
        static void AddSeatCollider(GameObject afk)
        {
            var chair = afk.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.name == "Chair" && r.sharedMesh != null)
                ?? throw new InvalidOperationException("VRSuya の家具のプレハブに、椅子（Chair）の SkinnedMeshRenderer が無い");
            // 骨の無い SkinnedMeshRenderer の頂点は、Renderer の Transform の座標である。
            var points = chair.sharedMesh.vertices.Select(chair.transform.TransformPoint).ToArray();
            var top = points.Max(p => p.y);
            // 座面は前後に傾いているので、最も高い所の平均を軸にすると、片側へ寄る。上部の外形の中心を軸にする。
            var upper = points.Where(p => p.y > top - 0.1f).ToArray();
            var axis = new Vector3((upper.Min(p => p.x) + upper.Max(p => p.x)) / 2f, 0f, (upper.Min(p => p.z) + upper.Max(p => p.z)) / 2f);
            float Radial(Vector3 p) => Vector2.Distance(new Vector2(p.x, p.z), new Vector2(axis.x, axis.z));
            var seatRadius = upper.Max(Radial);
            var rim = points.Where(p => Radial(p) > seatRadius * 0.95f).ToArray();
            var thickness = top - rim.Min(p => p.y);
            var radius = thickness / 2f;
            var colliders = new System.Collections.Generic.List<VRMSpringBoneColliderGroup.SphereCollider>();
            var group = new GameObject("SeatCollider") { layer = afk.layer }.transform;
            group.SetParent(chair.transform, false);
            var scale = Mathf.Max(group.lossyScale.x, group.lossyScale.y, group.lossyScale.z);
            var steps = Mathf.FloorToInt(seatRadius / radius);
            for (var i = -steps; i <= steps; i++)
                for (var j = -steps; j <= steps; j++)
                {
                    var (x, z) = (i * radius, j * radius);
                    if (new Vector2(x, z).magnitude > seatRadius - radius * 0.5f) continue;
                    // 座面は中央が盛り上がっているので、球の上端を、その位置の座面の上面（近くの頂点の最も高い点）に合わせる。
                    var at = new Vector2(axis.x + x, axis.z + z);
                    var surface = points.Where(p => Vector2.Distance(new Vector2(p.x, p.z), at) < radius).Select(p => p.y).DefaultIfEmpty(top).Max();
                    var world = new Vector3(at.x, surface - radius, at.y);
                    colliders.Add(new VRMSpringBoneColliderGroup.SphereCollider { Offset = group.InverseTransformPoint(world), Radius = radius / scale });
                }
            group.gameObject.AddComponent<VRMSpringBoneColliderGroup>().Colliders = colliders.ToArray();
            Debug.Log($"[SRD] 座面の Collider: 上面 {top:F3} m、半径 {seatRadius:F3} m、厚み {thickness:F3} m、球 {colliders.Count} 個（半径 {radius:F3} m）");
        }

        static Transform Child(Transform parent, string name, int layer)
        {
            var child = new GameObject(name) { layer = layer }.transform;
            child.SetParent(parent, false);
            return child;
        }

        static void Cube(Transform parent, string name, Vector3 position, Vector3 size, int layer)
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            // 当たり判定は使わない。
            UnityEngine.Object.DestroyImmediate(cube.GetComponent<Collider>());
            cube.name = name;
            cube.layer = layer;
            cube.transform.SetParent(parent, false);
            cube.transform.localPosition = position;
            cube.transform.localScale = size;
            // 環境光は、RoomFaces.LightFurniture が床と同じ値を渡す。
            cube.GetComponent<Renderer>().lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.CustomProvided;
        }

        // ELF-MN1 と端末の画面に合わせるアバターの範囲を、ビルドのたびに、そのビルドの VRM で数える。実行時と同じく UniVRM の
        // VrmUtility で読み、アバターごとの設定（ツノと羽を隠す）を当ててから、SrdViewSpaceFit.MeasureAnimation で立っている範囲を
        // 数える。Intro、Loop、Outro のあるアクティビティ（Item 74）は、SrdViewSpaceFit.MeasureSeated で、全部の範囲と Loop の範囲を
        // 別に数える。seated のものは椅子に座らせて家具の根の座標で、ほかはアバターのルートの座標で数える。
        sealed class Measured
        {
            public Bounds Extent;
            public string[] Ids = Array.Empty<string>();
            public Bounds[] Extents = Array.Empty<Bounds>();
            public Bounds[] LoopExtents = Array.Empty<Bounds>();
            public bool[] Seated = Array.Empty<bool>();
            public float[] FramingWidth = Array.Empty<float>();
            public float[] FramingTop = Array.Empty<float>();
            public Bounds[] PropLoopExtents = Array.Empty<Bounds>();
            public SrdViewSpaceFit.FramingPoints StandPoints;
            public SrdViewSpaceFit.FramingPoints[] Points = Array.Empty<SrdViewSpaceFit.FramingPoints>();
            public string[] Postures = Array.Empty<string>();
            // 寝るアクティビティ（lying）の id と、体の中心と、ベッドの向き（AvatarPlacement のベッド）。
            public string BedActivity = "";
            public Vector3 BedCenter;
            public float BedYaw;
            public float HumanScale;
            public Vector3[][] DanceTracks;
        }

        static Measured MeasureAvatar(Settings settings, Transform furniture, Transform seatPoint)
        {
            var path = $"Assets/StreamingAssets/Avatars/{settings.AvatarName}.vrm";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var bytes = System.IO.File.ReadAllBytes(path);
            // ImmediateCaller では、読み込みは待たずに終わる。
            var instance = VrmUtility.LoadBytesAsync(path, bytes, new ImmediateCaller()).GetAwaiter().GetResult();
            try
            {
                instance.GetComponent<Animator>().runtimeAnimatorController = settings.Controller;
                instance.ShowMeshes();
                var profile = AvatarProfile.Parse(settings.Profile.text);
                profile.Apply(instance.gameObject);
                SrdViewSpaceFit.PrepareForMeasure(instance.gameObject);
                var visible = instance.GetComponentsInChildren<SkinnedMeshRenderer>().Where(r => r.enabled).ToArray();
                // アクティビティのクリップは、立っている範囲に数えない。座る姿勢は椅子の上にあり、横になった姿勢は範囲が横に広がり、
                // 既定の倍率が変わるため。家具のクリップ（同期レイヤーのモーション）と、AnimatorBuilder が Generated に作ったその複製も
                // 数えない。Humanoid の曲線が無いクリップを SampleAnimation で当てると、アバターの最低点が -0.73 m になり、立ち姿が
                // 箱の床から浮いた（ビルド 503）。上半身だけのクリップ（Hips の曲線が無い。snack の食べる動き）も同じで、Hips が原点に置かれ、最低点が -0.758 m になって、
                // 範囲の高さが 1.552 m から 2.276 m に増えた（30bffb5 のあと）。上半身のレイヤーのクリップ（upperBody）も数えない。
                var skipClips = profile.Sequences.SelectMany(a => new[] { a.IntroClip, a.loop, a.OutroClip }).Distinct()
                    .Select(AnimatorBuilder.Load)
                    .Concat(AnimatorBuilder.ActivityClips(settings.Controller))
                    .Concat(profile.Sequences.Where(a => a.HasUpperBody).SelectMany(a => a.snack.kinds).Select(k => AnimatorBuilder.Load(k.upperBody)))
                    .Concat(settings.Controller.animationClips.Where(c => !c.isHumanMotion))
                    .ToArray();
                foreach (var seated in profile.Sequences.Where(a => a.seated))
                    foreach (var clip in new[] { seated.IntroClip, seated.loop, seated.OutroClip }.Distinct()) CheckSeatedImport(clip);
                // 家具の大きさは変えない。VRSuya のアバター別のプレハブは、Offset でそのアバターの大きさに合わせてあり、
                // Animator.humanScale を掛けると大きさを 2 回当てる（Item 64 の設計のレビューの失うもの 8）。
                // 服装（outfits）は着せ替えずに、全部の服を表示したまま数える。実行時に服を替えても、SrdViewSpaceFit は大きさを
                // 当て直さない（表示の途中では大きさを変えない）ので、どの服でも箱からはみ出さない範囲にする。
                var extent = SrdViewSpaceFit.MeasureAnimation(instance.gameObject, skip: skipClips);
                // 返答のタグで出す表情（エモートの記号は頭の横に出る）も、全部の姿勢で数えに入れる。記号ごとに別の頂点なので、
                // 全部を同時に 100 にして 1 周で数える。アクティビティの範囲も、表情を出したまま数える（寝顔の記号）。表情で形が変わらない
                // メッシュは、上で数えた範囲と同じなので、この 1 周では数えない。
                if (profile.faces.Length > 0)
                {
                    profile.SetFaceMorphs(instance.gameObject, 100f);
                    var still = visible.Where(r => Enumerable.Range(0, r.sharedMesh.blendShapeCount).All(i => r.GetBlendShapeWeight(i) == 0f)).ToArray();
                    foreach (var r in still) r.enabled = false;
                    var withFaces = SrdViewSpaceFit.MeasureAnimation(instance.gameObject, "（表情の出るメッシュだけ）", skipClips);
                    foreach (var r in still) r.enabled = true;
                    Debug.Log($"[SRD] 表情をすべて出したときの、表情の出るメッシュの範囲: {withFaces.size:F3} m（最小 {withFaces.min:F3}、最大 {withFaces.max:F3}）、出さないとき {extent.size:F3} m（最小 {extent.min:F3}、最大 {extent.max:F3}）");
                    extent.Encapsulate(withFaces);
                }
                Debug.Log($"[SRD] アバターの範囲を数えた（ビルド時、{watch.ElapsedMilliseconds} ms）: {settings.AvatarName} {extent.size:F3} m");

                var measured = new Measured { Extent = extent, HumanScale = instance.GetComponent<Animator>().humanScale, DanceTracks = DanceTravel.Track(instance.GetComponent<Animator>(), LoadDance<AnimationClip>("dance.fbx")) };
                var sequences = profile.Sequences;
                (measured.Ids, measured.Extents, measured.LoopExtents, measured.Seated) =
                    (sequences.Select(a => a.id).ToArray(), new Bounds[sequences.Length], new Bounds[sequences.Length], sequences.Select(a => a.seated).ToArray());
                measured.PropLoopExtents = new Bounds[sequences.Length];
                measured.FramingWidth = sequences.Select(a => a.framing?.width ?? 0f).ToArray();
                measured.FramingTop = sequences.Select(a => a.framing?.top ?? 0f).ToArray();
                var animator = instance.GetComponent<Animator>();
                var origin = new GameObject("MeasureOrigin").transform;
                origin.SetPositionAndRotation(instance.transform.position, instance.transform.rotation);
                (measured.Points, measured.Postures) = (new SrdViewSpaceFit.FramingPoints[sequences.Length], sequences.Select(a => a.posture ?? "").ToArray());
                try
                {
                    // 加算のレイヤーの身振り（うなずきなど）は、立つ待機に重ねる小さな動きなので、数えない。
                    var standing = profile.Stand.clips.Concat(profile.gestures.Where(g => !g.layer))
                        .Select(m => (m.name, AnimatorBuilder.Load(m.clip), profile.BaseParamOf(m)));
                    measured.StandPoints = SrdViewSpaceFit.MeasureFraming(instance.gameObject, origin, origin, standing, extent.size.y);
                    for (var i = 0; i < sequences.Length; i++)
                    {
                        var a = sequences[i];
                        var param = profile.BaseParamOf(a);
                        // Intro と Outro のクリップが無いアクティビティは、どの状態も Loop のクリップを再生するので、1 回だけ数える。
                        var states = new[] { (a.LoopState, clip: AnimatorBuilder.Load(a.loop), param), (a.IntroState, clip: AnimatorBuilder.Load(a.IntroClip), param), (a.OutroState, clip: AnimatorBuilder.Load(a.OutroClip), param) }
                            .GroupBy(s => s.clip).Select(g => g.First()).ToArray();
                        // 家具と小道具（机、椅子、缶、抱き枕）は数えない。箱に収まらなければ見切れてよい（Item 74 の設計の 5 節。オーナーの
                        // 「机なんて見切れてたって良い」）。VRSuya の Outro は家具と缶を投げて片付けるので、数えると飲むモードの範囲の奥行が
                        // 2.9 m になり、倍率が既定の 3.7 倍まで引いた（ローカルの確認）。
                        try
                        {
                            // AnimatorBuilder の状態は、パラメーターが自分の値と違うと出ていく遷移を持つ。MeasureSeated が、パラメーターを
                            // アクティビティの値にしてから数える。
                            // placement のあるアクティビティは、その姿勢（床からの高さと向き）にアバターのルートを置いて数える。
                            var placed = new GameObject("MeasurePlacement").transform;
                            placed.SetParent(origin, false);
                            if (a.placement != null)
                            {
                                placed.localPosition = new Vector3(a.placement.x, a.placement.lift, a.placement.z);
                                placed.localRotation = Quaternion.Euler(0f, a.placement.yaw, 0f);
                            }
                            var result = a.seated
                                ? SrdViewSpaceFit.MeasureSeated(instance.gameObject, furniture, seatPoint, states, new[] { a.LoopState })
                                : SrdViewSpaceFit.MeasureSeated(instance.gameObject, origin, placed, states, new[] { a.LoopState });
                            var loop0 = new[] { (a.LoopState, AnimatorBuilder.Load(a.loop), param) };
                            // 体の左右の端は、表情の記号を消して測る。記号は頭の片側に出るので、出したまま測ると、体が画面の中央からずれる。
                            if (a.centerBody) profile.SetFaceMorphs(instance.gameObject, 0f);
                            // 実行時は、PropGrounding が Loop の間、Hips を loopDrop だけ下げる。ビルド時には動かないので、ここで下げる。
                            measured.Points[i] = SrdViewSpaceFit.MeasureFraming(instance.gameObject, a.seated ? furniture : origin, a.seated ? seatPoint : placed, loop0, extent.size.y, a.loopDrop, AvatarGrounding.ShoesOf(instance.gameObject), a.centerBody);
                            if (a.centerBody) profile.SetFaceMorphs(instance.gameObject, 100f);
                            measured.Extents[i] = result.bounds;
                            measured.LoopExtents[i] = result.poseBounds;
                            // 横になる Loop は、頭の側の端から膝（左右の LowerLeg の骨の中ほど）までを範囲にする。脚の先は窓の横へ出る
                            // （リファレンスは VRSuya の BOOTH の寝るモードの絵と、Pokémon Sleep の App Store の画面）。実行時に骨から
                            // 求めると、Intro の間は横になっていないので求められず、Intro から Loop の倍率へ向かえなかった。
                            if (a.lying)
                            {
                                // 横になった姿勢は、頭の端から足先まで全部を範囲にする（Item 86。膝までにすると、足先が端末の画面から切れた）。
                                var (lo, hi) = (result.poseBounds.min.x, result.poseBounds.max.x);
                                var loop = new Bounds();
                                loop.SetMinMax(new Vector3(lo, result.poseBounds.min.y, result.poseBounds.min.z), new Vector3(hi, result.poseBounds.max.y, result.poseBounds.max.z));
                                measured.LoopExtents[i] = loop;
                                // ベッドは、頭から足先までの中心に置く。頭の端は、ベッドのモデルの -Z。
                                measured.BedActivity = a.id;
                                measured.BedCenter = result.poseBounds.center;
                                measured.BedYaw = result.head.x > result.knees.x ? -90f : 90f;
                                Debug.Log($"[SRD] {a.id} の Loop の範囲を頭から足先までにした: x {lo:F3}〜{hi:F3}（頭 {result.head.x:F3}、膝 {result.knees.x:F3}）");
                            }
                            // 部屋の壁を置くために、家具と小道具の Loop の間の範囲も数える（Item 74 の設計の 5 節）。家具の木をアバターの
                            // ルートの直下に置き、同期レイヤーで動かしたまま、アバターと合わせて数える。缶のように Constraint で手に付く
                            // 小道具は、ビルド時には Constraint が評価されず、手の中の位置に来ないので数えない（手の中はアバターの範囲に入る）。
                            // アバターの Loop の範囲は上で数えたので、家具と小道具だけを数えて足す。
                            if (a.HasProp && a.constraints.Length == 0)
                            {
                                var propRoots = a.props.Select(root => AddProp(settings.AvatarName, LayerMask.NameToLayer(FurnitureLayer), root, a.prefab)).ToArray();
                                foreach (var prop in propRoots)
                                {
                                    prop.transform.SetParent(instance.transform, false);
                                    prop.SetActive(true);
                                }
                                foreach (var r in visible) r.enabled = false;
                                animator.Rebind();
                                try
                                {
                                    var withProp = a.seated
                                        ? SrdViewSpaceFit.MeasureSeated(instance.gameObject, furniture, seatPoint, loop0)
                                        : SrdViewSpaceFit.MeasureSeated(instance.gameObject, origin, placed, loop0);
                                    withProp.poseBounds.SetMinMax(Vector3.Min(withProp.poseBounds.min, result.poseBounds.min), Vector3.Max(withProp.poseBounds.max, result.poseBounds.max));
                                    measured.PropLoopExtents[i] = withProp.poseBounds;
                                    Debug.Log($"[SRD] {a.id} の Loop の範囲（家具と小道具を含む）: {withProp.poseBounds.size:F3} m（最小 {withProp.poseBounds.min:F3}、最大 {withProp.poseBounds.max:F3}）");
                                }
                                finally
                                {
                                    foreach (var r in visible) r.enabled = true;
                                    foreach (var prop in propRoots) UnityEngine.Object.DestroyImmediate(prop);
                                    animator.SetInteger(AnimatorBuilderNames.ParameterName, 0);
                                    animator.Rebind();
                                }
                            }
                            Debug.Log($"[SRD] {a.id} の範囲を数えた（{(a.seated ? "家具の根" : "アバターのルート")}の座標）: 全部 {result.bounds.size:F3} m（最小 {result.bounds.min:F3}、最大 {result.bounds.max:F3}）、"
                                + $"Loop {result.poseBounds.size:F3} m（最小 {result.poseBounds.min:F3}、最大 {result.poseBounds.max:F3}）");
                        }
                        finally
                        {
                            animator.SetInteger(AnimatorBuilderNames.ParameterName, 0);
                        }
                    }
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(origin.gameObject);
                }
                return measured;
            }
            finally
            {
                instance.Dispose();
            }
        }

        // 座るクリップは、Root Transform の Rotation、Position (Y)、Position (XZ) の Bake Into Pose をオンにし、Position (Y) は
        // Based Upon Original（腰の高さをクリップのまま座面に当てる）にする（Item 64 の設計の 2）。設定が違えば、座面から浮くか
        // 沈むので、ビルドを止める。FBX は ModelImporter の設定を、.anim（VRSuya の VRChat AFK 3種セットなど）はクリップ自身の
        // AnimationClipSettings を読む。Position (XZ) の Based Upon は問わない。VRSuya の作業のクリップは Original で、腰はルートの
        // 真上から 3 cm 以内にあり、VRSuya の椅子と机もルートを基準に置かれているので、Center of Mass に変えた複製を作らない。
        static void CheckSeatedImport(string path)
        {
            var clip = AnimatorBuilder.Load(path);
            bool rotation, height, horizontal, originalY, originalXZ;
            if (AssetImporter.GetAtPath(path) is ModelImporter importer)
            {
                var clips = importer.clipAnimations.Length > 0 ? importer.clipAnimations : importer.defaultClipAnimations;
                var setting = clips.FirstOrDefault(c => c.name == clip.name)
                    ?? throw new InvalidOperationException($"座るクリップ {path} の {clip.name} の設定が ModelImporter に無い");
                (rotation, height, horizontal, originalY, originalXZ) = (setting.lockRootRotation, setting.lockRootHeightY, setting.lockRootPositionXZ, setting.keepOriginalPositionY, setting.keepOriginalPositionXZ);
            }
            else
            {
                var setting = AnimationUtility.GetAnimationClipSettings(clip);
                (rotation, height, horizontal, originalY, originalXZ) = (setting.loopBlendOrientation, setting.loopBlendPositionY, setting.loopBlendPositionXZ, setting.keepOriginalPositionY, setting.keepOriginalPositionXZ);
            }
            if (!rotation || !height || !horizontal || !originalY)
                throw new InvalidOperationException($"座るクリップ {path} の Root Transform の設定が違う（Bake Into Pose: Rotation {rotation}、Position (Y) {height}、"
                    + $"Position (XZ) {horizontal}。Based Upon Original: Position (Y) {originalY}）。Bake Into Pose を 3 つともオン、Position (Y) は Original にする");
            Debug.Log($"[SceneBuilder] 座るクリップ {clip.name}: Bake Into Pose は 3 つともオン、Position (Y) は Original、Position (XZ) は {(originalXZ ? "Original" : "Center of Mass")}");
        }

        // 視線と上半身の向きは AvatarLookAt（Final IK の LookAtIK）が決め、VRMLookAtHead の Target も入れる。
        static AvatarLookAt AddLookAt(Camera camera, SRD.Core.PortraitSRDManager srdManager, Settings settings, AvatarActivity activity)
        {
            var lookAt = new GameObject(nameof(AvatarLookAt)).AddComponent<AvatarLookAt>();
            Set(lookAt, ("screenCamera", camera), ("srdManager", srdManager), ("profile", settings.Profile), ("activity", activity));
            return lookAt;
        }

        // 会話の無い間の過ごし方（Item 74、Item 82）。IMERIS.json の everyday（ふだんの候補）と pomodoro を AvatarRoutine が読む。
        // 確認のときは RoutineCheck.Shorten と ShortenPomodoro が、長さを縮める。
        static (AvatarRoutine routine, AvatarDoze doze) AddRoutine(Settings settings, GameObject avatar, AIAvatar aiAvatar, ModelController modelController, DialogProcessor dialogProcessor, CompanionScreen screen, AvatarActivity activity)
        {
            var profile = AvatarProfile.Parse(settings.Profile.text);
            // ids を持つ候補の名前（読書の read）は、pomodoro の一覧にも書ける（AvatarRoutine.Resolve）。
            var candidates = profile.everyday.Where(e => e.ids.Length > 0).Select(e => e.id).ToHashSet();
            var ids = profile.everyday.SelectMany(e => e.ids.Length > 0 ? e.ids : new[] { e.id })
                .Concat(profile.pomodoro.focus).Concat(profile.pomodoro.rest).Concat(profile.pomodoro.longRest).Where(id => !candidates.Contains(id));
            var unknown = ids.Where(id => !profile.activities.Any(a => a.id == id)).Distinct().ToArray();
            if (unknown.Length > 0 || profile.pomodoro.focus.Length == 0 || profile.pomodoro.rest.Length == 0 || profile.pomodoro.longRest.Length == 0)
                throw new InvalidOperationException($"everyday か pomodoro に、activities に無い id（{string.Join("、", unknown)}）か、空のフェーズがある");
            var doze = avatar.AddComponent<AvatarDoze>();
            Set(doze, ("profile", settings.Profile));
            var routine = avatar.AddComponent<AvatarRoutine>();
            Set(routine, ("aiAvatar", aiAvatar), ("modelController", modelController), ("dialogProcessor", dialogProcessor), ("screen", screen), ("activity", activity), ("doze", doze), ("profile", settings.Profile));
            return (routine, doze);
        }

        // アクティビティの家具のマテリアルの候補（phone のビーズクッション）。アクティビティに入るたびに、同じ確率でどれかに替える。
        static PropMaterialSwitch[] AddMaterialSwitches(Settings settings, GameObject avatar, AvatarActivity activity)
        {
            var switches = new System.Collections.Generic.List<PropMaterialSwitch>();
            foreach (var a in AvatarProfile.Parse(settings.Profile.text).Sequences)
            {
                foreach (var set in a.materialSets)
                {
                    var materials = set.materials.Select(path => AssetDatabase.LoadAssetAtPath<Material>(path)
                        ?? throw new InvalidOperationException($"家具のマテリアル {path} を読めない（assets.txt と素材リポジトリの booth/）")).ToArray();
                    var component = avatar.AddComponent<PropMaterialSwitch>();
                    Set(component, ("activity", activity), ("activityId", a.id), ("rendererPath", set.renderer));
                    var serialized = new SerializedObject(component);
                    var property = serialized.FindProperty("materials");
                    property.arraySize = materials.Length;
                    for (var i = 0; i < materials.Length; i++) property.GetArrayElementAtIndex(i).objectReferenceValue = materials[i];
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    switches.Add(component);
                }
            }
            return switches.ToArray();
        }

        // uLipSyncHelper.ConfigureViseme は、実行時には口の形と BlendShape の対応だけを作り、uLipSync 本体と
        // そのイベントのつなぎは Editor でしか作らない（#if UNITY_EDITOR）。同じものをここで作っておく。
        static SrdLipSyncBlendShape AddLipSync(GameObject avatar)
        {
            var profile = AssetDatabase.LoadAssetAtPath<Profile>(LipSyncProfilePath)
                ?? throw new InvalidOperationException($"uLipSync のプロファイル {LipSyncProfilePath} を読めない");
            var lipSync = avatar.AddComponent<uLipSync.uLipSync>();
            lipSync.profile = profile;
            var blendShape = avatar.AddComponent<SrdLipSyncBlendShape>();
            avatar.AddComponent<VRMuLipSyncHelper>();
            return blendShape;
        }

        // 相槌と一言（Item 94）の AudioSource と uLipSync。uLipSync は、同じ GameObject の AudioSource の音だけを読むので、返答のもの
        // とは別の GameObject に置く。口の形は、鳴っている方の値を InterjectionVoice が選んで渡す。
        static InterjectionVoice AddInterjections(GameObject avatar, SrdLipSyncBlendShape mouth, SpeechController speechController, ReportingSpeechSynthesizer synthesizer, TextAsset voices)
        {
            var phrases = AssetDatabase.LoadAssetAtPath<TextAsset>(InterjectionsPath)
                ?? throw new InvalidOperationException($"相槌と一言の一覧 {InterjectionsPath} を読めない");
            var names = InterjectionVoice.ClipNames(phrases.text, JsonUtility.FromJson<VoiceSampleList>(voices.text).voices.Select(v => v.id)).ToArray();
            var clips = names.Select(n => AssetDatabase.LoadAssetAtPath<AudioClip>($"{InterjectionsDirectory}/{n}.wav")).ToArray();
            var missing = names.Where((n, i) => clips[i] == null).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"相槌と一言の音声 {string.Join("、", missing)} が {InterjectionsDirectory} に無い（素材リポジトリの interjections/ を見る。生成は tools/voice/interjections.py）");
            var holder = new GameObject(nameof(InterjectionVoice));
            holder.transform.SetParent(avatar.transform, false);
            var source = holder.AddComponent<AudioSource>();
            source.playOnAwake = false;
            var replyLipSync = avatar.GetComponent<uLipSync.uLipSync>();
            var lipSync = holder.AddComponent<uLipSync.uLipSync>();
            lipSync.profile = replyLipSync.profile;
            holder.AddComponent<VoiceSignal>();
            var interjections = holder.AddComponent<InterjectionVoice>();
            Set(interjections, ("phrases", phrases), ("clips", clips), ("source", source), ("speechController", speechController), ("synthesizer", synthesizer), ("lipSync", lipSync), ("mouth", mouth));
            UnityEventTools.AddPersistentListener(replyLipSync.onLipSyncUpdate, interjections.OnReplyLipSync);
            UnityEventTools.AddPersistentListener(lipSync.onLipSyncUpdate, interjections.OnInterjectionLipSync);
            Debug.Log($"[SceneBuilder] 相槌と一言の音声 {clips.Length} 個");
            return interjections;
        }

        static AmbientAudio AddAmbience(SpeechAnalyzerListener listener, CompanionScreen screen, AvatarActivity activity)
        {
            var catalog = AssetDatabase.LoadAssetAtPath<TextAsset>(AmbiencePath)
                ?? throw new InvalidOperationException($"音楽と環境音の一覧 {AmbiencePath} を読めない");
            var names = AmbientAudio.ClipNames(catalog.text).ToArray();
            var clips = names.Select(n => AssetDatabase.LoadAssetAtPath<AudioClip>($"{AmbienceDirectory}/{n}.ogg")).ToArray();
            var missing = names.Where((n, i) => clips[i] == null).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"音楽と環境音 {string.Join("、", missing)} が {AmbienceDirectory} に無い（素材リポジトリの ambience/ を見る。変換は tools/audio/prepare.py）");
            var ambience = new GameObject(nameof(AmbientAudio)).AddComponent<AmbientAudio>();
            Set(ambience, ("catalog", catalog), ("clips", clips), ("listener", listener), ("screen", screen), ("activity", activity));
            Debug.Log($"[SceneBuilder] 音楽と環境音 {clips.Length} 個");
            return ambience;
        }

        static T LoadDance<T>(string file, string name = null) where T : UnityEngine.Object =>
            AssetDatabase.LoadAllAssetsAtPath($"{DanceDirectory}/{file}").OfType<T>().FirstOrDefault(a => name == null ? !a.name.StartsWith("__") : a.name == name)
                ?? throw new InvalidOperationException($"{DanceDirectory}/{file} が無い（素材リポジトリの dance/ を見る。取得は tools/audio/dance.py）");

        // 踊る間の舞台。原点はアバターの足元で、+Z がアバターの正面。
        static DanceStage AddDanceStage(AvatarDance dance, SrdViewSpaceFit fit, RoomChange roomChange)
        {
            // 端に向かって透けるメッシュ。頂点の透明度で描くので、テクスチャは要らない。
            // paint は、アセットを作る前に、メッシュに模様を付ける。作ったあとに付けると、同じプロセスの 2 回目のビルドで、SetDirty を呼んでも
            // ディスクに保存されなかった。
            Mesh Soft(string name, int columns, int rows, Func<float, float, (Vector3 position, float alpha)> at, Action<Mesh> paint = null)
            {
                var points = Enumerable.Range(0, (columns + 1) * (rows + 1)).Select(i => at((float)(i % (columns + 1)) / columns, (float)(i / (columns + 1)) / rows)).ToArray();
                var mesh = new Mesh { name = name };
                mesh.SetVertices(points.Select(p => p.position).ToArray());
                mesh.SetColors(points.Select(p => new Color(1f, 1f, 1f, p.alpha)).ToArray());
                mesh.SetTriangles(Enumerable.Range(0, columns * rows).Select(i => i / columns * (columns + 1) + i % columns)
                    .SelectMany(i => new[] { i, i + columns + 1, i + 1, i + 1, i + columns + 1, i + columns + 2 }).ToArray(), 0);
                paint?.Invoke(mesh);
                AssetDatabase.CreateAsset(mesh, $"{GeneratedDirectory}/Dance{name}.asset");
                return mesh;
            }
            Material Glow(string name, Color color, Texture texture = null)
            {
                var material = new Material(Shader.Find("Sprites/Default")) { color = color, mainTexture = texture };
                AssetDatabase.CreateAsset(material, $"{GeneratedDirectory}/Dance{name}.mat");
                return material;
            }
            Mesh Quad() => Resources.GetBuiltinResource<Mesh>("Quad.fbx");
            // 上は明るい青緑の帯、中ほどは青、下は暗い紺。
            Color WallColor(float x, float y)
            {
                var band = Mathf.Exp(-Mathf.Pow((y - 0.72f - 0.06f * Mathf.Sin(x * 9f)) / 0.13f, 2f));
                var color = Color.Lerp(new Color(0.02f, 0.05f, 0.18f), new Color(0.05f, 0.16f, 0.50f), Mathf.SmoothStep(0f, 1f, y * 1.4f));
                return color + new Color(0.02f, 0.42f, 0.55f, 0f) * band;
            }
            // LED の 1 点。点の間は暗く残す。
            Texture2D Dots()
            {
                const int Size = 32;
                var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, true) { name = "DanceDots", wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 4 };
                texture.SetPixels(Enumerable.Range(0, Size * Size).Select(i =>
                {
                    var distance = new Vector2(i % Size + 0.5f - Size / 2f, i / Size + 0.5f - Size / 2f).magnitude / Size;
                    var level = Mathf.Lerp(0.45f, 1f, Mathf.SmoothStep(1f, 0f, Mathf.InverseLerp(0.24f, 0.36f, distance)));
                    return new Color(level, level, level, 1f);
                }).ToArray());
                texture.Apply(true);
                AssetDatabase.CreateAsset(texture, $"{GeneratedDirectory}/DanceDots.asset");
                return texture;
            }
            var stage = new GameObject("DanceStage").AddComponent<DanceStage>();
            var parts = new GameObject("Parts").transform;
            parts.SetParent(stage.transform, false);
            Renderer Add(string name, Mesh mesh, Material material, Vector3 position, Quaternion rotation, Vector3 scale)
            {
                var part = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer));
                part.transform.SetParent(parts, false);
                part.transform.SetLocalPositionAndRotation(position, rotation);
                part.transform.localScale = scale;
                part.GetComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = part.GetComponent<MeshRenderer>();
                renderer.sharedMaterial = material;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                return renderer;
            }
            // 踊る体は、手足と上着の裾まで含めて、立つ位置から最大 0.98 m 後ろへ動く。部屋の壁とカーテンは 1.05 m より後ろにある。
            const float WallDepth = -1.04f;
            // unitychan-crs の Light Beam を使わないのは、シェーダーが、頂点のローカル座標からカメラのワールド座標を引いて光の筋の縁を決めるので、
            // 部屋の大きさに縮めて下へ向けると、筋にならず、先の楕円だけが浮いて出るためである。
            // 筋の始まりは、ズームアウトすると画面に入るので、同じ長さだけ上へ延ばす。
            const float BeamLength = 2.9f;
            var beamMesh = Soft("Beam", 16, 24, (u, row) =>
            {
                var v = row * 2f - 1f;
                return (new Vector3((u - 0.5f) * Mathf.Lerp(0.10f, 1.0f, v), -BeamLength * v, 0f), Mathf.Pow(Mathf.Sin(Mathf.PI * u), 2f) * Mathf.Pow(1f - Mathf.Max(v, 0f), 0.7f));
            });
            var beams = new[] { (x: -0.75f, z: WallDepth + 0.08f, tilt: 20f, color: new Color(0.35f, 0.75f, 1f, 0.55f)), (x: 0.75f, z: WallDepth + 0.06f, tilt: -20f, color: new Color(0.45f, 0.6f, 1f, 0.55f)), (x: 0f, z: WallDepth + 0.10f, tilt: 0f, color: new Color(0.75f, 0.9f, 1f, 0.35f)) }.Select((b, i) =>
                Add($"DanceBeam{i}", beamMesh, Glow($"Beam{i}", b.color), new Vector3(b.x, 2.6f, b.z), Quaternion.Euler(0f, 0f, b.tilt), Vector3.one)).ToArray();
            var pool = Add("DancePool", Soft("Pool", 48, 8, (u, v) => (Quaternion.AngleAxis(u * 360f, Vector3.up) * Vector3.forward * (0.75f * v), Mathf.Pow(1f - v, 1.2f))), Glow("Pool", new Color(0.5f, 0.75f, 1f, 0.55f)), new Vector3(0f, 0.0145f, 0f), Quaternion.identity, Vector3.one);
            // ラグの色と、部屋の家具の影を隠す、暗い舞台の床。壁の足元で終わらせる。描く順番を番号で決めるのは、半透明の面は中心の遠い順に描かれ、
            // 広い床が、上に重ねる光を後から覆うためである。
            const float WallWidth = 3.6f, WallHeight = 2.7f, DotPitch = 0.028f;
            // 壁と床を、最大のズームアウトと、移動の端を重ねても、端が画面に入らない大きさまで広げる倍率。
            const int WallSpan = 4, WallRise = 2;
            const float StageFloorY = 0.0125f;
            var floor = Add("DanceFloor", Soft("Floor", 1, 1, (u, v) => (new Vector3((u - 0.5f) * WallWidth * WallSpan, 0f, Mathf.Lerp(WallDepth, 1.3f, v)), 1f)), Glow("Floor", new Color(0.02f, 0.04f, 0.12f, 0.93f)), new Vector3(0f, StageFloorY, 0f), Quaternion.identity, Vector3.one);
            floor.sortingOrder = -1;
            // unitychan-crs の床の輪（Ring Fx）を使わないのは、模様の無い一様な線で、操作の目印に見えるためである。
            var emblem = Glow("Circle", new Color(0.55f, 0.85f, 1f, 0.9f), LoadDance<Texture2D>("circle.png"));
            var circle = Add("DanceCircle", Quad(), emblem, new Vector3(0f, 0.0165f, 0f), Quaternion.Euler(90f, 0f, 0f), Vector3.one * 0.92f);
            // 部屋の家具と窓を隠す、LED パネルの壁（Gatebox の DigitalFigureBox のライブの画面と同じ）。点の並びと光の帯だけなので、テクスチャは 1 点分で足りる。
            Mesh WallMesh(string name, float height) => Soft(name, 48 * WallSpan, 32 * WallRise, (u, v) => (new Vector3((u - 0.5f) * WallWidth * WallSpan, v * WallHeight * WallRise, 0f), 1f), mesh =>
            {
                mesh.SetUVs(0, mesh.vertices.Select(p => new Vector2(p.x, p.y) / DotPitch).ToArray());
                mesh.SetColors(mesh.vertices.Select(p => WallColor(p.x / WallWidth, p.y / height)).ToArray());
                // 半透明の面は、範囲の中心がカメラから遠い順に描かれる。画面の外まで延ばした壁の範囲を、画面に入る分の中心のまわりに取り、
                // 壁、紙吹雪の順を保つ。
                var center = new Vector3(0f, WallHeight / 2f, 0f);
                mesh.bounds = new Bounds(center, 2f * Vector3.Max(mesh.bounds.max - center, center - mesh.bounds.min));
            });
            var wallMesh = WallMesh("Wall", WallHeight);
            var panel = Glow("Wall", Color.white, Dots());
            // 下端を舞台の床の高さに合わせる。床より下まで描くと、上から見たときに、床と二重に重なった所が黒い線になる。
            var wall = Add("DanceWall", wallMesh, panel, new Vector3(0f, StageFloorY, WallDepth), Quaternion.identity, Vector3.one);
            // prefab は、このプロジェクトに無いスクリプト（PropActivator）と照明を含むので、紙吹雪の ParticleSystem だけを使う。
            var source = LoadDance<GameObject>("confetti.prefab", "confetti").GetComponentInChildren<ParticleSystem>(true).gameObject;
            var confetti = UnityEngine.Object.Instantiate(source, parts).GetComponent<ParticleSystem>();
            GameObjectUtility.RemoveMonoBehavioursWithMissingScript(confetti.gameObject);
            confetti.name = "Confetti";
            confetti.gameObject.SetActive(true);
            confetti.transform.SetLocalPositionAndRotation(new Vector3(0f, 2.2f, 0f), Quaternion.identity);
            confetti.transform.localScale = Vector3.one;
            var main = confetti.main;
            (main.startSize, main.loop, main.playOnAwake) = (0.16f, true, true);
            var shape = confetti.shape;
            (shape.shapeType, shape.scale) = (ParticleSystemShapeType.Box, new Vector3(1.6f, 0.2f, 1f));
            var emission = confetti.emission;
            (emission.enabled, emission.rateOverTime) = (false, 40f);
            parts.gameObject.SetActive(false);
            // LED パネルの壁より前へ出る家具。
            var covered = new[] { PlantProp, Bedside, SofaProp, ShelfProp, WallShelfProp, MoonLamp }.SelectMany(name =>
            {
                var renderers = UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(t => t.name == name).SelectMany(t => t.GetComponentsInChildren<Renderer>(true)).ToArray();
                return renderers.Length > 0 ? renderers : throw new InvalidOperationException($"部屋に {name} が無い");
            }).ToArray();
            // 端末の画面の部屋の家具も、画素を間引ける材質にする。ELF-MN1 の部屋の家具は、ClipAtFront が替えてある。
            // 光のにじみと影の板は、半透明の板で、画素を間引く材質もデプスも持たない（DanceStage.CoverFurniture）。
            var solid = covered.Where(r => !IsHalo(r) && r.name != ContactShadow).ToArray();
            foreach (var renderer in solid)
            {
                renderer.sharedMaterials = renderer.sharedMaterials.Select(Dithered).ToArray();
                // 初めから描かない家具には、CabinFade が無い（AttachFades）。
                if (!renderer.TryGetComponent<CabinFade>(out var fade)) continue;
                var serialized = new SerializedObject(fade);
                foreach (var property in new[] { "originals", "fades" }.Select(serialized.FindProperty))
                    for (var i = 0; i < property.arraySize; i++)
                    {
                        var element = property.GetArrayElementAtIndex(i);
                        element.objectReferenceValue = Dithered((Material)element.objectReferenceValue);
                    }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            var coverMaterial = new Material(Shader.Find("SrdCompanion/StageCover") ?? throw new InvalidOperationException("SrdCompanion/StageCover のシェーダーを読めない"));
            AssetDatabase.CreateAsset(coverMaterial, $"{GeneratedDirectory}/DanceStageCover.mat");
            var covers = solid.Select(source =>
            {
                var child = new GameObject(DanceStage.CoverName) { layer = source.gameObject.layer };
                child.transform.SetParent(source.transform, false);
                var mesh = source.GetComponent<MeshFilter>().sharedMesh;
                child.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = child.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = Enumerable.Repeat(coverMaterial, mesh.subMeshCount).ToArray();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                // 舞台の床（-1）より先に描く。
                renderer.sortingOrder = -2;
                renderer.enabled = false;
                return (Renderer)renderer;
            }).ToList();
            // デプスを戻した範囲では、光の筋の、床より下へ延びる部分が隠れない。部屋の床の高さに、透明な面でデプスを書き直す。高さを舞台の床より下げるのは、
            // アバターの足の裏の半透明の部分を隠さないためである。
            var floorDepth = new Material(Shader.Find("Hidden/Internal-Colored") ?? throw new InvalidOperationException("Hidden/Internal-Colored のシェーダーを読めない"))
                { color = Color.clear, renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent };
            floorDepth.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            floorDepth.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            floorDepth.SetInt("_ZWrite", 1);
            floorDepth.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            AssetDatabase.CreateAsset(floorDepth, $"{GeneratedDirectory}/DanceFloorDepth.mat");
            var floorCover = Add("DanceFloorDepth", floor.GetComponent<MeshFilter>().sharedMesh, floorDepth, new Vector3(0f, 0.0025f, 0f), Quaternion.identity, Vector3.one);
            floorCover.sortingOrder = -1;
            floorCover.enabled = false;
            covers.Add(floorCover);
            Set(stage, ("covered", covered), ("covers", covers.ToArray()), ("dance", dance), ("fit", fit), ("roomChange", roomChange), ("daylight", UnityEngine.Object.FindFirstObjectByType<TimeOfDayLight>() ?? throw new InvalidOperationException("TimeOfDayLight が無い")), ("parts", parts.gameObject),
                ("beams", beams.Select(b => b.transform).ToArray()), ("glows", beams.Append(pool).Append(circle).Append(wall).Append(floor).ToArray()), ("confetti", confetti),
                ("rooms", UnityEngine.Object.FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None)),
                ("wall", wall.GetComponent<MeshFilter>()), ("wallMesh", wallMesh), ("wideWallMesh", WallMesh("WallWide", WallHeight * DanceStage.WideHeight)));
            return stage;
        }

        static void SetupDance(AvatarDance dance, Settings settings, AmbientAudio ambience, AvatarActivity activity, DialogProcessor dialogProcessor, SpeechController speechController, ModelController modelController, SpeechAnalyzerListener listener, SrdLipSyncBlendShape mouth)
        {
            var catalog = AssetDatabase.LoadAssetAtPath<TextAsset>(DancePath)
                ?? throw new InvalidOperationException($"踊る曲の一覧 {DancePath} を読めない");
            var clips = AvatarDance.ClipNames(catalog.text).Select(id => LoadDance<AudioClip>($"{id}.ogg")).ToArray();
            var motion = LoadDance<AnimationClip>("dance.fbx");
            Set(dance, ("profile", settings.Profile), ("catalog", catalog), ("clips", clips), ("motion", motion), ("ambience", ambience), ("activity", activity),
                ("dialogProcessor", dialogProcessor), ("speechController", speechController), ("modelController", modelController), ("listener", listener), ("mouth", mouth));
            // 口の動きは、unitychan-crs の LipSyncController が、5 つのノードの Z（1〜3 cm）を 0〜1 の重みに直し、合計が 1 を超えないよう
            // A、I、U、E、O の順に割り当てる。VRM の口の形に当てるので、その重みを曲線にしておく。
            var lipSync = LoadDance<AnimationClip>("lipsync.fbx");
            var nodes = new[] { "A", "I", "U", "E", "O" }.Select(vowel => AnimationUtility.GetEditorCurve(lipSync, EditorCurveBinding.FloatCurve($"rsyncRoot/rsync_{vowel}", typeof(Transform), "m_LocalPosition.z"))
                ?? throw new InvalidOperationException($"lipsync.fbx に、口の形 {vowel} の動きが無い")).ToArray();
            const float Rate = 30f;
            var frames = Enumerable.Range(0, Mathf.CeilToInt(lipSync.length * Rate) + 1).Select(frame =>
            {
                var rest = 1f;
                return nodes.Select(node =>
                {
                    var weight = Mathf.Min(rest, Mathf.InverseLerp(0.01f, 0.03f, node.Evaluate(frame / Rate)));
                    rest -= weight;
                    return weight;
                }).ToArray();
            }).ToArray();
            // 前後と同じ値のフレームは、キーにしない。
            var curves = nodes.Select((_, i) => new AnimationCurve(Enumerable.Range(0, frames.Length)
                .Where(f => f == 0 || f == frames.Length - 1 || frames[f][i] != frames[f - 1][i] || frames[f][i] != frames[f + 1][i])
                .Select(f => new Keyframe(f / Rate, frames[f][i], 0f, 0f)).ToArray())).ToArray();
            var serialized = new SerializedObject(dance);
            void SetCurves(string name, AnimationCurve[] values)
            {
                var property = serialized.FindProperty(name);
                property.arraySize = values.Length;
                for (var i = 0; i < values.Length; i++) property.GetArrayElementAtIndex(i).animationCurveValue = values[i];
            }
            SetCurves("mouthCurves", curves);
            SetCurves("travelCurves", DanceTravel.Solve(motion, humanScale, danceTracks, false).travel);
            var wide = DanceTravel.Solve(motion, humanScale, danceTracks, true);
            SetCurves("wideTravelCurves", wide.travel);
            var pulls = serialized.FindProperty("widePulls");
            pulls.arraySize = wide.pulls.Length;
            for (var i = 0; i < wide.pulls.Length; i++) pulls.GetArrayElementAtIndex(i).vector2Value = wide.pulls[i];
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[SceneBuilder] 踊る曲 {clips.Length} 個、モーション {lipSync.length:F1} 秒分の口の動き");
        }

        // ELF-MN1 の中の時計、タイマー、字幕（ElfInfo）。座標と大きさの単位は、パネルの幅を 1 とする。
        static void AddElfInfo()
        {
            var source = AssetDatabase.LoadAssetAtPath<Font>(InfoFontPath) ?? throw new InvalidOperationException($"字幕の書体 {InfoFontPath} を読めない");
            // 字を実行時に足すと、その間、描画が止まる。JIS の記号、かな、第 1 水準と第 2 水準の漢字は先に入れ、それ以外の字だけを、実行時に足す（rare）。
            TMP_FontAsset InfoFont(string name, int atlasSize, string characters)
            {
                var asset = TMP_FontAsset.CreateFontAsset(source, 56, 6, UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, atlasSize, atlasSize);
                AssetDatabase.CreateAsset(asset, $"{GeneratedDirectory}/{name}.asset");
                // JIS の記号には、この書体に無い字がある。
                if (!asset.TryAddCharacters(characters, out var missing) && missing.Any(char.IsLetter)) throw new InvalidOperationException($"字幕の書体に「{missing}」が無い");
                foreach (var texture in asset.atlasTextures) AssetDatabase.AddObjectToAsset(texture, asset);
                AssetDatabase.AddObjectToAsset(asset.material, asset);
                return asset;
            }
            TMP_FontAsset FixedFont(string name, string characters)
            {
                var asset = InfoFont(name, 4096, characters);
                if (asset.atlasTextures.Length != 1) throw new InvalidOperationException($"{name} が 1 枚のアトラスに収まらない");
                asset.atlasPopulationMode = AtlasPopulationMode.Static;
                // 字を足さないアトラスは、CPU 側のメモリに複製を残さない。
                Set(asset.atlasTexture, ("m_IsReadable", false));
                return asset;
            }
            var eucJp = System.Text.Encoding.GetEncoding("euc-jp");
            string Jis(int firstRow, int lastRow) => string.Concat(Enumerable.Range(firstRow, lastRow - firstRow + 1)
                .SelectMany(row => Enumerable.Range(1, 94).Select(cell => eucJp.GetString(new[] { (byte)(0xa0 + row), (byte)(0xa0 + cell) })))
                .Where(c => c.Length == 1 && c[0] > 0x7f && c[0] != '\ufffd'));
            var font = FixedFont("ElfInfoFont", string.Concat(Enumerable.Range(0x20, 0x5f).Select(c => (char)c)) + Jis(1, 5) + Jis(16, 47));
            font.fallbackFontAssetTable = new List<TMP_FontAsset> { FixedFont("ElfInfoFontLevel2", Jis(48, 84)), InfoFont("ElfInfoFontRare", 1024, " ") };
            // 明るい空の前でも読めるよう、時計の文字に、TextMesh Pro の Underlay で暗い影を付ける。
            var shadowed = new Material(font.material) { name = "ElfInfoClock" };
            shadowed.EnableKeyword(ShaderUtilities.Keyword_Underlay);
            shadowed.SetColor(ShaderUtilities.ID_UnderlayColor, new Color(0f, 0f, 0f, 0.85f));
            shadowed.SetFloat(ShaderUtilities.ID_UnderlayDilate, 0.2f);
            shadowed.SetFloat(ShaderUtilities.ID_UnderlaySoftness, 0.6f);
            AssetDatabase.CreateAsset(shadowed, $"{GeneratedDirectory}/ElfInfoClock.mat");
            var pillMaterial = new Material(Shader.Find("UI/Default"));
            AssetDatabase.CreateAsset(pillMaterial, $"{GeneratedDirectory}/ElfInfoPillMaterial.mat");

            var root = new GameObject(nameof(ElfInfo));
            Transform Group(string name, Transform parent, Vector3 position)
            {
                var group = new GameObject(name).transform;
                group.SetParent(parent, false);
                group.localPosition = position;
                return group;
            }
            T Plain<T>(T renderer, int order) where T : Renderer
            {
                (renderer.shadowCastingMode, renderer.receiveShadows, renderer.sortingOrder) = (UnityEngine.Rendering.ShadowCastingMode.Off, false, order);
                return renderer;
            }
            TextMeshPro Label(string name, Transform parent, Vector3 position, float size, TextAlignmentOptions alignment, Vector2 area, Material material)
            {
                var label = new GameObject(name).AddComponent<TextMeshPro>();
                label.transform.SetParent(parent, false);
                label.rectTransform.sizeDelta = area;
                label.rectTransform.pivot = new Vector2(alignment == TextAlignmentOptions.Left ? 0f : 0.5f, 0.5f);
                label.transform.localPosition = position;
                (label.font, label.fontSharedMaterial, label.alignment, label.color) = (font, material, alignment, Color.white);
                // 3D の TextMesh Pro では、fontSize の 10 が、1 の高さになる。
                (label.fontSize, label.richText, label.textWrappingMode) = (size * 10f, false, TextWrappingModes.NoWrap);
                Plain(label.GetComponent<MeshRenderer>(), 3);
                return label;
            }
            MeshFilter Shape(string name, Transform parent, int order)
            {
                var shape = new GameObject(name).AddComponent<MeshFilter>();
                shape.transform.SetParent(parent, false);
                Plain(shape.gameObject.AddComponent<MeshRenderer>(), order).sharedMaterial = pillMaterial;
                return shape;
            }

            var clock = Group("Clock", root.transform, Vector3.zero);
            // 頭へ向けて回すので（ElfInfo.FaceClock）、日付と時刻を、両方の中ほどを原点にして 1 つにまとめる。
            // 左の余白は、ELF-MN1 の視野角（Sony の仕様で上下左右 25 度。既定の距離で横へ約 17 cm）の中で、日時の左端がパネルの端で切れない大きさにする。
            var dateTime = Group("DateTime", clock, new Vector3(-0.24f, -0.1f, 0f));
            var date = Label("Date", dateTime, new Vector3(-0.185f, 0.065f, 0f), 0.05f, TextAlignmentOptions.Left, new Vector2(0.5f, 0.07f), shadowed);
            var time = Label("Time", dateTime, new Vector3(-0.19f, -0.025f, 0f), 0.15f, TextAlignmentOptions.Left, new Vector2(0.5f, 0.2f), shadowed);
            // 髪に重なっても奥行きが食い違いにくいよう、パネルの面より手前に出す。手前に出すほど、頭を左へ動かしたときに右へずれ、パネルの端で切れやすい。
            var timer = Group("Timer", clock, new Vector3(0.3f, -0.137f, -0.05f));
            // アバターの表情の記号（sortingOrder 0）より手前に描く。
            var disc = Shape("Disc", timer, 1);
            var track = Shape("Track", timer, 2);
            var ring = Shape("Ring", timer, 3);
            var cycle = Label("Cycle", timer, new Vector3(0f, 0.062f, 0f), 0.036f, TextAlignmentOptions.Center, new Vector2(0.2f, 0.05f), font.material);
            var left = Label("Left", timer, Vector3.zero, 0.072f, TextAlignmentOptions.Center, new Vector2(0.24f, 0.09f), font.material);
            var phase = Label("Phase", timer, new Vector3(0f, -0.062f, 0f), 0.036f, TextAlignmentOptions.Center, new Vector2(0.2f, 0.05f), font.material);
            // 取り組む項目の名前。2 行にすると、仕事をするアバターの髪に重なるので、1 行に収まらない名前は末尾を省く。
            // 名前の長さに関係なく、地の右端を円の右端に揃える。幅は全角 5 字分。左へ広げると、左下から見たときに、立ち姿のアバターの目に重なる。
            var todo = Label("Todo", timer, new Vector3(0.034f, -0.225f, 0f), 0.032f, TextAlignmentOptions.TopRight, new Vector2(0.162f, 0.12f), font.material);
            (todo.overflowMode, todo.textWrappingMode) = (TextOverflowModes.Ellipsis, TextWrappingModes.NoWrap);
            timer.gameObject.SetActive(false);

            var caption = Group("Caption", root.transform, Vector3.zero);
            var text = Label("Text", caption, Vector3.zero, 0.058f, TextAlignmentOptions.Center, new Vector2(0.86f, 0.16f), font.material);
            // 2 行ずつに分けて出す。
            (text.textWrappingMode, text.overflowMode, text.lineSpacing) = (TextWrappingModes.Normal, TextOverflowModes.Page, -20f);
            var rounded = RoundedSprite();
            SpriteRenderer Pill(string name, Transform parent, int order)
            {
                var pill = new GameObject(name).AddComponent<SpriteRenderer>();
                pill.transform.SetParent(parent, false);
                (pill.sprite, pill.drawMode, pill.sharedMaterial) = (rounded, SpriteDrawMode.Sliced, pillMaterial);
                Plain(pill, order);
                return pill;
            }
            var pill = Pill("Pill", caption, 10);
            var todoPill = Pill("TodoPill", timer, 2);
            todoPill.enabled = false;
            text.GetComponent<MeshRenderer>().sortingOrder = 11;
            caption.gameObject.SetActive(false);
            root.SetActive(false);
            var info = root.AddComponent<ElfInfo>();
            Set(info, ("clockRoot", clock), ("dateTimeRoot", dateTime), ("date", date), ("time", time), ("timerRoot", timer.gameObject),
                ("timerCycle", cycle), ("timerLeft", left), ("timerPhase", phase), ("timerTodo", todo), ("timerTodoPill", todoPill), ("timerDisc", disc), ("timerTrack", track), ("timerRing", ring),
                ("captionRoot", caption), ("captionText", text), ("captionPill", pill));
            System.IO.Directory.CreateDirectory($"{GeneratedDirectory}/Resources");
            PrefabUtility.SaveAsPrefabAsset(root, $"{GeneratedDirectory}/Resources/{nameof(ElfInfo)}.prefab");
            UnityEngine.Object.DestroyImmediate(root);
        }

        // 角の丸い地。角の半径は、パネルの幅の 4%。Unity の組み込みの UI のスプライトは角が 4 画素で、この大きさに伸ばすと、縁がぼやける。
        static Sprite RoundedSprite()
        {
            const int Size = 128;
            const float Radius = 0.04f;
            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            texture.SetPixels(Enumerable.Range(0, Size * Size).Select(i =>
            {
                var fromCenter = new Vector2(i % Size + 0.5f, i / Size + 0.5f) - Vector2.one * (Size / 2f);
                return new Color(1f, 1f, 1f, Mathf.Clamp01(Size / 2f - fromCenter.magnitude));
            }).ToArray());
            texture.Apply();
            AssetDatabase.CreateAsset(texture, $"{GeneratedDirectory}/ElfInfoPill.asset");
            var sprite = Sprite.Create(texture, new Rect(0f, 0f, Size, Size), Vector2.one / 2f, Size / 2f / Radius, 0, SpriteMeshType.FullRect, Vector4.one * (Size / 2f - 1f));
            AssetDatabase.AddObjectToAsset(sprite, texture);
            return sprite;
        }

        // iPad と iPhone の画面は UI Toolkit の UIDocument に、Unity 公式の App UI で描く。PanelSettings のテーマは
        // App UI の既定（App UI.tss）に同梱の日本語の書体を当てたもの（CompanionTheme.tss）、大きさの扱いは
        // App UI のサンプル（UI Kit）の PanelSettings と同じ値にする（Reference DPI は、App UI が端末の値に直す）。
        static (CompanionScreen, ScreenMessageWindow, ScreenMessageWindow) AddScreen(Settings settings, Camera camera, AIAvatar aiAvatar, SpeechAnalyzerListener listener)
        {
            var theme = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>(ThemePath)
                ?? throw new InvalidOperationException($"画面のテーマ {ThemePath} を読めない");
            var panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelSettings.themeStyleSheet = theme;
            panelSettings.scaleMode = PanelScaleMode.ConstantPhysicalSize;
            panelSettings.referenceDpi = 127.5f;
            panelSettings.fallbackDpi = 96f;
            AssetDatabase.CreateAsset(panelSettings, GeneratedDirectory + "/PanelSettings.asset");

            var screenObject = new GameObject(nameof(CompanionScreen));
            var document = screenObject.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            var screen = screenObject.AddComponent<CompanionScreen>();
            Set(screen,
                ("document", document),
                ("screenCamera", camera),
                ("aiAvatar", aiAvatar),
                ("listener", listener),
                ("avatarDisplayName", settings.AvatarName),
                ("buildInfo", settings.BuildInfo));
            var userWindow = screenObject.AddComponent<ScreenMessageWindow>();
            Set(userWindow, ("screen", screen), ("isUser", true));
            var characterWindow = screenObject.AddComponent<ScreenMessageWindow>();
            Set(characterWindow, ("screen", screen), ("isUser", false));
            return (screen, userWindow, characterWindow);
        }

        [Serializable]
        sealed class VoiceSampleList
        {
            public VoiceSample[] voices;
        }

        [Serializable]
        sealed class VoiceSample
        {
            public string id;
            public string sample;
        }

        // 素材リポジトリから写した試し聞きの音声を、Voices.json の sample の名前で読む。実行時は音声が無い声を合成に落とすので、
        // 写し損ねても動いてしまい気づけない。1 つでも無ければビルドを止める。
        static AudioClip[] VoiceSamples(TextAsset voices)
        {
            var names = JsonUtility.FromJson<VoiceSampleList>(voices.text).voices.Select(v => v.sample).ToArray();
            var clips = names.Select(n => AssetDatabase.LoadAssetAtPath<AudioClip>($"{VoiceSamplesDirectory}/{n}")).ToArray();
            var missing = names.Where((n, i) => clips[i] == null).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"試し聞きの音声 {string.Join("、", missing)} が {VoiceSamplesDirectory} に無い（.github/scripts/ios/assets.txt の行か、素材リポジトリの voices/ のファイルの名前が Voices.json の sample とずれていないかを見る）");
            Debug.Log($"[SceneBuilder] 試し聞きの音声 {clips.Length} 個");
            return clips;
        }

        static void Set(UnityEngine.Object target, params (string name, object value)[] values)
        {
            var serialized = new SerializedObject(target);
            foreach (var (name, value) in values)
            {
                var property = serialized.FindProperty(name)
                    ?? throw new InvalidOperationException($"{target.GetType().Name} に {name} がない");
                switch (value)
                {
                    case string text:
                        property.stringValue = text;
                        break;
                    case bool flag:
                        property.boolValue = flag;
                        break;
                    case int number:
                        property.intValue = number;
                        break;
                    case float number:
                        property.floatValue = number;
                        break;
                    case Bounds bounds:
                        property.boundsValue = bounds;
                        break;
                    case Vector3 vector:
                        property.vector3Value = vector;
                        break;
                    case UnityEngine.Object reference:
                        property.objectReferenceValue = reference;
                        break;
                    case null:
                        property.objectReferenceValue = null;
                        break;
                    case string[] texts:
                        property.arraySize = texts.Length;
                        for (var i = 0; i < texts.Length; i++) property.GetArrayElementAtIndex(i).stringValue = texts[i];
                        break;
                    case Vector3[] vectors:
                        property.arraySize = vectors.Length;
                        for (var i = 0; i < vectors.Length; i++) property.GetArrayElementAtIndex(i).vector3Value = vectors[i];
                        break;
                    case UnityEngine.Object[] references:
                        property.arraySize = references.Length;
                        for (var i = 0; i < references.Length; i++) property.GetArrayElementAtIndex(i).objectReferenceValue = references[i];
                        break;
                    default:
                        throw new InvalidOperationException($"{name} の型 {value?.GetType().Name} は扱えない");
                }
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
