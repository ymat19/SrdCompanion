// アバターを部屋の椅子に座らせる。脚の曲げ伸ばしは MotionDirector（脚だけの Humanoid の層）、体の上下前後はここ（ルートの位置）。
// Animator.MatchTarget と同じ考え方で、毎フレーム、Animator と MotionDirector が書いた腰（Hips）の実際の位置を測り、腰が目標に来るようにルートを置く。
// Humanoid の体の位置は重心なので、脚を前に出すと腰はルートに対して下がり後ろへずれる。それも毎フレーム測り直すので、ずれは積み重ならない。
// 起動して少し立ってから座る。座り終わるまで身振りは止め、座り終えたら端末の画面のカメラを合わせ直す。
using System;
using SrdCompanion.Motion;
using UnityEngine;

namespace SrdCompanion
{
    // MotionDirector（10000）が身振りや視線を重ねた後、Vrm10Instance（11000）が骨を反映する前に動かす。
    // 身振りが腰を動かしても、その後で腰を座面に合わせ直すので浮いたり沈んだりしない
    [DefaultExecutionOrder(10500)]
    public class Seating : MonoBehaviour
    {
        // 起動してから座り始めるまで（立った姿を一度見せる）
        const float SitDelaySeconds = 1f;

        Transform _origin, _hips;
        Vector3 _stand, _seatHips; // 表示空間の座標。立つときのルート、座ったときの腰
        Vector3 _standHipsOffset;  // 立っているときの腰（ルートからの差、ワールド）
        Action _seated;
        MotionDirector _director;
        float _sitAt;
        bool _standOnly, _reported;

        /// <summary>
        /// origin: 表示空間。stand: 立つときのルートの位置、seatHips: 座ったときの腰の位置（どちらも origin の座標）。
        /// seated: 座り終えたとき（カメラの合わせ直し）
        /// </summary>
        public void Init(Transform origin, Transform hips, Vector3 stand, Vector3 seatHips, Action seated)
        {
            _origin = origin;
            _hips = hips;
            _stand = stand;
            _seatHips = seatHips;
            _seated = seated;
            _sitAt = Time.time + SitDelaySeconds;
            transform.position = origin.TransformPoint(stand);
            _standHipsOffset = hips.position - transform.position;
        }

        void LateUpdate()
        {
            if (_origin == null || _standOnly) return;
            if (_director == null)
            {
                _director = FindFirstObjectByType<MotionDirector>();
                if (_director == null) return;
                if (!_director.CanSit) { _standOnly = true; return; } // 座りのクリップが無い: 立ったまま
                _director.HoldGestures = true;
            }
            if (_sitAt > 0 && Time.time >= _sitAt)
            {
                _sitAt = 0;
                _director.SetSeated(true);
            }
            float t = _director.SitAmount;
            // 腰の目標: 立った腰の位置から座面の上へ
            var standHips = _origin.TransformPoint(_stand) + _standHipsOffset;
            var target = Vector3.Lerp(standHips, _origin.TransformPoint(_seatHips), t);
            // 今のフレームで Animator が書いた腰の、ルートからの差を測ってルートを置く（前のフレームのずれは持ち越さない）
            transform.position = target - (_hips.position - transform.position);
            // 座った後も毎フレーム腰を座面に合わせ続ける（アイドルの重心の揺れで腰が座面から浮いたり沈んだりしない）
            if (t >= 1f && _sitAt == 0 && !_reported)
            {
                _reported = true;
                _director.HoldGestures = false;
                _seated?.Invoke();
            }
        }
    }
}
