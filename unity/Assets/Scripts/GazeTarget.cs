// 視線の目標の印。アバターの子に BuildIOS.AddGaze が置き、CompanionApp が見る人の位置へ動かす。
// 頭と体は Final IK の LookAtController / LookAtIK、目は VRM 1.0 の LookAt（Vrm10Instance.LookAtTarget）がこれを見る。
using UnityEngine;

namespace SrdCompanion
{
    public class GazeTarget : MonoBehaviour
    {
    }
}
