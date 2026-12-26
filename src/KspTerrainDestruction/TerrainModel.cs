using System;
using System.Collections.Generic;
using System.Globalization;

namespace KspTerrainDestruction
{
    internal sealed class ImpactEvent
    {
        public const int ShapeCircular = 0;
        public const int ShapeOblique = 1;

        public int Id;
        public int Shape;
        public double DirX;
        public double DirY;
        public double DirZ;
        public double Radius;
        public double Depth;
        public double RimHeight;
        public double OuterRadius;
        public double Time;
        public double CosOuter;

        // 爆炸当量（千吨 TNT）；0 表示未知（例如手工测试命令直接指定坑半径）。
        public double YieldKt;
        public string Source = "";

        // 圆形弹坑剖面参数（兼容旧存档默认值）。
        public double ProfilePower = 2.0;
        public double RimCenter = 1.12;
        public double RimWidth = 0.16;

        // 斜撞击参数：沿地表切平面的去向轴/横向轴与三向半长。
        public double AxisSx;
        public double AxisSy;
        public double AxisSz;
        public double AxisQx;
        public double AxisQy;
        public double AxisQz;
        public double UpLength;
        public double DownLength;
        public double LateralRadius;
        public double Obliquity;

        // 坑缘缺口（引水通道）：沿指定切向方向切开坑缘，让海水真实流入坑内。
        public bool BreachEnabled;
        public double BreachDirX;
        public double BreachDirY;
        public double BreachDirZ;
        public double BreachSideX;
        public double BreachSideY;
        public double BreachSideZ;
        public double BreachWidth = 0.12;
        public double BreachCutDepth;
        public double BreachOuter = 1.95;

        // 经连通性计算判定：若弹坑与海不连通，则地形最低不降到海平面以下，保持内陆干燥。
        public bool KeepAboveSea;

        private static double Smooth(double a, double b, double x)
        {
            if (a == b) return x < a ? 0.0 : 1.0;
            double t = (x - a) / (b - a);
            if (t < 0.0) t = 0.0; else if (t > 1.0) t = 1.0;
            return t * t * (3.0 - 2.0 * t);
        }

        private double BreachDelta(double bodyRadius, Vector3d direction, double dot)
        {
            if (!BreachEnabled || dot <= 0.1) return 0.0;
            double dc = dot;
            double alongMeters = bodyRadius * (direction.x * BreachDirX + direction.y * BreachDirY + direction.z * BreachDirZ) / dc;
            if (alongMeters <= 0.30 * Radius) return 0.0;
            double along = alongMeters / Radius;
            if (along >= BreachOuter) return 0.0;
            double sideMeters = bodyRadius * (direction.x * BreachSideX + direction.y * BreachSideY + direction.z * BreachSideZ) / dc;
            double side = sideMeters / Math.Max(Radius * BreachWidth, 1e-4);
            if (Math.Abs(side) > 3.0) return 0.0;
            double startMask = Smooth(0.30, 0.72, along);
            double endMask = 1.0 - Smooth(BreachOuter - 0.30, BreachOuter, along);
            double lateral = Math.Exp(-side * side);
            return -BreachCutDepth * startMask * endMask * lateral;
        }

        public void RecalculateCulling(double bodyRadius)
        {
            double angle = OuterRadius / Math.Max(bodyRadius, 1.0);
            if (angle >= Math.PI)
            {
                CosOuter = -1.0;
            }
            else
            {
                CosOuter = Math.Cos(angle);
            }
        }

        public double Evaluate(double bodyRadius, Vector3d direction)
        {
            double dot = direction.x * DirX + direction.y * DirY + direction.z * DirZ;
            if (dot < CosOuter)
            {
                return 0.0;
            }

            if (dot > 1.0)
            {
                dot = 1.0;
            }
            else if (dot < -1.0)
            {
                dot = -1.0;
            }

            if (Shape == ShapeOblique)
            {
                return EvaluateOblique(bodyRadius, direction, dot);
            }

            double angle = Math.Acos(dot);
            double distance = bodyRadius * angle;
            double normalized = distance / Radius;

            double delta = 0.0;
            if (normalized <= 1.0)
            {
                double bowl = 1.0 - normalized * normalized;
                delta -= Depth * Math.Pow(bowl, ProfilePower);
            }

            // Raised rim centered slightly outside the bowl edge.
            double rimArg = (normalized - RimCenter) / RimWidth;
            delta += RimHeight * Math.Exp(-rimArg * rimArg);

            // Broad low ejecta apron, negligible before the outer cull radius.
            double apronArg = (normalized - 1.45) / 0.30;
            delta += RimHeight * 0.25 * Math.Exp(-apronArg * apronArg);
            delta += BreachDelta(bodyRadius, direction, dot);
            return delta;
        }

        // 斜撞击：以落点为中心的切平面坐标 s（去向）与 q（横向），
        // 使用 web 原型 terrain.mjs 中同一组斜撞击各向异性长度与浅坑剖面。
        private double EvaluateOblique(double bodyRadius, Vector3d direction, double dot)
        {
            if (dot <= 0.5) return 0.0;
            double scale = bodyRadius / dot;
            double s = scale * (direction.x * AxisSx + direction.y * AxisSy + direction.z * AxisSz);
            double q = scale * (direction.x * AxisQx + direction.y * AxisQy + direction.z * AxisQz);

            double a = s >= 0.0 ? DownLength : UpLength;
            if (a <= 1e-6 || LateralRadius <= 1e-6) return 0.0;
            double sn = s / a;
            double qn = q / LateralRadius;
            double n = sn * sn + qn * qn;

            double delta = 0.0;
            if (n < 1.0)
            {
                double bowl = Math.Pow(1.0 - n, ProfilePower);
                double down = Math.Max(-1.0, Math.Min(1.0, sn));
                double asymmetry = 1.0 - 0.34 * Obliquity * Math.Pow(Math.Max(0.0, down), 1.35);
                double upDeepening = 1.0 + 0.10 * Obliquity * Math.Max(0.0, -down);
                delta -= Depth * bowl * asymmetry * upDeepening;
            }

            double u = Math.Sqrt(n);
            double dist = Math.Sqrt(s * s + q * q) + 1e-9;
            double cosAng = s / dist;
            double upRange = Math.Max(0.0, -cosAng);
            double downRange = Math.Max(0.0, cosAng);

            double rimArg = (u - RimCenter) / RimWidth;
            double rimProfile = Math.Exp(-rimArg * rimArg) *
                                (1.0 - 0.85 * Obliquity * Math.Pow(upRange, 1.5)) *
                                (1.0 + 0.65 * Obliquity * Math.Pow(downRange, 1.3));
            delta += RimHeight * rimProfile;

            double apronArg = (u - 1.45) / 0.30;
            double apron = Math.Exp(-apronArg * apronArg) *
                           (0.30 + 1.8 * Obliquity * Math.Pow(downRange, 2.0));
            delta += RimHeight * 0.25 * apron;
            delta += BreachDelta(bodyRadius, direction, dot);
            return delta;
        }
    }

    internal sealed class TerrainData
    {
        public const int CurrentVersion = 4;

        public int Version = CurrentVersion;
        public int NextId = 1;
        public readonly Dictionary<string, List<ImpactEvent>> Bodies =
            new Dictionary<string, List<ImpactEvent>>(StringComparer.Ordinal);

        public static TerrainData FromNode(ConfigNode node)
        {
            TerrainData data = new TerrainData();
            if (node == null)
            {
                return data;
            }

            data.Version = ReadInt(node, "version", CurrentVersion);
            data.NextId = ReadInt(node, "nextId", 1);
            if (data.NextId < 1)
            {
                data.NextId = 1;
            }

            int maximumId = 0;
            ConfigNode[] bodyNodes = node.GetNodes("BODY");
            for (int i = 0; i < bodyNodes.Length; i++)
            {
                ConfigNode bodyNode = bodyNodes[i];
                string bodyName = bodyNode.GetValue("name");
                if (string.IsNullOrEmpty(bodyName))
                {
                    continue;
                }

                List<ImpactEvent> impacts;
                if (!data.Bodies.TryGetValue(bodyName, out impacts))
                {
                    impacts = new List<ImpactEvent>();
                    data.Bodies[bodyName] = impacts;
                }

                ConfigNode[] impactNodes = bodyNode.GetNodes("IMPACT");
                for (int j = 0; j < impactNodes.Length; j++)
                {
                    ImpactEvent impact = ImpactEventFromNode(impactNodes[j]);
                    if (impact == null)
                    {
                        continue;
                    }

                    impacts.Add(impact);
                    if (impact.Id > maximumId)
                    {
                        maximumId = impact.Id;
                    }
                }
            }

            if (data.NextId <= maximumId)
            {
                data.NextId = maximumId + 1;
            }
            return data;
        }

        private static ImpactEvent ImpactEventFromNode(ConfigNode node)
        {
            double x = ReadDouble(node, "dirx", double.NaN);
            double y = ReadDouble(node, "diry", double.NaN);
            double z = ReadDouble(node, "dirz", double.NaN);
            double radius = ReadDouble(node, "radius", 0.0);
            if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z) || radius <= 0.0)
            {
                return null;
            }

            double length = Math.Sqrt(x * x + y * y + z * z);
            if (length <= 1e-12)
            {
                return null;
            }

            ImpactEvent impact = new ImpactEvent();
            impact.Id = ReadInt(node, "id", 0);
            impact.Shape = ReadInt(node, "shape", ImpactEvent.ShapeCircular);
            impact.DirX = x / length;
            impact.DirY = y / length;
            impact.DirZ = z / length;
            impact.Radius = radius;
            impact.Depth = Math.Max(0.0, ReadDouble(node, "depth", radius * 0.25));
            impact.RimHeight = Math.Max(0.0, ReadDouble(node, "rim", radius * 0.05));
            impact.OuterRadius = Math.Max(radius, ReadDouble(node, "outer", radius * 2.0));
            impact.Time = ReadDouble(node, "time", 0.0);
            impact.YieldKt = Math.Max(0.0, ReadDouble(node, "yieldkt", 0.0));
            string source = node.GetValue("source");
            impact.Source = string.IsNullOrEmpty(source) ? "" : source;
            impact.ProfilePower = Math.Max(0.05, ReadDouble(node, "power", 2.0));
            impact.RimCenter = ReadDouble(node, "rimcenter", 1.12);
            impact.RimWidth = Math.Max(0.01, ReadDouble(node, "rimwidth", 0.16));

            double sx = ReadDouble(node, "axissx", 0.0);
            double sy = ReadDouble(node, "axissy", 0.0);
            double sz = ReadDouble(node, "axissz", 0.0);
            double qx = ReadDouble(node, "axisqx", 0.0);
            double qy = ReadDouble(node, "axisqy", 0.0);
            double qz = ReadDouble(node, "axisqz", 0.0);
            double sl = Math.Sqrt(sx * sx + sy * sy + sz * sz);
            double ql = Math.Sqrt(qx * qx + qy * qy + qz * qz);
            if (sl > 1e-12 && ql > 1e-12)
            {
                impact.AxisSx = sx / sl;
                impact.AxisSy = sy / sl;
                impact.AxisSz = sz / sl;
                impact.AxisQx = qx / ql;
                impact.AxisQy = qy / ql;
                impact.AxisQz = qz / ql;
            }
            impact.UpLength = Math.Max(radius * 0.1, ReadDouble(node, "uplen", radius));
            impact.DownLength = Math.Max(radius * 0.1, ReadDouble(node, "downlen", radius));
            impact.LateralRadius = Math.Max(radius * 0.1, ReadDouble(node, "lateral", radius));
            impact.Obliquity = Math.Max(0.0, Math.Min(1.0, ReadDouble(node, "obliq", 0.0)));
            impact.BreachEnabled = node.HasValue("breach") && node.GetValue("breach") == "1";
            impact.BreachDirX = ReadDouble(node, "breachdirx", 0.0);
            impact.BreachDirY = ReadDouble(node, "breachdiry", 0.0);
            impact.BreachDirZ = ReadDouble(node, "breachdirz", 0.0);
            impact.BreachSideX = ReadDouble(node, "breachsidex", 0.0);
            impact.BreachSideY = ReadDouble(node, "breachsidey", 0.0);
            impact.BreachSideZ = ReadDouble(node, "breachsidez", 0.0);
            impact.BreachWidth = Math.Max(0.02, ReadDouble(node, "breachwidth", 0.12));
            impact.BreachCutDepth = Math.Max(0.0, ReadDouble(node, "breachdepth", 0.0));
            impact.BreachOuter = Math.Max(1.0, ReadDouble(node, "breachouter", 1.95));
            impact.KeepAboveSea = node.HasValue("keepdry") && node.GetValue("keepdry") == "1";
            return impact;
        }

        public ConfigNode ToNode()
        {
            ConfigNode root = new ConfigNode("terrain");
            root.AddValue("version", CurrentVersion);
            root.AddValue("nextId", NextId);

            foreach (KeyValuePair<string, List<ImpactEvent>> pair in Bodies)
            {
                if (pair.Value == null || pair.Value.Count == 0)
                {
                    continue;
                }

                ConfigNode bodyNode = root.AddNode("BODY");
                bodyNode.AddValue("name", pair.Key);
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    ImpactEvent impact = pair.Value[i];
                    ConfigNode impactNode = bodyNode.AddNode("IMPACT");
                    impactNode.AddValue("id", impact.Id);
                    impactNode.AddValue("shape", impact.Shape);
                    impactNode.AddValue("dirx", Format(impact.DirX));
                    impactNode.AddValue("diry", Format(impact.DirY));
                    impactNode.AddValue("dirz", Format(impact.DirZ));
                    impactNode.AddValue("radius", Format(impact.Radius));
                    impactNode.AddValue("depth", Format(impact.Depth));
                    impactNode.AddValue("rim", Format(impact.RimHeight));
                    impactNode.AddValue("outer", Format(impact.OuterRadius));
                    impactNode.AddValue("time", Format(impact.Time));
                    impactNode.AddValue("yieldkt", Format(impact.YieldKt));
                    if (!string.IsNullOrEmpty(impact.Source))
                    {
                        impactNode.AddValue("source", impact.Source);
                    }
                    impactNode.AddValue("power", Format(impact.ProfilePower));
                    impactNode.AddValue("rimcenter", Format(impact.RimCenter));
                    impactNode.AddValue("rimwidth", Format(impact.RimWidth));
                    if (impact.KeepAboveSea)
                    {
                        impactNode.AddValue("keepdry", "1");
                    }
                    if (impact.BreachEnabled)
                    {
                        impactNode.AddValue("breach", "1");
                        impactNode.AddValue("breachdirx", Format(impact.BreachDirX));
                        impactNode.AddValue("breachdiry", Format(impact.BreachDirY));
                        impactNode.AddValue("breachdirz", Format(impact.BreachDirZ));
                        impactNode.AddValue("breachsidex", Format(impact.BreachSideX));
                        impactNode.AddValue("breachsidey", Format(impact.BreachSideY));
                        impactNode.AddValue("breachsidez", Format(impact.BreachSideZ));
                        impactNode.AddValue("breachwidth", Format(impact.BreachWidth));
                        impactNode.AddValue("breachdepth", Format(impact.BreachCutDepth));
                        impactNode.AddValue("breachouter", Format(impact.BreachOuter));
                    }
                    if (impact.Shape == ImpactEvent.ShapeOblique)
                    {
                        impactNode.AddValue("axissx", Format(impact.AxisSx));
                        impactNode.AddValue("axissy", Format(impact.AxisSy));
                        impactNode.AddValue("axissz", Format(impact.AxisSz));
                        impactNode.AddValue("axisqx", Format(impact.AxisQx));
                        impactNode.AddValue("axisqy", Format(impact.AxisQy));
                        impactNode.AddValue("axisqz", Format(impact.AxisQz));
                        impactNode.AddValue("uplen", Format(impact.UpLength));
                        impactNode.AddValue("downlen", Format(impact.DownLength));
                        impactNode.AddValue("lateral", Format(impact.LateralRadius));
                        impactNode.AddValue("obliq", Format(impact.Obliquity));
                    }
                }
            }

            return root;
        }

        public int TotalImpactCount()
        {
            int count = 0;
            foreach (List<ImpactEvent> list in Bodies.Values)
            {
                count += list.Count;
            }
            return count;
        }

        private static string Format(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static double ReadDouble(ConfigNode node, string key, double fallback)
        {
            string text = node.GetValue(key);
            if (string.IsNullOrEmpty(text))
            {
                return fallback;
            }

            double value;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                ? value
                : fallback;
        }

        private static int ReadInt(ConfigNode node, string key, int fallback)
        {
            string text = node.GetValue(key);
            if (string.IsNullOrEmpty(text))
            {
                return fallback;
            }

            int value;
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                ? value
                : fallback;
        }
    }
}
