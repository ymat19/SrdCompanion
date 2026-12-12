// アバターが椅子に座ったり立ったりする。脚の曲げ伸ばしは MotionDirector（脚だけの Humanoid の層）、体の上下前後はここ（ルートの位置）。
// 立っているときはルートを床の立ち位置に固定する（アイドルの腰の揺れはそのまま。足は床に付いたまま）。
// 座っているときは Animator.MatchTarget と同じ考え方で、毎フレーム、Animator と MotionDirector が書いた腰（Hips）の実際の位置を測り、腰が座面の目標に来るようにルートを置く。
// Humanoid の体の位置は重心なので、脚を前に出すと腰はルートに対して下がり後ろへずれる。それも毎フレーム測り直すので、ずれは積み重ならない。
// 立つ・座るの途中は、この2つのルートの位置を補間する。
//
// いつ座る・立つか（会話の状態から）:
// - 話しかけられた（Listening）・返事をしている（Thinking / Speaking）: 立つ
// - 会話が終わって IdleBeforeSit 秒たった: 座る
// - 会話していない間: 座ったまま、ときどき（RestMin〜RestMax 秒おき）立ち上がって少し（StandMin〜StandMax 秒）立ち、また座る
// 立ち上がりは座る動作の逆（脚の層の重みと腰の目標を戻す）。立つ・座るの途中は身振りを止め、終わったら端末の画面のカメラを合わせ直す。
// 立っている間は表示空間の前の面が近いので、そこに収まらない身振り（ビルド時に測った前への出方）は MotionDirector が再生しない。
using System;
using SrdCompanion.Motion;
using UnityEngine;
using Random = UnityEngine.Random;

namespace SrdCompanion
{
    // MotionDirector（10000）が身振りや視線を重ねた後、Vrm10Instance（11000）が骨を反映する前に動かす。
    // 身振りが腰を動かしても、その後で腰を目標に合わせ直すので浮いたり沈んだりしない
    [DefaultExecutionOrder(10500)]
    public class Seating : MonoBehaviour
    {
        const float IdleBeforeSit = 20f;
        const float RestMin = 40f, RestMax = 150f;
        const float StandMin = 6f, StandMax = 15f;

        Transform _origin, _hips;
        Vector3 _standRoot, _seatHips; // 表示空間の座標。立ったときのルート（床）、座ったときの腰
        float _standLimit, _seatLimit; // 立って・座っているときに身振りが腰から前へ出てよい距離（m）
        Action<bool> _settled; // 引数: 最初の通知（起動直後の構図。カメラはなめらかに寄せず即座に置く）
        MotionDirector _director;
        bool _standOnly, _wantSeated = true;
        float _idleSince, _nextStand, _sitAgainAt;
        float _lastSettled = -1f;

        /// <summary>
        /// origin: 表示空間。standRoot: 立ったときのルート（床の上）、seatHips: 座ったときの腰（どちらも origin の座標）。
        /// standLimit / seatLimit: そのとき身振りが腰から前へ出てよい距離（m）。settled: 立ち終えた・座り終えたとき（カメラの合わせ直し）
        /// </summary>
        public void Init(Transform origin, Transform hips, Vector3 standRoot, Vector3 seatHips, float standLimit, float seatLimit, Action<bool> settled)
        {
            _origin = origin;
            _hips = hips;
            _standRoot = standRoot;
            _seatHips = seatHips;
            _standLimit = standLimit;
            _seatLimit = seatLimit;
            _settled = settled;
            _idleSince = Time.time;
            _nextStand = Time.time + Random.Range(RestMin, RestMax);
            // 座った位置から始める（座りのクリップが無ければ、最初のフレームで立つ位置に移る）
            transform.position += origin.TransformPoint(seatHips) - hips.position;
        }

        void LateUpdate()
        {
            if (_origin == null) return;
            if (_director == null)
            {
                _director = FindFirstObjectByType<MotionDirector>();
                if (_director == null) return;
                if (!_director.CanSit) _standOnly = true; // 座りのクリップが無い: 立ったまま
                _director.SetSeated(!_standOnly, immediate: true);
            }
            if (!_standOnly) Decide();

            float t = _standOnly ? 0f : _director.SitAmount;
            bool moving = t > 0f && t < 1f;
            _director.HoldGestures = moving;
            _director.GestureReachLimit = t >= 1f ? _seatLimit : _standLimit;
            // 座ったときのルート: 今のフレームで書かれた腰の、ルートからの差を測って、腰が座面の目標に来る位置（前のフレームのずれは持ち越さない）
            var seatRoot = _origin.TransformPoint(_seatHips) - (_hips.position - transform.position);
            transform.position = Vector3.Lerp(_origin.TransformPoint(_standRoot), seatRoot, t);

            float settled = moving ? -1f : t;
            if (settled >= 0f && settled != _lastSettled)
            {
                bool first = _lastSettled < 0f;
                _lastSettled = settled;
                _settled?.Invoke(first);
            }
        }

        void Decide()
        {
            float now = Time.time;
            bool talking = _director.State != MotionState.Idle;
            if (talking)
            {
                _idleSince = now;
                _sitAgainAt = 0f;
                SetSeated(false);
                return;
            }
            if (_sitAgainAt > 0f)
            {
                // ときどき立ち上がった後: 少し立ってから座る
                if (now >= _sitAgainAt)
                {
                    _sitAgainAt = 0f;
                    SetSeated(true);
                }
                return;
            }
            if (!_wantSeated)
            {
                if (now - _idleSince >= IdleBeforeSit) SetSeated(true);
                return;
            }
            if (now >= _nextStand && _director.SitAmount >= 1f)
            {
                SetSeated(false);
                _sitAgainAt = now + Random.Range(StandMin, StandMax);
            }
        }

        void SetSeated(bool seated)
        {
            if (seated == _wantSeated) return;
            _wantSeated = seated;
            _director.SetSeated(seated);
            if (seated) _nextStand = Time.time + Random.Range(RestMin, RestMax);
        }
    }
}
