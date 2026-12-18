using System;
using System.Collections.Generic;

namespace LockstepKit.Core
{
    /// <summary>
    /// 중앙 서비스 레지스트리 (Pure C#).
    /// 서비스 등록/해제 및 Ready 상태 추적.
    /// </summary>
    public static class ServiceLocator
    {
        public enum ServiceLifetime
        {
            Persistent,
            SceneBound
        }

        private struct ServiceEntry
        {
            public object Instance;
            public ServiceLifetime Lifetime;
        }

        private static readonly Dictionary<Type, ServiceEntry> _services = new Dictionary<Type, ServiceEntry>(32);
        private static readonly HashSet<Type> _readyServices = new HashSet<Type>();
        private static readonly List<Type> _removeBuffer = new List<Type>(32);

        public static event Action<Type> OnServiceRegistered;
        public static event Action<Type> OnServiceUnregistered;
        public static event Action<Type> OnServiceReady;

        public static void Register<T>(T instance, ServiceLifetime lifetime = ServiceLifetime.SceneBound) where T : class
        {
            var type = typeof(T);
            _services[type] = new ServiceEntry { Instance = instance, Lifetime = lifetime };
            OnServiceRegistered?.Invoke(type);
        }

        public static void Register(Type type, object instance, ServiceLifetime lifetime = ServiceLifetime.SceneBound)
        {
            _services[type] = new ServiceEntry { Instance = instance, Lifetime = lifetime };
            OnServiceRegistered?.Invoke(type);
        }

        public static void Unregister<T>() where T : class => Unregister(typeof(T));

        public static void Unregister(Type type)
        {
            if (_services.Remove(type))
            {
                _readyServices.Remove(type);
                OnServiceUnregistered?.Invoke(type);
            }
        }

        public static bool Has(Type type) => _services.ContainsKey(type);

        public static bool TryGet<T>(out T instance) where T : class
        {
            if (_services.TryGetValue(typeof(T), out var entry) && entry.Instance is T typed)
            {
                instance = typed;
                return true;
            }
            instance = null;
            return false;
        }

        public static void MarkReady<T>() where T : class => MarkReady(typeof(T));

        public static void MarkReady(Type type)
        {
            if (_readyServices.Add(type))
                OnServiceReady?.Invoke(type);
        }

        public static bool AreAllRegistered(Type[] types)
        {
            for (int i = 0; i < types.Length; i++)
            {
                if (!_services.ContainsKey(types[i]))
                    return false;
            }
            return true;
        }

        public static void ClearSceneBound()
        {
            _removeBuffer.Clear();
            foreach (var kvp in _services)
            {
                if (kvp.Value.Lifetime == ServiceLifetime.SceneBound)
                    _removeBuffer.Add(kvp.Key);
            }
            for (int i = 0; i < _removeBuffer.Count; i++)
            {
                var type = _removeBuffer[i];
                _services.Remove(type);
                _readyServices.Remove(type);
                OnServiceUnregistered?.Invoke(type);
            }
            _removeBuffer.Clear();
        }

        public static void ClearAll()
        {
            _services.Clear();
            _readyServices.Clear();
        }
    }
}
