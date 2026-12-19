using UnityEngine;

namespace SrdCompanion
{
    // 端末の時刻に合わせて、部屋の光を朝・昼・夕・夜で変える（Item 86 の 3。Chill with You の夕焼けと夜のランプ）。
    // Directional Light（sun）の色と強さ、環境光の強さ、部屋の面の環境光の色（RoomFaces.SetTint）、夜のランプ
    // （RoomFaces.SetLamp）を、時刻の前後の 2 つの設定の間で補間して決める。sun の向きは変えない。アバター（MToon）の
    // 陰の向きが、時刻で変わってしまうため。部屋の窓と実物のランプ（Item 86 の 2）が入ったら、窓のスカイボックスと
    // ランプの位置を、この設定に足す。
    public sealed class TimeOfDayLight : MonoBehaviour
    {
        [System.Serializable]
        struct Preset
        {
            public float hour;
            public Color sun;
            public float sunIntensity;
            // 部屋の面の環境光の色に掛ける。
            public Color roomTint;
            public float ambientIntensity;
            public float lamp;
        }

        [SerializeField] Light sun;
        // 窓の外の空。並びは Midday、Evening、Midnight、Sunset、Daybreak。skyboxes は、背景を空にするカメラの Skybox。
        [SerializeField] Material[] skies;
        [SerializeField] Skybox[] skyboxes;
        // 朝は日が低く赤みがかり、昼は白く、夕は橙、夜は月明かりの青にする。昼の sun の強さは、ノートパソコンの天板が
        // 白く飛ばない値（Item 86 の 3）に下げる。時刻は 0〜24 で、最後の設定から最初の設定へ日をまたいで補間する。
        [SerializeField]
        Preset[] presets =
        {
            new Preset { hour = 0f, sun = new Color(0.50f, 0.58f, 0.95f), sunIntensity = 0.30f, roomTint = new Color(0.50f, 0.56f, 0.80f), ambientIntensity = 0.55f, lamp = 1f },
            new Preset { hour = 5.5f, sun = new Color(0.50f, 0.58f, 0.95f), sunIntensity = 0.30f, roomTint = new Color(0.50f, 0.56f, 0.80f), ambientIntensity = 0.55f, lamp = 1f },
            new Preset { hour = 7.5f, sun = new Color(1.00f, 0.80f, 0.62f), sunIntensity = 0.70f, roomTint = new Color(1.00f, 0.93f, 0.86f), ambientIntensity = 0.90f, lamp = 0f },
            new Preset { hour = 11f, sun = new Color(1.00f, 0.96f, 0.88f), sunIntensity = 0.70f, roomTint = Color.white, ambientIntensity = 1f, lamp = 0f },
            new Preset { hour = 15f, sun = new Color(1.00f, 0.95f, 0.84f), sunIntensity = 0.70f, roomTint = Color.white, ambientIntensity = 1f, lamp = 0f },
            new Preset { hour = 17.5f, sun = new Color(1.00f, 0.55f, 0.30f), sunIntensity = 0.80f, roomTint = new Color(1.00f, 0.80f, 0.66f), ambientIntensity = 0.85f, lamp = 0.4f },
            new Preset { hour = 20f, sun = new Color(0.50f, 0.58f, 0.95f), sunIntensity = 0.30f, roomTint = new Color(0.50f, 0.56f, 0.80f), ambientIntensity = 0.55f, lamp = 1f },
        };

        // 部屋の面と家具の環境光は、時刻が変わるたびではなく、値が目に見えて変わる間隔で書き直す。
        const float UpdateIntervalSeconds = 30f;

        float nextAt;
        float hourOverride = -1f;

        // 確認用に、時刻を固定する。負の値で端末の時刻に戻す。
        public void SetHour(float hour)
        {
            hourOverride = hour;
            nextAt = 0f;
        }

        void Update()
        {
            if (Time.unscaledTime < nextAt) return;
            nextAt = Time.unscaledTime + UpdateIntervalSeconds;
            var now = System.DateTime.Now;
            Apply(hourOverride >= 0f ? hourOverride : now.Hour + now.Minute / 60f);
        }

        void Apply(float hour)
        {
            var next = 0;
            while (next < presets.Length && presets[next].hour <= hour) next++;
            var from = presets[(next - 1 + presets.Length) % presets.Length];
            var to = presets[next % presets.Length];
            var span = to.hour - from.hour;
            if (span <= 0f) span += 24f;
            var elapsed = hour - from.hour;
            if (elapsed < 0f) elapsed += 24f;
            var t = Mathf.SmoothStep(0f, 1f, elapsed / span);

            // 6 面のスカイボックスは補間できないので、時刻の区切りで切り替える（昼 8〜16.5、日没 16.5〜18.5、夕方 18.5〜20、夜 20〜5、夜明け 5〜8）。
            var sky = hour >= 8f && hour < 16.5f ? 0 : hour >= 16.5f && hour < 18.5f ? 3 : hour >= 18.5f && hour < 20f ? 1 : hour >= 5f && hour < 8f ? 4 : 2;
            if (skies != null && skies.Length == 5)
                foreach (var skybox in skyboxes) if (skybox != null) skybox.material = skies[sky];

            sun.color = Color.Lerp(from.sun, to.sun, t);
            sun.intensity = Mathf.Lerp(from.sunIntensity, to.sunIntensity, t);
            RenderSettings.ambientIntensity = Mathf.Lerp(from.ambientIntensity, to.ambientIntensity, t);
            var tint = Color.Lerp(from.roomTint, to.roomTint, t);
            var lamp = Mathf.Lerp(from.lamp, to.lamp, t);
            // 端末の画面の部屋（無効の間もある）と ELF-MN1 の部屋の両方に当てる。
            foreach (var room in FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                room.SetTint(tint);
                room.SetLamp(lamp);
            }
            Debug.Log($"[TimeOfDayLight] {hour:F1} 時: sun {sun.color} {sun.intensity:F2}、環境光 {RenderSettings.ambientIntensity:F2}、部屋 {tint}、ランプ {lamp:F2}");
        }
    }
}
