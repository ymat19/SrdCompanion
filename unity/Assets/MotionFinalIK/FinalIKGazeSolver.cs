// Final IK（Asset Store、再配布不可）の IKSolverLookAt で首と背骨を回す。
// Final IK は CI が非公開リポジトリから Assets/Plugins/RootMotion に入れたときだけあり、
// そのときビルド前処理が SRDC_FINALIK を定義する（Editor/MotionAssetsBuildStep.cs）。
// Final IK は Assembly-CSharp-firstpass に入るので、このファイルは asmdef の外（Assembly-CSharp）に置く。
#if SRDC_FINALIK
using RootMotion.FinalIK;
using SrdCompanion.Motion;
using UnityEngine;

namespace SrdCompanion.MotionFinalIK
{
    public sealed class FinalIKGazeSolver : IGazeSolver
    {
        IKSolverLookAt _solver;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Register() => GazeSolvers.Factory = () => new FinalIKGazeSolver();

        public void Initiate(Transform root, Transform[] spine, Transform head)
        {
            _solver = new IKSolverLookAt();
            if (!_solver.SetChain(spine, head, new Transform[0], root))
                throw new System.InvalidOperationException("IKSolverLookAt.SetChain failed");
            // 実ボーンの正面の軸は、T ポーズ（Attach 直後の姿勢）でモデルの正面を向いていた軸（LookAtIK の初期化と同じ）
            foreach (var b in _solver.spine) b.axis = Quaternion.Inverse(b.transform.rotation) * root.forward;
            _solver.head.axis = Quaternion.Inverse(_solver.head.transform.rotation) * root.forward;
            _solver.clampSmoothing = 2;
        }

        public void Solve(Vector3 target, float weight, float bodyWeight)
        {
            if (_solver == null || weight <= 0f) return;
            _solver.IKPosition = target;
            _solver.SetLookAtWeight(weight, bodyWeight, 1f, 0f, 0.5f, 0.6f, 0.3f);
            _solver.Update();
        }
    }
}
#endif
