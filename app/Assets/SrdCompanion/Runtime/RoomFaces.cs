using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion
{
    // ELF-MN1 の中の部屋（Room.prefab の根）。部屋の 4 面（Unity の Quad。表は -Z を向く）を、View Space の箱（Presence の中の
    // 座標）の奥・左・右・下の面に重ね、スポットと面ごとの環境光を当てる。箱は接続のときに機器の寸法で決まるので、
    // 面の位置と柄の並べ方は、つなぐたびに SrdViewSpaceFit から呼ばれて決める。
    // 並びは Sony の PortraitSRDisplayBox（壁 3 面と床。箱と同じ寸法）と同じだが、そのメッシュには UV が無く
    // テクスチャを貼れないので使わない。
    public sealed class RoomFaces : MonoBehaviour
    {
        // 立っている倍率のとき、奥の壁の幅に並べる壁紙の枚数（柄の見た目の大きさを、アバターに対する比で決めるため）。
        [SerializeField] float wallpaperTilesAcross;
        // 床のテクスチャ 1 枚が表す実物の幅（m）。アバターの VRM の実寸に対して並べる。
        [SerializeField] float floorTextureSize;
        // 壁の環境光（暖かい白）。床は色だけをこれにし、明るさはシーンの既定の環境光にそろえる。
        [SerializeField] Color roomAmbient;
        // Built-in の点光源とスポットの減衰は、およそ 1 / (1 + 25 (d / range)^2) である。奥の壁の下端までの距離に
        // 掛けて range にする係数。
        [SerializeField] float spotRangePerDistance;

        // Rescale が書くもの。Fit で決める。
        Material floorMaterial;
        Vector2 floorSize;
        // 壁紙の 3 面のマテリアルと、wallpaperWorldPerBox の倍率のときの並べる数。
        Material[] wallMaterials;
        Vector2[] wallTiling;
        float wallpaperWorldPerBox;
        Light spot;
        float spotDistance;

        // worldPerBox は、Presence の中の 1 が、アバターの大きさでの何 m にあたるか。wallpaperWorldPerBox は、壁紙を奥の壁の幅に
        // wallpaperTilesAcross 枚並べる倍率（ELF-MN1 では立っている倍率）。
        public void Fit(Transform watcher, Vector3 boxMin, Vector3 boxMax, float worldPerBox, float wallpaperWorldPerBox)
        {
            var room = transform;
            var size = boxMax - boxMin;
            var wall = wallpaperTilesAcross / size.x;
            var floor = worldPerBox / floorTextureSize;
            var center = (boxMin + boxMax) / 2f;
            room.localPosition = Vector3.zero;
            room.localRotation = Quaternion.identity;
            room.localScale = Vector3.one;
            Place(room.Find("Back"), new Vector3(center.x, center.y, boxMax.z), Quaternion.identity, new Vector2(size.x, size.y), new Vector2(size.x, size.y) * wall);
            Place(room.Find("Left"), new Vector3(boxMin.x, center.y, center.z), Quaternion.Euler(0f, -90f, 0f), new Vector2(size.z, size.y), new Vector2(size.z, size.y) * wall);
            Place(room.Find("Right"), new Vector3(boxMax.x, center.y, center.z), Quaternion.Euler(0f, 90f, 0f), new Vector2(size.z, size.y), new Vector2(size.z, size.y) * wall);
            Place(room.Find("Floor"), new Vector3(center.x, boxMin.y, center.z), Quaternion.Euler(90f, 0f, 0f), new Vector2(size.x, size.z), new Vector2(size.x, size.z) * floor);

            // スポットは、合わせたときの見る人の位置（SRD の WatcherCamera）から、奥の壁の上から 3 分の 1 の高さへ向け、
            // 壁の上を明るく、下へ暗くする（room-gate2）。箱の手前の
            // 上の辺に置くと、奥の壁の上端に近すぎて、そこだけ白く飛んだ。
            spot = room.Find("Spot").GetComponent<Light>();
            spot.transform.position = watcher.position;
            spot.transform.localRotation = Quaternion.LookRotation(new Vector3(center.x, boxMin.y + 0.7f * size.y, boxMax.z) - spot.transform.localPosition);
            spotDistance = Vector3.Distance(spot.transform.localPosition, new Vector3(center.x, boxMin.y, boxMax.z));
            floorMaterial = room.Find("Floor").GetComponent<Renderer>().material;
            floorSize = new Vector2(size.x, size.z);
            wallMaterials = new[] { "Back", "Left", "Right" }.Select(face => room.Find(face).GetComponent<Renderer>().material).ToArray();
            wallTiling = wallMaterials.Select(m => m.mainTextureScale).ToArray();
            this.wallpaperWorldPerBox = wallpaperWorldPerBox;
            Rescale(worldPerBox);

            // 壁は、R3 の暖かい白をそのまま環境光にする（左右の壁は、見る人の側からの光がほとんど当たらず、明るさを
            // 環境光で決めるため）。床は、色だけを暖かい白にし、明るさはシーンの既定の環境光（Skybox）にそろえる（床は
            // sun にも照らされ、#E8E0E4 をそのまま足すと白く飛んだ）。Renderer に環境光を保存する欄は無いので、
            // CustomProvided の光のプローブに、つなぐたびに渡す。
            var wallAmbient = new SphericalHarmonicsL2();
            wallAmbient.AddAmbientLight(roomAmbient);
            var floorAmbient = FloorAmbient(roomAmbient);
            foreach (var (face, sh) in new[] { ("Back", wallAmbient), ("Left", wallAmbient), ("Right", wallAmbient), ("Floor", floorAmbient) })
            {
                var block = new MaterialPropertyBlock();
                block.CopySHCoefficientArraysFrom(new[] { sh });
                room.Find(face).GetComponent<Renderer>().SetPropertyBlock(block);
            }
        }

        // 床の環境光。壁の暖かい白の色を、シーンの既定の環境光（Skybox）の明るさにそろえる。
        static SphericalHarmonicsL2 FloorAmbient(Color roomAmbient)
        {
            var wallAmbient = new SphericalHarmonicsL2();
            wallAmbient.AddAmbientLight(roomAmbient);
            var scene = RenderSettings.ambientProbe;
            return wallAmbient * ((scene[0, 0] + scene[1, 0] + scene[2, 0]) / (wallAmbient[0, 0] + wallAmbient[1, 0] + wallAmbient[2, 0]));
        }

        // 家具（Item 62 の机と椅子）に、床と同じ環境光を当てる。家具はシーンの既定の環境光のままだと、Skybox の青みで
        // Default-Material の白が水色になった（Item 62 回 2 のレビュー）。家具の Renderer は、SceneBuilder が lightProbeUsage を
        // CustomProvided にしてある。部屋が無効の間（端末の画面）も、値は Room.prefab の roomAmbient から決まる。
        public void LightFurniture(Transform furniture)
        {
            var block = new MaterialPropertyBlock();
            block.CopySHCoefficientArraysFrom(new[] { FloorAmbient(roomAmbient) });
            foreach (var renderer in furniture.GetComponentsInChildren<Renderer>(true)) renderer.SetPropertyBlock(block);
        }

        // 箱の寸法は変えずに、SRDViewSpaceScale だけが変わるとき（SrdViewSpaceFit が座る間と寝る間に倍率を変える）に、毎フレーム
        // 呼ばれる。世界の m で決まる床の柄、壁紙の柄、スポットの届く距離を当て直す。壁紙を箱に対して並べたままにすると、倍率を
        // 上げたときにアバターと床だけが縮み、壁紙が変わらなかった（オーナーの「なんで壁紙は変化ないんだよ」）。壁紙は、各面の
        // 中ほどの UV を変えずに並べる数を変え、カメラが部屋の中ほどへ寄る、引く動きと同じ向きに縮める。Fit の
        // MaterialPropertyBlock、SphericalHarmonicsL2、Renderer.material の取得は割り当てを伴うので、ここでは行わない。
        public void Rescale(float worldPerBox)
        {
            floorMaterial.mainTextureScale = floorSize * (worldPerBox / floorTextureSize);
            for (var i = 0; i < wallMaterials.Length; i++)
            {
                var tiling = wallTiling[i] * (worldPerBox / wallpaperWorldPerBox);
                wallMaterials[i].mainTextureScale = tiling;
                wallMaterials[i].mainTextureOffset = (wallTiling[i] - tiling) / 2f;
            }
            spot.range = spotRangePerDistance * worldPerBox * spotDistance;
        }

        static void Place(Transform face, Vector3 position, Quaternion rotation, Vector2 size, Vector2 tiling)
        {
            face.localPosition = position;
            face.localRotation = rotation;
            face.localScale = new Vector3(size.x, size.y, 1f);
            // 面ごとに並べる数が違うので、面ごとのマテリアル（Renderer.material）にする。
            face.GetComponent<Renderer>().material.mainTextureScale = tiling;
        }
    }
}
