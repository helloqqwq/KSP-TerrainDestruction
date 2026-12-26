using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 地形破坏核心：解析弹坑高度场 + KSP PQS 高度注入。
    /// 持久化数据由独立模组的 TerrainScenario / TerrainContext 通过存档 ConfigNode 管理。
    ///
    /// 设计约束：
    /// - 基础地形从不修改；恢复只需删除撞击事件并重建受影响的 PQS 球体。
    /// - 高度叠加在所有原版 PQS 高度修改之后的 Harmony 后置补丁里。
    /// - 同一份高度同时驱动 PQS 渲染网格与地形碰撞体。
    /// </summary>
    public sealed class TerrainPayload
    {
        private const string DataKey = "terrain";
        private const float RebuildDelaySeconds = 0.5f;
        private const double DefaultDepthRatio = 0.25;
        private const double DefaultRadius = 25.0;
        private const double DefaultDistance = 30.0;

        private sealed class BodyState
        {
            public string Name;
            public CelestialBody Body;
            public PQS Pqs;
            public double Radius;
            public List<ImpactEvent> Impacts;
        }

        private sealed class MeshProbeStats
        {
            public int LeafQuads;
            public int BuiltQuads;
            public int Samples;
            public int CenterSamples;
            public double MinDiff = double.MaxValue;
            public double MaxDiff = double.MinValue;
            public double SumAbsDiff;
            public double CenterMinDiff = double.MaxValue;
            public double CenterMaxDiff = double.MinValue;
            public double CenterSumAbsDiff;
        }

        private static TerrainPayload _active;
        private static bool _bypassDeformation;

        private TerrainContext _context;
        private Harmony _harmony;
        private TerrainData _data;
        private Dictionary<PQS, BodyState> _byPqs = new Dictionary<PQS, BodyState>();

        private bool _cacheBuilt;
        private float _nextCacheAttempt;
        private long _seenScenarioRevision;

        private readonly Dictionary<PQS, float> _pendingRebuilds = new Dictionary<PQS, float>();
        private int _rebuildCount;
        private double _lastRebuildMs = -1.0;
        private string _lastError = string.Empty;

        private PQS _focusPqs;
        private Transform _focusPreviousTarget;
        private GameObject _focusObject;
        private CraterVisualSystem _visuals;
        private string _lastDamageReport = string.Empty;
        private float _nextVisualSyncAttempt;

        internal void Initialize(TerrainContext context)
        {
            _context = context;
            _active = this;

            SetupHarmony();
            LoadFromStore();
            RegisterCommands();

            // 放弃流体海面/自定义覆盖渲染，完全交还原生 PQS + Scatterer；水只做连通性计算。
            _visuals = null;
            SceneDiagnostics.RepairSession("");
            TerrainExplosionApi.Handler = HandleExternalExplosion;
            BdaBridge.Reset();
            BdaBridge.Initialize(_harmony, LogMessage);
            VesselImpactSystem.Initialize(this);
            CinematicSystem.Attach(this);

            GameEvents.onFlightReady.Add(OnFlightReady);
            GameEvents.onLevelWasLoadedGUIReady.Add(OnLevelWasLoadedGUIReady);

            RefreshBodyCache();
            context.Log("terrain payload initialized; impacts=" + _data.TotalImpactCount() +
                        " generation=" + context.Generation);

        }

        private void SetupHarmony()
        {
            _harmony = new Harmony(_context.HarmonyId);

            MethodInfo heightTarget = AccessTools.Method(
                typeof(PQS),
                "Mod_OnVertexBuildHeight",
                new Type[] { typeof(PQS.VertexBuildData), typeof(bool) });
            MethodInfo heightPostfix = typeof(TerrainPayload).GetMethod(
                "PqsHeightPostfix",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (heightTarget == null || heightPostfix == null)
            {
                throw new InvalidOperationException("PQS.Mod_OnVertexBuildHeight patch target was not found.");
            }

            _harmony.Patch(heightTarget, postfix: new HarmonyMethod(heightPostfix));

            // 真实载具触地检测：挂接 Part.HandleCollision(Collision) 前缀。
            MethodInfo collisionTarget = AccessTools.Method(
                typeof(Part),
                "HandleCollision",
                new Type[] { typeof(Collision) });
            MethodInfo collisionPrefix = typeof(VesselImpactSystem).GetMethod(
                "PartCollisionPrefix",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (collisionTarget != null && collisionPrefix != null)
            {
                _harmony.Patch(collisionTarget, prefix: new HarmonyMethod(collisionPrefix));
            }
            // 高速撞击偶尔会穿透 PQS 碰撞网格，KSP 会在 Vessel.CheckKill 里按“崩穿地形”直接销毁载具。
            MethodInfo checkKillTarget = AccessTools.Method(typeof(Vessel), "CheckKill", Type.EmptyTypes);
            MethodInfo checkKillPrefix = typeof(VesselImpactSystem).GetMethod(
                "VesselCheckKillPrefix",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (checkKillTarget != null && checkKillPrefix != null)
            {
                _harmony.Patch(checkKillTarget, prefix: new HarmonyMethod(checkKillPrefix));
                LogMessage("[vessel-impact] CheckKill patch applied");
            }
            else
            {
                LogMessage("[vessel-impact] CheckKill patch target missing target=" + (checkKillTarget != null) + " prefix=" + (checkKillPrefix != null));
            }

            // 聚焦覆盖：原版 PQSMod_CelestialBodyTransform 每帧把 PQS.target 重置为活动载具，
            // 导致远离飞船的撞击点无法细分。聚焦期间跳过其 OnPreUpdate，并在 OnSphereStart 后写回聚焦目标。
            MethodInfo cbPreTarget = AccessTools.Method(typeof(PQSMod_CelestialBodyTransform), "OnPreUpdate");
            MethodInfo cbPrePrefix = typeof(TerrainPayload).GetMethod("PqsCbPreUpdatePrefix", BindingFlags.Static | BindingFlags.NonPublic);
            if (cbPreTarget != null && cbPrePrefix != null)
            {
                _harmony.Patch(cbPreTarget, prefix: new HarmonyMethod(cbPrePrefix));
            }
            MethodInfo cbStartTarget = AccessTools.Method(typeof(PQSMod_CelestialBodyTransform), "OnSphereStart");
            MethodInfo cbStartPostfix = typeof(TerrainPayload).GetMethod("PqsCbSphereStartPostfix", BindingFlags.Static | BindingFlags.NonPublic);
            if (cbStartTarget != null && cbStartPostfix != null)
            {
                _harmony.Patch(cbStartTarget, postfix: new HarmonyMethod(cbStartPostfix));
            }

        }

        private static bool PqsCbPreUpdatePrefix(PQSMod_CelestialBodyTransform __instance)
        {
            TerrainPayload active = _active;
            if (active == null || __instance == null) return true;
            PQS sphere = __instance.sphere;
            if (sphere != null && active._focusPqs == sphere && active._focusObject != null)
            {
                // 聚焦覆盖期间保持我们自己的 PQS 目标，不让原版改写回活动载具。
                if (sphere.target != active._focusObject.transform)
                {
                    sphere.SetTarget(active._focusObject.transform);
                }
                return false;
            }
            return true;
        }

        private static void PqsCbSphereStartPostfix(PQSMod_CelestialBodyTransform __instance)
        {
            TerrainPayload active = _active;
            if (active == null || __instance == null) return;
            PQS sphere = __instance.sphere;
            if (sphere != null && active._focusPqs == sphere && active._focusObject != null)
            {
                sphere.SetTarget(active._focusObject.transform);
                sphere.isAlive = true;
            }
        }

        private static void PqsHeightPostfix(PQS __instance, PQS.VertexBuildData data)
        {
            TerrainPayload active = _active;
            if (active != null)
            {
                active.ApplyHeight(__instance, data);
            }
        }

        private void ApplyHeight(PQS pqs, PQS.VertexBuildData data)
        {
            if (_bypassDeformation || pqs == null || data == null)
            {
                return;
            }

            if (!_cacheBuilt && !EnsureBodyCache())
            {
                return;
            }

            BodyState state;
            if (!_byPqs.TryGetValue(pqs, out state))
            {
                return;
            }

            List<ImpactEvent> impacts = state.Impacts;
            int count = impacts.Count;
            if (count == 0)
            {
                return;
            }

            Vector3d direction = data.directionFromCenter;
            double baseHeight = data.vertHeight;
            double delta = 0.0;
            bool keepDry = false;
            for (int i = 0; i < count; i++)
            {
                delta += impacts[i].Evaluate(state.Radius, direction);
                if (impacts[i].KeepAboveSea) keepDry = true;
            }

            if (delta != 0.0)
            {
                data.vertHeight += delta;
            }
            // 不与海连通的内陆弹坑：若原本是陆地，则坑底不降到海平面以下，避免原版海面灌入。
            if (keepDry && delta < 0.0 && baseHeight >= state.Radius)
            {
                double minHeight = state.Radius + 0.5;
                if (data.vertHeight < minHeight)
                {
                    data.vertHeight = minHeight;
                }
            }
        }

        private void RegisterCommands()
        {
            _context.RegisterCommand("terrain.status", CommandStatus);
            _context.RegisterCommand("terrain.impact", CommandImpact);
            _context.RegisterCommand("terrain.oblique", CommandOblique);
            _context.RegisterCommand("terrain.obliqueat", CommandObliqueAt);
            _context.RegisterCommand("terrain.tsar", CommandTsar);
            _context.RegisterCommand("terrain.tsarat", CommandTsarAt);
            _context.RegisterCommand("terrain.impactat", CommandImpactAt);
            _context.RegisterCommand("terrain.heightat", CommandHeightAt);
            _context.RegisterCommand("terrain.list", CommandList);
            _context.RegisterCommand("terrain.restore", CommandRestore);
            _context.RegisterCommand("terrain.rebuild", CommandRebuild);
            _context.RegisterCommand("terrain.screenshot", CommandScreenshot);
            _context.RegisterCommand("terrain.meshprobe", CommandMeshProbe);
            _context.RegisterCommand("terrain.focusat", CommandFocusAt);
            _context.RegisterCommand("terrain.unfocus", CommandUnfocus);
            _context.RegisterCommand("terrain.explode", CommandExplode);
            _context.RegisterCommand("terrain.explodeat", CommandExplodeAt);
            _context.RegisterCommand("terrain.apiexplode", CommandApiExplode);
            _context.RegisterCommand("terrain.waterstep", CommandWaterStep);
            _context.RegisterCommand("terrain.waterinfo", CommandWaterInfo);
            _context.RegisterCommand("terrain.debugvisual", CommandDebugVisual);
            _context.RegisterCommand("terrain.repair", CommandRepair);
            _context.RegisterCommand("terrain.bdaprobe", CommandBdaProbe);
            _context.RegisterCommand("terrain.bdatest", CommandBdaTest);
            _context.RegisterCommand("terrain.damage", CommandDamage);
            _context.RegisterCommand("terrain.vesselimpacts", CommandVesselImpacts);
            _context.RegisterCommand("terrain.cine", CinematicSystem.Command);
            _context.RegisterCommand("diag.buildings", SceneDiagnostics.Buildings);
            _context.RegisterCommand("diag.demolish", SceneDiagnostics.TestDemolish);
            _context.RegisterCommand("diag.demolishall", SceneDiagnostics.DemolishAll);
            _context.RegisterCommand("terrain.repaircamera", SceneDiagnostics.RepairSession);
            _context.RegisterCommand("terrain.reloadcamera", SceneDiagnostics.RepairSession);
            _context.RegisterCommand("diag.explodevessels", SceneDiagnostics.ExplodeVessels);
            _context.RegisterCommand("diag.ocean", SceneDiagnostics.Ocean);
            _context.RegisterCommand("diag.shaders", SceneDiagnostics.Shaders);
            _context.RegisterCommand("diag.camera", SceneDiagnostics.Camera);
            _context.RegisterCommand("diag.vessel", SceneDiagnostics.VesselParts);
            _context.RegisterCommand("diag.vessels", SceneDiagnostics.Vessels);
            _context.RegisterCommand("vessel.focus", SceneDiagnostics.FocusVessel);
            _context.RegisterCommand("vessel.kick", SceneDiagnostics.KickVessel);
            _context.RegisterCommand("asteroid.spawn", SceneDiagnostics.SpawnAsteroid);
            _context.RegisterCommand("diag.terrain", SceneDiagnostics.Terrain);
            _context.RegisterCommand("diag.pqs", SceneDiagnostics.PqsState);

            _context.RegisterCommand("test.save", CommandTestSave);
            _context.RegisterCommand("test.quicksave", CommandTestQuickSave);
            _context.RegisterCommand("test.quickload", CommandTestQuickLoad);
            _context.RegisterCommand("test.shift", CommandTestShift);
            _context.RegisterCommand("test.menu", CommandTestMenu);
            _context.RegisterCommand("test.loadflight", CommandTestLoadFlight);
        }

        private void LoadFromStore()
        {
            _data = TerrainData.FromNode(_context.LoadScenarioData(DataKey));
            _seenScenarioRevision = _context.ScenarioRevision;
            InvalidateBodyCache();
        }

        private void InvalidateBodyCache()
        {
            _byPqs = new Dictionary<PQS, BodyState>();
            _cacheBuilt = false;
            _nextCacheAttempt = 0f;
            _pendingRebuilds.Clear();
        }

        private bool EnsureBodyCache()
        {
            if (_cacheBuilt)
            {
                return true;
            }

            if (Time.unscaledTime < _nextCacheAttempt)
            {
                return false;
            }

            _nextCacheAttempt = Time.unscaledTime + 0.25f;
            return RefreshBodyCache();
        }

        private bool RefreshBodyCache()
        {
            List<CelestialBody> bodies;
            try
            {
                bodies = FlightGlobals.Bodies;
            }
            catch
            {
                bodies = null;
            }

            if (bodies == null)
            {
                _cacheBuilt = false;
                return false;
            }

            Dictionary<PQS, BodyState> map = new Dictionary<PQS, BodyState>();
            for (int i = 0; i < bodies.Count; i++)
            {
                CelestialBody body = bodies[i];
                if (body == null || body.pqsController == null)
                {
                    continue;
                }

                PQS pqs = body.pqsController;
                if (map.ContainsKey(pqs))
                {
                    continue;
                }

                List<ImpactEvent> impacts;
                if (!_data.Bodies.TryGetValue(body.bodyName, out impacts))
                {
                    impacts = new List<ImpactEvent>();
                }

                double radius = pqs.radius > 0.0 ? pqs.radius : body.Radius;
                for (int j = 0; j < impacts.Count; j++)
                {
                    impacts[j].RecalculateCulling(radius);
                }

                map[pqs] = new BodyState
                {
                    Name = body.bodyName,
                    Body = body,
                    Pqs = pqs,
                    Radius = radius,
                    Impacts = impacts
                };
            }

            _byPqs = map;
            _cacheBuilt = map.Count > 0;
            return _cacheBuilt;
        }

        private BodyState GetState(PQS pqs)
        {
            if (pqs == null)
            {
                return null;
            }

            if (!_cacheBuilt && !EnsureBodyCache())
            {
                return null;
            }

            BodyState state;
            return _byPqs.TryGetValue(pqs, out state) ? state : null;
        }

        private BodyState GetState(CelestialBody body)
        {
            if (body == null)
            {
                return null;
            }
            return GetState(body.pqsController);
        }

        private CelestialBody FindBody(string bodyName)
        {
            List<CelestialBody> bodies;
            try
            {
                bodies = FlightGlobals.Bodies;
            }
            catch
            {
                bodies = null;
            }

            if (bodies == null)
            {
                return null;
            }

            for (int i = 0; i < bodies.Count; i++)
            {
                if (bodies[i] != null &&
                    string.Equals(bodies[i].bodyName, bodyName, StringComparison.OrdinalIgnoreCase))
                {
                    return bodies[i];
                }
            }
            return null;
        }

        private static double GetBaseHeight(PQS pqs, Vector3d direction)
        {
            bool previous = _bypassDeformation;
            _bypassDeformation = true;
            try
            {
                return pqs.GetSurfaceHeight(direction);
            }
            finally
            {
                _bypassDeformation = previous;
            }
        }

        private void Persist()
        {
            _context.SaveScenarioData(DataKey, _data.ToNode());
        }

        private double GetTime()
        {
            try
            {
                return Planetarium.GetUniversalTime();
            }
            catch
            {
                return 0.0;
            }
        }

        private ImpactEvent AddImpact(
            BodyState state,
            double radius,
            double depthRatio,
            Vector3d direction,
            out double beforeHeight,
            out double afterHeight)
        {
            Vector3d normalized = direction.normalized;
            ImpactEvent impact = new ImpactEvent
            {
                Shape = ImpactEvent.ShapeCircular,
                DirX = normalized.x,
                DirY = normalized.y,
                DirZ = normalized.z,
                Radius = radius,
                Depth = radius * depthRatio,
                RimHeight = radius * 0.05,
                OuterRadius = radius * 2.0,
                ProfilePower = 2.0,
                RimCenter = 1.12,
                RimWidth = 0.16,
                Source = "terrain.impact"
            };
            return AddImpactEvent(state, impact, out beforeHeight, out afterHeight);
        }

        private ImpactEvent AddImpactEvent(
            BodyState state,
            ImpactEvent impact,
            out double beforeHeight,
            out double afterHeight,
            bool applyBlastDamage = true)
        {
            if (state == null || state.Pqs == null)
            {
                throw new InvalidOperationException("No loaded PQS state for the target body.");
            }

            Vector3d normalized = new Vector3d(impact.DirX, impact.DirY, impact.DirZ).normalized;
            impact.DirX = normalized.x;
            impact.DirY = normalized.y;
            impact.DirZ = normalized.z;

            PQS pqs = state.Pqs;
            beforeHeight = pqs.GetSurfaceHeight(normalized);

            impact.Id = _data.NextId++;
            impact.Time = GetTime();
            impact.RecalculateCulling(state.Radius);

            bool connectedToSea = ComputeOceanConnection(state, impact);
            impact.KeepAboveSea = !connectedToSea;
            LogMessage("ocean connectivity id=" + impact.Id + " radius=" + F(impact.Radius) +
                       " connected=" + connectedToSea + " keepAboveSea=" + impact.KeepAboveSea);
            state.Impacts.Add(impact);
            _data.Bodies[state.Name] = state.Impacts;

            afterHeight = pqs.GetSurfaceHeight(normalized);

            if (applyBlastDamage)
            {
                try
                {
                    _lastDamageReport = BlastDamage.Apply(state.Body, state.Pqs, impact);
                }
                catch (Exception e)
                {
                    _lastDamageReport = "damage-error=" + e.GetType().Name + ": " + e.Message;
                    LogMessage("blast damage failed id=" + impact.Id + ": " + e.Message);
                }
            }
            else
            {
                _lastDamageReport = "skipped(by request)";
            }
            if (!string.IsNullOrEmpty(_lastDamageReport))
            {
                LogMessage("blast damage id=" + impact.Id + " -> " + _lastDamageReport);
            }

            if (_visuals != null)
            {
                _visuals.Add(state.Pqs, state.Name, state.Radius, state.Impacts, impact);
            }

            Persist();
            ScheduleRebuild(state.Pqs, RebuildDelaySeconds);
            return impact;
        }

        private string CommandImpact(string args)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null)
            {
                throw new InvalidOperationException("No active vessel; load a flight scene first.");
            }

            string[] parts = SplitArguments(args);
            double radius = ParseDouble(parts, 0, DefaultRadius);
            double distance = ParseDouble(parts, 1, DefaultDistance);
            double depthRatio = ParseDouble(parts, 2, DefaultDepthRatio);
            ValidateImpact(radius, depthRatio);
            if (distance < 0.0)
            {
                throw new InvalidOperationException("Distance must be non-negative.");
            }

            CelestialBody body = vessel.mainBody;
            PQS pqs = body == null ? null : body.pqsController;
            if (pqs == null)
            {
                throw new InvalidOperationException("Active vessel has no terrain PQS.");
            }

            BodyState state = GetState(pqs);
            if (state == null)
            {
                throw new InvalidOperationException("PQS cache does not contain the active body.");
            }

            Vector3d up = pqs.transform.InverseTransformPoint(vessel.GetWorldPos3D()).normalized;
            Vector3d forward = pqs.transform.InverseTransformDirection(vessel.transform.forward);
            Vector3d tangent = forward - up * Vector3d.Dot(forward, up);
            if (tangent.sqrMagnitude < 1e-12)
            {
                tangent = Vector3d.Cross(up, Vector3d.up);
            }
            if (tangent.sqrMagnitude < 1e-12)
            {
                tangent = Vector3d.Cross(up, Vector3d.forward);
            }
            tangent = tangent.normalized;

            double angle = distance / Math.Max(pqs.radius, 1.0);
            Vector3d direction = (up * Math.Cos(angle) + tangent * Math.Sin(angle)).normalized;

            double before;
            double after;
            ImpactEvent impact = AddImpact(state, radius, depthRatio, direction, out before, out after);

            double lat;
            double lon;
            DirectionToLatLon(body, pqs, direction, out lat, out lon);
            return "id=" + impact.Id +
                   " body=" + body.bodyName +
                   " radius=" + F(radius) +
                   " depth=" + F(impact.Depth) +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " delta=" + F(after - before) +
                   " distance=" + F(distance) +
                   " rebuild=scheduled";
        }

        private static void GetVesselSurfaceFrame(Vessel vessel, PQS pqs, out Vector3d up, out Vector3d forwardTangent)
        {
            up = pqs.transform.InverseTransformPoint(vessel.GetWorldPos3D()).normalized;
            Vector3d forward = pqs.transform.InverseTransformDirection(vessel.transform.forward);
            Vector3d tangent = forward - up * Vector3d.Dot(forward, up);
            if (tangent.sqrMagnitude < 1e-12)
            {
                tangent = Vector3d.Cross(up, Vector3d.up);
            }
            if (tangent.sqrMagnitude < 1e-12)
            {
                tangent = Vector3d.Cross(up, Vector3d.forward);
            }
            forwardTangent = tangent.normalized;
        }

        private static Vector3d DirectionAtDistance(PQS pqs, Vector3d up, Vector3d tangent, double distance)
        {
            double angle = distance / Math.Max(pqs.radius, 1.0);
            return (up * Math.Cos(angle) + tangent * Math.Sin(angle)).normalized;
        }

        private static double Clamp01(double v)
        {
            return v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);
        }

        // 12° 等低角度斜撞击：沿来向拉长的非对称坑，使用 web 原型的斜撞击几何关系。
        private string CommandOblique(string args)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null)
            {
                throw new InvalidOperationException("No active vessel; load a flight scene first.");
            }

            string[] parts = SplitArguments(args);
            double radius = ParseDouble(parts, 0, 300.0);
            double distance = ParseDouble(parts, 1, DefaultDistance);
            double depthRatio = ParseDouble(parts, 2, DefaultDepthRatio);
            double angleDeg = ParseDouble(parts, 3, 12.0);
            ValidateImpact(radius, depthRatio);
            if (distance < 0.0)
            {
                throw new InvalidOperationException("Distance must be non-negative.");
            }
            if (angleDeg < 1.0 || angleDeg > 90.0)
            {
                throw new InvalidOperationException("Impact angle must be between 1 and 90 degrees.");
            }

            CelestialBody body = vessel.mainBody;
            PQS pqs = body == null ? null : body.pqsController;
            if (pqs == null)
            {
                throw new InvalidOperationException("Active vessel has no terrain PQS.");
            }
            BodyState state = GetState(pqs);
            if (state == null)
            {
                throw new InvalidOperationException("PQS cache does not contain the active body.");
            }

            Vector3d up;
            Vector3d tangent;
            GetVesselSurfaceFrame(vessel, pqs, out up, out tangent);
            Vector3d direction = DirectionAtDistance(pqs, up, tangent, distance);

            Vector3d forwardLocal = pqs.transform.InverseTransformDirection(vessel.transform.forward);
            Vector3d axisS = forwardLocal - direction * Vector3d.Dot(forwardLocal, direction);
            if (axisS.sqrMagnitude < 1e-12)
            {
                axisS = tangent - direction * Vector3d.Dot(tangent, direction);
            }
            axisS = axisS.normalized;
            Vector3d axisQ = Vector3d.Cross(direction, axisS).normalized;

            double sinA = Math.Sin(angleDeg * Math.PI / 180.0);
            double obliquity = Clamp01((0.72 - sinA) / 0.52);
            double upLength = radius * (1.00 - 0.28 * obliquity);
            double downLength = radius * (1.00 + 2.50 * obliquity);
            double lateralRadius = radius * (1.00 - 0.12 * obliquity);
            double outerRadius = Math.Max(downLength, Math.Max(upLength, lateralRadius)) * 2.2;

            ImpactEvent impact = new ImpactEvent
            {
                Shape = ImpactEvent.ShapeOblique,
                DirX = direction.x,
                DirY = direction.y,
                DirZ = direction.z,
                AxisSx = axisS.x,
                AxisSy = axisS.y,
                AxisSz = axisS.z,
                AxisQx = axisQ.x,
                AxisQy = axisQ.y,
                AxisQz = axisQ.z,
                Radius = radius,
                Depth = radius * depthRatio,
                RimHeight = radius * 0.06,
                OuterRadius = outerRadius,
                ProfilePower = 0.62,
                RimCenter = 1.12,
                RimWidth = 0.16,
                UpLength = upLength,
                DownLength = downLength,
                LateralRadius = lateralRadius,
                Obliquity = obliquity,
                Source = "terrain.oblique"
            };

            double before;
            double after;
            impact = AddImpactEvent(state, impact, out before, out after);

            double lat;
            double lon;
            DirectionToLatLon(body, pqs, direction, out lat, out lon);
            return "id=" + impact.Id +
                   " shape=oblique angle=" + F(angleDeg) +
                   " obliq=" + F(obliquity) +
                   " up=" + F(upLength) +
                   " down=" + F(downLength) +
                   " lateral=" + F(lateralRadius) +
                   " radius=" + F(radius) +
                   " depth=" + F(impact.Depth) +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " delta=" + F(after - before) +
                   " rebuild=scheduled";
        }

        // 沙皇炸弹 50 Mt：按 Sedan 104 kt 标定做立方根缩放，并用 web 流体求解器
        // 的沙皇终态径向剖面拟合解析弹坑：
        // R0 = 表观直径/2 ≈ 1457 m，深度 ≈ 958 m，坑缘 ≈ 279 m，外缘 ≈ 2 R0。
        private string CommandTsar(string args)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null)
            {
                throw new InvalidOperationException("No active vessel; load a flight scene first.");
            }

            string[] parts = SplitArguments(args);
            double distance = ParseDouble(parts, 0, DefaultDistance);
            if (distance < 0.0)
            {
                throw new InvalidOperationException("Distance must be non-negative.");
            }

            CelestialBody body = vessel.mainBody;
            PQS pqs = body == null ? null : body.pqsController;
            if (pqs == null)
            {
                throw new InvalidOperationException("Active vessel has no terrain PQS.");
            }
            BodyState state = GetState(pqs);
            if (state == null)
            {
                throw new InvalidOperationException("PQS cache does not contain the active body.");
            }

            const double yieldKt = 50000.0;
            double scale = Math.Pow(yieldKt / 104.0, 1.0 / 3.0);
            double apparentDiameter = 372.0 * scale;
            double apparentDepth = 98.5 * scale;
            double radius = apparentDiameter * 0.5;
            double depth = apparentDepth * 1.242;
            double rimHeight = radius * 0.192;
            if (radius > 5000.0)
            {
                throw new InvalidOperationException("Tsar crater radius exceeds prototype limit.");
            }

            Vector3d up;
            Vector3d tangent;
            GetVesselSurfaceFrame(vessel, pqs, out up, out tangent);
            Vector3d direction = DirectionAtDistance(pqs, up, tangent, distance);

            ImpactEvent impact = new ImpactEvent
            {
                Shape = ImpactEvent.ShapeCircular,
                DirX = direction.x,
                DirY = direction.y,
                DirZ = direction.z,
                Radius = radius,
                Depth = depth,
                RimHeight = rimHeight,
                OuterRadius = radius * 2.0,
                ProfilePower = 1.35,
                RimCenter = 1.30,
                RimWidth = 0.22,
                YieldKt = yieldKt,
                Source = "terrain.tsar"
            };
            ConfigureBreachTowardOcean(impact, pqs, state.Radius);

            double before;
            double after;
            impact = AddImpactEvent(state, impact, out before, out after);

            double lat;
            double lon;
            DirectionToLatLon(body, pqs, direction, out lat, out lon);
            return "id=" + impact.Id +
                   " shape=tsar yieldKt=" + F(yieldKt) +
                   " radius=" + F(radius) +
                   " depth=" + F(depth) +
                   " rim=" + F(rimHeight) +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " delta=" + F(after - before) +
                   " rebuild=scheduled";
        }

        // 纯计算判定：在撞击区域高度场上做 BFS，判断外海（原海面以下）是否能沿低于海平面的地形
        // 连到新弹坑内。连通才允许低于海平面；不连通则由 ApplyHeight 保持在海平面以上（内陆干燥）。
        private static bool ComputeOceanConnection(BodyState state, ImpactEvent impact)
        {
            if (state == null || state.Pqs == null || impact == null) return false;
            PQS pqs = state.Pqs;
            double seaR = pqs.radius;
            int n = impact.Radius >= 500.0 ? 128 : 64;
            double half = Math.Max(impact.OuterRadius * 1.6, Math.Max(impact.Radius * 4.0, 1200.0));
            if (half > 20000.0) half = 20000.0;
            double cell = (2.0 * half) / n;
            Vector3d center;
            Vector3d east;
            Vector3d north;
            TerrainFrame.GetAxes(impact, out center, out east, out north);
            int total = n * n;
            bool[] passable = new bool[total];
            bool[] bowl = new bool[total];
            bool[] source = new bool[total];
            bool anySource = false;
            bool anyBowl = false;
            for (int j = 0; j < n; j++)
            {
                double y = -half + (j + 0.5) * cell;
                for (int i = 0; i < n; i++)
                {
                    double x = -half + (i + 0.5) * cell;
                    Vector3d dir = TerrainFrame.Direction(center, east, north, x, y, state.Radius);
                    double current = pqs.GetSurfaceHeight(dir) - seaR;
                    double existingDelta = 0.0;
                    for (int k = 0; k < state.Impacts.Count; k++)
                    {
                        existingDelta += state.Impacts[k].Evaluate(state.Radius, dir);
                    }
                    double baseElev = current - existingDelta;
                    double d = impact.Evaluate(state.Radius, dir);
                    double zNew = current + d;
                    int idx = j * n + i;
                    passable[idx] = zNew < -0.05;
                    if (d < -0.5) { bowl[idx] = true; anyBowl = true; }
                    bool boundary = i == 0 || j == 0 || i == n - 1 || j == n - 1;
                    if (boundary && baseElev < -0.05 && zNew < -0.05)
                    {
                        source[idx] = true;
                        anySource = true;
                    }
                }
            }
            if (!anySource || !anyBowl) return false;
            bool[] visited = new bool[total];
            var queue = new Queue<int>();
            for (int idx = 0; idx < total; idx++)
            {
                if (source[idx]) { visited[idx] = true; queue.Enqueue(idx); }
            }
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                if (bowl[cur]) return true;
                int ci = cur % n;
                int cj = cur / n;
                if (ci > 0) TryVisit(cur - 1, passable, visited, queue);
                if (ci < n - 1) TryVisit(cur + 1, passable, visited, queue);
                if (cj > 0) TryVisit(cur - n, passable, visited, queue);
                if (cj < n - 1) TryVisit(cur + n, passable, visited, queue);
            }
            return false;
        }

        private static void TryVisit(int idx, bool[] passable, bool[] visited, Queue<int> queue)
        {
            if (!passable[idx] || visited[idx]) return;
            visited[idx] = true;
            queue.Enqueue(idx);
        }

        private void ConfigureBreachTowardOcean(ImpactEvent impact, PQS pqs, double bodyRadius)
        {
            if (impact == null || pqs == null) return;
            Vector3d center = new Vector3d(impact.DirX, impact.DirY, impact.DirZ).normalized;
            Vector3d refAxis = Math.Abs(Vector3d.Dot(center, Vector3d.up)) < 0.9 ? Vector3d.up : Vector3d.forward;
            Vector3d east = Vector3d.Cross(center, refAxis).normalized;
            Vector3d north = Vector3d.Cross(center, east).normalized;
            double seaR = pqs.radius;
            double bestHeading = 0.0;
            double bestElev = double.MaxValue;
            double bestDist = 0.0;
            double[] distFactors = { 1.25, 1.55, 1.85, 2.3, 2.9, 3.6 };
            for (int hi = 0; hi < 72; hi++)
            {
                double h = hi * 5.0 * Math.PI / 180.0;
                Vector3d hdir = (north * Math.Cos(h) + east * Math.Sin(h)).normalized;
                double minElev = double.MaxValue;
                double minDist = 0.0;
                for (int di = 0; di < distFactors.Length; di++)
                {
                    double dist = impact.Radius * distFactors[di];
                    if (dist > 15000.0) continue;
                    Vector3d sampleDir = (center + hdir * (dist / bodyRadius)).normalized;
                    double elev = pqs.GetSurfaceHeight(sampleDir) - seaR;
                    if (elev < minElev) { minElev = elev; minDist = dist; }
                }
                if (minElev < bestElev)
                {
                    bestElev = minElev;
                    bestHeading = h;
                    bestDist = minDist;
                }
            }
            if (bestElev > 5.0)
            {
                LogMessage("tsar breach skipped: no low/ocean path found (minElev=" + F(bestElev) + ")");
                return;
            }
            Vector3d breachDir = (north * Math.Cos(bestHeading) + east * Math.Sin(bestHeading)).normalized;
            Vector3d breachSide = Vector3d.Cross(center, breachDir).normalized;
            impact.BreachEnabled = true;
            impact.BreachDirX = breachDir.x;
            impact.BreachDirY = breachDir.y;
            impact.BreachDirZ = breachDir.z;
            impact.BreachSideX = breachSide.x;
            impact.BreachSideY = breachSide.y;
            impact.BreachSideZ = breachSide.z;
            impact.BreachWidth = 0.12;
            impact.BreachCutDepth = impact.RimHeight + 0.20 * impact.Depth;
            impact.BreachOuter = 1.95;
            LogMessage("tsar breach enabled headingDeg=" + F(bestHeading * 180.0 / Math.PI) +
                       " oceanElev=" + F(bestElev) + " atDist=" + F(bestDist) +
                       " cutDepth=" + F(impact.BreachCutDepth));
        }

        private static Vector3d BuildHeadingTangent(CelestialBody body, PQS pqs, Vector3d direction, double headingDeg)
        {
            Vector3d axis = pqs.transform.InverseTransformDirection(body.transform.up);
            Vector3d north = axis - direction * Vector3d.Dot(axis, direction);
            if (north.sqrMagnitude < 1e-10)
            {
                north = Vector3d.Cross(direction, Vector3d.up);
            }
            if (north.sqrMagnitude < 1e-10)
            {
                north = Vector3d.Cross(direction, Vector3d.forward);
            }
            north = north.normalized;
            Vector3d east = Vector3d.Cross(north, direction).normalized;
            double h = headingDeg * Math.PI / 180.0;
            Vector3d tangent = north * Math.Cos(h) + east * Math.Sin(h);
            return tangent.normalized;
        }

        private ImpactEvent CreateObliqueEvent(
            double radius, double depthRatio, double angleDeg,
            Vector3d direction, Vector3d axisS)
        {
            Vector3d forward = axisS - direction * Vector3d.Dot(axisS, direction);
            if (forward.sqrMagnitude < 1e-12)
            {
                forward = Vector3d.Cross(direction, Vector3d.up);
            }
            forward = forward.normalized;
            Vector3d axisQ = Vector3d.Cross(direction, forward).normalized;
            double sinA = Math.Sin(angleDeg * Math.PI / 180.0);
            double obliquity = Clamp01((0.72 - sinA) / 0.52);
            double upLength = radius * (1.00 - 0.28 * obliquity);
            double downLength = radius * (1.00 + 2.50 * obliquity);
            double lateralRadius = radius * (1.00 - 0.12 * obliquity);
            double outerRadius = Math.Max(downLength, Math.Max(upLength, lateralRadius)) * 2.2;
            return new ImpactEvent
            {
                Shape = ImpactEvent.ShapeOblique,
                DirX = direction.x,
                DirY = direction.y,
                DirZ = direction.z,
                AxisSx = forward.x,
                AxisSy = forward.y,
                AxisSz = forward.z,
                AxisQx = axisQ.x,
                AxisQy = axisQ.y,
                AxisQz = axisQ.z,
                Radius = radius,
                Depth = radius * depthRatio,
                RimHeight = radius * 0.06,
                OuterRadius = outerRadius,
                ProfilePower = 0.62,
                RimCenter = 1.12,
                RimWidth = 0.16,
                UpLength = upLength,
                DownLength = downLength,
                LateralRadius = lateralRadius,
                Obliquity = obliquity,
                Source = "terrain.oblique"
            };
        }

        private static ImpactEvent CreateTsarEvent(Vector3d direction)
        {
            const double yieldKt = 50000.0;
            double scale = Math.Pow(yieldKt / 104.0, 1.0 / 3.0);
            double apparentDiameter = 372.0 * scale;
            double apparentDepth = 98.5 * scale;
            double radius = apparentDiameter * 0.5;
            double depth = apparentDepth * 1.242;
            double rimHeight = radius * 0.192;
            if (radius > 5000.0)
            {
                throw new InvalidOperationException("Tsar crater radius exceeds prototype limit.");
            }
            return new ImpactEvent
            {
                Shape = ImpactEvent.ShapeCircular,
                DirX = direction.x,
                DirY = direction.y,
                DirZ = direction.z,
                Radius = radius,
                Depth = depth,
                RimHeight = rimHeight,
                OuterRadius = radius * 2.0,
                ProfilePower = 1.35,
                RimCenter = 1.30,
                RimWidth = 0.22,
                YieldKt = yieldKt,
                Source = "terrain.tsar"
            };
        }

        private string ReportObliqueImpact(
            CelestialBody body, PQS pqs, BodyState state, ImpactEvent impact,
            double angleDeg, double before, double after)
        {
            double lat;
            double lon;
            Vector3d dir = new Vector3d(impact.DirX, impact.DirY, impact.DirZ);
            DirectionToLatLon(body, pqs, dir, out lat, out lon);
            return "id=" + impact.Id +
                   " shape=oblique angle=" + F(angleDeg) +
                   " obliq=" + F(impact.Obliquity) +
                   " up=" + F(impact.UpLength) +
                   " down=" + F(impact.DownLength) +
                   " lateral=" + F(impact.LateralRadius) +
                   " radius=" + F(impact.Radius) +
                   " depth=" + F(impact.Depth) +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " delta=" + F(after - before) +
                   " rebuild=scheduled";
        }

        private string CommandObliqueAt(string args)
        {
            string[] parts = SplitArguments(args);
            if (parts.Length < 4)
            {
                throw new InvalidOperationException(
                    "Usage: terrain.obliqueat <body> <lat> <lon> <radius> [depthRatio] [angleDeg] [headingDeg]");
            }
            CelestialBody body = FindBody(parts[0]);
            if (body == null) throw new InvalidOperationException("Unknown body: " + parts[0]);
            PQS pqs = body.pqsController;
            if (pqs == null) throw new InvalidOperationException("Body has no terrain PQS: " + parts[0]);
            BodyState state = GetState(pqs);
            if (state == null) throw new InvalidOperationException("PQS cache does not contain body: " + parts[0]);

            double lat = ParseDouble(parts, 1, 0.0);
            double lon = ParseDouble(parts, 2, 0.0);
            double radius = ParseDouble(parts, 3, 300.0);
            double depthRatio = ParseDouble(parts, 4, DefaultDepthRatio);
            double angleDeg = ParseDouble(parts, 5, 12.0);
            double headingDeg = ParseDouble(parts, 6, 90.0);
            ValidateImpact(radius, depthRatio);
            if (angleDeg < 1.0 || angleDeg > 90.0)
                throw new InvalidOperationException("Impact angle must be between 1 and 90 degrees.");

            Vector3d world = body.GetWorldSurfacePosition(lat, lon, 0.0);
            Vector3d direction = pqs.transform.InverseTransformPoint(world).normalized;
            Vector3d axisS = BuildHeadingTangent(body, pqs, direction, headingDeg);
            ImpactEvent impact = CreateObliqueEvent(radius, depthRatio, angleDeg, direction, axisS);
            double before;
            double after;
            impact = AddImpactEvent(state, impact, out before, out after);
            return ReportObliqueImpact(body, pqs, state, impact, angleDeg, before, after);
        }

        private string CommandTsarAt(string args)
        {
            string[] parts = SplitArguments(args);
            if (parts.Length < 3)
            {
                throw new InvalidOperationException("Usage: terrain.tsarat <body> <lat> <lon>");
            }
            CelestialBody body = FindBody(parts[0]);
            if (body == null) throw new InvalidOperationException("Unknown body: " + parts[0]);
            PQS pqs = body.pqsController;
            if (pqs == null) throw new InvalidOperationException("Body has no terrain PQS: " + parts[0]);
            BodyState state = GetState(pqs);
            if (state == null) throw new InvalidOperationException("PQS cache does not contain body: " + parts[0]);

            double lat = ParseDouble(parts, 1, 0.0);
            double lon = ParseDouble(parts, 2, 0.0);
            Vector3d world = body.GetWorldSurfacePosition(lat, lon, 0.0);
            Vector3d direction = pqs.transform.InverseTransformPoint(world).normalized;
            ImpactEvent impact = CreateTsarEvent(direction);
            ConfigureBreachTowardOcean(impact, pqs, state.Radius);
            double before;
            double after;
            impact = AddImpactEvent(state, impact, out before, out after);
            return "id=" + impact.Id +
                   " shape=tsar yieldKt=50000" +
                   " radius=" + F(impact.Radius) +
                   " depth=" + F(impact.Depth) +
                   " rim=" + F(impact.RimHeight) +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " delta=" + F(after - before) +
                   " rebuild=scheduled";
        }

        private string CommandImpactAt(string args)
        {
            string[] parts = SplitArguments(args);
            if (parts.Length < 4)
            {
                throw new InvalidOperationException("Usage: terrain.impactat <body> <lat> <lon> <radius> [depthRatio]");
            }

            CelestialBody body = FindBody(parts[0]);
            if (body == null)
            {
                throw new InvalidOperationException("Unknown body: " + parts[0]);
            }

            PQS pqs = body.pqsController;
            if (pqs == null)
            {
                throw new InvalidOperationException("Body has no terrain PQS: " + parts[0]);
            }

            double lat = ParseDouble(parts, 1, 0.0);
            double lon = ParseDouble(parts, 2, 0.0);
            double radius = ParseDouble(parts, 3, DefaultRadius);
            double depthRatio = ParseDouble(parts, 4, DefaultDepthRatio);
            ValidateImpact(radius, depthRatio);

            BodyState state = GetState(pqs);
            if (state == null)
            {
                throw new InvalidOperationException("PQS cache does not contain body: " + parts[0]);
            }

            Vector3d world = body.GetWorldSurfacePosition(lat, lon, 0.0);
            Vector3d direction = pqs.transform.InverseTransformPoint(world).normalized;

            double before;
            double after;
            ImpactEvent impact = AddImpact(state, radius, depthRatio, direction, out before, out after);

            double outLat;
            double outLon;
            DirectionToLatLon(body, pqs, direction, out outLat, out outLon);
            return "id=" + impact.Id +
                   " body=" + body.bodyName +
                   " radius=" + F(radius) +
                   " depth=" + F(impact.Depth) +
                   " lat=" + F(outLat) +
                   " lon=" + F(outLon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " delta=" + F(after - before) +
                   " rebuild=scheduled";
        }

        private string CommandHeightAt(string args)
        {
            string[] parts = SplitArguments(args);
            if (parts.Length < 3)
            {
                throw new InvalidOperationException("Usage: terrain.heightat <body> <lat> <lon>");
            }

            CelestialBody body = FindBody(parts[0]);
            if (body == null)
            {
                throw new InvalidOperationException("Unknown body: " + parts[0]);
            }

            PQS pqs = body.pqsController;
            if (pqs == null)
            {
                throw new InvalidOperationException("Body has no terrain PQS: " + parts[0]);
            }

            double lat = ParseDouble(parts, 1, 0.0);
            double lon = ParseDouble(parts, 2, 0.0);
            Vector3d world = body.GetWorldSurfacePosition(lat, lon, 0.0);
            Vector3d direction = pqs.transform.InverseTransformPoint(world).normalized;

            double current = pqs.GetSurfaceHeight(direction);
            double baseline = GetBaseHeight(pqs, direction);
            return "body=" + body.bodyName +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " current=" + F(current) +
                   " base=" + F(baseline) +
                   " delta=" + F(current - baseline);
        }

        private string CommandList(string args)
        {
            if (_data.TotalImpactCount() == 0)
            {
                return "none";
            }

            int shown = 0;
            string[] result = new string[Math.Min(_data.TotalImpactCount(), 64)];
            foreach (KeyValuePair<string, List<ImpactEvent>> pair in _data.Bodies)
            {
                for (int i = 0; i < pair.Value.Count && shown < result.Length; i++)
                {
                    ImpactEvent impact = pair.Value[i];
                    result[shown++] = "id=" + impact.Id +
                                      ",body=" + pair.Key +
                                      ",radius=" + F(impact.Radius) +
                                      ",depth=" + F(impact.Depth);
                }
            }
            return string.Join(";", result);
        }

        private string CommandStatus(string args)
        {
            string scene;
            string vesselName = "<none>";
            string bodyName = "<none>";
            string vesselLat = "-";
            string vesselLon = "-";
            string statusError = string.Empty;
            try
            {
                scene = HighLogic.LoadedScene.ToString();
                Vessel vessel = FlightGlobals.ActiveVessel;
                if (vessel != null)
                {
                    vesselName = string.IsNullOrEmpty(vessel.vesselName) ? "<unnamed>" : vessel.vesselName;
                    bodyName = vessel.mainBody == null ? "<none>" : vessel.mainBody.bodyName;
                    vesselLat = F(vessel.latitude);
                    vesselLon = F(vessel.longitude);
                }
            }
            catch (Exception e)
            {
                // This is a transient query error while KSP is still booting; do not
                // poison the persistent lastError shown by the overlay.
                scene = "<unavailable>";
                statusError = e.GetType().Name + ": " + e.Message;
            }

            int bodyCount = 0;
            foreach (List<ImpactEvent> list in _data.Bodies.Values)
            {
                if (list.Count > 0)
                {
                    bodyCount++;
                }
            }

            return "scene=" + scene +
                   " saveFolder=" + SafeValue(HighLogic.SaveFolder, "<none>") +
                   " vessel=" + vesselName +
                   " vlat=" + vesselLat +
                   " vlon=" + vesselLon +
                   " body=" + bodyName +
                   " events=" + _data.TotalImpactCount() +
                   " bodies=" + bodyCount +
                   " nextId=" + _data.NextId +
                   " scenarioRevision=" + _context.ScenarioRevision +
                   " seenRevision=" + _seenScenarioRevision +
                   " cache=" + (_cacheBuilt ? _byPqs.Count.ToString() : "stale") +
                   " pending=" + _pendingRebuilds.Count +
                   " rebuilds=" + _rebuildCount +
                   " lastRebuildMs=" + F(_lastRebuildMs) +
                   " statusError=" + (string.IsNullOrEmpty(statusError) ? "-" : statusError) +
                   " lastError=" + (string.IsNullOrEmpty(_lastError) ? "-" : _lastError);
        }

        private string CommandRestore(string args)
        {
            string selector = args == null ? string.Empty : args.Trim();
            if (selector.Length == 0)
            {
                throw new InvalidOperationException("Usage: terrain.restore <all|last|id>");
            }

            int removed = 0;
            List<string> affectedBodies = new List<string>();
            List<int> removedIds = new List<int>();
            bool restoreAll = string.Equals(selector, "all", StringComparison.OrdinalIgnoreCase);

            if (restoreAll)
            {
                foreach (KeyValuePair<string, List<ImpactEvent>> pair in _data.Bodies)
                {
                    if (pair.Value.Count == 0)
                    {
                        continue;
                    }

                    for (int k = 0; k < pair.Value.Count; k++)
                    {
                        removedIds.Add(pair.Value[k].Id);
                    }
                    removed += pair.Value.Count;
                    pair.Value.Clear();
                    affectedBodies.Add(pair.Key);
                }
            }
            else if (string.Equals(selector, "last", StringComparison.OrdinalIgnoreCase))
            {
                string affectedBody;
                ImpactEvent target = FindLastImpact(out affectedBody);
                if (target != null)
                {
                    removedIds.Add(target.Id);
                    _data.Bodies[affectedBody].Remove(target);
                    affectedBodies.Add(affectedBody);
                    removed = 1;
                }
            }
            else
            {
                int id;
                if (!int.TryParse(selector, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
                {
                    throw new InvalidOperationException("Unknown restore selector: " + selector);
                }

                string affectedBody;
                ImpactEvent target = FindImpactById(id, out affectedBody);
                if (target != null)
                {
                    removedIds.Add(target.Id);
                    _data.Bodies[affectedBody].Remove(target);
                    affectedBodies.Add(affectedBody);
                    removed = 1;
                }
            }

            if (removed == 0)
            {
                return "removed=0 remaining=" + _data.TotalImpactCount();
            }

            if (_visuals != null)
            {
                for (int i = 0; i < removedIds.Count; i++)
                {
                    _visuals.Remove(removedIds[i]);
                }
            }

            string repairReport = "";
            if (restoreAll)
            {
                try
                {
                    repairReport = BlastDamage.RepairAll();
                    _lastDamageReport = repairReport;
                }
                catch (Exception e)
                {
                    repairReport = "repair-error=" + e.Message;
                }
            }

            Persist();
            for (int i = 0; i < affectedBodies.Count; i++)
            {
                BodyState state = FindStateByBodyName(affectedBodies[i]);
                if (state != null)
                {
                    ScheduleRebuild(state.Pqs, RebuildDelaySeconds);
                }
            }

            return "removed=" + removed +
                   " remaining=" + _data.TotalImpactCount() +
                   " bodies=" + string.Join(",", affectedBodies.ToArray()) +
                   (restoreAll ? " repair=" + repairReport : "") +
                   " rebuild=scheduled";
        }

        private string CommandRebuild(string args)
        {
            string bodyName = args == null ? string.Empty : args.Trim();
            int scheduled = 0;
            if (bodyName.Length > 0)
            {
                BodyState state = FindStateByBodyName(bodyName);
                if (state == null)
                {
                    throw new InvalidOperationException("Unknown or unavailable body: " + bodyName);
                }
                ScheduleRebuild(state.Pqs, 0.05f);
                scheduled = 1;
            }
            else
            {
                if (_cacheBuilt)
                {
                    foreach (BodyState state in _byPqs.Values)
                    {
                        if (state.Impacts.Count > 0)
                        {
                            ScheduleRebuild(state.Pqs, 0.05f);
                            scheduled++;
                        }
                    }
                }
            }

            return "scheduled=" + scheduled + " pending=" + _pendingRebuilds.Count;
        }

        private string CommandScreenshot(string args)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                throw new InvalidOperationException("terrain.screenshot must be run in flight.");
            }

            string bodyName;
            ImpactEvent impact = FindLastImpact(out bodyName);
            if (impact == null)
            {
                throw new InvalidOperationException("No terrain impacts exist to photograph.");
            }

            BodyState state = FindStateByBodyName(bodyName);
            if (state == null || state.Pqs == null)
            {
                throw new InvalidOperationException("No loaded PQS for " + bodyName + ".");
            }

            PQS pqs = state.Pqs;
            float due;
            if (_pendingRebuilds.TryGetValue(pqs, out due))
            {
                throw new InvalidOperationException("PQS rebuild is still pending; wait for pending=0 then retry.");
            }

            Vector3d direction = new Vector3d(impact.DirX, impact.DirY, impact.DirZ);
            double centerHeight = pqs.GetSurfaceHeight(direction);
            Vector3d localCenter = direction * centerHeight;
            double framingRadius;
            Vector3d cameraTangentLocal = Vector3d.zero;

            if (impact.Shape == ImpactEvent.ShapeOblique)
            {
                double offsetS = (impact.DownLength - impact.UpLength) * 0.5;
                localCenter += new Vector3d(impact.AxisSx, impact.AxisSy, impact.AxisSz) * offsetS;
                double totalLength = impact.UpLength + impact.DownLength;
                framingRadius = Math.Max(totalLength * 0.5 * 1.25,
                    Math.Max(impact.LateralRadius * 2.2, impact.Radius));
                // 从横向侧面拍摄，使拉长的坑体横贯画面而不是前后透视压缩。
                cameraTangentLocal = new Vector3d(impact.AxisQx, impact.AxisQy, impact.AxisQz);
            }
            else
            {
                framingRadius = Math.Max(impact.Radius * 1.25, 5.0);
            }

            Vector3d centerWorld = pqs.transform.TransformPoint(localCenter);
            Vector3d upWorld = pqs.transform.TransformDirection(direction).normalized;
            Vector3d tangent;
            if (cameraTangentLocal.sqrMagnitude > 1e-8)
            {
                tangent = pqs.transform.TransformDirection(cameraTangentLocal).normalized;
            }
            else
            {
                tangent = Vector3d.Cross(upWorld, Vector3d.up);
                if (tangent.sqrMagnitude < 1e-8)
                {
                    tangent = Vector3d.Cross(upWorld, Vector3d.forward);
                }
                tangent = tangent.normalized;
            }

            double cameraHeightFactor = impact.Shape == ImpactEvent.ShapeOblique ? 1.5 : 1.9;
            double cameraBackFactor = impact.Shape == ImpactEvent.ShapeOblique ? 2.0 : 1.8;
            Vector3d cameraPosition = centerWorld + upWorld * (framingRadius * cameraHeightFactor) + tangent * (framingRadius * cameraBackFactor);
            Vector3d target = centerWorld + upWorld * (framingRadius * 0.02);

            Camera source = Camera.main;
            if (source == null)
            {
                throw new InvalidOperationException("Main camera not found.");
            }

            const int width = 1920;
            const int height = 1080;
            RenderTexture renderTexture = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            renderTexture.name = "KspHotDevCraterCapture";
            renderTexture.antiAliasing = 4;
            renderTexture.Create();

            GameObject cameraObject = new GameObject("KspHotDevCraterCaptureCamera");
            Camera captureCamera = cameraObject.AddComponent<Camera>();
            captureCamera.CopyFrom(source);
            captureCamera.enabled = false;
            captureCamera.depth = -1000;
            captureCamera.fieldOfView = 50f;
            captureCamera.nearClipPlane = Math.Max(0.5f, (float)(framingRadius * 0.01));
            captureCamera.farClipPlane = Math.Max(captureCamera.farClipPlane, 50000f);
            captureCamera.allowHDR = false;
            captureCamera.allowMSAA = true;
            captureCamera.targetTexture = renderTexture;
            cameraObject.transform.position = cameraPosition;
            cameraObject.transform.rotation = Quaternion.LookRotation((target - cameraPosition), upWorld);

            Texture2D texture = new Texture2D(width, height, TextureFormat.RGB24, false);
            RenderTexture previousActive = RenderTexture.active;
            GameObject overlayCameraObject = null;
            bool overlayOnly = args != null && args.Trim().Equals("overlay", StringComparison.OrdinalIgnoreCase);
            try
            {
                if (overlayOnly)
                {
                    captureCamera.clearFlags = CameraClearFlags.SolidColor;
                    captureCamera.backgroundColor = new Color(0.15f, 0f, 0.15f, 1f);
                    captureCamera.cullingMask = 1 << CraterVisualSystem.OverlayLayer;
                    captureCamera.renderingPath = RenderingPath.Forward;
                    captureCamera.depthTextureMode = DepthTextureMode.None;
                    captureCamera.Render();
                }
                else
                {
                    captureCamera.Render();
                }
                if (!overlayOnly && _visuals != null && _visuals.Count > 0)
                {
                    // 第二遍：清空深度后只渲染覆盖层（弹坑地形/水体），与游戏中覆盖层相机一致。
                    overlayCameraObject = new GameObject("KspHotDevCaptureOverlayCamera");
                    Camera overlayCam = overlayCameraObject.AddComponent<Camera>();
                    overlayCam.CopyFrom(captureCamera);
                    overlayCam.enabled = false;
                    overlayCam.depth = -1001f;
                    overlayCam.clearFlags = CameraClearFlags.Depth;
                    overlayCam.cullingMask = 1 << CraterVisualSystem.OverlayLayer;
                    overlayCam.renderingPath = RenderingPath.Forward;
                    overlayCam.targetTexture = renderTexture;
                    overlayCameraObject.transform.position = cameraObject.transform.position;
                    overlayCameraObject.transform.rotation = cameraObject.transform.rotation;
                    overlayCam.Render();
                    overlayCam.targetTexture = null;
                }
                RenderTexture.active = renderTexture;
                texture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                texture.Apply(false, false);
                RenderTexture.active = previousActive;

                string directory = Path.Combine(_context.GameRoot, "Screenshots");
                Directory.CreateDirectory(directory);
                string filePath = Path.Combine(directory, "hotdev-crater-" + impact.Id + ".png");
                File.WriteAllBytes(filePath, texture.EncodeToPNG());

                Vector3d toSun = Planetarium.fetch.Sun.position - centerWorld;
                double sunDot = Vector3d.Dot(upWorld, toSun.normalized);
                string proj = _visuals == null ? "-" : _visuals.ProjectMesh(captureCamera);

                return "saved=" + filePath +
                       " proj=[" + proj + "]" +
                       " id=" + impact.Id +
                       " body=" + bodyName +
                       " shape=" + impact.Shape +
                       " radius=" + F(impact.Radius) +
                       " framingRadius=" + F(framingRadius) +
                       " cameraHeight=" + F(framingRadius * cameraHeightFactor) +
                       " cameraBack=" + F(framingRadius * cameraBackFactor) +
                       " sunDot=" + F(sunDot);
            }
            finally
            {
                RenderTexture.active = previousActive;
                captureCamera.targetTexture = null;
                if (overlayCameraObject != null) UnityEngine.Object.Destroy(overlayCameraObject);
                UnityEngine.Object.Destroy(cameraObject);
                UnityEngine.Object.Destroy(texture);
                renderTexture.Release();
                UnityEngine.Object.Destroy(renderTexture);
            }
        }

        private string CommandMeshProbe(string args)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                throw new InvalidOperationException("terrain.meshprobe must be run in flight.");
            }

            string bodyName;
            ImpactEvent impact = FindLastImpact(out bodyName);
            if (impact == null)
            {
                throw new InvalidOperationException("No terrain impacts exist to probe.");
            }

            BodyState state = FindStateByBodyName(bodyName);
            if (state == null || state.Pqs == null)
            {
                throw new InvalidOperationException("No loaded PQS for " + bodyName + ".");
            }

            PQS pqs = state.Pqs;
            MeshProbeStats stats = new MeshProbeStats();
            if (pqs.quads != null)
            {
                for (int i = 0; i < pqs.quads.Length; i++)
                {
                    ProbeQuadTree(pqs, pqs.quads[i], impact, stats);
                }
            }

            return "body=" + bodyName +
                   " id=" + impact.Id +
                   " leafQuads=" + stats.LeafQuads +
                   " builtQuads=" + stats.BuiltQuads +
                   " samples=" + stats.Samples +
                   " centerSamples=" + stats.CenterSamples +
                   " diffMin=" + (stats.Samples > 0 ? F(stats.MinDiff) : "-") +
                   " diffMax=" + (stats.Samples > 0 ? F(stats.MaxDiff) : "-") +
                   " diffAvgAbs=" + (stats.Samples > 0 ? F(stats.SumAbsDiff / stats.Samples) : "-") +
                   " centerDiffMin=" + (stats.CenterSamples > 0 ? F(stats.CenterMinDiff) : "-") +
                   " centerDiffMax=" + (stats.CenterSamples > 0 ? F(stats.CenterMaxDiff) : "-") +
                   " centerDiffAvgAbs=" + (stats.CenterSamples > 0 ? F(stats.CenterSumAbsDiff / stats.CenterSamples) : "-") +
                   " pqsActive=" + pqs.isActive +
                   " pqsStarted=" + pqs.isStarted +
                   " surfaceRelative=" + pqs.surfaceRelativeQuads;
        }

        private void ProbeQuadTree(PQS pqs, PQ quad, ImpactEvent impact, MeshProbeStats stats)
        {
            if (quad == null)
            {
                return;
            }

            stats.LeafQuads++;
            if (quad.isSubdivided && quad.subNodes != null)
            {
                for (int i = 0; i < quad.subNodes.Length; i++)
                {
                    ProbeQuadTree(pqs, quad.subNodes[i], impact, stats);
                }
                return;
            }

            if (!quad.isBuilt || quad.mesh == null)
            {
                return;
            }

            stats.BuiltQuads++;
            Vector3[] vertices = quad.mesh.vertices;
            Vector3d eventDirection = new Vector3d(impact.DirX, impact.DirY, impact.DirZ);
            double outerAngle = Math.Min(impact.OuterRadius / Math.Max(pqs.radius, 1.0), Math.PI);
            double cosOuter = Math.Cos(outerAngle);
            double centerAngle = Math.Min(impact.Radius * 0.9 / Math.Max(pqs.radius, 1.0), Math.PI);
            double cosCenter = Math.Cos(centerAngle);

            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3d world = quad.transform.TransformPoint(vertices[i]);
                Vector3d local = pqs.transform.InverseTransformPoint(world);
                Vector3d direction = local.normalized;
                double dot = Vector3d.Dot(direction, eventDirection);
                if (dot < cosOuter)
                {
                    continue;
                }

                double actualHeight = local.magnitude;
                double expectedHeight = pqs.GetSurfaceHeight(direction);
                double diff = actualHeight - expectedHeight;

                stats.Samples++;
                stats.MinDiff = Math.Min(stats.MinDiff, diff);
                stats.MaxDiff = Math.Max(stats.MaxDiff, diff);
                stats.SumAbsDiff += Math.Abs(diff);

                if (dot >= cosCenter)
                {
                    stats.CenterSamples++;
                    stats.CenterMinDiff = Math.Min(stats.CenterMinDiff, diff);
                    stats.CenterMaxDiff = Math.Max(stats.CenterMaxDiff, diff);
                    stats.CenterSumAbsDiff += Math.Abs(diff);
                }
            }
        }

        private string CommandFocusAt(string args)
        {
            string[] parts = SplitArguments(args);
            if (parts.Length < 2)
            {
                throw new InvalidOperationException("Usage: terrain.focusat <lat> <lon> [heightAboveGround]");
            }

            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null || vessel.mainBody == null)
            {
                throw new InvalidOperationException("No active vessel/body.");
            }

            CelestialBody body = vessel.mainBody;
            PQS pqs = body.pqsController;
            if (pqs == null)
            {
                throw new InvalidOperationException("Active body has no PQS.");
            }

            double lat = ParseDouble(parts, 0, 0.0);
            double lon = ParseDouble(parts, 1, 0.0);
            double height = ParseDouble(parts, 2, 10.0);
            if (height < 1.0 || height > 5000.0)
            {
                throw new InvalidOperationException("Focus height must be between 1 and 5000 metres.");
            }

            ClearFocus();

            Vector3d surfaceLocal = pqs.transform.InverseTransformPoint(
                body.GetWorldSurfacePosition(lat, lon, 0.0)).normalized;
            Vector3d worldOnSurface = pqs.transform.TransformPoint(surfaceLocal * pqs.GetSurfaceHeight(surfaceLocal));
            Vector3d up = (worldOnSurface - pqs.transform.position).normalized;

            Transform previousTarget = pqs.target;
            SetFocusOverride(pqs, worldOnSurface + up * height);

            return "focus=lat=" + F(lat) + ",lon=" + F(lon) +
                   " height=" + F(height) +
                   " body=" + body.bodyName +
                   " originalTarget=" + (previousTarget == null ? "<null>" : previousTarget.name) +
                   " readback=" + (pqs.target == _focusObject.transform) +
                   " readbackName=" + (pqs.target == null ? "<null>" : pqs.target.name) +
                   " focusPos=" + _focusObject.transform.position.ToString("F0");
        }

        internal void SetFocusOverride(PQS pqs, Vector3 worldPosition)
        {
            ClearFocus();
            if (pqs == null) return;
            GameObject focusObject = new GameObject("KspHotDevPqsFocus");
            focusObject.transform.position = worldPosition;
            _focusObject = focusObject;
            _focusPqs = pqs;
            _focusPreviousTarget = pqs.target;
            pqs.SetTarget(focusObject.transform);
        }

        internal void ClearFocusOverride(PQS pqs)
        {
            if (pqs != null && _focusPqs == pqs)
            {
                ClearFocus();
            }
        }

        private string CommandUnfocus(string args)
        {
            bool hadFocus = _focusPqs != null || _focusObject != null;
            ClearFocus();
            return hadFocus ? "unfocused" : "no focus active";
        }

        private void ClearFocus()
        {
            if (_focusPqs != null)
            {
                try
                {
                    _focusPqs.SetTarget(_focusPreviousTarget);
                }
                catch (Exception e)
                {
                    _context.Log("restoring PQS target failed: " + e.Message);
                }
            }

            if (_focusObject != null)
            {
                UnityEngine.Object.Destroy(_focusObject);
            }

            _focusObject = null;
            _focusPqs = null;
            _focusPreviousTarget = null;
        }

        private void LogMessage(string message)
        {
            if (_context != null)
            {
                _context.Log(message);
            }
        }

        private void RebuildVisuals()
        {
            if (_visuals == null) return;
            _visuals.Clear();
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;
            if (!_cacheBuilt) return;
            foreach (BodyState state in _byPqs.Values)
            {
                if (state == null || state.Pqs == null || state.Impacts == null) continue;
                for (int i = 0; i < state.Impacts.Count; i++)
                {
                    _visuals.Add(state.Pqs, state.Name, state.Radius, state.Impacts, state.Impacts[i]);
                }
            }
        }

        private string HandleExternalExplosion(TerrainExplosionRequest request)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                return "skipped=not-flight";
            }
            if (double.IsNaN(request.YieldKt) || double.IsInfinity(request.YieldKt) || request.YieldKt <= 0.0)
            {
                return "ERR yieldKt must be > 0";
            }

            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null || body.pqsController == null)
            {
                return "ERR no active body with PQS";
            }
            PQS pqs = body.pqsController;
            BodyState state = GetState(pqs);
            if (state == null)
            {
                return "ERR PQS cache does not contain active body";
            }

            Vector3d local = pqs.transform.InverseTransformPoint(request.WorldPosition);
            if (local.sqrMagnitude < 1.0)
            {
                return "ERR invalid world position";
            }
            Vector3d direction = local.normalized;
            double groundHeight = pqs.GetSurfaceHeight(direction);
            double altAboveGround = local.magnitude - groundHeight;

            double yieldKt = request.YieldKt;
            double scale = Math.Pow(yieldKt / 104.0, 1.0 / 3.0);
            double estRadius = Math.Min(372.0 * scale * 0.5, 5000.0);
            double maxCraterAlt = Math.Max(10.0, estRadius * 0.30);
            if (altAboveGround > maxCraterAlt)
            {
                return "skipped=airburst alt=" + F(altAboveGround) + " maxAlt=" + F(maxCraterAlt);
            }

            float angle = request.ImpactAngleDeg;
            if (float.IsNaN(angle) || angle <= 0f) angle = 90f;
            if (angle > 90f) angle = 90f;
            if (angle < 1f) angle = 1f;
            float heading = float.IsNaN(request.HeadingDeg) ? 90f : request.HeadingDeg;
            string source = string.IsNullOrEmpty(request.Source) ? "api" : request.Source;
            string result = TriggerYieldExplosion(state, body, pqs, direction, yieldKt, angle, heading, source, request.WeaponName, request.ApplyBlastDamage);
            LogMessage("external explosion source=" + source +
                       " weapon=" + (string.IsNullOrEmpty(request.WeaponName) ? "-" : request.WeaponName) +
                       " yieldKt=" + F(yieldKt) + " alt=" + F(altAboveGround) + " -> " + result);
            return result;
        }

        private string TriggerYieldExplosion(
            BodyState state, CelestialBody body, PQS pqs, Vector3d direction,
            double yieldKt, float angleDeg, float headingDeg, string source, string weaponName, bool applyBlastDamage)
        {
            if (double.IsNaN(yieldKt) || yieldKt <= 0.0)
            {
                throw new InvalidOperationException("yieldKt must be > 0");
            }
            if (yieldKt > 1.0e7)
            {
                yieldKt = 1.0e7;
            }

            double scale = Math.Pow(yieldKt / 104.0, 1.0 / 3.0);
            double apparentDiameter = 372.0 * scale;
            double apparentDepth = 98.5 * scale;
            double radius = apparentDiameter * 0.5;
            double depth = apparentDepth * 1.242;
            double rimHeight = radius * 0.192;
            if (radius < 0.25) radius = 0.25;
            if (radius > 5000.0)
            {
                double shrink = 5000.0 / radius;
                radius *= shrink;
                depth *= shrink;
                rimHeight *= shrink;
            }

            Vector3d normalized = direction.normalized;
            ImpactEvent impact;
            if (angleDeg < 89.5f)
            {
                Vector3d axisS = BuildHeadingTangent(body, pqs, normalized, headingDeg);
                double depthRatio = depth / Math.Max(radius, 1e-6);
                if (depthRatio < 0.15) depthRatio = 0.15;
                if (depthRatio > 0.45) depthRatio = 0.45;
                impact = CreateObliqueEvent(radius, depthRatio, angleDeg, normalized, axisS);
                impact.YieldKt = yieldKt;
            }
            else
            {
                impact = new ImpactEvent
                {
                    Shape = ImpactEvent.ShapeCircular,
                    DirX = normalized.x,
                    DirY = normalized.y,
                    DirZ = normalized.z,
                    Radius = radius,
                    Depth = depth,
                    RimHeight = rimHeight,
                    OuterRadius = radius * 2.0,
                    ProfilePower = 1.35,
                    RimCenter = 1.30,
                    RimWidth = 0.22
                };
                impact.YieldKt = yieldKt;
            }
            impact.Source = string.IsNullOrEmpty(source) ? "api" : source;

            double before;
            double after;
            impact = AddImpactEvent(state, impact, out before, out after, applyBlastDamage);
            double lat;
            double lon;
            DirectionToLatLon(body, pqs, normalized, out lat, out lon);
            return "id=" + impact.Id +
                   " source=" + impact.Source +
                   " yieldKt=" + F(yieldKt) +
                   " weapon=" + (string.IsNullOrEmpty(weaponName) ? "-" : weaponName) +
                   " radius=" + F(impact.Radius) +
                   " depth=" + F(impact.Depth) +
                   " lat=" + F(lat) +
                   " lon=" + F(lon) +
                   " before=" + F(before) +
                   " after=" + F(after) +
                   " damage=[" + _lastDamageReport + "]" +
                   " rebuild=scheduled";
        }

        private string CommandExplode(string args)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null)
            {
                throw new InvalidOperationException("No active vessel; load a flight scene first.");
            }
            string[] parts = SplitArguments(args);
            double yieldKt = ParseDouble(parts, 0, 15.0);
            double distance = ParseDouble(parts, 1, DefaultDistance);
            double angleDeg = ParseDouble(parts, 2, 90.0);
            double headingDeg = ParseDouble(parts, 3, 90.0);
            if (yieldKt <= 0.0) throw new InvalidOperationException("yieldKt must be > 0");
            if (distance < 0.0) throw new InvalidOperationException("Distance must be non-negative.");

            CelestialBody body = vessel.mainBody;
            PQS pqs = body == null ? null : body.pqsController;
            if (pqs == null) throw new InvalidOperationException("Active vessel has no terrain PQS.");
            BodyState state = GetState(pqs);
            if (state == null) throw new InvalidOperationException("PQS cache does not contain the active body.");

            Vector3d up;
            Vector3d tangent;
            GetVesselSurfaceFrame(vessel, pqs, out up, out tangent);
            Vector3d direction = DirectionAtDistance(pqs, up, tangent, distance);
            return TriggerYieldExplosion(state, body, pqs, direction, yieldKt, (float)angleDeg, (float)headingDeg, "terrain.explode", "cmd", true);
        }

        private string CommandExplodeAt(string args)
        {
            string[] parts = SplitArguments(args);
            if (parts.Length < 4)
            {
                throw new InvalidOperationException("Usage: terrain.explodeat <body> <lat> <lon> <yieldKt> [angleDeg] [headingDeg]");
            }
            CelestialBody body = FindBody(parts[0]);
            if (body == null) throw new InvalidOperationException("Unknown body: " + parts[0]);
            PQS pqs = body.pqsController;
            if (pqs == null) throw new InvalidOperationException("Body has no terrain PQS: " + parts[0]);
            BodyState state = GetState(pqs);
            if (state == null) throw new InvalidOperationException("PQS cache does not contain body: " + parts[0]);

            double lat = ParseDouble(parts, 1, 0.0);
            double lon = ParseDouble(parts, 2, 0.0);
            double yieldKt = ParseDouble(parts, 3, 1.0);
            double angleDeg = ParseDouble(parts, 4, 90.0);
            double headingDeg = ParseDouble(parts, 5, 90.0);
            Vector3d world = body.GetWorldSurfacePosition(lat, lon, 0.0);
            Vector3d direction = pqs.transform.InverseTransformPoint(world).normalized;
            return TriggerYieldExplosion(state, body, pqs, direction, yieldKt, (float)angleDeg, (float)headingDeg, "terrain.explodeat", "cmd", true);
        }

        private string CommandApiExplode(string args)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null)
            {
                throw new InvalidOperationException("No active vessel; load a flight scene first.");
            }
            string[] parts = SplitArguments(args);
            double yieldKt = ParseDouble(parts, 0, 15.0);
            double distance = ParseDouble(parts, 1, DefaultDistance);
            double angleDeg = ParseDouble(parts, 2, 90.0);
            double headingDeg = ParseDouble(parts, 3, 90.0);

            CelestialBody body = vessel.mainBody;
            PQS pqs = body == null ? null : body.pqsController;
            if (pqs == null) throw new InvalidOperationException("Active vessel has no terrain PQS.");

            Vector3d up;
            Vector3d tangent;
            GetVesselSurfaceFrame(vessel, pqs, out up, out tangent);
            Vector3d direction = DirectionAtDistance(pqs, up, tangent, distance);
            Vector3d worldD = pqs.transform.TransformPoint(direction * pqs.GetSurfaceHeight(direction));
            Vector3 world = new Vector3((float)worldD.x, (float)worldD.y, (float)worldD.z);
            return TerrainExplosionApi.SubmitExplosion(new TerrainExplosionRequest
            {
                WorldPosition = world,
                YieldKt = yieldKt,
                ImpactAngleDeg = (float)angleDeg,
                HeadingDeg = (float)headingDeg,
                Source = "cmd.api",
                WeaponName = "api-test",
                ApplyBlastDamage = true
            });
        }

        private string CommandWaterStep(string args)
        {
            string[] parts = SplitArguments(args);
            double seconds = ParseDouble(parts, 0, 30.0);
            if (seconds < 0.0) seconds = 0.0;
            if (seconds > 600.0) seconds = 600.0;
            if (_visuals == null) return "visuals=0";
            return _visuals.StepAll(seconds);
        }

        private string CommandWaterInfo(string args)
        {
            if (_visuals == null) return "visuals=0";
            return _visuals.Info() + " || damage=" + _lastDamageReport + " || " + BlastDamage.Summary();
        }

        private string CommandDebugVisual(string args)
        {
            if (_visuals == null) return "visuals=0";
            string[] parts = SplitArguments(args);
            if (parts.Length >= 1 && string.Equals(parts[0], "solid", StringComparison.OrdinalIgnoreCase))
            {
                return _visuals.SetDebugSolid();
            }
            if (parts.Length >= 3)
            {
                float r = (float)ParseDouble(parts, 0, 1.0);
                float g = (float)ParseDouble(parts, 1, 0.0);
                float b = (float)ParseDouble(parts, 2, 0.0);
                return _visuals.SetDebugColor(r, g, b);
            }
            return _visuals.DebugInfo();
        }

        private string CommandRepair(string args)
        {
            string report = BlastDamage.RepairAll();
            _lastDamageReport = report;
            return report;
        }

        private string CommandBdaProbe(string args)
        {
            return BdaBridge.Describe();
        }

        private string CommandBdaTest(string args)
        {
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null) throw new InvalidOperationException("No active vessel; load a flight scene first.");
            string[] parts = SplitArguments(args);
            double yieldKt = ParseDouble(parts, 0, 15.0);
            double distance = ParseDouble(parts, 1, DefaultDistance);
            string mode = parts.Length > 2 ? parts[2] : "explosionfx";
            CelestialBody body = vessel.mainBody;
            PQS pqs = body == null ? null : body.pqsController;
            if (pqs == null) throw new InvalidOperationException("Active vessel has no terrain PQS.");
            Vector3d up;
            Vector3d tangent;
            GetVesselSurfaceFrame(vessel, pqs, out up, out tangent);
            Vector3d direction = DirectionAtDistance(pqs, up, tangent, distance);
            Vector3d worldD = pqs.transform.TransformPoint(direction * pqs.GetSurfaceHeight(direction));
            Vector3 world = new Vector3((float)worldD.x, (float)worldD.y, (float)worldD.z);
            if (string.Equals(mode, "nukefx", StringComparison.OrdinalIgnoreCase))
            {
                BdaBridge.SimulateNukeFx(world, (float)yieldKt, 0f, "bda-test-nuke");
            }
            else
            {
                BdaBridge.SimulateExplosionFx(world, yieldKt * 1.0e6, "bda-test-explosion");
            }
            BdaBridge.OnUpdate();
            return "bdaTest mode=" + mode + " yieldKt=" + F(yieldKt) + " pending=" + BdaBridge.PendingCount + " result=" + BdaBridge.LastResult;
        }

        private string CommandDamage(string args)
        {
            return BlastDamage.Summary() + " lastDamage=" + (string.IsNullOrEmpty(_lastDamageReport) ? "-" : _lastDamageReport);
        }

        private string CommandTestSave(string args)
        {
            if (HighLogic.CurrentGame == null || string.IsNullOrEmpty(HighLogic.SaveFolder))
            {
                throw new InvalidOperationException("No active game save.");
            }

            if (HighLogic.LoadedScene == GameScenes.MAINMENU)
            {
                throw new InvalidOperationException("Cannot save from the main menu.");
            }

            // Plain GamePersistence.SaveGame(game, ...) serializes game.scenarios as-is.
            // The live ScenarioRunner is only written into those proto modules by
            // game.Updated(), which is what KSP's quick-save path uses before saving.
            Game updated = HighLogic.CurrentGame.Updated();
            updated.startScene = GameScenes.FLIGHT;
            string path = GamePersistence.SaveGame(
                updated,
                "persistent",
                HighLogic.SaveFolder,
                SaveMode.OVERWRITE);
            return "saved folder=" + HighLogic.SaveFolder + " result=" + path;
        }

        private string CommandTestQuickSave(string args)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                throw new InvalidOperationException("test.quicksave must be run in flight.");
            }

            if (HighLogic.CurrentGame == null || string.IsNullOrEmpty(HighLogic.SaveFolder))
            {
                throw new InvalidOperationException("No active game save.");
            }

            Game updated = HighLogic.CurrentGame.Updated();
            updated.startScene = GameScenes.FLIGHT;
            GameEvents.onGameAboutToQuicksave.Fire();
            string path = GamePersistence.SaveGame(
                updated,
                "quicksave",
                HighLogic.SaveFolder,
                SaveMode.BACKUP);
            return "saved folder=" + HighLogic.SaveFolder + " file=quicksave result=" + path;
        }

        private string CommandTestQuickLoad(string args)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                throw new InvalidOperationException("test.quickload must be run in flight.");
            }

            QuickSaveLoad controller = QuickSaveLoad.fetch;
            if (controller == null)
            {
                controller = UnityEngine.Object.FindObjectOfType<QuickSaveLoad>();
            }
            if (controller == null)
            {
                throw new InvalidOperationException("QuickSaveLoad controller is not present.");
            }

            MethodInfo method = typeof(QuickSaveLoad).GetMethod(
                "quickLoad",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new Type[] { typeof(string), typeof(string) },
                null);
            if (method == null)
            {
                throw new InvalidOperationException("QuickSaveLoad.quickLoad was not found.");
            }

            try
            {
                method.Invoke(controller, new object[] { "quicksave", HighLogic.SaveFolder });
            }
            catch (TargetInvocationException e)
            {
                Exception inner = e.InnerException ?? e;
                throw new InvalidOperationException("quickLoad failed: " + inner.GetType().Name + ": " + inner.Message);
            }

            return "loading=quicksave folder=" + HighLogic.SaveFolder;
        }

        private string CommandTestShift(string args)
        {
            string[] parts = SplitArguments(args);
            double seconds = ParseDouble(parts, 0, 0.0);
            double before = Planetarium.GetUniversalTime();
            Planetarium.SetUniversalTime(before + seconds);
            return "ut=" + F(before + seconds) + " shifted=" + F(seconds);
        }

        private string CommandTestMenu(string args)
        {
            if (HighLogic.LoadedScene == GameScenes.MAINMENU)
            {
                return "already=MAINMENU";
            }

            HighLogic.LoadScene(GameScenes.MAINMENU);
            return "loading=MAINMENU";
        }

        private string CommandTestLoadFlight(string args)
        {
            if (HighLogic.LoadedScene != GameScenes.MAINMENU)
            {
                throw new InvalidOperationException("test.loadflight must be run from the main menu (use test.menu first).");
            }

            string folder = args == null ? string.Empty : args.Trim();
            if (folder.Length == 0)
            {
                throw new InvalidOperationException("Usage: test.loadflight <saveFolderName>");
            }
            if (folder.IndexOf('/') >= 0 || folder.IndexOf('\\') >= 0 || folder == ".." || folder == ".")
            {
                throw new InvalidOperationException("Save folder must be a single folder name.");
            }

            ConfigNode config = GamePersistence.LoadSFSFile("persistent", folder);
            if (config == null)
            {
                throw new InvalidOperationException("Save not found: " + folder);
            }

            Game game = GamePersistence.LoadGameCfg(config, "persistent", true, false);
            if (game == null)
            {
                throw new InvalidOperationException("Save failed compatibility checks: " + folder);
            }

            game.startScene = GameScenes.FLIGHT;
            HighLogic.CurrentGame = game;
            HighLogic.SaveFolder = folder;

            GamePersistence.UpdateScenarioModules(game);
            GamePersistence.SaveGame(game, "persistent", folder, SaveMode.OVERWRITE);
            GameEvents.onGameStatePostLoad.Fire(config);
            game.Start();

            return "loading=FLIGHT folder=" + folder;
        }

        private ImpactEvent FindLastImpact(out string affectedBody)
        {
            ImpactEvent best = null;
            affectedBody = null;
            foreach (KeyValuePair<string, List<ImpactEvent>> pair in _data.Bodies)
            {
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    if (best == null || pair.Value[i].Id > best.Id)
                    {
                        best = pair.Value[i];
                        affectedBody = pair.Key;
                    }
                }
            }
            return best;
        }

        private ImpactEvent FindImpactById(int id, out string affectedBody)
        {
            affectedBody = null;
            foreach (KeyValuePair<string, List<ImpactEvent>> pair in _data.Bodies)
            {
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    if (pair.Value[i].Id == id)
                    {
                        affectedBody = pair.Key;
                        return pair.Value[i];
                    }
                }
            }
            return null;
        }

        private BodyState FindStateByBodyName(string bodyName)
        {
            if (!_cacheBuilt)
            {
                EnsureBodyCache();
            }

            foreach (BodyState state in _byPqs.Values)
            {
                if (string.Equals(state.Name, bodyName, StringComparison.OrdinalIgnoreCase))
                {
                    return state;
                }
            }
            return null;
        }

        private void ScheduleRebuild(PQS pqs, float delay)
        {
            if (pqs == null)
            {
                return;
            }

            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                return;
            }

            _pendingRebuilds[pqs] = Time.unscaledTime + delay;
        }

        private void ScheduleRebuildForAllImpacts(float delay)
        {
            foreach (BodyState state in _byPqs.Values)
            {
                if (state.Impacts.Count > 0)
                {
                    ScheduleRebuild(state.Pqs, delay);
                }
            }
        }

        private void ProcessPendingRebuilds()
        {
            if (_pendingRebuilds.Count == 0 || HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                return;
            }

            float now = Time.unscaledTime;
            List<PQS> ready = null;
            foreach (KeyValuePair<PQS, float> pair in _pendingRebuilds)
            {
                if (now >= pair.Value)
                {
                    if (ready == null)
                    {
                        ready = new List<PQS>();
                    }
                    ready.Add(pair.Key);
                }
            }

            if (ready == null)
            {
                return;
            }

            for (int i = 0; i < ready.Count; i++)
            {
                PQS pqs = ready[i];
                _pendingRebuilds.Remove(pqs);
                if (pqs == null || !pqs.isActive || !pqs.isAlive)
                {
                    continue;
                }

                RebuildPqsImmediate(pqs, "scheduled");
            }
        }

        /// <summary>立即执行一次 PQS 球体重建；返回耗时毫秒。</summary>
        internal double RebuildPqsImmediate(PQS pqs, string tag)
        {
            if (pqs == null || !pqs.isActive || !pqs.isAlive)
            {
                return -1.0;
            }
            _pendingRebuilds.Remove(pqs);
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                pqs.RebuildSphere();
                stopwatch.Stop();
                _rebuildCount++;
                _lastRebuildMs = stopwatch.Elapsed.TotalMilliseconds;
                _context.Log("PQS rebuilt body=" + SafePqsName(pqs) +
                             " count=" + _rebuildCount +
                             " invokeMs=" + F(_lastRebuildMs) +
                             " tag=" + (string.IsNullOrEmpty(tag) ? "-" : tag));
                BlastDamage.OnPqsRebuilt(pqs);
                if (_visuals != null) _visuals.OnPqsRebuilt(pqs);
                return _lastRebuildMs;
            }
            catch (Exception e)
            {
                _lastError = "PQS rebuild failed: " + e.GetType().Name + ": " + e.Message;
                _context.Log(_lastError);
                return -1.0;
            }
        }

        internal void CinematicCancelRebuild(PQS pqs)
        {
            if (pqs != null)
            {
                _pendingRebuilds.Remove(pqs);
            }
        }

        internal string CinematicTriggerImpact(
            CelestialBody body, PQS pqs, Vector3d direction, double yieldKt,
            float angleDeg, float headingDeg, string source, string weaponName, bool applyBlastDamage)
        {
            BodyState state = GetState(pqs);
            if (state == null)
            {
                return "ERR no loaded state for body";
            }
            return TriggerYieldExplosion(state, body, pqs, direction, yieldKt, angleDeg, headingDeg, source, weaponName, applyBlastDamage);
        }

        /// <summary>返回该天体最近添加的撞击事件（用于电影录制时逐帧驱动弹坑生长）。</summary>
        internal ImpactEvent GetLastImpactEvent(PQS pqs)
        {
            BodyState state = GetState(pqs);
            if (state == null || state.Impacts == null || state.Impacts.Count == 0)
            {
                return null;
            }
            return state.Impacts[state.Impacts.Count - 1];
        }

        internal string GameRootPath
        {
            get { return _context == null ? string.Empty : (_context.GameRoot ?? string.Empty); }
        }

        internal void LogCinematic(string message)
        {
            LogMessage("[cine] " + message);
        }

        internal void LogVesselImpact(string message)
        {
            LogMessage("[vessel-impact] " + message);
        }

        private string CommandVesselImpacts(string args)
        {
            return VesselImpactSystem.Status();
        }

        /// <summary>
        /// 真实载具触地：按撞击前整船质量与对地速度计算动能并换算 TNT 当量，
        /// 由速度方向给出撞击仰角/方位角，走既有弹坑-水体连通性-建筑伤害链路。
        /// </summary>
        internal string HandleVesselImpact(
            Vessel vessel, double massKg, double speed, Vector3d worldVelocity, Vector3 worldPos)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                return "skipped=not-flight";
            }
            if (vessel == null)
            {
                return "skipped=null-vessel";
            }
            CelestialBody body = vessel.mainBody;
            if (body == null || body.pqsController == null)
            {
                return "skipped=no-pqs";
            }
            PQS pqs = body.pqsController;
            BodyState state = GetState(pqs);
            if (state == null)
            {
                return "skipped=no-body-state";
            }
            if (massKg <= 0.0 || speed <= 0.0 || double.IsNaN(massKg) || double.IsNaN(speed))
            {
                return "skipped=zero-energy";
            }

            // 动能换算 TNT 当量：1 kt = 4.184e12 J
            double kineticJ = 0.5 * massKg * speed * speed;
            double yieldKt = kineticJ / 4.184e12;
            string head = "kineticMJ=" + F(kineticJ / 1.0e6) +
                          " yieldKt=" + F(yieldKt);

            if (yieldKt < VesselImpactSystem.MinYieldKt)
            {
                return "skipped=below-threshold " + head;
            }

            Vector3d localPos = pqs.transform.InverseTransformPoint(worldPos);
            if (localPos.sqrMagnitude < 1.0 || double.IsNaN(localPos.x))
            {
                return "skipped=bad-position";
            }
            Vector3d direction = localPos.normalized;

            Vector3d localVel = pqs.transform.InverseTransformDirection(worldVelocity);
            double vlen = localVel.magnitude;
            double angleDeg = 90.0;
            double headingDeg = 90.0;
            if (vlen > 1.0e-3)
            {
                Vector3d vdir = localVel / vlen;
                Vector3d axis = pqs.transform.InverseTransformDirection(body.transform.up);
                Vector3d north = axis - direction * Vector3d.Dot(axis, direction);
                if (north.sqrMagnitude < 1e-10) north = Vector3d.Cross(direction, Vector3d.up);
                if (north.sqrMagnitude < 1e-10) north = Vector3d.Cross(direction, Vector3d.forward);
                north = north.normalized;
                Vector3d east = Vector3d.Cross(north, direction).normalized;

                // 撞击仰角：速度向下分量与地表法线的夹角（90=垂直向下，越小越掠射）
                double sinElev = -Vector3d.Dot(vdir, direction);
                if (sinElev < 0.0) sinElev = 0.0;
                if (sinElev > 1.0) sinElev = 1.0;
                angleDeg = Math.Asin(sinElev) * 180.0 / Math.PI;
                if (angleDeg < 1.0) angleDeg = 1.0;
                if (angleDeg > 90.0) angleDeg = 90.0;

                Vector3d horizontal = vdir - direction * Vector3d.Dot(vdir, direction);
                if (horizontal.sqrMagnitude > 1e-10)
                {
                    double h = Math.Atan2(
                        Vector3d.Dot(horizontal, east),
                        Vector3d.Dot(horizontal, north)) * 180.0 / Math.PI;
                    if (h < 0.0) h += 360.0;
                    headingDeg = h;
                }
            }

            string result = TriggerYieldExplosion(
                state, body, pqs, direction, yieldKt,
                (float)angleDeg, (float)headingDeg,
                "vessel.impact", vessel.GetDisplayName(), true);

            return head +
                   " angleDeg=" + F(angleDeg) +
                   " headingDeg=" + F(headingDeg) +
                   " -> " + result;
        }

        private string SafePqsName(PQS pqs)
        {
            BodyState state;
            return _byPqs.TryGetValue(pqs, out state) ? state.Name : "?";
        }

        private void OnFlightReady()
        {
            RefreshBodyCache();
            SceneDiagnostics.RepairSession("");
            if (_data.TotalImpactCount() > 0)
            {
                ScheduleRebuildForAllImpacts(0.8f);
            }
            RebuildVisuals();
        }

        private void OnLevelWasLoadedGUIReady(GameScenes scene)
        {
            ClearFocus();
            if (_visuals != null)
            {
                _visuals.Clear();
            }
            InvalidateBodyCache();
        }

        public void OnScenarioLoaded()
        {
            LoadFromStore();
            if (HighLogic.LoadedScene == GameScenes.FLIGHT && _data.TotalImpactCount() > 0)
            {
                RefreshBodyCache();
                ScheduleRebuildForAllImpacts(0.8f);
            }
            RebuildVisuals();
        }

        public void OnUpdate()
        {
            if (_context == null) return;
            if (_context.ScenarioRevision != _seenScenarioRevision)
            {
                LoadFromStore();
                if (HighLogic.LoadedScene == GameScenes.FLIGHT && _data.TotalImpactCount() > 0)
                {
                    RefreshBodyCache();
                    ScheduleRebuildForAllImpacts(0.8f);
                }
                RebuildVisuals();
            }

            ProcessPendingRebuilds();
            BdaBridge.OnUpdate();
            BlastDamage.Tick();
            VesselImpactSystem.Tick();
            CinematicSystem.Tick();

            if (_visuals != null)
            {
                _visuals.Update(Time.deltaTime);
                if (HighLogic.LoadedScene == GameScenes.FLIGHT &&
                    _cacheBuilt &&
                    _visuals.Count == 0 &&
                    _data.TotalImpactCount() > 0 &&
                    FlightGlobals.ActiveVessel != null &&
                    Time.unscaledTime >= _nextVisualSyncAttempt)
                {
                    _nextVisualSyncAttempt = Time.unscaledTime + 1.5f;
                    RebuildVisuals();
                }
            }

            if (_focusPqs != null && _focusObject != null && _focusPqs.target != _focusObject.transform)
            {
                _focusPqs.SetTarget(_focusObject.transform);
            }
        }

        public void OnFixedUpdate()
        {
        }

        public void OnGui()
        {
        }

        public void Shutdown()
        {
            GameEvents.onFlightReady.Remove(OnFlightReady);
            GameEvents.onLevelWasLoadedGUIReady.Remove(OnLevelWasLoadedGUIReady);
            ClearFocus();

            if (_visuals != null)
            {
                _visuals.Clear();
                _visuals = null;
            }
            TerrainExplosionApi.Handler = null;
            BdaBridge.Reset();
            BlastDamage.ClearPending();
            CinematicSystem.Abort();
            VesselImpactSystem.Shutdown();

            if (_harmony != null)
            {
                _harmony.UnpatchAll(_context.HarmonyId);
                _harmony = null;
            }

            if (_active == this)
            {
                _active = null;
            }

            _pendingRebuilds.Clear();
            if (_context != null)
            {
                _context.Log("terrain payload shutting down; stored impacts=" + _data.TotalImpactCount());
            }
            _context = null;
        }

        private static void ValidateImpact(double radius, double depthRatio)
        {
            if (double.IsNaN(radius) || double.IsInfinity(radius) || radius <= 0.0)
            {
                throw new InvalidOperationException("Radius must be greater than zero.");
            }
            if (radius > 5000.0)
            {
                throw new InvalidOperationException("Radius is limited to 5000 metres in this prototype.");
            }
            if (double.IsNaN(depthRatio) || depthRatio <= 0.0 || depthRatio > 0.8)
            {
                throw new InvalidOperationException("Depth ratio must be in (0, 0.8].");
            }
        }

        private static string[] SplitArguments(string args)
        {
            if (string.IsNullOrEmpty(args))
            {
                return new string[0];
            }
            return args.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static double ParseDouble(string[] parts, int index, double fallback)
        {
            if (parts.Length <= index)
            {
                return fallback;
            }

            double value;
            if (!double.TryParse(parts[index], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                throw new InvalidOperationException("Not a number: " + parts[index]);
            }
            return value;
        }

        private static void DirectionToLatLon(CelestialBody body, PQS pqs, Vector3d direction, out double lat, out double lon)
        {
            Vector3d localPosition = direction * pqs.radius;
            Vector3d worldPosition = pqs.transform.TransformPoint(localPosition);
            lat = body.GetLatitude(worldPosition);
            lon = body.GetLongitude(worldPosition);
        }

        private static string F(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string SafeValue(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }
    }
}
