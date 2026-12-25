using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // レベルが上がると部屋に出る小物。GameObject の名前の「_」のあとが、WorkLevel.Unlocks の Id である。
    public sealed class WorkUnlocks : MonoBehaviour
    {
        [SerializeField] WorkLog work;
        [SerializeField] Transform[] items;

        void Start()
        {
            work.Changed += Apply;
            Apply();
        }

        void OnDestroy()
        {
            if (work != null) work.Changed -= Apply;
        }

        void Apply()
        {
            var level = work.Level;
            foreach (var item in items) item.gameObject.SetActive(WorkLevel.Find(item.name.Split('_').Last()).Level <= level);
        }
    }
}
