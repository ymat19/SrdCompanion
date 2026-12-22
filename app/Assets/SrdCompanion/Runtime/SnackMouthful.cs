using System;
using UnityEngine;

namespace SrdCompanion
{
    // かじり取った塊を、唇が閉じて隠れるまで、口の中に残す。付属のクリップのように、かじった瞬間に消すと、開いた口が空に見えるため（Item 88）。
    // AvatarHeadPitch と GroundingAfterIk が頭を動かしたあとに、頭に付けた位置を当てる。
    [DefaultExecutionOrder(26000)]
    public sealed class SnackMouthful : MonoBehaviour
    {
        // 口の奥へ送る距離（m）。閉じる唇と、かじり口が重ならない長さ。
        const float Swallow = 0.018f;
        const string OpenShape = "あ";

        Transform head;
        SkinnedMeshRenderer face;
        int openIndex;
        Transform piece;
        Vector3 restPosition;
        Quaternion restRotation;
        Vector3 position;
        Quaternion rotation;
        float opened;
        Action swallowed;

        public void Setup(Transform head, SkinnedMeshRenderer face)
        {
            (this.head, this.face) = (head, face);
            openIndex = face.sharedMesh.GetBlendShapeIndex(OpenShape);
        }

        public void Take(Transform piece, Action swallowed)
        {
            Release();
            (this.piece, this.swallowed, opened) = (piece, swallowed, 0f);
            (restPosition, restRotation) = (piece.localPosition, piece.localRotation);
        }

        // 塊をお菓子に戻し、待っている処理（かじった形への切り替え）を行う。
        public void Release()
        {
            if (piece == null) return;
            piece.SetLocalPositionAndRotation(restPosition, restRotation);
            piece = null;
            swallowed();
        }

        void LateUpdate()
        {
            if (piece == null) return;
            var weight = face.GetBlendShapeWeight(openIndex);
            if (opened == 0f)
            {
                position = head.InverseTransformPoint(piece.position);
                rotation = Quaternion.Inverse(head.rotation) * piece.rotation;
                opened = Mathf.Max(weight, 1f);
            }
            if (weight < 2f || !piece.gameObject.activeInHierarchy)
            {
                Release();
                return;
            }
            var closed = 1f - Mathf.Clamp01(weight / opened);
            piece.SetPositionAndRotation(head.TransformPoint(position + Vector3.back * (Swallow * closed)), head.rotation * rotation);
        }
    }
}
