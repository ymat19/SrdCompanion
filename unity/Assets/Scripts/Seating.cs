// アバターを部屋の椅子に座らせる。脚の曲げ伸ばしは MotionDirector（脚だけの Humanoid の層）、体の上下前後はここ（ルートの位置）。
// Animator.MatchTarget と同じ考え方で、腰の位置が座面に合うようにルートを動かす。起動して少し立ってから座る。
using SrdCompanion.Motion;
using UnityEngine;

namespace SrdCompanion
{
    // MotionDirector（10000）がこのフレームのポーズを書く前にルートを動かす
    [DefaultExecutionOrder(9000)]
    public class Seating : MonoBehaviour
    {
        // 起動してから座り始めるまで（立った姿を一度見せる）
        const float SitDelaySeconds = 1f;

        Transform _origin;
        Vector3 _stand, _seat; // 表示空間の座標
        MotionDirector _director;
        float _sitAt;

        /// <summary>origin: 表示空間。stand: 立つ位置、seat: 座ったときのルートの位置（どちらも origin の座標）</summary>
        public void Init(Transform origin, Vector3 stand, Vector3 seat)
        {
            _origin = origin;
            _stand = stand;
            _seat = seat;
            _sitAt = Time.time + SitDelaySeconds;
            transform.position = origin.TransformPoint(stand);
        }

        void LateUpdate()
        {
            if (_origin == null) return;
            if (_director == null) _director = FindFirstObjectByType<MotionDirector>();
            if (_director == null) return;
            if (_sitAt > 0 && Time.time >= _sitAt)
            {
                _sitAt = 0;
                _director.SetSeated(true);
            }
            transform.position = _origin.TransformPoint(Vector3.Lerp(_stand, _seat, _director.SitAmount));
        }
    }
}
