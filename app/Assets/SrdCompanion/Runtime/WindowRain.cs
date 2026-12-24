using UnityEngine;

namespace SrdCompanion
{
    // 窓の外の雨（Spirit City の、雨の音と窓の雨の連動に倣う）。雨粒は Unity の ParticleSystem、空を曇らせる霧は、空の手前の半透明の板で描く。
    public sealed class WindowRain : MonoBehaviour
    {
        public const float FadeSeconds = 3f;
        // 雨の量が 1 のときの、1 秒に落とす雨粒の数。
        const float DropsPerSecond = 2200f;
        // 霧は、空の雲の形が少し残る濃さにする。色は、昼の雨雲と、夜の空に合わせる。
        const float MistAlpha = 0.9f;
        static readonly Color DayMist = new Color(0.64f, 0.67f, 0.71f);
        static readonly Color NightMist = new Color(0.07f, 0.09f, 0.15f);
        static readonly Color DayDrop = new Color(0.95f, 0.97f, 1f, 0.75f);
        static readonly Color NightDrop = new Color(0.62f, 0.72f, 0.92f, 0.55f);

        [SerializeField] RoomFaces room;
        [SerializeField] ParticleSystem drops;
        [SerializeField] Renderer mist;

        ParticleSystemRenderer dropRenderer;
        MaterialPropertyBlock block;
        float target;
        float amount;

        public void SetAmount(float value) => target = value;

        void Awake()
        {
            dropRenderer = drops.GetComponent<ParticleSystemRenderer>();
            block = new MaterialPropertyBlock();
            Show();
        }

        void Update()
        {
            if (amount == 0f && target == 0f) return;
            amount = Mathf.MoveTowards(amount, target, Time.deltaTime / FadeSeconds);
            Show();
        }

        void Show()
        {
            // 壁の裏へ回って壁を消す間は、空と同じく消す。
            var visible = amount * room.WallAlpha;
            mist.enabled = dropRenderer.enabled = visible > 0f;
            var emission = drops.emission;
            emission.rateOverTime = DropsPerSecond * amount;
            if (visible <= 0f) return;
            // 弱い雨でも曇らせるので、霧は、雨の量より先に濃くする。
            Paint(mist, Color.Lerp(DayMist, NightMist, room.LampLevel), MistAlpha * Mathf.Clamp01(amount / 0.45f) * room.WallAlpha);
            var drop = Color.Lerp(DayDrop, NightDrop, room.LampLevel);
            Paint(dropRenderer, drop, drop.a * room.WallAlpha);
        }

        // RoomFaces.LightFurniture が、時刻が変わるたびに PropertyBlock を作り直すので、毎フレーム書く。
        void Paint(Renderer renderer, Color color, float alpha)
        {
            color.a = alpha;
            renderer.GetPropertyBlock(block);
            block.SetColor("_Color", color);
            renderer.SetPropertyBlock(block);
        }
    }
}
