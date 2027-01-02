using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // アバターごとの設定。Assets/SrdCompanion/Avatars/<VRM のファイル名>.json に置く。
    // VRM は利用者が用意したファイル（服を足した VRM は tools/outfit の変換で作る）で、アプリは書き換えない。
    // 見せ方の違いはここに書き、読み込んだあとに当てる。
    [Serializable]
    public sealed class AvatarProfile
    {
        // 姿勢と場所を持つ行動（アクティビティ。Item 74）。id が stand のものは、立っている待機のクリップ（clips）だけを持つ。
        // ほかは、VRSuya の「VRChat AFK 3種セット」のモードで、Intro、Loop、Outro と家具のクリップを持つ。
        public Activity[] activities = Array.Empty<Activity>();

        // 会話の無い間（ChatdollKit の AIAvatar の Sleep のモード）の過ごし方（AvatarRoutine。Item 82）。
        // ふだん（everyday）は、条件を満たす候補から重みで抽選する。ポモドーロ（pomodoro）は、利用者がメニューで始める。
        public Everyday[] everyday = Array.Empty<Everyday>();
        public Pomodoro pomodoro = new();
        // 利用者に頼まれてすること（「コーヒーいれて」「掃除して」）。
        public Errand[] errands = Array.Empty<Errand>();
        // 座っているアクティビティの Loop に重ねる、うとうとする表情（すやすや〜アニメーション〜。AvatarDoze）。
        public Doze doze = new();

        // 返答のタグ [anim:名前] で動かす身振り。layer が true のものは、待機に重ねる加算のレイヤーに置く
        // （Anime Girl Idle Animations の Readme の「Animation Layers in additive mode」の使い方）。
        public Motion[] gestures = Array.Empty<Motion>();

        // 状態が遷移する間か、ある状態の間だけ、腕を体から離す量（TransitionArms）。合うものが複数あれば、全部を足す。
        public ArmArc[] armArcs = Array.Empty<ArmArc>();

        [Serializable]
        public sealed class ArmArc
        {
            // 遷移元と遷移先の、Animator の状態の名前。空なら、どの状態でも合う。
            public string from;
            public string to;
            // 空でなければ、遷移の間ではなく、この状態の間ずっと回す。遷移の間は、この状態の重みの分だけ回す。
            public string state;
            // 上着（jacket.meshes）を着ている間だけ（with）、着ていない間だけ（without）、空ならどちらでも。上着は体から離れて垂れるので、
            // 手と前腕が当たる位置が、上着の無い服と違う。
            public string jacket;
            // 量がいちばん大きくなる、遷移の進み（0〜1）。手が遷移の終わり近くで体に入るときは、後ろへずらす。
            public float peak = 0.5f;
            public ArmTurn left = new ArmTurn();
            public ArmTurn right = new ArmTurn();
        }

        // 回す角度（度）。遷移では、量がいちばん大きいときの角度。open は肩から体の横へ、forward は肩から体の前へ、elbow は手の位置を変えずに肘だけを外へ。
        [Serializable]
        public sealed class ArmTurn
        {
            public float open;
            public float forward;
            public float elbow;
        }

        [Serializable]
        public sealed class Motion
        {
            // [anim:名前] の名前で、Animator のステートの名前にもする。
            public string name;
            // クリップ（プロジェクトからのパス）。
            public string clip;
            // clip に足す差分のクリップ（AnimatorBuilder.Fitted）。加算でない身振りと待機だけで使う。空なら clip のまま。
            public string fit;
            public bool layer;
            // true なら、この身振りの間だけ、見る人の方を向く LookAtIK の重みを 0 に下げる（AvatarLookAt。加算のレイヤーと
            // ベースのレイヤーのどちらの身振りでも）。頭や背骨の向きを変える身振り（うなずき、首振り）は、LookAtIK が
            // アニメーションのあとで頭と背骨を見る人の方へ向け直すと見えなくなる。
            public bool releaseLookAt;
            // true なら、releaseLookAt の間も、外す直前の頭と背骨の上下の向きを残し、その上に身振りを重ねる（AvatarLookAt。加算のレイヤーの身振りだけ）。
            // false なら、待機のクリップの向き（見る人の高さより下）まで下がる。うなずきや、うつむく身振りは、下がる分も動きに見えるので false にする。
            public bool keepLookAt;
            // 返答の身振りで、ループするクリップを続ける秒。0 なら、ChatdollKit が表情に使う既定の長さ（AvatarGestures.Register）。
            // 1 つの姿勢で止まるクリップは、既定の長さでは止まって見えるので、短くする。
            public float seconds;
            // true なら、この身振りの間、体に入った腕を外へ出す（DanceArms）。加算でない身振りだけで使う。
            public bool clearArms;
        }

        [Serializable]
        public sealed class Activity
        {
            // 同じ姿勢のアクティビティに付ける名前（立つ姿勢は stand）。同じ名前のアクティビティは、同じ構図で映す（SrdViewSpaceFit）。空なら id。
            public string posture;
            // stand、work、drink、sleep。Loop の Animator のステートの名前と、ChatdollKit の待機のモードの名前にもする。
            public string id;
            // stand の待機のクリップ。ModelController.AddIdleAnimation で、同じ重みで抽選する。先頭が BaseParam 0。
            public Motion[] clips = Array.Empty<Motion>();
            // Intro、Loop、Outro のクリップと、同時に再生する家具のクリップ（同期レイヤー。AnimatorBuilder.AddPropLayer）。
            // intro と outro を省くと、Loop のクリップを Intro と Outro の状態にも置く（3D箱の読書中エモートセットと、きなこ置き場の寝落ちゲームのクリップは Loop だけ）。
            public string intro;
            public string loop;
            public string outro;
            // intro、loop、outro に足す差分のクリップ（AnimatorBuilder.Fitted）。空なら足さない。
            public string introFit;
            public string loopFit;
            public string outroFit;
            // 指の動きが無いクリップに、右手の指の値を足すクリップ（AnimatorBuilder.WithFingers）。左手にも同じ値を足す。
            public string fingers;
            public bool fingersOfRightOnly;
            // 右手だけ別の物を持つとき、右手の指に使うクリップ。
            public string rightFingers;
            // 太い柄を握るときの、指の閉じ方。fingers の値を、closedFingers のクリップの値へ、closedFingersWeight の割合だけ寄せる。省くと寄せない。
            // 1 つのクリップの値をそのまま使わないのは、導入済みのクリップに、直径 2.3 cm の柄に沿う指の値が無いため。
            // 指を動かすクリップを全部読み、柄が通る空洞の半径を測った。輪が柄より小さい（SnackEat_*）か、指が開いている（Kirisame_AFK001 など）かのどちらかだった。
            public string closedFingers;
            public float closedFingersWeight;
            public string introObject;
            // introObject に足す差分のクリップ（AnimatorBuilder.Fitted）。空なら introObject のまま。
            public string introObjectFit;
            public string loopObject;
            // true なら、家具の大きさも、introObject の最初の値でシーンに置く（SceneBuilder.ApplyIntroScales）。Loop の間は、
            // introObject の最後の大きさと位置を保つ（AnimatorBuilder.WithIntroEnd）。
            public bool introScales;
            public string outroObject;
            // outroObject に足す差分のクリップ（AnimatorBuilder.Fitted）。空なら outroObject のまま。
            public string outroObjectFit;
            // 家具のクリップが無い家具の木のうち、Loop のクリップの Humanoid でない曲線（パスが空でない曲線。本の骨）が動かす木の名前。
            // 空でなければ、Loop のクリップを AnimatorBuilder が、Humanoid の曲線だけの複製（ベースのレイヤー）と、ほかの曲線を
            // この名前の下へ付け替えた複製（同期レイヤー）に分け、家具が見えている間だけ表示する。
            public string splitProp;
            // Loop のクリップの曲線のパスは、このノード（splitProp の木の中）をアバターのルートとして書かれている。空なら splitProp の直下。
            // 本のプレハブ（Book_Red）は、本の FBX（Armature と Book のメッシュ）を Book_AdjustPosition/Book に置いている。
            public string splitRoot;
            // 家具のクリップ（introObject など）の、from のノードの m_IsActive の曲線だけを、to のノードの曲線に付け替えた複製を使う
            // （食べるお菓子が、VRSuya の飲むモードの缶の表示の時刻を使う）。
            public PropRename[] objectRenames = Array.Empty<PropRename>();
            // 同時に再生する表情のクリップ（Body の BlendShape の曲線。AnimatorBuilder.AddFacialLayer）。
            public string introFacial;
            public string loopFacial;
            public string outroFacial;
            // 表情のクリップの BlendShape の名前を、アバターの名前に替える（VRSuya の IMERIS 用プレハブの Modular Avatar
            // Animation Clip Blendshape Rename と同じ値）。
            public BlendShapeRename[] facialRenames = Array.Empty<BlendShapeRename>();
            // 家具のクリップが動かす木の名前（アバターのルートからのパス。VRSuya の Working、Drinking、Sleeping。phone は
            // スマホの RightHand とビーズクッションの Offset の 2 つ）。
            public string[] props = Array.Empty<string>();
            // 木を取り出すプレハブ（プロジェクトからのパス）。空なら VRSuya の VRChat AFK 3種セットのアバター別のプレハブ。
            public string prefab;
            // 家具のマテリアルを、アクティビティに入るたびに、同じ確率でどれかに替える（phone のビーズクッション）。
            public PropMaterialSet[] materialSets = Array.Empty<PropMaterialSet>();
            // true なら、Loop の途中でうとうとする（AvatarDoze）。
            public bool doze;
            // true なら、うとうとが Deep に入る時刻に、このアクティビティを終えて sleep へ移る（AvatarRoutine）。手で物を持ち続ける
            // Loop（phone と work）が、目を閉じたまま物を持ち上げた姿勢にならないようにする（Item 88）。
            public bool dozeToSleep;
            // 家具のクリップが持ち上げる骨（アバターのルートからのパス）。持ち上がった分だけ、PropGrounding がアバターのルートを下げる。
            public string groundBone;
            // groundBone が Loop で持ち上がる高さ（m）。ルートを下げる量の上限にする。Outro では骨がこれより大きく動き、ルートを
            // 1.5 m 下げて、靴が床の下へ入った（Item 82）。
            public float loopDrop;
            // true なら、アバターのルートを椅子の SeatPoint に置く（AvatarSeat）。
            public bool seated;
            // Loop の間だけ、アバターのルートを、ルートの座標で x、z だけ動かし、y（床からの高さ）を lift だけ上げ、yaw（度）だけ回す
            // （AvatarPlacement）。寝る間はベッドの高さに上げ（lift）、スマホは、顔がスマホに隠れない向きへ回す（yaw）。SceneBuilder は、
            // この姿勢で範囲を数える。
            public Placement placement;
            // アクティビティをする内装。書かなければ寝室。
            public Room room = new();
            // 0 より大きければ、候補や頼まれたことの長さによらず、この秒数だけする（1 度だけ見せる動作。AvatarRoutine）。
            public float seconds;
            // true なら、LookAtIK の重みを 0 にし、頭と背骨をクリップのままにする（AvatarLookAt）。
            public bool releaseLookAt;
            // Loop の間だけ出す表情（faces の名前。AvatarRoutine）。
            public string loopFace;
            // true なら、横になる動き。SceneBuilder が、Loop の範囲を頭の側の端から膝までにする（脚の先は窓の横へ出る）。
            public bool lying;
            // 胸の揺れ骨の、元の向きからの角度（度）の上限。0 なら DanceCloth の EverydayLimit。肘を外へ出さない（clearElbows が false の）読書では、
            // EverydayLimit だと、布が腕をよけきれず、前腕が布に入る。
            public float bustLimit;
            // true なら、この動きの間、手の位置と向きを変えずに、体に入った肘と前腕を外へ出す（DanceArms）。read_sit、read_cross、read_seiza で
            // 使わないのは、右腕を胸の前に回したときに、外へ出した上腕が、ルームウェアの右の肩紐に重なり、紐が途切れて見えるためである。
            public bool clearElbows;
            // Loop の間の倍率を求める枠（SrdViewSpaceFit.Solve の widthFraming と topLimit）。0 のままなら、SrdViewSpaceFit の既定の枠。
            public Framing framing;
            // true なら、Loop の間、顔と手ではなく、体と服の左右の端を中央に置く（SrdViewSpaceFit.SolvePosture）。
            public bool centerBody;
            // 0 より大きければ、Loop の間だけ、首と頭を、この角度（度）だけ起こす（AvatarHeadPitch）。
            public float headPitchUp;
            // 返答のタグ [anim:tag] でも始める。holdSec は、そのタグで始めたときの長さ（AvatarGestures）。
            public string tag;
            public float holdSec;
            // VRSuya の Animator Controller（VRSuya_AFK_ActionLayer.controller）の、このモードの遷移の値（秒。Fixed Duration）。
            public Transitions transitions;
            // 家具の木の中で、VRChat の Parent Constraint が付いていたノード（飲むモードの缶を持つ右手）。AvatarBootstrap が Unity の
            // ParentConstraint を付け、AnimatorBuilder が家具のクリップの曲線をそれに結び付け直す。
            public PropConstraint[] constraints = Array.Empty<PropConstraint>();
            // 食べるお菓子（SnackBite）の設定。JSON に無いアクティビティも、既定の値の実体を持つので、HasSnack で見分ける。
            public Snack snack;
            public bool HasSnack => snack != null && snack.bites > 0;
            // アクティビティの間、上半身を、お菓子の種類ごとのクリップ（SnackKind.upperBody）にするか（AnimatorBuilder.AddUpperBodyLayer）。
            public bool HasUpperBody => HasSequence && HasSnack && snack.kinds.All(k => !string.IsNullOrEmpty(k.upperBody));

            public bool HasSequence => !string.IsNullOrEmpty(loop);
            public string IntroClip => string.IsNullOrEmpty(intro) ? loop : intro;
            public string OutroClip => string.IsNullOrEmpty(outro) ? loop : outro;
            public bool SplitsProp => !string.IsNullOrEmpty(splitProp);
            // 家具の木を、プレハブのまま有効にして置くか。phone の RightHand と Offset は、ルートに m_IsActive の曲線が無い。
        // 読書の本とお菓子は、ルートの m_IsActive の曲線が、アクティビティの間だけ有効にする。
        public bool PropStartsActive => !string.IsNullOrEmpty(prefab) && !SplitsProp && objectRenames.Length == 0;
        public bool HasProp => HasSequence && props.Length > 0 && (SplitsProp || !string.IsNullOrEmpty(introObject) && !string.IsNullOrEmpty(loopObject) && !string.IsNullOrEmpty(outroObject));
            public bool HasFacial => !string.IsNullOrEmpty(loopFacial);
            public string IntroFacial => string.IsNullOrEmpty(introFacial) ? loopFacial : introFacial;
            public string OutroFacial => string.IsNullOrEmpty(outroFacial) ? loopFacial : outroFacial;
            // groundBone のあるアクティビティ（phone）は、Intro を 2 つの状態に分け、間の区間（introSkip。クリップの正規化した時刻の
            // [始まり, 終わり]）を、Animator の遷移で飛ばす（Item 87）。足が床より下に入る区間を、クリップのとおりに再生すると、
            // AvatarGrounding が Hips を持ち上げて、世界の座標で Hips が 0.5 m 近く跳ねるため。値の出どころは skipSource に書く。
            public float[] introSkip = Array.Empty<float>();
            public string skipSource;
            public bool HasSkip => introSkip.Length == 2;
            public string IntroBState => id + "_intro_b";
            public string IntroState => id + "_intro";
            public string LoopState => id;
            public string OutroState => id + "_outro";
        }

        // work の Loop は、座った頭の上端をパネルの上の辺へ近づけるまで寄り、幅は枠に収めない（机と椅子の左右はパネルの外へ出る）。
        // 見る人の目がいつも箱の上の面より上にあるので、頭がパネルの中ほどにあると見下ろす角が約 23 度になり、前へ傾いた頭の前髪が
        // 顔を隠す。頭を上の辺へ近づけると約 12 度になる。Chill with You と Spirit City の、頭の高さの構図に倣った経験値で、出典の数値は無い。
        [Serializable]
        public sealed class Placement
        {
            public float x;
            public float z;
            public float yaw;
            // 負の値も書ける。立つ姿勢の高さのまま、体が宙に浮いて作られた座りのクリップ（読書の座り読み、正座など）は、
            // 最低点が床か座面に接する量だけルートを下げる。床より下に入る分は AvatarGrounding が持ち上げる。
            public float lift;
            // lying のアクティビティで、Intro のクリップが、立つ姿勢から膝をつく姿勢まで下がり終える正規化した時刻
            // （AnimatorBuilder が BedRise の曲線を決める）。
            public float bedRiseKneel;
            // lift をどこから測ったか。読む人のためだけの欄で、コードは使わない。
            public string source;
            // Loop の間、ほかのアクティビティでもベッドを出す（寝るアクティビティは、SceneBuilder が測った値で出す）。
            // null なら出さない。
            public Bed bed;
        }

        // 内装（RoomInterior.id。寝室は空）と、アバターの立つ位置。x は壁に沿った位置（内装の座標、m）、wall は、立つ位置から奥の壁の面までの距離（m）。
        [Serializable]
        public sealed class Room
        {
            public string name = "";
            public float x;
            public float wall;

            public bool Same(Room other) => name == other.name && x == other.x && wall == other.wall;
        }

        // ベッドの中心（アバターのルートを立っていた姿勢に置いたときの、ルートの座標。床の高さ）と、向き（度。AvatarPlacement の
        // bedYaw と同じ。ベッドの頭の端はモデルの -Z）。
        [Serializable]
        public sealed class Bed
        {
            // JsonUtility は、JSON に無い入れ子のクラスの欄を、null でなく既定の値の実体にするので、書いたかをこの欄で見分ける。
            public bool enabled;
            public float x;
            public float z;
            public float yaw;
            // どこから測った値か。読む人のためだけの欄で、コードは使わない。
            public string source;
        }

        [Serializable]
        public sealed class PropRename
        {
            public string from;
            public string to;
        }

        [Serializable]
        public sealed class Framing
        {
            public float width;
            public float top;
        }

        [Serializable]
        public sealed class Transitions
        {
            // ほかの状態から Intro へ（Duration）。
            public float enter;
            // Intro から Loop へ（Exit Time、Duration）。
            public float introExitTime;
            public float introToLoop;
            // Loop から Outro へ（Duration。BaseParam が自分の値でなくなったとき）。
            public float loopToOutro;
            // Outro から立つ状態へ（Exit Time、Duration）と、Outro から別のモードの Intro へ（Exit Time は同じ、Duration）。
            public float outroExitTime;
            public float outroBlendOut;
            public float outroToNextIntro;
        }

        // 食べるお菓子（ちゃんまゆ工房の「食べるお菓子5種」。SnackBite）。出典は source に書く。
        [Serializable]
        public sealed class Snack
        {
            // 付属の Mouth（VRC Contact Sender）を置く位置（VRM の Head の座標。m）と、半径（m。プレハブの値）。
            public Vector3 mouth;
            public float senderRadius;
            // 付属の GmkFit が背の高さの比で求める大きさ。お菓子の木と Mouth の大きさで、半径に掛ける。
            public float scale;
            // 1 口ごとの最短の間隔（秒）、食べ終わる口の数、食べ終わってからおかわりが出るまでの秒（付属の README の値）。
            public float biteInterval;
            public int bites;
            public float refillSeconds;
            // 食べ終わってから、食べ残しを器に置くまでの秒数。refillSeconds までの間は、手に何も持たない。
            public float putSeconds;
            // かじった形のクリップ（Stage0〜3。添字が口の数）と、おかわりのクリップ（Refill）。
            public string[] stages = Array.Empty<string>();
            public string refill;
            public SnackKind[] kinds = Array.Empty<SnackKind>();
            // お菓子の木の中の、おかわりを入れる器のノードの名前。位置は constraints に書く。
            public string bowl;
            public string bowlSource;
            public string source;
            // SnackKind.upperBody の出典（読む人のための欄）。
            public string upperBodySource;
        }

        [Serializable]
        public sealed class SnackKind
        {
            public string name;
            // 種類のクリップ（Kind_*）。
            public string clip;
            // 受け側のノード（お菓子の木からのパス）と、VRC Contact Receiver（カプセル）の半径と高さ（m。プレハブの値）。
            public string receiver;
            public float radius;
            public float height;
            // 持ち方。constraints の RightHand の Offset（付属の握り方）に掛ける回転（度）と、足す位置（m。どちらも RightHand の座標）。
            public Vector3 holdRotation;
            public Vector3 holdPosition;
            // 食べる動きのクリップ（背骨、首、頭、両腕、指、口と目の BlendShape）。種類ごとに分けるのは、大きさと形が違い、同じ手の位置では、
            // 小さいお菓子が口に届かないため。
            public string upperBody;
            // 口に入る大きさへの切りなおし（SnackCut）。
            public SnackCut cut = new();
            // 器に入れておく、この種類のお菓子の位置と向き（器の座標）。
            public SnackPiece[] pieces = Array.Empty<SnackPiece>();
        }

        [Serializable]
        public sealed class SnackPiece
        {
            public Vector3 position;
            public Vector3 rotation;
        }

        // メッシュの座標で、turn で回し、scale 倍にして、to だけ動かしてから、bites の楕円体で順に切る。
        // section は、断面の絵（テクスチャーの縦横 1/4 のタイル）の中心。round は、絵が丸い断面（縁から中心へ層がある）か。
        [Serializable]
        public sealed class SnackCut
        {
            public float scale = 1f;
            public Quaternion turn = Quaternion.identity;
            public Vector3 to;
            public Vector2 section;
            public bool round;
            public SnackMorsel[] bites = Array.Empty<SnackMorsel>();
        }

        // 1 口の楕円体。axes の z が、口からお菓子への向き。
        [Serializable]
        public sealed class SnackMorsel
        {
            public Vector3 center;
            public Quaternion axes;
            public Vector3 radii;
        }

        [Serializable]
        public sealed class PropConstraint
        {
            // アバターのルートからのパス、source にする Humanoid の骨（HumanBodyBones の名前）、source0 の Offset。
            public string path;
            public string bone;
            public Vector3 positionOffset;
            public Vector3 rotationOffset;
            // 0 より大きければ、ノードの localScale をこの値の等倍にする（付属の GmkFit が、背の高さの比で小物の大きさを当てる）。
            public float scale;
            // true なら、最初から ParentConstraint を有効にする。家具のクリップが IsActive（m_Active）の曲線を持たず、m_Enabled の
            // 曲線だけを持つ（phone の RightHand）とき。
            public bool active;
            // 両手で持つ物（TwoHandProp）の、もう片方の手の骨、その手の中の握る点と、bone の手の握る点から物の先までの長さ（m）。
            // otherBone が空なら、ParentConstraint で bone に固定する。
            public string otherBone;
            public Vector3 otherOffset;
            public float length;
            // それぞれの手の座標での、柄の向き（親指の側が先）。
            public Vector3 shaftAxis;
            public Vector3 otherShaftAxis;
            // どこから取った値か。読む人のためだけの欄で、コードは使わない。
            public string source;
        }

        [Serializable]
        public sealed class BlendShapeRename
        {
            public string before;
            public string after;
        }

        [Serializable]
        public sealed class PropMaterialSet
        {
            // 家具の木の中の、マテリアルを替える Renderer のパス（アバターのルートから）と、候補のマテリアル（プロジェクトからのパス）。
            public string renderer;
            public string[] materials = Array.Empty<string>();
        }

        // ふだんの候補。アクティビティが終わるたびに、直前と同じものを除いた候補から、重みに比例した確率で 1 つを引く
        // （Shimeji-ee の Configuration.buildBehavior と同じ）。夜は、ProactiveSpeech の話さない時間帯（QuietHours）。
        [Serializable]
        public sealed class Everyday
        {
            // activities の id。ids があるときは、候補の名前（pomodoro の一覧にも、この名前で書く）。
            public string id;
            // 空でなければ、この候補が選ばれるたびに、ここに書いた activities の id から、同じ確率で 1 つを引く（読書の 5 つのポーズ）。
            public string[] ids = Array.Empty<string>();
            public float dayWeight;
            public float nightWeight;
            // 長さ（分）。一様乱数で引く。夜の値が 0 なら、昼の値を使う。
            public float minMinutes;
            public float maxMinutes;
            public float nightMinMinutes;
            public float nightMaxMinutes;
            // true なら、このアクティビティの間に話しかけられたら、アクティビティを終え、会話のあとは次を引く。
            public bool finishOnWake;

            public bool Includes(string activityId) => id == activityId || ids.Contains(activityId);
            // true なら、ids から 1 つを引かず、並びの順に全部をする（長さは、activities の seconds が無いもので等分する）。
            public bool inOrder;
            // 候補から、始めるアクティビティの id を引く。
            public string Pick() => ids.Length == 0 ? id : ids[UnityEngine.Random.Range(0, ids.Length)];
        }

        // 返答のタグ [anim:tag] で頼まれたら、返答のあとに、ids を順番に、それぞれ minutes 分ずつする（AvatarRoutine）。
        // ids が空のタグは、頼まれたことを取り消す。
        [Serializable]
        public sealed class Errand
        {
            public string tag;
            public string[] ids = Array.Empty<string>();
            public float minutes;
        }

        // ポモドーロ（利用者がメニューで始め、メニューで終える）。長さは利用者の時計なので、乱数で引かない。
        [Serializable]
        public sealed class Pomodoro
        {
            public float focusMinutes = 25f;
            public float breakMinutes = 5f;
            public float longBreakMinutes = 20f;
            // 集中がこの回数終わるごとに、休憩を長い休憩にする。
            public int cycles = 4;
            // 各フェーズのアクティビティ（activities の id）。休憩は、この中から同じ確率で 1 つを引く。
            public string[] focus = Array.Empty<string>();
            public string[] rest = Array.Empty<string>();
            public string[] longRest = Array.Empty<string>();
        }

        // うとうと。VRSuya の「すやすや〜アニメーション〜」のクリップ（プロジェクトからのパス）と、時間の決め方。
        [Serializable]
        public sealed class Doze
        {
            public string sleeping50;
            public string sleeping100;
            public string wakeUp50;
            public string wakeUp100;
            // phone か work に入るたびに、この確率でうとうとする回を決める。
            public float chance = 0.3f;
            // うとうとし始めるまでの時間は、アクティビティの長さに、この範囲の一様乱数を掛けて決める。
            public float startMin = 0.4f;
            public float startMax = 0.8f;
            // 目を半分閉じる（50）から、目を閉じる（100）に替えるまでの時間（分。一様乱数）。
            public float deepMinMinutes = 1f;
            public float deepMaxMinutes = 3f;
            // うとうとの間だけ出す表情（faces の名前。BlendShape emotion_zzZ）。
            public string face;
            public bool Has => !string.IsNullOrEmpty(sleeping50) && !string.IsNullOrEmpty(sleeping100) && !string.IsNullOrEmpty(wakeUp50) && !string.IsNullOrEmpty(wakeUp100);
        }

        public Activity Stand => activities.First(a => !a.HasSequence);
        public Activity[] Sequences => activities.Where(a => a.HasSequence).ToArray();

        // 立っている待機のクリップと、身振りの順の一覧（AnimatorBuilder.Measure と AvatarGestures が、この順で長さを渡す）。
        public Motion[] Motions() => Stand.clips.Concat(gestures).ToArray();

        // ベースのレイヤーの BaseParam の値。0 から立っている待機のクリップ、続いて Intro と Loop と Outro のあるアクティビティ、
        // 加算でない gestures の順。AnimatorBuilder（ビルド時）と AvatarGestures（実行時）が、同じ値を使う。
        public int BaseParamOf(Motion motion)
        {
            var index = Array.IndexOf(Stand.clips, motion);
            if (index >= 0) return index;
            var value = Stand.clips.Length + Sequences.Length;
            foreach (var gesture in gestures)
            {
                if (gesture.layer) continue;
                if (gesture == motion) return value;
                value++;
            }
            throw new ArgumentException($"{motion.name} はベースのレイヤーに無い");
        }

        public int BaseParamOf(Activity activity)
        {
            var index = Array.IndexOf(Sequences, activity);
            if (index < 0) throw new ArgumentException($"{activity.id} は Intro、Loop、Outro のあるアクティビティではない");
            return Stand.clips.Length + index;
        }

        // 床に合わせるメッシュのうち、頭の骨に付く頂点が半分を超えても、除かないメッシュのノード名（顔の肌。AvatarGrounding）。
        // 髪、メガネ、髪飾りは、頭の骨に付く頂点が多く、床に広がってよいので除く。顔の肌まで除くと、横になったとき頭が 0.14 m 床へ入った（Item 82）。
        public string[] groundWithHead = Array.Empty<string>();

        // 床と比べない BlendShape の名前（顔の効果のマーク。IMERIS は Body の emotion_*）。マークの頂点は、頭の骨に付き、BlendShape が
        // 体の外へ出す（寝顔の emotion_zzZ は、ベッドの面より 0.19 m 下に出た）。体の一部ではないので、AvatarGrounding は、この
        // BlendShape が動かす頂点を、最低点の計算から外す（Item 87）。
        public string[] groundIgnoreShapes = Array.Empty<string>();

        // 目を閉じている間だけ出す、眠りの記号の BlendShape の名前（SleepMark）。
        public string sleepMark = "";

        // ほかの物（髪、腕、頭、家具など）から落ちる影を受けないノード（glTF のノード名）。MToon は、受けた影を明るい側と影の色の境目にもう一度かけるので、柔らかい影でも、
        // 肌と服に硬い線が出る。_ReceiveShadowRate を 0 にしても影は 1 回かかり、線が残る。ルームウェアとメイド服は半透明の順番で描くので、はじめから影を受けていない。
        // 面の向きで付く陰は、そのまま残る。
        public string[] unshadowedNodes = Array.Empty<string>();

        // 描画しないノード（glTF のノード名。UniVRM は同じ名前の GameObject を作る）。
        public HiddenNode[] hiddenNodes = Array.Empty<HiddenNode>();

        [Serializable]
        public sealed class HiddenNode
        {
            public string name;
            // 何を、なぜ隠すか。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        // 身頃の重みを調整する上着（JacketWeights）。meshes は色違いのメッシュのノード名、hemBone は裾の揺れ骨の名前の先頭。
        public Garment jacket = new();
        // 踊る間、DanceCloth が体の外へ出すスカート。meshes はスカートのメッシュのノード名、hemBone は揺れ骨の名前の先頭。
        public Garment skirt = new();
        // 動く角度を抑える揺れ骨の、根元の名前（DanceCloth）。踊る間と横になる間に抑える。bust.bones にもある骨は、ほかの間も抑える。
        public string[] danceSoftBones = Array.Empty<string>();

        // 胸の大きさ（BustSize）。bones が空なら、スライダーを出さない。
        public Bust bust = new();

        [Serializable]
        public sealed class Bust
        {
            // 大きさを変える骨の名前。
            public string[] bones = Array.Empty<string>();
            // スライダーの両端。1 が、VRM のままの大きさ。
            public float min = 1f;
            public float max = 1f;
            // 両端の値の理由。読む人のためだけの欄で、コードは使わない。
            public string reason;
            // 肌のメッシュと、小さくするときに胸の骨の重みを肌に合わせ（BustWeights）、着ている間は下の肌を引っ込め（BustSkin）、布に隠れた紐の端を内側へ動かす（BustStraps）服。clothMorph は、その服を着ている間 100 にするブレンドシェイプ。
            public string body;
            public string[] cloths = Array.Empty<string>();
            public string clothMorph;
        }

        [Serializable]
        public sealed class Garment
        {
            public string[] meshes = Array.Empty<string>();
            public string hemBone;
            // 裾を外へ押す球（HemCollider）。位置は、Hips と RightUpperLeg の座標（m）。左は、左右を反転して使う。
            public Sphere hipSphere;
            public Sphere legSphere;
            // その姿勢の間（Intro と Loop）、hipSphere か legSphere を外すアクティビティ。
            public string[] withoutHipSphere = Array.Empty<string>();
            public string[] withoutLegSphere = Array.Empty<string>();
            // withoutLegSphere のうち、Outro に入っても、座っている間は太ももの球を付けない動作の id。
            public string[] withoutLegSphereUntilStanding = Array.Empty<string>();
        }

        [Serializable]
        public struct Sphere
        {
            public Vector3 offset;
            public float radius;
        }

        // ウェイクワード。phrase は利用者に見せる呼びかけの言葉、model は StreamingAssets/WakeWord/<model>.onnx の名前、threshold は検出と
        // みなすスコア（0〜1）。ウェイクワードを替えるときは、docs/wake-word.md の手順で学習したモデルを
        // 素材リポジトリに置き、この 3 つを書き換える。
        // model が空なら、聞き取り方は選べない。
        public WakeWord wakeWord = new();

        [Serializable]
        public sealed class WakeWord
        {
            public string phrase;
            public string model;
            public float threshold = 0.5f;
        }

        // 服装（Item 60）。1 つの VRM に全部の服を入れ、選んだ服のノードだけを描画する。VRM を読み直さないので、切り替えは
        // その場で終わる。outfits が無いか、VRM にノードが全部ある服が 1 着以下なら、服装は選べない。
        public string defaultOutfit;
        public Outfit[] outfits = Array.Empty<Outfit>();

        [Serializable]
        public sealed class Outfit
        {
            public string id;
            // メニューの一覧に出す名前。
            public string label;
            // 名前の下に小さく出す説明（色が同じ服の違い）。名前に入れると、iPhone の幅で 1 行に収まらない。
            public string note;
            // この服のノード（glTF のノード名）。ほかの服を着ている間は隠す。
            public string[] nodes = Array.Empty<string>();
            // この服を着ている間だけ当てるモーフ。ほかの服のときは 0 に戻す。
            public OutfitMorph[] morphs = Array.Empty<OutfitMorph>();
            // この服を着ている間だけ動かすギミック（OutfitGimmicks）。
            public OutfitGimmick[] gimmicks = Array.Empty<OutfitGimmick>();
            // 服装の設定の画面に出す、服の見た目のスイッチ（OutfitToggles）。
            public OutfitToggle[] toggles = Array.Empty<OutfitToggle>();
            // どこから取った値か。読む人のためだけの欄で、コードは使わない。
            public string source;
            // レベルが上がると使える服の、WorkLevel.Unlocks の Id。空なら、はじめから使える。
            public string unlock;
            // 色違いの服。ノードのマテリアルの色に掛ける。
            public OutfitTint[] tints = Array.Empty<OutfitTint>();
        }

        [Serializable]
        public sealed class OutfitTint
        {
            public string[] nodes = Array.Empty<string>();
            public Color color;
        }

        // 服のブレンドシェイプを、アプリの状態に合わせて 0 から 100 へ動かす（Item 81。ルームウェアの肩紐とニーハイのずれ）。
        // VRChat では利用者が掴む、ジャンプするなどの操作で動かすので、アプリにある状態に置き換える。
        [Serializable]
        public sealed class OutfitGimmick
        {
            // ブレンドシェイプを持つメッシュのノード名と、ブレンドシェイプの名前。
            public string mesh;
            public string name;
            // 0 から 100 まで動かす秒数（作者の .anim の長さ）。
            public float seconds;
            // 服を着た（または戻した）ときから、動かすまでの秒数の最小と最大。一様な乱数で決める。on が空のギミックだけが使う。
            public float[] after = Array.Empty<float>();
            // 動かす合図。"sleep_outro"（日課の sleep のアクティビティが Outro に入ったとき）。空なら after の時間で動かす。
            public string on;
        }

        [Serializable]
        public sealed class OutfitMorph
        {
            // モーフを持つメッシュのノード名と、モーフの名前、SkinnedMeshRenderer の重み（負の値も当てる）。
            public string mesh;
            public string name;
            public float weight;
        }

        // 服の見た目を切り替えるスイッチ（Item 81。ルームウェアのへそ出し、短パンおろし、全部の服のメガネ）。
        // 服装の設定の画面に出す。VRChat では PhysBone を掴んで動かすギミックを、スイッチの入り切りで同じ変化を起こす（OutfitToggles）。
        [Serializable]
        public sealed class OutfitToggle
        {
            public string id;
            // 設定の画面に出す名前。
            public string label;
            // 初めて開いたときの値（0〜1）。
            public float defaultValue;
            // 値が 1 のとき、0 から 100 に動かすブレンドシェイプと、その秒数。値が 0〜1 の間は、その割合の重みにする。
            public OutfitMorphRef[] morphs = Array.Empty<OutfitMorphRef>();
            public float seconds;
            // 短パンおろし。履いた短パンのノードと、下ろした短パンのノード。入のとき、履いた短パンを隠し、下ろした短パンを出す。
            public string worn;
            public string down;
            // 下ろした短パンの骨に付ける ParentConstraint（UniVRM は ParentConstraint をエクスポートしない）。
            public ToggleConstraint[] constraints = Array.Empty<ToggleConstraint>();
            // 入のとき描画するノード（メガネ）。切のときは隠す。どの服の nodes にも入れないノードで、服を替えても、保存した値のままにする。
            public string[] show = Array.Empty<string>();
        }

        [Serializable]
        public sealed class OutfitMorphRef
        {
            public string mesh;
            public string name;
        }

        [Serializable]
        public sealed class ToggleConstraint
        {
            public string bone;
            public ToggleSource[] sources = Array.Empty<ToggleSource>();
        }

        [Serializable]
        public sealed class ToggleSource
        {
            // source のノード名と、プレハブの ParentConstraint が持つ Offset。
            public string node;
            public Vector3 position;
            public Vector3 rotation;
        }

        // VRM にノードが全部ある服だけを返す。一部のノードだけを切り替えると、2 着が混ざって見えるので、1 つでも無い服は外す。
        public Outfit[] AvailableOutfits(GameObject avatar)
        {
            return outfits.Where(outfit =>
            {
                var missing = outfit.nodes.Where(node => Find(avatar.transform, node) == null).ToArray();
                if (missing.Length > 0) Debug.Log($"[AvatarProfile] 服 {outfit.id} のノードが VRM に無いので、選べる服から外す: {string.Join(", ", missing)}");
                return missing.Length == 0;
            }).ToArray();
        }

        // outfit のノードだけを描画する。同じノードが 2 着に入っていても（Imeris_underwear_stocking など）、outfit に入っていれば
        // 描画するので、服の並びの順で結果は変わらない。モーフは、available の全部の服のモーフを 0 に戻してから、outfit のものを当てる。
        public void Wear(GameObject avatar, Outfit outfit, Outfit[] available)
        {
            // 服のノードごとに Find で探さないのは、毎回アバターの全部の骨をたどり、画面が止まるため。
            var found = avatar.GetComponentsInChildren<Transform>(true).ToLookup(t => t.name);
            foreach (var other in available)
            {
                foreach (var morph in other.morphs) SetMorph(found, morph, 0f);
                foreach (var node in other.nodes)
                {
                    foreach (var renderer in found[node].First().GetComponentsInChildren<Renderer>(true))
                    {
                        renderer.enabled = outfit.nodes.Contains(node);
                    }
                }
            }
            foreach (var morph in outfit.morphs) SetMorph(found, morph, morph.weight);
            foreach (var (renderer, original) in tinted) renderer.sharedMaterials = original;
            tinted.Clear();
            foreach (var tint in outfit.tints)
                foreach (var renderer in tint.nodes.SelectMany(node => found[node].First().GetComponentsInChildren<Renderer>(true)))
                {
                    tinted.Add((renderer, renderer.sharedMaterials));
                    renderer.sharedMaterials = renderer.sharedMaterials.Select(m => m.HasProperty("_ShadeColor") ? Tinted(m, tint.color) : m).ToArray();
                }
        }

        readonly List<(Renderer renderer, Material[] original)> tinted = new();
        readonly Dictionary<(Material, Color), Material> tintedMaterials = new();

        // MaterialPropertyBlock を使わないのは、FoldedOutline が同じ Renderer の値を消すため。
        Material Tinted(Material source, Color color)
        {
            if (tintedMaterials.TryGetValue((source, color), out var copy)) return copy;
            copy = new Material(source);
            foreach (var property in new[] { "_Color", "_ShadeColor" })
            {
                var value = source.GetColor(property) * color;
                value.a = source.GetColor(property).a;
                copy.SetColor(property, value);
            }
            return tintedMaterials[(source, color)] = copy;
        }

        static void SetMorph(ILookup<string, Transform> found, OutfitMorph morph, float weight)
        {
            var renderer = found[morph.mesh].FirstOrDefault()?.GetComponent<SkinnedMeshRenderer>();
            var index = renderer != null && renderer.sharedMesh != null ? renderer.sharedMesh.GetBlendShapeIndex(morph.name) : -1;
            if (index < 0)
            {
                Debug.LogWarning($"[AvatarProfile] 服のモーフ {morph.mesh}/{morph.name} が見つからない");
                return;
            }
            renderer.SetBlendShapeWeight(index, weight);
        }

        // 返答のタグ [face:名前] で出す、VRM の BlendShapeAvatar に無い表情。読み込んだあとに BlendShapeClip として足す
        // （VRM 0.x の BlendShapeClip の規格どおり。VRM のファイルは変えない）。名前は作者のモーフの名前をそのまま使う。
        public Face[] faces = Array.Empty<Face>();

        [Serializable]
        public sealed class Face
        {
            public string name;
            // どこから取った組み合わせか。読む人のためだけの欄で、コードは使わない。
            public string source;
            public Morph[] morphs = Array.Empty<Morph>();
        }

        [Serializable]
        public sealed class Morph
        {
            // メッシュのモーフの名前と、BlendShapeClip の Weight（0〜100）。
            public string name;
            public float weight;
        }

        // 自分に重なったときに、いちばん手前の 1 枚だけを描く、半透明の服の Renderer の名前（NearestLayer.shader）。
        public string[] nearestLayerNodes = Array.Empty<string>();

        // MToon の輪郭線を描かない範囲。範囲は、マテリアルのテクスチャの UV の矩形で指定し、MToon の Outline Width のテクスチャに設定する。
        // Outline Width の値はマテリアルに 1 つだけなので、値を 0 にすると、ほかの場所の輪郭線も消える。
        public HiddenOutline[] hiddenOutlines = Array.Empty<HiddenOutline>();

        [Serializable]
        public sealed class HiddenOutline
        {
            public string material;
            public Area[] areas = Array.Empty<Area>();
            // 描かない理由。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        // その部屋にいる間だけ、MToon のリム（縁の光）の強さに掛ける倍率。room は Room.name。
        public RoomRim[] roomRims = Array.Empty<RoomRim>();

        [Serializable]
        public sealed class RoomRim
        {
            public string room;
            public string material;
            public float scale;
            public string reason;
        }

        // 膝を深く曲げている間だけ、膝の裏の布の上に出る輪郭線を隠す（FoldedOutline）。
        public FoldedOutlineArea foldedOutline = new();

        [Serializable]
        public sealed class FoldedOutlineArea
        {
            // 対象の Renderer の名前。空なら隠さない。
            public string node;
            // 両膝の曲げ角度（度）が、どちらもこの範囲にある間だけ隠す。
            public float minKneeDegrees;
            public float maxKneeDegrees;
            // 布のデプスをカメラに寄せる距離（アバターの倍率が 1 のときの m）。
            public float pullMeters;
            // 寄せる布の範囲（UV の矩形）。FoldedOutline.shader の MAX_AREAS（8）個まで。
            public Area[] areas = Array.Empty<Area>();
            // 隠す理由と、値の根拠。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        // テクスチャに描かれた濃い陰を薄くする設定。node のメッシュの、明るさ（0〜1）が below より暗い差を、keep 倍にする。
        // MToon（UniVRM 0.127.2 の Properties）に、テクスチャの一部の明るさを変える設定は無い。
        [Serializable]
        public sealed class ShadeLift
        {
            // 対象の Renderer の名前。空なら何もしない。
            public string node;
            public float below;
            public float keep = 1f;
            // 効き始める位置と、全部効く位置。メッシュの座標（m）で、x は体の中心からの左右の距離、y は高さ。
            public Vector2 from;
            public Vector2 full;
        }

        // Rect を使わないのは、JsonUtility が、x、y、width、height で書いた Rect を読み込まず、空のままにするため。
        [Serializable]
        public sealed class Area
        {
            public Vector2 min;
            public Vector2 max;
        }

        // マテリアルごとの MToon の Render Mode と renderQueue のオフセット。読み込んだあとに、MToon の公式の
        // Utils.GetMToonParametersFromMaterial と SetMToonParametersToMaterial で当てる。
        public MaterialMode[] materials = Array.Empty<MaterialMode>();

        public const string FacingShader = "SrdCompanion/MToonFacing";

        [Serializable]
        public sealed class MaterialMode
        {
            public string name;
            // MToon.RenderMode の名前（Opaque、Cutout、Transparent、TransparentWithZWrite）。
            public string renderMode;
            public int renderQueueOffset;
            // true なら、MToon のリム（縁の光）を rimColorScale 倍にし、フレネルのべき乗を rimFresnelPower にする。
            // lilToon の「MToon(VRM)に変換」は、リムの border と blur（縁の細い、ぼかした帯）を、MToon のべき乗と lift に換算するが、
            // MToon のリムは広く出て、背後からの光（シーンの既定のライト）で、白い服の縁が白く飛ぶ。
            public bool adjustRim;
            public float rimColorScale;
            public float rimFresnelPower;
            // true なら、MToon の影の色（ShadeColor）を shadeColorScale 倍にする。MToon は、影の色に環境光（toonedGI。シーンの既定の
            // 環境光で、この点では約 0.40〜0.50）を足し、min(col, lit) で上限を明るい側の色にする（MToonCore.cginc の 217〜221 行）。
            // lilToon の変換が持ち越す影の色（0.87、0.92、0.99）は白に近く、環境光を足すと、影の側も上限に張り付いて、肩と袖が白く飛ぶ。
            public bool adjustShade;
            public float shadeColorScale;
            // true なら、法線を面の表裏で反転する（MToonFacing.shader）。
            // 裏の面は、影の色で描く（MToonFacing.cginc）。
            public bool facingNormals;
            // テクスチャに描かれた濃い陰を薄くする設定（facingNormals のときだけ）。
            public ShadeLift lift = new();
            // なぜ作者の値から変えるか。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        public static AvatarProfile Parse(string json)
        {
            return JsonUtility.FromJson<AvatarProfile>(json);
        }

        public void Apply(GameObject avatar)
        {
            AddFaces(avatar);
            ApplyMaterials(avatar);
            AddNearestLayers(avatar);
            HideOutlines(avatar);
            if (jacket.meshes.Length > 0) JacketWeights.Fit(avatar, jacket);
            foreach (var name in unshadowedNodes)
            {
                var node = Find(avatar.transform, name);
                if (node == null)
                {
                    Debug.LogWarning($"[AvatarProfile] 影を受けないようにするノード {name} が見つからない");
                    continue;
                }
                foreach (var renderer in node.GetComponentsInChildren<Renderer>(true)) renderer.receiveShadows = false;
            }
            foreach (var hidden in hiddenNodes)
            {
                var node = Find(avatar.transform, hidden.name);
                if (node == null)
                {
                    Debug.LogWarning($"[AvatarProfile] 隠すノード {hidden.name} が見つからない");
                    continue;
                }
                foreach (var renderer in node.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.enabled = false;
                }
            }
        }

        void ApplyMaterials(GameObject avatar)
        {
            var all = avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m != null).Distinct().ToArray();
            foreach (var setting in materials)
            {
                var targets = all.Where(m => m.name == setting.name).ToArray();
                if (targets.Length == 0)
                {
                    Debug.LogWarning($"[AvatarProfile] マテリアル {setting.name} が見つからない");
                    continue;
                }
                foreach (var material in targets)
                {
                    var parameters = MToon.Utils.GetMToonParametersFromMaterial(material);
                    parameters.Rendering.RenderMode = (MToon.RenderMode)Enum.Parse(typeof(MToon.RenderMode), setting.renderMode);
                    parameters.Rendering.RenderQueueOffsetNumber = setting.renderQueueOffset;
                    if (setting.adjustShade)
                    {
                        var shade = parameters.Color.ShadeColor;
                        parameters.Color.ShadeColor = new Color(shade.r * setting.shadeColorScale, shade.g * setting.shadeColorScale, shade.b * setting.shadeColorScale, shade.a);
                    }
                    if (setting.adjustRim)
                    {
                        parameters.Rim.RimColor *= setting.rimColorScale;
                        parameters.Rim.RimFresnelPowerValue = setting.rimFresnelPower;
                    }
                    MToon.Utils.SetMToonParametersToMaterial(material, parameters);
                    var facing = setting.facingNormals ? Shader.Find(FacingShader) : null;
                    if (setting.facingNormals && facing == null) Debug.LogWarning($"[AvatarProfile] {FacingShader} のシェーダーが無い");
                    if (facing != null)
                    {
                        // シェーダーを替えると、renderQueue がシェーダーの既定値に戻ることがある。
                        var queue = material.renderQueue;
                        material.shader = facing;
                        material.renderQueue = queue;
                        LiftShade(avatar, material, setting.lift);
                    }
                    Debug.Log($"[AvatarProfile] {material.name}: {setting.renderMode} renderQueue={material.renderQueue} _ZWrite={material.GetInt("_ZWrite")} keywords={string.Join(",", material.shaderKeywords)}");
                }
            }
        }

        // 陰を薄くする割合を、頂点カラーの赤に、テクスチャの継ぎ目を、緑に入れる（MToonFacing.cginc）。UV の範囲で決めないのは、袖と身頃がテクスチャの別の場所にあり、境に段が出るためである。
        static void LiftShade(GameObject avatar, Material material, ShadeLift lift)
        {
            if (string.IsNullOrEmpty(lift.node)) return;
            var meshes = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.name == lift.node && r.sharedMaterials.Contains(material)).Select(r => r.sharedMesh).Distinct().ToArray();
            if (meshes.Length == 0) Debug.LogWarning($"[AvatarProfile] 陰を薄くするメッシュ {lift.node} が見つからない");
            foreach (var mesh in meshes)
            {
                var (vertices, uv) = (mesh.vertices, mesh.uv);
                // 同じ位置で、UV が離れている頂点。
                var seams = Enumerable.Range(0, vertices.Length).GroupBy(i => vertices[i]).Where(g => g.Any(i => (uv[i] - uv[g.First()]).sqrMagnitude > 1e-6f)).SelectMany(g => g).ToHashSet();
                mesh.colors = vertices.Select((p, i) => new Color(1f - JacketWeights.Ramp(lift.from.x, lift.full.x, Mathf.Abs(p.x)) * JacketWeights.Ramp(lift.from.y, lift.full.y, p.y), seams.Contains(i) ? 0f : 1f, 1f)).ToArray();
            }
            material.SetFloat("_LiftBelow", lift.below);
            material.SetFloat("_LiftKeep", lift.keep);
        }

        void HideOutlines(GameObject avatar)
        {
            foreach (var hidden in hiddenOutlines)
            {
                var materials = avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m != null && m.name == hidden.material).Distinct().ToArray();
                if (materials.Length == 0) Debug.LogWarning($"[AvatarProfile] 輪郭線を消すマテリアル {hidden.material} が見つからない");
                const int Size = 256;
                var pixels = new byte[Size * Size];
                for (var i = 0; i < pixels.Length; i++)
                {
                    var uv = new Vector2((i % Size + 0.5f) / Size, (i / Size + 0.5f) / Size);
                    pixels[i] = hidden.areas.Any(a => Rect.MinMaxRect(a.min.x, a.min.y, a.max.x, a.max.y).Contains(uv)) ? (byte)0 : (byte)255;
                }
                var mask = new Texture2D(Size, Size, TextureFormat.R8, false, true) { name = "OutlineWidth" };
                mask.SetPixelData(pixels, 0);
                mask.Apply(false, true);
                foreach (var material in materials) material.SetTexture(MToon.Utils.PropOutlineWidthTexture, mask);
            }
        }

        void AddNearestLayers(GameObject avatar)
        {
            if (nearestLayerNodes.Length == 0) return;
            var shader = Shader.Find("SrdCompanion/NearestLayer");
            if (shader == null)
            {
                Debug.LogWarning("[AvatarProfile] SrdCompanion/NearestLayer のシェーダーが無い");
                return;
            }
            var layer = new Material(shader);
            foreach (var name in nearestLayerNodes)
            {
                var node = Find(avatar.transform, name);
                if (node == null || !node.TryGetComponent<Renderer>(out var renderer))
                {
                    Debug.LogWarning($"[AvatarProfile] 手前の 1 枚だけを描く Renderer {name} が見つからない");
                    continue;
                }
                // サブメッシュの数より多いマテリアルは、最後のサブメッシュをもう一度描く（Unity の Renderer.materials の仕様）。
                renderer.sharedMaterials = renderer.sharedMaterials.Append(layer).ToArray();
            }
        }

        void AddFaces(GameObject avatar)
        {
            var proxy = avatar.GetComponent<VRMBlendShapeProxy>();
            if (proxy == null || faces.Length == 0) return;
            foreach (var face in faces)
            {
                var values = face.morphs.SelectMany(morph => Bindings(avatar, morph)).ToArray();
                if (values.Length != face.morphs.Length)
                {
                    Debug.LogWarning($"[AvatarProfile] 表情 {face.name} のモーフが見つからない");
                    continue;
                }
                // VRM にすでにある名前（プリセットの Angry など）は、新しく足すと ChatdollKit の名前の照合でどちらが出るか
                // 定まらないので、そのクリップの中身を差し替える。
                var clip = proxy.BlendShapeAvatar.Clips.FirstOrDefault(c => c.BlendShapeName == face.name);
                if (clip == null)
                {
                    clip = ScriptableObject.CreateInstance<BlendShapeClip>();
                    clip.BlendShapeName = face.name;
                    clip.Preset = BlendShapePreset.Unknown;
                    proxy.BlendShapeAvatar.Clips.Add(clip);
                }
                clip.Values = values;
            }
            proxy.Reinitialize();
        }

        static BlendShapeBinding[] Bindings(GameObject avatar, Morph morph)
        {
            return avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(r => r.sharedMesh != null && r.sharedMesh.GetBlendShapeIndex(morph.name) >= 0)
                .Select(r => new BlendShapeBinding { RelativePath = PathFrom(avatar.transform, r.transform), Index = r.sharedMesh.GetBlendShapeIndex(morph.name), Weight = morph.weight })
                .ToArray();
        }

        // faces のモーフを、Animator や BlendShapeProxy を通さずに、すべて直接 weight にする。ビルド時に、表情を出したときの範囲を数えるのに使う。
        public void SetFaceMorphs(GameObject avatar, float weight)
        {
            foreach (var morph in faces.SelectMany(f => f.morphs))
            {
                foreach (var r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(r => r.sharedMesh != null))
                {
                    var index = r.sharedMesh.GetBlendShapeIndex(morph.name);
                    if (index >= 0) r.SetBlendShapeWeight(index, weight);
                }
            }
        }

        static string PathFrom(Transform root, Transform node)
        {
            var names = new System.Collections.Generic.List<string>();
            for (var t = node; t != null && t != root; t = t.parent) names.Insert(0, t.name);
            return string.Join("/", names);
        }

        internal static Transform Find(Transform root, string name)
        {
            if (root.name == name)
            {
                return root;
            }
            foreach (Transform child in root)
            {
                var found = Find(child, name);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }
    }
}
