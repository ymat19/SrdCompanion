using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 日課（AvatarRoutine）の確認用（Item 74）。SceneBuilder が作ったシーンの AvatarRoutine の各ステップの長さを、seconds 秒に
    // 書き換える。アプリに設定の項目は足さず、ローカルの確認のときだけ、SceneBuilder.Build のあとで呼ぶ（docs/development.md の
    // 「日課を縮めて確認する」）。購入した素材を含まないので、リポジトリに置く。
    public static class RoutineCheck
    {
        public static void Shorten(float seconds)
        {
            var routine = Object.FindAnyObjectByType<AvatarRoutine>(FindObjectsInactive.Include)
                ?? throw new System.InvalidOperationException("シーンに AvatarRoutine が無い（SceneBuilder.Build のあとで呼ぶ）");
            var serialized = new SerializedObject(routine);
            var steps = serialized.FindProperty("steps");
            for (var i = 0; i < steps.arraySize; i++)
            {
                var element = steps.GetArrayElementAtIndex(i);
                element.FindPropertyRelative("minSeconds").floatValue = seconds;
                element.FindPropertyRelative("maxSeconds").floatValue = seconds;
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[RoutineCheck] 日課の {steps.arraySize} ステップを、どれも {seconds} 秒にした");
        }
    }
}
