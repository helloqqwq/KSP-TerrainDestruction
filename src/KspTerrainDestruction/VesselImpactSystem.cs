using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 真实载具撞击地形检测：
    /// - 每帧缓存已加载载具的质量与对地速度（用于碰撞瞬间取撞击前动能）。
    /// - 监听 KSP 原生碰撞路径：
    ///   1) Harmony 前缀 Part.HandleCollision(Collision)：正常物理触地碰撞；
    ///   2) Harmony 前缀 Vessel.CheckKill()：高速穿透碰撞网格时 KSP 的“崩穿地形”分支。
    /// - 用动能 E = 0.5 m v^2 换算 TNT 当量（1 kt = 4.184e12 J），交给地形系统生成对应弹坑。
    /// </summary>
    internal static class VesselImpactSystem
    {
        // 低于该当量（约 418 MJ）的碰撞不写入地形数据，避免产生大量无可见意义的微小事件。
        public const double MinYieldKt = 1.0e-4;

        private sealed class Sample
        {
            public double MassKg;
            public double Speed;
            public Vector3d Velocity;
            public Vector3 WorldPos;
            public float Time;
        }

        private static TerrainPayload _payload;
        private static bool _initialized;
        private static bool _processing;
        private static int _impactCount;
        private static string _lastReport = "-";
        private static float _nextPrune;

        private static readonly Dictionary<Guid, Sample> Samples = new Dictionary<Guid, Sample>();
        private static readonly Dictionary<Guid, float> Cooldowns = new Dictionary<Guid, float>();

        public static void Initialize(TerrainPayload payload)
        {
            Shutdown();
            _payload = payload;
            _impactCount = 0;
            _lastReport = "-";
            Samples.Clear();
            Cooldowns.Clear();
            _initialized = true;
        }

        public static void Shutdown()
        {
            _initialized = false;
            _processing = false;
            _payload = null;
            Samples.Clear();
            Cooldowns.Clear();
        }

        /// <summary>Harmony 前缀：Part.HandleCollision(Collision) 每次碰撞都会调用。</summary>
        private static void PartCollisionPrefix(Part __instance, Collision c)
        {
            if (!_initialized || _payload == null || _processing) return;
            if (__instance == null || c == null) return;
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;
            float relSpeed = c.relativeVelocity.magnitude;
            if (relSpeed < 12f) return;

            // 仅处理撞到行星地形（PQ）的碰撞，忽略部件互撞、建筑/地面设施碰撞。
            bool terrain = false;
            try
            {
                if (c.gameObject != null && c.gameObject.GetComponent<PQ>() != null) terrain = true;
                else if (c.collider != null && c.collider.GetComponent<PQ>() != null) terrain = true;
            }
            catch (Exception)
            {
            }
            if (!terrain) return;
            HandleImpact(__instance.vessel, "part-ground");
        }

        /// <summary>Harmony 前缀：Vessel.CheckKill() 崩穿地形分支前拦下并结算撞击动能。</summary>
        private static void VesselCheckKillPrefix(Vessel __instance)
        {
            if (!_initialized || _payload == null || _processing) return;
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;
            if (__instance == null || __instance.parts == null || __instance.parts.Count == 0) return;
            if (__instance.LandedOrSplashed) return;
            // 非活动载具在气压内被“在轨销毁”不是撞地，不结算
            if (FlightGlobals.ready && __instance.packed && __instance != FlightGlobals.ActiveVessel) return;
            double altitude = __instance.altitude;
            double terrain = __instance.terrainAltitude;
            double limit = terrain == -1.0 ? -250.0 : terrain;
            if (altitude >= limit) return;
            HandleImpact(__instance, "terrain-penetration");
        }

        private static void HandleImpact(Vessel vessel, string reason)
        {
            if (!_initialized || _payload == null || _processing) return;
            if (vessel == null || vessel.parts == null || vessel.parts.Count == 0) return;
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;

            float now = Time.unscaledTime;
            float lastCrash;
            if (Cooldowns.TryGetValue(vessel.id, out lastCrash) && now - lastCrash < 2.0f)
            {
                // 同一载具多部件同时触地，只按整船一次动能结算。
                return;
            }

            Sample s;
            if (!Samples.TryGetValue(vessel.id, out s) || now - s.Time > 3.0f)
            {
                // 没有上一帧采样时的兜底：用当前状态估算（碰撞后速度可能略低）。
                s = new Sample
                {
                    MassKg = vessel.GetTotalMass() * 1000.0,
                    Speed = vessel.srf_velocity.magnitude,
                    Velocity = vessel.srf_velocity,
                    WorldPos = vessel.GetWorldPos3D(),
                    Time = now
                };
            }

            Cooldowns[vessel.id] = now;
            _processing = true;
            try
            {
                string result = _payload.HandleVesselImpact(
                    vessel, s.MassKg, s.Speed, s.Velocity, s.WorldPos);
                _impactCount++;
                _lastReport = "reason=" + reason +
                              " vessel=" + vessel.GetDisplayName() +
                              " type=" + vessel.vesselType +
                              " massKg=" + s.MassKg.ToString("F1", CultureInfo.InvariantCulture) +
                              " speed=" + s.Speed.ToString("F2", CultureInfo.InvariantCulture) +
                              " -> " + result;
                _payload.LogVesselImpact(_lastReport);
            }
            catch (Exception e)
            {
                _lastReport = "error=" + e.GetType().Name + ": " + e.Message;
                _payload.LogVesselImpact(_lastReport);
            }
            finally
            {
                _processing = false;
            }
        }

        /// <summary>每帧采样载具质量与速度，供物理碰撞回调中读取撞击前状态。</summary>
        public static void Tick()
        {
            if (!_initialized || _payload == null) return;
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;

            float now = Time.unscaledTime;
            List<Vessel> loaded = FlightGlobals.VesselsLoaded;
            if (loaded != null)
            {
                for (int i = 0; i < loaded.Count; i++)
                {
                    Vessel v = loaded[i];
                    if (v == null || v.parts == null || v.parts.Count == 0) continue;
                    if (v.mainBody == null) continue;
                    try
                    {
                        Sample s;
                        if (!Samples.TryGetValue(v.id, out s))
                        {
                            s = new Sample();
                            Samples[v.id] = s;
                        }
                        s.MassKg = v.GetTotalMass() * 1000.0;
                        Vector3d vel = v.srf_velocity;
                        s.Speed = vel.magnitude;
                        s.Velocity = vel;
                        s.WorldPos = v.GetWorldPos3D();
                        s.Time = now;
                    }
                    catch (Exception)
                    {
                        // 载具正在销毁或部件列表变化时的瞬态异常，忽略。
                    }
                }
            }

            if (now >= _nextPrune)
            {
                _nextPrune = now + 5.0f;
                if (Samples.Count > 0)
                {
                    List<Guid> remove = null;
                    foreach (KeyValuePair<Guid, Sample> pair in Samples)
                    {
                        if (now - pair.Value.Time > 3.0f)
                        {
                            if (remove == null) remove = new List<Guid>();
                            remove.Add(pair.Key);
                        }
                    }
                    if (remove != null)
                    {
                        for (int i = 0; i < remove.Count; i++) Samples.Remove(remove[i]);
                    }
                }
                if (Cooldowns.Count > 0)
                {
                    List<Guid> remove = null;
                    foreach (KeyValuePair<Guid, float> pair in Cooldowns)
                    {
                        if (now - pair.Value > 15.0f)
                        {
                            if (remove == null) remove = new List<Guid>();
                            remove.Add(pair.Key);
                        }
                    }
                    if (remove != null)
                    {
                        for (int i = 0; i < remove.Count; i++) Cooldowns.Remove(remove[i]);
                    }
                }
            }
        }

        public static string Status()
        {
            return "initialized=" + _initialized +
                   " impacts=" + _impactCount +
                   " trackedVessels=" + Samples.Count +
                   " cooldowns=" + Cooldowns.Count +
                   " minYieldKt=" + MinYieldKt.ToString("E2", CultureInfo.InvariantCulture) +
                   " last=[" + _lastReport + "]";
        }
    }
}
