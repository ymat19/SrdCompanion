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
        // ランプの電球の位置。夜のランプの光は、ここから出す。
        [SerializeField] Transform lampSource;
        // ランプのほかに、灯りの強さに合わせて光らせる物（窓の電球の飾り）と、そのまわりのにじむ光。
        [SerializeField] Renderer[] bulbs = System.Array.Empty<Renderer>();
        [SerializeField] Renderer[] halos = System.Array.Empty<Renderer>();
        // 窓の外の空の板と、空ごとのマテリアル（TimeOfDayLight.skies の並びで、1 つの空につき板のサブメッシュの数だけ続く）。
        [SerializeField] Renderer windowSky;
        [SerializeField] Material[] windowSkies = System.Array.Empty<Material>();
        // アバターが持つ物（アバターのルートの下のノードの名前。コンマで区切る）と、使っていない間に部屋に置いてある同じ物。
        [SerializeField] string[] heldProps = System.Array.Empty<string>();
        [SerializeField] GameObject[] restingProps = System.Array.Empty<GameObject>();
        string[][] heldNames;

        public string Id => id;
        public Vector3 Anchor => anchor;
        public float WallZ => wallZ;
        public Vector3 Daylight => daylight;
        public Transform LampSource => lampSource;
        public Renderer[] Bulbs => bulbs;
        public Renderer[] Halos => halos;
        public Renderer WindowSky => windowSky;

        // アバターが持っている間は、置いてある物を隠す。
        public void ShowResting(Transform avatar)
        {
            heldNames ??= System.Array.ConvertAll(heldProps, names => names.Split(','));
            for (var i = 0; i < restingProps.Length; i++)
            {
                var free = true;
                foreach (var name in heldNames[i])
                {
                    var held = avatar.Find(name);
                    if (held != null && held.gameObject.activeSelf) free = false;
                }
                restingProps[i].SetActive(free);
            }
        }

        // index は TimeOfDayLight.skies の番号。
        public void SetSky(int index)
        {
            var count = windowSkies.Length / RoomFaces.SkyCount;
            var materials = new Material[count];
            System.Array.Copy(windowSkies, index * count, materials, 0, count);
            windowSky.sharedMaterials = materials;
        }
    }
}
