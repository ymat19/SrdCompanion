// アバターごとの設定（ビルド時の入力）。unity/Avatars/<id>/profile.json を CI が Assets/Avatar/avatar.json に置く。無ければ VRM をそのまま使う。
// モデル独自の表情（VRM 1.0 のカスタム表情として足す。ChatdollKit の [face:名前] でそのまま使える）、服、見た目の固定値を持つ。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityEditor.Build;
using UnityEngine;

namespace SrdCompanion.Editor
{
    [Serializable]
    public class AvatarProfile
    {
        [Tooltip("VRM の非公開の素材リポジトリ内のパス（CI が読む）")]
        public string vrm = "";
        [Tooltip("クレジットに出すアバターの表記。空なら VRM のメタ（名前・作者・著作権表記）から作る")]
        public string credit = "";
        [Tooltip("Prefab Variant で外す GameObject の名前（メッシュなど。子も外れる）")]
        public string[] removeObjects = Array.Empty<string>();
        [Tooltip("外す揺れもの（SpringBone）の joint 名の前方一致。当たる Spring と joint を外す")]
        public string[] removeSpringBoneJointPrefixes = Array.Empty<string>();
        [Tooltip("足す表情。name が VRM 標準の表情名（surprised など）ならその表情を差し替え、それ以外はカスタム表情")]
        public ExpressionDef[] expressions = Array.Empty<ExpressionDef>();
        [Tooltip("LLM に [face:名前] で使わせる表情の名前（VRM 標準の名前か expressions の name）。空なら口・まばたき・視線以外の VRM の表情すべて")]
        public string[] faces = Array.Empty<string>();
        [Tooltip("会話の設定（キャラクターごとの一言、考え中の顔、待機の動き、聞き取りの長さ）")]
        public ConversationDef conversation = new ConversationDef();
        public GazeDef gaze = new GazeDef();
        [Tooltip("見た目の固定値（ブレンドシェイプ）")]
        public BindDef[] staticShapes = Array.Empty<BindDef>();
        [Tooltip("着替えられる服。実行時に会話で切り替える。VRM 本体の服も1着として書く（package も model も無い服）")]
        public OutfitDef[] outfits = Array.Empty<OutfitDef>();
        [Tooltip("最初に着る服の id（outfits が有るとき必須）")]
        public string defaultOutfit;

        [Serializable]
        public class OutfitDef
        {
            [Tooltip("英小文字・数字・_ と -")] public string id;
            [Tooltip("LLM に伝える名前")] public string label;
            [Tooltip("衣装の unitypackage（非公開の素材リポジトリ内のパス。CI が展開する）")] public string package;
            [Tooltip("衣装のモデルのアセットのパス。配布元の Prefab を指す（ブレンドシェイプの重みなど配布元の設定ごと使う）。アバターの同名のボーンに付け替えて着せる")] public string model;
            [Tooltip("衣装のマテリアル。アバターのこのメッシュのマテリアル（MToon10）を複製してテクスチャだけ差し替える")] public string materialLike;
            [Tooltip("基本色のテクスチャのアセットのパス")] public string baseTexture;
            [Tooltip("かげ色のテクスチャのアセットのパス（省略すると基本色）")] public string shadeTexture;
            [Tooltip("テクスチャの最大の大きさ（iOS は ASTC 6x6）")] public int textureMaxSize = 2048;
            [Tooltip("この服のときに消すメッシュ（GameObject の名前）")] public string[] hide = Array.Empty<string>();
            [Tooltip("この服のときの体のブレンドシェイプ")] public BindDef[] shapes = Array.Empty<BindDef>();
            [Tooltip("衣装の骨に足す揺れもの")] public SpringDef[] springs = Array.Empty<SpringDef>();
        }

        [Serializable]
        public class SpringDef
        {
            [Tooltip("揺らす骨の名前の前方一致。親が当たらない骨を根元に、子を1本ずつたどって1本の揺れものにする")] public string jointPrefix;
            public float stiffness = 1f;
            public float gravityPower;
            public float dragForce = 0.4f;
            public float radius = 0.02f;
            [Tooltip("当たり判定をこの名前の前方一致の joint を持つ既存の揺れものから借りる（省略で無し）")] public string collidersLike;
        }

        [Serializable]
        public class BindDef
        {
            public string shape;
            public float weight = 1f;
            [Tooltip("メッシュ（GameObject）の名前。省略するとその shape を持つ全メッシュ")]
            public string mesh;
        }

        [Serializable]
        public class ConversationDef
        {
            [Tooltip("返事に失敗したときの一言（ChatdollKit の ErrorVoice。吹き出しにも出る）")] public string errorLine = "";
            [Tooltip("返事に失敗したときの顔（ChatdollKit の ErrorFace）")] public string errorFace = "Sad";
            [Tooltip("返事を待つ間の顔（ChatdollKit の ProcessingPresentation）。空なら変えない")] public string thinkingFace = "";
            [Tooltip("返事を待つ間の動き（AGIARegistry の名前。ChatdollKit の ProcessingPresentation）。空なら変えない")] public string thinkingAnimation = "";
            [Tooltip("待機の動き（ChatdollKit の AGIARegistry の名前）")] public string[] idleAnimations = { "generic" };
            [Tooltip("待機の動きを切り替える間隔（秒）")] public float idleSeconds = 10f;
            [Tooltip("話し終わったとみなす無音の長さ（秒）。待ち受け中も会話中も同じ")] public float silenceSeconds = 0.4f;
            [Tooltip("これより短い音は発話とみなさない（秒）")] public float minRecordingSeconds = 0.3f;
            [Tooltip("1回の発話の長さの上限（秒）。超えた分は ChatdollKit が文字にせずに捨てる")] public float maxRecordingSeconds = 20f;
        }

        /// <summary>視線（頭と体は Final IK の LookAtIK、目は VRM 1.0 の LookAt）</summary>
        [Serializable]
        public class GazeDef
        {
            [Tooltip("頭を相手へ向ける強さ（0〜1。LookAtIK の headWeight）")] public float headWeight = 0.6f;
            [Tooltip("背骨と胸を相手へ向ける強さ（0〜1。LookAtIK の bodyWeight）")] public float bodyWeight = 0.2f;
            [Tooltip("正面から離れた相手を追う強さを抑える（0〜1。1 で正面から動かない。LookAtIK の clampWeight）。背後の相手は追わない")] public float clampWeight = 0.5f;
            [Tooltip("見る相手が変わったときと、見始め・見終わりの切り替えの時間（秒。LookAtController）")] public float switchSeconds = 0.3f;
        }

        [Serializable]
        public class ExpressionDef
        {
            public string name;
            public BindDef[] binds = Array.Empty<BindDef>();
            [Tooltip("ほかの表情（expressions の name）の binds を足す。顔・口・漫符を束ねた組み合わせの表情を作る")]
            public string[] include = Array.Empty<string>();
            [Tooltip("none / block / blend（VRM 1.0 の override）")]
            public string overrideBlink = "none";
            public string overrideMouth = "none";
            public string overrideLookAt = "none";
            public bool isBinary;
        }

        public static AvatarProfile Load(string path)
        {
            if (!File.Exists(path)) return new AvatarProfile();
            AvatarProfile profile;
            // 知らない項目（書き間違い）は黙って無視せずビルドを止める
            var settings = new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error };
            try { profile = JsonConvert.DeserializeObject<AvatarProfile>(File.ReadAllText(path), settings); }
            catch (Exception e) { throw new BuildFailedException($"アバター設定を読めない: {path}: {e.Message}"); }
            if (profile == null) throw new BuildFailedException($"アバター設定が空: {path}");
            profile.removeObjects ??= Array.Empty<string>();
            profile.removeSpringBoneJointPrefixes ??= Array.Empty<string>();
            profile.expressions ??= Array.Empty<ExpressionDef>();
            profile.faces ??= Array.Empty<string>();
            profile.conversation ??= new ConversationDef();
            profile.conversation.idleAnimations ??= Array.Empty<string>();
            profile.staticShapes ??= Array.Empty<BindDef>();
            profile.outfits ??= Array.Empty<OutfitDef>();
            profile.Validate(path);
            return profile;
        }

        /// <summary>書き間違いはビルドを止める</summary>
        void Validate(string path)
        {
            foreach (var e in expressions)
            {
                if (string.IsNullOrWhiteSpace(e.name)) throw new BuildFailedException($"{path}: 名前の無い表情がある");
                e.binds ??= Array.Empty<BindDef>();
                e.include ??= Array.Empty<string>();
                if (e.binds.Length == 0 && e.include.Length == 0) throw new BuildFailedException($"{path}: 表情「{e.name}」に binds も include も無い");
                foreach (var n in e.include)
                    if (!expressions.Any(x => x.name == n)) throw new BuildFailedException($"{path}: 表情「{e.name}」の include「{n}」が expressions に無い");
                foreach (var o in new[] { e.overrideBlink, e.overrideMouth, e.overrideLookAt })
                    if (o != "none" && o != "block" && o != "blend") throw new BuildFailedException($"{path}: 表情「{e.name}」の override「{o}」は none / block / blend のどれか");
            }
            var ids = new HashSet<string>();
            foreach (var o in outfits)
            {
                if (string.IsNullOrEmpty(o.id) || !System.Text.RegularExpressions.Regex.IsMatch(o.id, "^[a-z0-9_-]+$"))
                    throw new BuildFailedException($"{path}: 服の id「{o.id}」は英小文字・数字・_ と - だけ");
                if (!ids.Add(o.id)) throw new BuildFailedException($"{path}: 服の id「{o.id}」が重なっている");
                if (string.IsNullOrWhiteSpace(o.label)) throw new BuildFailedException($"{path}: 服「{o.id}」に label が無い");
                if (!string.IsNullOrEmpty(o.model) && (string.IsNullOrEmpty(o.materialLike) || string.IsNullOrEmpty(o.baseTexture)))
                    throw new BuildFailedException($"{path}: 服「{o.id}」は model があるので materialLike と baseTexture が要る");
                o.hide ??= Array.Empty<string>();
                o.shapes ??= Array.Empty<BindDef>();
                o.springs ??= Array.Empty<SpringDef>();
            }
            if (outfits.Length > 0 && !ids.Contains(defaultOutfit ?? ""))
                throw new BuildFailedException($"{path}: defaultOutfit「{defaultOutfit}」が outfits に無い");
        }

        /// <summary>VRM のメタからクレジットを作る。VRM 0.x も取り込み時に 1.0 へ移行され、title・author が Name・Authors に入る</summary>
        public static string CreditFromMeta(UniVRM10.VRM10ObjectMeta meta)
        {
            if (meta == null) return "";
            var name = meta.Name?.Trim() ?? "";
            var by = !string.IsNullOrWhiteSpace(meta.CopyrightInformation)
                ? meta.CopyrightInformation.Trim()
                : string.Join(", ", (meta.Authors ?? new List<string>()).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()));
            if (name.Length == 0) return by.Length == 0 ? "" : $"アバター: {by}";
            return by.Length == 0 ? $"アバター「{name}」" : $"アバター「{name}」 {by}";
        }
    }
}
