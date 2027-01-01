using UnityEngine;

namespace SrdCompanion
{
    // 部屋の内装（寝室、キッチン）。SceneBuilder が RoomFaces の子に置き、RoomFaces が 1 つだけを有効にする。
    // どの内装も、窓のある奥の壁が -Z にあり、内側の面が +Z を向く。
    // シーンを分けて LoadSceneMode.Additive で読まないのは、部屋が端末の画面用と ELF-MN1 用の 2 つあり、同じ土台（スポット、ベッド）を使うため。
    public sealed class RoomInterior : MonoBehaviour
    {
        // IMERIS.json の room.name と同じ値。寝室は空。
        [SerializeField] string id = "";
        // アバターの真後ろに置く、奥の壁の面と床の交わる点（内装の座標、m）。
        [SerializeField] Vector3 anchor;
        // 奥の壁の内側の面の z（同じ座標）。
        [SerializeField] float wallZ;
        // 昼の点光源の位置（同じ座標）。
        [SerializeField] Vector3 daylight;
        // 部屋の環境光に掛ける倍率。1 より小さくすると、窓の光の当たる所と当たらない所の差が大きくなる。
        [SerializeField] float ambient = 1f;
        // 昼の点光源の強さと届く距離（m）。furnitureLit が true なら、家具と床にも当てる。
        [SerializeField] float daylightIntensity = 0.75f, daylightRange = 9f;
        [SerializeField] bool furnitureLit;
        // ランプの電球の位置。夜のランプの光は、ここから出す。
        [SerializeField] Transform lampSource;
        // ランプの光の強さと届く距離（m）と、昼も点けておく割合（0 なら、昼は消す）。
        [SerializeField] float lampIntensity = 1.2f, lampRange = 2.2f, lampByDay;
        // ランプのほかに、灯りの強さに合わせて光らせる物（窓の電球の飾り）と、そのまわりのにじむ光。
        [SerializeField] Renderer[] bulbs = System.Array.Empty<Renderer>();
        [SerializeField] Renderer[] halos = System.Array.Empty<Renderer>();
        // 窓の外の空の板と、空ごとのマテリアル（TimeOfDayLight.skies の並びで、1 つの空につき板のサブメッシュの数だけ続く）。
        [SerializeField] Renderer windowSky;
        [SerializeField] Material[] windowSkies = System.Array.Empty<Material>();
        // アバターが持つ物（アバターのルートの下のノードの名前。コンマで区切る）と、使っていない間に部屋に置いてある同じ物。
        [SerializeField] string[] heldProps = System.Array.Empty<string>();
        [SerializeField] GameObject[] restingProps = System.Array.Empty<GameObject>();
        // 左右の足の下に敷く、丸くぼけた影の板（空なら出さない）。部屋の床は、sun の影を受けないので、足が床から浮いて見える。
        [SerializeField] Renderer[] footShadows = System.Array.Empty<Renderer>();
        // 板を置く高さ（m）。見えている床とラグの面は、アバターが立つ高さ（anchor）より上にあるので、anchor に置くと隠れる。
        [SerializeField] float footShadowY;
        // 影の濃さが 0 になる、足の裏の高さ（m）。
        const float FootShadowFade = 0.12f;
        static readonly int ShadowColor = Shader.PropertyToID("_Color");
        MaterialPropertyBlock footBlock;
        string[][] heldNames;
        Vector3[] restingScales;

        public string Id => id;
        public Vector3 Anchor => anchor;
        public float WallZ => wallZ;
        public Vector3 Daylight => daylight;
        public float Ambient => ambient;
        public float DaylightIntensity => daylightIntensity;
        public float DaylightRange => daylightRange;
        public bool FurnitureLit => furnitureLit;
        public Transform LampSource => lampSource;
        public float LampIntensity => lampIntensity;
        public float LampRange => lampRange;
        public float LampByDay => lampByDay;
        public Renderer[] Bulbs => bulbs;
        public Renderer[] Halos => halos;

        public string[][] HeldNames => heldNames ??= System.Array.ConvertAll(heldProps, names => names.Split(','));

        // 置いてある物を、アバターが持っていない割合（free に物の名前を渡すと返る 0〜1）の大きさにする。
        public void ShowResting(System.Func<string, float> free)
        {
            restingScales ??= System.Array.ConvertAll(restingProps, prop => prop.transform.localScale);
            for (var i = 0; i < restingProps.Length; i++)
            {
                var size = 1f;
                foreach (var name in HeldNames[i]) size = Mathf.Min(size, free(name));
                restingProps[i].SetActive(size > 0f);
                restingProps[i].transform.localScale = restingScales[i] * size;
            }
        }

        // balls は、左右の足の裏の前寄りの点と、足の向き（世界の座標）。
        public void PlaceFootShadows((Vector3 position, Vector3 forward)[] balls)
        {
            footBlock ??= new MaterialPropertyBlock();
            for (var i = 0; i < footShadows.Length; i++)
            {
                var shadow = footShadows[i];
                var (ball, along) = (transform.InverseTransformPoint(balls[i].position), transform.InverseTransformDirection(balls[i].forward));
                along = new Vector3(along.x, 0f, along.z).normalized;
                shadow.transform.localPosition = new Vector3(ball.x, footShadowY, ball.z) - along * 0.03f;
                if (along != Vector3.zero) shadow.transform.localRotation = Quaternion.LookRotation(Vector3.down, along);
                var color = shadow.sharedMaterial.color;
                color.a *= Mathf.Clamp01(1f - Mathf.Max(0f, ball.y - anchor.y) / FootShadowFade);
                footBlock.SetColor(ShadowColor, color);
                shadow.SetPropertyBlock(footBlock);
            }
        }

        static readonly int NextTex = Shader.PropertyToID("_NextTex"), NextTexST = Shader.PropertyToID("_NextTex_ST"), Blend = Shader.PropertyToID("_Blend"), SkyAlpha = Shader.PropertyToID("_SkyAlpha");
        // 空の板、壁の裏の床（SceneBuilder.AttachFades）、雨（WindowRain）、壁（CabinFade）の順に重ねる。
        const int SkyFadeOrder = -6;
        readonly System.Collections.Generic.Dictionary<Material, Material> skyFades = new();
        MaterialPropertyBlock skyBlock;
        Material[] skyShown;
        (int index, int next, float blend) sky;
        float skyAlpha = 1f;

        // index と next は TimeOfDayLight.skies の番号で、blend は next を混ぜる割合。
        public void SetSky(int index, int next, float blend)
        {
            sky = (index, next, blend);
            ShowSky();
        }

        // 奥の壁と一緒に、窓の外の空の板を薄くする（0〜1）。
        public void SetSkyAlpha(float value)
        {
            skyAlpha = value;
            ShowSky();
        }

        void ShowSky()
        {
            if (windowSky == null) return;
            windowSky.enabled = skyAlpha > 0f;
            windowSky.sortingOrder = skyAlpha < 1f ? SkyFadeOrder : 0;
            var count = windowSkies.Length / RoomFaces.SkyCount;
            skyShown ??= new Material[count];
            for (var i = 0; i < count; i++)
            {
                var material = windowSkies[sky.index * count + i];
                skyShown[i] = skyAlpha < 1f ? SkyFade(material) : material;
            }
            windowSky.sharedMaterials = skyShown;
            skyBlock ??= new MaterialPropertyBlock();
            for (var i = 0; i < count; i++)
            {
                var material = windowSkies[sky.next * count + i];
                var (scale, offset) = (material.mainTextureScale, material.mainTextureOffset);
                skyBlock.SetTexture(NextTex, material.mainTexture);
                skyBlock.SetVector(NextTexST, new Vector4(scale.x, scale.y, offset.x, offset.y));
                skyBlock.SetFloat(Blend, sky.blend);
                skyBlock.SetFloat(SkyAlpha, skyAlpha);
                windowSky.SetPropertyBlock(skyBlock, i);
            }
        }

        // 空の板の、半透明の複製。カメラのスカイボックスに重ねるので、スカイボックスのあとに描く。
        Material SkyFade(Material source)
        {
            if (skyFades.TryGetValue(source, out var fade)) return fade;
            fade = new Material(source) { renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent };
            fade.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
            fade.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            // デプスを書くと、空の板より遠い床が、あとから描けない。
            fade.SetFloat("_ZWrite", 0f);
            return skyFades[source] = fade;
        }

        void OnDestroy()
        {
            foreach (var fade in skyFades.Values) Destroy(fade);
        }
    }
}
