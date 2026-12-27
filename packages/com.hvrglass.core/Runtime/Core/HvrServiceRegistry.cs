using System;
using System.Collections.Generic;
using UnityEngine;

namespace HvrGlass.Core
{
    /// <summary>
    /// 轻量级跨模块服务注册表（支持 Unity Fast Enter Play Mode 无域重载）。
    /// 各款 VR 软件均可在此注册或获取全局服务（如输入服务、显示管理、场景路由）。
    /// </summary>
    public static class HvrServiceRegistry
    {
        private static readonly Dictionary<Type, object> s_Services = new Dictionary<Type, object>(16);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetOnSubsystemRegistration()
        {
            s_Services.Clear();
        }

        public static void Register<T>(T instance) where T : class
        {
            if (instance == null)
            {
                throw new ArgumentNullException(nameof(instance));
            }

            s_Services[typeof(T)] = instance;
        }

        public static bool Unregister<T>(T instance = null) where T : class
        {
            var key = typeof(T);
            if (!s_Services.TryGetValue(key, out var existing))
            {
                return false;
            }

            if (instance != null && !ReferenceEquals(existing, instance))
            {
                return false;
            }

            return s_Services.Remove(key);
        }

        public static bool TryResolve<T>(out T service) where T : class
        {
            if (s_Services.TryGetValue(typeof(T), out var raw))
            {
                if (raw is UnityEngine.Object uo && uo == null)
                {
                    s_Services.Remove(typeof(T));
                    service = null;
                    return false;
                }

                if (raw is T typed)
                {
                    service = typed;
                    return true;
                }
            }

            service = null;
            return false;
        }

        public static T Resolve<T>() where T : class
        {
            if (TryResolve<T>(out var service))
            {
                return service;
            }

            throw new InvalidOperationException(
                $"[HVR Glass] Service '{typeof(T).Name}' is not registered. Ensure HvrAppBootstrap exists in the scene.");
        }
    }
}
