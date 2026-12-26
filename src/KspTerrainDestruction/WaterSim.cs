using System;
using System.Collections.Generic;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 局部浅水高度场求解器（局部惯性近似，类似 Cities: Skylines 的网格水模拟）：
    /// 以海平面为高程 0，网格单元保存地形高程 z、水深 h 与面流量 Q。
    /// 初始水只存在于爆炸前的原有海洋单元；爆炸坑内的水被清空，
    /// 之后由开放海洋边界按重力流与惯性自然灌入，可产生洪水与涌浪。
    /// </summary>
    internal sealed class WaterSim
    {
        public const double Gravity = 9.81;
        private const double ManningN = 0.03;
        private const double WetEpsilon = 1e-4;
        private const double DefaultSimSpeed = 6.0;

        public int N;
        public double HalfSize;
        public double Dx;
        public double[] Z;
        public double[] H;
        public double[] Qx;
        public double[] Qy;
        public bool[] Open;
        private double[] _scale;

        public double SimTime;
        public double MaxTime = 300.0;
        public double Dt = 0.2;
        public bool Active = true;
        public int OpenCells;
        public int WetCells;
        public double InitialVolume;
        public double InitialMaxDepth;
        public double MaxDepthSeen;
        public double LastComputeTime;
        public string BuildDebug = "";

        public bool Enabled { get { return N > 0; } }

        // 粗采样判断：只有当爆炸影响范围内地形可能低于海平面（或含原有海水）时才需要跑水模拟。
        public static bool ShouldEnable(int n, PQS pqs, double bodyRadius, List<ImpactEvent> impacts, ImpactEvent impact, double halfSize)
        {
            if (pqs == null || impact == null) return false;
            Vector3d center;
            Vector3d east;
            Vector3d north;
            TerrainFrame.GetAxes(impact, out center, out east, out north);
            const int probes = 17;
            double seaRadius = pqs.radius;
            for (int j = 0; j < probes; j++)
            {
                double y = -halfSize + (2.0 * halfSize) * j / (probes - 1);
                for (int i = 0; i < probes; i++)
                {
                    double x = -halfSize + (2.0 * halfSize) * i / (probes - 1);
                    Vector3d dir = TerrainFrame.Direction(center, east, north, x, y, bodyRadius);
                    double z = pqs.GetSurfaceHeight(dir) - seaRadius;
                    if (z < 2.0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        public bool Build(PQS pqs, double bodyRadius, List<ImpactEvent> impacts, ImpactEvent impact, int n, double halfSize)
        {
            N = n;
            HalfSize = halfSize;
            Dx = (2.0 * halfSize) / n;
            int count = n * n;
            Z = new double[count];
            H = new double[count];
            Qx = new double[count];
            Qy = new double[count];
            Open = new bool[count];
            _scale = new double[count];

            Vector3d center;
            Vector3d east;
            Vector3d north;
            TerrainFrame.GetAxes(impact, out center, out east, out north);
            double seaRadius = pqs.radius;

            bool anyOcean = false;
            double dbgMaxH = -1.0, dbgZNew = 0, dbgDelta = 0, dbgZBase = 0;
            double dbgX = 0, dbgY = 0;
            int dbgCenterDeltaSign = 0;
            for (int j = 0; j < n; j++)
            {
                double y = -halfSize + (j + 0.5) * Dx;
                for (int i = 0; i < n; i++)
                {
                    double x = -halfSize + (i + 0.5) * Dx;
                    int index = j * n + i;
                    Vector3d dir = TerrainFrame.Direction(center, east, north, x, y, bodyRadius);
                    double zNew = pqs.GetSurfaceHeight(dir) - seaRadius;
                    double delta = 0.0;
                    for (int k = 0; k < impacts.Count; k++)
                    {
                        delta += impacts[k].Evaluate(bodyRadius, dir);
                    }
                    double zBase = zNew - delta;
                    if (i == n / 2 && j == n / 2) dbgCenterDeltaSign = delta < -0.5 ? 1 : (delta > 0.5 ? 2 : 0);
                    if (zNew < -50 && delta > 0.5 && H.Length > 0 && index == -1) { }
                    Z[index] = zNew;

                    if (delta < -0.5)
                    {
                        // 爆炸把原有水体与岩土一并抛射/汽化，坑内初始无水。
                        H[index] = 0.0;
                    }
                    else if (zBase < 0.0)
                    {
                        // 原有海洋单元：保持海平面 0，若新地形被抬到海面以上则自然无水深。
                        H[index] = zNew < 0.0 ? -zNew : 0.0;
                        anyOcean = true;
                    }
                    else
                    {
                        H[index] = 0.0;
                    }

                    if (H[index] > dbgMaxH)
                    {
                        dbgMaxH = H[index]; dbgZNew = zNew; dbgDelta = delta; dbgZBase = zBase; dbgX = x; dbgY = y;
                    }
                    bool boundary = i == 0 || j == 0 || i == n - 1 || j == n - 1;
                    if (boundary && zBase < -0.05)
                    {
                        Open[index] = true;
                        OpenCells++;
                        anyOcean = true;
                    }
                }
            }
            BuildDebug = "maxInitH=" + dbgMaxH.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                         "@(" + dbgX.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + "," + dbgY.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + ")" +
                         " zNew=" + dbgZNew.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                         " delta=" + dbgDelta.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                         " zBase=" + dbgZBase.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                         " centerDeltaClass=" + dbgCenterDeltaSign;

            if (!anyOcean)
            {
                N = 0;
                return false;
            }

            double volume = 0.0;
            double maxDepth = 0.0;
            double minZ = 0.0;
            for (int k = 0; k < count; k++)
            {
                volume += H[k] * Dx * Dx;
                if (H[k] > maxDepth) maxDepth = H[k];
                if (Z[k] < minZ) minZ = Z[k];
            }
            InitialVolume = volume;
            InitialMaxDepth = maxDepth;
            double potentialDepth = Math.Max(maxDepth, -minZ);
            double waveSpeed = Math.Sqrt(Gravity * Math.Max(potentialDepth, 4.0));
            Dt = 0.28 * Dx / waveSpeed;
            if (Dt < 0.02) Dt = 0.02;
            if (Dt > 0.5) Dt = 0.5;
            SimTime = 0.0;
            Active = true;
            ComputeStats();
            return true;
        }

        public string Describe()
        {
            if (!Enabled) return "water=disabled";
            return "waterTime=" + SimTime.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                   " waterDt=" + Dt.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
                   " cells=" + N + "x" + N +
                   " cellSize=" + Dx.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                   " open=" + OpenCells +
                   " wet=" + WetCells +
                   " maxDepth=" + MaxDepthSeen.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) +
                   " init[" + BuildDebug + "]" +
                   " active=" + Active;
        }

        public void Advance(double simSeconds)
        {
            if (!Enabled || !Active) return;
            double remaining = Math.Min(simSeconds, MaxTime - SimTime);
            int guard = 0;
            while (remaining > 1e-6 && guard++ < 4000)
            {
                double dt = Math.Min(Dt, remaining);
                Step(dt);
                SimTime += dt;
                remaining -= dt;
            }
            if (SimTime >= MaxTime - 1e-6)
            {
                Active = false;
            }
            ComputeStats();
        }

        public void AdvanceRealtime(double realSeconds)
        {
            Advance(realSeconds * DefaultSimSpeed);
        }

        private void Step(double dt)
        {
            int n = N;
            double dx = Dx;
            double g = Gravity;
            double n2 = ManningN * ManningN;
            double dx2 = dx * dx;
            double dtOverDx2 = dt / dx2;

            // 东西向界面流量（正值：i -> i+1）
            for (int j = 0; j < n; j++)
            {
                int row = j * n;
                for (int i = 0; i < n - 1; i++)
                {
                    int a = row + i;
                    int b = a + 1;
                    double zl = Z[a];
                    double zr = Z[b];
                    double hl = H[a];
                    double hr = H[b];
                    double etal = hl > WetEpsilon ? zl + hl : zl;
                    double etar = hr > WetEpsilon ? zr + hr : zr;
                    double hf = Math.Max(etal, etar) - Math.Max(zl, zr);
                    if (hf > WetEpsilon)
                    {
                        double q = Qx[a];
                        double momentum = q + g * hf * dt * (etal - etar);
                        double friction = g * n2 * dt * Math.Abs(q) / (Math.Pow(hf, 7.0 / 3.0) * dx);
                        Qx[a] = momentum / (1.0 + friction);
                    }
                    else
                    {
                        Qx[a] = 0.0;
                    }
                }
            }

            // 南北向界面流量（正值：j -> j+1）
            for (int j = 0; j < n - 1; j++)
            {
                int row = j * n;
                int nextRow = row + n;
                for (int i = 0; i < n; i++)
                {
                    int a = row + i;
                    int b = nextRow + i;
                    double zl = Z[a];
                    double zr = Z[b];
                    double hl = H[a];
                    double hr = H[b];
                    double etal = hl > WetEpsilon ? zl + hl : zl;
                    double etar = hr > WetEpsilon ? zr + hr : zr;
                    double hf = Math.Max(etal, etar) - Math.Max(zl, zr);
                    if (hf > WetEpsilon)
                    {
                        double q = Qy[a];
                        double momentum = q + g * hf * dt * (etal - etar);
                        double friction = g * n2 * dt * Math.Abs(q) / (Math.Pow(hf, 7.0 / 3.0) * dx);
                        Qy[a] = momentum / (1.0 + friction);
                    }
                    else
                    {
                        Qy[a] = 0.0;
                    }
                }
            }

            // 限制每个单元的总出流不超过其现有水量的 90%，保证水深非负且体积守恒。
            for (int j = 0; j < n; j++)
            {
                int row = j * n;
                for (int i = 0; i < n; i++)
                {
                    int a = row + i;
                    double outFlux = 0.0;
                    if (i > 0)
                    {
                        double q = Qx[a - 1];
                        if (q < 0.0) outFlux -= q;
                    }
                    if (i < n - 1)
                    {
                        double q = Qx[a];
                        if (q > 0.0) outFlux += q;
                    }
                    if (j > 0)
                    {
                        double q = Qy[a - n];
                        if (q < 0.0) outFlux -= q;
                    }
                    if (j < n - 1)
                    {
                        double q = Qy[a];
                        if (q > 0.0) outFlux += q;
                    }
                    double maxOut = H[a] * dx2 * 0.9 / dt;
                    _scale[a] = (outFlux > 1e-12 && outFlux > maxOut) ? maxOut / outFlux : 1.0;
                }
            }

            for (int j = 0; j < n; j++)
            {
                int row = j * n;
                for (int i = 0; i < n - 1; i++)
                {
                    int a = row + i;
                    double q = Qx[a];
                    if (q > 0.0) Qx[a] = q * _scale[a];
                    else if (q < 0.0) Qx[a] = q * _scale[a + 1];
                }
            }
            for (int j = 0; j < n - 1; j++)
            {
                int row = j * n;
                int nextRow = row + n;
                for (int i = 0; i < n; i++)
                {
                    int a = row + i;
                    double q = Qy[a];
                    if (q > 0.0) Qy[a] = q * _scale[a];
                    else if (q < 0.0) Qy[a] = q * _scale[nextRow + i];
                }
            }

            // 连续性方程更新水深
            for (int j = 0; j < n; j++)
            {
                int row = j * n;
                for (int i = 0; i < n; i++)
                {
                    int a = row + i;
                    double net = 0.0;
                    if (i > 0) net += Qx[a - 1];
                    if (i < n - 1) net -= Qx[a];
                    if (j > 0) net += Qy[a - n];
                    if (j < n - 1) net -= Qy[a];
                    double h = H[a] + net * dtOverDx2;
                    H[a] = h > 0.0 ? h : 0.0;
                }
            }

            // 开放海洋边界保持海平面（无限水库）；陆地边界封闭（没有边界通量）。
            for (int j = 0; j < n; j++)
            {
                int row = j * n;
                for (int i = 0; i < n; i++)
                {
                    if (i != 0 && j != 0 && i != n - 1 && j != n - 1) continue;
                    int a = row + i;
                    if (!Open[a]) continue;
                    H[a] = Z[a] < 0.0 ? -Z[a] : 0.0;
                }
            }
        }

        public void ComputeStats()
        {
            int n = N;
            if (n <= 0) return;
            int wet = 0;
            double maxDepth = 0.0;
            for (int k = 0; k < n * n; k++)
            {
                double h = H[k];
                if (h > 0.02)
                {
                    wet++;
                    if (h > maxDepth) maxDepth = h;
                }
            }
            WetCells = wet;
            MaxDepthSeen = maxDepth;
            LastComputeTime = SimTime;
        }
    }

    /// <summary>以撞击中心为原点的切平面坐标框架。</summary>
    internal static class TerrainFrame
    {
        public static void GetAxes(ImpactEvent impact, out Vector3d center, out Vector3d east, out Vector3d north)
        {
            center = new Vector3d(impact.DirX, impact.DirY, impact.DirZ).normalized;
            if (impact.Shape == ImpactEvent.ShapeOblique)
            {
                east = new Vector3d(impact.AxisSx, impact.AxisSy, impact.AxisSz).normalized;
                east = (east - center * Vector3d.Dot(east, center)).normalized;
                north = Vector3d.Cross(center, east).normalized;
            }
            else
            {
                Vector3d refAxis = Math.Abs(Vector3d.Dot(center, Vector3d.up)) < 0.9
                    ? Vector3d.up : Vector3d.forward;
                east = Vector3d.Cross(center, refAxis).normalized;
                north = Vector3d.Cross(center, east).normalized;
            }
        }

        public static Vector3d Direction(Vector3d center, Vector3d east, Vector3d north, double x, double y, double bodyRadius)
        {
            double invR = 1.0 / Math.Max(bodyRadius, 1.0);
            return (center + east * (x * invR) + north * (y * invR)).normalized;
        }
    }
}
