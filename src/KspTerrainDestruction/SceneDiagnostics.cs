using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 临时运行时诊断：枚举 KSC 建筑、海洋对象、着色器与渲染设置。
    /// 仅在开发阶段通过 TCP 命令调用。
    /// </summary>
    internal static class SceneDiagnostics
    {
        public static string Buildings(string args)
        {
            var sb = new StringBuilder();
            Vessel vessel = FlightGlobals.ActiveVessel;
            Vector3d vesselPos = vessel == null ? Vector3d.zero : vessel.GetWorldPos3D();
            CelestialBody body = vessel == null ? null : vessel.mainBody;

            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            sb.Append("scene=").Append(HighLogic.LoadedScene).Append(" destructibles=").Append(buildings.Length);
            for (int i = 0; i < buildings.Length; i++)
            {
                DestructibleBuilding b = buildings[i];
                if (b == null) continue;
                Vector3 pos = b.transform.position;
                double dist = vessel == null ? -1.0 : ((Vector3d)pos - vesselPos).magnitude;
                double alt = body == null ? 0.0 : body.GetAltitude(pos);
                sb.Append(" | [").Append(i).Append("] name=").Append(b.name)
                  .Append(" id=").Append(string.IsNullOrEmpty(b.id) ? "-" : b.id)
                  .Append(" active=").Append(b.gameObject.activeInHierarchy)
                  .Append(" intact=").Append(b.IsIntact)
                  .Append(" destroyed=").Append(b.IsDestroyed)
                  .Append(" dmg=").Append(b.Damage.ToString("F1", CultureInfo.InvariantCulture))
                  .Append(" dist=").Append(dist.ToString("F0", CultureInfo.InvariantCulture))
                  .Append(" alt=").Append(alt.ToString("F0", CultureInfo.InvariantCulture))
                  .Append(" parent=").Append(PathOf(b.transform));
                Renderer[] renderers = b.GetComponentsInChildren<Renderer>(true);
                sb.Append(" renderers=").Append(renderers.Length);
                if (renderers.Length > 0 && renderers[0] != null)
                {
                    sb.Append(" r0=").Append(renderers[0].GetType().Name).Append("/").Append(renderers[0].name);
                }
                Component[] comps = b.GetComponentsInChildren<Component>(true);
                var types = new HashSet<string>();
                for (int c = 0; c < comps.Length; c++)
                {
                    if (comps[c] != null) types.Add(comps[c].GetType().Name);
                }
                sb.Append(" comps=").Append(string.Join(",", new List<string>(types).ToArray()));
            }

            // 额外搜索没有 DestructibleBuilding 的 KSC 相关对象
            PQSCity[] cities = UnityEngine.Object.FindObjectsOfType<PQSCity>();
            sb.Append(" || pqscities=").Append(cities.Length);
            for (int i = 0; i < cities.Length && i < 40; i++)
            {
                PQSCity c = cities[i];
                if (c == null) continue;
                double dist = vessel == null ? -1.0 : ((Vector3d)c.transform.position - vesselPos).magnitude;
                sb.Append(" | city=").Append(c.name)
                  .Append(" active=").Append(c.gameObject.activeInHierarchy)
                  .Append(" dist=").Append(dist.ToString("F0", CultureInfo.InvariantCulture))
                  .Append(" children=").Append(c.transform.childCount);
            }
            return sb.ToString();
        }

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            int guard = 0;
            while (t != null && guard++ < 8)
            {
                parts.Add(t.name);
                t = t.parent;
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        public static string Ocean(string args)
        {
            var sb = new StringBuilder();
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body != null)
            {
                sb.Append("body=").Append(body.bodyName)
                  .Append(" ocean=").Append(body.ocean)
                  .Append(" radius=").Append(body.Radius.ToString("F1", CultureInfo.InvariantCulture))
                  .Append(" pqsRadius=").Append(body.pqsController == null ? "-" : body.pqsController.radius.ToString("F1", CultureInfo.InvariantCulture));
                if (body.pqsController != null)
                {
                    double h = body.pqsController.GetSurfaceHeight(
                        body.pqsController.transform.InverseTransformPoint(body.GetWorldSurfacePosition(-0.15, -74.55, 0.0)).normalized);
                    sb.Append(" pqsHeightNearKsc=").Append(h.ToString("F1", CultureInfo.InvariantCulture))
                      .Append(" kscElev=").Append((h - body.pqsController.radius).ToString("F1", CultureInfo.InvariantCulture));
                }
            }

            Renderer[] renderers = UnityEngine.Object.FindObjectsOfType<Renderer>();
            int found = 0;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null) continue;
                string n = (r.name + "/" + PathOf(r.transform)).ToLowerInvariant();
                Material m0 = r.sharedMaterial;
                string sh0 = (m0 != null && m0.shader != null) ? m0.shader.name.ToLowerInvariant() : "";
                if (n.IndexOf("ocean", StringComparison.Ordinal) < 0 &&
                    n.IndexOf("water", StringComparison.Ordinal) < 0 &&
                    n.IndexOf("scatterer ocean", StringComparison.Ordinal) < 0 &&
                    sh0.IndexOf("ocean") < 0 && sh0.IndexOf("water") < 0)
                {
                    continue;
                }
                found++;
                if (found > 30) continue;
                sb.Append(" || ").Append(r.GetType().Name)
                  .Append(" name=").Append(r.name)
                  .Append(" path=").Append(PathOf(r.transform))
                  .Append(" enabled=").Append(r.enabled)
                  .Append(" active=").Append(r.gameObject.activeInHierarchy);
                MeshFilter mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    sb.Append(" verts=").Append(mf.sharedMesh.vertexCount)
                      .Append(" bounds=").Append(mf.sharedMesh.bounds.size.ToString("F0"));
                }
                Material mat = r.sharedMaterial;
                if (mat != null && mat.shader != null)
                {
                    sb.Append(" shader=").Append(mat.shader.name)
                      .Append(" queue=").Append(mat.renderQueue);
                }
                Transform parent = r.transform.parent;
                sb.Append(" parentComps=");
                if (parent != null)
                {
                    Component[] comps = parent.GetComponents<Component>();
                    var names = new List<string>();
                    for (int c = 0; c < comps.Length; c++)
                    {
                        if (comps[c] != null) names.Add(comps[c].GetType().FullName);
                    }
                    sb.Append(string.Join(",", names.ToArray()));
                }
                sb.Append(" selfComps=");
                Component[] selfComps = r.GetComponents<Component>();
                var selfNames = new List<string>();
                for (int c = 0; c < selfComps.Length; c++)
                {
                    if (selfComps[c] != null) selfNames.Add(selfComps[c].GetType().FullName);
                }
                sb.Append(string.Join(",", selfNames.ToArray()));
            }
            sb.Append(" || oceanRendererCount=").Append(found);
            return sb.ToString();
        }

        public static string Shaders(string args)
        {
            Shader[] shaders = Resources.FindObjectsOfTypeAll<Shader>();
            var names = new List<string>();
            var seen = new HashSet<string>();
            for (int i = 0; i < shaders.Length; i++)
            {
                Shader s = shaders[i];
                if (s == null) continue;
                string n = s.name;
                if (string.IsNullOrEmpty(n)) continue;
                string lower = n.ToLowerInvariant();
                if (lower.Contains("ocean") || lower.Contains("water") || lower.Contains("standard") ||
                    lower.Contains("particle") || lower.Contains("legacy") || lower.Contains("unlit") ||
                    lower.Contains("transparent") || lower.Contains("diffuse") || lower.Contains("terrain") ||
                    lower.Contains("scatterer") || lower.Contains("additive") || lower.Contains("smoke"))
                {
                    if (seen.Add(n)) names.Add(n);
                }
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return "totalShaders=" + shaders.Length + " matched=" + names.Count + " || " + string.Join(" | ", names.ToArray());
        }

        public static string Camera(string args)
        {
            var sb = new StringBuilder();
            Camera[] cams = UnityEngine.Object.FindObjectsOfType<Camera>();
            sb.Append("cams=").Append(cams.Length);
            for (int i = 0; i < cams.Length && i < 12; i++)
            {
                Camera c = cams[i];
                if (c == null) continue;
                sb.Append(" || ").Append(c.name)
                  .Append(" depth=").Append(c.depth)
                  .Append(" path=").Append(c.renderingPath)
                  .Append(" actual=").Append(c.actualRenderingPath)
                  .Append(" hdr=").Append(c.allowHDR)
                  .Append(" msaa=").Append(c.allowMSAA)
                  .Append(" dtex=").Append(c.depthTextureMode)
                  .Append(" culling=").Append(c.cullingMask);
            }
            UnityEngine.Camera mainCam = null;
            string flightInfo = "-";
            if (FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null)
            {
                mainCam = FlightCamera.fetch.mainCamera;
                flightInfo = "fcMain=" + mainCam.name + " enabled=" + mainCam.enabled +
                             " active=" + mainCam.gameObject.activeInHierarchy +
                             " depth=" + mainCam.depth + " actual=" + mainCam.actualRenderingPath +
                             " map=" + MapView.MapIsEnabled;
            }
            else if (FlightCamera.fetch == null) flightInfo = "FlightCamera.fetch=null";
            else flightInfo = "fcMain=null";
            sb.Append(" || ").Append(flightInfo)
              .Append(" Camera.main=").Append(UnityEngine.Camera.main == null ? "null" : UnityEngine.Camera.main.name)
              .Append(" mapView=").Append(MapView.MapIsEnabled)
              .Append(" || graphics=").Append(SystemInfo.graphicsDeviceType)
              .Append(" tier=").Append(SystemInfo.graphicsShaderLevel)
              .Append(" sun=").Append(RenderSettings.sun == null ? "-" : RenderSettings.sun.name);
            return sb.ToString();
        }

        public static string RepairSession(string args)
        {
            int removed = 0;
            Transform[] transforms = UnityEngine.Object.FindObjectsOfType<Transform>();
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform t = transforms[i];
                if (t == null) continue;
                GameObject go = t.gameObject;
                if (go == null) continue;
                string n = go.name;
                if (n.StartsWith("Crater", StringComparison.Ordinal) ||
                    n.StartsWith("OceanCap_", StringComparison.Ordinal) ||
                    n.StartsWith("KspHotDevCaptureOverlayCamera", StringComparison.Ordinal))
                {
                    UnityEngine.Object.Destroy(go);
                    removed++;
                }
            }
            int restoredOcean = 0;
            MeshRenderer[] renderers = Resources.FindObjectsOfTypeAll<MeshRenderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer r = renderers[i];
                if (r == null) continue;
                if (r.name.IndexOf("Scatterer ocean water display", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (r.gameObject.layer == 30) r.gameObject.layer = 0;
                    if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
                    if (!r.enabled) r.enabled = true;
                    restoredOcean++;
                }
            }
            string camInfo = "flightCam=null";
            if (FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null)
            {
                FlightCamera fc = FlightCamera.fetch;
                if (fc.cameras != null)
                {
                    for (int ci = 0; ci < fc.cameras.Length; ci++)
                    {
                        UnityEngine.Camera c = fc.cameras[ci];
                        if (c == null) continue;
                        var chain = new List<Transform>();
                        for (Transform t = c.transform; t != null; t = t.parent) chain.Add(t);
                        for (int i = chain.Count - 1; i >= 0; i--)
                        {
                            if (chain[i] != null && !chain[i].gameObject.activeSelf) chain[i].gameObject.SetActive(true);
                        }
                        c.enabled = true;
                    }
                }
                UnityEngine.Camera cam = fc.mainCamera;
                if (cam.transform.parent != null)
                {
                    var chain = new List<Transform>();
                    for (Transform t = cam.transform; t != null; t = t.parent) chain.Add(t);
                    for (int i = chain.Count - 1; i >= 0; i--)
                    {
                        if (chain[i] != null && !chain[i].gameObject.activeSelf) chain[i].gameObject.SetActive(true);
                    }
                }
                cam.enabled = true;
                fc.ActivateUpdate();
                fc.EnableCamera();
                if (HighLogic.LoadedScene == GameScenes.FLIGHT &&
                    FlightGlobals.ActiveVessel != null &&
                    FlightGlobals.ActiveVessel.gameObject.activeInHierarchy)
                {
                    fc.TargetActiveVessel();
                    FlightCamera.SetModeImmediate(FlightCamera.Modes.AUTO);
                    float d = fc.startDistance > 0f ? fc.startDistance : 30f;
                    fc.SetDistanceImmediate(Mathf.Clamp(d, fc.minDistance, fc.maxDistance));
                    fc.ResetFoV();
                }
                camInfo = "flightCam=" + cam.name + " enabled=" + cam.enabled +
                          " activeInHierarchy=" + cam.gameObject.activeInHierarchy +
                          " vessel=" + (FlightGlobals.ActiveVessel == null ? "null" : FlightGlobals.ActiveVessel.vesselName) +
                          " mode=" + fc.mode;
            }
            return "removedObjects=" + removed + " restoredOceanRenderers=" + restoredOcean + " " + camInfo + " mapView=" + MapView.MapIsEnabled;
        }

        public static string VesselParts(string args)
        {
            var sb = new StringBuilder();
            Vessel vessel = FlightGlobals.ActiveVessel;
            if (vessel == null) return "no vessel";
            sb.Append("vessel=").Append(vessel.vesselName)
              .Append(" parts=").Append(vessel.parts.Count)
              .Append(" alt=").Append(vessel.altitude.ToString("F1", CultureInfo.InvariantCulture))
              .Append(" lat=").Append(vessel.latitude.ToString("F4", CultureInfo.InvariantCulture))
              .Append(" lon=").Append(vessel.longitude.ToString("F4", CultureInfo.InvariantCulture))
              .Append(" situation=").Append(vessel.situation);
            if (vessel.parts.Count > 0)
            {
                Part p = vessel.parts[0];
                sb.Append(" p0=").Append(p.partInfo == null ? p.name : p.partInfo.name)
                  .Append(" pos=").Append(p.transform.position.ToString("F0"));
            }
            return sb.ToString();
        }

        public static string Vessels(string args)
        {
            var sb = new StringBuilder();
            Vessel active = FlightGlobals.ActiveVessel;
            sb.Append("active=").Append(active == null ? "<none>" : active.vesselName);
            sb.Append(" total=").Append(FlightGlobals.Vessels == null ? 0 : FlightGlobals.Vessels.Count);
            sb.Append(" loaded=").Append(FlightGlobals.VesselsLoaded == null ? 0 : FlightGlobals.VesselsLoaded.Count);
            if (FlightGlobals.Vessels != null)
            {
                for (int i = 0; i < FlightGlobals.Vessels.Count; i++)
                {
                    Vessel v = FlightGlobals.Vessels[i];
                    if (v == null) continue;
                    sb.Append(" || [").Append(i).Append("] name=").Append(v.vesselName)
                      .Append(" type=").Append(v.vesselType)
                      .Append(" sit=").Append(v.situation)
                      .Append(" body=").Append(v.mainBody == null ? "-" : v.mainBody.bodyName)
                      .Append(" parts=").Append(v.parts == null ? -1 : v.parts.Count)
                      .Append(" loaded=").Append(v.loaded)
                      .Append(" alt=").Append(v.altitude.ToString("F0", CultureInfo.InvariantCulture))
                      .Append(" lat=").Append(v.latitude.ToString("F2", CultureInfo.InvariantCulture))
                      .Append(" lon=").Append(v.longitude.ToString("F2", CultureInfo.InvariantCulture))
                      .Append(v == active ? " ACTIVE" : "");
                }
            }
            return sb.ToString();
        }

        public static string FocusVessel(string args)
        {
            string name = (args ?? string.Empty).Trim();
            if (name.Length == 0) return "Usage: vessel.focus <name|index>";
            Vessel target = null;
            int index;
            if (int.TryParse(name, out index) && FlightGlobals.Vessels != null && index >= 0 && index < FlightGlobals.Vessels.Count)
            {
                target = FlightGlobals.Vessels[index];
            }
            if (target == null && FlightGlobals.Vessels != null)
            {
                for (int i = 0; i < FlightGlobals.Vessels.Count; i++)
                {
                    Vessel v = FlightGlobals.Vessels[i];
                    if (v == null) continue;
                    if (string.Equals(v.vesselName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        target = v;
                        break;
                    }
                }
            }
            if (target == null) return "ERR vessel not found: " + name;
            Vessel before = FlightGlobals.ActiveVessel;
            bool ok = FlightGlobals.SetActiveVessel(target);
            return "switched=" + ok +
                   " from=" + (before == null ? "-" : before.vesselName) +
                   " to=" + target.vesselName +
                   " body=" + (target.mainBody == null ? "-" : target.mainBody.bodyName) +
                   " loaded=" + target.loaded +
                   " parts=" + (target.parts == null ? -1 : target.parts.Count);
        }

        public static string TestDemolish(string args)
        {
            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            for (int i = 0; i < buildings.Length; i++)
            {
                DestructibleBuilding b = buildings[i];
                if (b == null || !b.gameObject.activeInHierarchy || !b.IsIntact) continue;
                string before = "name=" + b.name + " id=" + b.id + " intact=" + b.IsIntact + " destroyed=" + b.IsDestroyed +
                                " active=" + b.gameObject.activeInHierarchy + " collapsibles=" + (b.CollapsibleObjects == null ? -1 : b.CollapsibleObjects.Length);
                string err = "";
                try
                {
                    b.Demolish();
                }
                catch (Exception e)
                {
                    err = " exception=" + e.GetType().Name + ":" + e.Message;
                }
                int inactiveChildren = 0;
                Renderer[] rs = b.GetComponentsInChildren<Renderer>(true);
                for (int r = 0; r < rs.Length; r++) if (rs[r] != null && !rs[r].enabled) inactiveChildren++;
                string after = " intact=" + b.IsIntact + " destroyed=" + b.IsDestroyed +
                               " active=" + b.gameObject.activeInHierarchy +
                               " disabledRenderers=" + inactiveChildren + "/" + rs.Length;
                return before + " =>" + after + err;
            }
            return "no intact active destructible";
        }

        public static string DemolishAll(string args)
        {
            DestructibleBuilding[] buildings = UnityEngine.Object.FindObjectsOfType<DestructibleBuilding>();
            int tried = 0;
            int intactAfter = 0;
            int failed = 0;
            for (int i = 0; i < buildings.Length; i++)
            {
                DestructibleBuilding b = buildings[i];
                if (b == null || !b.gameObject.activeInHierarchy || !b.IsIntact) continue;
                try
                {
                    b.Demolish();
                    tried++;
                    if (b.IsIntact) intactAfter++;
                }
                catch (Exception)
                {
                    failed++;
                }
            }
            return "tried=" + tried + " intactAfter=" + intactAfter + " failed=" + failed;
        }

        public static string ExplodeVessels(string args)
        {
            int exploded = 0;
            int vessels = 0;
            if (FlightGlobals.VesselsLoaded != null)
            {
                foreach (Vessel v in new List<Vessel>(FlightGlobals.VesselsLoaded))
                {
                    if (v == null || v.parts == null || v.parts.Count == 0) continue;
                    vessels++;
                    foreach (Part p in new List<Part>(v.parts))
                    {
                        if (p == null || p.State == PartStates.DEAD) continue;
                        try { p.explode(); exploded++; } catch (Exception) { }
                    }
                }
            }
            return "vessels=" + vessels + " exploded=" + exploded;
        }

        /// <summary>调试：把当前活动载具移到指定经纬度上空并赋予向下速度，用于验证真实触地事件。</summary>
        public static string KickVessel(string args)
        {
            Vessel v = FlightGlobals.ActiveVessel;
            if (v == null || v.parts == null || v.parts.Count == 0) return "ERR no active vessel with parts";
            CelestialBody body = v.mainBody;
            if (body == null) return "ERR no mainBody";
            string[] parts = (args ?? string.Empty).Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            double lat = v.latitude;
            double lon = v.longitude;
            double alt = 600.0;
            double speed = 1000.0;
            if (parts.Length >= 4)
            {
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lat);
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lon);
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out alt);
                double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out speed);
            }
            Vector3d up = body.GetRelSurfaceNVector(lat, lon);
            Vector3d worldPos = body.GetWorldSurfacePosition(lat, lon, alt);
            Vector3d down = -up.normalized;
            v.Landed = false;
            v.Splashed = false;
            v.situation = Vessel.Situations.FLYING;
            // 同时改写轨道状态向量与物理位置，避免 KSP 下一帧按旧轨道把载具弹回发射台。
            Vector3d relPos = worldPos - body.position;
            Vector3d relVel = down * speed;
            string orbitInfo = "-";
            try
            {
                double ut = Planetarium.GetUniversalTime();
                v.orbit.UpdateFromStateVectors(relPos, relVel, body, ut);
                Vector3d afterRel = v.orbit.getRelativePositionAtUT(ut);
                Vector3d afterWorld = v.orbit.referenceBody.position + afterRel; // absolute world
                double la, lo, al;
                body.GetLatLonAlt(afterWorld, out la, out lo, out al);
                orbitInfo = "orbitAfterLat=" + la.ToString("F3", CultureInfo.InvariantCulture) +
                            " lon=" + lo.ToString("F3", CultureInfo.InvariantCulture) +
                            " alt=" + al.ToString("F0", CultureInfo.InvariantCulture) +
                            " afterRelMag=" + afterRel.magnitude.ToString("F0", CultureInfo.InvariantCulture) +
                            " wantRelMag=" + (worldPos - body.position).magnitude.ToString("F0", CultureInfo.InvariantCulture) +
                            " ref=" + (v.orbit.referenceBody == null ? "null" : v.orbit.referenceBody.bodyName);
            }
            catch (Exception e)
            {
                orbitInfo = "orbitErr=" + e.GetType().Name + ":" + e.Message;
            }
            v.SetPosition(worldPos);
            int rbCount = 0;
            for (int i = 0; i < v.parts.Count; i++)
            {
                Part p = v.parts[i];
                if (p == null || p.rb == null) continue;
                p.rb.isKinematic = false;
                p.rb.WakeUp();
                p.rb.velocity = down * speed;
                p.rb.angularVelocity = Vector3.zero;
                rbCount++;
            }
            return "massT=" + v.GetTotalMass().ToString("F3", CultureInfo.InvariantCulture) +
                   " parts=" + v.parts.Count +
                   " rb=" + rbCount +
                   " lat=" + lat.ToString("F4", CultureInfo.InvariantCulture) +
                   " lon=" + lon.ToString("F4", CultureInfo.InvariantCulture) +
                   " alt=" + alt.ToString("F0", CultureInfo.InvariantCulture) +
                   " speedDown=" + speed.ToString("F0", CultureInfo.InvariantCulture) +
                   " " + orbitInfo +
                   " packed=" + v.packed +
                   " name=" + v.vesselName;
        }

        /// <summary>调试：生成真实 KSP 小行星（PotatoRoid）载具并赋予向下速度，用于验证真实载具撞击地形。</summary>
        public static string SpawnAsteroid(string args)
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT || HighLogic.CurrentGame == null)
            {
                return "ERR not in flight";
            }
            Vessel active = FlightGlobals.ActiveVessel;
            CelestialBody body = active != null ? active.mainBody : FlightGlobals.currentMainBody;
            if (body == null) return "ERR no body";
            string[] parts = (args ?? string.Empty).Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            double lat = -0.10;
            double lon = -74.55;
            double alt = 1200.0;
            double speed = 3000.0;
            if (parts.Length >= 4)
            {
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lat);
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lon);
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out alt);
                double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out speed);
            }
            uint seed = 12345u;
            if (parts.Length >= 5) uint.TryParse(parts[4], out seed);

            ConfigNode partNode = ProtoVessel.CreatePartNode("PotatoRoid", seed);
            ConfigNode moduleNode = new ConfigNode("MODULE");
            moduleNode.AddValue("name", "ModuleAsteroid");
            moduleNode.AddValue("seed", seed.ToString(CultureInfo.InvariantCulture));
            moduleNode.AddValue("currentState", "1");
            partNode.AddNode(moduleNode);
            ConfigNode discNode = new ConfigNode("DISCOVERY");
            discNode.AddValue("size", ((int)UntrackedObjectClass.C).ToString(CultureInfo.InvariantCulture));

            Vector3d worldPos = body.GetWorldSurfacePosition(lat, lon, alt);
            Vector3d relWorld = worldPos - body.position;
            Vector3d upWorld = relWorld.normalized;
            // 加一个很小的横向速度分量，避免纯径向速度导致角动量为零的退化轨道（NaN）
            Vector3d tangent = Vector3d.Cross(upWorld, body.transform.up);
            if (tangent.sqrMagnitude < 1e-6) tangent = Vector3d.Cross(upWorld, Vector3d.forward);
            tangent = tangent.normalized;
            Vector3d vel = -upWorld * speed + tangent * (speed * 0.04);
            double ut0 = Planetarium.GetUniversalTime();
            // 实测：Orbit 状态向量需为 Z-up 轴序（.xzy）的世界惯性相对坐标
            Orbit orbit = new Orbit();
            orbit.referenceBody = body;
            orbit.UpdateFromStateVectors(relWorld.xzy, vel.xzy, body, ut0);
            ConfigNode vesselNode = ProtoVessel.CreateVesselNode(
                "ImpactImpactor", VesselType.SpaceObject, orbit, 0, new ConfigNode[] { partNode }, discNode);
            vesselNode.SetValue("sit", Vessel.Situations.FLYING.ToString());
            ProtoVessel pv = HighLogic.CurrentGame.AddVessel(vesselNode);
            if (pv == null || pv.vesselRef == null) return "ERR AddVessel returned null";
            Vessel v = pv.vesselRef;
            if (!v.loaded)
            {
                try { FlightGlobals.SetActiveVessel(v); } catch (Exception) { }
            }
            return "added name=" + v.vesselName +
                   " massT=" + v.GetTotalMass().ToString("F2", CultureInfo.InvariantCulture) +
                   " parts=" + (v.parts == null ? -1 : v.parts.Count) +
                   " loaded=" + v.loaded +
                   " sit=" + v.situation +
                   " alt=" + v.altitude.ToString("F0", CultureInfo.InvariantCulture) +
                   " lat=" + v.latitude.ToString("F3", CultureInfo.InvariantCulture) +
                   " lon=" + v.longitude.ToString("F3", CultureInfo.InvariantCulture);
        }

        public static string PqsState(string args)
        {
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null || body.pqsController == null) return "no pqs";
            PQS pqs = body.pqsController;
            var sb = new StringBuilder();
            Transform t = pqs.target;
            sb.Append("body=").Append(body.bodyName)
              .Append(" target=").Append(t == null ? "<null>" : t.name)
              .Append(" targetPos=").Append(t == null ? "-" : t.position.ToString("F0"))
              .Append(" pqsRadius=").Append(pqs.radius.ToString("F0", CultureInfo.InvariantCulture))
              .Append(" targetDist=").Append(pqs.relativeTargetPosition.magnitude.ToString("F0", CultureInfo.InvariantCulture))
              .Append(" targetAlt=").Append(pqs.targetAltitude.ToString("F0", CultureInfo.InvariantCulture))
              .Append(" subdivision=").Append(pqs.isSubdivisionEnabled)
              .Append(" active=").Append(pqs.isActive)
              .Append(" alive=").Append(pqs.isAlive)
              .Append(" maxFrameTime=").Append(pqs.maxFrameTime.ToString("F3", CultureInfo.InvariantCulture))
              .Append(" minLevel=").Append(pqs.minLevel)
              .Append(" maxLevel=").Append(pqs.maxLevel)
              .Append(" timeScale=").Append(Time.timeScale)
              .Append(" paused=").Append(FlightDriver.Pause)
              .Append(" quadCount=").Append(pqs.quadCount)
              .Append(" activeVessel=").Append(FlightGlobals.ActiveVessel == null ? "-" : FlightGlobals.ActiveVessel.vesselName)
              .Append(" avLoaded=").Append(FlightGlobals.ActiveVessel == null ? false : FlightGlobals.ActiveVessel.loaded);
            return sb.ToString();
        }

        public static string Terrain(string args)
        {
            CelestialBody body = FlightGlobals.currentMainBody;
            if (body == null || body.pqsController == null) return "no pqs";
            PQS pqs = body.pqsController;
            var sb = new StringBuilder();
            sb.Append("body=").Append(body.bodyName)
              .Append(" radius=").Append(body.Radius.ToString("F1", CultureInfo.InvariantCulture))
              .Append(" pqs.radius=").Append(pqs.radius.ToString("F1", CultureInfo.InvariantCulture))
              .Append(" maxLevel=").Append(pqs.maxLevel)
              .Append(" surfaceMaterial=").Append(pqs.surfaceMaterial == null ? "-" : (pqs.surfaceMaterial.shader == null ? "-" : pqs.surfaceMaterial.shader.name))
              .Append(" pqsMods=").Append(pqs.transform.childCount);
            if (pqs.surfaceMaterial != null)
            {
                string[] tex = pqs.surfaceMaterial.GetTexturePropertyNames();
                sb.Append(" texProps=").Append(string.Join(",", tex));
            }
            // KSC 附近采样
            double[] lats = { -0.097, -0.15, 0.0 };
            double[] lons = { -74.56, -74.55, -74.4 };
            for (int i = 0; i < lats.Length; i++)
            {
                Vector3d dir = pqs.transform.InverseTransformPoint(body.GetWorldSurfacePosition(lats[i], lons[i], 0.0)).normalized;
                sb.Append(" || h[").Append(lats[i]).Append(",").Append(lons[i]).Append("]=")
                  .Append((pqs.GetSurfaceHeight(dir) - pqs.radius).ToString("F1", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
    }
}
