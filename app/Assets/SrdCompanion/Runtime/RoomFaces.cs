using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion
{
    // ELF-MN1 と端末の画面に映す部屋（Room.prefab の根）。部屋は世界に固定し、View Space の箱は、それをのぞく窓として動く
    // （Item 74 の設計の 5 節）。部屋の 4 面（Unity の Quad。表は -Z を向く）を、SrdViewSpaceFit が求めた範囲（部屋の根の座標の m）の
    // 奥・左・右・下の面に置き、スポットと面ごとの環境光を当てる。
    // 並びは Sony の PortraitSRDisplayBox（壁 3 面と床。箱と同じ寸法）と同じだが、そのメッシュには UV が無く
    // テクスチャを貼れないので使わない。
    public sealed class RoomFaces : MonoBehaviour
    {
        // 立っている倍率のとき、ELF-MN1 の箱の幅に並べる壁紙の枚数（柄の見た目の大きさを、アバターに対する比で決めるため）。
        // SrdViewSpaceFit が、立っている倍率の箱の幅（m）で割り、1 m あたりの枚数にする。
        [SerializeField] float wallpaperTilesAcross;
        public float WallpaperTilesAcross => wallpaperTilesAcross;
        // 床のテクスチャ 1 枚が表す実物の幅（m）。アバターの VRM の実寸に対して並べる。
        [SerializeField] float floorTextureSize;
        // 壁の環境光（暖かい白）。床は色だけをこれにし、明るさはシーンの既定の環境光にそろえる。
        [SerializeField] Color roomAmbient;
        // Built-in の点光源とスポットの減衰は、およそ 1 / (1 + 25 (d / range)^2) である。奥の壁の下端までの距離に
        // 掛けて range にする係数。
        [SerializeField] float spotRangePerDistance;

        // boxMin と boxMax は部屋の根の座標（m）。壁紙は 1 m あたり wallTilesPerMeter 枚、床は floorTextureSize m に 1 枚並べる。
        // 部屋が世界に固定なので、倍率が変わると、壁紙と床の柄もアバターと同じ比で大きさを変える（オーナーの「なんで壁紙は
        // 変化ないんだよ」）。
        public void Fit(Transform watcher, Vector3 boxMin, Vector3 boxMax, float wallTilesPerMeter)
        {
            var room = transform;
            var size = boxMax - boxMin;
            var wall = wallTilesPerMeter;
            var floor = 1f / floorTextureSize;
            var center = (boxMin + boxMax) / 2f;
            Place(room.Find("Back"), new Vector3(center.x, center.y, boxMax.z), Quaternion.identity, new Vector2(size.x, size.y), new Vector2(size.x, size.y) * wall);
            Place(room.Find("Left"), new Vector3(boxMin.x, center.y, center.z), Quaternion.Euler(0f, -90f, 0f), new Vector2(size.z, size.y), new Vector2(size.z, size.y) * wall);
            Place(room.Find("Right"), new Vector3(boxMax.x, center.y, center.z), Quaternion.Euler(0f, 90f, 0f), new Vector2(size.z, size.y), new Vector2(size.z, size.y) * wall);
            Place(room.Find("Floor"), new Vector3(center.x, boxMin.y, center.z), Quaternion.Euler(90f, 0f, 0f), new Vector2(size.x, size.z), new Vector2(size.x, size.z) * floor);

            // スポットは、合わせたときの見る人の位置（SRD の WatcherCamera）から、奥の壁の上から 3 分の 1 の高さへ向け、
            // 壁の上を明るく、下へ暗くする（room-gate2）。箱の手前の
            // 上の辺に置くと、奥の壁の上端に近すぎて、そこだけ白く飛んだ。
            var spot = room.Find("Spot").GetComponent<Light>();
            spot.transform.position = watcher.position;
            spot.transform.localRotation = Quaternion.LookRotation(new Vector3(center.x, boxMin.y + 0.7f * size.y, boxMax.z) - spot.transform.localPosition);
            spot.range = spotRangePerDistance * Vector3.Distance(spot.transform.localPosition, new Vector3(center.x, boxMin.y, boxMax.z));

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
