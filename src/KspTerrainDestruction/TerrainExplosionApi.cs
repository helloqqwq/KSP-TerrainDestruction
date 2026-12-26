using System;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// 提供给 BDArmory 及其他武器/爆炸模组的稳定接口数据。
    /// 最终独立模组应保留同名公开类型与方法签名，作为外部模组的编译/反射对接契约。
    /// </summary>
    public struct TerrainExplosionRequest
    {
        /// <summary>爆心世界坐标（可为地表上方空爆位置，由地形系统按高度决定是否成坑）。</summary>
        public Vector3 WorldPosition;

        /// <summary>当量（千吨 TNT，1 kt = 4.184e12 J）。</summary>
        public double YieldKt;

        /// <summary>入射角（度，90 = 垂直向下；小于 90 时生成沿去向拉长的斜撞击坑）。</summary>
        public float ImpactAngleDeg;

        /// <summary>斜撞击水平去向方位角（度，0 = 北，90 = 东）。</summary>
        public float HeadingDeg;

        /// <summary>来源标识，例如 "bda.ExplosionFx"、"bda.NukeFX"、"api"。</summary>
        public string Source;

        /// <summary>武器/爆炸显示名，用于日志与后续扩展。</summary>
        public string WeaponName;

        /// <summary>是否同时造成建筑/载具爆炸伤害；BDA 自身已处理时可设为 false，仅生成地形与水体。</summary>
        public bool ApplyBlastDamage;
    }

    /// <summary>
    /// 地形爆炸公开接口。外部模组（如 BDArmory）可通过：
    ///   Terrain.E... 或反射调用 TerrainExplosionApi.SubmitExplosion(...)
    /// 触发弹坑、真实水体与建筑/载具破坏。
    /// BdaBridge 会在检测到 BDArmory 时自动挂接 ExplosionFx.CreateExplosion / NukeFX.CreateExplosion。
    /// </summary>
    public static class TerrainExplosionApi
    {
        internal static Func<TerrainExplosionRequest, string> Handler;
        public static event Action<TerrainExplosionRequest> ExplosionTriggered;

        public static bool IsAvailable { get { return Handler != null; } }

        public static string SubmitExplosion(Vector3 worldPosition, double yieldKt, string source)
        {
            return SubmitExplosion(new TerrainExplosionRequest
            {
                WorldPosition = worldPosition,
                YieldKt = yieldKt,
                ImpactAngleDeg = 90f,
                HeadingDeg = 90f,
                Source = source,
                WeaponName = source,
                ApplyBlastDamage = true
            });
        }

        public static string SubmitExplosion(TerrainExplosionRequest request)
        {
            Func<TerrainExplosionRequest, string> handler = Handler;
            if (handler == null)
            {
                return "ERR terrain explosion api unavailable";
            }
            try
            {
                string result = handler(request);
                Action<TerrainExplosionRequest> evt = ExplosionTriggered;
                if (evt != null)
                {
                    try { evt(request); } catch { }
                }
                return result;
            }
            catch (Exception e)
            {
                return "ERR " + e.GetType().Name + ": " + e.Message;
            }
        }
    }
}
