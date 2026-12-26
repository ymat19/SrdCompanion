using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // CMU Graphics Lab Motion Capture Database（mocap.cs.cmu.edu。無料で、再配布できる）の記録の区間を、体の動きを変えずに、Humanoid の
    // クリップ（Avatars/Kitchen_*.anim）にする。複数の区間は、BlendSeconds だけ重ねてつなぐ。BVH は、B. Hahne が変換した cgspeed の一式を使う。
    // BVH をそのままインポートしないのは、Unity の ModelImporter が BVH を読めないため。
    // 指は、CMU の記録に無いので、AnimatorBuilder.WithFingers が、ビルドのときに足す。
    public static class MocapClip
    {
        public sealed class Take
        {
            public string name;
            // yaw は、記録の部屋の向きと、アバターの向き（+Z）の差（度）。
            // mugUp は、右手の座標で、記録の人が持つマグの上の向き。手首のマーカーの付き方が記録ごとに違い、同じ持ち方でも最大で約 50 度ずれるので、
            // 区間の全体で 1 つの角度だけ手首を回して、MugUp にそろえる。0 なら回さない。
            // mugTurn は、続けて、マグの上の向きの軸のまわりに回す角度（度）。マグが胸の服に入らない角度にする。
            public (string record, float start, float end, float yaw, Vector3 mugUp, float mugTurn)[] parts;
            // 区間の全体で下げる量（m）。どの服の靴も、全部のフレームで床に届く値。床に入る分は、AvatarGrounding が上げる。
            public float drop;
            // 両手の手首に、区間の全体で足す 1 つの回転（手の座標のオイラー角）。
            public Vector3 leftWrist, rightWrist;
            // 腕を体から離すために、区間ごとに、どの時刻でも同じ角度（度）を筋肉（HumanTrait の名前）に足す。CMU の記録の人より IMERIS の胸と腰と服が大きく、
            // そのままだと、前腕と手が体に入る。1 つだけ書くと、全部の区間に使う。省くと足さない。
            // 腕だけを体の外へ動かす IK を使わないのは、フレームごとに量が変わり、記録の動きと別物になるため。
            public (string muscle, float degrees)[][] offsets;
            // 区間ごとに、立つ位置を動かす量（m。x は横、y は前後）。体と持ち物が画面に映る範囲を、区間の間でそろえる。省くと 0。
            public Vector2[] shift;
            // 1 度だけ見せる動作は、最後を最初につながない。
            public bool once;
            // 両手で持つ物（TwoHandProp）の名前と、手の中のずれ。lift は柄に沿って持ち上げる長さ（m）、turn は柄の向きからの回転（度。y は柄の軸のまわり）。
            // クリップの長さを等分した時刻の値である。
            public string prop;
            public (float lift, Vector3 turn)[] propKeys;
        }

        // ほうきが足と頭に入らないずれ。CMU の記録の人と IMERIS で脚と腕の長さが違い、柄を両手に通すだけだと、穂が足に入る。体の動きは変えない。
        static readonly (float lift, Vector3 turn)[] BroomKeys =
        {
            (0.004f, new Vector3(-0.1f, 15.8f, -2.5f)), (0.004f, new Vector3(-0.3f, 1.7f, -2.0f)), (0.000f, new Vector3(-1.4f, -8.2f, 0.0f)), (0.001f, new Vector3(-1.0f, -8.2f, 0.0f)),
            (0.010f, new Vector3(0.4f, 0.2f, 0.7f)), (0.022f, new Vector3(1.5f, -6.3f, 0.2f)), (0.043f, new Vector3(-2.7f, -33.2f, 0.9f)), (0.044f, new Vector3(2.8f, -67.4f, 0.2f)),
            (0.040f, new Vector3(3.3f, -83.8f, -0.2f)), (0.007f, new Vector3(2.4f, -53.8f, -2.3f)), (0.007f, new Vector3(1.9f, -25.8f, -2.9f)), (0.049f, new Vector3(2.7f, -8.9f, -0.3f)),
            (0.000f, new Vector3(3.3f, -13.0f, -1.1f)), (0.012f, new Vector3(2.6f, 15.9f, -2.4f)), (0.001f, new Vector3(1.1f, 0.7f, -2.5f)), (0.005f, new Vector3(2.5f, -1.3f, -0.9f)),
            (0.006f, new Vector3(1.4f, -0.4f, -0.8f)), (0.011f, new Vector3(-2.8f, 26.7f, -0.4f)), (0.005f, new Vector3(0.5f, 0.3f, -1.4f)), (0.004f, new Vector3(1.0f, -2.5f, -2.9f)),
            (0.007f, new Vector3(-0.9f, 8.1f, -1.3f)), (0.002f, new Vector3(-0.7f, 2.0f, 0.8f)), (0.001f, new Vector3(0.1f, -0.2f, -0.0f)), (0.000f, new Vector3(0.0f, -0.0f, -0.0f)),
            (0.000f, new Vector3(-0.0f, 0.0f, 0.0f)), (0.000f, new Vector3(-0.0f, 0.0f, 0.0f)), (0.000f, new Vector3(0.0f, -0.0f, -0.0f)), (0.000f, new Vector3(-0.0f, 0.0f, -0.0f)),
            (0.000f, new Vector3(0.0f, 0.0f, 0.0f)), (0.000f, new Vector3(0.0f, -0.0f, 0.0f)), (0.001f, new Vector3(-0.0f, -0.0f, -0.0f)), (0.003f, new Vector3(-0.2f, 0.0f, -0.1f)),
            (0.010f, new Vector3(2.5f, 1.1f, 1.3f)), (0.024f, new Vector3(2.3f, -1.6f, -1.7f)), (0.043f, new Vector3(-1.1f, 6.8f, -2.8f)), (0.068f, new Vector3(-2.7f, -18.8f, 1.4f)),
            (0.000f, new Vector3(1.1f, -33.2f, 3.3f)), (0.000f, new Vector3(3.6f, -70.4f, 1.1f)), (0.039f, new Vector3(1.2f, -31.9f, 2.7f)), (0.000f, new Vector3(-3.1f, 7.7f, 0.1f)),
            (0.000f, new Vector3(-0.1f, 45.2f, 3.9f)), (0.000f, new Vector3(2.1f, 59.9f, 2.4f)), (0.024f, new Vector3(-2.4f, 21.0f, -1.4f)), (0.001f, new Vector3(-1.5f, -19.1f, 2.3f)),
            (0.000f, new Vector3(2.4f, -56.1f, -2.6f)), (0.005f, new Vector3(-1.4f, -24.3f, -2.9f)), (0.001f, new Vector3(-0.2f, 0.1f, 2.4f)), (0.002f, new Vector3(0.0f, -0.6f, 0.8f)),
            (0.000f, new Vector3(0.2f, 1.8f, 0.1f)), (0.004f, new Vector3(-2.2f, -32.1f, -0.7f)), (0.049f, new Vector3(1.9f, -67.6f, 0.1f)), (0.073f, new Vector3(3.3f, -79.3f, 0.1f)),
            (0.002f, new Vector3(-1.2f, -58.3f, -2.0f)), (0.003f, new Vector3(1.0f, -28.3f, -2.1f)), (0.001f, new Vector3(1.8f, -62.3f, -0.6f)), (0.002f, new Vector3(2.9f, -86.7f, -0.1f)),
            (0.001f, new Vector3(2.8f, -62.5f, -0.3f)), (0.007f, new Vector3(0.5f, -28.7f, -2.6f)), (0.003f, new Vector3(1.9f, 5.2f, -1.7f)), (0.060f, new Vector3(1.3f, 35.9f, -2.7f)),
        };

        public static readonly Take[] Takes =
        {
            new() { name = "Kitchen_Coffee", parts = new[] { ("80_31", 1.70f, 3.45f, 0f, Vector3.zero, 0f), ("80_31", 6.50f, 9.70f, 0f, Vector3.zero, 0f) }, drop = 0.050f, leftWrist = new Vector3(5.96f, -4.29f, -48.8f), rightWrist = new Vector3(-16.16f, 8.4f, -5.56f), once = true, offsets = new[]
            {
                new[] { ("Right Arm Down-Up", 15.5f), ("Right Arm Front-Back", 2.8f), ("Right Arm Twist In-Out", -8.9f), ("Right Forearm Stretch", 8.9f), ("Right Forearm Twist In-Out", 7.3f), ("Right Hand Down-Up", 13.5f), ("Right Hand In-Out", -1.8f), ("Left Arm Down-Up", 19.3f), ("Left Arm Front-Back", -17.0f), ("Left Arm Twist In-Out", -20.6f), ("Left Forearm Stretch", 14.5f), ("Left Forearm Twist In-Out", 22.4f), ("Left Hand Down-Up", 25.2f), ("Left Hand In-Out", -1.6f) },
            } },
            // 137_21 を 2 つに分けるのは、左手をマグに添える間だけ、左の前腕を体から離すため。1 つの区間で足すと、添えていない間も腕が横へ上がったままになる。
            // 重なる 0.8 秒は、両方が録画の同じ時刻なので、つなぎ目で動きは変わらない。shift は、分ける前と同じ位置に立つ値である。
            new() { name = "Kitchen_Drink", parts = new[] { ("137_26", 6.80f, 9.90f, -145f, new Vector3(0.372f, 0.448f, 0.813f), 0f), ("137_21", 8.50f, 11.40f, -115f, new Vector3(0.364f, 0.921f, 0.141f), 0f), ("137_21", 10.60f, 15.50f, -115f, new Vector3(0.364f, 0.921f, 0.141f), 0f), ("137_17", 7.00f, 14.50f, -140f, new Vector3(0.26f, 0.11f, 0.96f), 25f), ("79_41", 1.70f, 8.10f, -3f, new Vector3(0.470f, 0.337f, 0.816f), 5f) }, shift = new Vector2[] { new(-0.02f, 0f), new(-0.027f, 0f), new(0.004f, 0.001f), new(-0.05f, 0f), new(-0.055f, 0f) }, drop = 0.050f, offsets = new[]
            {
                new[] { ("Left Arm Down-Up", 7.0f), ("Left Arm Front-Back", -3.5f), ("Left Arm Twist In-Out", -10.5f), ("Left Forearm Stretch", 8.1f), ("Left Forearm Twist In-Out", 12.0f), ("Left Hand In-Out", -1.7f) },
                new (string, float)[0],
                new[] { ("Left Arm Down-Up", 31.8f), ("Left Arm Front-Back", 1.7f), ("Left Arm Twist In-Out", -8.9f), ("Left Forearm Twist In-Out", -4.2f), ("Left Hand Down-Up", 12.9f), ("Left Hand In-Out", 3.6f) },
                new[] { ("Right Arm Down-Up", 12.7f), ("Right Arm Front-Back", -1.9f), ("Right Arm Twist In-Out", 3.6f), ("Right Forearm Stretch", 6.8f), ("Right Forearm Twist In-Out", 20.2f), ("Right Hand Down-Up", -17.7f), ("Right Hand In-Out", -4.2f), ("Left Arm Down-Up", 6.6f), ("Left Arm Front-Back", 9.6f), ("Left Arm Twist In-Out", -12.1f), ("Left Forearm Stretch", -9.8f), ("Left Forearm Twist In-Out", 9.0f), ("Left Hand Down-Up", 1.3f), ("Left Hand In-Out", 5.9f) },
                new[] { ("Right Arm Down-Up", 15.0f), ("Right Arm Front-Back", 3.3f), ("Right Arm Twist In-Out", -3.1f), ("Right Forearm Twist In-Out", 9.4f), ("Right Hand Down-Up", 5.9f), ("Right Hand In-Out", -8.8f), ("Left Arm Down-Up", 9.2f), ("Left Arm Twist In-Out", -1.8f), ("Left Forearm Stretch", 1.4f), ("Left Forearm Twist In-Out", 3.2f), ("Left Hand Down-Up", -1.5f) },
            } },
            new() { name = "Kitchen_Sweep", parts = new[] { ("13_23", 11.45f, 14.05f, 310f, Vector3.zero, 0f), ("13_23", 0.72f, 3.55f, 278f, Vector3.zero, 0f), ("13_24", 22.83f, 25.25f, 204f, Vector3.zero, 0f), ("13_23", 15.18f, 17.78f, 330f, Vector3.zero, 0f), ("13_23", 5.00f, 7.45f, 200f, Vector3.zero, 0f), ("13_23", 8.05f, 11.65f, 263f, Vector3.zero, 0f) }, shift = new Vector2[] { new(-0.002f, 0f), new(0.001f, -0.01f), new(-0.019f, -0.25f), new(0.005f, -0.18f), new(0.094f, -0.30f), new(0.108f, -0.24f) }, drop = 0.070f, prop = "Broom", propKeys = BroomKeys, offsets = new[]
            {
                new[] { ("Right Arm Down-Up", 31.4f), ("Right Arm Front-Back", -37.3f), ("Right Arm Twist In-Out", 18.7f), ("Right Forearm Stretch", 36.3f), ("Right Forearm Twist In-Out", 37.2f), ("Right Hand Down-Up", 15.4f), ("Right Hand In-Out", -12.2f), ("Left Arm Down-Up", 14.4f), ("Left Arm Front-Back", -3.1f), ("Left Arm Twist In-Out", 1.8f), ("Left Forearm Stretch", -8.4f), ("Left Forearm Twist In-Out", 31.0f), ("Left Hand Down-Up", -7.5f), ("Left Hand In-Out", 19.4f) },
                new[] { ("Right Arm Down-Up", 30.2f), ("Right Arm Front-Back", -37.4f), ("Right Arm Twist In-Out", 19.6f), ("Right Forearm Stretch", 23.9f), ("Right Forearm Twist In-Out", 41.5f), ("Right Hand Down-Up", 9.7f), ("Right Hand In-Out", 16.2f), ("Left Arm Down-Up", 20.0f), ("Left Arm Front-Back", 4.6f), ("Left Arm Twist In-Out", -10.6f), ("Left Forearm Stretch", -28.7f), ("Left Forearm Twist In-Out", 26.5f), ("Left Hand Down-Up", 1.1f), ("Left Hand In-Out", -1.8f) },
                new[] { ("Right Arm Down-Up", 38.6f), ("Right Arm Front-Back", 4.3f), ("Right Arm Twist In-Out", 1.8f), ("Right Forearm Stretch", -2.7f), ("Right Forearm Twist In-Out", 30.2f), ("Right Hand Down-Up", 19.3f), ("Right Hand In-Out", -10.3f), ("Left Arm Down-Up", 5.6f), ("Left Arm Front-Back", 13.8f), ("Left Arm Twist In-Out", -11.3f), ("Left Forearm Stretch", -27.7f), ("Left Forearm Twist In-Out", 15.6f), ("Left Hand Down-Up", 9.5f), ("Left Hand In-Out", -23.1f) },
                new[] { ("Right Arm Down-Up", 34.9f), ("Right Arm Front-Back", -18.1f), ("Right Arm Twist In-Out", 7.0f), ("Right Forearm Stretch", 23.8f), ("Right Forearm Twist In-Out", 28.3f), ("Right Hand Down-Up", 1.5f), ("Right Hand In-Out", 16.6f), ("Left Arm Down-Up", 14.7f), ("Left Arm Front-Back", -2.2f), ("Left Arm Twist In-Out", -0.7f), ("Left Forearm Stretch", -10.3f), ("Left Forearm Twist In-Out", 46.5f), ("Left Hand Down-Up", -6.8f), ("Left Hand In-Out", -21.9f) },
                new[] { ("Right Arm Down-Up", 12.2f), ("Right Arm Front-Back", -3.3f), ("Right Arm Twist In-Out", 25.5f), ("Right Forearm Stretch", 13.2f), ("Right Forearm Twist In-Out", 30.5f), ("Right Hand Down-Up", 1.4f), ("Right Hand In-Out", -6.3f), ("Left Arm Down-Up", 20.8f), ("Left Arm Front-Back", 3.2f), ("Left Arm Twist In-Out", -15.1f), ("Left Forearm Stretch", -20.5f), ("Left Forearm Twist In-Out", 36.7f), ("Left Hand Down-Up", -2.5f), ("Left Hand In-Out", -13.7f) },
                new[] { ("Right Arm Down-Up", 47.9f), ("Right Arm Front-Back", -33.4f), ("Right Arm Twist In-Out", 25.3f), ("Right Forearm Stretch", 33.4f), ("Right Forearm Twist In-Out", 41.3f), ("Right Hand Down-Up", 18.1f), ("Right Hand In-Out", -28.4f), ("Left Arm Down-Up", 17.2f), ("Left Arm Front-Back", -3.5f), ("Left Arm Twist In-Out", 0.9f), ("Left Forearm Stretch", 2.2f), ("Left Forearm Twist In-Out", 25.1f), ("Left Hand Down-Up", -14.7f), ("Left Hand In-Out", 14.8f) },
            } },
            new() { name = "Kitchen_Window", parts = new[] { ("13_22", 6.12f, 9.52f, 150f, Vector3.zero, 0f), ("13_21", 17.18f, 19.72f, 170f, Vector3.zero, 0f), ("13_22", 18.12f, 22.38f, 160f, Vector3.zero, 0f), ("13_21", 21.85f, 24.72f, 180f, Vector3.zero, 0f), ("13_21", 7.32f, 11.45f, 190f, Vector3.zero, 0f) }, shift = new Vector2[] { new(0f, 0f), new(0.02f, 0f), new(-0.06f, 0.01f), new(0.01f, 0f), new(0.05f, 0f) }, drop = 0.054f, offsets = new[] { new[] { ("Left Arm Down-Up", 8.0f) }, new[] { ("Left Arm Down-Up", 8.0f) }, new[] { ("Left Arm Down-Up", 8.0f), ("Right Arm Down-Up", 3.0f) }, new[] { ("Left Arm Down-Up", 8.0f) }, new[] { ("Left Arm Down-Up", 8.0f), ("Right Arm Down-Up", 3.0f) } } },
            new() { name = "Kitchen_WindowTurn", parts = new[] { ("69_17", 0.80f, 4.20f, 180f, Vector3.zero, 0f) }, drop = 0.051f, offsets = new[] { new[] { ("Right Arm Down-Up", 12.0f) } }, once = true },
        };

        const float BlendSeconds = 0.8f;
        // IMERIS.json の kitchen_drink の Mug の上の向き（右手の座標）。
        static readonly Vector3 MugUp = new(0.16f, 0.03f, 0.99f);

        const float FrameRate = 15f;
        // IMERIS の Animator.humanScale。クリップの RootT は、これで割った長さ。
        const float HumanScale = 0.8277f;

        // records は、BVH のファイル（80_31.bvh など）を置いたディレクトリ。
        public static void Bake(string records)
        {
            foreach (var take in Takes) Bake(take, records);
            AssetDatabase.SaveAssets();
        }

        public static AnimationClip Bake(Take take, string records)
        {
            var poses = Join(take.parts.Select((part, i) => Cut(part, take.offsets?[Mathf.Min(i, take.offsets.Length - 1)], take.shift?[i] ?? Vector2.zero, records, take)).ToArray(), take.once);
            var count = poses.Length;

            var clip = new AnimationClip { name = take.name, frameRate = FrameRate };
            void Curve(string property, Func<int, float> value)
            {
                var curve = new AnimationCurve(Enumerable.Range(0, count).Select(i => new Keyframe(i / FrameRate, value(i))).ToArray());
                for (var i = 0; i < count; i++) curve.SmoothTangents(i, 0f);
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), property), curve);
            }
            for (var axis = 0; axis < 3; axis++)
            {
                var a = axis;
                Curve("RootT." + "xyz"[a], i => poses[i].bodyPosition[a]);
            }
            var rotations = poses.Select(p => p.bodyRotation).ToArray();
            for (var i = 1; i < count; i++)
                if (Quaternion.Dot(rotations[i - 1], rotations[i]) < 0f) rotations[i] = new Quaternion(-rotations[i].x, -rotations[i].y, -rotations[i].z, -rotations[i].w);
            for (var axis = 0; axis < 4; axis++)
            {
                var a = axis;
                Curve("RootQ." + "xyzw"[a], i => rotations[i][a]);
            }
            for (var m = 0; m < HumanTrait.MuscleCount; m++)
            {
                var muscle = m;
                if (!IsFinger(HumanTrait.MuscleName[m])) Curve(HumanTrait.MuscleName[m], i => poses[i].muscles[muscle]);
            }
            if (take.prop != null)
            {
                var (keys, step) = (take.propKeys, (count - 1) / FrameRate / take.propKeys.Length);
                void PropCurve(string property, Func<(float lift, Vector3 turn), float> value)
                {
                    // 傾きは前後のキーから決め、クリップの終わりと始まりをつなぐ。
                    var curve = Enumerable.Range(0, keys.Length + 1).Select(i =>
                    {
                        var slope = (value(keys[(i + 1) % keys.Length]) - value(keys[(i + keys.Length - 1) % keys.Length])) / (2f * step);
                        return new Keyframe(i * step, value(keys[i % keys.Length]), slope, slope);
                    });
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(take.prop, typeof(Transform), property), new AnimationCurve(curve.ToArray()));
                }
                PropCurve("m_LocalPosition.x", _ => 0f);
                PropCurve("m_LocalPosition.y", k => k.lift);
                PropCurve("m_LocalPosition.z", _ => 0f);
                PropCurve("localEulerAnglesRaw.x", k => k.turn.x);
                PropCurve("localEulerAnglesRaw.y", k => k.turn.y);
                PropCurve("localEulerAnglesRaw.z", k => k.turn.z);
            }
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            (settings.startTime, settings.stopTime) = (0f, (count - 1) / FrameRate);
            (settings.loopTime, settings.loopBlend) = (!take.once, !take.once);
            (settings.loopBlendOrientation, settings.loopBlendPositionY, settings.loopBlendPositionXZ) = (true, true, true);
            (settings.keepOriginalOrientation, settings.keepOriginalPositionY, settings.keepOriginalPositionXZ) = (true, true, true);
            AnimationUtility.SetAnimationClipSettings(clip, settings);

            var path = $"Assets/SrdCompanion/Avatars/{take.name}.anim";
            var existing = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            if (existing == null)
            {
                AssetDatabase.CreateAsset(clip, path);
                return clip;
            }
            // GUID を変えない。
            EditorUtility.CopySerialized(clip, existing);
            UnityEngine.Object.DestroyImmediate(clip);
            return existing;
        }

        static HumanPose[] Cut((string record, float start, float end, float yaw, Vector3 mugUp, float mugTurn) part, (string muscle, float degrees)[] offsets, Vector2 shift, string records, Take take)
        {
            using var record = new MocapRecord(Path.Combine(records, part.record + ".bvh")) 
            {
                rightWrist = part.mugUp == Vector3.zero ? Quaternion.Euler(take.rightWrist) : Quaternion.FromToRotation(MugUp, part.mugUp) * Quaternion.AngleAxis(part.mugTurn, MugUp),
                leftWrist = Quaternion.Euler(take.leftWrist),
            };
            var poses = Enumerable.Range(0, Mathf.RoundToInt((part.end - part.start) * FrameRate) + 1).Select(i => record.Pose(part.start + i / FrameRate)).ToArray();
            foreach (var (name, degrees) in offsets ?? Array.Empty<(string, float)>())
            {
                var muscle = Array.IndexOf(HumanTrait.MuscleName, name);
                foreach (var pose in poses) pose.muscles[muscle] = Turn(muscle, pose.muscles[muscle], degrees);
            }
            // 部屋の中の位置と向きは、区間の全体で 1 つの値だけ動かす。フレームごとに動かすと、床に着いた足が滑る。
            var turn = Quaternion.Euler(0f, part.yaw, 0f);
            var (min, max) = (poses.Select(p => turn * p.bodyPosition).Aggregate(Vector3.Min), poses.Select(p => turn * p.bodyPosition).Aggregate(Vector3.Max));
            var center = new Vector3((min.x + max.x) / 2f - shift.x / HumanScale, take.drop / HumanScale, (min.z + max.z) / 2f - shift.y / HumanScale);
            for (var i = 0; i < poses.Length; i++) (poses[i].bodyPosition, poses[i].bodyRotation) = (turn * poses[i].bodyPosition - center, turn * poses[i].bodyRotation);
            return poses;
        }

        // 筋肉の値に、角度（度）を足す。値に同じ数を足さないのは、値の 1 が表す角度が、正の側と負の側で違うため（Arm Down-Up は 100 度と 60 度）。
        // 同じ数を足すと、値が 0 をまたぐ所で、記録より速く動く。
        static float Turn(int muscle, float value, float degrees)
        {
            var (down, up) = (-HumanTrait.GetMuscleDefaultMin(muscle), HumanTrait.GetMuscleDefaultMax(muscle));
            var angle = value * (value < 0f ? down : up) + degrees;
            return angle / (angle < 0f ? down : up);
        }

        // 区間を並べ、前の区間の終わりと次の区間の始まりを重ねる。once でなければ、最後の区間の終わりを、最初の区間の始まりに重ねる。
        static HumanPose[] Join(HumanPose[][] parts, bool once)
        {
            var overlap = Mathf.RoundToInt(BlendSeconds * FrameRate);
            var joined = new List<HumanPose>();
            for (var k = 0; k < parts.Length; k++)
            {
                var before = parts[(k + parts.Length - 1) % parts.Length];
                var end = once && k == parts.Length - 1 ? 0 : overlap;
                for (var i = 0; i < parts[k].Length - end; i++)
                    joined.Add(i < overlap && (k > 0 || !once) ? Mix(before[before.Length - overlap + i], parts[k][i], Mathf.SmoothStep(0f, 1f, (i + 1f) / (overlap + 1f))) : parts[k][i]);
            }
            if (!once) joined.Add(joined[0]);
            return joined.ToArray();
        }

        static HumanPose Mix(HumanPose a, HumanPose b, float weight) => new()
        {
            bodyPosition = Vector3.Lerp(a.bodyPosition, b.bodyPosition, weight),
            bodyRotation = Quaternion.Slerp(a.bodyRotation, b.bodyRotation, weight),
            muscles = a.muscles.Zip(b.muscles, (x, y) => Mathf.Lerp(x, y, weight)).ToArray(),
        };

        // HumanTrait の指の筋肉の名前は、Left Index 1 Stretched など。
        static bool IsFinger(string muscle) => muscle.Split(' ')[1] is "Thumb" or "Index" or "Middle" or "Ring" or "Little";
    }

    // BVH を骨の木と Humanoid の Avatar にして、時刻ごとの姿勢（HumanPose）を読む。
    public sealed class MocapRecord : IDisposable
    {
        // CMU の長さの単位（1/0.45 インチ）を m にする。
        const float Unit = 0.0254f / 0.45f;
        static readonly (HumanBodyBones bone, string joint)[] Joints =
        {
            (HumanBodyBones.Hips, "Hips"), (HumanBodyBones.Spine, "LowerBack"), (HumanBodyBones.Chest, "Spine"), (HumanBodyBones.UpperChest, "Spine1"),
            (HumanBodyBones.Neck, "Neck"), (HumanBodyBones.Head, "Head"),
            (HumanBodyBones.LeftUpperLeg, "LeftUpLeg"), (HumanBodyBones.LeftLowerLeg, "LeftLeg"), (HumanBodyBones.LeftFoot, "LeftFoot"), (HumanBodyBones.LeftToes, "LeftToeBase"),
            (HumanBodyBones.RightUpperLeg, "RightUpLeg"), (HumanBodyBones.RightLowerLeg, "RightLeg"), (HumanBodyBones.RightFoot, "RightFoot"), (HumanBodyBones.RightToes, "RightToeBase"),
            (HumanBodyBones.LeftShoulder, "LeftShoulder"), (HumanBodyBones.LeftUpperArm, "LeftArm"), (HumanBodyBones.LeftLowerArm, "LeftForeArm"), (HumanBodyBones.LeftHand, "LeftHand"),
            (HumanBodyBones.RightShoulder, "RightShoulder"), (HumanBodyBones.RightUpperArm, "RightArm"), (HumanBodyBones.RightLowerArm, "RightForeArm"), (HumanBodyBones.RightHand, "RightHand"),
        };

        readonly GameObject root = new("MocapRecord");
        readonly List<(Transform joint, string[] channels)> channels = new();
        readonly List<float[]> frames = new();
        readonly float frameTime;
        readonly Avatar avatar;
        readonly HumanPoseHandler handler;
        // 手首に、どの時刻でも足す回転。
        public Quaternion leftWrist = Quaternion.identity, rightWrist = Quaternion.identity;

        public float Length => (frames.Count - 1) * frameTime;

        static float Number(string text) => float.Parse(text, CultureInfo.InvariantCulture);

        public MocapRecord(string path)
        {
            var lines = File.ReadLines(path).Select(line => line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)).Where(words => words.Length > 0).ToArray();
            var parents = new Stack<Transform>();
            var current = root.transform;
            var at = 0;
            for (var ends = 0; lines[at][0] != "MOTION"; at++)
            {
                var words = lines[at];
                switch (words[0])
                {
                    case "ROOT" or "JOINT" or "End":
                        parents.Push(current);
                        var child = new GameObject(words[0] == "End" ? $"End{ends++}" : words[1]).transform;
                        child.SetParent(current, false);
                        current = child;
                        break;
                    // BVH は右手系なので、x を反転する。
                    case "OFFSET": current.localPosition = new Vector3(-Number(words[1]), Number(words[2]), Number(words[3])) * Unit; break;
                    case "CHANNELS": channels.Add((current, words.Skip(2).ToArray())); break;
                    case "}": current = parents.Pop(); break;
                }
            }
            frameTime = Number(lines[at + 2][2]);
            foreach (var words in lines.Skip(at + 3)) frames.Add(words.Select(Number).ToArray());

            // BVH の束縛姿勢は、脚が外へ約 20 度開いている。Avatar の基準は T ポーズなので、真下へ向ける。
            Transform Find(string name) => root.GetComponentsInChildren<Transform>().First(t => t.name == name);
            void Point(string joint, string next, Vector3 direction)
            {
                var from = Find(joint);
                from.rotation = Quaternion.FromToRotation(Find(next).position - from.position, direction) * from.rotation;
            }
            foreach (var side in new[] { "Left", "Right" })
            {
                Point(side + "UpLeg", side + "Leg", Vector3.down);
                Point(side + "Leg", side + "Foot", Vector3.down);
                var toe = Find(side + "ToeBase").position - Find(side + "Foot").position;
                Point(side + "Foot", side + "ToeBase", new Vector3(0f, toe.y, Mathf.Sqrt(toe.x * toe.x + toe.z * toe.z)));
                Point(side + "Arm", side + "ForeArm", side == "Left" ? Vector3.left : Vector3.right);
            }
            Find("Hips").localPosition = Vector3.up * (Find("Hips").position.y - Find("LeftToeBase").position.y);

            avatar = AvatarBuilder.BuildHumanAvatar(root, new HumanDescription
            {
                human = Joints.Select(j => new HumanBone { humanName = HumanTrait.BoneName[(int)j.bone], boneName = j.joint, limit = new HumanLimit { useDefaultValues = true } }).ToArray(),
                skeleton = root.GetComponentsInChildren<Transform>().Select(t => new SkeletonBone { name = t.name, position = t.localPosition, rotation = t.localRotation, scale = Vector3.one }).ToArray(),
                upperArmTwist = 0.5f, lowerArmTwist = 0.5f, upperLegTwist = 0.5f, lowerLegTwist = 0.5f, armStretch = 0.05f, legStretch = 0.05f,
            });
            if (!avatar.isValid || !avatar.isHuman) throw new InvalidOperationException($"{path} から Humanoid の Avatar を作れない");
            handler = new HumanPoseHandler(avatar, root.transform);
        }

        public HumanPose Pose(float time)
        {
            var values = frames[Mathf.Clamp(Mathf.RoundToInt(time / frameTime), 0, frames.Count - 1)];
            var at = 0;
            foreach (var (joint, names) in channels)
            {
                var (position, rotation, moves) = (Vector3.zero, Quaternion.identity, false);
                foreach (var name in names)
                {
                    var value = values[at++];
                    switch (name)
                    {
                        case "Xposition": position.x = -value; moves = true; break;
                        case "Yposition": position.y = value; break;
                        case "Zposition": position.z = value; break;
                        case "Xrotation": rotation *= Quaternion.AngleAxis(value, Vector3.right); break;
                        case "Yrotation": rotation *= Quaternion.AngleAxis(-value, Vector3.up); break;
                        case "Zrotation": rotation *= Quaternion.AngleAxis(-value, Vector3.forward); break;
                    }
                }
                if (moves) joint.localPosition = position * Unit;
                joint.localRotation = joint.name switch { "LeftHand" => rotation * leftWrist, "RightHand" => rotation * rightWrist, _ => rotation };
            }
            var pose = new HumanPose();
            handler.GetHumanPose(ref pose);
            return pose;
        }

        public void Dispose()
        {
            handler.Dispose();
            UnityEngine.Object.DestroyImmediate(avatar);
            UnityEngine.Object.DestroyImmediate(root);
        }
    }
}
