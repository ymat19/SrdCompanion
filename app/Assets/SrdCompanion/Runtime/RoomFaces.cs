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
        // 奥の壁の幅に並べる壁紙の枚数。実物の壁紙のリピートでは ELF-MN1 のパネルで柄が細かすぎるので、実寸ではなく箱に対して
        // 並べる。家具を置いて SRDViewSpaceScale が上がると、アバターに対する柄の比は変わる（IMERIS と机と椅子では、水玉の直径が頭の幅の約 0.42 倍）。
        [SerializeField] float wallpaperTilesAcross;
        // 床のテクスチャ 1 枚が表す実物の幅（m）。アバターの VRM の実寸に対して並べる。
        [SerializeField] float floorTextureSize;
        // 壁の環境光（暖かい白）。床は色だけをこれにし、明るさはシーンの既定の環境光にそろえる。
        [SerializeField] Color roomAmbient;
        // Built-in の点光源とスポットの減衰は、およそ 1 / (1 + 25 (d / range)^2) である。奥の壁の下端までの距離に
        // 掛けて range にする係数。
        [SerializeField] float spotRangePerDistance;

        // 部屋の家具（Room.prefab の子の Furniture）。子はアバターのルートの座標（m）で置く。置く位置は SrdViewSpaceFit が決める。
        public Transform Furniture => transform.Find("Furniture");

        // worldPerBox は、Presence の中の 1 が、アバターの大きさでの何 m にあたるか。
        public void Fit(Transform watcher, Vector3 boxMin, Vector3 boxMax, float worldPerBox)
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
            var spot = room.Find("Spot").GetComponent<Light>();
            spot.transform.position = watcher.position;
            spot.transform.localRotation = Quaternion.LookRotation(new Vector3(center.x, boxMin.y + 0.7f * size.y, boxMax.z) - spot.transform.localPosition);
            spot.range = spotRangePerDistance * worldPerBox * Vector3.Distance(spot.transform.localPosition, new Vector3(center.x, boxMin.y, boxMax.z));

            // 壁は、R3 の暖かい白をそのまま環境光にする（左右の壁は、見る人の側からの光がほとんど当たらず、明るさを
            // 環境光で決めるため）。床は、色だけを暖かい白にし、明るさはシーンの既定の環境光（Skybox）にそろえる（床は
            // sun にも照らされ、#E8E0E4 をそのまま足すと白く飛んだ）。Renderer に環境光を保存する欄は無いので、
            // CustomProvided の光のプローブに、つなぐたびに渡す。
            var wallAmbient = new SphericalHarmonicsL2();
            wallAmbient.AddAmbientLight(roomAmbient);
            var scene = RenderSettings.ambientProbe;
            var floorAmbient = wallAmbient * ((scene[0, 0] + scene[1, 0] + scene[2, 0]) / (wallAmbient[0, 0] + wallAmbient[1, 0] + wallAmbient[2, 0]));
            foreach (var (face, sh) in new[] { ("Back", wallAmbient), ("Left", wallAmbient), ("Right", wallAmbient), ("Floor", floorAmbient) })
            {
                var block = new MaterialPropertyBlock();
                block.CopySHCoefficientArraysFrom(new[] { sh });
                room.Find(face).GetComponent<Renderer>().SetPropertyBlock(block);
            }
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
