using System;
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
using Unity.Cinemachine;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;
using UniGLTF;
using VRM;
using uLipSync;

namespace SrdCompanion.Editor
{
    // アプリのシーンをビルドのたびに組み立てる。シーンはコミットしない。
    // ChatdollKit のコンポーネント（AIAvatar、ModelController など）は、シーン上の 1 つの GameObject に並べ、
    // 非公開の SerializeField で設定する前提で書かれている。Inspector では設定しないので、ここで SerializedObject を使う。
    public static class SceneBuilder
    {
        // CI がビルドのたびに作る物の置き場所。app/.gitignore で外す。
        public const string GeneratedDirectory = "Assets/Generated";
        const string ScenePath = GeneratedDirectory + "/Main.unity";
        const string ThemePath = "Assets/SrdCompanion/UI/CompanionTheme.tss";
        const string VoicesPath = "Assets/SrdCompanion/Voices.json";
        const string VoiceSamplesDirectory = "Assets/VoiceSamples";
        const string LipSyncProfilePath = "Packages/com.hecomi.ulipsync/Assets/Profiles/uLipSync-Profile-Sample-Female.asset";
        const string SrdManagerPrefabPath = "Packages/jp.co.sony.srd/Runtime/Prefabs/PortraitSRDisplayManager.prefab";
        const string SkyboxPath = "Assets/FarlandSkies/Skyboxes/CloudyCrown_04_Sunset/CloudyCrown_Sunset.mat";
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

            var camera = Camera.main;
            // iPhone・iPad の画面のカメラにだけ、Skybox コンポーネントで空を付ける。RenderSettings.skybox に入れると、
            // ELF-MN1 の SRD のカメラ（Clear Flags が Skybox）の後ろまで変わる。
            camera.gameObject.AddComponent<Skybox>().material = Sky();
            camera.clearFlags = CameraClearFlags.Skybox;
            var framing = camera.gameObject.AddComponent<CameraFraming>();
            // 座る身振りの間だけ、AvatarSeat が有効にする（Item 64）。立っている間は CameraFraming がカメラを決める。
            var brain = camera.gameObject.AddComponent<CinemachineBrain>();
            brain.enabled = false;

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
            AddLipSync(avatar);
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
            var bootstrap = avatar.AddComponent<AvatarBootstrap>();
            Set(bootstrap,
                ("avatarName", settings.AvatarName),
                ("profile", settings.Profile),
                ("modelController", modelController),
                ("animatorController", settings.Controller),
                ("screen", screen));
            var activity = avatar.AddComponent<AvatarActivity>();
            Set(activity, ("profile", settings.Profile));
            var routine = AddRoutine(settings, avatar, aiAvatar, modelController, activity);
            var (srdManager, srdSwitch, fit, seatParts, sleepExtent, sleepGround) = AddSpatialRealityDisplay(camera, settings, activity);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, screen.OnDisplayConnectionChanged);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, fit.OnDisplayConnectionChanged);
            var screenRoom = AddScreenRoom();
            var seat = AddSeat(seatParts, activity, framing, screen, brain, screenRoom);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, seat.OnDisplayConnectionChanged);
            var sleep = AddSleep(settings, activity, framing, camera, fit, sleepExtent, sleepGround, screenRoom);
            UnityEventTools.AddPersistentListener(srdSwitch.ConnectionChanged, sleep.OnDisplayConnectionChanged);
            // アクティビティの家具の木（VRSuya の Working、Sleeping など）。アバターのルートの直下に置き、同期レイヤーで動かす。
            // 座っている間は、ParentConstraint がアバターのルートを SeatPoint に置くので、家具もそこに描かれる。
            var props = new System.Collections.Generic.List<Transform>();
            foreach (var withProp in AvatarProfile.Parse(settings.Profile.text).Sequences.Where(a => a.HasProp))
            {
                var prop = AddProp(settings.AvatarName, LayerMask.NameToLayer(FurnitureLayer), withProp.prop);
                props.Add(prop.transform);
                if (withProp.seated)
                {
                    AddSeatCollider(prop);
                    Set(seat, ("workProp", prop.transform));
                }
                if (withProp.groundAtFeet) Set(sleep, ("sleepProp", prop.transform));
            }
            Set(bootstrap, ("props", props.ToArray()));
            UnityEventTools.AddPersistentListener(srdSwitch.DeviceModelUnreadable, screen.OnDeviceModelUnreadable);
            var lookAt = AddLookAt(camera, srdManager, settings, activity);
            var gestures = avatar.AddComponent<AvatarGestures>();
            Set(gestures, ("profile", settings.Profile), ("modelController", modelController), ("dialogProcessor", dialogProcessor));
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
            serializedGestures.ApplyModifiedPropertiesWithoutUndo();
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, gestures.Register);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, activity.Setup);
            // 待機のモードは gestures.Register が登録するので、そのあとに日課を始める。
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, routine.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, framing.Frame);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, lookAt.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, fit.Fit);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, seat.Setup);
            UnityEventTools.AddPersistentListener(bootstrap.AvatarReady, sleep.Setup);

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

        // 写したマテリアルはそのままにし、複製の Skybox/6 Sided の Exposure だけを変えて、ビルドのたびに作る物の置き場所に置く。
        // Exposure は、パステル調の cotomo-1 の地の明るさ（中央値 241）に、空のいちばん明るいチャンネル（青、中央値 149）を
        // 合わせる比（App Store の製品ページのスクリーンショットと、Exposure 1 で撮った画面で測った）。
        static Material Sky()
        {
            var source = AssetDatabase.LoadAssetAtPath<Material>(SkyboxPath)
                ?? throw new InvalidOperationException($"Skybox のマテリアル {SkyboxPath} を読めない");
            var sky = new Material(source);
            sky.SetFloat("_Exposure", 241f / 149f);
            AssetDatabase.CreateAsset(sky, GeneratedDirectory + "/Skybox.mat");
            return sky;
        }

        // ELF-MN1 の表示は Sony の SRD プラグインの PortraitSRDisplayManager に任せる（同梱の Quickstart のとおり、プレハブを
        // そのまま置く）。接続はサンプルと同じく手で行うので IsAutoConnectEnabled を切り、つながるまでは無効にしておく
        // （SrdDisplaySwitch）。アバターの大きさと位置は、読み込まれたときに SrdViewSpaceFit が View Space に合わせる。
        static (SRD.Core.PortraitSRDManager, SrdDisplaySwitch, SrdViewSpaceFit, SeatParts, Bounds sleepExtent, float sleepGround) AddSpatialRealityDisplay(Camera camera, Settings settings, AvatarActivity activity)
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
            // 家具は、SrdViewSpaceFit（ELF-MN1）と AvatarSeat（端末の画面）が、座る身振りの間だけ有効にする。
            furniture.gameObject.SetActive(false);
            var room = AddRoom(srdManager);
            Set(fit,
                ("manager", srdManager),
                ("extent", measured.extent),
                ("room", room),
                ("furniture", furniture),
                ("seatedExtent", measured.seatedExtent),
                ("seatedCenter", measured.seatedCenter),
                ("seatedLoopExtent", measured.seatedLoopExtent),
                ("activity", activity),
                ("sleepExtent", measured.sleepExtent),
                ("sleepGround", measured.sleepGround));
            Transform cameraPoint = null;
            Transform keyboardPoint = null;
            if (measured.seatedStates.Length > 0)
            {
                // 座った姿勢の Head の骨の高さに Head の Radius を足した高さの点。AvatarSeat は、この点の高さだけを使い、
                // カメラの初めの位置の見下ろしの中心を決める。
                cameraPoint = Child(furniture, "SeatedCameraPoint", furniture.gameObject.layer);
                cameraPoint.localPosition = new Vector3(measured.head.x, measured.head.y + measured.headRadius, measured.head.z);
                // 座った姿勢の両手の中ほど。VRSuya のノートパソコンのキーボードの上にある。字幕の帯の上端の線と、カメラの初めの
                // 位置の見下ろしの中心に使う。
                keyboardPoint = Child(furniture, "KeyboardPoint", furniture.gameObject.layer);
                keyboardPoint.localPosition = measured.hands;
            }
            return (srdManager, srdSwitch, fit, new SeatParts(measured.seatedStates, measured.loopStates, furniture, seatPoint, cameraPoint, keyboardPoint, measured.headRadius, room, measured.seatedExtent), measured.sleepExtent, measured.sleepGround);
        }

        sealed class SeatParts
        {
            public readonly string[] SeatedStates, LoopStates;
            public readonly Transform Furniture, SeatPoint, CameraPoint, KeyboardPoint;
            public readonly float HeadRadius;
            public readonly RoomFaces Room;
            public readonly Bounds SeatedExtent;

            public SeatParts(string[] seatedStates, string[] loopStates, Transform furniture, Transform seatPoint, Transform cameraPoint, Transform keyboardPoint, float headRadius, RoomFaces room, Bounds seatedExtent)
            {
                LoopStates = loopStates;
                (SeatedStates, Furniture, SeatPoint, CameraPoint, KeyboardPoint, HeadRadius, Room, SeatedExtent) = (seatedStates, furniture, seatPoint, cameraPoint, keyboardPoint, headRadius, room, seatedExtent);
            }
        }

        // 座る身振りの処理（Item 64）。端末の画面の座っている間のカメラは、Cinemachine の CinemachineCamera に
        // CinemachineRotationComposer と CinemachineGroupFraming を付け、CinemachineTargetGroup（メンバーは AvatarSeat が
        // アバターを読み込んだあとに入れる）を撮る。Group Framing、Rotation Composer、Brain の設定は、どれも Cinemachine の既定値の
        // まま使う。
        static AvatarSeat AddSeat(SeatParts parts, AvatarActivity activity, CameraFraming framing, CompanionScreen screen, CinemachineBrain brain, ScreenRoom screenRoom)
        {
            var targetGroup = new GameObject("SeatedTargetGroup").AddComponent<CinemachineTargetGroup>();
            var seatedCamera = new GameObject("SeatedCamera").AddComponent<CinemachineCamera>();
            seatedCamera.Target.TrackingTarget = targetGroup.transform;
            seatedCamera.gameObject.AddComponent<CinemachineRotationComposer>();
            seatedCamera.gameObject.AddComponent<CinemachineGroupFraming>();
            seatedCamera.gameObject.SetActive(false);
            var seat = new GameObject(nameof(AvatarSeat)).AddComponent<AvatarSeat>();
            Set(seat,
                ("hasSeat", parts.SeatedStates.Length > 0),
                ("activity", activity),
                ("furniture", parts.Furniture),
                ("seatPoint", parts.SeatPoint),
                ("cameraPoint", parts.CameraPoint),
                ("keyboardPoint", parts.KeyboardPoint),
                ("headRadius", parts.HeadRadius),
                ("room", parts.Room),
                ("framing", framing),
                ("screen", screen),
                ("brain", brain),
                ("seatedCamera", seatedCamera),
                ("targetGroup", targetGroup),
                ("seatedExtent", parts.SeatedExtent),
                ("screenPresence", screenRoom.Presence),
                ("screenRoom", screenRoom.Room),
                ("screenWatcher", screenRoom.Watcher),
                ("boxMin", screenRoom.BoxMin),
                ("boxMax", screenRoom.BoxMax));
            return seat;
        }

        // 端末の画面の部屋。ELF-MN1 と同じ部屋（Room.prefab の 2 つ目のインスタンス）で、寝ている間（AvatarSleep、Item 69）と
        // 座っている間（AvatarSeat、Item 64）に使う。接続していない間はプラグインから箱の寸法が得られないので、Sony のプラグインの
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

        // 端末の画面で寝ている間は、ELF-MN1 と同じ部屋（AddScreenRoom）を、ELF-MN1 の見る人の既定の位置から見る（Item 69）。
        static AvatarSleep AddSleep(Settings settings, AvatarActivity activity, CameraFraming framing, Camera camera, SrdViewSpaceFit fit, Bounds sleepExtent, float sleepGround, ScreenRoom screenRoom)
        {
            var sleep = new GameObject(nameof(AvatarSleep)).AddComponent<AvatarSleep>();
            Set(sleep,
                ("activity", activity),
                ("hasSleep", AvatarProfile.Parse(settings.Profile.text).Sequences.Any(a => a.groundAtFeet)),
                ("fit", fit),
                ("framing", framing),
                ("screenCamera", camera),
                ("sleepExtent", sleepExtent),
                ("sleepGround", sleepGround),
                ("screenPresence", screenRoom.Presence),
                ("screenRoom", screenRoom.Room),
                ("screenWatcher", screenRoom.Watcher),
                ("boxMin", screenRoom.BoxMin),
                ("boxMax", screenRoom.BoxMax));
            return sleep;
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
            return room;
        }

        static RoomFaces AddRoom(SRD.Core.PortraitSRDManager srdManager)
        {
            // Presence は接続のときに作られる（SRDManagerBase の初期化が、マネージャーの子の Presence を探し、無ければ作る）ので、
            // ビルドのときは Presence のプロパティが空で、プレハブの子の Presence を名前で取る。
            var presence = srdManager.transform.Find("Presence") ?? throw new InvalidOperationException("SRD のプレハブに Presence がない");
            var room = InstantiateRoom(presence);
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
            return room;
        }

        const float SeatTurnTowardViewer = 45f;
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
        static (GameObject afk, string path) InstantiateAfk(string avatarName, int layer)
        {
            var path = $"{AfkDirectory}/Prefab/VRSuya_AFK_Modular_{avatarName}.prefab";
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
        public static GameObject AddProp(string avatarName, int layer, string root)
        {
            var prop = InstantiateProp(avatarName, layer, root);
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
                prop = InstantiateProp(avatarName, layer, root);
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

        static GameObject InstantiateProp(string avatarName, int layer, string root)
        {
            var (afk, path) = InstantiateAfk(avatarName, layer);
            var prop = afk.transform.Find(root)
                ?? throw new InvalidOperationException($"VRSuya の家具のプレハブ {path} に {root} がない");
            prop.SetParent(null, false);
            UnityEngine.Object.DestroyImmediate(afk);
            prop.gameObject.SetActive(false);
            return prop.gameObject;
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
            var upper = points.Where(p => p.y > top - 0.01f).ToArray();
            var axis = new Vector3(upper.Average(p => p.x), 0f, upper.Average(p => p.z));
            float Radial(Vector3 p) => Vector2.Distance(new Vector2(p.x, p.z), new Vector2(axis.x, axis.z));
            var seatRadius = points.Where(p => p.y > top - 0.1f).Max(Radial);
            var rim = points.Where(p => Radial(p) > seatRadius * 0.95f).ToArray();
            var thickness = top - rim.Min(p => p.y);
            var radius = thickness / 2f;
            var colliders = new System.Collections.Generic.List<VRMSpringBoneColliderGroup.SphereCollider>();
            var group = new GameObject("SeatCollider") { layer = afk.layer }.transform;
            group.SetParent(chair.transform, false);
            var scale = Mathf.Max(group.lossyScale.x, group.lossyScale.y, group.lossyScale.z);
            for (var x = -seatRadius; x <= seatRadius; x += radius)
                for (var z = -seatRadius; z <= seatRadius; z += radius)
                {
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

        // ELF-MN1 に合わせるアバターの範囲を、ビルドのたびに、そのビルドの VRM で数える。実行時と同じく UniVRM の
        // VrmUtility で読み、アバターごとの設定（ツノと羽を隠す）を当ててから、SrdViewSpaceFit.MeasureAnimation で数える。
        // IMERIS.json に seated の身振りがあれば、その姿勢を椅子に座らせて、SrdViewSpaceFit.MeasureSeated で別に数える。
        static (Bounds extent, Bounds seatedExtent, Bounds seatedLoopExtent, Vector3 seatedCenter, string[] seatedStates, string[] loopStates, Vector3 hands, Vector3 head, float headRadius, Bounds sleepExtent, float sleepGround) MeasureAvatar(Settings settings, Transform furniture, Transform seatPoint)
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
                var seated = profile.Sequences.Where(a => a.seated).ToArray();
                var sleeps = profile.Sequences.Where(a => a.groundAtFeet).ToArray();
                // 座る身振りの状態とクリップ。Intro と Outro があれば、Intro、Loop、Outro の 3 つ（AnimatorBuilder.AddSequence）。
                var seatedStates = seated.SelectMany(a => new[] { (state: a.IntroState, clip: a.intro, activity: a), (state: a.LoopState, clip: a.loop, activity: a), (state: a.OutroState, clip: a.outro, activity: a) }).ToArray();
                // アクティビティ（座る、寝るなど。Item 74）のクリップは、立っている範囲に数えない。座る姿勢は椅子の上にあり、横になった
                // 姿勢は範囲が横に広がり、既定の倍率が変わるため。家具のクリップ（同期レイヤーのモーション）も数えない。
                // Humanoid の曲線が無いクリップを SampleAnimation で当てると、アバターの最低点が -0.73 m になり、立ち姿が箱の床から
                // 浮いた（ビルド 503）。
                var skipClips = profile.Sequences.SelectMany(a => new[] { a.intro, a.loop, a.outro })
                    .Select(AnimatorBuilder.Load)
                    .Concat(profile.Sequences.Where(a => a.HasProp).SelectMany(a => new[] { a.introObject, a.loopObject, a.outroObject }).Select(AnimatorBuilder.LoadObject))
                    // AnimatorBuilder が Generated に作った家具のクリップの複製（缶の Constraint の曲線を結び付け直したもの）も数えない。
                    .Concat(settings.Controller.animationClips.Where(c => !c.isHumanMotion))
                    .ToArray();
                foreach (var (_, clip, _) in seatedStates) CheckSeatedImport(clip);
                // 家具の大きさは変えない。VRSuya のアバター別のプレハブは、Offset でそのアバターの大きさに合わせてあり、
                // Animator.humanScale を掛けると大きさを 2 回当てる（Item 64 の設計のレビューの失うもの 8）。
                // 服装（outfits）は着せ替えずに、全部の服を表示したまま数える。実行時に服を替えても、SrdViewSpaceFit は大きさを
                // 当て直さない（表示の途中では大きさを変えない）ので、どの服でも箱からはみ出さない範囲にする。
                var extent = SrdViewSpaceFit.MeasureAnimation(instance.gameObject, skip: skipClips);
                // 返答のタグで出す表情（エモートの記号は頭の横に出る）も、身振りの全部の姿勢で数えに入れる。記号ごとに
                // 別の頂点なので、全部を同時に 100 にして 1 周で数える。
                if (profile.faces.Length > 0)
                {
                    profile.SetFaceMorphs(instance.gameObject, 100f);
                    var withFaces = SrdViewSpaceFit.MeasureAnimation(instance.gameObject, "（表情つき）", skipClips);
                    Debug.Log($"[SRD] 表情をすべて出したときの範囲: {withFaces.size:F3} m（最小 {withFaces.min:F3}、最大 {withFaces.max:F3}）、出さないとき {extent.size:F3} m（最小 {extent.min:F3}、最大 {extent.max:F3}）");
                    extent.Encapsulate(withFaces);
                }
                Debug.Log($"[SRD] アバターの範囲を数えた（ビルド時、{watch.ElapsedMilliseconds} ms）: {settings.AvatarName} {extent.size:F3} m");
                // 寝るクリップ（Item 69）の範囲。MeasureAnimation の SampleAnimation は Bake Into Pose を反映しないので、座る身振りと
                // 同じ MeasureSeated（Animator.Play で再生する）で数える。家具は無いので、家具の根と座る点に、アバターのルートの位置の
                // 空の Transform を渡し、ルートの座標の範囲を得る。
                var sleepExtent = new Bounds();
                var sleepGround = 0f;
                if (sleeps.Length > 0)
                {
                    var origin = new GameObject("SleepMeasureOrigin").transform;
                    origin.SetPositionAndRotation(instance.transform.position, instance.transform.rotation);
                    var animator = instance.GetComponent<Animator>();
                    GameObject prop = null;
                    try
                    {
                        // AnimatorBuilder の状態は、パラメーターが自分の値と違うと待機へ戻る遷移を持つ。Animator.Play だけでは、
                        // 寝る状態から待機へ遷移し、立った姿勢を数えた。MeasureSeated が、パラメーターを寝る状態の値にしてから数える。
                        (Bounds bounds, float footMin) MeasureSleep()
                        {
                            var bounds = new Bounds();
                            var footMin = float.MaxValue;
                            foreach (var sleep in sleeps)
                            {
                                var param = profile.BaseParamOf(sleep);
                                var states = new[] { (sleep.IntroState, AnimatorBuilder.Load(sleep.intro), param), (sleep.LoopState, AnimatorBuilder.Load(sleep.loop), param), (sleep.OutroState, AnimatorBuilder.Load(sleep.outro), param) };
                                var measured = SrdViewSpaceFit.MeasureSeated(instance.gameObject, origin, origin, states);
                                if (bounds.size == Vector3.zero) bounds = measured.bounds;
                                else bounds.Encapsulate(measured.bounds);
                                footMin = Mathf.Min(footMin, measured.footMin);
                            }
                            return (bounds, footMin);
                        }
                        (sleepExtent, sleepGround) = MeasureSleep();
                        Debug.Log($"[SRD] 寝るクリップの範囲を数えた（抱き枕なし）: {sleepExtent.size:F3} m（最小 {sleepExtent.min:F3}、最大 {sleepExtent.max:F3}。アバターのルートの座標）、足の最低点 {sleepGround:F3} m");
                        // 抱き枕（Item 69）を、実行時と同じくアバターのルートの直下に置き、同期レイヤーで動かしたまま数える。
                        // 抱き枕を範囲に含めないと、ELF-MN1 の箱と端末の画面の部屋の壁に、抱き枕が掛かる。
                        if (sleeps.Any(a => a.HasProp))
                        {
                            prop = AddProp(settings.AvatarName, LayerMask.NameToLayer(FurnitureLayer), sleeps.First(a => a.HasProp).prop);
                            prop.transform.SetParent(instance.transform, false);
                            animator.Rebind();
                            (sleepExtent, _) = MeasureSleep();
                            Debug.Log($"[SRD] 寝るクリップの範囲を数えた（抱き枕あり）: {sleepExtent.size:F3} m（最小 {sleepExtent.min:F3}、最大 {sleepExtent.max:F3}。アバターのルートの座標）");
                        }
                    }
                    finally
                    {
                        animator.SetInteger(AnimatorBuilderNames.ParameterName, 0);
                        UnityEngine.Object.DestroyImmediate(origin.gameObject);
                        if (prop != null)
                        {
                            UnityEngine.Object.DestroyImmediate(prop);
                            animator.Rebind();
                        }
                    }
                }
                if (seated.Length == 0) return (extent, new Bounds(), new Bounds(), Vector3.zero, Array.Empty<string>(), Array.Empty<string>(), Vector3.zero, Vector3.zero, 0f, sleepExtent, sleepGround);
                // 表情は、上で全部を 100 にしたまま数える。
                // 両手と頭（字幕の帯とカメラの初めの位置）と、ELF-MN1 で寄せる倍率の範囲は、座って作業している Loop の姿勢だけで数える。
                // 家具（VRSuya の Working の木）は、このアバターの複製に置かないので、範囲に入らない。
                var loopStates = seated.Select(a => a.LoopState).ToArray();
                var (seatedExtent, seatedLoopExtent, seatedCenter, hands, head, headRadius, _) = SrdViewSpaceFit.MeasureSeated(instance.gameObject, furniture, seatPoint,
                    seatedStates.Select(s => (s.state, AnimatorBuilder.Load(s.clip), profile.BaseParamOf(s.activity))), loopStates);
                Debug.Log($"[SRD] 座る身振りの範囲を数えた（ビルド時、{watch.ElapsedMilliseconds} ms）: {seatedExtent.size:F3} m（最小 {seatedExtent.min:F3}、最大 {seatedExtent.max:F3}、座ったアバターの中ほど {seatedCenter:F3}、"
                    + $"Loop だけの範囲 {seatedLoopExtent.size:F3} m（最小 {seatedLoopExtent.min:F3}、最大 {seatedLoopExtent.max:F3}）、両手の中ほど {hands:F3}、Head {head:F3}、Head の Radius {headRadius:F3}。家具の根の座標）");
                return (extent, seatedExtent, seatedLoopExtent, seatedCenter, seatedStates.Select(s => s.state).ToArray(), loopStates, hands, head, headRadius, sleepExtent, sleepGround);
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

        // 会話の無い間の日課（Item 74）。IMERIS.json の routine の分を秒にして渡す。確認のときは RoutineCheck.Shorten が縮める。
        static AvatarRoutine AddRoutine(Settings settings, GameObject avatar, AIAvatar aiAvatar, ModelController modelController, AvatarActivity activity)
        {
            var profile = AvatarProfile.Parse(settings.Profile.text);
            var unknown = profile.routine.SelectMany(s => s.activities).Where(id => !profile.activities.Any(a => a.id == id)).ToArray();
            if (unknown.Length > 0 || profile.routine.Any(s => s.activities.Length == 0))
                throw new InvalidOperationException($"routine の activities に、activities に無い id（{string.Join("、", unknown)}）か、空のステップがある");
            var routine = avatar.AddComponent<AvatarRoutine>();
            Set(routine, ("aiAvatar", aiAvatar), ("modelController", modelController), ("activity", activity));
            var serialized = new SerializedObject(routine);
            var steps = serialized.FindProperty("steps");
            steps.arraySize = profile.routine.Length;
            for (var i = 0; i < profile.routine.Length; i++)
            {
                var step = profile.routine[i];
                var element = steps.GetArrayElementAtIndex(i);
                var ids = element.FindPropertyRelative("activities");
                ids.arraySize = step.activities.Length;
                for (var k = 0; k < step.activities.Length; k++) ids.GetArrayElementAtIndex(k).stringValue = step.activities[k];
                element.FindPropertyRelative("minSeconds").floatValue = step.minutes * 60f;
                element.FindPropertyRelative("maxSeconds").floatValue = Mathf.Max(step.minutes, step.maxMinutes) * 60f;
                element.FindPropertyRelative("finishOnWake").boolValue = step.finishOnWake;
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
            return routine;
        }

        // uLipSyncHelper.ConfigureViseme は、実行時には口の形と BlendShape の対応だけを作り、uLipSync 本体と
        // そのイベントのつなぎは Editor でしか作らない（#if UNITY_EDITOR）。同じものをここで作っておく。
        static void AddLipSync(GameObject avatar)
        {
            var profile = AssetDatabase.LoadAssetAtPath<Profile>(LipSyncProfilePath)
                ?? throw new InvalidOperationException($"uLipSync のプロファイル {LipSyncProfilePath} を読めない");
            var lipSync = avatar.AddComponent<uLipSync.uLipSync>();
            lipSync.profile = profile;
            var blendShape = avatar.AddComponent<uLipSyncBlendShape>();
            UnityEventTools.AddPersistentListener(lipSync.onLipSyncUpdate, blendShape.OnLipSyncUpdate);
            avatar.AddComponent<VRMuLipSyncHelper>();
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
