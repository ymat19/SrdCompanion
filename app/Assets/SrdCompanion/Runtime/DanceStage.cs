using UnityEngine;

namespace SrdCompanion
{
    // 踊る間だけ、部屋をライブの舞台にする。部屋の光は TimeOfDayLight が落とし、ここでは、上からの光の筋、床の光の輪、紙吹雪を出す。
    // 床の輪と紙吹雪は、モーションと同じ unitychan-crs のステージの物（素材リポジトリの dance/）。ステージの全部を使わないのは、
    // ELF-MN1 の箱（高さ 2 m 弱）に収まる大きさではないためである。
    public sealed class DanceStage : MonoBehaviour
    {
        const float FadeSeconds = 1.2f;
        // 光の筋を振る角度（度）と、1 往復の秒。
        const float SwayDegrees = 9f;
        const float SwaySeconds = 6f;
        static readonly int ColorId = Shader.PropertyToID("_Color");

        [SerializeField] AvatarDance dance;
        [SerializeField] TimeOfDayLight daylight;
        [SerializeField] GameObject parts;
        [SerializeField] Transform[] beams;
        [SerializeField] Renderer[] glows;
        [SerializeField] ParticleSystem confetti;

        Transform avatar;
        Quaternion[] beamRotations;
        Color[] glowColors;
        MaterialPropertyBlock block;
        float level;
        bool on;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject value)
        {
            avatar = value.transform;
            beamRotations = System.Array.ConvertAll(beams, b => b.localRotation);
            glowColors = System.Array.ConvertAll(glows, g => g.sharedMaterial.GetColor(ColorId));
            block = new MaterialPropertyBlock();
        }

        void LateUpdate()
        {
            if (avatar == null) return;
            var next = dance.Moving && dance.Active;
            if (next != on)
            {
                on = next;
                daylight.SetStage(on);
                if (on)
                {
                    transform.SetPositionAndRotation(avatar.position, avatar.rotation);
                    parts.SetActive(true);
                }
            }
            if (!parts.activeSelf) return;
            level = Mathf.MoveTowards(level, on ? 1f : 0f, Time.deltaTime / FadeSeconds);
            var emission = confetti.emission;
            emission.enabled = on && dance.Celebrating;
            for (var i = 0; i < glows.Length; i++)
            {
                var color = glowColors[i];
                color.a *= level;
                glows[i].GetPropertyBlock(block);
                block.SetColor(ColorId, color);
                glows[i].SetPropertyBlock(block);
            }
            var phase = Time.time / SwaySeconds * 2f * Mathf.PI;
            for (var i = 0; i < beams.Length; i++)
                beams[i].localRotation = Quaternion.AngleAxis(Mathf.Sin(phase + i * 1.3f) * SwayDegrees, Vector3.forward) * beamRotations[i];
            if (!on && level <= 0f && confetti.particleCount == 0) parts.SetActive(false);
        }
    }
}
