// アバターの背景の部屋（パステルの壁紙の床と壁、椅子1脚）。部品はビルド時に BuildIOS.EnsureRoom が作る。
// 起動時に CompanionApp が表示空間（ELF-MN1 の箱）に合わせて置く。Sony のシーン設計ガイドどおり、床を箱の底、
// 奥の壁を箱の奥、左右の壁を箱の側面にそろえる。端末の画面ではカメラがアバター越しに奥の壁を写す。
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

        [Tooltip("椅子のモデルの1単位が何 m か（アバターと同じ実寸にそろえる）")]
        public float chairMetersPerUnit = 1f;

        [Tooltip("アバターと椅子の間（m）")]
        [Range(0f, 0.3f)] public float gap = 0.05f;

        // 壁を箱の面から少し内側に置く（Sony プラグインの表示空間の端での切り取りにかからないように）
        const float Inset = 0.01f;

        /// <summary>
        /// 部屋を表示空間（origin の座標で、幅 width・高さ height・奥行き depth、底面の手前の辺の中央が原点）に合わせ、
        /// アバターと椅子を横に並べて置く。アバターの前後の位置（avatarZ、表示空間の座標）は CompanionApp が決め、ここでは横の位置だけ決める
        /// </summary>
        public void Fit(Transform origin, float width, float height, float depth, Transform avatar, float avatarZ, float avatarWidth)
        {
            float scale = origin.lossyScale.y;
            // 部屋はどの親にも付けない（Sony は接続に失敗すると SRD マネージャーの GameObject を無効にするので、子にすると画面表示で消える）
            transform.SetPositionAndRotation(origin.position, origin.rotation);
            transform.localScale = Vector3.one * scale;
            if (shell != null)
            {
                shell.localPosition = new Vector3(0, 0, 0);
                shell.localRotation = Quaternion.identity;
                shell.localScale = new Vector3(width * (1 - 2 * Inset), height, depth * (1 - Inset));
            }

            // ここから先は表示空間の座標（m を scale で割ったもの）。アバターも椅子も実寸（m）のまま、部屋ごと箱に収める
            float bodyW = avatarWidth / scale;
            float chairScale = chairMetersPerUnit / scale;
            float chairW = chairSize.x * chairScale;
            float space = gap / scale;
            float inner = width * (1 - 2 * Inset);

            // アバターと椅子の組を幅の中央に置く。入らなければ椅子を右の壁に寄せ、アバターは残りの中央に置く
            float total = bodyW + space + chairW;
            float avatarX, chairX;
            if (total <= inner)
            {
                avatarX = -total / 2 + bodyW / 2;
                chairX = avatarX + bodyW / 2 + space + chairW / 2;
            }
            else
            {
                chairX = inner / 2 - chairW / 2;
                avatarX = Mathf.Max(-inner / 2 + bodyW / 2, (-inner / 2 + chairX - chairW / 2) / 2);
            }

            avatar.position = origin.TransformPoint(new Vector3(avatarX, 0, avatarZ));
            if (chair != null)
            {
                chair.localScale = Vector3.one * chairScale;
                // 椅子はアバターの真横。奥の壁にはめり込ませない
                float chairZ = Mathf.Min(avatarZ, depth * (1 - Inset) - chairSize.z * chairScale / 2);
                chair.localPosition = new Vector3(chairX, 0, chairZ);
                chair.localRotation = Quaternion.identity;
            }
        }
    }
}
