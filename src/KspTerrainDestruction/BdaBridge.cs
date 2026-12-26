using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace KspTerrainDestruction
{
    /// <summary>
    /// BDArmory 自动对接桥：
    /// - 运行时反射查找 BDArmory.FX.ExplosionFx / BDArmory.FX.NukeFX（未安装时保持待命，不产生硬依赖）；
    /// - 用 Harmony 后缀拦截两者的静态 CreateExplosion，把当量换算为千吨 TNT 后送入 TerrainExplosionApi；
    /// - BDArmory 爆炸当量：ExplosionFx 参数 tntMassEquivalent 单位为 kg TNT；NukeFX 的 Yield 单位直接为 kt。
    /// 预留扩展点：其他武器模组可直接调用 TerrainExplosionApi.SubmitExplosion，无需改动本类。
    /// </summary>
    internal static class BdaBridge
    {
        private const double MinTntKg = 5.0; // 低于 5 kg TNT 的小口径爆炸不生成可见地形坑
        private const double KgPerKt = 1.0e6;
        private const float DedupeWindow = 0.35f;

        private struct PendingExplosion
        {
            public float DueTime;
            public Vector3 Position;
            public double YieldKt;
            public string Source;
            public string WeaponName;
        }

        private static readonly List<PendingExplosion> Pending = new List<PendingExplosion>();
        public static string LastResult = "";
        private static Action<string> _log;
        private static Harmony _harmony;
        private static bool _initialized;
        private static bool _explosionFxPatched;
        private static bool _nukeFxPatched;
        private static float _nextProbeTime;
        private static int _lastLogFrame = -1;
        private static bool _loggedWaiting;

        public static void Initialize(Harmony harmony, Action<string> log)
        {
            _log = log;
            _harmony = harmony;
            _initialized = true;
            _explosionFxPatched = false;
            _nukeFxPatched = false;
            _loggedWaiting = false;
            _nextProbeTime = 0f;
            TryHook(harmony);
        }

        public static bool TryHook(Harmony harmony)
        {
            if (harmony == null) harmony = _harmony;
            if (!_initialized || harmony == null) return false;
            bool changed = false;
            if (!_explosionFxPatched)
            {
                Type t = FindType("BDArmory.FX.ExplosionFx");
                if (t != null)
                {
                    MethodInfo postfix = typeof(BdaBridge).GetMethod("ExplosionFxPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                    if (PatchStaticCreateExplosion(t, postfix, harmony))
                    {
                        _explosionFxPatched = true;
                        changed = true;
                        Log("BDArmory ExplosionFx.CreateExplosion hooked");
                    }
                }
            }
            if (!_nukeFxPatched)
            {
                Type t = FindType("BDArmory.FX.NukeFX");
                if (t != null)
                {
                    MethodInfo postfix = typeof(BdaBridge).GetMethod("NukeFxPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                    if (PatchStaticCreateExplosion(t, postfix, harmony))
                    {
                        _nukeFxPatched = true;
                        changed = true;
                        Log("BDArmory NukeFX.CreateExplosion hooked");
                    }
                }
            }
            if (!_explosionFxPatched && !_nukeFxPatched && Time.unscaledTime >= _nextProbeTime)
            {
                _nextProbeTime = Time.unscaledTime + 5f;
                if (!_loggedWaiting && FindType("BDArmory.FX.ExplosionFx") == null && FindType("BDArmory.FX.NukeFX") == null)
                {
                    _loggedWaiting = true;
                    Log("BDArmory not detected; bridge armed and waiting");
                }
            }
            return changed;
        }

        public static string Describe()
        {
            bool explosionPresent = FindType("BDArmory.FX.ExplosionFx") != null;
            bool nukePresent = FindType("BDArmory.FX.NukeFX") != null;
            return "bda.explosionFxPresent=" + explosionPresent +
                   " bda.explosionFxHooked=" + _explosionFxPatched +
                   " bda.nukeFxPresent=" + nukePresent +
                   " bda.nukeFxHooked=" + _nukeFxPatched +
                   " bda.pending=" + Pending.Count +
                   " apiAvailable=" + TerrainExplosionApi.IsAvailable;
        }

        public static void OnUpdate()
        {
            if (!_initialized) return;
            if (Time.unscaledTime >= _nextProbeTime)
            {
                TryHook(null);
            }
            if (Pending.Count == 0) return;
            float now = Time.time;
            for (int i = Pending.Count - 1; i >= 0; i--)
            {
                if (Pending[i].DueTime <= now)
                {
                    PendingExplosion p = Pending[i];
                    Pending.RemoveAt(i);
                    Deliver(p);
                }
            }
        }

        public static int PendingCount { get { return Pending.Count; } }

        // 与 BDArmory 后置补丁相同的入口，供未安装 BDArmory 时验证整条对接链路。
        public static void SimulateExplosionFx(Vector3 position, double tntKg, string weaponName)
        {
            Enqueue(0f, position, tntKg / KgPerKt, "bda.ExplosionFx", weaponName);
        }

        public static void SimulateNukeFx(Vector3 position, float yieldKt, float delay, string weaponName)
        {
            Enqueue(delay > 0f ? delay : 0f, position, yieldKt, "bda.NukeFX", weaponName);
        }

        public static void Reset()
        {
            Pending.Clear();
            LastResult = "";
            _log = null;
            _harmony = null;
            _initialized = false;
            _explosionFxPatched = false;
            _nukeFxPatched = false;
        }

        private static bool PatchStaticCreateExplosion(Type type, MethodInfo postfix, Harmony harmony)
        {
            if (type == null || postfix == null || harmony == null) return false;
            bool any = false;
            MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!string.Equals(m.Name, "CreateExplosion", StringComparison.Ordinal)) continue;
                if (m.ReturnType != typeof(void)) continue;
                try
                {
                    harmony.Patch(m, postfix: new HarmonyMethod(postfix));
                    any = true;
                }
                catch (Exception e)
                {
                    Log("BDArmory patch failed " + type.Name + "." + m.Name + ": " + e.Message);
                }
            }
            return any;
        }

        private static void ExplosionFxPostfix(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length < 2) return;
                if (!(__args[0] is Vector3)) return;
                Vector3 pos = (Vector3)__args[0];
                double tntKg = Convert.ToDouble(__args[1], CultureInfo.InvariantCulture);
                if (double.IsNaN(tntKg) || tntKg < MinTntKg) return;
                bool isFxOnly = __args.Length > 12 && __args[12] is bool && (bool)__args[12];
                if (isFxOnly) return;
                string vesselName = __args.Length > 7 ? __args[7] as string : null;
                string weaponName = __args.Length > 9 ? __args[9] as string : null;
                double yieldKt = tntKg / KgPerKt;
                Enqueue(0f, pos, yieldKt, "bda.ExplosionFx", string.IsNullOrEmpty(weaponName) ? vesselName : weaponName);
            }
            catch (Exception e)
            {
                LogOnce("ExplosionFxPostfix error: " + e.Message);
            }
        }

        private static void NukeFxPostfix(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length < 7) return;
                if (!(__args[0] is Vector3)) return;
                Vector3 pos = (Vector3)__args[0];
                float yieldKt = Convert.ToSingle(__args[6], CultureInfo.InvariantCulture);
                if (float.IsNaN(yieldKt) || yieldKt <= 0f) return;
                float delay = Convert.ToSingle(__args[4], CultureInfo.InvariantCulture);
                string weaponName = __args.Length > 3 ? __args[3] as string : "Nuke";
                Enqueue(delay > 0f ? delay : 0f, pos, yieldKt, "bda.NukeFX", weaponName);
            }
            catch (Exception e)
            {
                LogOnce("NukeFxPostfix error: " + e.Message);
            }
        }

        private static void Enqueue(float delay, Vector3 position, double yieldKt, string source, string weaponName)
        {
            float now = Time.time;
            for (int i = 0; i < Pending.Count; i++)
            {
                PendingExplosion p = Pending[i];
                if (Math.Abs(p.DueTime - (now + delay)) < DedupeWindow &&
                    (p.Position - position).sqrMagnitude < 4f &&
                    Math.Abs(p.YieldKt - yieldKt) <= Math.Max(1e-9, yieldKt * 0.02))
                {
                    return;
                }
            }
            Pending.Add(new PendingExplosion
            {
                DueTime = now + delay,
                Position = position,
                YieldKt = yieldKt,
                Source = source,
                WeaponName = weaponName
            });
        }

        private static void Deliver(PendingExplosion p)
        {
            try
            {
                string result = TerrainExplosionApi.SubmitExplosion(new TerrainExplosionRequest
                {
                    WorldPosition = p.Position,
                    YieldKt = p.YieldKt,
                    ImpactAngleDeg = 90f,
                    HeadingDeg = 90f,
                    Source = p.Source,
                    WeaponName = p.WeaponName,
                    ApplyBlastDamage = true
                });
                LastResult = result;
                Log("BDA explosion delivered " + p.Source + " weapon=" + (p.WeaponName ?? "-") +
                    " yieldKt=" + p.YieldKt.ToString("R", CultureInfo.InvariantCulture) +
                    " result=" + result);
            }
            catch (Exception e)
            {
                Log("BDA deliver failed: " + e.Message);
            }
        }

        private static Type FindType(string fullName)
        {
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly asm = assemblies[i];
                    if (asm == null) continue;
                    string name = asm.GetName().Name;
                    if (name.IndexOf("BDArmory", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    Type t = asm.GetType(fullName, false);
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        private static void Log(string message)
        {
            Action<string> log = _log;
            if (log != null)
            {
                try { log("[bda] " + message); } catch { }
            }
        }

        private static void LogOnce(string message)
        {
            if (_lastLogFrame == Time.frameCount) return;
            _lastLogFrame = Time.frameCount;
            Log(message);
        }
    }
}
