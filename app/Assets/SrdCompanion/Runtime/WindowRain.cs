using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 窓の外の雨（Spirit City の、雨の音と窓の雨の連動に倣う）。落ちる雨粒と、窓ガラスに付く水滴は Unity の ParticleSystem、空を曇らせる霧は、
    // 空の手前の半透明の板で描く。
    public sealed class WindowRain : MonoBehaviour
    {
        public const float FadeSeconds = 3f;
        // 雨の量が 1 のときの、1 秒に落とす雨粒の数。
        const float DropsPerSecond = 2200f;
        // 同じく、窓ガラスに付く水滴の数と、ガラスを流れ落ちる水滴の数。
        const float BeadsPerSecond = 950f, RunsPerSecond = 24f;
        // 霧は、空の雲の形が少し残る濃さにする。色は、昼の雨雲と、夜の空に合わせる。
        const float MistAlpha = 0.9f;
        const int FadeOrder = -4;
        static readonly Color DayMist = new Color(0.64f, 0.67f, 0.71f);
        static readonly Color NightMist = new Color(0.07f, 0.09f, 0.15f);
        static readonly Color DayDrop = new Color(0.95f, 0.97f, 1f, 0.75f);
        static readonly Color NightDrop = new Color(0.62f, 0.72f, 0.92f, 0.55f);
        static readonly Color DayBead = new Color(1f, 1f, 1f, 0.9f);
        static readonly Color NightBead = new Color(0.82f, 0.88f, 1f, 0.8f);

        [SerializeField] RoomFaces room;
        [SerializeField] ParticleSystem drops;
        [SerializeField] ParticleSystem beads;
        [SerializeField] ParticleSystem runs;
        [SerializeField] Renderer mist;

        ParticleSystemRenderer dropRenderer, beadRenderer, runRenderer;
        MaterialPropertyBlock block;
        Renderer[] renderers;
        (Material material, int queue)[] materials;
        int firstQueue;
        float target;
        float amount;

        public void SetAmount(float value) => target = value;

        void Awake()
        {
            dropRenderer = drops.GetComponent<ParticleSystemRenderer>();
            beadRenderer = beads.GetComponent<ParticleSystemRenderer>();
            runRenderer = runs.GetComponent<ParticleSystemRenderer>();
            block = new MaterialPropertyBlock();
            renderers = new[] { mist, dropRenderer, beadRenderer, runRenderer };
            materials = renderers.SelectMany(r => r.materials).Where(m => m != null).Select(m => (m, m.renderQueue)).ToArray();
            firstQueue = materials.Min(m => m.queue);
        }

        void OnDestroy()
        {
            foreach (var (material, _) in materials) Destroy(material);
        }

        // 部屋の側から見る間は、雨は部屋の奥にあるので、ベッドの前に描く（SceneBuilder.MistQueue）。壁の裏から見る間は、雨が部屋の手前になる。
        // 同じ順では、あとから描くスカイボックスと、フェードしている壁が雨を塗りつぶすので、既定の半透明の順に戻す。
        // Update で替えないのは、視点が壁の裏へ動いたフレーム（SrdViewSpaceFit の LateUpdate）だけ、雨が消えるため。
        void LateUpdate()
        {
            // 正面へ戻って壁が現れる間は、空の板も半透明なので、空（RoomInterior）と壁（CabinFade）の間に描く。
            var fading = !room.EyeBehindWall && room.WallAlpha < 1f;
            const int transparent = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            foreach (var (material, queue) in materials)
                material.renderQueue = room.EyeBehindWall ? transparent : fading ? transparent + queue - firstQueue : queue;
            foreach (var renderer in renderers) renderer.sortingOrder = fading ? FadeOrder : 0;
        }

        // 内装を替えて有効になったときに、降っている雨を 0 から出し直さない。
        void OnEnable()
        {
            amount = target;
            Show();
            if (amount == 0f) return;
            // 無効の間に消えた粒を、落ち続けていたときの数まで進める。
            foreach (var system in new[] { drops, beads, runs })
            {
                system.Simulate(system.main.startLifetime.constantMax, true, true);
                system.Play();
            }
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
            mist.enabled = dropRenderer.enabled = beadRenderer.enabled = runRenderer.enabled = visible > 0f;
            Emit(drops, DropsPerSecond);
            Emit(beads, BeadsPerSecond);
            Emit(runs, RunsPerSecond);
            if (visible <= 0f) return;
            // 弱い雨でも曇らせるので、霧は、雨の量より先に濃くする。
            Paint(mist, Color.Lerp(DayMist, NightMist, room.NightLevel), MistAlpha * Mathf.Clamp01(amount / 0.45f) * room.WallAlpha);
            var drop = Color.Lerp(DayDrop, NightDrop, room.NightLevel);
            Paint(dropRenderer, drop, drop.a * room.WallAlpha);
            // 雨がやむときは、水滴を、空が晴れるのに合わせて薄くする。
            var bead = Color.Lerp(DayBead, NightBead, room.NightLevel);
            var beadAlpha = bead.a * Mathf.Clamp01(amount / 0.45f) * room.WallAlpha;
            Paint(beadRenderer, bead, beadAlpha);
            Paint(runRenderer, bead, beadAlpha);
        }

        void Emit(ParticleSystem system, float perSecond)
        {
            var emission = system.emission;
            emission.rateOverTime = perSecond * amount;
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
