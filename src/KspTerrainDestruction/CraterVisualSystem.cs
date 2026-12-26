using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 爆炸坑视觉与局部水系统管理：
    /// - 每个弹坑生成独立的局部高分辨率地形网格（UV + 程序化贴图 + 法线/光滑度）
    ///   渲染在海面之后、水面之前，并以 alpha 在边缘淡出融入原生 PQS 地形；
    /// - 当坑底可能低于海平面时启用 WaterSim，水面网格按模拟结果动态更新；
    /// - 该网格同时消除“原版海平面”在干坑里直接露出海面的现象。
    /// </summary>
    internal sealed class CraterVisualSystem
    {
        public const int OverlayLayer = 30;

        private readonly Dictionary<int, CraterVisual> _items = new Dictionary<int, CraterVisual>();
        private readonly Action<string> _log;
        private GameObject _oceanHiderObject;
        private StockOceanHiderBehaviour _oceanHider;
        private GameObject _overlayCameraObject;

        public CraterVisualSystem(Action<string> log)
        {
            _log = log;
        }

        public int Count { get { return _items.Count; } }

        public void Add(PQS pqs, string bodyName, double bodyRadius, List<ImpactEvent> impacts, ImpactEvent impact)
        {
            if (pqs == null || impact == null) return;
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;
            if (_items.ContainsKey(impact.Id)) return;
            try
            {
                var visual = new CraterVisual(pqs, bodyName, bodyRadius, impacts, impact);
                visual.Build();
                _items[impact.Id] = visual;
                _log(visual.Describe());
            }
            catch (Exception e)
            {
                _log("crater visual build failed id=" + impact.Id + ": " + e.GetType().Name + ": " + e.Message);
                UnityEngine.Debug.LogError("[KspHotDev] crater visual build failed: " + e);
            }
        }

        public void Remove(int id)
        {
            CraterVisual visual;
            if (_items.TryGetValue(id, out visual))
            {
                _items.Remove(id);
                visual.Destroy();
            }
        }

        public void Clear()
        {
            foreach (CraterVisual visual in _items.Values)
            {
                visual.Destroy();
            }
            _items.Clear();
        }

        public void OnPqsRebuilt(PQS pqs)
        {
            if (pqs == null) return;
            foreach (CraterVisual visual in _items.Values)
            {
                if (visual != null && visual.Pqs == pqs)
                {
                    visual.RebuildTerrainClones();
                }
            }
        }

        private void HideStockOcean()
        {
            if (_oceanHiderObject != null) return;
            _oceanHiderObject = new GameObject("CraterStockOceanHider");
            _oceanHider = _oceanHiderObject.AddComponent<StockOceanHiderBehaviour>();
            _oceanHider.Targets = new List<Renderer>();
            MeshRenderer[] renderers = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer r = renderers[i];
                if (r == null) continue;
                string n = r.name;
                if (n.IndexOf("Scatterer ocean water display", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _oceanHider.Targets.Add(r);
                    r.enabled = false;
                    if (r.gameObject.activeSelf) r.gameObject.SetActive(false);
                }
            }
            _log("stock ocean hidden count=" + _oceanHider.Targets.Count);
            // Scatterer 的海面通过挂在相机上的 OceanCommandBuffer 绘制，单关渲染器不足以停掉已挂载的命令缓冲。
            Camera[] cameras = UnityEngine.Object.FindObjectsOfType<Camera>();
            int destroyedBuffers = 0;
            for (int c = 0; c < cameras.Length; c++)
            {
                Camera cam = cameras[c];
                if (cam == null) continue;
                MonoBehaviour[] comps = cam.GetComponents<MonoBehaviour>();
                for (int k = 0; k < comps.Length; k++)
                {
                    MonoBehaviour mb = comps[k];
                    if (mb != null && mb.GetType().Name.IndexOf("OceanCommandBuffer", StringComparison.Ordinal) >= 0)
                    {
                        UnityEngine.Object.Destroy(mb);
                        destroyedBuffers++;
                    }
                }
            }
            _log("scatterer ocean command buffers removed=" + destroyedBuffers);
        }

        private void RestoreStockOcean()
        {
            if (_oceanHider != null && _oceanHider.Targets != null)
            {
                for (int i = 0; i < _oceanHider.Targets.Count; i++)
                {
                    Renderer r = _oceanHider.Targets[i];
                    if (r != null)
                    {
                        if (r.gameObject != null && !r.gameObject.activeSelf) r.gameObject.SetActive(true);
                        r.enabled = true;
                    }
                }
            }
            if (_oceanHiderObject != null)
            {
                UnityEngine.Object.Destroy(_oceanHiderObject);
                _oceanHiderObject = null;
                _oceanHider = null;
            }
        }

        private void EnsureOverlayCamera()
        {
            if (_overlayCameraObject != null) return;
            _overlayCameraObject = new GameObject("CraterOverlayCamera");
            _overlayCameraObject.layer = OverlayLayer;
            var cam = _overlayCameraObject.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Depth;
            cam.cullingMask = 1 << OverlayLayer;
            cam.renderingPath = RenderingPath.Forward;
            cam.depth = 1f;
            cam.enabled = false;
            _overlayCameraObject.AddComponent<CraterOverlayCameraBehaviour>();
        }

        private void DestroyOverlayCamera()
        {
            if (_overlayCameraObject != null)
            {
                UnityEngine.Object.Destroy(_overlayCameraObject);
                _overlayCameraObject = null;
            }
        }

        public void Update(float dt)
        {
            if (_items.Count == 0) return;
            if (HighLogic.LoadedScene != GameScenes.FLIGHT) return;
            foreach (CraterVisual visual in _items.Values)
            {
                visual.Update(dt);
            }
        }

        public string StepAll(double seconds)
        {
            int n = 0;
            foreach (CraterVisual visual in _items.Values)
            {
                if (visual.Water != null && visual.Water.Enabled)
                {
                    visual.Water.Advance(seconds);
                    visual.RefreshWaterMesh();
                    n++;
                }
            }
            return "waterSims=" + n + " advanced=" + seconds.ToString("F1", CultureInfo.InvariantCulture) + "s";
        }

        public string DebugInfo()
        {
            if (_items.Count == 0) return "visuals=0";
            foreach (CraterVisual visual in _items.Values)
            {
                return visual.DebugInfo();
            }
            return "visuals=0";
        }

        public string SetDebugColor(float r, float g, float b)
        {
            foreach (CraterVisual visual in _items.Values)
            {
                visual.SetDebugColor(new Color(r, g, b, 1f));
            }
            return "color set on " + _items.Count + " visuals";
        }

        public string SetDebugSolid()
        {
            foreach (CraterVisual visual in _items.Values)
            {
                visual.SetDebugSolid();
            }
            return "solid material set on " + _items.Count + " visuals";
        }

        public string ProjectMesh(Camera cam)
        {
            if (cam == null) return "no-cam";
            foreach (CraterVisual visual in _items.Values)
            {
                return visual.ProjectMesh(cam);
            }
            return "no-visual";
        }

        public string Info()
        {
            if (_items.Count == 0) return "visuals=0";
            var sb = new System.Text.StringBuilder();
            sb.Append("visuals=").Append(_items.Count);
            foreach (KeyValuePair<int, CraterVisual> pair in _items)
            {
                sb.Append(" | ").Append(pair.Value.Describe());
            }
            return sb.ToString();
        }
    }

    internal sealed class CraterVisual
    {
        private const float WaterUpdateInterval = 0.12f;

        private readonly PQS _pqs;
        private readonly string _bodyName;
        private readonly double _bodyRadius;
        private readonly List<ImpactEvent> _impacts;
        private readonly ImpactEvent _impact;
        private readonly double _halfSize;
        private readonly int _terrainN;

        private GameObject _root;
        private Mesh _oceanCapMesh;
        private Material _oceanCapMaterial;
        private double _holeRadius;
        private Mesh _terrainMesh;
        private MeshRenderer _terrainRenderer;
        private Material _terrainMaterial;
        private Material _terrainFadeMaterial;
        private Texture2D _albedoTex;
        private Texture2D _normalTex;
        private Texture2D _metalTex;

        private Mesh _waterMesh;
        private MeshRenderer _waterRenderer;
        private Material _waterMaterial;
        private Texture2D _waterNormalTex;
        private Texture2D _waterRippleTex;
        private Vector3[] _waterDirs;
        private Vector3[] _waterVerts;
        private double[] _targetEta;
        private double[] _dispEta;
        private double[] _blurEta;
        private bool _dispReady;
        private readonly List<Light> _fireLights = new List<Light>();
        private readonly List<float> _fireBaseIntensity = new List<float>();
        private float _waterTimer;
        private bool _debugColorOverride;
        private string _buildReport = "";

        public WaterSim Water;
        public int ImpactId { get { return _impact.Id; } }

        public CraterVisual(PQS pqs, string bodyName, double bodyRadius, List<ImpactEvent> impacts, ImpactEvent impact)
        {
            _pqs = pqs;
            _bodyName = bodyName;
            _bodyRadius = bodyRadius;
            _impacts = impacts;
            _impact = impact;
            // 覆盖坑缘与抛射裙；斜撞击按拉长后的外半径取值。
            _halfSize = Math.Max(impact.OuterRadius * 1.04, impact.Radius * 1.15);
            double radius = impact.Radius;
            _terrainN = radius >= 120.0 ? 160 : (radius >= 25.0 ? 112 : 64);
        }

        public void Build()
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT)
            {
                throw new InvalidOperationException("visuals require FLIGHT scene");
            }

            _root = new GameObject("CraterVisual_" + _impact.Id);
            _root.transform.SetParent(_pqs.transform, false);
            _root.transform.localPosition = Vector3.zero;
            _root.transform.localRotation = Quaternion.identity;
            _root.transform.localScale = Vector3.one;

            // 坑体由原生 PQS 高度注入呈现；在 Scatterer 海面之后重复绘制受影响区域的原生 PQS 地块，
            // 以遮住原版海平面在干坑内的泄漏，同时保持 Scatterer 大气/光照与原生地表完全不变。
            double span = Math.Max(_impact.Radius, Math.Max(_impact.UpLength, Math.Max(_impact.DownLength, _impact.LateralRadius)));
            _holeRadius = span * 1.36;
            if (_waterNormalTex == null)
            {
                _waterNormalTex = BuildWaterNormalTexture();
                _waterRippleTex = BuildWaterRippleTexture();
            }
            BuildTerrainClones();
            BuildFireLights();

            double simHalf = Math.Max(_impact.OuterRadius * 1.55, _impact.Radius * 2.9);
            if (simHalf < 1200.0) simHalf = 1200.0;
            if (simHalf > _halfSize * 2.2) simHalf = _halfSize * 2.2;
            if (WaterSim.ShouldEnable(128, _pqs, _bodyRadius, _impacts, _impact, simHalf))
            {
                var sim = new WaterSim();
                int simN = _impact.Radius >= 400.0 ? 160 : 96;
                if (sim.Build(_pqs, _bodyRadius, _impacts, _impact, simN, simHalf))
                {
                    Water = sim;
                    BuildWater();
                }
            }
            _buildReport = "id=" + _impact.Id + " body=" + _bodyName +
                           " radius=" + _impact.Radius.ToString("F0", CultureInfo.InvariantCulture) +
                           " terrain=PQS-native hole=" + _holeRadius.ToString("F0", CultureInfo.InvariantCulture);
        }

        public PQS Pqs { get { return _pqs; } }

        private readonly List<GameObject> _terrainClones = new List<GameObject>();
        private Material _terrainCloneMaterial;

        public void RebuildTerrainClones()
        {
            ClearTerrainClones();
            BuildTerrainClones();
        }

        private void ClearTerrainClones()
        {
            for (int i = 0; i < _terrainClones.Count; i++)
            {
                if (_terrainClones[i] != null) UnityEngine.Object.Destroy(_terrainClones[i]);
            }
            _terrainClones.Clear();
        }

        private void BuildTerrainClones()
        {
            if (_pqs == null || _pqs.quads == null) return;
            Vector3d center = new Vector3d(_impact.DirX, _impact.DirY, _impact.DirZ).normalized;
            Vector3d impactWorldD = _pqs.transform.TransformPoint(center * _pqs.GetSurfaceHeight(center));
            Vector3 impactWorld = new Vector3((float)impactWorldD.x, (float)impactWorldD.y, (float)impactWorldD.z);
            float coverRadius = (float)Math.Max(_impact.OuterRadius * 1.05, _holeRadius * 1.15);
            for (int i = 0; i < _pqs.quads.Length; i++)
            {
                CollectQuadClones(_pqs.quads[i], impactWorld, coverRadius);
            }
        }

        private void CollectQuadClones(PQ quad, Vector3 impactWorld, float coverRadius)
        {
            if (quad == null) return;
            if (quad.isSubdivided && quad.subNodes != null)
            {
                for (int i = 0; i < quad.subNodes.Length; i++)
                {
                    CollectQuadClones(quad.subNodes[i], impactWorld, coverRadius);
                }
                return;
            }
            if (!quad.isBuilt || quad.mesh == null) return;
            MeshRenderer src = quad.transform.GetComponent<MeshRenderer>();
            if (src == null || src.sharedMaterial == null) return;
            Bounds b = quad.mesh.bounds;
            Vector3 wc = quad.transform.TransformPoint(b.center);
            float wr = b.extents.magnitude * Mathf.Max(quad.transform.lossyScale.x, Mathf.Max(quad.transform.lossyScale.y, quad.transform.lossyScale.z));
            if ((wc - impactWorld).sqrMagnitude > (coverRadius + wr) * (coverRadius + wr)) return;

            if (_terrainCloneMaterial == null)
            {
                _terrainCloneMaterial = new Material(src.sharedMaterial);
                _terrainCloneMaterial.name = "CraterTerrainCloneMat_" + _impact.Id;
                _terrainCloneMaterial.renderQueue = 2503;
            }
            GameObject clone = new GameObject("CraterTerrainClone_" + _impact.Id);
            clone.layer = 0;
            clone.transform.SetParent(quad.transform.parent, false);
            clone.transform.localPosition = quad.transform.localPosition;
            clone.transform.localRotation = quad.transform.localRotation;
            clone.transform.localScale = quad.transform.localScale;
            clone.AddComponent<MeshFilter>().sharedMesh = quad.mesh;
            MeshRenderer mr = clone.AddComponent<MeshRenderer>();
            mr.sharedMaterial = _terrainCloneMaterial;
            mr.receiveShadows = true;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            try
            {
                MaterialPropertyBlock mpb = new MaterialPropertyBlock();
                src.GetPropertyBlock(mpb);
                mr.SetPropertyBlock(mpb);
            }
            catch { }
            _terrainClones.Add(clone);
        }

        private void BuildFireLights()
        {
            if (BlastDamage.LastDemolishedPositions.Count == 0) return;
            float range = (float)Math.Max(90.0, Math.Min(420.0, _impact.Radius * 0.24));
            int count = Math.Min(6, BlastDamage.LastDemolishedPositions.Count);
            for (int i = 0; i < count; i++)
            {
                Vector3 wp = BlastDamage.LastDemolishedPositions[i];
                Vector3d localD = _pqs.transform.InverseTransformPoint(wp);
                Vector3d dir = localD.sqrMagnitude > 1.0 ? localD.normalized : new Vector3d(_impact.DirX, _impact.DirY, _impact.DirZ);
                Vector3d localPos = dir * (_pqs.GetSurfaceHeight(dir) + 14.0);
                var go = new GameObject("CraterFireLight_" + _impact.Id + "_" + i);
                go.transform.SetParent(_root.transform, false);
                go.transform.localPosition = new Vector3((float)localPos.x, (float)localPos.y, (float)localPos.z);
                Light light = go.AddComponent<Light>();
                light.type = LightType.Point;
                light.color = new Color(1f, 0.48f, 0.16f, 1f);
                light.range = range;
                light.intensity = 1.5f;
                light.shadows = LightShadows.None;
                _fireLights.Add(light);
                _fireBaseIntensity.Add(1.5f);
            }
        }

        private void UpdateFireLights()
        {
            if (_fireLights.Count == 0) return;
            float t = Time.time;
            for (int i = 0; i < _fireLights.Count; i++)
            {
                Light light = _fireLights[i];
                if (light == null) continue;
                float n = Mathf.PerlinNoise(t * 3.3f + i * 13.7f, i * 4.1f);
                light.intensity = _fireBaseIntensity[i] * (0.55f + 0.95f * n);
            }
        }

        // ------------------------------------------------------------------
        // 自定义海面补片：禁用原版 Scatterer 海平面后，在坑洞影响圈外绘制真实海面；
        // 圈内由 WaterSim 按地形连通性决定是否有水，内陆干坑不会被平面海水倒灌。
        // ------------------------------------------------------------------
        private void BuildOceanCap()
        {
            const double outerRadius = 80000.0;
            double innerAngle = Math.Min(_holeRadius / Math.Max(_bodyRadius, 1.0), 1.2);
            double outerAngle = Math.Min(outerRadius / Math.Max(_bodyRadius, 1.0), 1.4);
            if (outerAngle <= innerAngle + 1e-4) outerAngle = innerAngle + 0.01;
            const int rings = 20;
            const int segs = 96;
            int side = segs + 1;
            int count = (rings + 1) * side;
            var verts = new Vector3[count];
            var normals = new Vector3[count];
            var uvs = new Vector2[count];
            Vector3d center;
            Vector3d east;
            Vector3d north;
            TerrainFrame.GetAxes(_impact, out center, out east, out north);
            double seaRadius = _pqs.radius;
            for (int r = 0; r <= rings; r++)
            {
                double t = (double)r / rings;
                double ang = innerAngle + (outerAngle - innerAngle) * t;
                double sinA = Math.Sin(ang);
                double cosA = Math.Cos(ang);
                for (int s = 0; s <= segs; s++)
                {
                    double phi = (2.0 * Math.PI) * s / segs;
                    Vector3d dir = (center * cosA + (east * Math.Cos(phi) + north * Math.Sin(phi)) * sinA).normalized;
                    Vector3d pos = dir * seaRadius;
                    int idx = r * side + s;
                    verts[idx] = new Vector3((float)pos.x, (float)pos.y, (float)pos.z);
                    normals[idx] = new Vector3((float)dir.x, (float)dir.y, (float)dir.z);
                    uvs[idx] = new Vector2((float)(phi * 1.4), (float)(t * 6.0));
                }
            }
            var tris = new int[rings * segs * 6];
            int ti = 0;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < segs; s++)
                {
                    int v00 = r * side + s;
                    int v10 = v00 + side;
                    int v01 = v00 + 1;
                    int v11 = v10 + 1;
                    tris[ti++] = v00;
                    tris[ti++] = v10;
                    tris[ti++] = v01;
                    tris[ti++] = v10;
                    tris[ti++] = v11;
                    tris[ti++] = v01;
                }
            }
            _oceanCapMesh = new Mesh();
            _oceanCapMesh.name = "OceanCap_" + _impact.Id;
            _oceanCapMesh.vertices = verts;
            _oceanCapMesh.normals = normals;
            _oceanCapMesh.uv = uvs;
            _oceanCapMesh.triangles = tris;
            _oceanCapMesh.RecalculateBounds();

            _oceanCapMaterial = CreateWaterMaterial("OceanCapMaterial_" + _impact.Id, 2519);

            var go = new GameObject("OceanCap_" + _impact.Id);
            go.transform.SetParent(_root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = _oceanCapMesh;
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = _oceanCapMaterial;
            mr.receiveShadows = true;
            mr.shadowCastingMode = ShadowCastingMode.Off;
        }

        public string Describe()
        {
            if (string.IsNullOrEmpty(_buildReport)) return "id=" + _impact.Id + " building";
            if (Water != null && Water.Enabled)
            {
                return _buildReport + " " + Water.Describe();
            }
            return _buildReport + " water=disabled";
        }

        public void Update(float dt)
        {
            if (_root == null) return;
            UpdateFireLights();
            if (Water != null && Water.Enabled)
            {
                if (Water.Active)
                {
                    Water.AdvanceRealtime(dt);
                    _waterTimer += dt;
                    if (_waterTimer >= WaterUpdateInterval)
                    {
                        _waterTimer = 0f;
                        RefreshWaterMesh();
                    }
                }
            }
            if (_waterNormalTex != null)
            {
                float t = Time.time;
                Vector2 offA = new Vector2(t * 0.020f, t * 0.013f);
                Vector2 offB = new Vector2(t * 0.010f, -t * 0.014f);
                if (_waterMaterial != null)
                {
                    _waterMaterial.SetTextureOffset("_MainTex", offA);
                    _waterMaterial.SetTextureOffset("_BumpMap", offB);
                }
                if (_oceanCapMaterial != null)
                {
                    _oceanCapMaterial.SetTextureOffset("_MainTex", offA);
                    _oceanCapMaterial.SetTextureOffset("_BumpMap", offB);
                }
            }
            if (!_debugColorOverride && _terrainMaterial != null && _terrainFadeMaterial != null && _root != null)
            {
                // 原生地形着色器亮度随太阳高度变化；用反向补偿让覆盖层在全天保持与周边草地接近的明度。
                Vector3d center = new Vector3d(_impact.DirX, _impact.DirY, _impact.DirZ).normalized;
                Vector3 upWorld = _pqs.transform.TransformDirection(center).normalized;
                float ndl = 0.2f;
                if (Planetarium.fetch != null && Planetarium.fetch.Sun != null)
                {
                    Vector3d toSun = Planetarium.fetch.Sun.position - _root.transform.position;
                    ndl = (float)Vector3d.Dot(upWorld, toSun.normalized);
                }
                float light = Mathf.Clamp01(ndl);
                float factor = light > 0.02f ? (1.55f + 1.8f * (1f - light)) : 0.6f;
                Color tint = new Color(factor, factor * 1.02f, factor * 0.93f, 1f);
                _terrainMaterial.SetColor("_Color", tint);
                _terrainFadeMaterial.SetColor("_Color", tint);
            }
        }

        // ------------------------------------------------------------------
        // 地形覆盖层
        // ------------------------------------------------------------------
        private void BuildTerrain()
        {
            int n = _terrainN;
            int side = n + 1;
            float half = (float)_halfSize;
            float invHalf = 1f / half;
            Vector3d center;
            Vector3d east;
            Vector3d north;
            TerrainFrame.GetAxes(_impact, out center, out east, out north);

            // 主相机内渲染：小幅抬高以压过 PQS/Parallax 位移，同时保持被场景物体正常遮挡。
            float bias = (float)Math.Max(1.5, Math.Min(12.0, 1.5 + _impact.Depth * 0.010));
            var verts = new Vector3[side * side];
            var normals = new Vector3[side * side];
            var uvs = new Vector2[side * side];
            var dirs = new Vector3d[side * side];

            for (int j = 0; j < side; j++)
            {
                double y = -_halfSize + (2.0 * _halfSize) * j / n;
                for (int i = 0; i < side; i++)
                {
                    double x = -_halfSize + (2.0 * _halfSize) * i / n;
                    Vector3d dir = TerrainFrame.Direction(center, east, north, x, y, _bodyRadius);
                    int idx = j * side + i;
                    double height = _pqs.GetSurfaceHeight(dir);
                    Vector3d pos = dir * (height + bias);
                    verts[idx] = new Vector3((float)pos.x, (float)pos.y, (float)pos.z);
                    dirs[idx] = dir;
                    uvs[idx] = new Vector2((i) / (float)n, (j) / (float)n);
                }
            }

            for (int j = 0; j < side; j++)
            {
                int jm = j > 0 ? j - 1 : j;
                int jp = j < n ? j + 1 : j;
                for (int i = 0; i < side; i++)
                {
                    int im = i > 0 ? i - 1 : i;
                    int ip = i < n ? i + 1 : i;
                    int idx = j * side + i;
                    Vector3 right = verts[j * side + ip] - verts[j * side + im];
                    Vector3 up = verts[jp * side + i] - verts[jm * side + i];
                    Vector3 normal = Vector3.Cross(right, up);
                    if (normal.sqrMagnitude < 1e-8f)
                    {
                        normal = new Vector3((float)dirs[idx].x, (float)dirs[idx].y, (float)dirs[idx].z);
                    }
                    else
                    {
                        normal.Normalize();
                        if (Vector3.Dot(normal, new Vector3((float)dirs[idx].x, (float)dirs[idx].y, (float)dirs[idx].z)) < 0f)
                        {
                            normal = -normal;
                        }
                    }
                    normals[idx] = normal;
                }
            }

            // 拆成两个子网格：内部（alpha=1，不透明并写深度）与边缘淡出环（透明混合）。
            var trisOpaque = new List<int>(n * n * 6);
            var trisFade = new List<int>(n * n * 6);
            double cellSize = (2.0 * _halfSize) / n;
            for (int j = 0; j < n; j++)
            {
                double cy = -_halfSize + (j + 0.5) * cellSize;
                for (int i = 0; i < n; i++)
                {
                    int v00 = j * side + i;
                    int v10 = v00 + 1;
                    int v01 = v00 + side;
                    int v11 = v01 + 1;
                    double cx = -_halfSize + (i + 0.5) * cellSize;
                    float u = UNormAt((float)cx, (float)cy);
                    float edge = (float)(Math.Max(Math.Abs(cx), Math.Abs(cy)) * invHalf);
                    List<int> target = (u <= 1.42f && edge <= 0.84f) ? trisOpaque : trisFade;
                    target.Add(v00); target.Add(v10); target.Add(v01);
                    target.Add(v10); target.Add(v11); target.Add(v01);
                }
            }

            _terrainMesh = new Mesh();
            _terrainMesh.name = "CraterTerrainMesh_" + _impact.Id;
            _terrainMesh.MarkDynamic();
            _terrainMesh.vertices = verts;
            _terrainMesh.normals = normals;
            _terrainMesh.uv = uvs;
            _terrainMesh.subMeshCount = 2;
            _terrainMesh.SetTriangles(trisOpaque.ToArray(), 0);
            _terrainMesh.SetTriangles(trisFade.ToArray(), 1);
            _terrainMesh.RecalculateTangents();
            _terrainMesh.RecalculateBounds();

            int texSize = _impact.Radius >= 120.0 ? 1024 : (_impact.Radius >= 25.0 ? 512 : 256);
            BuildTerrainTextures(texSize);

            _terrainMaterial = CreateTerrainOpaqueMaterial(_albedoTex, _normalTex);
            _terrainFadeMaterial = CreateTerrainFadeMaterial(_albedoTex);
            var go = new GameObject("CraterTerrain_" + _impact.Id);
            go.transform.SetParent(_root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = _terrainMesh;
            _terrainRenderer = go.AddComponent<MeshRenderer>();
            _terrainRenderer.sharedMaterials = new Material[] { _terrainMaterial, _terrainFadeMaterial };
            _terrainRenderer.receiveShadows = true;
            _terrainRenderer.shadowCastingMode = ShadowCastingMode.Off;

            _buildReport = "id=" + _impact.Id +
                           " body=" + _bodyName +
                           " radius=" + _impact.Radius.ToString("F0", CultureInfo.InvariantCulture) +
                           " mesh=" + side + "x" + side +
                           " tex=" + texSize;
        }

        private Material CreateTerrainOpaqueMaterial(Texture2D albedo, Texture2D normal)
        {
            Shader shader = Shader.Find("Legacy Shaders/Diffuse");
            if (shader == null) shader = Shader.Find("KSP/Scenery/Diffuse");
            if (shader == null) throw new InvalidOperationException("terrain shader not available");
            var mat = new Material(shader);
            mat.name = "CraterTerrainOpaque_" + _impact.Id;
            mat.SetColor("_Color", new Color(2.5f, 2.6f, 2.3f, 1f));
            mat.SetTexture("_MainTex", albedo);
            mat.renderQueue = 2510;
            return mat;
        }

        private Material CreateTerrainFadeMaterial(Texture2D albedo)
        {
            Shader shader = Shader.Find("Legacy Shaders/Transparent/Diffuse");
            if (shader == null) shader = Shader.Find("Legacy Shaders/Diffuse");
            if (shader == null) throw new InvalidOperationException("terrain fade shader not available");
            var mat = new Material(shader);
            mat.name = "CraterTerrainFade_" + _impact.Id;
            mat.SetColor("_Color", new Color(2.5f, 2.6f, 2.3f, 1f));
            mat.SetTexture("_MainTex", albedo);
            mat.renderQueue = 2511;
            return mat;
        }

        private void BuildTerrainTextures(int size)
        {
            var albedo = new Color32[size * size];
            var metal = new Color32[size * size];
            var heights = new float[size * size];
            float half = (float)_halfSize;
            float invHalf = 1f / half;
            float radius = (float)_impact.Radius;
            float meltStrength = SmoothStep(60f, 420f, radius);

            for (int py = 0; py < size; py++)
            {
                float y = ((py + 0.5f) / size * 2f - 1f) * half;
                for (int px = 0; px < size; px++)
                {
                    float x = ((px + 0.5f) / size * 2f - 1f) * half;
                    float uNorm;
                    float dh = EvaluatePlanar(_impact, x, y, radius, out uNorm);
                    float depthMeters = -dh;
                    float depthNorm = Clamp01(depthMeters / Math.Max((float)_impact.Depth, 0.001f));
                    float rim = Clamp01(dh / Math.Max((float)_impact.RimHeight, 0.001f));

                    float invR = 1f / Math.Max(radius, 0.001f);
                    float ux = x * invR;
                    float uy = y * invR;
                    float grassNoise = Fbm(ux * 0.35f + 11f, uy * 0.35f + 7f, 7, 4);
                    float detail = Fbm(ux * 3.2f, uy * 3.2f, 13, 4);
                    float fine = ValueNoise(ux * 16f, uy * 16f, 21);

                    // 原生草地配色（按截图校准，亮度和色相接近 KSC 周边草丛）
                    float grit = Fbm(ux * 22f, uy * 22f, 61, 3);
                    float g = grassNoise * 0.55f + detail * 0.25f + 0.10f;
                    float br = Lerp(0.34f, 0.43f, g);
                    float bg = Lerp(0.41f, 0.51f, g);
                    float bb = Lerp(0.24f, 0.32f, g);
                    float grain = 0.86f + grit * 0.26f + fine * 0.05f;
                    br *= grain;
                    bg *= grain;
                    bb *= grain;

                    // 坑缘抛射物与外围灼烧
                    float outerScorch = SmoothStep(1.85f, 1.05f, uNorm) * (0.10f + 0.16f * detail);
                    float rimMask = Clamp01(rim * 1.10f) * Clamp01(1.65f - uNorm);
                    float disturbed = Clamp01(outerScorch + rimMask * 0.72f);
                    float dr = Lerp(0.25f, 0.40f, detail);
                    float dg = Lerp(0.21f, 0.34f, detail);
                    float db = Lerp(0.16f, 0.27f, detail);
                    br = Lerp(br, dr, disturbed * 0.80f);
                    bg = Lerp(bg, dg, disturbed * 0.80f);
                    bb = Lerp(bb, db, disturbed * 0.80f);

                    // 坑缘外侧的放射状抛射条纹（用单位方向向量避免角度接缝）
                    float distPlanar = (float)Math.Sqrt(x * x + y * y) + 1e-4f;
                    float streak = ValueNoise((x / distPlanar) * 7f, (y / distPlanar) * 7f, 5);
                    float ejectaRing = SmoothStep(1.55f, 1.00f, uNorm) * SmoothStep(0.90f, 1.25f, uNorm);
                    float ejectaAmt = ejectaRing * (0.20f + streak * 0.50f);
                    br = Lerp(br, 0.52f, ejectaAmt * 0.45f);
                    bg = Lerp(bg, 0.47f, ejectaAmt * 0.45f);
                    bb = Lerp(bb, 0.36f, ejectaAmt * 0.45f);

                    // 还原上一版自然外观：坑壁保留草皮土色，深部渐变灰褐岩土；不做规则环带/黑色眼眶。
                    float bowl = SmoothStep(1.03f, 0.88f, uNorm);
                    float depthT = Clamp01(depthMeters / Math.Max((float)_impact.Depth, 0.001f));
                    float rockNoise = Fbm(ux * 2.3f, uy * 2.3f, 37, 4);
                    float rockTone = 0.68f + 0.42f * rockNoise;
                    float rr = 0.36f * rockTone;
                    float rg = 0.33f * rockTone;
                    float rb = 0.27f * rockTone;
                    float rockMask = bowl * SmoothStep(0.32f, 0.86f, depthT);
                    br = Lerp(br, rr, rockMask);
                    bg = Lerp(bg, rg, rockMask);
                    bb = Lerp(bb, rb, rockMask);
                    float melt = 0f;

                    float floorDark = SmoothStep(0.78f, 1.0f, depthT) * bowl * 0.45f;
                    float charShade = 0.65f + 0.45f * detail;
                    br = Lerp(br, 0.20f * charShade, floorDark);
                    bg = Lerp(bg, 0.185f * charShade, floorDark);
                    bb = Lerp(bb, 0.16f * charShade, floorDark);

                    float lipChar = SmoothStep(1.08f, 0.96f, uNorm) * (1f - bowl * 0.60f) * 0.25f;
                    br = Lerp(br, 0.18f, lipChar);
                    bg = Lerp(bg, 0.16f, lipChar);
                    bb = Lerp(bb, 0.14f, lipChar);

                    // 径向淡出 + 方形边界保护，与原生 PQS 地形衔接
                    float radialFade = 1f - SmoothStep(1.45f, 1.92f, uNorm);
                    float edge = Math.Max(Math.Abs(x), Math.Abs(y)) * invHalf;
                    float edgeFade = 1f - SmoothStep(0.86f, 0.995f, edge);
                    float alpha = radialFade * edgeFade;

                    int idx = py * size + px;
                    albedo[idx] = new Color32(
                        (byte)(Clamp01(br) * 255f),
                        (byte)(Clamp01(bg) * 255f),
                        (byte)(Clamp01(bb) * 255f),
                        (byte)(Clamp01(alpha) * 255f));

                    float smooth = 0.05f + 0.05f * detail + melt * 0.62f;
                    float metallic = melt * 0.25f;
                    metal[idx] = new Color32(
                        (byte)(Clamp01(metallic) * 255f),
                        (byte)(Clamp01(metallic) * 255f),
                        (byte)(Clamp01(metallic) * 255f),
                        (byte)(Clamp01(smooth) * 255f));

                    float hgt = Fbm(ux * 1.2f, uy * 1.2f, 53, 3) * 0.35f +
                                rockNoise * 0.15f + detail * 0.10f + fine * 0.04f;
                    heights[idx] = hgt;
                }
            }

            var normalBytes = new Color32[size * size];
            float normalScale = 6.0f * (size / 512f);
            for (int py = 0; py < size; py++)
            {
                int ym = py > 0 ? py - 1 : py;
                int yp = py < size - 1 ? py + 1 : py;
                for (int px = 0; px < size; px++)
                {
                    int xm = px > 0 ? px - 1 : px;
                    int xp = px < size - 1 ? px + 1 : px;
                    float dx = (heights[py * size + xp] - heights[py * size + xm]) * normalScale;
                    float dy = (heights[yp * size + px] - heights[ym * size + px]) * normalScale;
                    Vector3 nrm = new Vector3(-dx, -dy, 1f);
                    nrm.Normalize();
                    // DXT5nm 桌面路径：x 存在 A 通道，y 存在 G 通道。
                    normalBytes[py * size + px] = new Color32(
                        128,
                        (byte)(Clamp01(nrm.y * 0.5f + 0.5f) * 255f),
                        128,
                        (byte)(Clamp01(nrm.x * 0.5f + 0.5f) * 255f));
                }
            }

            _albedoTex = new Texture2D(size, size, TextureFormat.RGBA32, true);
            _albedoTex.name = "CraterAlbedo_" + _impact.Id;
            _albedoTex.wrapMode = TextureWrapMode.Clamp;
            _albedoTex.filterMode = FilterMode.Trilinear;
            _albedoTex.anisoLevel = 4;
            _albedoTex.SetPixels32(albedo);
            _albedoTex.Apply(true, false);

            _normalTex = new Texture2D(size, size, TextureFormat.RGBA32, true);
            _normalTex.name = "CraterNormal_" + _impact.Id;
            _normalTex.wrapMode = TextureWrapMode.Clamp;
            _normalTex.filterMode = FilterMode.Trilinear;
            _normalTex.anisoLevel = 4;
            _normalTex.SetPixels32(normalBytes);
            _normalTex.Apply(true, false);

            _metalTex = new Texture2D(size, size, TextureFormat.RGBA32, true);
            _metalTex.name = "CraterMetal_" + _impact.Id;
            _metalTex.wrapMode = TextureWrapMode.Clamp;
            _metalTex.filterMode = FilterMode.Bilinear;
            _metalTex.SetPixels32(metal);
            _metalTex.Apply(true, false);
        }

        // 与 TerrainModel.Evaluate / EvaluateOblique 保持一致的平面化形式，仅用于贴图着色。
        private static float EvaluatePlanar(ImpactEvent impact, float x, float y, float radius, out float uNorm)
        {
            if (impact.Shape == ImpactEvent.ShapeOblique)
            {
                float s = x;
                float q = y;
                float a = s >= 0f ? (float)impact.DownLength : (float)impact.UpLength;
                float lateral = (float)impact.LateralRadius;
                if (a <= 1e-4f || lateral <= 1e-4f) { uNorm = 10f; return 0f; }
                float sn = s / a;
                float qn = q / lateral;
                uNorm = (float)Math.Sqrt(sn * sn + qn * qn);
                float delta = 0f;
                if (uNorm < 1f)
                {
                    float bowl = (float)Math.Pow(1.0 - (double)(sn * sn + qn * qn), impact.ProfilePower);
                    float down = Math.Max(-1f, Math.Min(1f, sn));
                    float asymmetry = 1f - 0.34f * (float)impact.Obliquity * (float)Math.Pow(Math.Max(0.0, down), 1.35);
                    float upDeepen = 1f + 0.10f * (float)impact.Obliquity * Math.Max(0f, -down);
                    delta -= (float)impact.Depth * bowl * asymmetry * upDeepen;
                }
                float dist = (float)Math.Sqrt(s * s + q * q) + 1e-6f;
                float cosAng = s / dist;
                float upRange = Math.Max(0f, -cosAng);
                float downRange = Math.Max(0f, cosAng);
                float rimArg = (uNorm - (float)impact.RimCenter) / Math.Max((float)impact.RimWidth, 1e-4f);
                float rimProfile = (float)Math.Exp(-rimArg * rimArg) *
                                   (1f - 0.85f * (float)impact.Obliquity * (float)Math.Pow(upRange, 1.5)) *
                                   (1f + 0.65f * (float)impact.Obliquity * (float)Math.Pow(downRange, 1.3));
                delta += (float)impact.RimHeight * rimProfile;
                float apronArg = (uNorm - 1.45f) / 0.30f;
                float apron = (float)Math.Exp(-apronArg * apronArg) *
                              (0.30f + 1.8f * (float)impact.Obliquity * (float)Math.Pow(downRange, 2.0));
                delta += (float)impact.RimHeight * 0.25f * apron;
                return delta;
            }
            else
            {
                float dist = (float)Math.Sqrt(x * x + y * y);
                uNorm = dist / Math.Max(radius, 1e-4f);
                float delta = 0f;
                if (uNorm <= 1f)
                {
                    float bowl = 1f - uNorm * uNorm;
                    delta -= (float)impact.Depth * (float)Math.Pow(bowl, impact.ProfilePower);
                }
                float rimArg = (uNorm - (float)impact.RimCenter) / Math.Max((float)impact.RimWidth, 1e-4f);
                delta += (float)impact.RimHeight * (float)Math.Exp(-rimArg * rimArg);
                float apronArg = (uNorm - 1.45f) / 0.30f;
                delta += (float)impact.RimHeight * 0.25f * (float)Math.Exp(-apronArg * apronArg);
                return delta;
            }
        }

        // ------------------------------------------------------------------
        // 水面网格与材质
        // ------------------------------------------------------------------
        private void BuildWater()
        {
            if (Water == null || !Water.Enabled) return;
            int n = Water.N;
            int side = n + 1;
            float half = (float)Water.HalfSize;
            Vector3d center;
            Vector3d east;
            Vector3d north;
            TerrainFrame.GetAxes(_impact, out center, out east, out north);

            _waterDirs = new Vector3[side * side];
            _waterVerts = new Vector3[side * side];
            var normals = new Vector3[side * side];
            var uvs = new Vector2[side * side];
            for (int j = 0; j < side; j++)
            {
                float y = -half + (2f * half) * j / n;
                for (int i = 0; i < side; i++)
                {
                    float x = -half + (2f * half) * i / n;
                    Vector3d dir = TerrainFrame.Direction(center, east, north, x, y, _bodyRadius);
                    int idx = j * side + i;
                    Vector3 u = new Vector3((float)dir.x, (float)dir.y, (float)dir.z);
                    _waterDirs[idx] = u;
                    normals[idx] = u;
                    uvs[idx] = new Vector2(x / 150f, y / 150f);
                }
            }

            var tris = new List<int>(n * n * 6);
            double cell = Water.Dx;
            for (int j = 0; j < n; j++)
            {
                float cy = -half + (float)((j + 0.5) * cell);
                for (int i = 0; i < n; i++)
                {
                    float cx = -half + (float)((i + 0.5) * cell);
                    // 只渲染坑碗内部（uNorm < 1.15）的水面，边界埋在坑壁岩体内，
                    // 避免低分辨率水网格在远处海岸线上出现阶梯切口，也与外部原版海洋解耦。
                    if (UNormAt(cx, cy) > 1.36f) continue;
                    if (Math.Max(Math.Abs(cx), Math.Abs(cy)) > _halfSize * 0.82) continue;
                    int v00 = j * side + i;
                    int v10 = v00 + 1;
                    int v01 = v00 + side;
                    int v11 = v01 + 1;
                    tris.Add(v00);
                    tris.Add(v10);
                    tris.Add(v01);
                    tris.Add(v10);
                    tris.Add(v11);
                    tris.Add(v01);
                }
            }

            _waterMesh = new Mesh();
            _waterMesh.name = "CraterWaterMesh_" + _impact.Id;
            _waterMesh.MarkDynamic();
            _waterMesh.vertices = _waterVerts;
            _waterMesh.normals = normals;
            _waterMesh.uv = uvs;
            _waterMesh.triangles = tris.ToArray();
            _waterMesh.RecalculateTangents();
            RefreshWaterMesh();

            _waterMaterial = CreateWaterMaterial("CraterWaterMaterial_" + _impact.Id, 2520);

            var go = new GameObject("CraterWater_" + _impact.Id);
            go.transform.SetParent(_root.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = _waterMesh;
            _waterRenderer = go.AddComponent<MeshRenderer>();
            _waterRenderer.sharedMaterial = _waterMaterial;
            _waterRenderer.receiveShadows = true;
            _waterRenderer.shadowCastingMode = ShadowCastingMode.Off;
        }

        private Material CreateWaterMaterial(string name, int queue)
        {
            Shader sh = Shader.Find("KSP/Bumped Specular (Transparent)");
            if (sh == null) sh = Shader.Find("KSP/Specular (Transparent)");
            if (sh == null) sh = Shader.Find("Legacy Shaders/Transparent/Specular");
            if (sh == null) sh = Shader.Find("Legacy Shaders/Transparent/Diffuse");
            Material mat = new Material(sh);
            mat.name = name;
            // 接近 Scatterer 原生海面的蓝灰/天空反射色调，避免坑内水面与外部海面出现明显色差。
            mat.SetColor("_Color", new Color(0.085f, 0.32f, 0.58f, 0.94f));
            if (mat.HasProperty("_Opacity")) mat.SetFloat("_Opacity", 0.94f);
            if (mat.HasProperty("_MainTex") && _waterRippleTex != null)
            {
                mat.SetTexture("_MainTex", _waterRippleTex);
                mat.SetTextureScale("_MainTex", new Vector2(0.12f, 0.12f));
            }
            if (mat.HasProperty("_BumpMap") && _waterNormalTex != null)
            {
                mat.SetTexture("_BumpMap", _waterNormalTex);
                mat.SetTextureScale("_BumpMap", new Vector2(0.18f, 0.18f));
                if (mat.HasProperty("_BumpScale")) mat.SetFloat("_BumpScale", 0.9f);
                mat.EnableKeyword("_NORMALMAP");
            }
            if (mat.HasProperty("_SpecColor")) mat.SetColor("_SpecColor", new Color(0.72f, 0.78f, 0.86f, 1f));
            if (mat.HasProperty("_Shininess")) mat.SetFloat("_Shininess", 0.62f);
            if (mat.HasProperty("_RimColor")) mat.SetColor("_RimColor", new Color(0.10f, 0.16f, 0.22f, 1f));
            mat.renderQueue = queue;
            return mat;
        }

        private static Texture2D BuildWaterNormalTexture()
        {
            const int size = 256;
            var bytes = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float hC = TileNoise(x, y, size, 4, 11) + 0.5f * TileNoise(x, y, size, 8, 23);
                    float hX = TileNoise((x + 1) % size, y, size, 4, 11) + 0.5f * TileNoise((x + 1) % size, y, size, 8, 23);
                    float hY = TileNoise(x, (y + 1) % size, size, 4, 11) + 0.6f * TileNoise(x, (y + 1) % size, size, 8, 23);
                    float dx = (hX - hC) * 9.0f;
                    float dy = (hY - hC) * 9.0f;
                    Vector3 n = new Vector3(-dx, -dy, 1f);
                    n.Normalize();
                    bytes[y * size + x] = new Color32(
                        128,
                        (byte)(Clamp01(n.y * 0.5f + 0.5f) * 255f),
                        128,
                        (byte)(Clamp01(n.x * 0.5f + 0.5f) * 255f));
                }
            }
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true);
            tex.name = "CraterWaterNormalMap";
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 4;
            tex.SetPixels32(bytes);
            tex.Apply(true, false);
            return tex;
        }

        private static Texture2D BuildWaterRippleTexture()
        {
            const int size = 256;
            var bytes = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float hC = TileNoise(x, y, size, 4, 11) + 0.5f * TileNoise(x, y, size, 8, 23);
                    float hL = TileNoise((x + 2) % size, y, size, 4, 11) + 0.5f * TileNoise((x + 2) % size, y, size, 8, 23);
                    float hU = TileNoise(x, (y + 2) % size, size, 4, 11) + 0.5f * TileNoise(x, (y + 2) % size, size, 8, 23);
                    float ripple = Clamp01(0.72f + (hC - 0.75f) * 0.9f + (hL - hU) * 0.25f);
                    byte c = (byte)(ripple * 255f);
                    bytes[y * size + x] = new Color32(c, c, c, 255);
                }
            }
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true);
            tex.name = "CraterWaterRipple";
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 2;
            tex.SetPixels32(bytes);
            tex.Apply(true, false);
            return tex;
        }

        private float UNormAt(float x, float y)
        {
            if (_impact.Shape == ImpactEvent.ShapeOblique)
            {
                float s = x;
                float q = y;
                float a = s >= 0f ? (float)_impact.DownLength : (float)_impact.UpLength;
                float lateral = (float)_impact.LateralRadius;
                if (a <= 1e-4f || lateral <= 1e-4f) return 10f;
                float sn = s / a;
                float qn = q / lateral;
                return (float)Math.Sqrt(sn * sn + qn * qn);
            }
            float r = (float)_impact.Radius;
            if (r <= 1e-4f) return 10f;
            return (float)Math.Sqrt(x * x + y * y) / r;
        }

        public void RefreshWaterMesh()
        {
            if (Water == null || !Water.Enabled || _waterMesh == null) return;
            int n = Water.N;
            int side = n + 1;
            double seaRadius = _pqs.radius;
            double[] z = Water.Z;
            double[] h = Water.H;
            int vcount = side * side;
            if (_targetEta == null || _targetEta.Length != vcount)
            {
                _targetEta = new double[vcount];
                _dispEta = new double[vcount];
                _blurEta = new double[vcount];
                _dispReady = false;
            }

            for (int j = 0; j < side; j++)
            {
                for (int i = 0; i < side; i++)
                {
                    double etaSum = 0.0;
                    double zSum = 0.0;
                    int wetCount = 0;
                    int cellCount = 0;
                    for (int dj = -1; dj <= 0; dj++)
                    {
                        int cj = j + dj;
                        if (cj < 0 || cj >= n) continue;
                        for (int di = -1; di <= 0; di++)
                        {
                            int ci = i + di;
                            if (ci < 0 || ci >= n) continue;
                            int c = cj * n + ci;
                            double zc = z[c];
                            zSum += zc;
                            cellCount++;
                            if (h[c] > 0.40)
                            {
                                etaSum += zc + h[c];
                                wetCount++;
                            }
                        }
                    }
                    double zCorner = cellCount > 0 ? zSum / cellCount : 0.0;
                    double surfElev;
                    if (wetCount > 0)
                    {
                        surfElev = etaSum / wetCount;
                        if (surfElev < zCorner - 0.05)
                        {
                            surfElev = Math.Min(surfElev, zCorner - 0.35);
                        }
                    }
                    else
                    {
                        surfElev = zCorner - 4.0;
                    }
                    _targetEta[j * side + i] = surfElev;
                }
            }

            // 轻度空间平滑，压掉粗网格单元尺度的锯齿波纹。
            for (int pass = 0; pass < 2; pass++)
            {
                for (int j = 0; j < side; j++)
                {
                    for (int i = 0; i < side; i++)
                    {
                        int idx = j * side + i;
                        double c0 = _targetEta[idx];
                        if (c0 < -50.0) { _blurEta[idx] = c0; continue; }
                        double sum = c0 * 2.0;
                        double wsum = 2.0;
                        if (i > 0 && _targetEta[idx - 1] > -50.0) { sum += _targetEta[idx - 1]; wsum += 1.0; }
                        if (i < side - 1 && _targetEta[idx + 1] > -50.0) { sum += _targetEta[idx + 1]; wsum += 1.0; }
                        if (j > 0 && _targetEta[idx - side] > -50.0) { sum += _targetEta[idx - side]; wsum += 1.0; }
                        if (j < side - 1 && _targetEta[idx + side] > -50.0) { sum += _targetEta[idx + side]; wsum += 1.0; }
                        _blurEta[idx] = sum / wsum;
                    }
                }
                double[] tmp = _targetEta; _targetEta = _blurEta; _blurEta = tmp;
            }

            // 时间低通滤波，避免模拟震荡导致水面每帧抖动。
            double blend = _dispReady ? 0.20 : 1.0;
            for (int idx = 0; idx < vcount; idx++)
            {
                double t = _targetEta[idx];
                double d = _dispEta[idx] + (t - _dispEta[idx]) * blend;
                if (Math.Abs(t - d) < 0.002) d = t;
                _dispEta[idx] = d;
                int i = idx % side;
                int j = idx / side;
                Vector3 u = _waterDirs[idx];
                float r = (float)(seaRadius + d);
                _waterVerts[idx] = new Vector3(u.x * r, u.y * r, u.z * r);
            }
            _dispReady = true;
            _waterMesh.vertices = _waterVerts;
            Vector3d center = new Vector3d(_impact.DirX, _impact.DirY, _impact.DirZ).normalized;
            float cRad = (float)seaRadius;
            Vector3 centerLocal = new Vector3((float)(center.x * cRad), (float)(center.y * cRad), (float)(center.z * cRad));
            float half = (float)Water.HalfSize;
            _waterMesh.bounds = new Bounds(centerLocal, new Vector3(half * 2.2f, half * 2.2f, half * 2.2f));
        }

        public void SetDebugColor(Color c)
        {
            _debugColorOverride = true;
            if (_terrainMaterial != null) _terrainMaterial.SetColor("_Color", c);
            if (_terrainFadeMaterial != null) _terrainFadeMaterial.SetColor("_Color", c);
        }

        public string ProjectMesh(Camera cam)
        {
            if (_terrainMesh == null || _root == null) return "no-mesh";
            Vector3[] vs = _terrainMesh.vertices;
            float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            int inside = 0;
            int behind = 0;
            Transform rt = _root.transform;
            for (int i = 0; i < vs.Length; i += 17)
            {
                Vector3 w = rt.TransformPoint(vs[i]);
                Vector3 vp = cam.WorldToViewportPoint(w);
                if (vp.z <= 0f) behind++;
                if (vp.z > 0f && vp.x >= 0f && vp.x <= 1f && vp.y >= 0f && vp.y <= 1f) inside++;
                if (vp.x < minX) minX = vp.x;
                if (vp.x > maxX) maxX = vp.x;
                if (vp.y < minY) minY = vp.y;
                if (vp.y > maxY) maxY = vp.y;
                if (vp.z < minZ) minZ = vp.z;
                if (vp.z > maxZ) maxZ = vp.z;
            }
            int side = (int)Math.Sqrt(vs.Length);
            int ci = side / 2;
            int c00 = ci * side + ci;
            int c10 = c00 + 1;
            int c01 = c00 + side;
            Vector3 a = cam.WorldToViewportPoint(rt.TransformPoint(vs[c00]));
            Vector3 b = cam.WorldToViewportPoint(rt.TransformPoint(vs[c10]));
            Vector3 c = cam.WorldToViewportPoint(rt.TransformPoint(vs[c01]));
            float signedArea = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
            Vector3 centerW = rt.TransformPoint(vs[c00]);
            Vector3 w0 = rt.TransformPoint(vs[0]);
            Vector3 wMax = rt.TransformPoint(vs[vs.Length - 1]);
            return "vpX=[" + minX.ToString("F2") + "," + maxX.ToString("F2") + "] vpY=[" + minY.ToString("F2") + "," + maxY.ToString("F2") + "] vpZ=[" + minZ.ToString("F2") + "," + maxZ.ToString("F2") + "] inside=" + inside + " behind=" + behind + " sampled=" + ((vs.Length + 16) / 17) +
                   " triArea=" + signedArea.ToString("F4") +
                   " cW=" + centerW.ToString("F0") + " w0=" + w0.ToString("F0") + " wMax=" + wMax.ToString("F0") +
                   " tris=" + _terrainMesh.triangles.Length;
        }

        public void SetDebugSolid()
        {
            if (_terrainRenderer == null) return;
            Shader sh = Shader.Find("Unlit/Color");
            if (sh == null) sh = Shader.Find("KSP/UnlitColor");
            if (sh == null) return;
            Material m = new Material(sh);
            m.SetColor("_Color", new Color(1f, 0f, 0.2f, 1f));
            m.renderQueue = 2450;
            _terrainRenderer.sharedMaterials = new Material[] { m, m };
        }

        public string DebugInfo()
        {
            if (_root == null) return "id=" + _impact.Id + " no-root";
            if (_terrainMesh == null)
            {
                return "id=" + _impact.Id + " nativePQS terrain=off water=" + (Water == null ? "none" : Water.Describe());
            }
            Camera cam = Camera.main;
            Bounds b = _terrainMesh.bounds;
            Vector3 wc = _root.transform.TransformPoint(b.center);
            Vector3 p = _pqs.transform.position;
            Vector3 camPos = cam == null ? Vector3.zero : cam.transform.position;
            string shaderName = _terrainMaterial == null || _terrainMaterial.shader == null ? "-" : _terrainMaterial.shader.name;
            return "id=" + _impact.Id +
                   " rootActive=" + _root.activeInHierarchy +
                   " rootLayer=" + _root.layer +
                   " terrainLayer=" + (_terrainRenderer == null ? -1 : _terrainRenderer.gameObject.layer) +
                   " waterLayer=" + (_waterRenderer == null ? -1 : _waterRenderer.gameObject.layer) +
                   " rootScale=" + _root.transform.lossyScale.ToString("F3") +
                   " pqsScale=" + _pqs.transform.lossyScale.ToString("F3") +
                   " pqsPos=" + p.ToString("F0") +
                   " verts=" + _terrainMesh.vertexCount +
                   " boundsSize=" + b.size.ToString("F0") +
                   " boundsWorld=" + wc.ToString("F0") +
                   " camPos=" + camPos.ToString("F0") +
                   " camDist=" + Vector3.Distance(camPos, wc).ToString("F0") +
                   " rVisible=" + (_terrainRenderer == null ? "-" : _terrainRenderer.isVisible.ToString()) +
                   " rEnabled=" + (_terrainRenderer == null ? "-" : _terrainRenderer.enabled.ToString()) +
                   " shader=" + shaderName +
                   " color=" + (_terrainMaterial == null ? "-" : _terrainMaterial.GetColor("_Color").ToString()) +
                   " queue=" + (_terrainMaterial == null ? -1 : _terrainMaterial.renderQueue) +
                   " blend=" + (_terrainMaterial == null ? "-" : (_terrainMaterial.GetInt("_SrcBlend") + "/" + _terrainMaterial.GetInt("_DstBlend") + "/" + _terrainMaterial.GetInt("_ZWrite"))) +
                   " keyAlpha=" + (_terrainMaterial == null ? "-" : _terrainMaterial.IsKeywordEnabled("_ALPHABLEND_ON").ToString()) +
                   " texA=" + (int)(_albedoTex.GetPixels32()[(_albedoTex.width / 2) * _albedoTex.width + _albedoTex.width / 2].a) +
                   "," + (int)(_albedoTex.GetPixels32()[0].a) +
                   "," + (int)(_albedoTex.GetPixels32()[(_albedoTex.height * 3 / 4) * _albedoTex.width + (_albedoTex.width * 5 / 8)].a) +
                   " water=" + (Water == null ? "none" : Water.Describe());
        }

        public void Destroy()
        {
            ClearTerrainClones();
            DestroyObjectSafe(_terrainCloneMaterial);
            _terrainCloneMaterial = null;
            DestroyObjectSafe(_root);
            DestroyObjectSafe(_oceanCapMesh);
            DestroyObjectSafe(_oceanCapMaterial);
            DestroyObjectSafe(_terrainMesh);
            DestroyObjectSafe(_waterMesh);
            DestroyObjectSafe(_terrainMaterial);
            DestroyObjectSafe(_terrainFadeMaterial);
            DestroyObjectSafe(_waterMaterial);
            DestroyObjectSafe(_albedoTex);
            DestroyObjectSafe(_normalTex);
            DestroyObjectSafe(_metalTex);
            DestroyObjectSafe(_waterNormalTex);
            DestroyObjectSafe(_waterRippleTex);
            _root = null;
            _fireLights.Clear();
            _fireBaseIntensity.Clear();
            _oceanCapMesh = null;
            _oceanCapMaterial = null;
            _terrainMesh = null;
            _waterMesh = null;
            _terrainMaterial = null;
            _terrainFadeMaterial = null;
            _waterMaterial = null;
            _albedoTex = null;
            _normalTex = null;
            _metalTex = null;
            _waterNormalTex = null;
            Water = null;
        }

        private static void DestroyObjectSafe(UnityEngine.Object obj)
        {
            if (obj != null)
            {
                UnityEngine.Object.Destroy(obj);
            }
        }

        // ------------------------------------------------------------------
        // 噪声与插值
        // ------------------------------------------------------------------
        private static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            if (edge0 == edge1) return x < edge0 ? 0f : 1f;
            float t = Clamp01((x - edge0) / (edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        private static float Hash2(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0xffffffu) / 16777215f;
            }
        }

        private static float ValueNoise(float x, float y, int seed)
        {
            int xi = (int)Math.Floor(x);
            int yi = (int)Math.Floor(y);
            float fx = x - xi;
            float fy = y - yi;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            float a = Hash2(xi, yi, seed);
            float b = Hash2(xi + 1, yi, seed);
            float c = Hash2(xi, yi + 1, seed);
            float d = Hash2(xi + 1, yi + 1, seed);
            return Lerp(Lerp(a, b, fx), Lerp(c, d, fx), fy);
        }

        private static float Fbm(float x, float y, int seed, int octaves)
        {
            float sum = 0f;
            float amp = 0.5f;
            float total = 0f;
            for (int i = 0; i < octaves; i++)
            {
                sum += ValueNoise(x, y, seed + i * 17) * amp;
                total += amp;
                x *= 2.03f;
                y *= 2.03f;
                amp *= 0.5f;
            }
            return total > 0f ? sum / total : 0f;
        }

        // 周期值噪声：坐标对 size 取模，保证水面法线贴图无缝平铺。
        private static float TileNoise(int x, int y, int size, int cells, int seed)
        {
            float fx = (float)x / size * cells;
            float fy = (float)y / size * cells;
            int xi = (int)Math.Floor(fx);
            int yi = (int)Math.Floor(fy);
            float tx = fx - xi;
            float ty = fy - yi;
            tx = tx * tx * (3f - 2f * tx);
            ty = ty * ty * (3f - 2f * ty);
            int x1 = (xi + 1) % cells;
            int y1 = (yi + 1) % cells;
            int x0 = ((xi % cells) + cells) % cells;
            int y0 = ((yi % cells) + cells) % cells;
            float a = Hash2(x0, y0, seed);
            float b = Hash2(x1, y0, seed);
            float c = Hash2(x0, y1, seed);
            float d = Hash2(x1, y1, seed);
            return Lerp(Lerp(a, b, tx), Lerp(c, d, tx), ty);
        }
    }

    /// <summary>持续压住 Scatterer 海面渲染器（Scatterer 每帧会重新 enable）。</summary>
    [DefaultExecutionOrder(11000)]
    internal sealed class StockOceanHiderBehaviour : MonoBehaviour
    {
        public List<Renderer> Targets;
        private void LateUpdate()
        {
            if (Targets == null) return;
            for (int i = 0; i < Targets.Count; i++)
            {
                Renderer r = Targets[i];
                if (r != null && r.enabled) r.enabled = false;
            }
        }
    }

    /// <summary>
    /// 将覆盖层相机每帧同步到 KSP 飞行相机：清空深度后只渲染覆盖层（layer 30），
    /// 从而完全绕开原生 PQS/Parallax 的深度遮挡与位移偏差，同时保留覆盖层自身的正确遮挡。
    /// </summary>
    [DefaultExecutionOrder(10000)]
    internal sealed class CraterOverlayCameraBehaviour : MonoBehaviour
    {
        private Camera _cam;

        private void Awake()
        {
            _cam = GetComponent<Camera>();
        }

        private void LateUpdate()
        {
            if (_cam == null) return;
            bool ok = HighLogic.LoadedScene == GameScenes.FLIGHT && !MapView.MapIsEnabled;
            Camera main = null;
            if (ok)
            {
                if (FlightCamera.fetch != null) main = FlightCamera.fetch.mainCamera;
                if (main == null) main = Camera.main;
                if (main == null || !main.enabled || main.cullingMask == 0) ok = false;
            }
            if (!ok)
            {
                _cam.enabled = false;
                return;
            }
            Transform mt = main.transform;
            transform.SetPositionAndRotation(mt.position, mt.rotation);
            _cam.fieldOfView = main.fieldOfView;
            _cam.aspect = main.aspect;
            _cam.nearClipPlane = main.nearClipPlane;
            _cam.farClipPlane = main.farClipPlane;
            _cam.orthographic = main.orthographic;
            _cam.orthographicSize = main.orthographicSize;
            _cam.allowHDR = main.allowHDR;
            _cam.allowMSAA = main.allowMSAA;
            _cam.targetTexture = null;
            _cam.clearFlags = CameraClearFlags.Depth;
            _cam.cullingMask = 1 << CraterVisualSystem.OverlayLayer;
            _cam.renderingPath = RenderingPath.Forward;
            _cam.depth = main.depth + 0.5f;
            _cam.enabled = true;
        }
    }
}
