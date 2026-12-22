using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using SRD.Core;
using SrdCompanion;
using Unity.AppUI.UI;
using UnityEngine;
using UnityEngine.UIElements;
using ChatdollKit;

public class CheckDriver : MonoBehaviour
{
    const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    string dir = Environment.GetEnvironmentVariable("CHECK_SHOTS") ?? "/tmp/shots";
    CompanionScreen screen; SrdViewSpaceFit fit; AvatarActivity activity; AvatarRoutine routine; AIAvatar aiAvatar; SpeechAnalyzerListener listener; Camera cam; PortraitSRDManager manager;
    object state;

    static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, All).GetValue(o);
    static void SetField(object o, string name, object value) => o.GetType().GetField(name, All).SetValue(o, value);
    static object Call(object o, string name, params object[] args) => o.GetType().GetMethod(name, All).Invoke(o, args);

    IEnumerator Start()
    {
        AudioListener.volume = 0f;
        Directory.CreateDirectory(dir);
        screen = FindFirstObjectByType<CompanionScreen>(); fit = FindFirstObjectByType<SrdViewSpaceFit>(); activity = FindFirstObjectByType<AvatarActivity>();
        routine = FindFirstObjectByType<AvatarRoutine>(); aiAvatar = FindFirstObjectByType<AIAvatar>(); listener = FindFirstObjectByType<SpeechAnalyzerListener>();
        cam = Field<Camera>(screen, "screenCamera"); manager = Field<PortraitSRDManager>(fit, "manager");
        var t0 = Time.realtimeSinceStartup;
        while (!activity.Ready && Time.realtimeSinceStartup - t0 < 240f) yield return null;
        Debug.Log($"[Check] アバター準備 {Time.realtimeSinceStartup - t0:F1} 秒、Screen {Screen.width}x{Screen.height}");
        state = screen.GetType().GetProperty("State", All).GetValue(screen);
        state.GetType().GetMethod("SetDiagnostic").Invoke(state, new object[] { "マイク", "聞いている（確認用）" });
        for (var i = 0; i < 180; i++) yield return null;
        if (Environment.GetEnvironmentVariable("CHECK_STUB") == "1")
        {
            var service = FindFirstObjectByType<ChatdollKit.LLM.AIAvatarKit.AIAvatarKitService>();
            service.BaseUrl = "http://127.0.0.1:18089";
            Debug.Log($"[Check] バックエンドを返答の遅い代役にした");
        }
        var mode = Environment.GetEnvironmentVariable("CHECK_SCENARIO");
        if (mode == "pinch") yield return PinchScenario();
        if (mode == "keep") yield return KeepScenario();
        if (mode == "speak") yield return SpeakScenario();
        if (mode == "zoom") yield return ZoomScenario();
        if (mode == "zoomall") yield return ZoomAllScenario();
        if (mode == "hours") yield return HoursScenario();
        if (mode == "autoall") yield return AutoAllScenario();
        if (mode == "layout") yield return LayoutScenario();
        if (mode == "probe") yield return ProbeScenario();
        if (mode == "proto") yield return ProtoScenario();
        if (mode == "orbit") yield return OrbitScenario();
        if (mode == "orbit2") yield return Orbit2Scenario();
        if (mode == "seq") yield return SeqScenario();
        if (mode == "fade") yield return FadeScenario();
        if (mode == "wall") yield return WallScenario();
        if (mode == "occ") yield return OccScenario();
        if (mode == "dbgroom")
        {
            fit.Zoom = 0.5f; yield return Frames(10);
            var room = fit.Room;
            foreach (var n in new[] { "Back", "BackLeft", "BackRight", "Floor" })
            {
                var t = room.transform.Find(n);
                if (t == null) { Debug.Log($"[Check] dbgroom {n}: なし"); continue; }
                var r = t.GetComponent<Renderer>();
                Debug.Log($"[Check] dbgroom {n}: enabled {r.enabled} active {t.gameObject.activeInHierarchy} layer {LayerMask.LayerToName(t.gameObject.layer)} pos {t.localPosition:F2} scale {t.localScale:F2} rot {t.localEulerAngles:F0} bounds {r.bounds.center:F2} {r.bounds.size:F2} shader {r.sharedMaterial.shader.name} mat {r.sharedMaterial.name} queue {r.sharedMaterial.renderQueue} tex {(r.sharedMaterial.mainTexture != null ? r.sharedMaterial.mainTexture.name : "なし")} color {r.sharedMaterial.color} visible {r.isVisible} off {r.sharedMaterial.mainTextureOffset} sc {r.sharedMaterial.mainTextureScale} shadows {r.shadowCastingMode} cull {(cam.cullingMask & (1 << t.gameObject.layer)) != 0}");
            }
            foreach (var n in new[] { "Back", "BackLeft", "BackRight" })
            {
                var r = room.transform.Find(n).GetComponent<Renderer>();
                r.material = new Material(Shader.Find("Unlit/Color")) { color = n == "Back" ? Color.red : n == "BackLeft" ? Color.green : Color.blue };
            }
            yield return Frames(6);
            yield return Shot("dbg-bands-colored");
            Debug.Log($"[Check] dbgroom cam {cam.transform.position:F2} far {cam.farClipPlane:F1} near {cam.nearClipPlane:F2}");
        }
        if (mode == "connected") yield return ConnectedScenario();
        if (mode == "measure") yield return MeasureScenario();
        if (mode == "ops") yield return OpsScenario();
        if (mode == "follow") yield return FollowScenario();
        Debug.Log("[Check] 終了");
#if UNITY_EDITOR
        UnityEditor.EditorApplication.Exit(0);
#endif
    }

    IEnumerator Frames(int n) { for (var i = 0; i < n; i++) yield return null; }

    // 指を離す位置がアバターの領域の外で、ピンチの Ended が avatarView に届かない状況を、Began だけ送って作る。
    IEnumerator PinchScenario()
    {
        var view = Field<Image>(screen, "avatarView");
        using (var evt = PinchGestureEvent.GetPooled())
        {
            evt.gesture = new Unity.AppUI.Core.PinchGesture(0.1f, Unity.AppUI.Core.GestureRecognizerState.Began);
            evt.target = view;
            view.SendEvent(evt);
        }
        yield return null;
        Debug.Log($"[Check] pinch Began のあと pinching={Field<bool>(screen, "pinching")}、zoom {fit.Zoom:F2}");
        yield return Frames(30);
        Debug.Log($"[Check] pinch Ended が来ないまま 30 フレーム後 pinching={Field<bool>(screen, "pinching")}");
        // 回転とタップが効くか: ドラッグの処理を呼ぶ（Draggable は内部の値を持つので、Orbit の呼び出しの手前の条件だけ確かめる）。
        yield return Tap("head");
        yield return Frames(5);
    }

    string holding;
    IEnumerator Case(string name, string id, bool pomodoro)
    {
        // Sleep のモードにして、AvatarRoutine にそのアクティビティを始めさせる。
        SetField(routine, "current", id);
        SetField(routine, "remaining", 900f);
        if (pomodoro && !routine.PomodoroActive)
        {
            routine.StartPomodoro((25, 5, 4));
            yield return Frames(10);
            SetField(routine, "current", id);
        }
        SetField(aiAvatar, "conversationTimeout", 3f);
        SetField(aiAvatar, "idleTimeout", 3f);
        var running = Field<bool>(routine, "running");
        if (running) Call(routine, "Apply");
        aiAvatar.GetType().GetProperty("Mode").GetSetMethod(true).Invoke(aiAvatar, new object[] { AIAvatar.AvatarMode.Sleep });
        var t0 = Time.realtimeSinceStartup;
        while (!(activity.Is(id) && activity.CurrentPhase == AvatarActivity.Phase.Loop) && Time.realtimeSinceStartup - t0 < 90f) yield return null;
        Debug.Log($"[Check] {name}: 準備 {activity.Current?.id} {activity.CurrentPhase}（{Time.realtimeSinceStartup - t0:F1} 秒）mode {aiAvatar.Mode} running {Field<bool>(routine, "running")}");
        yield return new WaitForSeconds(3f);
        yield return Shot($"{name}-0-before");
        yield return ShotRT($"{name}-0-before-rt");
        yield return Tap("head");
        for (var i = 0; i < 40; i++)
        {
            yield return new WaitForSeconds(0.5f);
            if (name == "keep5" && i == 10)
            {
                Debug.Log("[Check] 触れた返答のあとに、自発的な合図を送った");
                aiAvatar.Chat("$proactive");
            }
            if (name == "keep4" && i == 6)
            {
                var e = new SrdSpeechEvent { kind = "turn", text = "こんにちは" };
                var del = (Delegate)typeof(SpeechAnalyzerListener).GetField("NativeEventReceived", All).GetValue(listener);
                del?.DynamicInvoke(e);
                Debug.Log("[Check] 声の turn を送った");
            }
            Debug.Log($"[Check] {name} t={i * 0.5f + 0.5f:F1} activity {activity.Current?.id} {activity.CurrentPhase} mode {aiAvatar.Mode} status {aiAvatar.DialogProcessor.Status} running {Field<bool>(routine, "running")} keep {Field<bool>(routine, "keepActivity")}");
            if (i == 2) yield return Shot($"{name}-1-after-tap");
        }
        yield return Shot($"{name}-2-end");
    }

    IEnumerator SpeakScenario()
    {
        yield return Shot("speak-0-before");
        yield return Tap("head");
        for (var i = 0; i < 20; i++)
        {
            yield return new WaitForSeconds(0.5f);
            Debug.Log($"[Check] speak t={i * 0.5f + 0.5f:F1} status {aiAvatar.DialogProcessor.Status} phase {state.GetType().GetProperty("Current").GetValue(state)}");
            if (i == 3 || i == 6 || i == 9) yield return Shot($"speak-{i + 1}");
        }
    }

    // 顔（頭の骨から少し上、半分の幅 0.093 m、半分の高さ 0.124 m）が、カメラの映像の中に収まるかを、映像の座標（0〜1）で出す。
    string FaceMargins()
    {
        var head = Field<Animator>(activity, "animator").GetBoneTransform(HumanBodyBones.Head);
        var center = head.position + head.up * 0.07f;
        var rx = 0.093f; var ry = 0.124f;
        var pts = new[] { center + cam.transform.right * rx, center - cam.transform.right * rx, center + cam.transform.up * ry, center - cam.transform.up * ry };
        var vps = pts.Select(p => cam.WorldToViewportPoint(p)).ToArray();
        return $"顔の映像の範囲 x {vps.Min(v => v.x):F2}〜{vps.Max(v => v.x):F2}、y {vps.Min(v => v.y):F2}〜{vps.Max(v => v.y):F2}";
    }

    IEnumerator HoursScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        var light = FindFirstObjectByType<TimeOfDayLight>();
        foreach (var id in new[] { "stand", "sleep", "work" })
        {
            yield return Activity(id);
            foreach (var hour in new[] { 8f, 12f, 17.5f, 22f })
            {
                fit.ResetView(); yield return Frames(4);
                light.SetHour(hour); yield return new WaitForSeconds(1.5f);
                yield return Shot($"{id}-h{hour:0.0}");
                fit.Zoom = 0.5f; yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-h{hour:0.0}-z0.5");
                if (hour == 12f)
                {
                    fit.Tilt(60f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-h12.0-z0.5-tilt60");
                    fit.Tilt(-60f); fit.Pan(-5000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-h12.0-z0.5-panR");
                    fit.Pan(10000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-h12.0-z0.5-panL");
                    fit.Pan(-5000f, 5000f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-h12.0-z0.5-panUp");
                }
                fit.ResetView();
            }
        }
    }

    IEnumerator ZoomAllScenario()
    {
        var ids = (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand,work,drink,phone,sleep,read_stand,read_sit,read_cross,read_swing,read_seiza,read_knees,snack,game").Split(',');
        if (Environment.GetEnvironmentVariable("CHECK_HOUR") != null) FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR")));
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        foreach (var id in ids)
        {
            fit.ResetView();
            if (id == "stand")
            {
                aiAvatar.GetType().GetProperty("Mode").GetSetMethod(true).Invoke(aiAvatar, new object[] { AIAvatar.AvatarMode.Idle });
                var ts = Time.realtimeSinceStartup;
                while (!(activity.Is("stand") && activity.CurrentPhase == AvatarActivity.Phase.Loop) && Time.realtimeSinceStartup - ts < 60f) yield return null;
            }
            else
            {
                SetField(routine, "current", id); SetField(routine, "remaining", 900f);
                if (Field<bool>(routine, "running")) Call(routine, "Apply");
                aiAvatar.GetType().GetProperty("Mode").GetSetMethod(true).Invoke(aiAvatar, new object[] { AIAvatar.AvatarMode.Sleep });
                var t0 = Time.realtimeSinceStartup;
                while (!(activity.Is(id) && activity.CurrentPhase == AvatarActivity.Phase.Loop) && Time.realtimeSinceStartup - t0 < 90f) yield return null;
            }
            yield return new WaitForSeconds(3.5f);
            Debug.Log($"[Check] zoomall {id}: 現在 {activity.Current?.id} {activity.CurrentPhase}");
            var onlyOut = Environment.GetEnvironmentVariable("CHECK_ONLYOUT") == "1";
            if (!onlyOut)
                foreach (var z in new[] { 1f, 3f })
                {
                    fit.Zoom = z; yield return Frames(8); fit.EndViewGesture();
                    yield return new WaitForSeconds(0.3f);
                    Debug.Log($"[Check] zoomall {id} z={z:0.0}: {FaceMargins()}");
                    yield return Shot($"{id}-z{z:0.0}");
                }
            fit.ResetView(); yield return Frames(4);
            fit.Zoom = 0.5f; yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-z0.5");
            fit.Tilt(60f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-z0.5-tilt60");
            fit.Tilt(-60f); fit.Pan(-5000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-z0.5-panR");
            fit.Pan(10000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-z0.5-panL");
            fit.Pan(-5000f, 5000f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-z0.5-panUp");
            fit.ResetView();
        }
    }

    IEnumerator Activity(string id)
    {
        if (id == "stand")
        {
            aiAvatar.GetType().GetProperty("Mode").GetSetMethod(true).Invoke(aiAvatar, new object[] { AIAvatar.AvatarMode.Idle });
            var ts = Time.realtimeSinceStartup;
            while (!(activity.Is("stand") && activity.CurrentPhase == AvatarActivity.Phase.Loop) && Time.realtimeSinceStartup - ts < 60f) yield return null;
        }
        else
        {
            SetField(routine, "current", id); SetField(routine, "remaining", 900f);
            if (Field<bool>(routine, "running")) Call(routine, "Apply");
            aiAvatar.GetType().GetProperty("Mode").GetSetMethod(true).Invoke(aiAvatar, new object[] { AIAvatar.AvatarMode.Sleep });
            var t0 = Time.realtimeSinceStartup;
            while (!(activity.Is(id) && activity.CurrentPhase == AvatarActivity.Phase.Loop) && Time.realtimeSinceStartup - t0 < 90f) yield return null;
        }
        yield return new WaitForSeconds(3.5f);
    }

    static readonly string[] AllActivities = { "stand", "work", "drink", "phone", "sleep", "read_stand", "read_sit", "read_cross", "read_swing", "read_seiza", "read_knees", "snack", "game" };

    // 自動の構図（ズームも回転もしていない）を、全アクティビティで、端末単体と、ELF-MN1 に接続している間の端末の画面で撮る。
    IEnumerator AutoAllScenario()
    {
        FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        foreach (var id in AllActivities)
        {
            yield return Activity(id);
            yield return Shot($"phone-{id}");
        }
        yield return ConnectElf();
        foreach (var id in AllActivities)
        {
            yield return Activity(id);
            yield return ShotElf($"elf-{id}");
        }
    }

    // アバターを描く領域（Image の矩形。Panel の座標）と、RenderTexture の大きさを、値で出す。
    IEnumerator LayoutScenario()
    {
        FindFirstObjectByType<TimeOfDayLight>().SetHour(12f);
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand,work,sleep").Split(','))
        {
            yield return Activity(id);
            var view = Field<Image>(screen, "avatarView");
            var panel = view.panel;
            var rt = cam.targetTexture;
            Debug.Log($"[Check] layout {id}: avatarView worldBound {view.worldBound} contentRect {view.contentRect} scaledPixelsPerPoint {view.scaledPixelsPerPoint:F2} RT {rt.width}x{rt.height} Screen {Screen.width}x{Screen.height} 視野の広げ方 {fit.GetType().GetProperty("ScreenViewAspect")?.GetValue(fit)} パネル {fit.ScreenPanelAspect:F3}");
            yield return Shot($"layout-{id}");
        }
    }

    Texture2D CaptureRT()
    {
        var rt = cam.targetTexture;
        var previous = RenderTexture.active;
        RenderTexture.active = rt;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); tex.Apply();
        RenderTexture.active = previous;
        return tex;
    }

    string Probe(string label, Vector3 roomPoint, Vector3 outward)
    {
        var roomTransform = fit.Room.transform;
        var tex = CaptureRT();
        string At(Vector3 p)
        {
            var vp = cam.WorldToViewportPoint(roomTransform.TransformPoint(p));
            if (vp.z <= 0f || vp.x < 0f || vp.x > 1f || vp.y < 0f || vp.y > 1f) return "画面の外";
            var c = (Color32)tex.GetPixel(Mathf.RoundToInt(vp.x * (tex.width - 1)), Mathf.RoundToInt(vp.y * (tex.height - 1)));
            return $"({c.r},{c.g},{c.b})";
        }
        var result = $"{label}: 寝室側 {At(roomPoint - outward)} 板側 {At(roomPoint + outward)}";
        Destroy(tex);
        return result;
    }

    // 足した板と、隣り合う寝室の壁と床の色を、朝、昼、夕、夜の光で、画素の値で読む。
    IEnumerator ProbeScenario()
    {
        var light = FindFirstObjectByType<TimeOfDayLight>();
        var faces = fit.Room;
        var cabin = Field<Transform>(faces, "cabin"); var anchor = Field<Vector3>(faces, "cabinAnchor"); var scale = Field<float>(faces, "cabinScale");
        var (wmin, wmax) = (Field<Vector2>(faces, "cabinWallMin"), Field<Vector2>(faces, "cabinWallMax"));
        var wall = cabin.localPosition + Quaternion.Euler(0f, 180f, 0f) * (anchor * scale);
        float RoomX(float x) => wall.x - (x - anchor.x) * scale;
        var (left, right) = (RoomX(wmax.x), RoomX(wmin.x));
        var top = wall.y + (wmax.y - anchor.y) * scale;
        var edgeZ = wall.z - (-3f - anchor.z) * scale;
        yield return Activity("stand");
        foreach (var hour in new[] { 8f, 12f, 17.5f, 22f })
        {
            light.SetHour(hour); yield return new WaitForSeconds(1.5f);
            fit.ResetView(); yield return Frames(4);
            fit.Zoom = 0.5f; yield return Frames(10); yield return new WaitForSeconds(0.5f); yield return new WaitForEndOfFrame();
            Debug.Log($"[Check] probe {hour} 上: {Probe("上の板と壁の上端", new Vector3(wall.x, top, wall.z), Vector3.up * 0.03f)}");
            yield return Shot($"probe-{hour:0.0}-z0.5");
            fit.Pan(-5000f, 0f, 700f); yield return Frames(10); yield return new WaitForSeconds(0.4f); yield return new WaitForEndOfFrame();
            Debug.Log($"[Check] probe {hour} 右: {Probe("右の板と壁の右端", new Vector3(right, wall.y + 1.0f, wall.z), Vector3.right * 0.03f)}");
            fit.Pan(10000f, 0f, 700f); yield return Frames(10); yield return new WaitForSeconds(0.4f); yield return new WaitForEndOfFrame();
            Debug.Log($"[Check] probe {hour} 左: {Probe("左の板と壁の左端", new Vector3(left, wall.y + 1.0f, wall.z), Vector3.left * 0.03f)}");
            fit.ResetView(); yield return Frames(4);
            fit.Zoom = 0.5f; fit.Tilt(60f); yield return Frames(10); yield return new WaitForSeconds(0.5f); yield return new WaitForEndOfFrame();
            Debug.Log($"[Check] probe {hour} 床: {Probe("床の板と寝室の床の手前の端", new Vector3(wall.x, wall.y, edgeZ), Vector3.back * 0.03f)}");
            yield return Shot($"probe-{hour:0.0}-z0.5-tilt60");
            fit.ResetView(); yield return Frames(6);
        }
    }

    IEnumerator ConnectElf()
    {
        var mask = cam.cullingMask;
        manager.gameObject.SetActive(true);
        yield return null;
        var presence = manager.Presence ?? manager.GetComponentsInChildren<Transform>(true).First(t => t.name == "Presence");
        var watcher = (Transform)Call(fit, "DefaultWatcher", presence);
        Call(fit, "Arrange", presence, Field<Vector3>(fit, "screenBoxMin"), Field<Vector3>(fit, "screenBoxMax"), watcher);
        cam.cullingMask = 0;
        screen.OnDisplayConnectionChanged(true);
        yield return new WaitForSeconds(1f);
        var toggle = screen.GetType().GetMethod("ToggleAvatarWhileConnected", All);
        if (toggle != null) toggle.Invoke(screen, null);
        cam.cullingMask = mask;
        yield return new WaitForSeconds(2f);
    }

    // ズーム 0.5、1、3 × 左右 0、90、180、270 × 上下 -30、0、70、と、移動の端（右、左、上）× 上下 3 つ。
    IEnumerator Orbit2Scenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1") yield return ConnectElf();
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand,work,sleep").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            yield return ShotAny($"{id}-auto");
            foreach (var z in new[] { 0.5f, 1f, 3f })
                foreach (var yaw in new[] { 0, 90, 180, 270 })
                    foreach (var pitch in new[] { -30, 0, 70 })
                    {
                        fit.ResetView(); yield return Frames(3);
                        fit.Orbit(yaw); fit.Tilt(pitch); fit.Zoom = z; yield return Frames(8); fit.EndViewGesture(); yield return new WaitForSeconds(0.25f);
                        yield return ShotAny($"{id}-z{z:0.0}-y{yaw}-p{pitch}");
                    }
            foreach (var z in new[] { 0.5f, 1f })
                foreach (var pitch in new[] { -30, 0, 70 })
                {
                    fit.ResetView(); yield return Frames(3);
                    fit.Tilt(pitch); fit.Zoom = z; yield return Frames(6);
                    fit.Pan(-5000f, 0f, 700f); yield return Frames(8); fit.EndViewGesture(); yield return new WaitForSeconds(0.25f);
                    yield return ShotAny($"{id}-z{z:0.0}-p{pitch}-panR");
                    fit.Pan(10000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.25f);
                    yield return ShotAny($"{id}-z{z:0.0}-p{pitch}-panL");
                    fit.Pan(-5000f, 5000f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.25f);
                    yield return ShotAny($"{id}-z{z:0.0}-p{pitch}-panUp");
                }
            fit.ResetView(); yield return Frames(6);
        }
    }

    // 連続の視点: 左右を 0 から 360 度まで 20 度ずつ、上下を -30 から 70 度まで 10 度ずつ。部屋が世界に固定され、カメラだけが動くことを見る。
    IEnumerator SeqScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1") yield return ConnectElf();
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            for (var yaw = 0; yaw < 360; yaw += 20)
            {
                fit.ResetView(); yield return Frames(2);
                fit.Orbit(yaw); fit.Zoom = 1f; yield return Frames(6); fit.EndViewGesture(); yield return new WaitForSeconds(0.2f);
                yield return ShotAny($"{id}-seqyaw-{yaw:000}");
            }
            for (var pitch = -30; pitch <= 70; pitch += 10)
            {
                fit.ResetView(); yield return Frames(2);
                fit.Tilt(pitch); fit.Zoom = 1f; yield return Frames(6); fit.EndViewGesture(); yield return new WaitForSeconds(0.2f);
                yield return ShotAny($"{id}-seqpitch-{pitch + 30:000}");
            }
            fit.ResetView(); yield return Frames(6);
        }
    }

    // 壁のフェード: 左右を 80 度から 280 度まで 10 度ずつ、1 フレームごとに回して撮る（壁が消える途中が映る）。続けて、280 度から 80 度へ戻す。
    // 家具の半透明: 見上げる向き（上下 -25 度）で、左右 180〜270 度を、0.7 秒待って撮る。
    // 壁のフェード（壁が画面に入る視点）: ズーム 0.5、上下 0 度で、左右を 60 度から 150 度まで 5 度ずつ、1 フレームごとに回して撮り、同じだけ戻す。
    IEnumerator WallScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        FindFirstObjectByType<TimeOfDayLight>().SetHour(12f);
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1") yield return ConnectElf();
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            Time.captureFramerate = 60;
            fit.Zoom = 0.5f; fit.Orbit(60f); yield return Frames(6); fit.EndViewGesture(); yield return new WaitForSeconds(0.8f);
            for (var yaw = 60; yaw <= 150; yaw += 5)
            {
                yield return ShotAny($"{id}-out-{yaw:000}");
                fit.Orbit(5f); yield return null;
            }
            yield return new WaitForSeconds(0.8f);
            for (var yaw = 155; yaw >= 60; yaw -= 5)
            {
                fit.Orbit(-5f); yield return null;
                yield return ShotAny($"{id}-in-{yaw - 5:000}");
            }
            Time.captureFramerate = 0;
            fit.ResetView(); yield return Frames(6);
        }
    }

    // 家具の半透明: 上下 -25、-10 度で、左右 30 度ごと。0.8 秒（60fps 固定で 48 フレーム）待ってから撮る。
    IEnumerator OccScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1") yield return ConnectElf();
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            Time.captureFramerate = 60;
            foreach (var pitch in new[] { -25, -10, 20 })
                for (var yaw = 0; yaw < 360; yaw += 30)
                {
                    fit.ResetView(); yield return Frames(3);
                    fit.Orbit(yaw); fit.Tilt(pitch); fit.Zoom = 1f; yield return Frames(60); fit.EndViewGesture();
                    yield return ShotAny($"{id}-occ-p{pitch}-y{yaw:000}");
                }
            Time.captureFramerate = 0;
            fit.ResetView(); yield return Frames(6);
        }
    }

    IEnumerator FadeScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1") yield return ConnectElf();
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            fit.Zoom = 0.7f; fit.Tilt(15f); fit.Orbit(80f); yield return Frames(6); fit.EndViewGesture(); yield return new WaitForSeconds(0.8f);
            yield return ShotAny($"{id}-wallout-080");
            for (var yaw = 90; yaw <= 280; yaw += 10)
            {
                fit.Orbit(10f); yield return null;
                yield return ShotAny($"{id}-wallout-{yaw:000}");
            }
            yield return new WaitForSeconds(0.8f);
            yield return ShotAny($"{id}-wallout-settled");
            for (var yaw = 270; yaw >= 80; yaw -= 10)
            {
                fit.Orbit(-10f); yield return null;
                yield return ShotAny($"{id}-wallin-{yaw:000}");
            }
            yield return new WaitForSeconds(0.8f);
            yield return ShotAny($"{id}-wallin-settled");
            foreach (var pitch in new[] { -25, -10 })
                for (var yaw = 0; yaw < 360; yaw += 30)
                {
                    fit.ResetView(); yield return Frames(3);
                    fit.Orbit(yaw); fit.Tilt(pitch); fit.Zoom = 1f; yield return Frames(6); fit.EndViewGesture(); yield return new WaitForSeconds(0.8f);
                    yield return ShotAny($"{id}-occ-p{pitch}-y{yaw:000}");
                }
            fit.ResetView(); yield return Frames(6);
        }
    }

    IEnumerator OrbitScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        FindFirstObjectByType<TimeOfDayLight>().SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1") yield return ConnectElf();
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand,work,sleep").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            yield return Shot($"{id}-auto");
            foreach (var z in new[] { 1f, 0.5f })
                for (var yaw = 0; yaw < 360; yaw += z == 1f ? 45 : 90)
                    foreach (var pitch in z == 1f ? new[] { -30, -15, 0, 35, 70 } : new[] { -30, 0, 70 })
                    {
                        fit.ResetView(); yield return Frames(3);
                        fit.Orbit(yaw); fit.Tilt(pitch); fit.Zoom = z; yield return Frames(8); fit.EndViewGesture(); yield return new WaitForSeconds(0.25f);
                        yield return Shot($"{id}-z{z:0.0}-y{yaw}-p{pitch}");
                    }
            fit.ResetView(); yield return Frames(6);
        }
    }

    IEnumerator ProtoScenario()
    {
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        var light = FindFirstObjectByType<TimeOfDayLight>();
        light.SetHour(float.Parse(Environment.GetEnvironmentVariable("CHECK_HOUR") ?? "12"));
        if (Environment.GetEnvironmentVariable("CHECK_ELF") == "1")
        {
            var mask = cam.cullingMask;
            manager.gameObject.SetActive(true);
            yield return null;
            var presence = manager.Presence ?? manager.GetComponentsInChildren<Transform>(true).First(t => t.name == "Presence");
            var watcher = (Transform)Call(fit, "DefaultWatcher", presence);
            Call(fit, "Arrange", presence, Field<Vector3>(fit, "screenBoxMin"), Field<Vector3>(fit, "screenBoxMax"), watcher);
            cam.cullingMask = 0;
            screen.OnDisplayConnectionChanged(true);
            yield return new WaitForSeconds(1f);
            Call(screen, "ToggleAvatarWhileConnected");
            cam.cullingMask = mask;
            yield return new WaitForSeconds(2f);
        }
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand,work,sleep,phone").Split(','))
        {
            yield return Activity(id);
            fit.ResetView(); yield return Frames(6); yield return new WaitForSeconds(0.5f);
            yield return Shot($"{id}-auto");
            foreach (var yaw in new[] { 0, 90, 180, 270 })
            {
                fit.ResetView(); yield return Frames(4);
                fit.Orbit(yaw); fit.Zoom = 0.5f; yield return Frames(10); fit.EndViewGesture(); yield return new WaitForSeconds(0.3f);
                yield return Shot($"{id}-y{yaw}-z0.5");
                fit.Tilt(60f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-y{yaw}-z0.5-t60");
                fit.Tilt(-60f); fit.Pan(-5000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-y{yaw}-z0.5-panR");
                fit.Pan(10000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-y{yaw}-z0.5-panL");
                fit.Pan(-5000f, 5000f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-y{yaw}-z0.5-panUp");
                fit.Tilt(60f); yield return Frames(8); yield return new WaitForSeconds(0.3f); yield return Shot($"{id}-y{yaw}-z0.5-panUp-t60");
            }
            fit.ResetView(); yield return Frames(6);
        }
    }

    IEnumerator ZoomScenario()
    {
        SetField(routine, "current", "work"); SetField(routine, "remaining", 900f);
        aiAvatar.GetType().GetProperty("Mode").GetSetMethod(true).Invoke(aiAvatar, new object[] { AIAvatar.AvatarMode.Sleep });
        var t0 = Time.realtimeSinceStartup;
        while (!(activity.Is("work") && activity.CurrentPhase == AvatarActivity.Phase.Loop) && Time.realtimeSinceStartup - t0 < 90f) yield return null;
        yield return new WaitForSeconds(3f);
        yield return Shot("zoom-0-1x");
        foreach (var z in new[] { 2f, 3f, 0.5f })
        {
            fit.Zoom = z; yield return Frames(6); fit.EndViewGesture();
            yield return Shot($"zoom-{z:0.0}x");
        }
        fit.Zoom = 3f; fit.Pan(80f, -120f, 700f); yield return Frames(6);
        yield return Shot("zoom-3.0x-pan");
        fit.ResetView(); yield return new WaitForSeconds(3f);
        fit.Orbit(60f); fit.Tilt(25f); fit.Zoom = 1.6f; yield return Frames(6);
        yield return Shot("zoom-orbit60-tilt25-1.6x");
        fit.ResetView(); yield return new WaitForSeconds(3f);
        yield return Shot("zoom-reset");
    }

    IEnumerator KeepScenario()
    {
        yield return Case("keep1-work", "work", false);
        yield return Case("keep2-read_sit", "read_sit", false);
        yield return Case("keep4", "work", false);
        yield return Case("keep3-pomodoro-sleep", "sleep", true);
        if (routine.PomodoroActive) routine.TogglePomodoro();
        yield return Case("keep5", "work", false);
    }

    IEnumerator ConnectedScenario()
    {
        var mask = cam.cullingMask;
        manager.gameObject.SetActive(true);
        yield return null;
        var presence = manager.Presence ?? manager.GetComponentsInChildren<Transform>(true).First(t => t.name == "Presence");
        var watcher = (Transform)Call(fit, "DefaultWatcher", presence);
        Call(fit, "Arrange", presence, Field<Vector3>(fit, "screenBoxMin"), Field<Vector3>(fit, "screenBoxMax"), watcher);
        cam.cullingMask = 0;
        screen.OnDisplayConnectionChanged(true);
        yield return new WaitForSeconds(1f);
        yield return Shot("c1-connected-list");
        Call(screen, "ToggleAvatarWhileConnected");
        cam.cullingMask = mask;
        yield return new WaitForSeconds(2f);
        yield return Shot("c2-connected-avatar");
        yield return Tap("head");
        yield return new WaitForSeconds(0.5f);
        yield return Shot("c3-connected-tap");
        fit.Orbit(90f); fit.Tilt(20f);
        yield return Frames(6);
        yield return Shot("c4-connected-rotated");
        Call(screen, "ToggleAvatarWhileConnected");
        yield return new WaitForSeconds(1f);
        yield return Shot("c5-connected-list-reset-button");
        fit.ResetView();
        yield return new WaitForSeconds(1f);
        yield return Shot("c6-connected-list-after-reset");
    }

    IEnumerator Tap(string part)
    {
        var collider = FindObjectsByType<SphereCollider>(FindObjectsSortMode.None).First(c => c.name == (part == "head" ? "TouchHead" : "TouchBody"));
        var vp = cam.WorldToViewportPoint(collider.transform.position);
        var view = Field<Image>(screen, "avatarView");
        var tex = view.image;
        var area = view.contentRect;
        var scale = Mathf.Min(area.width / tex.width, area.height / tex.height);
        var size = new Vector2(tex.width, tex.height) * scale;
        var shown = new Rect(area.center - size / 2f, size);
        var local = new Vector2(shown.x + vp.x * shown.width, shown.y + (1f - vp.y) * shown.height);
        Debug.Log($"[Check] タップ {part}: viewport {vp}");
        Call(screen, "OnAvatarTap", view.LocalToWorld(local));
        yield return null;
    }

    // ELF-MN1 に接続している間は、端末の画面には会話の一覧が出る。ELF-MN1 に映る構図は、端末の画面のカメラが（描かずに置いている）視野で、
    // その視野を RenderTexture に描いて保存する。
    IEnumerator ShotElf(string name)
    {
        yield return new WaitForEndOfFrame();
        var width = 780;
        var height = Mathf.RoundToInt(width / fit.ScreenPanelAspect);
        var rt = RenderTexture.GetTemporary(width, height, 24);
        var old = cam.targetTexture;
        cam.targetTexture = rt; cam.Render(); cam.targetTexture = old;
        var previous = RenderTexture.active; RenderTexture.active = rt;
        var tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
        tex.ReadPixels(new Rect(0, 0, width, height), 0, 0); tex.Apply();
        RenderTexture.active = previous; RenderTexture.ReleaseTemporary(rt);
        File.WriteAllBytes($"{dir}/{name}.png", tex.EncodeToPNG());
        Destroy(tex);
        Debug.Log($"[Check] shot-elf {name} {width}x{height}");
    }

    IEnumerator ShotAny(string name) => Environment.GetEnvironmentVariable("CHECK_ELF") == "1" ? ShotElf(name) : Shot(name);

    IEnumerator Shot(string name)
    {
        yield return new WaitForEndOfFrame();
        var tex = ScreenCapture.CaptureScreenshotAsTexture();
        File.WriteAllBytes($"{dir}/{name}.png", tex.EncodeToPNG());
        Destroy(tex);
        Debug.Log($"[Check] shot {name} {tex.width}x{tex.height}");
    }

    IEnumerator ShotRT(string name)
    {
        yield return new WaitForEndOfFrame();
        var old = cam.targetTexture;
        if (old == null) yield break;
        var width = 560;
        var height = Mathf.RoundToInt(width * (float)old.height / old.width);
        var rt = RenderTexture.GetTemporary(width, height, 24);
        cam.targetTexture = rt; cam.Render(); cam.targetTexture = old;
        var previous = RenderTexture.active; RenderTexture.active = rt;
        var tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
        tex.ReadPixels(new Rect(0, 0, width, height), 0, 0); tex.Apply();
        RenderTexture.active = previous; RenderTexture.ReleaseTemporary(rt);
        File.WriteAllBytes($"{dir}/{name}.png", tex.EncodeToPNG());
        Destroy(tex);
    }

    // アバターを描いたフレームと、アバターの Renderer を止めたフレームを、同じ時刻で RenderTexture に描き、差のある画素の範囲を出す。
    // body は SkinnedMeshRenderer だけ、all はアバターのルートの下の全部（手に持つ小道具と、ルートの子の家具を含む）。
    RectInt MaskRect(int width, int height, Func<Renderer, bool> pick, out Texture2D withAvatar)
    {
        var root = Field<Transform>(fit, "avatar");
        var renderers = root.GetComponentsInChildren<Renderer>().Where(r => r.enabled && pick(r)).ToArray();
        var rt = RenderTexture.GetTemporary(width, height, 24);
        var old = cam.targetTexture;
        Texture2D Grab()
        {
            cam.targetTexture = rt; cam.Render(); cam.targetTexture = old;
            var previous = RenderTexture.active; RenderTexture.active = rt;
            var t = new Texture2D(width, height, TextureFormat.RGBA32, false);
            t.ReadPixels(new Rect(0, 0, width, height), 0, 0); t.Apply();
            RenderTexture.active = previous;
            return t;
        }
        // アバターの影も差になるので、両方の描画で影を止める。
        var modes = renderers.Select(r => r.shadowCastingMode).ToArray();
        foreach (var r in renderers) r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        withAvatar = Grab();
        foreach (var r in renderers) r.enabled = false;
        var without = Grab();
        foreach (var r in renderers) r.enabled = true;
        for (var i = 0; i < renderers.Length; i++) renderers[i].shadowCastingMode = modes[i];
        RenderTexture.ReleaseTemporary(rt);
        var (a, b) = (withAvatar.GetPixels32(), without.GetPixels32());
        int x0 = width, x1 = -1, y0 = height, y1 = -1;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var (p, q) = (a[y * width + x], b[y * width + x]);
                if (Mathf.Abs(p.r - q.r) + Mathf.Abs(p.g - q.g) + Mathf.Abs(p.b - q.b) < 24) continue;
                x0 = Mathf.Min(x0, x); x1 = Mathf.Max(x1, x); y0 = Mathf.Min(y0, y); y1 = Mathf.Max(y1, y);
            }
        Destroy(without);
        // 上が 0 の座標にする。
        return x1 < 0 ? new RectInt(0, 0, 0, 0) : new RectInt(x0, height - 1 - y1, x1 - x0 + 1, y1 - y0 + 1);
    }

    static bool IsBody(Renderer r) => r is SkinnedMeshRenderer;

    string Box(string label, RectInt r, Rect area, float sx, float sy) =>
        $"{label} 左 {area.x + r.x * sx:F0} 上 {area.y + r.y * sy:F0} 幅 {r.width * sx:F0} 高さ {r.height * sy:F0}";

    // 全アクティビティの自動の構図で、アバターの範囲と、頭より上の空きを画素で出す。端末の画面の座標は、スクリーンの画素（上が 0）。
    IEnumerator MeasureScenario()
    {
        FindFirstObjectByType<TimeOfDayLight>().SetHour(12f);
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        var ids = (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? string.Join(",", AllActivities)).Split(',');
        var elf = Environment.GetEnvironmentVariable("CHECK_ELF") == "1";
        var tag = Environment.GetEnvironmentVariable("CHECK_TAG") ?? "m";
        if (elf) yield return ConnectElf();
        else
        {
            var v = Field<Image>(screen, "avatarView");
            var h = v.panel.visualTree.Q(className: "companion-header");
            var inset = (h.worldBound.yMax - v.worldBound.y) / v.worldBound.height;
            var prop = fit.GetType().GetProperty("ScreenTopInset");
            if (prop != null) { prop.SetValue(fit, inset); Debug.Log($"[Check] ScreenTopInset {inset:F4}"); }
        }
        var settle = float.Parse(Environment.GetEnvironmentVariable("CHECK_SETTLE") ?? "0");
        foreach (var id in ids)
        {
            yield return Activity(id);
            if (settle > 0f) yield return new WaitForSeconds(settle);
            yield return new WaitForEndOfFrame();
            Time.timeScale = 0f;
            yield return null;
            yield return new WaitForEndOfFrame();
            if (elf)
            {
                var width = 780; var height = Mathf.RoundToInt(width / fit.ScreenPanelAspect);
                var body = MaskRect(width, height, IsBody, out var t1); Destroy(t1);
                var all = MaskRect(width, height, _ => true, out var tex);
                File.WriteAllBytes($"{dir}/{tag}-elf-{id}.png", tex.EncodeToPNG()); Destroy(tex);
                Debug.Log($"[Check] scale {id}: {Field<float>(fit, "scale"):F3} 立つ {Field<float>(fit, "standingScale"):F3} 立つの {Field<float>(fit, "standingScale") / Field<float>(fit, "scale"):F3} 倍に映る"); Debug.Log($"[Check] bind {id}: 幅の比 {fit.GetType().GetField("ProtoLastFill").GetValue(fit):F3} 上端の比 {fit.GetType().GetField("ProtoLastTop").GetValue(fit):F3} 対象の左右 {fit.GetType().GetField("ProtoLastUMin").GetValue(fit):F3}〜{fit.GetType().GetField("ProtoLastUMax").GetValue(fit):F3} 目標の倍率 {fit.GetType().GetMethod("TargetScale", All).Invoke(fit, null):F3} 顔 {(Vector3)fit.GetType().GetMethod("FacePosition", All).Invoke(fit, null):F3} 床 {Field<float>(fit, "standGround"):F3} 立つ範囲 {Field<Vector3>(fit, "standMin"):F3}〜{Field<Vector3>(fit, "standMax"):F3}");
                Debug.Log($"[Check] measure elf {id}: パネル {width}x{height} | {Box("体", body, new Rect(0, 0, width, height), 1, 1)} | 頭の上の空き {body.y} px（{100f * body.y / height:F1}%） 体の高さ {100f * body.height / height:F1}% 幅 {100f * body.width / width:F1}% | {Box("全部", all, new Rect(0, 0, width, height), 1, 1)} 全部の上の空き {all.y} px");
            }
            else
            {
                var view = Field<Image>(screen, "avatarView");
                var px = Screen.width / view.panel.visualTree.worldBound.width;
                var src = view.image;
                var content = view.worldBound;
                var fitScale = Mathf.Min(content.width / src.width, content.height / src.height);
                var shownSize = new Vector2(src.width, src.height) * fitScale;
                var shown = new Rect(content.center - shownSize / 2f, shownSize);
                var area = new Rect(shown.x * px, shown.y * px, shown.width * px, shown.height * px);
                var (sx, sy) = (area.width / src.width, area.height / src.height);
                var body = MaskRect(src.width, src.height, IsBody, out var t1); Destroy(t1);
                var all = MaskRect(src.width, src.height, _ => true, out var t2); Destroy(t2);
                var root = view.panel.visualTree;
                Rect Px(VisualElement e) => e == null || e.resolvedStyle.display == DisplayStyle.None ? new Rect() : new Rect(e.worldBound.x * px, e.worldBound.y * px, e.worldBound.width * px, e.worldBound.height * px);
                var header = Px(root.Q(className: "companion-header"));
                var dockR = Px(Field<VisualElement>(screen, "dock"));
                var capR = Px(Field<VisualElement>(screen, "captionPill"));
                var headTop = area.y + body.y * sy;
                Debug.Log($"[Check] scale {id}: {Field<float>(fit, "scale"):F3} 立つ {Field<float>(fit, "standingScale"):F3} 立つの {Field<float>(fit, "standingScale") / Field<float>(fit, "scale"):F3} 倍に映る"); Debug.Log($"[Check] bind {id}: 幅の比 {fit.GetType().GetField("ProtoLastFill").GetValue(fit):F3} 上端の比 {fit.GetType().GetField("ProtoLastTop").GetValue(fit):F3} 対象の左右 {fit.GetType().GetField("ProtoLastUMin").GetValue(fit):F3}〜{fit.GetType().GetField("ProtoLastUMax").GetValue(fit):F3} 目標の倍率 {fit.GetType().GetMethod("TargetScale", All).Invoke(fit, null):F3} 顔 {(Vector3)fit.GetType().GetMethod("FacePosition", All).Invoke(fit, null):F3} 床 {Field<float>(fit, "standGround"):F3} 立つ範囲 {Field<Vector3>(fit, "standMin"):F3}〜{Field<Vector3>(fit, "standMax"):F3}");
                Debug.Log($"[Check] measure screen {id}: Screen {Screen.width}x{Screen.height} 描く領域 {area.x:F0},{area.y:F0} {area.width:F0}x{area.height:F0}（RT {src.width}x{src.height}） ヘッダーの下端 {header.yMax:F0} ドックの上端 {dockR.y:F0} 字幕 {capR.y:F0}-{capR.yMax:F0} | {Box("体", body, area, sx, sy)} | {Box("全部", all, area, sx, sy)} | 頭の上の空き: 領域の上端から {headTop - area.y:F0} px、ヘッダーの下端から {headTop - header.yMax:F0} px | 体の高さ / ヘッダーとドックの間 {100f * body.height * sy / (dockR.y - header.yMax):F1}% 体の下端 {area.y + (body.y + body.height) * sy:F0}");
            }
            foreach (var r in Field<Transform>(fit, "avatar").GetComponentsInChildren<Renderer>(false))
            {
                var b = r.bounds;
                if (Mathf.Max(b.size.x, b.size.y, b.size.z) > 0.4f) continue;
                Debug.Log($"[Check] small {id}: {r.GetType().Name} {r.name} 有効 {r.enabled} 中心 {b.center:F3} 大きさ {b.size:F3}");
            }
            foreach (var bone in new[] { HumanBodyBones.LeftHand, HumanBodyBones.RightHand, HumanBodyBones.Head })
                Debug.Log($"[Check] bone {id}: {bone} {Field<Transform>(fit, "avatar").GetComponent<Animator>().GetBoneTransform(bone).position:F3}");
            Debug.Log($"[Check] scale {id}: {Field<float>(fit, "scale"):F3} 立つ {Field<float>(fit, "standingScale"):F3}");
            Time.timeScale = 1f;
            state.GetType().GetProperty("ErrorMessage").GetSetMethod(true).Invoke(state, new object[] { null });
            state.GetType().GetMethod("SetDiagnostic").Invoke(state, new object[] { "マイク", "聞いている（確認用）" });
            yield return Frames(3);
            yield return Shot($"{tag}-{(elf ? "elfscreen" : "screen")}-{id}");
        }
    }

    void ClearError()
    {
        state.GetType().GetProperty("ErrorMessage").GetSetMethod(true).Invoke(state, new object[] { null });
        state.GetType().GetMethod("SetDiagnostic").Invoke(state, new object[] { "マイク", "聞いている（確認用）" });
    }

    // 新しい自動の構図を基準に、ズーム、回転、上下、移動、視点を戻す、が動くかを撮る。
    IEnumerator OpsScenario()
    {
        FindFirstObjectByType<TimeOfDayLight>().SetHour(12f);
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        var v = Field<Image>(screen, "avatarView");
        var h = v.panel.visualTree.Q(className: "companion-header");
        var prop = fit.GetType().GetProperty("ScreenTopInset");
        if (prop != null) prop.SetValue(fit, (h.worldBound.yMax - v.worldBound.y) / v.worldBound.height);
        var tag = Environment.GetEnvironmentVariable("CHECK_TAG") ?? "ops";
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "stand,phone,sleep").Split(','))
        {
            yield return Activity(id);
            yield return new WaitForSeconds(6f);
            string S() => $"倍率 {Field<float>(fit, "scale"):F3} 箱の床 {Field<Vector3>(fit, "feet").y:F3}";
            Debug.Log($"[Check] ops {id} auto: {S()}");
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-0auto");
            fit.Zoom = 3f; yield return Frames(8); fit.EndViewGesture(); yield return new WaitForSeconds(0.3f);
            Debug.Log($"[Check] ops {id} z3: {S()} {FaceMargins()}");
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-1zoom3");
            fit.ResetView(); yield return Frames(4);
            fit.Zoom = 0.5f; yield return Frames(8); yield return new WaitForSeconds(0.3f);
            Debug.Log($"[Check] ops {id} z0.5: {S()}");
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-2zoom0.5");
            fit.ResetView(); yield return Frames(4);
            fit.Orbit(30f); yield return Frames(8); yield return new WaitForSeconds(0.3f);
            Debug.Log($"[Check] ops {id} yaw30: {S()}");
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-3a-yaw30");
            fit.Orbit(60f); yield return Frames(8); yield return new WaitForSeconds(0.3f);
            Debug.Log($"[Check] ops {id} yaw90: {S()}");
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-3yaw90");
            fit.Tilt(40f); yield return Frames(8); yield return new WaitForSeconds(0.3f);
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-4yaw90-tilt40");
            fit.ResetView(); yield return Frames(4);
            fit.Pan(-3000f, 0f, 700f); yield return Frames(8); yield return new WaitForSeconds(0.3f);
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-5panR");
            fit.ResetView(); yield return new WaitForSeconds(4f);
            Debug.Log($"[Check] ops {id} reset: {S()}");
            ClearError(); yield return Frames(3); yield return Shot($"{tag}-{id}-6reset");
        }
    }

    // follow のアクティビティ（drink）で、毎フレームの倍率、箱の横の位置、対象の点の投影の範囲を記録する。
    IEnumerator FollowScenario()
    {
        FindFirstObjectByType<TimeOfDayLight>().SetHour(12f);
        SetField(aiAvatar, "conversationTimeout", 600f);
        SetField(aiAvatar, "idleTimeout", 600f);
        var v = Field<Image>(screen, "avatarView");
        var h = v.panel.visualTree.Q(className: "companion-header");
        fit.GetType().GetProperty("ScreenTopInset").SetValue(fit, (h.worldBound.yMax - v.worldBound.y) / v.worldBound.height);
        var tag = Environment.GetEnvironmentVariable("CHECK_TAG") ?? "follow";
        var warm = float.Parse(Environment.GetEnvironmentVariable("CHECK_WARM") ?? "35");
        var rec = float.Parse(Environment.GetEnvironmentVariable("CHECK_REC") ?? "60");
        foreach (var id in (Environment.GetEnvironmentVariable("CHECK_ACTIVITIES") ?? "drink").Split(','))
            yield return FollowOne(id, tag, warm, rec, v, h);
    }

    IEnumerator FollowOne(string id, string tag, float warm, float rec, Image v, VisualElement h)
    {
        yield return Activity(id);
        yield return new WaitForSeconds(warm);
        var range = fit.GetType().GetMethod("EssentialRange", All);
        float sMin = float.MaxValue, sMax = 0f, dsMax = 0f, xMin = float.MaxValue, xMax = float.MinValue, dxMax = 0f, uMinMin = 1f, uMaxMax = 0f, vTopMax = 0f, topLimit = 0f;
        int frames = 0, cutX = 0, cutTop = 0;
        float prevS = Field<float>(fit, "scale"), prevX = Field<Vector3>(fit, "feet").x;
        var hx0 = fit.GetType().GetField("ProtoHardX").GetValue(fit); var ht0 = fit.GetType().GetField("ProtoHardTop").GetValue(fit);
        var fps = int.Parse(Environment.GetEnvironmentVariable("CHECK_CAPTURE_FPS") ?? "0");
        if (fps > 0) Time.captureFramerate = fps;
        var t0 = Time.time; var nextShot = 0f; var shot = 0;
        var inset = (float)fit.GetType().GetProperty("ScreenTopInset").GetValue(fit);
        while (Time.time - t0 < rec)
        {
            yield return new WaitForEndOfFrame();
            var sc = Field<float>(fit, "scale"); var fx = Field<Vector3>(fit, "feet");
            var r = range.Invoke(fit, new object[] { sc, fx });
            var t = r.GetType();
            float uMin = (float)t.GetField("Item1").GetValue(r), uMax = (float)t.GetField("Item2").GetValue(r), vTop = (float)t.GetField("Item3").GetValue(r);
            topLimit = 1f - inset;
            frames++;
            (sMin, sMax) = (Mathf.Min(sMin, sc), Mathf.Max(sMax, sc));
            dsMax = Mathf.Max(dsMax, Mathf.Abs(sc - prevS) / prevS);
            (xMin, xMax) = (Mathf.Min(xMin, fx.x), Mathf.Max(xMax, fx.x));
            dxMax = Mathf.Max(dxMax, Mathf.Abs(fx.x - prevX));
            (uMinMin, uMaxMax, vTopMax) = (Mathf.Min(uMinMin, uMin), Mathf.Max(uMaxMax, uMax), Mathf.Max(vTopMax, vTop));
            if (uMin < 0f || uMax > 1f) cutX++;
            if (vTop > topLimit) cutTop++;
            (prevS, prevX) = (sc, fx.x);
            if (Time.time - t0 >= nextShot)
            {
                nextShot += 10f;
                var body = MaskRect(cam.targetTexture.width, cam.targetTexture.height, IsBody, out var tex); Destroy(tex);
                var sy = (float)Screen.height / cam.targetTexture.height;
                Debug.Log($"[Check] follow shot {shot}: 時刻 {Time.time - t0:F1} 倍率 {sc:F3} 箱の x {fx.x:F3} 頭の上の空き（ヘッダーの下端から）{body.y * sy - h.worldBound.yMax * Screen.width / v.panel.visualTree.worldBound.width:F0} px 体の左 {body.x * sy:F0} 右 {(body.x + body.width) * sy:F0} 対象の左右 {uMin:F3}〜{uMax:F3} 上端 {vTop:F3}");
                ClearError(); yield return null;
                yield return Shot($"{tag}-{id}-{shot++}");
            }
        }
        Time.captureFramerate = 0;
        Debug.Log($"[Check] follow {tag} {id}: {frames} フレーム {rec} 秒、倍率 {sMin:F3}〜{sMax:F3}（幅 {100f * (sMax - sMin) / sMin:F1}%、1 フレームの最大変化 {100f * dsMax:F3}%）、箱の x {xMin:F3}〜{xMax:F3}（幅 {xMax - xMin:F3} m、1 フレームの最大 {dxMax:F4} m）、対象の左右の端 {uMinMin:F3}〜{uMaxMax:F3}、上端の最大 {vTopMax:F3}（上の限界 {topLimit:F3}）、左右で切れたフレーム {cutX}、上で切れたフレーム {cutTop}、ハードリミットで動かした回数 横 {(int)fit.GetType().GetField("ProtoHardX").GetValue(fit) - (int)hx0} 上 {(int)fit.GetType().GetField("ProtoHardTop").GetValue(fit) - (int)ht0}");
    }
}
