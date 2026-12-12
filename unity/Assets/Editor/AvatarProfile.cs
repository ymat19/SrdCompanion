// アバターごとの設定（ビルド時の入力）。unity/Avatars/<id>/profile.json を CI が Assets/Avatar/avatar.json に置く。無ければ VRM をそのまま使う。
// モデル独自の表情（VRM 1.0 のカスタム表情として足す）、意図（感情・音・身振り・状態）からその表情への対応、しっぽ、見た目の固定値を持つ。
// 対応の無い意図は、Cue の expression（VRM 標準の表情）で出す。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
        [Tooltip("意図（emotion.happy、sound.laughing、gesture.hello、state.thinking、state.dozing）→ 表情")]
        public Dictionary<string, IntentDef> intents = new Dictionary<string, IntentDef>();
        [Tooltip("会話が無いまま待機がこれだけ続いたら state.dozing（秒。0 で使わない）")]
        public float dozeAfterSeconds;
        [Tooltip("しっぽ（手続きで動かす）。無ければ動かさない")]
        public TailDef tail;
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
            [Tooltip("この服のとき、服に隠れるポリゴンを消す体のメッシュ（GameObject の名前）。座ったり身振りをしても体が服を突き抜けない")]
            public string[] trimCovered = Array.Empty<string>();
            [Tooltip("trimCovered で服とみなす VRM 本体のメッシュ（GameObject の名前）。model の衣装のメッシュは常に服とみなす")]
            public string[] coverMeshes = Array.Empty<string>();
            [Tooltip("体の頂点から法線の向き（と 30° 傾けた4方向）にこの距離（m）以内で服に当たれば隠れているとみなす")]
            public float coverDistance = 0.04f;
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
        public class ExpressionDef
        {
            public string name;
            public BindDef[] binds = Array.Empty<BindDef>();
            [Tooltip("none / block / blend（VRM 1.0 の override）")]
            public string overrideBlink = "none";
            public string overrideMouth = "none";
            public string overrideLookAt = "none";
            public bool isBinary;
        }

        [Serializable]
        public class IntentDef
        {
            [Tooltip("顔の表情名")] public string face;
            [Tooltip("話していない間だけ出す口の表情名")] public string silentMouth;
            [Tooltip("漫符などを別の層で出す表情名")] public string effect;
            [Tooltip("effect を出す秒数")] public float effectSeconds = 2f;
            [Tooltip("face を出す秒数。0 なら Cue の長さ（状態はその状態の間）")] public float seconds;
            [Tooltip("強さ")] public float weight = 1f;
        }

        [Serializable]
        public class TailDef
        {
            [Tooltip("しっぽの根元のボーン名。子を1本ずつたどって節にする（_end は除く）。揺れものは removeSpringBoneJointPrefixes で外しておく")]
            public string root;
            [Tooltip("節ごとの位相の遅れ（ラジアン）")] public float phaseLag = 0.6f;
            [Tooltip("状態（idle、listening、thinking、speaking）か感情・音の名前 → 振り方")]
            public Dictionary<string, TailPoseDef> poses = new Dictionary<string, TailPoseDef>();
        }

        [Serializable]
        public class TailPoseDef
        {
            [Tooltip("先端での左右の振れ幅（度）")] public float amplitude;
            [Tooltip("振る速さ（Hz）")] public float frequency;
            [Tooltip("先端での持ち上げ（度、負で垂れる）")] public float lift;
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
            profile.intents ??= new Dictionary<string, IntentDef>();
            profile.staticShapes ??= Array.Empty<BindDef>();
            profile.outfits ??= Array.Empty<OutfitDef>();
            profile.Validate(path);
            return profile;
        }

        /// <summary>意図が指す表情名のうち、VRM 標準でも expressions でもないものはビルドを止める（VRM に有るかは取り込み後に確かめる）</summary>
        void Validate(string path)
        {
            foreach (var e in expressions)
            {
                if (string.IsNullOrWhiteSpace(e.name)) throw new BuildFailedException($"{path}: 名前の無い表情がある");
                if (e.binds == null || e.binds.Length == 0) throw new BuildFailedException($"{path}: 表情「{e.name}」に binds が無い");
                foreach (var o in new[] { e.overrideBlink, e.overrideMouth, e.overrideLookAt })
                    if (o != "none" && o != "block" && o != "blend") throw new BuildFailedException($"{path}: 表情「{e.name}」の override「{o}」は none / block / blend のどれか");
            }
            if (tail != null && string.IsNullOrWhiteSpace(tail.root)) throw new BuildFailedException($"{path}: tail.root が無い");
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
                o.trimCovered ??= Array.Empty<string>();
                o.coverMeshes ??= Array.Empty<string>();
                if (o.trimCovered.Length > 0 && string.IsNullOrEmpty(o.model) && o.coverMeshes.Length == 0)
                    throw new BuildFailedException($"{path}: 服「{o.id}」の trimCovered には model か coverMeshes が要る");
                if (o.coverDistance <= 0f) throw new BuildFailedException($"{path}: 服「{o.id}」の coverDistance は正の数");
            }
            if (outfits.Length > 0 && !ids.Contains(defaultOutfit ?? ""))
                throw new BuildFailedException($"{path}: defaultOutfit「{defaultOutfit}」が outfits に無い");
        }

        static readonly string[] States = { "idle", "listening", "thinking", "speaking" };

        /// <summary>
        /// intents と tail.poses の名前を語彙（agent/vocabulary.yaml を CI が JSON にしたもの）と照らす。語彙に無い名前（書き間違い）はビルドを止める。
        /// intents は emotion.* / sound.* / gesture.* と state.*（会話の状態と dozing）、tail.poses は会話の状態と感情・音の名前。
        /// </summary>
        public void CheckNames(JObject vocabulary, string path)
        {
            HashSet<string> Section(string name) =>
                new HashSet<string>((vocabulary[name] as JObject)?.Properties().Select(p => p.Name) ?? Enumerable.Empty<string>());
            var allowed = new Dictionary<string, HashSet<string>>
            {
                ["emotion"] = Section("emotion"),
                ["sound"] = Section("sound"),
                ["gesture"] = Section("gesture"),
                ["state"] = new HashSet<string>(States.Append("dozing")),
            };
            foreach (var key in intents.Keys)
            {
                var dot = key.IndexOf('.');
                if (dot < 0 || !allowed.TryGetValue(key.Substring(0, dot), out var names) || !names.Contains(key.Substring(dot + 1)))
                    throw new BuildFailedException($"{path}: intents の「{key}」が語彙（agent/vocabulary.yaml）に無い");
            }
            if (tail == null) return;
            var poses = new HashSet<string>(States.Concat(allowed["emotion"]).Concat(allowed["sound"]));
            foreach (var key in tail.poses.Keys)
                if (!poses.Contains(key)) throw new BuildFailedException($"{path}: tail.poses の「{key}」が会話の状態にも語彙の emotion / sound にも無い");
        }

        public IEnumerable<string> ReferencedExpressions() =>
            intents.Values.SelectMany(i => new[] { i.face, i.silentMouth, i.effect }).Where(n => !string.IsNullOrEmpty(n)).Distinct();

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
