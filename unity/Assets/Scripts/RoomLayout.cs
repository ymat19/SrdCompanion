// アバターの背景の部屋（パステルの壁紙の床と壁、椅子1脚）。部品はビルド時に BuildIOS.EnsureRoom が作る。
// 起動時に CompanionApp が表示空間（ELF-MN1 の箱）に合わせて置く。Sony のシーン設計ガイドどおり、床を箱の底、
// 奥の壁を箱の奥、左右の壁を箱の側面にそろえる。椅子は実寸のまま、背もたれを奥の壁に付けて置く。左右の位置は CompanionApp が決める
// （座りのクリップが無い今は、アバターと椅子を横に並べて、その組を中央に置く）。
using UnityEngine;

namespace SrdCompanion
{
    public class RoomLayout : MonoBehaviour
    {
        [Tooltip("床と壁。単位箱（x -0.5〜0.5、y 0〜1、z 0〜1。z が奥）で作ってあり、箱の寸法に引き伸ばす")]
        public Transform shell;

        [Tooltip("椅子。原点が足元の中心、+z が背もたれの側")]
        public Transform chair;

        [Tooltip("椅子のモデルの大きさ（モデルの単位）。幅・高さ・奥行き")]
        public Vector3 chairSize = Vector3.one;

        [Tooltip("椅子の座面の高さ（モデルの単位）")]
        public float seatHeight = 0.5f;

        [Tooltip("椅子のモデルの1単位が何 m か（アバターと同じ実寸にそろえる）")]
        public float chairMetersPerUnit = 1f;

        // 壁を箱の面から少し内側に置く（Sony プラグインの表示空間の端での切り取りにかからないように）
        public const float Inset = 0.01f;

        /// <summary>椅子の奥行き（m）。椅子が無ければ 0</summary>
        public float ChairDepthMeters => chair != null ? chairSize.z * chairMetersPerUnit : 0f;
        /// <summary>椅子の幅（m）。椅子が無ければ 0</summary>
        public float ChairWidthMeters => chair != null ? chairSize.x * chairMetersPerUnit : 0f;

        /// <summary>座面の中央（表示空間の座標。y は座面の上）。Fit の後に決まる</summary>
        public Vector3 SeatCenter { get; private set; }
        /// <summary>奥の壁の z（表示空間の座標）</summary>
        public float BackWallZ { get; private set; }
        /// <summary>椅子の前の縁の z（表示空間の座標）</summary>
        public float ChairFrontZ { get; private set; }

        /// <summary>
        /// アバター（半幅 bodyHalf）と椅子（半幅 chairHalf）を間 gap で横に並べ、その組を幅の中央に置いたときの左右の位置。
        /// 組が中央から halfWidth の内側に入らなければ false（位置は 0）。単位は表示空間の座標
        /// </summary>
        public static bool SideBySide(float bodyHalf, float chairHalf, float halfWidth, float gap, out float avatarX, out float chairX)
        {
            float pairHalf = bodyHalf + gap / 2 + chairHalf;
            if (pairHalf > halfWidth)
            {
                avatarX = chairX = 0f;
                return false;
            }
            avatarX = -pairHalf + bodyHalf;
            chairX = pairHalf - chairHalf;
            return true;
        }

        /// <summary>
        /// 部屋を表示空間（origin の座標で、幅 width・高さ height・奥行き depth、底面の手前の辺の中央が原点）に合わせ、
        /// 椅子を左右の位置 chairX（表示空間の座標。0 が幅の中央）に置く
        /// </summary>
        public void Fit(Transform origin, float width, float height, float depth, float chairX = 0f)
        {
            float scale = origin.lossyScale.y;
            // 部屋はどの親にも付けない（Sony は接続に失敗すると SRD マネージャーの GameObject を無効にするので、子にすると画面表示で消える）
            transform.SetPositionAndRotation(origin.position, origin.rotation);
            transform.localScale = Vector3.one * scale;
            if (shell != null)
            {
                shell.localPosition = Vector3.zero;
                shell.localRotation = Quaternion.identity;
                shell.localScale = new Vector3(width * (1 - 2 * Inset), height, depth * (1 - Inset));
            }
            BackWallZ = depth * (1 - Inset);
            if (chair == null) return;

            // ここから先は表示空間の座標（m を scale で割ったもの）。椅子は実寸（m）のまま
            float chairScale = chairMetersPerUnit / scale;
            float chairDepth = chairSize.z * chairScale;
            float chairZ = BackWallZ - chairDepth / 2; // 背もたれを奥の壁に付ける
            chair.localScale = Vector3.one * chairScale;
            chair.localPosition = new Vector3(chairX, 0, chairZ);
            chair.localRotation = Quaternion.identity;
            SeatCenter = new Vector3(chairX, seatHeight * chairScale, chairZ);
            ChairFrontZ = chairZ - chairDepth / 2;
        }
    }
}
