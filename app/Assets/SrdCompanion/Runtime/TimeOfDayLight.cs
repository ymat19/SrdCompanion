using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 端末の時刻に合わせて、部屋とアバターの光、窓の外の空を、朝・昼・夕・夜で変える（Item 86 の 3、Item 94 の案 A。
    // Chill with You の夕焼けと夜のランプ）。時刻の前後の 2 つの設定の間で補間して決める。
    // sun の向きは変えない。アバター（MToon）の陰の向きが、時刻で変わってしまうため。
    public sealed class TimeOfDayLight : MonoBehaviour
    {
        [System.Serializable]
        struct Preset
        {
            public float hour;
            public Color sun;
            public float sunIntensity;
            // アバターの輪郭に入る、窓の側からの光。
            public Color rim;
            public float rimIntensity;
            // 部屋の面の環境光の色に掛ける。
            public Color roomTint;
            public float ambientIntensity;
            public float lamp;
        }

        [SerializeField] CompanionScreen screen;
        [SerializeField] Light sun;
        // 窓の外の空。並びは SceneBuilder.SkyNames（Midday、Midnight、Sunset、Daybreak）。skyboxes は、背景を空にするカメラの Skybox。
        [SerializeField] Material[] skies;
        [SerializeField] Skybox[] skyboxes;
        // 2 つの空を混ぜるマテリアル（SkyBlend.shader）。
        [SerializeField] Material skyBlend;
        // 夜の sun は、月明かりの青ではなく、部屋の灯りの暖色にする。青だと顔が沈み、暗い部屋に埋もれる。夜の青は、輪郭の rim で出す。
        // アバターを部屋より明るくするときは、ここの sun を上げ、部屋の側は SceneBuilder.WarmColors で下げる（sun は壁に当たらない）。
        // 時刻は 0〜24 で、最後の設定から最初の設定へ日をまたいで補間する。
        [SerializeField]
        Preset[] presets =
        {
            Night(0f),
            Night(5f),
            new Preset { hour = 7f, sun = new Color(1.00f, 0.84f, 0.72f), sunIntensity = 0.70f, rim = new Color(1.00f, 0.72f, 0.50f), rimIntensity = 0.45f, roomTint = new Color(1.00f, 0.90f, 0.84f), ambientIntensity = 0.92f, lamp = 0.25f },
            new Preset { hour = 10f, sun = new Color(1.00f, 0.96f, 0.91f), sunIntensity = 0.70f, rim = new Color(1.00f, 0.95f, 0.86f), rimIntensity = 0.35f, roomTint = Color.white, ambientIntensity = 1.00f, lamp = 0f },
            new Preset { hour = 15f, sun = new Color(1.00f, 0.96f, 0.91f), sunIntensity = 0.70f, rim = new Color(1.00f, 0.95f, 0.86f), rimIntensity = 0.35f, roomTint = Color.white, ambientIntensity = 1.00f, lamp = 0f },
            new Preset { hour = 17.5f, sun = new Color(1.00f, 0.74f, 0.56f), sunIntensity = 0.80f, rim = new Color(1.00f, 0.56f, 0.32f), rimIntensity = 0.70f, roomTint = new Color(1.00f, 0.78f, 0.68f), ambientIntensity = 0.80f, lamp = 0.6f },
            Night(20f),
        };

        static Preset Night(float hour) => new Preset { hour = hour, sun = new Color(1.00f, 0.82f, 0.70f), sunIntensity = 0.85f, rim = new Color(0.55f, 0.66f, 1.00f), rimIntensity = 0.70f, roomTint = new Color(0.42f, 0.36f, 0.52f), ambientIntensity = 0.55f, lamp = 1f };

        // 空を切り替える時刻と、skies の番号。区切りで切り替える。
        static readonly (float from, int sky)[] SkyHours = { (0f, 1), (5f, 3), (7.5f, 0), (16.5f, 3), (18.25f, 2), (19.25f, 1) };

        // 部屋の面と家具の環境光は、時刻が変わるたびではなく、値が目に見えて変わる間隔で書き直す。
        const float UpdateIntervalSeconds = 30f;

        // 雨の日の、昼の部屋とアバターの光に掛ける色と強さ（Spirit City は、雨の音を足すと、窓の空と一緒に部屋も暗くなる）。
        // 夜は、部屋の灯りで照らしているので変えない。アバターは部屋より明るく残す。
        static readonly Color RainTint = new Color(0.74f, 0.80f, 0.90f);
        const float RainSun = 0.82f, RainAmbient = 0.72f, RainDaylight = 0.45f;
        // 雨のフェードの間も、部屋の面の環境光は、見て分かる段階ごとにだけ書き直す。
        const float RainStep = 0.08f;

        // 踊る間の舞台の光。部屋を暗い青に落とし、アバターだけを明るく残す（Gatebox の DigitalFigureBox のライブの画面と同じ）。
        static readonly Color StageRoom = new Color(0.10f, 0.14f, 0.45f), StageSun = new Color(1.00f, 0.95f, 0.97f), StageRim = new Color(0.45f, 0.75f, 1.00f);
        const float StageSunIntensity = 0.90f, StageRimIntensity = 0.5f, StageAmbient = 0.30f, StageLamp = 0.1f, StageSeconds = 1.2f;
        const int NightSky = 1;

        float nextAt;
        float stageTarget, stage, appliedStage;
        float rainTarget, rain, appliedRain;
        float hourOverride = -1f;

        // アバターの輪郭の光は、MToon のリムの色で出す。窓の側に 2 灯目の Directional Light を置く方法は、採らなかった。MToon は
        // 明るい側と陰の側を、面の向きのしきい値（_ShadeShift）で分け、部屋着ではしきい値が負なので、真後ろから当てても、
        // 見る人を向いた胸と袖までまだらに明るくなった。アバターの全部をもう 1 回描くことにもなる。
        // 幅と強さは、マテリアルの値（AvatarProfile.materials）のままにし、色だけを時刻で変える。
        readonly List<(Material material, float strength)> rims = new();
        AvatarProfile.RoomRim[] roomRims = System.Array.Empty<AvatarProfile.RoomRim>();

        // いまの部屋で、縁の光の強さを変えるマテリアル。
        public void SetRoomRims(AvatarProfile.RoomRim[] value)
        {
            roomRims = value;
            nextAt = 0f;
        }

        // AvatarBootstrap.AvatarReady から受ける。リムの無いマテリアル（顔など）には足さない。
        public void SetupAvatar(GameObject avatar)
        {
            rims.Clear();
            CollectRims(avatar);
            screen.OutfitWorn += _ => CollectRims(avatar);
        }

        // 色違いの服のマテリアルは、着たときに複製される（AvatarProfile.Wear）ので、着替えるたびに集める。
        void CollectRims(GameObject avatar)
        {
            foreach (var material in avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m != null && m.shader.name is MToon.Utils.ShaderName or AvatarProfile.FacingShader).Distinct())
            {
                if (rims.Any(r => r.material == material)) continue;
                // 複製の色は、時刻で書き換えたあとの値なので、強さは、同じ名前の複製元のものを使う。
                var original = rims.FirstOrDefault(r => r.material.name == material.name);
                var strength = original.material != null ? original.strength : material.GetColor(MToon.Utils.PropRimColor).maxColorComponent;
                if (strength <= 0f) continue;
                material.SetFloat(MToon.Utils.PropRimLightingMix, 0f);
                rims.Add((material, strength));
            }
            nextAt = 0f;
        }

        // 確認用に、時刻を固定する。負の値で端末の時刻に戻す。
        public void SetHour(float hour)
        {
            hourOverride = hour;
            nextAt = 0f;
        }

        // 窓の外の雨の量（0〜1）。弱い雨でも曇る。
        public void SetRain(float amount) => rainTarget = amount > 0f ? Mathf.Lerp(0.5f, 1f, amount) : 0f;

        // 踊る間の舞台の光（0 か 1）。
        public void SetStage(bool on) => stageTarget = on ? 1f : 0f;

        // 踊る間の空とランプの光を、見えない濃さで 1 フレームだけ描く（DanceStage.Warm）。次の Update が元へ戻す。
        public void WarmStage()
        {
            if (stage > 0f) return;
            stage = 0.001f;
            ShowSky();
            foreach (var room in rooms) room.WarmLamp();
            nextAt = 0f;
            // 夜の間は、空を混ぜないので、混ぜるシェーダーが描かれない。準備したあと、昼まで開いたままのときのために、同じ空どうしを混ぜて描く。
            if (sky != NightSky) return;
            var blended = BlendedSky(skies[sky], skies[NightSky], stage);
            foreach (var skybox in skyboxes) if (skybox != null) skybox.material = blended;
        }

        void Update()
        {
            stage = Mathf.MoveTowards(stage, stageTarget, Time.deltaTime / StageSeconds);
            if (stage != appliedStage && (stage == stageTarget || appliedStage == 1f || Mathf.Abs(stage - appliedStage) >= RainStep)) nextAt = 0f;
            if (stage != shownStage) ShowSky();
            rain = Mathf.MoveTowards(rain, rainTarget, Time.deltaTime / WindowRain.FadeSeconds);
            if (rain != appliedRain && (rain == rainTarget || Mathf.Abs(rain - appliedRain) >= RainStep)) nextAt = 0f;
            if (Time.unscaledTime < nextAt) return;
            nextAt = Time.unscaledTime + UpdateIntervalSeconds;
            var now = System.DateTime.Now;
            Apply(hourOverride >= 0f ? hourOverride : now.Hour + now.Minute / 60f);
        }

        static readonly (int from, int to)[] SkyTextures = new[] { "Front", "Back", "Left", "Right", "Up", "Down" }.Select(side => (Shader.PropertyToID($"_{side}Tex"), Shader.PropertyToID($"_Next{side}Tex"))).ToArray();
        Material blendedSky;
        RoomFaces[] rooms;
        int sky;
        float shownStage;

        // 踊る間は、舞台に合わせて夜の空へ徐々に替える。横から見ると、舞台の壁は窓を覆わない。部屋の光（Apply）と違い、毎フレーム書き直す。
        void ShowSky()
        {
            shownStage = stage;
            var shown = stage >= 1f ? skies[NightSky] : stage > 0f && sky != NightSky ? BlendedSky(skies[sky], skies[NightSky], stage) : skies[sky];
            foreach (var skybox in skyboxes) if (skybox != null) skybox.material = shown;
            // 端末の画面の部屋（無効の間もある）と ELF-MN1 の部屋の両方に当てる。どちらも、初めからシーンにある。
            rooms ??= FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var room in rooms) room.SetSky(sky, NightSky, stage);
        }

        Material BlendedSky(Material from, Material to, float blend)
        {
            if (blendedSky == null) blendedSky = new Material(skyBlend);
            foreach (var (shown, next) in SkyTextures)
            {
                blendedSky.SetTexture(shown, from.GetTexture(shown));
                blendedSky.SetTexture(next, to.GetTexture(shown));
            }
            blendedSky.SetColor("_Tint", from.GetColor("_Tint"));
            blendedSky.SetFloat("_Exposure", from.GetFloat("_Exposure"));
            blendedSky.SetFloat("_Rotation", from.GetFloat("_Rotation"));
            blendedSky.SetColor("_NextTint", to.GetColor("_Tint"));
            blendedSky.SetFloat("_NextExposure", to.GetFloat("_Exposure"));
            blendedSky.SetFloat("_NextRotation", to.GetFloat("_Rotation"));
            blendedSky.SetFloat("_Blend", blend);
            return blendedSky;
        }

        void OnDestroy()
        {
            if (blendedSky != null) Destroy(blendedSky);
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

            (appliedRain, appliedStage) = (rain, stage);
            var lamp = Mathf.Lerp(Mathf.Lerp(from.lamp, to.lamp, t), StageLamp, stage);
            var overcast = rain * (1f - lamp);

            sky = 0;
            foreach (var (since, index) in SkyHours) if (hour >= since) sky = index;
            ShowSky();

            sun.color = Color.Lerp(from.sun, to.sun, t);
            sun.intensity = Mathf.Lerp(from.sunIntensity, to.sunIntensity, t) * Mathf.Lerp(1f, RainSun, overcast);
            sun.color = Color.Lerp(sun.color, StageSun, stage);
            sun.intensity = Mathf.Lerp(sun.intensity, StageSunIntensity, stage);
            var rim = Color.Lerp(Color.Lerp(from.rim * from.rimIntensity, to.rim * to.rimIntensity, t), StageRim * StageRimIntensity, stage);
            foreach (var (material, strength) in rims) material.SetColor(MToon.Utils.PropRimColor, rim * strength * (roomRims.FirstOrDefault(r => r.material == material.name)?.scale ?? 1f));
            RenderSettings.ambientIntensity = Mathf.Lerp(from.ambientIntensity, to.ambientIntensity, t) * Mathf.Lerp(1f, RainAmbient, overcast);
            RenderSettings.ambientIntensity = Mathf.Lerp(RenderSettings.ambientIntensity, StageAmbient, stage);
            var tint = Color.Lerp(from.roomTint, to.roomTint, t) * Color.Lerp(Color.white, RainTint, overcast);
            tint = Color.Lerp(tint, StageRoom, stage);
            foreach (var room in rooms)
            {
                room.SetTint(tint, sun.color * sun.intensity);
                room.SetLamp(lamp, Mathf.Lerp(1f, RainDaylight, overcast) * (1f - stage), Mathf.Max(lamp, stage));
            }
            if (rain != rainTarget || stage != stageTarget) return;
            Debug.Log($"[TimeOfDayLight] {hour:F1} 時: sun {sun.color} {sun.intensity:F2}、輪郭 {rim}、空 {sky}、環境光 {RenderSettings.ambientIntensity:F2}、部屋 {tint}、ランプ {lamp:F2}、雨 {rain:F2}");
        }
    }
}
