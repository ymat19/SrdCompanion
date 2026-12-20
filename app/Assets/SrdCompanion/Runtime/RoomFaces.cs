using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion
{
    // ELF-MN1 と端末の画面に映す部屋（Room.prefab の根）。部屋は世界に固定し、View Space の箱は、それをのぞく窓として動く
    // （Item 74 の設計の 5 節）。奥の壁と床（Unity の Quad。表は -Z を向く）を、SrdViewSpaceFit が求めた範囲（部屋の根の座標の m）の
    // 奥と下の面に置き、スポットと面ごとの環境光を当てる。左右の壁は置かない（オーナーの「左右の壁そもそもいらねえだろ」）。
    // Sony の PortraitSRDisplayBox（壁 3 面と床。箱と同じ寸法）を使わないのは、そのメッシュに UV が無く、テクスチャを貼れないため。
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
        // FurnishedCabin の寝室（Item 86 の 2）。SceneBuilder が根に置く。実寸は人の身長 1.75 m 向けなので、IMERIS の身長に合わせて縮める。
        [SerializeField] Transform cabin;
        // 窓の中心の壁の面の点（cabin の座標）。この点を、アバターの後ろの壁の面に重ねる。
        [SerializeField] Vector3 cabinAnchor;
        [SerializeField] float cabinScale = 0.83f;
        // 窓の壁から手前の壁の内側の面までの奥行き（cabin の座標、m）。
        [SerializeField] float cabinDepth = 6.1f;
        // 寝室の奥の壁の範囲（cabin の座標の x と y の、小さい方と大きい方）と、壁の厚さ（m）。SceneBuilder が、メッシュから求める。
        // 引いたとき、回したとき、動かしたときに、寝室の外の空が映らないよう、壁と床の板を、この範囲の外へ続ける（Item 89 の 3.4.2）。
        [SerializeField] Vector2 cabinWallMin;
        [SerializeField] Vector2 cabinWallMax;
        [SerializeField] float cabinWallDepth;
        // 寝室の壁と床の材質のコピー（テクスチャの座標を、壁と床の 1 点に縮めたもの）。板に当てる。
        [SerializeField] Material cabinWallMaterial;
        [SerializeField] Material cabinFloorMaterial;
        // 寝るアクティビティの間だけ出すベッド（AvatarPlacement.ShowBed）。立つ場所の窓の前には、アバターがいるので常設しない。
        [SerializeField] Transform sleepBed;
        // 寝室のランプの電球の位置。夜のランプの光は、ここから出す。
        [SerializeField] Transform lampSource;
        // 夜のランプの強さ（時刻が夜のときの Light.intensity）。
        [SerializeField] float lampIntensity = 1.2f;

        // boxMin と boxMax は部屋の根の座標（m）。litMin と litMax は、アバターが動く範囲（同じ座標）で、スポットの向きと届く距離を
        // これで決める。部屋は上と左右へ大きく広げるので、部屋の大きさで決めると、スポットが壁の高い所を向いた。
        // 壁紙は 1 m あたり wallTilesPerMeter 枚、床は floorTextureSize m に 1 枚並べる。
        // 部屋が世界に固定なので、倍率が変わると、壁紙と床の柄もアバターと同じ比で大きさを変える（オーナーの「なんで壁紙は
        // 変化ないんだよ」）。
        public void Fit(Transform watcher, Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax, float wallTilesPerMeter)
        {
            var room = transform;
            var size = boxMax - boxMin;
            var wall = wallTilesPerMeter;
            var floor = 1f / floorTextureSize;
            var center = (boxMin + boxMax) / 2f;
            // 寝室があるときは、板の材質のテクスチャの座標を、寝室の壁と床の 1 点に縮めてあるので、並べる枚数は書き換えない。
            var tiled = cabin == null;
            Place(room.Find("Back"), new Vector3(center.x, center.y, boxMax.z), Quaternion.identity, new Vector2(size.x, size.y), new Vector2(size.x, size.y) * wall, tiled);
            Place(room.Find("Floor"), new Vector3(center.x, boxMin.y, center.z), Quaternion.Euler(90f, 0f, 0f), new Vector2(size.x, size.z), new Vector2(size.x, size.z) * floor, tiled);

            // スポットは、合わせたときの見る人の位置（SRD の WatcherCamera）から、奥の壁の上から 3 分の 1 の高さへ向け、
            // 壁の上を明るく、下へ暗くする（room-gate2）。箱の手前の
            // 上の辺に置くと、奥の壁の上端に近すぎて、そこだけ白く飛んだ。
            var spot = room.Find("Spot").GetComponent<Light>();
            spot.transform.position = watcher.position;
            var litCenter = (litMin.x + litMax.x) / 2f;
            spot.transform.localRotation = Quaternion.LookRotation(new Vector3(litCenter, litMin.y + 0.7f * (litMax.y - litMin.y), boxMax.z) - spot.transform.localPosition);
            spot.range = spotRangePerDistance * Vector3.Distance(spot.transform.localPosition, new Vector3(litCenter, litMin.y, boxMax.z));

            // 壁は、R3 の暖かい白をそのまま環境光にする。床は、色だけを暖かい白にし、明るさはシーンの既定の環境光（Skybox）にそろえる（床は
            // sun にも照らされ、#E8E0E4 をそのまま足すと白く飛んだ）。Renderer に環境光を保存する欄は無いので、
            // CustomProvided の光のプローブに、つなぐたびに渡す。
            PlaceCabin(boxMin, boxMax, litMin, litMax);
            ApplyAmbient();
            PlaceLamp(boxMin, boxMax, litMin, litMax);
        }

        // 寝室を、窓の中心をアバターの真後ろの壁の面（奥の壁と同じ位置）に、床を立つ床に重ねて置く。cabin は奥へ向かう向き（-Z）に
        // 窓があるので、180 度回して、見る人の側（-Z）へ部屋が広がるようにする。奥の壁と床の面は、寝室の壁と床が代わるので隠す。
        // ベッドを、床の中心 center（世界の座標）に、rotation（頭の端が -Z の向きを、世界の向きに直したもの）で出す。大きさは寝室と同じ。
        public void ShowBed(bool show, Vector3 center, Quaternion rotation)
        {
            if (sleepBed == null) return;
            sleepBed.gameObject.SetActive(show);
            if (!show) return;
            sleepBed.SetPositionAndRotation(new Vector3(center.x, center.y, center.z), rotation);
            sleepBed.localScale = Vector3.one * cabinScale;
        }

        void PlaceCabin(Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax)
        {
            if (cabin == null) return;
            var rotation = Quaternion.Euler(0f, 180f, 0f);
            var wall = new Vector3((litMin.x + litMax.x) / 2f, litMin.y, litMax.z);
            cabin.localRotation = rotation;
            cabin.localScale = Vector3.one * cabinScale;
            cabin.localPosition = wall - rotation * (cabinAnchor * cabinScale);
            ExtendBeyondCabin(wall, boxMin, boxMax);
            FrontClipPoint = new Vector3(wall.x, (litMin.y + litMax.y) / 2f, wall.z - cabinDepth * cabinScale);
            HasFrontClip = true;
        }

        // 寝室の外へ、壁と床の板を続ける（Item 89 の 3.4.2）。Back の板は、寝室の奥の壁の外側の面の少し奥で、壁の範囲の外（上と左右）だけを覆う
        // 3 枚（Back、BackLeft、BackRight）にする。壁の範囲の内側は覆わない（窓の外に空が映るように）。床の板は、寝室の床の面の少し下に置き、
        // 寝室の中では床に隠れ、外では床と同じ高さで続く。板の材質は、寝室の壁と床のコピー。
        static readonly string[] BackFaces = { "Back", "BackLeft", "BackRight" };

        void ExtendBeyondCabin(Vector3 wall, Vector3 boxMin, Vector3 boxMax)
        {
            var back = transform.Find("Back");
            var floorFace = transform.Find("Floor");
            // 寝室の座標の点 p は、部屋の座標で、wall + 回転 × ((p - アンカー) × cabinScale) になる（回転は Y 軸 180 度で、x と z の符号が反転する）。
            float RoomX(float x) => wall.x - (x - cabinAnchor.x) * cabinScale;
            var (wallLeft, wallRight) = (RoomX(cabinWallMax.x), RoomX(cabinWallMin.x));
            var wallTop = wall.y + (cabinWallMax.y - cabinAnchor.y) * cabinScale;
            var z = wall.z + cabinWallDepth * cabinScale + 0.003f;
            if (cabinWallMaterial != null) back.GetComponent<Renderer>().sharedMaterial = cabinWallMaterial;
            foreach (var name in BackFaces)
            {
                var face = transform.Find(name);
                if (face == null)
                {
                    face = Instantiate(back.gameObject, transform).transform;
                    face.name = name;
                }
            }
            var minX = boxMin.x;
            var maxX = boxMax.x;
            // 上: 壁の上端より上。左右: 壁の上端までの高さ。
            PlaceBand(back, minX, maxX, wallTop, boxMax.y, z);
            PlaceBand(transform.Find("BackLeft"), minX, wallLeft, boxMin.y, wallTop, z);
            PlaceBand(transform.Find("BackRight"), wallRight, maxX, boxMin.y, wallTop, z);
            floorOriginalMaterial = floorFace.GetComponent<Renderer>().sharedMaterial;
            (floorOriginalPosition, floorOriginalScale) = (floorFace.localPosition, floorFace.localScale);
            // 上から見下ろしたとき、奥の壁の上端より向こうに空が映らないよう、床の板を、奥の壁より奥へ、壁の板の高さの分だけ延ばす。
            var depthMin = boxMin.z;
            var depthMax = boxMax.z + (boxMax.y - boxMin.y);
            floorExtendedPosition = new Vector3(floorFace.localPosition.x, boxMin.y - 0.005f, (depthMin + depthMax) / 2f);
            floorExtendedScale = new Vector3(floorFace.localScale.x, depthMax - depthMin, 1f);
            ApplyExtended();
        }

        // 利用者が視点を操作している間（SrdViewSpaceFit.ViewModified）だけ、寝室の外へ壁と床の板を続ける。操作していない自動の構図では、
        // 板を描かず、寝室と窓の外の空だけが映る（板を足す前と同じ見え方）。
        bool extended;
        // 床の板は、操作していない自動の構図でも消さない（寝室の外の床は、元の床の材質と大きさで映っていた）。操作している間だけ、寝室の床のコピーと、延ばした大きさに替える。
        Material floorOriginalMaterial;
        Vector3 floorOriginalPosition, floorOriginalScale, floorExtendedPosition, floorExtendedScale;

        // 床を奥へ延ばすのは、見下ろして、奥の壁の上端より向こうに空が映るとき（lookingDown）だけにする。水平に近い視線で延ばすと、
        // 窓の外に、延ばした床の木目が映る（視点を戻す途中の、窓の外が茶色になる問題）。
        bool lookingDown;

        public void SetExtended(bool value, bool down)
        {
            if (extended == value && lookingDown == down) return;
            (extended, lookingDown) = (value, down);
            ApplyExtended();
        }

        void ApplyExtended()
        {
            if (cabin == null) return;
            // まだ Fit していない部屋（接続前の ELF-MN1 の部屋）は、板が足されていない。Fit のときに、この値が当たる。
            foreach (var name in BackFaces)
            {
                var face = transform.Find(name);
                if (face != null) face.GetComponent<Renderer>().enabled = extended;
            }
            var floorFace = transform.Find("Floor");
            if (floorFace != null && floorOriginalMaterial != null)
            {
                // 延ばした床の板は、窓の外の下に、奥へ向かって映るので、操作していない間は、元の位置と大きさに戻す。
                floorFace.GetComponent<Renderer>().sharedMaterial = extended && cabinFloorMaterial != null ? cabinFloorMaterial : floorOriginalMaterial;
                floorFace.localPosition = extended && lookingDown ? floorExtendedPosition : floorOriginalPosition;
                floorFace.localScale = extended && lookingDown ? floorExtendedScale : floorOriginalScale;
            }
        }

        static void PlaceBand(Transform face, float x0, float x1, float y0, float y1, float z)
        {
            var width = Mathf.Max(0.001f, x1 - x0);
            var height = Mathf.Max(0.001f, y1 - y0);
            face.localPosition = new Vector3((x0 + x1) / 2f, (y0 + y1) / 2f, z);
            face.localRotation = Quaternion.identity;
            face.localScale = new Vector3(width, height, 1f);
        }

        // 寝室の手前の壁の内側の面（部屋の根の座標。壁の面の 1 点）。見る人の位置（端末の画面のカメラ）は、寝室の奥行きより手前にあり、
        // 寝室の手前の壁を外側から映すので、SrdViewSpaceFit がカメラの near をこの点の奥にする。寝室が無いときは HasFrontClip が false。
        public Vector3 FrontClipPoint { get; private set; }
        public bool HasFrontClip { get; private set; }

        Color tint = Color.white;
        readonly System.Collections.Generic.List<Transform> furniture = new();
        Light lamp;
        float lampLevel;

        // 時刻による部屋の環境光の色（TimeOfDayLight）。壁、床、家具に当てる。
        public void SetTint(Color value)
        {
            tint = value;
            ApplyAmbient();
        }

        // 夜のランプの強さ（0〜1）。
        public void SetLamp(float level)
        {
            lampLevel = level;
            if (lamp != null) lamp.intensity = level * lampIntensity;
        }

        void ApplyAmbient()
        {
            var wallAmbient = new SphericalHarmonicsL2();
            wallAmbient.AddAmbientLight(roomAmbient * tint);
            var floorAmbient = FloorAmbient(roomAmbient * tint);
            // 寝室があるときは、寝室の壁（LightFurniture が、床と同じ環境光を当てる）に続く板なので、壁の板も、寝室と同じ環境光にする。
            var backAmbient = cabin != null ? floorAmbient : wallAmbient;
            foreach (var (face, sh) in new[] { ("Back", backAmbient), ("BackLeft", backAmbient), ("BackRight", backAmbient), ("Floor", floorAmbient) })
            {
                var block = new MaterialPropertyBlock();
                block.CopySHCoefficientArraysFrom(new[] { sh });
                var renderer = transform.Find(face)?.GetComponent<Renderer>();
                if (renderer != null) renderer.SetPropertyBlock(block);
            }
            foreach (var lit in furniture.ToArray()) LightFurniture(lit);
            if (cabin != null) LightFurniture(cabin);
        }

        // 夜のランプ。寝室のランプ（lampSource）の位置から、橙の点光源で照らす。lampSource が無いときは、アバターが動く範囲の左奥の高い所から、奥の壁と床だけを照らす。
        // 光の当たる層は、スポットと同じ（壁と床と家具。アバターには当てない）。
        void PlaceLamp(Vector3 boxMin, Vector3 boxMax, Vector3 litMin, Vector3 litMax)
        {
            if (lamp == null)
            {
                var holder = new GameObject("Lamp");
                holder.transform.SetParent(transform, false);
                lamp = holder.AddComponent<Light>();
                lamp.type = LightType.Point;
                lamp.color = new Color(1f, 0.68f, 0.38f);
                lamp.shadows = LightShadows.None;
                lamp.cullingMask = transform.Find("Spot").GetComponent<Light>().cullingMask;
            }
            if (lampSource != null)
            {
                lamp.transform.position = lampSource.position + Vector3.up * 0.2f;
                lamp.range = 2.2f;
            }
            else
            {
                lamp.transform.localPosition = new Vector3(Mathf.Lerp(litMin.x, litMax.x, 0.15f), Mathf.Lerp(litMin.y, litMax.y, 0.65f), boxMax.z - 0.25f * (boxMax.z - boxMin.z));
                lamp.range = Vector3.Distance(lamp.transform.localPosition, new Vector3(litMax.x, litMin.y, boxMax.z)) * 1.2f;
            }
            lamp.intensity = lampLevel * lampIntensity;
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
        public void LightFurniture(Transform lit)
        {
            if (!furniture.Contains(lit)) furniture.Add(lit);
            var block = new MaterialPropertyBlock();
            block.CopySHCoefficientArraysFrom(new[] { FloorAmbient(roomAmbient * tint) });
            foreach (var renderer in lit.GetComponentsInChildren<Renderer>(true)) renderer.SetPropertyBlock(block);
        }

        static void Place(Transform face, Vector3 position, Quaternion rotation, Vector2 size, Vector2 tiling, bool tiled)
        {
            face.localPosition = position;
            face.localRotation = rotation;
            face.localScale = new Vector3(size.x, size.y, 1f);
            // 面ごとに並べる数が違うので、面ごとのマテリアル（Renderer.material）にする。
            if (tiled) face.GetComponent<Renderer>().material.mainTextureScale = tiling;
        }
    }
}
