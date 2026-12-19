using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // 会話の無い間の過ごし方（AvatarRoutine）の確認用（Item 74、Item 82）。SceneBuilder が作ったシーンの AvatarRoutine の
    // ふだんの長さを、seconds 秒に書き換える。アプリに設定の項目は足さず、ローカルの確認のときだけ、SceneBuilder.Build のあとで呼ぶ（docs/development.md の
    // 「日課を縮めて確認する」）。購入した素材を含まないので、リポジトリに置く。
    public static class RoutineCheck
    {
        // 自発的な発話（ProactiveSpeech。Item 79）の確認用。どの時間も最小値と最大値を同じ秒にし、話さない時間帯を無効にする。
        public static void ShortenProactive(float interval, float sleepAfter, float longInterval)
        {
            var proactive = Object.FindAnyObjectByType<ProactiveSpeech>(FindObjectsInactive.Include)
                ?? throw new System.InvalidOperationException("シーンに ProactiveSpeech が無い（SceneBuilder.Build のあとで呼ぶ）");
            var serialized = new SerializedObject(proactive);
            serialized.FindProperty("intervalMin").floatValue = interval;
            serialized.FindProperty("intervalMax").floatValue = interval;
            serialized.FindProperty("sleepAfterMin").floatValue = sleepAfter;
            serialized.FindProperty("sleepAfterMax").floatValue = sleepAfter;
            serialized.FindProperty("longIntervalMinSeconds").floatValue = longInterval;
            serialized.FindProperty("longIntervalMaxSeconds").floatValue = longInterval;
            serialized.FindProperty("quietEnabled").boolValue = false;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[RoutineCheck] 自発的な発話を interval {interval} 秒、sleepAfter {sleepAfter} 秒、長い間隔 {longInterval} 秒、話さない時間帯なしにした");
        }

        // 服のギミック（OutfitGimmicks。Item 81）の確認用。after の秒数（肩紐は 900〜1200）にかける値を scale にする。
        public static void ShortenGimmicks(float scale)
        {
            var gimmicks = Object.FindAnyObjectByType<OutfitGimmicks>(FindObjectsInactive.Include)
                ?? throw new System.InvalidOperationException("シーンに OutfitGimmicks が無い（SceneBuilder.Build のあとで呼ぶ）");
            var serialized = new SerializedObject(gimmicks);
            serialized.FindProperty("afterScale").floatValue = scale;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[RoutineCheck] 服のギミックの after の秒数に {scale} をかけるようにした");
        }

        public static void Shorten(float seconds)
        {
            var routine = Object.FindAnyObjectByType<AvatarRoutine>(FindObjectsInactive.Include)
                ?? throw new System.InvalidOperationException("シーンに AvatarRoutine が無い（SceneBuilder.Build のあとで呼ぶ）");
            var serialized = new SerializedObject(routine);
            serialized.FindProperty("fixedSeconds").floatValue = seconds;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[RoutineCheck] ふだんのアクティビティの長さを、どれも {seconds} 秒にした");
        }

        // ポモドーロ（Item 82）の確認用。集中、休憩、長い休憩の「分」を、secondsPerMinute 秒で数える（1 なら、集中 25 秒、休憩 5 秒、
        // 長い休憩 20 秒）。
        public static void ShortenPomodoro(float secondsPerMinute)
        {
            var routine = Object.FindAnyObjectByType<AvatarRoutine>(FindObjectsInactive.Include)
                ?? throw new System.InvalidOperationException("シーンに AvatarRoutine が無い（SceneBuilder.Build のあとで呼ぶ）");
            var serialized = new SerializedObject(routine);
            serialized.FindProperty("secondsPerMinute").floatValue = secondsPerMinute;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Debug.Log($"[RoutineCheck] ポモドーロの 1 分を {secondsPerMinute} 秒にした");
        }
    }
}
