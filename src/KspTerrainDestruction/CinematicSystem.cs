using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 小行星撞击地表电影化录制：
    /// - 在本体表面选定撞击点，生成程序化岩质小行星视觉体与再入发光尾迹；
    /// - 相机固定在撞击点侧前方，距地表约斜 5 度（视线俯角 ≈ 5°）的超低角位置，
    ///   下坠阶段跟踪小行星，撞击后保持 5° 低角展示真实 PQS 地形重建出的撞击坑；
    /// - 撞击当量由小行星质量（半径 20m、密度 3000 kg/m3）与撞击速度（10 km/s）的动能换算：
    ///   E = 0.5 m v^2，yieldKt = E / 4.184e12；走现有 TriggerYieldExplosion 弹坑剖面与
    ///   ComputeOceanConnection / BlastDamage 链路，并由 PqsHeightPostfix 注入真实地形；
    /// - 每帧用独立捕获相机渲染到 RenderTexture 并写 PNG 序列，外部 ffmpeg 合成 MP4。
    /// 说明：游戏物理在录制期间冻结（Time.timeScale=0），时间线按帧索引确定性推进；
    ///       小行星轨迹为按物理当量驱动的脚本化慢动作动画，并非自由轨道物理模拟。
    /// </summary>
    internal static class CinematicSystem
    {
        private const int Fps = 30;
        private const int Width = 1280;
        private const int Height = 720;
        private const float VerticalFov = 40f;
        private const double DurationSeconds = 10.0;
        private const double ImpactTime = 4.2;
        // 弹坑生长动画：撞击后在这段时间内由 0 逐渐挖掘到最终形态
        private const double GrowDuration = 1.5;
        private const double GrowPower = 2.2;
        private const int RevealDelayFrames = 6;
        private const double CameraDistance = 2400.0;
        private const double CameraPitchDeg = 5.0;
        private const double PrepSeconds = 4.0;
        private const double AsteroidRadius = 20.0;
        private const double AsteroidDensity = 3000.0;
        private const double AsteroidSpeed = 10000.0;
        // 撞击仰角：相对水平面的入射角，5° 表示近乎水平掠地撞击
        private const double ImpactElevationDeg = 5.0;
        // 小行星进入画面至撞击点沿轨迹的行程（脚本慢动作的距离）
        private const double TrajectoryRunMeters = 6000.0;
        private const double CameraYawDeg = -22.0;
        private const double DefaultLat = 8.5;
        private const double DefaultLon = -79.0;
        private const int TrailSegments = 28;
        private const double MaxTrailLength = 1800.0;

        private enum Phase { Idle, Waiting, Recording, Complete, Error }

        private sealed class Puff
        {
            public float Angle;
            public float Radius0;
            // 斜撞击时沿弹坑长轴（BaseT）与横向（BaseF）的基准位置（米）
            public float BaseT;
            public float BaseF;
            public float OutSpeed;
            public float OutDrag;
            public float UpSpeed;
            public float UpDrag;
            public float Delay;
            public float Size0;
            public float Grow;
            public float Life;
            public float PeakAlpha;
            public Color Tint;
        }

        private struct DustInst
        {
            public Puff P;
            public float Tt;
            public float DistSq;
            public Vector3 Center;
        }

        /// <summary>一帧内直接改写的 PQS 叶节点网格（用于逐帧弹坑生长动画）。</summary>
        private sealed class AnimatedQuad
        {
            public PQ Quad;
            public Transform QuadTransform;
            public Mesh Mesh;
            public Vector3[] BaseVerts;
            public Vector3[] WorkVerts;
            public int[] Indices;
            public Vector3d[] Dirs;
            public double[] BaseRadii;
            public double[] Deltas;
        }

        private sealed class QuadBatch
        {
            private readonly GameObject _go;
            private readonly Mesh _mesh;
            private readonly int _max;
            private readonly Vector3[] _verts;
            private readonly Color[] _colors;
            private readonly Vector2[] _uvs;
            private int _count;
            private static readonly Bounds HugeBounds = new Bounds(Vector3.zero, new Vector3(2e7f, 2e7f, 2e7f));

            public QuadBatch(string name, int maxQuads, Material mat)
            {
                _max = maxQuads;
                _verts = new Vector3[maxQuads * 4];
                _colors = new Color[maxQuads * 4];
                _uvs = new Vector2[maxQuads * 4];
                int[] tris = new int[maxQuads * 6];
                for (int q = 0; q < maxQuads; q++)
                {
                    int v = q * 4;
                    int t = q * 6;
                    tris[t] = v;
                    tris[t + 1] = v + 1;
                    tris[t + 2] = v + 2;
                    tris[t + 3] = v;
                    tris[t + 4] = v + 2;
                    tris[t + 5] = v + 3;
                }
                _mesh = new Mesh();
                _mesh.name = name + "Mesh";
                _mesh.MarkDynamic();
                _mesh.vertices = _verts;
                _mesh.uv = _uvs;
                _mesh.colors = _colors;
                _mesh.triangles = tris;
                _mesh.bounds = HugeBounds;
                _go = new GameObject(name);
                MeshFilter mf = _go.AddComponent<MeshFilter>();
                mf.sharedMesh = _mesh;
                MeshRenderer mr = _go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.receiveShadows = false;
                mr.shadowCastingMode = ShadowCastingMode.Off;
            }

            public void Begin()
            {
                _count = 0;
            }

            public void Add(Vector3 center, Vector3 right, Vector3 up, float halfW, float halfH, Color color)
            {
                if (_count >= _max) return;
                int v = _count * 4;
                Vector3 r = right * halfW;
                Vector3 u = up * halfH;
                _verts[v + 0] = center - r - u;
                _verts[v + 1] = center - r + u;
                _verts[v + 2] = center + r + u;
                _verts[v + 3] = center + r - u;
                _colors[v + 0] = color;
                _colors[v + 1] = color;
                _colors[v + 2] = color;
                _colors[v + 3] = color;
                _uvs[v + 0] = new Vector2(0f, 0f);
                _uvs[v + 1] = new Vector2(0f, 1f);
                _uvs[v + 2] = new Vector2(1f, 1f);
                _uvs[v + 3] = new Vector2(1f, 0f);
                _count++;
            }

            public void End()
            {
                for (int i = _count * 4; i < _verts.Length; i++)
                {
                    _verts[i] = Vector3.zero;
                    _colors[i] = new Color(0f, 0f, 0f, 0f);
                }
                _mesh.vertices = _verts;
                _mesh.colors = _colors;
                _mesh.uv = _uvs;
                _mesh.bounds = HugeBounds;
            }

            public void Destroy()
            {
                if (_go != null) UnityEngine.Object.Destroy(_go);
                if (_mesh != null) UnityEngine.Object.Destroy(_mesh);
            }
        }

        private static TerrainPayload _payload;
        private static Phase _phase = Phase.Idle;
        private static string _status = "idle";
        private static string _outputDir = "";
        private static int _frameIndex;
        private static int _totalFrames;
        private static int _impactFrame;
        private static int _revealFrame;
        private static float _prepUntil;
        private static float _savedTimeScale = 1f;
        private static bool _timeFrozen;
        private static float _recordStartUnscaled;
        private static float _recordEndUnscaled;

        private static CelestialBody _body;
        private static PQS _pqs;
        private static Vector3d _upLocal;
        private static Vector3d _forwardLocal;
        private static Vector3d _rightLocal;
        private static Vector3d _siteLocal;
        private static Vector3d _siteDir;
        private static Vector3 _siteWorld;
        private static Vector3 _upWorld;
        private static Vector3 _forwardWorld;
        private static Vector3 _rightWorld;      // 撞击去向（水平前向），也是画面右方向
        private static Vector3 _camBaseWorld;
        private static Vector3 _trenchCenterWorld;
        private static bool _cameraAdjusted;
        private static double _groundElevation;
        private static double _yieldKt;
        private static double _asteroidMassKg;
        private static double _craterRadius;
        private static double _craterDepth;
        private static double _craterRim;
        // 斜撞击（5° 掠地）实际地形剖面尺寸
        private static double _obliqueUpLength;
        private static double _obliqueDownLength;
        private static double _obliqueLateralRadius;
        private static double _obliqueOuterRadius;
        private static double _obliqueDepth;
        private static double _obliqueRim;
        private static double _trenchCenterOffset;
        private static double _headingDeg;
        private static Vector3d _travelDirLocal;
        private static Vector3 _travelDirWorld;
        private static double _startHeight;
        private static double _camLookAngleDeg;
        private static double _camClearanceAtStart;
        private static double _camYawDeg;
        private static double _camLineClearance;
        private static double _sunElevationDeg;
        private static bool _impactTriggered;
        private static bool _rebuilt;
        private static string _impactReport = "-";
        private static string _summaryPath = "";

        // 弹坑生长动画状态
        private static ImpactEvent _impactEvent;
        private static readonly List<AnimatedQuad> AnimatedQuads = new List<AnimatedQuad>();
        private static int _animatedQuadCount;
        private static int _animatedVertexCount;
        private static double _lastMeshUpdateMs;
        private static double _totalMeshUpdateMs;
        private static int _meshUpdateFrames;

        private static string _prevPqsTargetName = "<null>";

        // 捕获渲染资源
        private static RenderTexture _rt;
        private static Texture2D _readback;
        private static Camera _captureCamera;
        private static GameObject _captureObject;

        // 视觉对象
        private static GameObject _asteroidObj;
        private static Mesh _asteroidMesh;
        private static Texture2D _asteroidTex;
        private static Material _asteroidMat;

        private static GameObject _trailObj;
        private static Mesh _trailMesh;
        private static Texture2D _trailTex;
        private static Material _trailMat;
        private static Vector3[] _trailVerts;
        private static Color[] _trailColors;
        private static Vector2[] _trailUvs;

        private static Texture2D _glowTex;
        private static Material _glowMat;
        private static QuadBatch _glowBatch;

        private static Texture2D _dustTex;
        private static Material _dustMat;
        private static QuadBatch _dustBatch;

        private static Puff[] _dustPuffs;
        private static Puff[] _hotPuffs;
        private static readonly List<DustInst> ActiveDust = new List<DustInst>();
        private static readonly Comparison<DustInst> DustComparer =
            delegate(DustInst a, DustInst b) { return b.DistSq.CompareTo(a.DistSq); };

        public static void Attach(TerrainPayload payload)
        {
            _payload = payload;
        }

        private static string F(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static double Clamp01(double v)
        {
            if (v < 0.0) return 0.0;
            if (v > 1.0) return 1.0;
            return v;
        }

        private static double ParseDouble(string[] parts, int index, double fallback)
        {
            if (parts == null || index >= parts.Length) return fallback;
            double value;
            if (double.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return value;
            }
            return fallback;
        }

        private static Vector3 ToVector3(Vector3d v)
        {
            return new Vector3((float)v.x, (float)v.y, (float)v.z);
        }

        public static string Command(string args)
        {
            string[] parts = (args ?? string.Empty).Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return "Usage: terrain.cine <start [outDir] [lat] [lon] [yieldKt] | status | abort>";
            }
            string sub = parts[0].ToLowerInvariant();
            if (sub == "start")
            {
                return Start(parts);
            }
            if (sub == "status")
            {
                return StatusString();
            }
            if (sub == "abort")
            {
                bool wasRunning = _phase == Phase.Waiting || _phase == Phase.Recording;
                Abort();
                return wasRunning ? "aborted" : "not-running";
            }
            return "ERR unknown terrain.cine subcommand: " + parts[0];
        }

        private static string StatusString()
        {
            return "phase=" + _phase +
                   " frame=" + _frameIndex + "/" + _totalFrames +
                   " impactFrame=" + _impactFrame +
                   " revealFrame=" + _revealFrame +
                   " triggered=" + _impactTriggered +
                   " rebuilt=" + _rebuilt +
                   " out=" + _outputDir +
                   " impact=[" + _impactReport + "]" +
                   " summary=" + _summaryPath +
                   " status=" + _status;
        }

        private static string Start(string[] parts)
        {
            if (_payload == null)
            {
                return "ERR cinematic not attached";
            }
            if (_phase == Phase.Waiting || _phase == Phase.Recording)
            {
                return "ERR cinematic already running: " + StatusString();
            }
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                return "ERR cinematic requires FLIGHT scene";
            }

            Vessel active = FlightGlobals.ActiveVessel;
            CelestialBody body = null;
            if (active != null && active.mainBody != null &&
                active.mainBody.pqsController != null && active.mainBody.pqsController.isActive)
            {
                body = active.mainBody;
            }
            if (body == null && FlightGlobals.Bodies != null)
            {
                for (int i = 0; i < FlightGlobals.Bodies.Count; i++)
                {
                    CelestialBody candidate = FlightGlobals.Bodies[i];
                    if (candidate == null || candidate.pqsController == null) continue;
                    if (!string.Equals(candidate.bodyName, "Kerbin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (candidate.pqsController.isActive && candidate.pqsController.isAlive)
                    {
                        body = candidate;
                    }
                    break;
                }
            }
            if (body == null) body = FlightGlobals.currentMainBody;
            if (body == null || body.pqsController == null)
            {
                return "ERR no active body with PQS";
            }
            PQS pqs = body.pqsController;
            if (!pqs.isActive)
            {
                try
                {
                    pqs.ActivateSphere();
                }
                catch (Exception e)
                {
                    return "ERR PQS activation failed: " + e.GetType().Name + ": " + e.Message;
                }
            }
            if (!pqs.isActive || !pqs.isAlive)
            {
                return "ERR PQS not active after activation";
            }

            string outDir;
            if (parts.Length > 1)
            {
                outDir = parts[1].Trim('"');
            }
            else
            {
                string root = _payload.GameRootPath;
                string parent = string.IsNullOrEmpty(root) ? null : Path.GetDirectoryName(root.TrimEnd('\\', '/'));
                outDir = string.IsNullOrEmpty(parent)
                    ? Path.Combine(Environment.CurrentDirectory, "frames-asteroid")
                    : Path.Combine(Path.Combine(parent, "terrain-lab"), "frames-asteroid");
            }
            double lat = ParseDouble(parts, 2, DefaultLat);
            double lon = ParseDouble(parts, 3, DefaultLon);
            double explicitYield = ParseDouble(parts, 4, 0.0);

            try
            {
                Directory.CreateDirectory(outDir);
                string[] oldFrames = Directory.GetFiles(outDir, "frame_*.png");
                for (int i = 0; i < oldFrames.Length; i++)
                {
                    try { File.Delete(oldFrames[i]); } catch (Exception) { }
                }
            }
            catch (Exception e)
            {
                return "ERR cannot prepare output dir: " + e.Message;
            }

            // 计算撞击点、地形高度与局部切平面坐标架
            Vector3d worldSurface = body.GetWorldSurfacePosition(lat, lon, 0.0);
            Vector3d siteDir = pqs.transform.InverseTransformPoint(worldSurface).normalized;
            double groundH = pqs.GetSurfaceHeight(siteDir);
            Vector3d siteLocal = siteDir * groundH;
            Vector3d siteWorldD = pqs.transform.TransformPoint(siteLocal);

            Vector3d upLocal = siteDir;
            Vector3d upWorldD = pqs.transform.TransformDirection(upLocal).normalized;

            // 太阳方向：让相机位于向阳侧，顺光看清撞击坑
            Vector3d toSunLocal = pqs.transform.InverseTransformDirection(
                (Planetarium.fetch.Sun.position - siteWorldD).normalized);
            double sunEl = Vector3d.Dot(toSunLocal, upLocal);
            Vector3d sunH = toSunLocal - upLocal * sunEl;
            if (sunH.sqrMagnitude < 1e-8)
            {
                sunH = Vector3d.Cross(upLocal, Vector3d.right);
                if (sunH.sqrMagnitude < 1e-8) sunH = Vector3d.Cross(upLocal, Vector3d.forward);
            }
            sunH = sunH.normalized;
            Vector3d fBase = -sunH;
            Vector3d rBase = Vector3d.Cross(upLocal, fBase).normalized;
            double yawRad = CameraYawDeg * Math.PI / 180.0;
            Vector3d fLocal = (fBase * Math.Cos(yawRad) + rBase * Math.Sin(yawRad)).normalized;
            Vector3d rLocal = Vector3d.Cross(upLocal, fLocal).normalized; // 画面右方向 = 撞击去向水平轴

            // 小行星能量 -> TNT 当量
            double massKg = (4.0 / 3.0) * Math.PI * AsteroidRadius * AsteroidRadius * AsteroidRadius * AsteroidDensity;
            double yieldFromKinetic = 0.5 * massKg * AsteroidSpeed * AsteroidSpeed / 4.184e12;
            double yieldKt = explicitYield > 0.0 ? explicitYield : yieldFromKinetic;
            double scale = Math.Pow(yieldKt / 104.0, 1.0 / 3.0);
            double craterRadius = 372.0 * scale * 0.5;
            double craterDepth = 98.5 * scale * 1.242;
            double craterRim = craterRadius * 0.192;

            // 斜撞击（5° 掠地）实际剖面参数：与 TerrainPayload.CreateObliqueEvent / EvaluateOblique 保持一致
            double angleRad = ImpactElevationDeg * Math.PI / 180.0;
            double sinA = Math.Sin(angleRad);
            double obliquity = Clamp01((0.72 - sinA) / 0.52);
            double upLength = craterRadius * (1.00 - 0.28 * obliquity);
            double downLength = craterRadius * (1.00 + 2.50 * obliquity);
            double lateralRadius = craterRadius * (1.00 - 0.12 * obliquity);
            double outerRadius = Math.Max(downLength, Math.Max(upLength, lateralRadius)) * 2.2;
            double depthRatio = craterDepth / Math.Max(craterRadius, 1e-6);
            if (depthRatio < 0.15) depthRatio = 0.15;
            if (depthRatio > 0.45) depthRatio = 0.45;
            double obliqueDepth = craterRadius * depthRatio;
            double obliqueRim = craterRadius * 0.06;
            double trenchCenterOffset = (downLength - upLength) * 0.5;

            // 轨迹：相对水平面 5° 掠地入射，从画面左侧横穿向右（沿 rLocal 方向）
            Vector3d travelDirLocal = (rLocal * Math.Cos(angleRad) - upLocal * sinA).normalized;
            double startHeight = TrajectoryRunMeters * sinA;

            // 相机看向拉长弹坑的中部，保持约 5° 视线俯角
            double pitchRad = CameraPitchDeg * Math.PI / 180.0;
            double camH = CameraDistance * Math.Tan(pitchRad);
            Vector3d targetLocal = siteLocal + rLocal * trenchCenterOffset;
            Vector3d camLocal = targetLocal - fLocal * CameraDistance + upLocal * camH;
            Vector3d camDir = camLocal.normalized;
            double camSurf = pqs.GetSurfaceHeight(camDir);
            double clearance = camLocal.magnitude - camSurf;
            bool adjusted = false;
            if (clearance < 50.0)
            {
                camLocal = camDir * (camSurf + 50.0);
                clearance = 50.0;
                adjusted = true;
            }
            double camActualClearance = clearance;
            Vector3d camWorldD = pqs.transform.TransformPoint(camLocal);
            Vector3d targetWorldD = pqs.transform.TransformPoint(targetLocal);
            Vector3d toTarget = targetLocal - camLocal;
            double toTargetUp = Vector3d.Dot(toTarget, upLocal);
            double horiz = Math.Sqrt(Math.Max(0.0, toTarget.sqrMagnitude - toTargetUp * toTargetUp));
            double lookAngle = Math.Atan2(toTargetUp, horiz) * 180.0 / Math.PI;

            // 去向方位角（0=北，90=东），与 TerrainPayload.BuildHeadingTangent 约定一致
            Vector3d bodyAxisLocal = pqs.transform.InverseTransformDirection(body.transform.up);
            Vector3d northLocal = bodyAxisLocal - siteDir * Vector3d.Dot(bodyAxisLocal, siteDir);
            if (northLocal.sqrMagnitude < 1e-10) northLocal = Vector3d.Cross(siteDir, Vector3d.up);
            if (northLocal.sqrMagnitude < 1e-10) northLocal = Vector3d.Cross(siteDir, Vector3d.forward);
            northLocal = northLocal.normalized;
            Vector3d eastLocal = Vector3d.Cross(northLocal, siteDir).normalized;
            double headingDeg = Math.Atan2(Vector3d.Dot(rLocal, eastLocal), Vector3d.Dot(rLocal, northLocal)) * 180.0 / Math.PI;
            if (headingDeg < 0.0) headingDeg += 360.0;

            // 相机到弹坑中心低角度视线通视检查
            double lineClearance = camActualClearance;
            for (int si = 1; si <= 28; si++)
            {
                double f = 0.04 + 0.94 * (si / 28.0);
                Vector3d pt = targetLocal * (1.0 - f) + camLocal * f;
                Vector3d ptDir = pt.normalized;
                double surf = pqs.GetSurfaceHeight(ptDir);
                double clr = pt.magnitude - surf;
                if (clr < lineClearance) lineClearance = clr;
            }

            // 清理旧状态
            Cleanup();

            _body = body;
            _pqs = pqs;
            _upLocal = upLocal;
            _forwardLocal = fLocal;
            _rightLocal = rLocal;
            _siteLocal = siteLocal;
            _siteDir = siteDir;
            _siteWorld = ToVector3(siteWorldD);
            _upWorld = ToVector3(upWorldD);
            _forwardWorld = pqs.transform.TransformDirection(fLocal).normalized;
            _rightWorld = pqs.transform.TransformDirection(rLocal).normalized;
            _trenchCenterWorld = ToVector3(targetWorldD);
            _camBaseWorld = ToVector3(camWorldD);
            _cameraAdjusted = adjusted;
            _groundElevation = groundH - pqs.radius;
            _yieldKt = yieldKt;
            _asteroidMassKg = massKg;
            _craterRadius = craterRadius;
            _craterDepth = craterDepth;
            _craterRim = craterRim;
            _obliqueUpLength = upLength;
            _obliqueDownLength = downLength;
            _obliqueLateralRadius = lateralRadius;
            _obliqueOuterRadius = outerRadius;
            _obliqueDepth = obliqueDepth;
            _obliqueRim = obliqueRim;
            _trenchCenterOffset = trenchCenterOffset;
            _headingDeg = headingDeg;
            _travelDirLocal = travelDirLocal;
            _travelDirWorld = pqs.transform.TransformDirection(travelDirLocal).normalized;
            _startHeight = startHeight;
            _camLookAngleDeg = lookAngle;
            _camClearanceAtStart = camActualClearance;
            _camYawDeg = CameraYawDeg;
            _camLineClearance = lineClearance;
            _sunElevationDeg = sunEl * 180.0 / Math.PI;
            _outputDir = outDir;
            _totalFrames = (int)Math.Round(DurationSeconds * Fps);
            _impactFrame = (int)Math.Round(ImpactTime * Fps);
            _revealFrame = _impactFrame + RevealDelayFrames;
            _frameIndex = 0;
            _impactTriggered = false;
            _rebuilt = false;
            _impactReport = "-";
            _summaryPath = "";
            _status = "starting";
            ClearAnimatedQuads();

            // 将 PQS 细分焦点移动到斜撞击坑中部，确保拉长的弹坑区域地形分辨率足够
            _prevPqsTargetName = pqs.target == null ? "<null>" : pqs.target.name;
            _payload.SetFocusOverride(pqs, _trenchCenterWorld + _upWorld * 60f);

            BuildPuffs(craterRadius);
            CreateVisuals();
            CreateCapture();

            _phase = Phase.Waiting;
            _prepUntil = Time.unscaledTime + (float)PrepSeconds;
            _status = "preparing-pqs";

            if (_payload != null)
            {
                _payload.LogCinematic(
                    "start out=" + _outputDir +
                    " siteLat=" + F(lat) + " siteLon=" + F(lon) +
                    " groundElev=" + F(_groundElevation) +
                    " sunElevationDeg=" + F(_sunElevationDeg) +
                    " asteroidRadius=" + F(AsteroidRadius) +
                    " asteroidMassKg=" + F(massKg) +
                    " asteroidSpeed=" + F(AsteroidSpeed) +
                    " yieldKt=" + F(yieldKt) +
                    " yieldFromKineticKt=" + F(yieldFromKinetic) +
                    " impactElevationDeg=" + F(ImpactElevationDeg) +
                    " headingDeg=" + F(headingDeg) +
                    " trajectoryRunMeters=" + F(TrajectoryRunMeters) +
                    " startHeight=" + F(startHeight) +
                    " craterRadius=" + F(craterRadius) +
                    " craterDepth=" + F(craterDepth) +
                    " craterRim=" + F(craterRim) +
                    " obliqueUpLength=" + F(upLength) +
                    " obliqueDownLength=" + F(downLength) +
                    " obliqueLateralRadius=" + F(lateralRadius) +
                    " obliqueDepth=" + F(obliqueDepth) +
                    " obliqueRim=" + F(obliqueRim) +
                    " obliqueOuterRadius=" + F(outerRadius) +
                    " trenchCenterOffset=" + F(trenchCenterOffset) +
                    " camDistance=" + F(CameraDistance) +
                    " camHeight=" + F(camH) +
                    " camLookAngleDeg=" + F(lookAngle) +
                    " camYawDeg=" + F(CameraYawDeg) +
                    " camLineClearance=" + F(lineClearance) +
                    " camAdjusted=" + adjusted +
                    " camClearance=" + F(camActualClearance) +
                    " frames=" + _totalFrames +
                    " impactFrame=" + _impactFrame +
                    " prevPqsTarget=" + _prevPqsTargetName);
            }
            return StatusString();
        }

        public static void Tick()
        {
            if (_phase == Phase.Idle || _phase == Phase.Complete || _phase == Phase.Error) return;
            if (_payload == null)
            {
                Abort();
                return;
            }
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                Abort();
                return;
            }

            if (_phase == Phase.Waiting)
            {
                if (Time.unscaledTime < _prepUntil) return;
                _savedTimeScale = Time.timeScale;
                if (_savedTimeScale <= 0f) _savedTimeScale = 1f;
                Time.timeScale = 0f;
                _timeFrozen = true;
                _phase = Phase.Recording;
                _recordStartUnscaled = Time.unscaledTime;
                _status = "recording";
                _payload.LogCinematic("recording started frames=" + _totalFrames +
                                      " fps=" + Fps + " size=" + Width + "x" + Height +
                                      " out=" + _outputDir);
            }

            if (_phase != Phase.Recording) return;
            if (_frameIndex >= _totalFrames)
            {
                Finish();
                return;
            }

            double t = _frameIndex / (double)Fps;

            if (!_impactTriggered && _frameIndex >= _impactFrame)
            {
                _impactTriggered = true;
                try
                {
                    _impactReport = _payload.CinematicTriggerImpact(
                        _body, _pqs, _siteDir, _yieldKt,
                        (float)ImpactElevationDeg, (float)_headingDeg,
                        "asteroid.impact", "asteroid", true);
                }
                catch (Exception e)
                {
                    _impactReport = "ERR " + e.GetType().Name + ": " + e.Message;
                }
                _payload.CinematicCancelRebuild(_pqs);
                _payload.LogCinematic("impact triggered frame=" + _frameIndex +
                                      " t=" + F(t) + " -> " + _impactReport);
                _impactEvent = _payload.GetLastImpactEvent(_pqs);
                CaptureAnimatedQuads(_pqs, _impactEvent);
            }

            try
            {
                // 撞击后按物理挖掘曲线逐帧改写 PQS 网格顶点，让弹坑连续生长而不是瞬间弹出
                if (_impactTriggered && _impactEvent != null)
                {
                    double since = t - ImpactTime;
                    if (since < 0.0) since = 0.0;
                    double tau = Math.Min(1.0, since / GrowDuration);
                    double growScale = 1.0 - Math.Pow(1.0 - tau, GrowPower);
                    UpdateAnimatedMesh(growScale);
                }
                UpdateScene(t);
                RenderFrame();
            }
            catch (Exception e)
            {
                _status = "render-error=" + e.GetType().Name + ": " + e.Message;
                _payload.LogCinematic(_status);
                Abort();
                return;
            }

            if (_frameIndex % 30 == 1)
            {
                _payload.LogCinematic("render progress frame=" + _frameIndex + "/" + _totalFrames);
            }
        }

        private static void Finish()
        {
            _recordEndUnscaled = Time.unscaledTime;
            // 最后一帧已到最终形态：执行一次正常 PQS 球体重建，使网格/法线/碰撞体与持久化事件完全一致
            if (_impactTriggered && _impactEvent != null && !_rebuilt && _pqs != null)
            {
                try
                {
                    UpdateAnimatedMesh(1.0);
                    double ms = _payload.RebuildPqsImmediate(_pqs, "cinematic-final");
                    _rebuilt = true;
                    _payload.LogCinematic("final PQS rebuild ms=" + F(ms) +
                                          " meshAvgMs=" + F(GetAverageMeshUpdateMs()));
                }
                catch (Exception e)
                {
                    _payload.LogCinematic("final rebuild error=" + e.GetType().Name + ": " + e.Message);
                }
            }
            WriteSummary();
            Cleanup();
            _phase = Phase.Complete;
            _status = "complete";
            if (_payload != null)
            {
                _payload.LogCinematic("complete frames=" + _frameIndex +
                                      " wallSeconds=" + F(_recordEndUnscaled - _recordStartUnscaled) +
                                      " out=" + _outputDir);
            }
        }

        public static void Abort()
        {
            if (_phase == Phase.Waiting || _phase == Phase.Recording)
            {
                _status = "aborted";
            }
            if (_impactTriggered && _impactEvent != null && !_rebuilt)
            {
                // 中止时把临时逐帧改写的网格还原回基础地形
                try { UpdateAnimatedMesh(0.0); } catch (Exception) { }
            }
            Cleanup();
            if (_phase != Phase.Complete) _phase = Phase.Idle;
        }

        private static void Cleanup()
        {
            if (_timeFrozen)
            {
                Time.timeScale = _savedTimeScale > 0f ? _savedTimeScale : 1f;
                _timeFrozen = false;
            }

            DestroyVisuals();
            ClearAnimatedQuads();

            if (_captureCamera != null)
            {
                _captureCamera.targetTexture = null;
            }
            if (_captureObject != null)
            {
                UnityEngine.Object.Destroy(_captureObject);
                _captureObject = null;
            }
            _captureCamera = null;
            if (_rt != null)
            {
                _rt.Release();
                UnityEngine.Object.Destroy(_rt);
                _rt = null;
            }
            if (_readback != null)
            {
                UnityEngine.Object.Destroy(_readback);
                _readback = null;
            }

            PQS pqs = _pqs;
            _pqs = null;
            if (pqs != null && _payload != null)
            {
                try
                {
                    _payload.ClearFocusOverride(pqs);
                }
                catch (Exception)
                {
                }
            }
        }

        private static void WriteSummary()
        {
            if (string.IsNullOrEmpty(_outputDir)) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("KspHotDev cinematic asteroid impact");
                sb.AppendLine("frames=" + _frameIndex);
                sb.AppendLine("fps=" + Fps);
                sb.AppendLine("resolution=" + Width + "x" + Height);
                sb.AppendLine("durationSeconds=" + F(DurationSeconds));
                sb.AppendLine("impactTime=" + F(ImpactTime));
                sb.AppendLine("videoDurationSeconds=" + F((double)_frameIndex / Fps));
                sb.AppendLine("body=" + (_body == null ? "-" : _body.bodyName));
                sb.AppendLine("groundElevationMeters=" + F(_groundElevation));
                sb.AppendLine("sunElevationDeg=" + F(_sunElevationDeg));
                sb.AppendLine("asteroidRadiusMeters=" + F(AsteroidRadius));
                sb.AppendLine("asteroidDensityKgM3=" + F(AsteroidDensity));
                sb.AppendLine("asteroidMassKg=" + F(_asteroidMassKg));
                sb.AppendLine("asteroidVisualSpeedMS=" + F(AsteroidSpeed));
                sb.AppendLine("yieldKt=" + F(_yieldKt));
                sb.AppendLine("impactElevationDeg=" + F(ImpactElevationDeg));
                sb.AppendLine("impactHeadingDeg=" + F(_headingDeg));
                sb.AppendLine("trajectoryRunMeters=" + F(TrajectoryRunMeters));
                sb.AppendLine("trajectoryStartHeightMeters=" + F(_startHeight));
                sb.AppendLine("craterRadiusMeters=" + F(_craterRadius));
                sb.AppendLine("craterDepthMeters=" + F(_craterDepth));
                sb.AppendLine("craterRimHeightMeters=" + F(_craterRim));
                sb.AppendLine("obliqueUpLengthMeters=" + F(_obliqueUpLength));
                sb.AppendLine("obliqueDownLengthMeters=" + F(_obliqueDownLength));
                sb.AppendLine("obliqueLateralRadiusMeters=" + F(_obliqueLateralRadius));
                sb.AppendLine("obliqueOuterRadiusMeters=" + F(_obliqueOuterRadius));
                sb.AppendLine("obliqueDepthMeters=" + F(_obliqueDepth));
                sb.AppendLine("obliqueRimHeightMeters=" + F(_obliqueRim));
                sb.AppendLine("trenchCenterOffsetMeters=" + F(_trenchCenterOffset));
                sb.AppendLine("craterFormationAnimationSeconds=" + F(GrowDuration));
                sb.AppendLine("craterFormationCurve=scale(t)=1-(1-t/T)^" + F(GrowPower));
                sb.AppendLine("craterAnimationQuads=" + _animatedQuadCount);
                sb.AppendLine("craterAnimationVertices=" + _animatedVertexCount);
                sb.AppendLine("craterAnimationAvgMeshUpdateMs=" + F(GetAverageMeshUpdateMs()));
                sb.AppendLine("cameraPitchDeg=" + F(_camLookAngleDeg));
                sb.AppendLine("cameraDistanceMeters=" + F(CameraDistance));
                sb.AppendLine("cameraYawOffsetDeg=" + F(_camYawDeg));
                sb.AppendLine("cameraLineOfSightMinClearanceMeters=" + F(_camLineClearance));
                sb.AppendLine("cameraAdjustedForTerrain=" + _cameraAdjusted);
                sb.AppendLine("cameraClearanceMeters=" + F(_camClearanceAtStart));
                sb.AppendLine("impactReport=" + _impactReport);
                sb.AppendLine("note=Physical game time frozen at Time.timeScale=0 during capture; asteroid trajectory is a deterministic scripted slow-motion visual driven by the kinetic-energy impact yield.");
                _summaryPath = Path.Combine(_outputDir, "summary.txt");
                File.WriteAllText(_summaryPath, sb.ToString());
            }
            catch (Exception)
            {
            }
        }

        // ------------------------------------------------------------------
        // 视觉对象创建 / 销毁
        // ------------------------------------------------------------------

        private static void CreateVisuals()
        {
            // 小行星岩体
            _asteroidTex = MakeRockTexture();
            _asteroidMat = CreateMaterial(
                new string[] { "KSP/Diffuse", "Legacy Shaders/Diffuse", "Standard" }, _asteroidTex);
            _asteroidMesh = BuildAsteroidMesh((float)AsteroidRadius);
            _asteroidObj = new GameObject("KspHotDevCineAsteroid");
            MeshFilter amf = _asteroidObj.AddComponent<MeshFilter>();
            amf.sharedMesh = _asteroidMesh;
            MeshRenderer amr = _asteroidObj.AddComponent<MeshRenderer>();
            amr.sharedMaterial = _asteroidMat;
            amr.receiveShadows = false;
            amr.shadowCastingMode = ShadowCastingMode.Off;

            // 尾迹丝带
            _trailTex = MakeTrailTexture();
            _trailMat = CreateMaterial(
                new string[] { "KSP/Particles/Additive", "Legacy Shaders/Particles/Additive", "Sprites/Default" }, _trailTex);
            BuildTrailMesh();
            _trailObj = new GameObject("KspHotDevCineTrail");
            MeshFilter tmf = _trailObj.AddComponent<MeshFilter>();
            tmf.sharedMesh = _trailMesh;
            MeshRenderer tmr = _trailObj.AddComponent<MeshRenderer>();
            tmr.sharedMaterial = _trailMat;
            tmr.receiveShadows = false;
            tmr.shadowCastingMode = ShadowCastingMode.Off;

            // 加色光晕/闪光/火球
            _glowTex = MakeGlowTexture();
            _glowMat = CreateMaterial(
                new string[] { "KSP/Particles/Additive", "Legacy Shaders/Particles/Additive", "Sprites/Default" }, _glowTex);
            _glowMat.renderQueue = 3100;
            _glowBatch = new QuadBatch("KspHotDevCineGlow", 96, _glowMat);

            // 尘埃
            _dustTex = MakeDustTexture();
            _dustMat = CreateMaterial(
                new string[] { "KSP/Particles/Alpha Blended", "Legacy Shaders/Particles/Alpha Blended", "Sprites/Default" }, _dustTex);
            _dustMat.renderQueue = 3050;
            _dustBatch = new QuadBatch("KspHotDevCineDust", 96, _dustMat);
        }

        private static void DestroyVisuals()
        {
            DestroyMatTexMesh(ref _asteroidObj, ref _asteroidMat, ref _asteroidMesh, ref _asteroidTex);
            DestroyMatTexMesh(ref _trailObj, ref _trailMat, ref _trailMesh, ref _trailTex);
            if (_glowBatch != null)
            {
                _glowBatch.Destroy();
                _glowBatch = null;
            }
            if (_dustBatch != null)
            {
                _dustBatch.Destroy();
                _dustBatch = null;
            }
            if (_glowMat != null) { UnityEngine.Object.Destroy(_glowMat); _glowMat = null; }
            if (_glowTex != null) { UnityEngine.Object.Destroy(_glowTex); _glowTex = null; }
            if (_dustMat != null) { UnityEngine.Object.Destroy(_dustMat); _dustMat = null; }
            if (_dustTex != null) { UnityEngine.Object.Destroy(_dustTex); _dustTex = null; }
            _trailVerts = null;
            _trailColors = null;
            _trailUvs = null;
            ActiveDust.Clear();
            _dustPuffs = null;
            _hotPuffs = null;
        }

        private static void DestroyMatTexMesh(ref GameObject go, ref Material mat, ref Mesh mesh, ref Texture2D tex)
        {
            if (go != null) { UnityEngine.Object.Destroy(go); go = null; }
            if (mat != null) { UnityEngine.Object.Destroy(mat); mat = null; }
            if (mesh != null) { UnityEngine.Object.Destroy(mesh); mesh = null; }
            if (tex != null) { UnityEngine.Object.Destroy(tex); tex = null; }
        }

        private static Material CreateMaterial(string[] shaderNames, Texture2D tex)
        {
            Shader shader = null;
            for (int i = 0; i < shaderNames.Length; i++)
            {
                shader = Shader.Find(shaderNames[i]);
                if (shader != null) break;
            }
            if (shader == null) shader = Shader.Find("Sprites/Default");
            Material mat = new Material(shader);
            mat.name = "KspHotDevCineMat";
            mat.mainTexture = tex;
            if (mat.HasProperty("_TintColor")) mat.SetColor("_TintColor", Color.white);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
            return mat;
        }

        private static void CreateCapture()
        {
            _rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            _rt.name = "KspHotDevCineCapture";
            _rt.antiAliasing = 4;
            _rt.Create();
            _readback = new Texture2D(Width, Height, TextureFormat.RGB24, false);

            Camera source = Camera.main;
            _captureObject = new GameObject("KspHotDevCineCaptureCamera");
            _captureCamera = _captureObject.AddComponent<Camera>();
            if (source != null)
            {
                _captureCamera.CopyFrom(source);
            }
            _captureCamera.enabled = false;
            _captureCamera.depth = -1000f;
            _captureCamera.fieldOfView = VerticalFov;
            _captureCamera.nearClipPlane = 0.5f;
            _captureCamera.farClipPlane = 200000f;
            _captureCamera.allowHDR = false;
            _captureCamera.allowMSAA = true;
            _captureCamera.targetTexture = _rt;
            _captureCamera.transform.position = _camBaseWorld;
            _captureCamera.transform.rotation = Quaternion.LookRotation(_trenchCenterWorld - _camBaseWorld, _upWorld);
        }

        // ------------------------------------------------------------------
        // 每帧场景更新
        // ------------------------------------------------------------------

        // ------------------------------------------------------------------
        // 弹坑逐帧生长：直接改写撞击区域 PQS 叶节点网格顶点
        // ------------------------------------------------------------------

        private static void ClearAnimatedQuads()
        {
            AnimatedQuads.Clear();
            _impactEvent = null;
            _animatedQuadCount = 0;
            _animatedVertexCount = 0;
            _lastMeshUpdateMs = 0.0;
            _totalMeshUpdateMs = 0.0;
            _meshUpdateFrames = 0;
        }

        private static double GetAverageMeshUpdateMs()
        {
            return _meshUpdateFrames > 0 ? _totalMeshUpdateMs / _meshUpdateFrames : 0.0;
        }

        private static void CaptureAnimatedQuads(PQS pqs, ImpactEvent impact)
        {
            ClearAnimatedQuads();
            if (pqs == null || impact == null) return;
            _impactEvent = impact;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            int quads = 0;
            int builtVisited = 0;
            int affectedVerts = 0;
            if (pqs.quads != null)
            {
                for (int i = 0; i < pqs.quads.Length; i++)
                {
                    CaptureQuadRecursive(pqs, pqs.quads[i], impact, ref quads, ref builtVisited, ref affectedVerts);
                }
            }
            sw.Stop();
            _animatedQuadCount = quads;
            _animatedVertexCount = affectedVerts;
            if (_payload != null)
            {
                _payload.LogCinematic("mesh-anim captured quads=" + quads +
                                      " builtVisited=" + builtVisited +
                                      " affectedVerts=" + affectedVerts +
                                      " captureMs=" + F(sw.Elapsed.TotalMilliseconds));
            }
        }

        private static void CaptureQuadRecursive(
            PQS pqs, PQ quad, ImpactEvent impact,
            ref int quads, ref int builtVisited, ref int affectedVerts)
        {
            if (quad == null) return;
            if (quad.isSubdivided && quad.subNodes != null)
            {
                for (int i = 0; i < quad.subNodes.Length; i++)
                {
                    CaptureQuadRecursive(pqs, quad.subNodes[i], impact, ref quads, ref builtVisited, ref affectedVerts);
                }
                return;
            }
            if (!quad.isBuilt || quad.mesh == null) return;
            builtVisited++;
            Vector3[] verts = quad.mesh.vertices;
            if (verts == null || verts.Length == 0) return;

            List<int> indices = null;
            List<Vector3d> dirs = null;
            List<double> radii = null;
            List<double> deltas = null;
            double dotLimit = impact.CosOuter - 1.0e-6;
            for (int j = 0; j < verts.Length; j++)
            {
                Vector3 world = quad.transform.TransformPoint(verts[j]);
                Vector3d local = pqs.transform.InverseTransformPoint(world);
                double mag = local.magnitude;
                if (mag < 1.0) continue;
                Vector3d dir = local / mag;
                double dot = dir.x * impact.DirX + dir.y * impact.DirY + dir.z * impact.DirZ;
                if (dot < dotLimit) continue;
                double delta = impact.Evaluate(pqs.radius, dir);
                if (Math.Abs(delta) < 0.002) continue;
                if (indices == null)
                {
                    indices = new List<int>();
                    dirs = new List<Vector3d>();
                    radii = new List<double>();
                    deltas = new List<double>();
                }
                indices.Add(j);
                dirs.Add(dir);
                radii.Add(mag);
                deltas.Add(delta);
            }
            if (indices == null) return;
            AnimatedQuad aq = new AnimatedQuad();
            aq.Quad = quad;
            aq.QuadTransform = quad.transform;
            aq.Mesh = quad.mesh;
            aq.BaseVerts = verts;
            aq.WorkVerts = (Vector3[])verts.Clone();
            aq.Indices = indices.ToArray();
            aq.Dirs = dirs.ToArray();
            aq.BaseRadii = radii.ToArray();
            aq.Deltas = deltas.ToArray();
            AnimatedQuads.Add(aq);
            quads++;
            affectedVerts += aq.Indices.Length;
        }

        private static void UpdateAnimatedMesh(double scale)
        {
            if (AnimatedQuads.Count == 0 || _pqs == null) return;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            for (int qi = 0; qi < AnimatedQuads.Count; qi++)
            {
                AnimatedQuad aq = AnimatedQuads[qi];
                if (aq == null || aq.Mesh == null) continue;
                Vector3[] work = aq.WorkVerts;
                int[] idx = aq.Indices;
                Vector3d[] dirs = aq.Dirs;
                double[] radii = aq.BaseRadii;
                double[] deltas = aq.Deltas;
                for (int k = 0; k < idx.Length; k++)
                {
                    double r = radii[k] + scale * deltas[k];
                    Vector3d newLocal = dirs[k] * r;
                    Vector3 newWorld = _pqs.transform.TransformPoint(newLocal);
                    work[idx[k]] = aq.QuadTransform.InverseTransformPoint(newWorld);
                }
                aq.Mesh.vertices = work;
                aq.Mesh.RecalculateNormals();
                aq.Mesh.RecalculateTangents();
                aq.Mesh.RecalculateBounds();
            }
            sw.Stop();
            _lastMeshUpdateMs = sw.Elapsed.TotalMilliseconds;
            _totalMeshUpdateMs += _lastMeshUpdateMs;
            _meshUpdateFrames++;
        }

        private static Vector3 AsteroidWorldAt(double t)
        {
            double u = t / ImpactTime;
            if (u < 0.0) u = 0.0;
            if (u > 1.0) u = 1.0;
            // 沿线性的 5° 掠地轨迹飞行，u=1 时到达撞击点
            Vector3d local = _siteLocal + _travelDirLocal * (TrajectoryRunMeters * (u - 1.0));
            return ToVector3(_pqs.transform.TransformPoint(local));
        }

        private static void UpdateScene(double t)
        {
            bool showAsteroid = t < ImpactTime - 1e-6;

            Vector3 camPos = _camBaseWorld;
            Vector3 lookTarget;
            if (showAsteroid)
            {
                lookTarget = AsteroidWorldAt(t);
            }
            else
            {
                double since = t - ImpactTime;
                // 相机固定在 5° 俯角机位，不再推近，避免前景云层与远山产生视差露出破绽
                camPos = _camBaseWorld;
                // 镜头从撞击点平滑平移到拉长弹坑中部
                double bt = Math.Min(1.0, since / 0.9);
                if (bt < 0.0) bt = 0.0;
                double be = bt * bt * (3.0 - 2.0 * bt);
                lookTarget = _siteWorld + _rightWorld * (float)(_trenchCenterOffset * be);
            }

            Vector3 dirToTarget = lookTarget - camPos;
            if (dirToTarget.sqrMagnitude < 1e-6f) dirToTarget = _forwardWorld;
            _captureCamera.transform.position = camPos;
            _captureCamera.transform.rotation = Quaternion.LookRotation(dirToTarget.normalized, _upWorld);
            Vector3 camRight = _captureCamera.transform.right;
            Vector3 camUp = _captureCamera.transform.up;

            // 小行星姿态
            if (_asteroidObj != null)
            {
                if (_asteroidObj.activeSelf != showAsteroid) _asteroidObj.SetActive(showAsteroid);
                if (_trailObj != null && _trailObj.activeSelf != showAsteroid) _trailObj.SetActive(showAsteroid);
                if (showAsteroid)
                {
                    Vector3 ap = AsteroidWorldAt(t);
                    _asteroidObj.transform.position = ap;
                    _asteroidObj.transform.rotation =
                        Quaternion.AngleAxis((float)(t * 37.0), Vector3.up) *
                        Quaternion.AngleAxis((float)(t * 61.0), new Vector3(0.55f, 0.25f, 0.8f).normalized);
                }
            }

            // 尾迹：沿 5° 掠地轨迹向后延伸
            if (showAsteroid && _trailObj != null)
            {
                double u = t / ImpactTime;
                if (u < 0.0) u = 0.0;
                if (u > 1.0) u = 1.0;
                double trailLen = Math.Min(MaxTrailLength, TrajectoryRunMeters * u);
                if (trailLen > 8.0)
                {
                    UpdateTrailMesh(AsteroidWorldAt(t), (float)trailLen, camPos);
                }
                else
                {
                    // 轨迹太短时收成零面积
                    HideTrailMesh();
                }
            }

            _glowBatch.Begin();
            _dustBatch.Begin();

            if (showAsteroid)
            {
                Vector3 ap = AsteroidWorldAt(t);
                float flick = 0.92f + 0.08f * Mathf.Sin((float)(t * 43.0));
                // 远处时适当放大火球光晕，保证小行星在超低角远景中仍清晰可见
                float gb = Mathf.Clamp(Vector3.Distance(ap, camPos) / 2500f, 1f, 2.0f);
                _glowBatch.Add(ap, camRight, camUp, 88f * gb * flick, 88f * gb * flick, new Color(1.0f, 0.55f, 0.24f, 0.70f));
                _glowBatch.Add(ap, camRight, camUp, 44f * gb * flick, 44f * gb * flick, new Color(1.0f, 0.78f, 0.44f, 0.90f));
                _glowBatch.Add(ap, camRight, camUp, 19f * Mathf.Min(gb, 1.5f), 19f * Mathf.Min(gb, 1.5f), new Color(1.0f, 1.0f, 0.92f, 1.0f));
            }

            double ts = t - ImpactTime;
            if (ts >= 0.0)
            {
                // 撞击闪光
                double fp = ts / 0.45;
                if (fp < 1.0)
                {
                    float size = 70f + 260f * (float)Math.Pow(fp, 0.55);
                    float alpha = (float)Math.Pow(1.0 - fp, 1.6);
                    Vector3 fc = _siteWorld + _upWorld * 20f;
                    _glowBatch.Add(fc, camRight, camUp, size, size, new Color(1.0f, 0.72f, 0.40f, alpha * 0.9f));
                    _glowBatch.Add(fc, camRight, camUp, size * 0.55f, size * 0.55f, new Color(1.0f, 0.96f, 0.85f, alpha));
                }

                // 火球热团
                if (_hotPuffs != null)
                {
                    for (int i = 0; i < _hotPuffs.Length; i++)
                    {
                        Puff p = _hotPuffs[i];
                        double tt = ts - p.Delay;
                        if (tt <= 0.0 || tt >= p.Life) continue;
                        double drift = p.OutSpeed * (1.0 - Math.Exp(-p.OutDrag * tt)) / p.OutDrag;
                        double baseT = p.BaseT + Math.Cos(p.Angle) * drift;
                        double baseF = p.BaseF + Math.Sin(p.Angle) * drift;
                        double height = 20.0 + p.UpSpeed * (1.0 - Math.Exp(-p.UpDrag * tt)) / p.UpDrag;
                        Vector3 center = _siteWorld + _rightWorld * (float)baseT + _forwardWorld * (float)baseF + _upWorld * (float)height;
                        float size = (float)(p.Size0 + p.Grow * tt);
                        float alpha = (float)(p.PeakAlpha * Math.Pow(1.0 - tt / p.Life, 1.6));
                        Color c = p.Tint;
                        c.a = alpha;
                        _glowBatch.Add(center, camRight, camUp, size, size, c);
                    }
                }

                // 尘埃/抛射物云团（按距相机由远到近排序）
                UpdateDust(ts, camPos, camRight, camUp);
            }

            _glowBatch.End();
            _dustBatch.End();
        }

        private static void UpdateDust(double ts, Vector3 camPos, Vector3 camRight, Vector3 camUp)
        {
            if (_dustPuffs == null) return;
            ActiveDust.Clear();
            for (int i = 0; i < _dustPuffs.Length; i++)
            {
                Puff p = _dustPuffs[i];
                double tt = ts - p.Delay;
                if (tt <= 0.0 || tt >= p.Life) continue;
                double drift = p.OutSpeed * (1.0 - Math.Exp(-p.OutDrag * tt)) / p.OutDrag;
                double baseT = p.BaseT + Math.Cos(p.Angle) * drift;
                double baseF = p.BaseF + Math.Sin(p.Angle) * drift;
                double height = 25.0 + p.UpSpeed * (1.0 - Math.Exp(-p.UpDrag * tt)) / p.UpDrag;
                Vector3 center = _siteWorld + _rightWorld * (float)baseT + _forwardWorld * (float)baseF + _upWorld * (float)height;
                DustInst inst = new DustInst();
                inst.P = p;
                inst.Tt = (float)tt;
                inst.Center = center;
                inst.DistSq = (center - camPos).sqrMagnitude;
                ActiveDust.Add(inst);
            }
            if (ActiveDust.Count == 0) return;
            ActiveDust.Sort(DustComparer);
            for (int i = 0; i < ActiveDust.Count; i++)
            {
                DustInst inst = ActiveDust[i];
                Puff p = inst.P;
                float tt = inst.Tt;
                float size = p.Size0 + p.Grow * tt;
                float fadeIn = Mathf.Clamp01(tt / 0.16f);
                float fadeOut = Mathf.Clamp01((p.Life - tt) / 1.0f);
                float alpha = p.PeakAlpha * fadeIn * fadeOut;
                if (alpha <= 0.002f) continue;
                Color c = p.Tint;
                c.a = alpha;
                _dustBatch.Add(inst.Center, camRight, camUp, size, size, c);
            }
        }

        // ------------------------------------------------------------------
        // 尾迹网格
        // ------------------------------------------------------------------

        private static void BuildTrailMesh()
        {
            _trailMesh = new Mesh();
            _trailMesh.name = "KspHotDevCineTrailMesh";
            _trailMesh.MarkDynamic();
            int vcount = (TrailSegments + 1) * 2;
            _trailVerts = new Vector3[vcount];
            _trailColors = new Color[vcount];
            _trailUvs = new Vector2[vcount];
            int[] tris = new int[TrailSegments * 6];
            for (int i = 0; i < TrailSegments; i++)
            {
                int v = i * 2;
                int t = i * 6;
                tris[t] = v;
                tris[t + 1] = v + 1;
                tris[t + 2] = v + 2;
                tris[t + 3] = v + 1;
                tris[t + 4] = v + 3;
                tris[t + 5] = v + 2;
            }
            for (int i = 0; i <= TrailSegments; i++)
            {
                float v = (float)i / TrailSegments;
                _trailUvs[i * 2] = new Vector2(0f, v);
                _trailUvs[i * 2 + 1] = new Vector2(1f, v);
                _trailColors[i * 2] = Color.white;
                _trailColors[i * 2 + 1] = Color.white;
            }
            _trailMesh.vertices = _trailVerts;
            _trailMesh.uv = _trailUvs;
            _trailMesh.colors = _trailColors;
            _trailMesh.triangles = tris;
            _trailMesh.bounds = new Bounds(Vector3.zero, new Vector3(2e7f, 2e7f, 2e7f));
        }

        private static void UpdateTrailMesh(Vector3 headWorld, float trailLen, Vector3 camPos)
        {
            Vector3 backDir = -_travelDirWorld; // 指向来路（后上方）
            Vector3 view = (headWorld - camPos).normalized;
            Vector3 side = Vector3.Cross(backDir, view);
            if (side.sqrMagnitude < 1e-6f) side = _rightWorld;
            side.Normalize();

            for (int i = 0; i <= TrailSegments; i++)
            {
                float f = (float)i / TrailSegments;
                float s = trailLen * f;
                float halfW = 16f + 110f * Mathf.Pow(f, 1.25f);
                Vector3 center = headWorld + backDir * s;
                _trailVerts[i * 2] = center - side * halfW;
                _trailVerts[i * 2 + 1] = center + side * halfW;
            }
            _trailMesh.vertices = _trailVerts;
            _trailMesh.bounds = new Bounds(Vector3.zero, new Vector3(2e7f, 2e7f, 2e7f));
        }

        private static void HideTrailMesh()
        {
            for (int i = 0; i < _trailVerts.Length; i++) _trailVerts[i] = _siteWorld;
            _trailMesh.vertices = _trailVerts;
            _trailMesh.bounds = new Bounds(Vector3.zero, new Vector3(2e7f, 2e7f, 2e7f));
        }

        // ------------------------------------------------------------------
        // 逐帧捕获
        // ------------------------------------------------------------------

        private static void RenderFrame()
        {
            if (_captureCamera == null || _rt == null)
            {
                throw new InvalidOperationException("capture resources missing");
            }
            _captureCamera.Render();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = _rt;
            _readback.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
            _readback.Apply(false, false);
            RenderTexture.active = previous;
            byte[] png = _readback.EncodeToPNG();
            string file = Path.Combine(_outputDir, "frame_" + _frameIndex.ToString("D4", CultureInfo.InvariantCulture) + ".png");
            File.WriteAllBytes(file, png);
            _frameIndex++;
        }

        // ------------------------------------------------------------------
        // 粒子参数
        // ------------------------------------------------------------------

        private static void BuildPuffs(double craterR)
        {
            System.Random rng = new System.Random(20261216);
            double up = _obliqueUpLength;
            double down = _obliqueDownLength;
            double lat = _obliqueLateralRadius;
            List<Puff> dust = new List<Puff>();

            // 沿拉长斜撞击坑两侧分布的抛射物云团
            for (int i = 0; i < 56; i++)
            {
                Puff p = new Puff();
                double side = rng.NextDouble() < 0.5 ? 1.0 : -1.0;
                p.BaseT = (float)(-up * 0.55 + rng.NextDouble() * (up * 0.55 + down * 1.02));
                p.BaseF = (float)(side * lat * (0.35 + 0.85 * rng.NextDouble()));
                p.Angle = (float)(side * Math.PI * 0.5 + (rng.NextDouble() - 0.5) * 0.9);
                p.OutSpeed = (float)(55.0 + 140.0 * rng.NextDouble());
                p.OutDrag = (float)(0.85 + 0.50 * rng.NextDouble());
                p.UpSpeed = (float)(25.0 + 95.0 * rng.NextDouble());
                p.UpDrag = (float)(0.65 + 0.45 * rng.NextDouble());
                // 抛射物沿去向依次被带起，与弹坑生长同步
                double posFrac = Clamp01((p.BaseT + up) / Math.Max(up + down, 1.0));
                p.Delay = (float)(0.02 + 0.40 * posFrac + rng.NextDouble() * 0.08);
                p.Size0 = (float)(craterR * (0.09 + 0.11 * rng.NextDouble()));
                p.Grow = (float)(craterR * (0.045 + 0.08 * rng.NextDouble()));
                p.Life = (float)(1.9 + 1.2 * rng.NextDouble());
                p.PeakAlpha = (float)(0.22 + 0.20 * rng.NextDouble());
                p.Tint = Color.Lerp(new Color(0.16f, 0.125f, 0.10f), new Color(0.32f, 0.28f, 0.23f), (float)rng.NextDouble());
                dust.Add(p);
            }

            // 沿弹坑长轴上升的尘柱
            for (int i = 0; i < 16; i++)
            {
                Puff p = new Puff();
                p.BaseT = (float)(-up * 0.35 + rng.NextDouble() * (up * 0.35 + down * 0.95));
                p.BaseF = (float)((rng.NextDouble() - 0.5) * lat * 0.75);
                p.Angle = (float)(rng.NextDouble() * Math.PI * 2.0);
                p.OutSpeed = (float)(5.0 + 22.0 * rng.NextDouble());
                p.OutDrag = 0.8f;
                p.UpSpeed = (float)(95.0 + 110.0 * rng.NextDouble());
                p.UpDrag = (float)(0.65 + 0.35 * rng.NextDouble());
                double posFrac = Clamp01((p.BaseT + up) / Math.Max(up + down, 1.0));
                p.Delay = (float)(0.05 + 0.45 * posFrac + rng.NextDouble() * 0.15);
                p.Size0 = (float)(craterR * (0.13 + 0.14 * rng.NextDouble()));
                p.Grow = (float)(craterR * (0.06 + 0.09 * rng.NextDouble()));
                p.Life = (float)(2.2 + 1.1 * rng.NextDouble());
                p.PeakAlpha = (float)(0.22 + 0.14 * rng.NextDouble());
                p.Tint = Color.Lerp(new Color(0.12f, 0.10f, 0.085f), new Color(0.30f, 0.26f, 0.22f), (float)rng.NextDouble());
                dust.Add(p);
            }

            _dustPuffs = dust.ToArray();

            // 沿撞击轨迹分布的加色火球
            List<Puff> hot = new List<Puff>();
            for (int i = 0; i < 16; i++)
            {
                Puff p = new Puff();
                p.BaseT = (float)(-up * 0.25 + rng.NextDouble() * (up * 0.25 + down * 0.70));
                p.BaseF = (float)((rng.NextDouble() - 0.5) * lat * 1.1);
                p.Angle = (float)(rng.NextDouble() * Math.PI * 2.0);
                p.OutSpeed = (float)(35.0 + 90.0 * rng.NextDouble());
                p.OutDrag = (float)(1.1 + 0.8 * rng.NextDouble());
                p.UpSpeed = (float)(55.0 + 130.0 * rng.NextDouble());
                p.UpDrag = (float)(0.9 + 0.7 * rng.NextDouble());
                double posFrac = Clamp01((p.BaseT + up) / Math.Max(up + down, 1.0));
                p.Delay = (float)(0.01 + 0.26 * posFrac + rng.NextDouble() * 0.06);
                p.Size0 = (float)(craterR * (0.08 + 0.10 * rng.NextDouble()));
                p.Grow = (float)(craterR * (0.20 + 0.24 * rng.NextDouble()));
                p.Life = (float)(0.35 + 0.42 * rng.NextDouble());
                p.PeakAlpha = 0.80f;
                p.Tint = Color.Lerp(new Color(1.0f, 0.35f, 0.10f), new Color(1.0f, 0.80f, 0.45f), (float)rng.NextDouble());
                hot.Add(p);
            }
            _hotPuffs = hot.ToArray();
        }

        // ------------------------------------------------------------------
        // 程序化网格与贴图
        // ------------------------------------------------------------------

        private static double RockLobe(Vector3 n)
        {
            double x = n.x, y = n.y, z = n.z;
            return 1.0
                + 0.16 * Math.Sin(2.3 * x + 0.7) * Math.Cos(1.9 * y - 0.4)
                + 0.10 * Math.Sin(3.7 * z + 1.3)
                + 0.06 * Math.Sin(5.1 * x + 2.1) * Math.Sin(4.3 * y + 0.9)
                + 0.04 * Math.Cos(7.3 * z - 1.7);
        }

        private static int Midpoint(int a, int b, List<Vector3> verts, Dictionary<long, int> cache)
        {
            long key = ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
            int index;
            if (cache.TryGetValue(key, out index)) return index;
            Vector3 mid = ((verts[a] + verts[b]) * 0.5f).normalized;
            index = verts.Count;
            verts.Add(mid);
            cache[key] = index;
            return index;
        }

        private static Mesh BuildAsteroidMesh(float radius)
        {
            const float phi = 1.61803398875f;
            Vector3[] baseVerts =
            {
                new Vector3(-1, phi, 0), new Vector3(1, phi, 0),
                new Vector3(-1, -phi, 0), new Vector3(1, -phi, 0),
                new Vector3(0, -1, phi), new Vector3(0, 1, phi),
                new Vector3(0, -1, -phi), new Vector3(0, 1, -phi),
                new Vector3(phi, 0, -1), new Vector3(phi, 0, 1),
                new Vector3(-phi, 0, -1), new Vector3(-phi, 0, 1)
            };
            int[] baseFaces =
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11,
                1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9,
                4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1
            };
            List<Vector3> verts = new List<Vector3>(baseVerts.Length);
            for (int i = 0; i < baseVerts.Length; i++) verts.Add(baseVerts[i].normalized);
            List<int> faces = new List<int>(baseFaces);

            for (int s = 0; s < 3; s++)
            {
                Dictionary<long, int> cache = new Dictionary<long, int>();
                List<int> next = new List<int>(faces.Count * 4);
                for (int i = 0; i < faces.Count; i += 3)
                {
                    int a = faces[i];
                    int b = faces[i + 1];
                    int c = faces[i + 2];
                    int ab = Midpoint(a, b, verts, cache);
                    int bc = Midpoint(b, c, verts, cache);
                    int ca = Midpoint(c, a, verts, cache);
                    next.Add(a); next.Add(ab); next.Add(ca);
                    next.Add(b); next.Add(bc); next.Add(ab);
                    next.Add(c); next.Add(ca); next.Add(bc);
                    next.Add(ab); next.Add(bc); next.Add(ca);
                }
                faces = next;
            }

            Vector3[] outVerts = new Vector3[verts.Count];
            Vector2[] uvs = new Vector2[verts.Count];
            for (int i = 0; i < verts.Count; i++)
            {
                Vector3 n = verts[i].normalized;
                double lobe = RockLobe(n);
                Vector3 p = n * (float)lobe;
                p = new Vector3(p.x * 1.0f, p.y * 0.82f, p.z * 0.92f) * radius;
                outVerts[i] = p;
                float u = 0.5f + Mathf.Atan2(n.z, n.x) / (2f * Mathf.PI);
                float v = 0.5f + Mathf.Asin(Mathf.Clamp(n.y, -1f, 1f)) / Mathf.PI;
                uvs[i] = new Vector2(u, v);
            }

            // 保证三角面朝外
            double outward = 0.0;
            for (int i = 0; i < faces.Count; i += 3)
            {
                Vector3 v0 = outVerts[faces[i]];
                Vector3 v1 = outVerts[faces[i + 1]];
                Vector3 v2 = outVerts[faces[i + 2]];
                Vector3 nrm = Vector3.Cross(v1 - v0, v2 - v0);
                outward += Vector3.Dot(nrm, (v0 + v1 + v2) / 3f);
            }
            if (outward < 0.0)
            {
                for (int i = 0; i < faces.Count; i += 3)
                {
                    int tmp = faces[i + 1];
                    faces[i + 1] = faces[i + 2];
                    faces[i + 2] = tmp;
                }
            }

            Mesh mesh = new Mesh();
            mesh.name = "KspHotDevCineAsteroidMesh";
            mesh.vertices = outVerts;
            mesh.uv = uvs;
            mesh.triangles = faces.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Texture2D MakeRockTexture()
        {
            const int size = 256;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.name = "KspHotDevCineRockTex";
            Color[] px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float fy = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float fx = (float)x / size;
                    float n1 = Mathf.PerlinNoise(fx * 4.2f + 11f, fy * 4.2f + 7f);
                    float n2 = Mathf.PerlinNoise(fx * 11.0f + 3f, fy * 11.0f + 19f);
                    float n3 = Mathf.PerlinNoise(fx * 25.0f + 31f, fy * 25.0f + 5f);
                    float v = 0.46f + 0.30f * n1 + 0.16f * n2 + 0.08f * n3;
                    if (n2 < 0.31f) v *= 0.74f;
                    px[y * size + x] = new Color(Mathf.Clamp01(v * 1.05f), Mathf.Clamp01(v * 0.97f), Mathf.Clamp01(v * 0.88f), 1f);
                }
            }
            tex.SetPixels(px);
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeGlowTexture()
        {
            const int size = 128;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.name = "KspHotDevCineGlowTex";
            Color[] px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = ((y + 0.5f) / size) * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float dx = ((x + 0.5f) / size) * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = r >= 1f ? 0f : Mathf.Pow(1f - r, 2.3f);
                    float core = r >= 1f ? 0f : Mathf.Pow(1f - r, 4.8f);
                    px[y * size + x] = new Color(
                        1f,
                        Mathf.Lerp(0.44f, 0.92f, core),
                        Mathf.Lerp(0.14f, 0.68f, core),
                        a);
                }
            }
            tex.SetPixels(px);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeDustTexture()
        {
            const int size = 128;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.name = "KspHotDevCineDustTex";
            Color[] px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = ((y + 0.5f) / size) * 2f - 1f;
                for (int x = 0; x < size; x++)
                {
                    float dx = ((x + 0.5f) / size) * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a;
                    if (r >= 1f)
                    {
                        a = 0f;
                    }
                    else
                    {
                        float fell = Mathf.Pow(1f - r, 1.35f);
                        float n = Mathf.PerlinNoise(dx * 2.6f + 21f, dy * 2.6f + 51f) * 0.6f +
                                  Mathf.PerlinNoise(dx * 5.7f + 7f, dy * 5.7f + 13f) * 0.4f;
                        a = Mathf.Clamp01(fell * (0.35f + 0.85f * n));
                    }
                    px[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(px);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.Apply(false, false);
            return tex;
        }

        private static Texture2D MakeTrailTexture()
        {
            const int w = 64;
            const int h = 256;
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.name = "KspHotDevCineTrailTex";
            Color[] px = new Color[w * h];
            for (int y = 0; y < h; y++)
            {
                float f = (float)y / (h - 1); // 0=头部(亮)，1=尾部(淡)
                float fade = Mathf.Pow(1f - f, 1.55f);
                for (int x = 0; x < w; x++)
                {
                    float u = ((float)x / (w - 1)) * 2f - 1f;
                    float edge = Mathf.Exp(-u * u * 3.2f);
                    float noise = 0.65f + 0.35f * Mathf.PerlinNoise(x * 0.09f + 5f, y * 0.025f + 9f);
                    float a = Mathf.Clamp01(edge * fade * noise);
                    px[y * w + x] = new Color(
                        Mathf.Lerp(0.95f, 0.85f, f),
                        Mathf.Lerp(0.62f, 0.22f, f),
                        Mathf.Lerp(0.28f, 0.05f, f),
                        a);
                }
            }
            tex.SetPixels(px);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.Apply(false, false);
            return tex;
        }
    }
}
