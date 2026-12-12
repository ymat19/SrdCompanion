// アバターごとの調整（ビルド時の入力）。CI が VRM（Assets/Avatar/avatar.vrm）と一緒に Assets/Avatar/avatar.json に置く。無ければ何も外さない。
// 例は unity/AvatarProfiles/。どの VRM でも、実行時は VRM 標準の表情と Humanoid のボーンだけを使う。
using System;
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
        [Tooltip("クレジットに出すアバターの表記。空なら VRM のメタ（名前・作者・著作権表記）から作る")]
        public string credit = "";
        [Tooltip("Prefab Variant で外す GameObject の名前（メッシュなど。子も外れる）")]
        public string[] removeObjects = Array.Empty<string>();
        [Tooltip("外す揺れもの（SpringBone）の joint 名の前方一致。当たる Spring と joint を外す")]
        public string[] removeSpringBoneJointPrefixes = Array.Empty<string>();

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
            return profile;
        }

        /// <summary>VRM のメタからクレジットを作る。VRM 0.x も取り込み時に 1.0 へ移行され、title・author が Name・Authors に入る</summary>
        public static string CreditFromMeta(UniVRM10.VRM10ObjectMeta meta)
        {
            if (meta == null) return "";
            var name = meta.Name?.Trim() ?? "";
            var by = !string.IsNullOrWhiteSpace(meta.CopyrightInformation)
                ? meta.CopyrightInformation.Trim()
                : string.Join(", ", (meta.Authors ?? new System.Collections.Generic.List<string>()).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()));
            if (name.Length == 0) return by.Length == 0 ? "" : $"アバター: {by}";
            return by.Length == 0 ? $"アバター「{name}」" : $"アバター「{name}」 {by}";
        }
    }
}
