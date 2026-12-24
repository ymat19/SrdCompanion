using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion
{
    // 箱の手前の面より前に出たアバターと持ち物を、左右の目の中点からその面へ投影して、平らに描く。Sony の Spatial Reality Display Design Guide の
    // Scene は、端に物が来ることを避けられないときに "make the parallax disappear gradually as the video approaches the edges of the screen" を勧め、
    // 飛び出しを長く続けると "the viewer's body load will increase" と書いている。面の上では、面の後ろの部分とつながる。
    // Spatial Clipping だけを使わないのは、前に出た部分が消えて、断面が見えるため。プラグインの SRDManager と Cinemachine 3.1 に、
    // 視差だけを無くす設定は無い。
    [RequireComponent(typeof(Camera))]
    public sealed class SrdFrontView : MonoBehaviour
    {
        // 目のカメラは面のすぐ前まで、このカメラは面のすぐ後ろまで描き、計算の誤差で面の上に隙間ができないようにする。面までの距離に対する割合。
        // 目のカメラの方を大きくするのは、長い床の三角形を切る誤差で、パネルの下の辺の床が 1 列欠けたため。
        const float EyeOverlap = 0.0002f;
        const float ViewOverlap = 0.00001f;

        // プラグインの MobileSRDEyeViewRenderer が、目のカメラの描画後の処理を足すイベント。
        const CameraEvent PluginEvent = CameraEvent.AfterImageEffects;

        Camera eye, otherEye, view;
        Plane front;
        HashSet<Renderer> shown;
        Renderer[] scene;
        readonly List<(Renderer renderer, ShadowCastingMode shadow, bool off)> hidden = new();

        public static SrdFrontView Create(Camera eye, Camera otherEye)
        {
            // 目のカメラの名前を含めない。プラグインの SRDCameras は、名前に LeftEyeCamera か RightEyeCamera を含む子を、目のカメラとして使う。
            var created = new GameObject("FrontView").AddComponent<SrdFrontView>();
            created.transform.SetParent(eye.transform.parent, false);
            (created.eye, created.otherEye) = (eye, otherEye);
            created.view = created.GetComponent<Camera>();
            created.view.CopyFrom(eye);
            created.view.enabled = false;
            created.view.clearFlags = CameraClearFlags.Depth;
            created.view.depth = Mathf.Max(eye.depth, otherEye.depth) + 1f;
            return created;
        }

        // shown は、面を越えた物。scene は、シーンの全部の物。
        public void Show(Plane plane, HashSet<Renderer> shown, Renderer[] scene)
        {
            (front, this.shown, this.scene) = (plane, shown, scene);
            var flatten = shown.Count > 0;
            view.targetTexture = eye.targetTexture;
            view.enabled = flatten && eye.isActiveAndEnabled;
            // プラグインが目の射影を決めたあとに切るよう、毎フレーム、最後に登録し直す。プラグインは接続のたびに登録し直す。
            Camera.onPreRender -= ClipEye;
            if (view.enabled) Camera.onPreRender += ClipEye;
            // プラグインの描画後の処理（クロストークの補正など）は、描いた物の全体に 1 回だけ掛けるので、最後に描くカメラへ移す。
            // 目のカメラにあれば、接続し直したプラグインが足した、新しい方である。
            var added = eye.GetCommandBuffers(PluginEvent);
            var moved = view.GetCommandBuffers(PluginEvent);
            var last = flatten ? view : eye;
            var buffers = added.Length > 0 ? added : moved;
            if ((flatten ? added : moved).Length == 0) return;
            eye.RemoveCommandBuffers(PluginEvent);
            view.RemoveCommandBuffers(PluginEvent);
            foreach (var buffer in buffers) last.AddCommandBuffer(PluginEvent, buffer);
        }

        void OnDisable() => Camera.onPreRender -= ClipEye;

        // 面より前の部分を、目のカメラには描かせない。SRDManager.IsSpatialClippingActive を使わないのは、部屋を切る面（RoomFrontMargin）と
        // ずれて、部屋がパネルの下の辺で欠けるため。計算は、プラグインの CalcObliquedNearClipProjectionMatrix と同じ。
        void ClipEye(Camera camera)
        {
            if (camera != eye) return;
            eye.projectionMatrix = Clipped(eye, front);
        }

        public static Matrix4x4 Clipped(Camera eye, Plane front)
        {
            var (n, d) = (front.normal, front.distance);
            var toEye = -front.GetDistanceToPoint(eye.transform.position);
            return eye.CalculateObliqueMatrix(Matrix4x4.Transpose(eye.cameraToWorldMatrix) * new Vector4(n.x, n.y, n.z, d + EyeOverlap * toEye));
        }

        // プラグインは目の位置と射影を、目のカメラを描く直前（onPreRender）に決める。このカメラは両目のあとに描くので、ここで読む。
        void OnPreCull()
        {
            Aim(view, eye, (eye.transform.position + otherEye.transform.position) / 2f, front);
            // 面を越えない物は、描いても映らないので、影だけを残して外す。半透明にした家具は、面の後ろまで少し重ねて描く分が脚に重なるので、
            // 外さないと見える。cullingMask を使わないのは、影も消え、持ち物が家具と同じレイヤーのため。
            hidden.Clear();
            foreach (var renderer in scene)
            {
                if (renderer == null || !renderer.enabled || shown.Contains(renderer) || !renderer.gameObject.activeInHierarchy) continue;
                hidden.Add((renderer, renderer.shadowCastingMode, renderer.forceRenderingOff));
                if (renderer.shadowCastingMode == ShadowCastingMode.Off) renderer.forceRenderingOff = true;
                else renderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            }
        }

        void OnPostRender()
        {
            foreach (var (renderer, shadow, off) in hidden) (renderer.shadowCastingMode, renderer.forceRenderingOff) = (shadow, off);
        }

        public static void Aim(Camera view, Camera eye, Vector3 head, Plane front)
        {
            var toHead = -front.GetDistanceToPoint(head);
            view.transform.SetPositionAndRotation(head, eye.transform.rotation);
            view.nearClipPlane = toHead / 2f;
            view.farClipPlane = toHead * 2f;
            // 点 X から面への投影は、面から前への高さ h(X) で、(toHead * X - h(X) * head) / (toHead - h(X))。
            var (n, d) = (front.normal, front.distance);
            var flatten = Matrix4x4.identity;
            for (var i = 0; i < 3; i++)
            {
                flatten.SetRow(i, new Vector4(head[i] * n.x, head[i] * n.y, head[i] * n.z, head[i] * d) / toHead);
                flatten[i, i] += 1f;
            }
            flatten.SetRow(3, new Vector4(n.x, n.y, n.z, toHead + d) / toHead);
            var clip = eye.projectionMatrix * eye.worldToCameraMatrix * flatten;
            // 投影すると奥行きが 1 つの面になる。前後の順を保つため、奥行きの行だけを、面で far、頭に近いほど near になる式に替える。
            var w = clip.GetRow(3);
            var foot = front.ClosestPointOnPlane(head);
            var center = Vector4.Dot(w, new Vector4(foot.x, foot.y, foot.z, 1f));
            var height = new Vector4(-n.x, -n.y, -n.z, -d + ViewOverlap * toHead);
            clip.SetRow(2, w - center / toHead * height);
            view.projectionMatrix = clip * view.cameraToWorldMatrix;
        }
    }
}
