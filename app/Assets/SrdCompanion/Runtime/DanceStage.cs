using UnityEngine;

namespace SrdCompanion
{
    // 踊る間だけ、部屋をライブの舞台にする。部屋の光は TimeOfDayLight が落とし、ここでは、後ろの LED パネルの壁、上からの光の筋、
    // 床の光の円、紙吹雪を出す。紙吹雪は、モーションと同じ unitychan-crs のステージの物（素材リポジトリの dance/）。ステージの全部を
    // 使わないのは、ELF-MN1 の箱（高さ 2 m 弱）に収まる大きさではないためである。
    public sealed class DanceStage : MonoBehaviour
    {
        const float FadeSeconds = 1.2f;
        // 光の筋を振る角度（度）と、1 往復の秒。
        const float SwayDegrees = 9f;
        const float SwaySeconds = 6f;
        // 見る人の目が、構図の中心からこの長さより前に無ければ、壁を消す。長さは、傾ける操作を戻した目の位置（SrdViewSpaceFit.LevelEyes）で、ELF-MN1 の
        // 実寸の m で数える。世界の寸法の固定値で決めると、ズームインか見下ろす操作で、正面から見ても長さが足りず、消した壁が戻らなかった。
        // 目と壁の面の距離で決めないのは、回した視点が踊る顔を追って前後に最大 0.75 m 動き、面の近くで止めたときに、壁が点いたり消えたりするためである。
        const float WallHideReach = 0.008f;
        // 消した壁は、この長さより前へ戻るまで出さない。同じ長さで出すと、境の角度で視点を止めたときに、頭の小さい揺れで壁が点滅する。
        // WallHideReach との差は、頭が左右に 20 mm ずつ揺れたときの目の動き（40 mm）より大きくする。
        const float WallShowReach = 0.0625f;
        // 近い方の目が、壁の面からこの長さ（世界の m）より近づいたら、近づいた割合で壁を薄くし、面に着くときに消し終える。高い位置から覗き込んで
        // 大きく見下ろすと、正面を向いたまま、目が頭の上を越えて壁の裏へ回ることがある。
        const float WallNearFade = 0.3f;
        const float WallFadeSeconds = 0.4f;
        // 踊る間に、舞台と寝室を下げる長さ（m）。アバターは、寝室の床とラグに足の裏が沈む高さに立つ。舞台の床はラグより上に置くので、下げないと、
        // 足の裏から約 1 cm が隠れる。アバターを上げないのは、画面の中の位置が変わるためである。
        const float GroundSink = 0.017f;
        // 引いた構図で、光の帯、光の筋、紙吹雪を上へ広げる倍率。
        public const float WideHeight = 1.35f;
        static readonly int ColorId = Shader.PropertyToID("_Color");
        static readonly int KeptId = Shader.PropertyToID("_StageKept"), CoveredId = Shader.PropertyToID("_StageCovered"), ShadowKeptId = Shader.PropertyToID("_ShadowKept");

        [SerializeField] AvatarDance dance;
        [SerializeField] SrdViewSpaceFit fit;
        [SerializeField] TimeOfDayLight daylight;
        [SerializeField] RoomChange roomChange;
        [SerializeField] GameObject parts;
        [SerializeField] Transform[] beams;
        [SerializeField] Renderer[] glows;
        [SerializeField] RoomFaces[] rooms;
        [SerializeField] MeshFilter wall;
        // 壁のメッシュ。いまの大きさの構図の分と、引いた構図の分。大きさは同じで、光の帯の高さが違う。
        [SerializeField] Mesh wallMesh;
        [SerializeField] Mesh wideWallMesh;
        [SerializeField] ParticleSystem confetti;
        // 舞台を出す間だけ描かない、部屋の物。
        [SerializeField] Renderer[] covered;
        // covered と同じ形で、舞台が現れる間と消える間だけ、家具のデプスを戻す Renderer（StageCover.shader）と、床のデプスを書き直す Renderer。
        [SerializeField] Renderer[] covers;

        Transform avatar;
        Renderer wallRenderer;
        Quaternion[] beamRotations;
        Color[] glowColors;
        float confettiHeight, beamHeight;
        bool wide;
        MaterialPropertyBlock block;
        float level;
        float wallLevel = 1f;
        // 前のフレームの、壁の面から、近い方の目までの長さ（m）。
        float wallDistance = 1f;
        bool wallShown = true;
        bool on;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject value)
        {
            avatar = value.transform;
            wallRenderer = wall.GetComponent<Renderer>();
            beamRotations = System.Array.ConvertAll(beams, b => b.localRotation);
            glowColors = System.Array.ConvertAll(glows, g => g.sharedMaterial.GetColor(ColorId));
            block = new MaterialPropertyBlock();
            (beamHeight, confettiHeight) = (beams[0].localPosition.y, confetti.transform.localPosition.y);
        }

        void Resize(bool toWide)
        {
            wide = toWide;
            var height = wide ? WideHeight : 1f;
            wall.sharedMesh = wide ? wideWallMesh : wallMesh;
            foreach (var beam in beams)
            {
                beam.localScale = new Vector3(1f, height, 1f);
                beam.localPosition = new Vector3(beam.localPosition.x, beamHeight * height, beam.localPosition.z);
            }
            var at = confetti.transform.localPosition;
            confetti.transform.localPosition = new Vector3(at.x, confettiHeight * height, at.z);
        }

        // 半透明の面は、範囲の中心が目から遠い順に描かれる。筋のメッシュの範囲のままだと、筋の揺れ、左右の目の位置、回した角度によって、
        // 壁が筋を後から覆い、筋が消える。筋の範囲を、壁の範囲の真正面に置くと、壁より前にあるどの目からも、筋の方が近くなる。
        // sortingOrder で順を決めないのは、アバターの半透明の部分のうち、深度を書かない眼鏡のレンズとエモートの記号まで、筋が覆うためである。
        void SortBeams()
        {
            var bounds = wallRenderer.bounds;
            var front = wall.transform.forward;
            foreach (var beam in beams)
                beam.GetComponent<Renderer>().bounds = new Bounds(bounds.center + front * Vector3.Dot(beam.position - wall.transform.position, front), bounds.size);
        }

        CabinFade[] coveredFades, coverFades;
        // 舞台が消えたあとも、家具の画素を間引いているか。
        bool settling;

        // 家具は、舞台が覆い切るまで、元の材質のまま描き、舞台を上から重ねる。横か後ろから見て壁を消している間は、覆う物が無いので、画素を間引いて薄くする。
        // 壁の濃さに応じて 2 つを混ぜるのは、途中で視点を回したときに、家具の明るさが急に変わらないようにするためである。
        // 舞台が覆い切ったら描かない。enabled は、部屋の側が切り替えることがあるので使わない。
        void CoverFurniture()
        {
            coveredFades ??= System.Array.ConvertAll(covered, FadeOf);
            coverFades ??= System.Array.ConvertAll(covers, r => FadeOf(r.transform.parent));
            // 壁が薄い間は、舞台を重ねた家具も、壁越しと、床と部屋の壁の隙間で見える。level が 1 になって描くのを止めるときに残っていると、急に消えるので、
            // その前に、描く画素を 0 にする。
            var kept = wallLevel >= 1f ? 1f : (1f - level) / (1f - level * wallLevel);
            var coveredRate = kept - (1f - wallLevel) * (1f - level);
            settling = false;
            for (var i = 0; i < covered.Length; i++)
            {
                var (renderer, fade) = (covered[i], coveredFades[i]);
                renderer.forceRenderingOff = level >= 1f;
                if (fade == null)
                {
                    // CabinFade が無いのは、ランプの光のにじみと、椅子の下の影。StageCover（-2）が家具のデプスを戻したあとに描くと、家具の手前に重なって、家具の色が変わる。
                    renderer.sortingOrder = level > 0f && level < 1f ? -3 : 0;
                    SetKept(renderer, kept, 0f);
                    continue;
                }
                fade.SetStageLevel(level, fit.OrbitDirection, fit.OrbitFraming, roomChange.InBedroom);
                settling |= fade.Settling;
                // 半透明に替えた家具は、CabinFade が薄くする。
                SetKept(renderer, fade.Translucent ? fade.Kept : kept * fade.Kept, 0f, fade.Kept);
            }
            for (var i = 0; i < covers.Length; i++)
            {
                var (renderer, fade) = (covers[i], coverFades[i]);
                SetKept(renderer, kept, coveredRate * (fade == null ? 1f : fade.Kept));
                // 半透明に替えた家具では使わない。家具越しに映るアバターのデプスまで戻し、舞台の床がアバターに重なるためである。
                renderer.enabled = level > 0f && level < 1f && (fade == null || !fade.Translucent);
            }
        }

        static CabinFade FadeOf(Component owner) => owner.TryGetComponent<CabinFade>(out var fade) ? fade : null;

        void SetKept(Renderer renderer, float kept, float coveredRate, float shadowKept = 1f)
        {
            renderer.GetPropertyBlock(block);
            block.SetFloat(KeptId, kept);
            block.SetFloat(CoveredId, coveredRate);
            block.SetFloat(ShadowKeptId, shadowKept);
            renderer.SetPropertyBlock(block);
        }

        void LateUpdate()
        {
            if (avatar == null) return;
            var next = dance.Moving && dance.Active;
            if (next != on)
            {
                on = next;
                daylight.SetStage(on);
                if (on)
                {
                    transform.SetPositionAndRotation(avatar.position, avatar.rotation);
                    // 前の踊りを横か後ろから見終えると、壁は消えたままで終わる。
                    if (!parts.activeSelf) wallLevel = 1f;
                    parts.SetActive(true);
                    wallShown = true;
                    SortBeams();
                }
            }
            if (!parts.activeSelf) return;
            if (on && dance.Wide != wide) Resize(dance.Wide);
            level = Mathf.MoveTowards(level, on ? 1f : 0f, Time.deltaTime / FadeSeconds);
            // 踊り終えてすぐにキッチンへ移ると、消える途中の光と、落ちる途中の紙吹雪が、キッチンに出る。
            if (!roomChange.InBedroom)
            {
                level = 0f;
                confetti.Clear();
            }
            parts.transform.localPosition = Vector3.down * (GroundSink * level);
            foreach (var room in rooms) (room.Sink, room.StageLevel) = (GroundSink * level, level);
            // 後ろへ回した視点では、壁がアバターを隠す。
            // 左右の目のうち、壁に近い方で決める。ELF-MN1 用の画面では世界の寸法で左右に約 0.8 m 離れていて、真横からは、片方の目が先に壁の裏へ回る。
            var front = wall.transform.forward;
            var (levelLeft, levelRight) = fit.LevelEyes;
            wallShown = Mathf.Min(Vector3.Dot(levelLeft, front), Vector3.Dot(levelRight, front)) > (wallShown ? WallHideReach : WallShowReach);
            var (left, right) = fit.Eyes;
            var distance = Mathf.Min(Vector3.Dot(left - wall.transform.position, front), Vector3.Dot(right - wall.transform.position, front));
            var faded = Mathf.MoveTowards(wallLevel, wallShown ? 1f : 0f, Time.deltaTime / WallFadeSeconds);
            // 時間だけで薄くすると、速く回したときに、消え終わる前に目が壁の裏へ回り、残った壁がアバターに重なる。面までの距離が縮んだ割合でも
            // 薄くし、面に着くときに消し終える。裏へ回ったときに一度に消すと、画面の端に残っていた壁が急に消える。
            wallLevel = wallShown ? Mathf.Min(faded, Mathf.Clamp01(distance / WallNearFade)) : Mathf.Min(faded, wallLevel * Mathf.Clamp01(distance / wallDistance));
            wallDistance = Mathf.Max(distance, 0.001f);
            wallRenderer.forceRenderingOff = wallLevel <= 0f;
            CoverFurniture();
            var emission = confetti.emission;
            emission.enabled = on && dance.Celebrating;
            for (var i = 0; i < glows.Length; i++)
            {
                var color = glowColors[i];
                // glows の先頭は光の筋。壁の前に立つので、後ろから見ると、カメラとアバターの間に入って、アバターに重なる。壁と一緒に消す。
                color.a *= i < beams.Length || glows[i] == wallRenderer ? level * wallLevel : level;
                glows[i].GetPropertyBlock(block);
                block.SetColor(ColorId, color);
                glows[i].SetPropertyBlock(block);
            }
            var phase = Time.time / SwaySeconds * 2f * Mathf.PI;
            for (var i = 0; i < beams.Length; i++)
                beams[i].localRotation = Quaternion.AngleAxis(Mathf.Sin(phase + i * 1.3f) * SwayDegrees, Vector3.forward) * beamRotations[i];
            if (!on && level <= 0f && confetti.particleCount == 0 && !settling) parts.SetActive(false);
        }
    }
}
