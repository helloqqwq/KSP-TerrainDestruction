using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 爆炸对场景实体造成破坏：KSC 静态建筑（DestructibleBuilding）按爆炸影响角半径拆除，
    /// 飞船/残骸部件在致死半径内爆炸、外圈受冲击推力。
    /// </summary>
    internal static class BlastDamage
    {
        private sealed class PendingSweep
        {
            public float DueTime;
            public PQS Pqs;
            public string BodyName;
            public Vector3d Direction;
            public double CosOuter;
        }

        private static readonly List<PendingSweep> Pending = new List<PendingSweep>();
        public static readonly List<Vector3> LastDemolishedPositions = new List<Vector3>();
        public static string LastDeferredReport = "";

        public static void ClearPending()
        {
            Pending.Clear();
            LastDemolishedPositions.Clear();
            LastDeferredReport = "";
        }

        public static void Tick()
        {
            if (Pending.Count == 0) return;
            float now = Time.time;
            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                if (Pending[i].DueTime > now) continue;
                PendingSweep p = Pending[i];
                Pending.RemoveAt(i);
                if (p.Pqs == null) continue;
                int count = DemolishBuildings(p.Pqs, p.BodyName, p.Direction, p.CosOuter);
                LastDeferredReport = "fallback-demolished=" + count;
                Debug.Log("[TerrainLab] deferred building sweep " + LastDeferredReport);
            }
        }

        // PQS.RebuildSphere 会触发原版重置建筑状态；在重建完成后立刻重新拆除影响范围内的建筑。
        public static void OnPqsRebuilt(PQS pqs)
        {
            if (pqs == null || Pending.Count == 0) return;
            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                if (Pending[i].Pqs != pqs) continue;
                PendingSweep p = Pending[i];
                Pending.RemoveAt(i);
                int count = DemolishBuildings(p.Pqs, p.BodyName, p.Direction, p.CosOuter);
                LastDeferredReport = "post-rebuild-demolished=" + count;
                Debug.Log("[TerrainLab] post-rebuild building sweep " + LastDeferredReport);
            }
        }

        private static int DemolishBuildings(PQS pqs, string bodyName, Vector3d dir, double cosOuter)
        {
            int demolished = 0;
            int intactAfter = 0;
            if (!string.Equals(bodyName, "Kerbin", StringComparison.OrdinalIgnoreCase)) return 0;
            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            for (int i = 0; i < buildings.Length; i++)
            {
                DestructibleBuilding b = buildings[i];
                if (b == null || !b.gameObject.activeInHierarchy) continue;
                Vector3d local = pqs.transform.InverseTransformPoint(b.transform.position).normalized;
                if (Vector3d.Dot(local, dir) < cosOuter) continue;
                if (!b.IsIntact || b.IsDestroyed) continue;
                try
                {
                    Vector3 bpos = b.transform.position;
                    b.Demolish();
                    demolished++;
                    if (b.IsIntact) intactAfter++;
                    if (LastDemolishedPositions.Count < 10) LastDemolishedPositions.Add(bpos);
                }
                catch (Exception e)
                {
                    try { b.gameObject.SetActive(false); } catch { }
                    demolished++;
                    Debug.LogWarning("[TerrainLab] building demolish fallback " + b.name + ": " + e.Message);
                }
            }
            if (intactAfter > 0)
            {
                Debug.Log("[TerrainLab] deferred sweep still-intact=" + intactAfter);
            }
            return demolished;
        }

        public static string Apply(CelestialBody body, PQS pqs, ImpactEvent impact)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return "skipped(not flight)";
            if (body == null || pqs == null || impact == null) return "skipped(null)";

            Vector3d dir = new Vector3d(impact.DirX, impact.DirY, impact.DirZ).normalized;
            double surfHeight = pqs.GetSurfaceHeight(dir);
            Vector3d centerWorldD = pqs.transform.TransformPoint(dir * surfHeight);
            Vector3 centerWorld = new Vector3((float)centerWorldD.x, (float)centerWorldD.y, (float)centerWorldD.z);

            double bodyRadius = pqs.radius > 1.0 ? pqs.radius : 600000.0;
            double outerAngle = Math.Min(impact.OuterRadius / bodyRadius, Math.PI);
            double cosOuter = Math.Cos(outerAngle);
            double killRadius = impact.OuterRadius * 0.55;
            double pushRadius = impact.OuterRadius;
            double pushSpeed = impact.YieldKt > 0.0
                ? Math.Min(120.0, 30.0 * Math.Pow(impact.YieldKt, 0.25))
                : 25.0;

            // 先处理载具（part.explode 可能触发 KSP 内部事件链），再拆除静态建筑，
            // 避免建筑刚拆除后的状态被载具销毁流程覆盖。
            int partsExploded = 0;
            int vesselsHit = 0;
            if (FlightGlobals.VesselsLoaded != null)
            {
                List<Vessel> vessels = new List<Vessel>(FlightGlobals.VesselsLoaded);
                for (int vi = 0; vi < vessels.Count; vi++)
                {
                    Vessel vessel = vessels[vi];
                    if (vessel == null || vessel.parts == null || vessel.parts.Count == 0) continue;
                    if (vessel.mainBody != body) continue;
                    bool vesselCounted = false;
                    List<Part> parts = new List<Part>(vessel.parts);
                    for (int pi = 0; pi < parts.Count; pi++)
                    {
                        Part part = parts[pi];
                        if (part == null) continue;
                        double dist = ((Vector3d)part.transform.position - centerWorldD).magnitude;
                        if (dist > pushRadius) continue;
                        if (!vesselCounted)
                        {
                            vesselCounted = true;
                            vesselsHit++;
                        }
                        if (part.State == PartStates.DEAD) continue;
                        if (dist <= killRadius)
                        {
                            try
                            {
                                part.explode();
                                partsExploded++;
                            }
                            catch (Exception e)
                            {
                                Debug.LogWarning("[TerrainLab] part explode failed " + part.name + ": " + e.Message);
                                try { part.Die(); partsExploded++; } catch { }
                            }
                        }
                        else if (part.rb != null)
                        {
                            Vector3 away = part.transform.position - centerWorld;
                            if (away.sqrMagnitude < 0.01f) away = Vector3.up;
                            away.Normalize();
                            float strength = (float)(pushSpeed * (1.0 - dist / pushRadius));
                            if (strength > 0.5f)
                            {
                                part.rb.AddForce(away * strength, ForceMode.VelocityChange);
                            }
                        }
                    }
                }
            }

            int buildingsChecked = 0;
            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            if (string.Equals(body.bodyName, "Kerbin", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < buildings.Length; i++)
                {
                    DestructibleBuilding b = buildings[i];
                    if (b == null || !b.gameObject.activeInHierarchy) continue;
                    buildingsChecked++;
                }
            }
            LastDemolishedPositions.Clear();
            int buildingsDemolished = DemolishBuildings(pqs, body.bodyName, dir, cosOuter);
            int intactAfterDemolish = 0;
            // PQS 重建会重置建筑状态，登记一次重建后的重新拆除（8 秒兜底）。
            Pending.Add(new PendingSweep
            {
                DueTime = Time.time + 8.0f,
                Pqs = pqs,
                BodyName = body.bodyName,
                Direction = dir,
                CosOuter = cosOuter
            });

            return "buildings=" + buildingsDemolished + "/" + buildingsChecked +
                   " intactAfter=" + intactAfterDemolish +
                   " vessels=" + vesselsHit +
                   " partsExploded=" + partsExploded +
                   " radius=" + impact.OuterRadius.ToString("F0", CultureInfo.InvariantCulture) +
                   " killRadius=" + killRadius.ToString("F0", CultureInfo.InvariantCulture);
        }

        public static string RepairAll()
        {
            ClearPending();
            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            int repaired = 0;
            int total = 0;
            for (int i = 0; i < buildings.Length; i++)
            {
                DestructibleBuilding b = buildings[i];
                if (b == null) continue;
                total++;
                if (b.IsIntact && !b.IsDestroyed) continue;
                try
                {
                    b.Reset();
                    repaired++;
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[TerrainLab] building reset failed " + b.name + ": " + e.Message);
                }
            }
            return "repaired=" + repaired + "/" + total;
        }

        public static string Summary()
        {
            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            int total = 0;
            int intact = 0;
            int destroyed = 0;
            int collapsing = 0;
            for (int i = 0; i < buildings.Length; i++)
            {
                DestructibleBuilding b = buildings[i];
                if (b == null) continue;
                total++;
                if (b.IsIntact) intact++;
                else if (b.IsDestroyed) destroyed++;
                else collapsing++;
            }
            return "buildings=" + total + " intact=" + intact + " collapsing=" + collapsing + " destroyed=" + destroyed;
        }
    }
}
