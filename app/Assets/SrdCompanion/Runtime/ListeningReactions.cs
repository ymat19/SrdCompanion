using System.Linq;
using ChatdollKit.Dialog;
using UnityEngine;

namespace SrdCompanion
{
    // 利用者が話している間に、うなずき、首をかしげ、相槌を打つ（Item 94）。時点は、SrdBackchannel.mm が利用者の声の高さから決める
    // （backchannel の出来事）。
    public sealed class ListeningReactions : MonoBehaviour
    {
        // 利用者の声だと判断する、途中経過の最短の文字数。SpeechAnalyzerListener.BargeInMinTextLength と同じ値。物音では反応しない。
        const int MinTextLength = 2;
        // 時点のうち、反応する割合。Ward と Tsukahara（2000）で、人が相槌を打たずに見送った機会は約 1/3 である。
        const float ReactRate = 2f / 3f;
        // 反応のうち、声も出す割合。残りはうなずきだけにする（自前で決めた値）。
        const float VoiceRate = 0.5f;
        const float FadeLength = 0.25f;

        [SerializeField] SpeechAnalyzerListener listener;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] AvatarActivity activity;
        [SerializeField] InterjectionVoice voice;

        // うなずきを多くする。首をかしげる動きは、同意に見えないので少なくする。
        static readonly (string name, float weight)[] Gestures = { ("nod", 0.55f), ("nod_twice", 0.3f), ("tilt_neck", 0.15f) };

        Animator animator;
        int layer;
        int partialLength;
        bool voiceDue;
        string previousGesture;

        public void Setup(GameObject avatar)
        {
            animator = avatar.GetComponent<Animator>();
            layer = animator.GetLayerIndex(AnimatorBuilderNames.AdditiveLayerName);
        }

        void OnEnable() => listener.NativeEventReceived += OnNativeEvent;

        void OnDisable()
        {
            if (listener != null) listener.NativeEventReceived -= OnNativeEvent;
        }

        void OnNativeEvent(SrdSpeechEvent e)
        {
            switch (e.kind)
            {
                case "partial":
                    partialLength = e.text.Length;
                    break;
                case "turn":
                    partialLength = 0;
                    voiceDue = false;
                    break;
                case "wake":
                    // 呼ばれたことに気づいたと、身振りで知らせる。音で知らせないのは、Alexa Voice Service の UX Attention System が、
                    // 視覚の手がかりが強い製品では、音の既定をオフにしてよいとしているため。
                    if (animator != null && !activity.Is("sleep")) Nod();
                    break;
                case "backchannel":
                    OnBackchannel(e.text);
                    break;
            }
        }

        void OnBackchannel(string timing)
        {
            if (animator == null || partialLength < MinTextLength || !listener.CanInterject
                || dialogProcessor.Status != DialogProcessor.DialogStatus.Idling || activity.Is("sleep"))
            {
                voiceDue = false;
                return;
            }
            if (timing == "cue")
            {
                voiceDue = false;
                if (Random.value >= ReactRate) return;
                voiceDue = Random.value < VoiceRate;
                Nod();
                return;
            }
            if (!voiceDue) return;
            // AEC が適応する前は、相槌のエコーを VAD が発話とみなし、話し終わりの区切りが遅れる。そのため、声が途切れている時点（pause）では
            // 鳴らさず、利用者が話している時点（speech）を待つ。
            if (timing == "pause" && !listener.EchoCancelled) return;
            voiceDue = false;
            voice.Play(InterjectionVoice.Listen);
        }

        void Nod()
        {
            var candidates = Gestures.Where(g => g.name != previousGesture || g.name == "nod").ToArray();
            var pick = Random.value * candidates.Sum(g => g.weight);
            var name = candidates.Last().name;
            foreach (var g in candidates)
            {
                if ((pick -= g.weight) >= 0f) continue;
                name = g.name;
                break;
            }
            previousGesture = name;
            // ModelController.Animate を使わないのは、加算のレイヤーの身振りにも BaseParam を書き、立っている待機のクリップが替わるためである。
            animator.CrossFadeInFixedTime(name, FadeLength, layer, 0f);
            Debug.Log($"[ListeningReactions] 話を聞いている間の身振り: {name}（声 {voiceDue}）");
        }
    }
}
